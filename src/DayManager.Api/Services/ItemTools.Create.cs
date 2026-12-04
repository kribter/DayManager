using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using DayManager.Data.Repositories;
using DayManager.Data.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Api.Services;

/// <summary>
/// ItemTools 的一部分（新建：拆解落库、按标题找父阶段 / 复用同名项目）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemTools
{
    private async Task<(ActionOutcome, Item?)> CreateAsync(AiAction action, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(action.Title))
        {
            return (Fail("create", "没给标题，建不出来。"), null);
        }

        // 【只有截止日的事走哪条路】
        // 用户说「12-15 交」而没说哪天动手 → AI 给 dueDate，不拆、不摊派、不落到某一天。
        // 这里刻意不猜：dueDate 写了却解析不了，就明确报错让它重给，
        // 绝不悄悄退化成「加到今天」——那会把一件悬着的事变成今天的欠账。
        var dueDay = ParseDate(action.DueDate);
        if (!string.IsNullOrWhiteSpace(action.DueDate) && dueDay is null)
        {
            return (Fail("create", $"截止日「{action.DueDate}」看不懂，要写成 yyyy-MM-dd。"), null);
        }

        // 「只有截止日」和「具体几点」是互斥的：给了钟点就说明它已经
        // 被安排在某一刻开始，不再属于「中间哪天做都行」那一类。
        // 同时给两样，说明模型没分清两种形态，报错比猜一个更不容易写坏数据。
        if (dueDay is not null && !string.IsNullOrWhiteSpace(action.Time))
        {
            return (Fail("create", "只有截止日的事不要再给 time；要定几点就改用 date + time。"), null);
        }

        // date 和 dueDate 是两种形态、二选一：同时给说明模型没分清，
        // 静默走 dueDate 会丢掉它本意的 date（用户看到的是错的形态），报错让它重说。
        if (dueDay is not null && !string.IsNullOrWhiteSpace(action.Date))
        {
            return (Fail("create", "date 和 dueDate 只能给一个，别同时给。"), null);
        }

        // 没说日期就是"今天"——而这个今天必须按日界算（日界 4 点时，凌晨 1 点还是昨天）。
        var day = ParseDate(action.Date)
            ?? DayManager.Core.Planning.DayBoundary.Resolve(
                DateTimeOffset.Now, await _policy.GetDayStartHourAsync(ct));
        var time = ParseTime(action.Time);

        // 阶段性目标不能同时是「只有截止日」：一个是不属于任何一天的壳，
        // 一个是挂在整段上的事，形态冲突。报错比猜一个更不容易写坏数据。
        if (action.IsStage == true && dueDay is not null)
        {
            return (Fail("create", "阶段性目标是容器，别同时给 dueDate；要定阶段截止日就用 date。"), null);
        }

        // 父任务按标题找，找不到明确报错。「不猜」是执行器的硬规矩：
        // 猜一个相近的标题，会把子任务挂到无关的事下面，而且界面上看不出来。
        Guid? parentTaskId = null;
        if (!string.IsNullOrWhiteSpace(action.ParentTitle))
        {
            parentTaskId = await ResolveParentTaskAsync(action.ParentTitle.Trim(), ct);
            if (parentTaskId is null)
            {
                return (Fail("create", $"找不到叫「{action.ParentTitle.Trim()}」的阶段性目标；先在同一批里建它，再挂子项。"), null);
            }
        }

        // 挂项目：同一件事拆出来的几条写同一个名字，就会归到同一个项目下。
        Guid? projectId = null;
        if (!string.IsNullOrWhiteSpace(action.Project))
        {
            projectId = await ResolveProjectAsync(
                action.Project.Trim(), ParseDate(action.ProjectTarget), ct);
        }

        // 【两种完成方式开关只给正经待办】
        // 定段（只有截止日）本来就不进分母、容器由子项汇总，各有自己的语义；
        // 混着给说明模型没分清，报错比悄悄忽略更容易被发现、也更不容易写坏数据。
        if ((action.RepeatsDaily == true || action.NoVerdict == true)
            && (action.IsStage == true || dueDay is not null))
        {
            return (Fail("create",
                "repeatsDaily / noVerdict 只能给普通待办；定段和容器不用这两个开关。"), null);
        }

        // 三条创建路径，形态各由入口写死，不让模型自己填：
        //   isStage        → 容器（ByChildren，不进今日清单 / 分母）
        //   dueDate        → 定段（只有截止日，常驻带）
        //   date / time    → 定日 / 定点（正经待办，可再叠两个完成方式开关）
        Item item;
        if (action.IsStage == true)
        {
            item = await _items.AddContainerAsync(action.Title.Trim(),
                ParseDate(action.Date), parentTaskId, projectId, ct);
        }
        else if (dueDay is not null)
        {
            item = await _items.AddDeadlineAsync(action.Title.Trim(), dueDay.Value, ct);
        }
        else
        {
            item = await _items.AddToDayAsync(action.Title.Trim(), day, time, ct: ct,
                completionMode: action.RepeatsDaily == true
                    ? CompletionMode.PerOccurrence : null,
                verdictMode: action.NoVerdict == true
                    ? VerdictMode.Never : null,
                parentTaskId: parentTaskId);
        }

        // AddToDayAsync 不支持带项目（它是给用户手动添加用的），
        // 所以项目归属、估时、备注都在这里补一次写。
        var notes = action.Notes?.Trim();
        if (action.EstimateMinutes is > 0 || projectId is not null || !string.IsNullOrEmpty(notes))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var entity = await db.Items.FirstAsync(x => x.Id == item.Id, ct);

            if (action.EstimateMinutes is > 0)
            {
                entity.EstimateMinutes = action.EstimateMinutes;
                item.EstimateMinutes = action.EstimateMinutes;
            }

            if (projectId is not null)
            {
                entity.ProjectId = projectId;
            }

            if (!string.IsNullOrEmpty(notes))
            {
                // 上限和界面那边一致（4000）：超长的备注在卡片上只显示一行摘要，
                // 但点开要能看全，所以留着不截。
                entity.Notes = notes.Length > 4000 ? notes[..4000] : notes;
            }

            await db.SaveChangesAsync(ct);

            //
            // 【为什么必须重新读一次再返回】
            // 上面改的是这个 context 里的 entity，而手里这个 item 是 AddToDayAsync
            // 返回的那一个——它还是改之前的样子（没有 ProjectId、没有估时）。
            // 外面会拿返回的 item 去拍 "after" 快照，快照因此和数据库对不上，
            // 撤销时会被判成"这条后来又被改过"。
            // 实测后果：刚建的 8 条一条都撤不掉，而且报错理由完全指不到这里。
            // 重新读一次，快照才等于最终落库的样子。
            //
            item = await db.Items.AsNoTracking().FirstAsync(x => x.Id == item.Id, ct);
        }

        //
        // 【为什么时间要用 HH 而不是 hh】
        // hh 是 12 小时制：15:00 会被显示成 "03:00"，下午的日程看着像凌晨三点。
        // 这里是给用户看的结果文字，不是给机器读的，必须保留 24 小时制。
        // 另外前面要留一个空格——贴着日期写成 "10-3015:00" 看不出来那是几点。
        //
        // 【结果文案也要把两种形态说开】
        // 这句话会回喂给模型（动作执行结果），它照着写 reply。
        // 要是截止日的事也说「加到 12-15」，模型下一句就会讲成
        // 「已经安排在 15 号了」——用户以为那天才需要面对，正是要防的误会。
        // 回喂给模型的这句要是漏了开关，它下一句 reply 就会把每日任务说成
        // 「已安排今天」、把不判成败的说成「今天该做完」——等于白建。
        var what = action.IsStage == true
            ? "建了一个阶段性目标（容器，进度按子项汇总）"
            : dueDay is not null
                ? $"{dueDay.Value:MM-dd} 截止，之前一直挂着、不算今天该做完"
                : $"加到 {day:MM-dd}" + (time is null ? "" : " " + time.Value.ToString(@"HH\:mm"))
                  + (action.RepeatsDaily == true ? "（每次各算一次，漏做当天封账）" : "")
                  + (action.NoVerdict == true ? "（不判成败，不算今天该做完）" : "");

        return (Ok("create", item.Id, item.Title,
            what
            + (action.ParentTitle is null ? "" : $"，挂在「{action.ParentTitle.Trim()}」下")
            + (action.Project is null ? "" : $"，归到「{action.Project.Trim()}」")), item);
    }

    /// <summary>
    /// 按标题找阶段性目标（容器）。只认 CompletionMode=ByChildren 的记录，
    /// 免得把一条普通待办当成父项，把层级挂歪。同名取最近建的那条。
    ///
    /// 【为什么按名字而不是 id】
    /// AI 一次输出的 actions 是平铺的，它看不到系统刚生成的 Guid。
    /// 让它用标题引用同批里先建的那条，是唯一不需要额外协议的办法；
    /// 执行器按数组顺序跑，先建的容器此时已落库，查得到。
    /// </summary>
    private async Task<Guid?> ResolveParentTaskAsync(string title, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        return await db.Items
            .Where(x => x.Title == title
                        && x.CompletionMode == CompletionMode.ByChildren
                        && x.Status != DayManager.Core.Enums.ItemStatus.Abandoned)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// 按名字找到或创建一个项目。
    ///
    /// 【为什么要复用同名项目，而不是每次新建一个】
    /// 用户可能分两次说"开题报告"——第一次拆了三天，过两天又说"再加两章"。
    /// 每次都新建的话，大任务页上会出现两个同名项目，
    /// 每个都显示"完成 3/5"，没有一个是对的。
    /// 复用之后第二次拆出来的任务自动并进原来那个，进度才是真的。
    ///
    /// 【为什么不缓存名字到 id 的映射】
    /// 本类是单例，缓存会跨请求存活。万一项目在两次请求之间被归档了，
    /// 缓存会把新任务挂到一个已归档的项目上——
    /// 于是任务建好了，大任务页上却看不见它，而且没有任何报错。
    /// 每次查库，一个人用的数据量，这点开销换掉一整类静默错误，值。
    /// </summary>
    private async Task<Guid> ResolveProjectAsync(string name, DateOnly? target, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var existing = await db.Projects
            .Where(p => p.Status == ProjectStatus.Active && p.Name == name)
            .OrderBy(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (existing is not null)
        {
            // 后面再给的截止日也要生效：分两次拆的时候，
            // 第二次往往才知道整件事什么时候必须做完。
            // 走仓储方法而不是直接改字段，是因为"当天最后一刻"这条规则
            // 只有仓储里那份实现知道（DateHelper 是 Data 层内部的，这里够不着）。
            if (target is not null && existing.TargetDate is null)
            {
                await _projects.SetTargetDateAsync(existing.Id, target, ct);
            }

            return existing.Id;
        }

        var created = await _projects.CreateAsync(name, target, ct);
        return created.Id;
    }

}
