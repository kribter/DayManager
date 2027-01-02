using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;

namespace DayManager.Api.Modules.Schedule;

/// <summary>
/// ItemTools 的一部分（create_item：与编辑弹窗等价的新建，不含项目 / 阶段 / 计时）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemTools
{
    /// <summary>备注上限，和界面那边一致（4000）：超长的备注在卡片上只显示一行摘要，
    /// 但点开要能看全，所以留着不截。这里只防模型一次塞进来几万字把库撑坏。</summary>
    private const int MaxNotesLength = 4000;

    /// <summary>「最小启动步骤」上限，与仓储 / AppDbContext 的 HasMaxLength 保持一致。</summary>
    private const int MaxMinimalStepLength = 500;

    private async Task<(ActionOutcome, Item?)> CreateAsync(AiAction action, CancellationToken ct)
    {
        const string op = "create_item";

        var title = action.Title?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            return (Fail(op, "没给标题，建不出来。"), null);
        }

        var hasDate = !string.IsNullOrWhiteSpace(action.Date);
        var hasDueDate = !string.IsNullOrWhiteSpace(action.DueDate);
        var hasTime = !string.IsNullOrWhiteSpace(action.Time);
        var hasRepeat = !string.IsNullOrWhiteSpace(action.Repeat);

        // 【Phase 1.5 · W2 三类时间分离】
        // 允许同时传 date + dueDate：表示「排在 date 这天动手（可带开始时刻/本次投入），截止于 dueDate」。
        // 只传 dueDate = 只有截止日（常驻带）；只传 date = 安排在某天。
        var isScheduledWithDeadline = hasDate && hasDueDate;

        // 只有截止日（无排期日）的事不进每天实例链，设重复没有意义，形态也冲突——明确报错。
        if (!isScheduledWithDeadline && hasDueDate && hasRepeat)
        {
            return (Fail(op, "只有截止日的事不能同时设重复。"), null);
        }

        // 不判成败的待遇只对普通待办有意义；纯截止日的事本来就不算今天该做完。
        if (!isScheduledWithDeadline && hasDueDate && action.NoVerdict == true)
        {
            return (Fail(op, "只有截止日的事不能设不判成败。"), null);
        }

        // 【dueDate 写了却解析不了，就明确报错让它重给】
        // 绝不悄悄退化成「加到今天」——那会把一件悬着的事变成今天的欠账。
        DateOnly? dueDay = null;
        if (hasDueDate)
        {
            dueDay = ParseDate(action.DueDate);
            if (dueDay is null)
            {
                return (Fail(op, $"截止日「{action.DueDate!.Trim()}」看不懂，要写成 yyyy-MM-dd。"), null);
            }
        }

        // date 同理：给了但看不懂，不能静默变成今天。
        DateOnly? givenDay = null;
        if (hasDate)
        {
            givenDay = ParseDate(action.Date);
            if (givenDay is null)
            {
                return (Fail(op, $"日期「{action.Date!.Trim()}」看不懂，要写成 yyyy-MM-dd。"), null);
            }
        }

        // 【time 解析不出必须明确报错】
        // 旧版静默忽略是坏习惯：用户明确说了几点，建出来的那条却没有时间，而且没有任何报错。
        TimeSpan? time = null;
        if (hasTime)
        {
            time = ParseTime(action.Time);
            if (time is null)
            {
                return (Fail(op, $"时间「{action.Time!.Trim()}」看不懂，要写成 HH:mm。"), null);
            }
        }

        string? rrule = null;
        if (hasRepeat && !TryParseRepeat(action.Repeat, out rrule))
        {
            return (Fail(op, $"重复方式「{action.Repeat!.Trim()}」不认识。只能用：daily / workdays / weekend / none。"), null);
        }

        // 优先级只有 high 写高；给了 normal 也照写，保持和界面一致。
        Priority? priority = null;
        if (!string.IsNullOrWhiteSpace(action.Priority))
        {
            if (!TryParsePriority(action.Priority, out var parsedPriority))
            {
                return (Fail(op, $"优先级「{action.Priority!.Trim()}」不认识。只能用：high / normal。"), null);
            }

            priority = parsedPriority;
        }

        // 没说日期就是"今天"——而这个今天必须按日界算（日界 4 点时，凌晨 1 点还是昨天）。
        var day = givenDay
            ?? DayBoundary.Resolve(DateTimeOffset.Now, await _policy.GetDayStartHourAsync(ct));

        // 两条创建路径，形态各由入口写死，不让模型自己填：
        //   dueDate     → 定段（只有截止日，常驻带，不算今天该做完）
        //   date / time → 定日 / 定点（正经待办，可再叠重复与不判成败）
        // 旧的项目 / 阶段字段在这一刀一律忽略，不建项目 / 容器 / 父任务层级。
        Item created;
        if (dueDay is not null && !isScheduledWithDeadline)
        {
            created = await _items.AddDeadlineAsync(title, dueDay.Value, ct);
            if (time is not null)
            {
                // 截止日 + 具体时刻：DueAt 精确到那个时刻（不是排一个「到点开始」的日程）。
                created = (await _items.SetDeadlineWithTimeAsync(created.Id, dueDay.Value, time, ct))!;
            }
        }
        else
        {
            created = await _items.AddToDayAsync(title, day, time, ct: ct,
                completionMode: rrule is not null ? CompletionMode.PerOccurrence : null,
                verdictMode: action.NoVerdict == true ? VerdictMode.Never : null,
                rrule: rrule);
        }

        // 【落库后补字段：备注 / 预计 / 本次投入 / 截止日 / 第一步 / 优先级】
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var entity = await db.Items.FirstAsync(x => x.Id == created.Id, ct);

            if (isScheduledWithDeadline && dueDay is not null)
            {
                var dueLocal = dueDay.Value.ToDateTime(new TimeOnly(23, 59, 59));
                entity.DueAt = new DateTimeOffset(dueLocal, TimeZoneInfo.Local.GetUtcOffset(dueLocal));
            }

            if (action.Notes is not null)
            {
                var notes = action.Notes.Trim();
                entity.Notes = notes.Length == 0
                    ? null
                    : notes.Length > MaxNotesLength ? notes[..MaxNotesLength] : notes;
            }

            // 预计总用时：>0 才写；0 / 负数 / 不给都不写。
            if (action.EstimateMinutes is > 0)
            {
                entity.EstimateMinutes = action.EstimateMinutes;
            }

            // 本次投入分钟数（与总预计 EstimateMinutes、截止日 DueAt 分离；只知开始不瞎填 EndAt）
            if (action.SessionMinutes is > 0)
            {
                entity.DurationMinutes = action.SessionMinutes;
            }

            if (action.MinimalStep is not null)
            {
                var step = action.MinimalStep.Trim();
                entity.MinimalStep = step.Length == 0
                    ? null
                    : step.Length > MaxMinimalStepLength ? step[..MaxMinimalStepLength] : step;
            }

            if (priority is not null)
            {
                entity.Priority = priority.Value;
            }

            await db.SaveChangesAsync(ct);

            //
            // 【为什么必须重新读一次再返回】
            // 上面改的是这个 context 里的 entity，而手里这个 created 是 AddToDayAsync /
            // AddDeadlineAsync 返回的那一个——它还是改之前的样子（没有备注、没有估时）。
            // 外面会拿返回的 item 去拍 "after" 快照，快照因此和数据库对不上，
            // 撤销时会被判成"这条后来又被改过"。
            // 重新读一次，快照才等于最终落库的样子。
            //
            created = await db.Items.AsNoTracking().FirstAsync(x => x.Id == created.Id, ct);
        }

        //
        // 【结果文案也要把形态说开】
        // 这句话会回喂给模型（动作执行结果），它照着写 reply。
        // 要是截止日的事也说「加到 12-15」，模型下一句就会讲成
        // 「已经安排在 15 号了」——用户以为那天才需要面对，正是要防的误会。
        // 重复与不判成败也要说清，否则模型会把每天任务说成「已安排今天」、
        // 把不判成败的说成「今天该做完」——等于白建。
        //
        // 【时间格式】TimeSpan 的自定义格式里只有小写 hh（00–23，已经是 24 小时制；
        // DateTime 的 hh 才是 12 小时制），写大写 HH 会直接抛 FormatException。
        // 前面还要留一个空格——贴着日期写成 "10-3015:00" 看不出来那是几点。
        string what;
        if (dueDay is not null && !isScheduledWithDeadline)
        {
            what = $"{dueDay.Value:MM-dd}"
                   + (time is null ? string.Empty : " " + time.Value.ToString(@"hh\:mm"))
                   + " 截止（之前一直挂着、不算今天该做完）";
        }
        else
        {
            what = $"加到 {day:MM-dd}"
                   + (time is null ? string.Empty : " " + time.Value.ToString(@"hh\:mm"))
                   + (isScheduledWithDeadline && dueDay is not null ? $"（截止 {dueDay.Value:MM-dd}）" : string.Empty)
                   + (rrule is null ? string.Empty : $"（{RepeatLabel(rrule)}）")
                   + (action.NoVerdict == true ? "（不判成败）" : string.Empty);
        }

        return (Ok(op, created.Id, created.Title, $"已新建：{created.Title}，{what}"), created);
    }
}
