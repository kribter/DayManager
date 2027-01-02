using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Common;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Api.Modules.Schedule;

/// <summary>
/// ItemTools 的一部分（update_item：部分字段更新；不给的字段保持原样）。
///
/// 日程字段的脚步刻意和「编辑弹窗保存」走同一条路：
/// 先算最终 shape / 日期 / 起止时刻 / 重复，再交给 SaveScheduleAsync 落库，
/// 免得 AI 这边绕开仓储自己拼 StartAt / DueAt，拼出互相矛盾的脏数据。
/// </summary>
public partial class ItemTools
{
    private async Task<(ActionOutcome, Item?)> UpdateAsync(AiAction action, CancellationToken ct)
    {
        const string op = "update_item";

        if (action.Id is null)
        {
            return (Fail(op, "没给是哪一条。"), null);
        }

        var id = action.Id.Value;
        var current = await FindAsync(id, ct);
        if (current is null)
        {
            return (Fail(op, $"找不到这条记录（{id}）。"), null);
        }

        // 【哪些字段算"给了"】
        // 字符串字段：非 null 才算给了（notes / minimalStep 传 "" 是明确的"清空"）；
        // 日期 / 时间 / 优先级 / 重复：空白当成没给（模型不填时常给空串）。
        var hasTitle = action.Title is not null;
        var hasNotes = action.Notes is not null;
        var hasEstimate = action.EstimateMinutes is not null;
        var hasSession = action.SessionMinutes is not null;
        var hasMinimalStep = action.MinimalStep is not null;
        var hasPriority = !string.IsNullOrWhiteSpace(action.Priority);
        var hasNoVerdict = action.NoVerdict is not null;
        var hasDate = !string.IsNullOrWhiteSpace(action.Date);
        var hasDueDate = !string.IsNullOrWhiteSpace(action.DueDate);
        var hasTime = !string.IsNullOrWhiteSpace(action.Time);
        var hasRepeat = !string.IsNullOrWhiteSpace(action.Repeat);

        if (!(hasTitle || hasNotes || hasEstimate || hasSession || hasMinimalStep || hasPriority || hasNoVerdict
              || hasDate || hasDueDate || hasTime || hasRepeat))
        {
            return (Fail(op, "update_item 没给要改的字段。"), null);
        }

        // ---------- 非日程字段：校验 + 算最终值 ----------
        var finalTitle = current.Title;
        if (hasTitle)
        {
            finalTitle = action.Title!.Trim();
            if (finalTitle.Length == 0)
            {
                return (Fail(op, "标题不能改成空的。"), null);
            }
        }

        Priority finalPriority = current.Priority;
        if (hasPriority && !TryParsePriority(action.Priority, out finalPriority))
        {
            return (Fail(op, $"优先级「{action.Priority!.Trim()}」不认识。只能用：high / normal。"), null);
        }

        // 预计时长：null = 不改；0 / 负数 = 清空；>0 = 设值。
        var finalEstimate = current.EstimateMinutes;
        if (hasEstimate)
        {
            finalEstimate = action.EstimateMinutes is > 0 ? action.EstimateMinutes : null;
        }

        var finalNotes = current.Notes;
        if (hasNotes)
        {
            var notes = action.Notes!.Trim();
            finalNotes = notes.Length == 0
                ? null
                : notes.Length > MaxNotesLength ? notes[..MaxNotesLength] : notes;
        }

        // ---------- 日程字段：校验 ----------
        // 允许同时传 date + dueDate（排在 date 这天动手、截止于 dueDate）。
        var isScheduledWithDeadline = hasDate && hasDueDate;

        DateOnly? givenDate = null;
        if (hasDate)
        {
            givenDate = ParseDate(action.Date);
            if (givenDate is null)
            {
                return (Fail(op, $"日期「{action.Date!.Trim()}」看不懂，要写成 yyyy-MM-dd。"), null);
            }
        }

        DateOnly? givenDue = null;
        if (hasDueDate)
        {
            givenDue = ParseDate(action.DueDate);
            if (givenDue is null)
            {
                return (Fail(op, $"截止日「{action.DueDate!.Trim()}」看不懂，要写成 yyyy-MM-dd。"), null);
            }
        }

        TimeSpan? givenTime = null;
        if (hasTime)
        {
            givenTime = ParseTime(action.Time);
            if (givenTime is null)
            {
                return (Fail(op, $"时间「{action.Time!.Trim()}」看不懂，要写成 HH:mm。"), null);
            }
        }

        string? parsedRRule = null;
        if (hasRepeat && !TryParseRepeat(action.Repeat, out parsedRRule))
        {
            return (Fail(op, $"重复方式「{action.Repeat!.Trim()}」不认识。只能用：daily / workdays / weekend / none。"), null);
        }

        // 改完之后是不是「只有截止日」：
        //   dueDate 给了 → 是（改成截止）；
        //   原来是「只有截止日」的条目 → 永远是：这次给 date 是改截止日、给 time 是改截止时刻、
        //   date+time 是改到那天那个时刻（2026-12-22 P1-E / Q3）。只改 repeat="none" 之类也仍是。
        // 旧口径是 `DeadlineOnly && !hasDate && !hasTime`，于是只给 time 会掉成 Timed 丢截止（P1-E）、
        // 只给 date 会变成当天的 DayTask 丢截止（Q3）；现在统一走「保截止」。
        // 注意：hasDate / hasDueDate 互斥已在上面校验过，这里不会两类日期同时生效。
        // 原来只按 hasDueDate 判，于是对当前 DeadlineOnly 单独传 noVerdict=true 没被拦住（评审 P2-6）。
        var staysDeadline = current.Shape == ItemShape.DeadlineOnly;
        var endsAsDeadline = hasDueDate || staysDeadline;
        if (isScheduledWithDeadline)
        {
            endsAsDeadline = false;
        }

        // 和 create_item 同一套形态约束：只有截止日的事没有「重复」和「不判成败」这两种待遇。
        if (endsAsDeadline && hasRepeat && parsedRRule is not null)
        {
            return (Fail(op, "只有截止日的事不能同时设重复。"), null);
        }

        if (endsAsDeadline && action.NoVerdict == true)
        {
            return (Fail(op, "只有截止日的事不能设不判成败。"), null);
        }

        // ---------- 日程字段：算最终值 ----------
        // 只有日程相关字段里至少给了一个，才重存日程；只改标题 / 备注这类字段时，
        // shape、时间、重复一律保持原样，不碰 SaveScheduleAsync。
        var scheduleTouched = hasDate || hasDueDate || hasTime || hasRepeat;

        DateOnly saveDay = default;
        TimeSpan? startTime = null;
        TimeSpan? endTime = null;
        var shape = current.Shape;
        var daily = current.CompletionMode == CompletionMode.PerOccurrence;
        var rrule = current.RRule;

        // 只有截止日的条目：DueAt 可能要带具体时刻，得走单独的写入口（见下）。
        var useDeadlineWriter = false;
        TimeSpan? deadlineTime = null;

        if (scheduleTouched)
        {
            var existingStart = current.StartAt?.ToLocalTime();
            var existingDue = current.DueAt?.ToLocalTime();
            var existingEnd = current.EndAt?.ToLocalTime();
            var today = DayBoundary.Resolve(DateTimeOffset.Now, await _policy.GetDayStartHourAsync(ct));

            if (endsAsDeadline)
            {
                // ---------- 目标形态 = 只有截止日（DueAt；可带具体时刻） ----------
                // 基准日：dueDate → date（Q3：对 DeadlineOnly 而言 date 就是「改截止日」）→
                // 原 DueAt 的日期 → 原 StartAt 的日期 → 今天（按日界）。
                if (givenDue is not null)
                {
                    saveDay = givenDue.Value;
                }
                else if (givenDate is not null)
                {
                    saveDay = givenDate.Value;
                }
                else if (existingDue is not null)
                {
                    saveDay = DateOnly.FromDateTime(existingDue.Value.DateTime);
                }
                else if (existingStart is not null)
                {
                    saveDay = DateOnly.FromDateTime(existingStart.Value.DateTime);
                }
                else
                {
                    saveDay = today;
                }

                // 时刻：这次给了 time 就用给的（P1-E：DeadlineOnly 只给 time = 改截止时刻，仍保截止）；
                // 只改日期（没给 time）且原来就是「有具体时刻的截止」→ 沿用原时刻（同 P1-3 的改期口径：
                // 不给的字段保持原样，别把 18:00 的 DDL 悄悄抹成 23:59；Q3 只给 date 走这一支）。
                // 原来落到 23:59 的，按「没具体时刻」处理，不继承成一个 23:59 的假时刻。
                if (hasTime)
                {
                    deadlineTime = givenTime;
                }
                else if (current.Shape == ItemShape.DeadlineOnly
                         && existingDue is { } due
                         && !(due.Hour == 23 && due.Minute == 59))
                {
                    deadlineTime = due.TimeOfDay;
                }
                else
                {
                    deadlineTime = null;
                }

                shape = ItemShape.DeadlineOnly;
                daily = false;
                rrule = null;
                useDeadlineWriter = true;
            }
            else
            {
                // ---------- 目标形态 = 定日 / 定点（StartAt 有就是定点，没有就是定日） ----------
                // 基准日：date 给了用 date；否则沿用现有 StartAt 的日期 → DueAt 的日期 → 今天（按日界）。
                if (givenDate is not null)
                {
                    saveDay = givenDate.Value;
                }
                else if (existingStart is not null)
                {
                    saveDay = DateOnly.FromDateTime(existingStart.Value.DateTime);
                }
                else if (existingDue is not null)
                {
                    saveDay = DateOnly.FromDateTime(existingDue.Value.DateTime);
                }
                else
                {
                    saveDay = today;
                }

                // 【2026-12-20 评审 P1-3】只给 date 不再抹掉原来的钟点：
                // 原来有 StartAt（定点）→ 保留原起止时刻，仍落在新日期的那个钟点；
                // 原来没有 StartAt（定日）→ 仍是无时刻的定日。
                // 原来只有截止日的由上面的保截止分支接走（Q3），不会落到这里变成定日。
                // 要清掉钟点，得显式改形态或传别的字段——不能靠「只给了 date」被顺手清掉。
                if (hasTime)
                {
                    // 改钟点：只换开始时刻，不保留旧结束时刻（否则会跨成负数 / 留一段旧的尾巴）。
                    startTime = givenTime;
                    endTime = null;
                }
                else if (existingStart is not null)
                {
                    startTime = existingStart.Value.TimeOfDay;
                    endTime = existingEnd?.TimeOfDay;
                }
                else
                {
                    startTime = null;
                    endTime = null;
                }

                shape = startTime is not null ? ItemShape.Timed : ItemShape.DayTask;

                // daily：repeat 给了且非 none，或 repeat 没给但原来就是 PerOccurrence；
                // rrule：给了就用给的（none → null），没给就沿用现有的。
                daily = (hasRepeat && parsedRRule is not null)
                        || (!hasRepeat && current.CompletionMode == CompletionMode.PerOccurrence);
                rrule = hasRepeat ? parsedRRule : current.RRule;
            }
        }

        // 改了什么（中文，按固定顺序；Detail 回喂给模型，它照着说改了什么）。
        // DeadlineOnly 上给 date 其实是「改截止日」（Q3），记「截止」而不是「日期」，免得模型对用户说成改期成日程。
        var dateAsDeadline = hasDate && current.Shape == ItemShape.DeadlineOnly;
        var changed = new List<string>();
        if (hasTitle) changed.Add("标题");
        if (hasNotes) changed.Add("备注");
        if (hasDate) changed.Add(dateAsDeadline ? "截止" : "日期");
        if (hasTime) changed.Add("时间");
        if (hasDueDate) changed.Add("截止");
        if (hasEstimate) changed.Add("预计");
        if (hasMinimalStep) changed.Add("第一步");
        if (hasPriority) changed.Add("优先级");
        if (hasRepeat) changed.Add("重复");
        if (hasNoVerdict) changed.Add("不判成败");

        // ---------- 落库：按需走现有仓储方法 ----------
        // UpdateDetailsAsync 一次写标题 / 备注 / 预计 / 优先级四个字段，
        // 所以四个值都传**最终值**（没给的用 current 的），不能只传改的那个。
        if (hasTitle || hasNotes || hasEstimate || hasPriority)
        {
            var updated = await _items.UpdateDetailsAsync(
                id, finalTitle, finalNotes, finalEstimate, finalPriority, ct);
            if (updated is null)
            {
                return (Fail(op, $"找不到这条记录（{id}）。"), null);
            }
        }

        // 最小启动步骤：仓储会 trim、截断（500）、空 → null；传原文即可。
        if (hasMinimalStep)
        {
            var updated = await _items.SetMinimalStepAsync(id, action.MinimalStep, ct);
            if (updated is null)
            {
                return (Fail(op, $"找不到这条记录（{id}）。"), null);
            }
        }

        // 判不判成败：true → 一直不判（Never）；false → 正常判（Judged）。
        if (hasNoVerdict)
        {
            var mode = action.NoVerdict == true ? VerdictMode.Never : VerdictMode.Judged;
            var updated = await _items.SetVerdictModeAsync(id, mode, ct);
            if (updated is null)
            {
                return (Fail(op, $"找不到这条记录（{id}）。"), null);
            }
        }

        // 日程：定日 / 定点走编辑弹窗同一个入口 SaveScheduleAsync；
        // 只有截止日（可能带具体时刻）走 SetDeadlineWithTimeAsync
        // （StartAt/EndAt 清空、DueAt = 当天 + 时刻 或 23:59:59.999，一家说了算）。
        if (scheduleTouched)
        {
            var updated = useDeadlineWriter
                ? await _items.SetDeadlineWithTimeAsync(id, saveDay, deadlineTime, ct)
                : await _items.SaveScheduleAsync(
                    id, saveDay, startTime, endTime, shape, daily, rrule, ct);
            if (updated is null)
            {
                return (Fail(op, $"找不到这条记录（{id}）。"), null);
            }
        }

        if (isScheduledWithDeadline && givenDue is not null || hasSession)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var entity = await db.Items.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (entity is not null)
            {
                if (isScheduledWithDeadline && givenDue is not null)
                {
                    var dueLocal = givenDue.Value.ToDateTime(new TimeOnly(23, 59, 59));
                    entity.DueAt = new DateTimeOffset(dueLocal, TimeZoneInfo.Local.GetUtcOffset(dueLocal));
                    changed.Add("截止日");
                }

                if (hasSession)
                {
                    entity.DurationMinutes = action.SessionMinutes is > 0 ? action.SessionMinutes : null;
                    changed.Add("本次投入");
                }

                await db.SaveChangesAsync(ct);
            }
        }

        // after 快照必须等于最终落库的样子：重新从库里读一次再返回。
        var final = await FindAsync(id, ct);
        if (final is null)
        {
            return (Fail(op, $"找不到这条记录（{id}）。"), null);
        }

        return (Ok(op, final.Id, final.Title,
            $"已修改：{final.Title}（改了 {string.Join("、", changed)}）"), final);
    }
}
