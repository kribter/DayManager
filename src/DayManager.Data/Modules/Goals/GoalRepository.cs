using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Data.Modules.Schedule;

namespace DayManager.Data.Modules.Goals;

/// <summary>
/// 目标（2026-12-20 第二刀）的读写。
///
/// 【为什么目标本体还是 projects 表】
/// 设计稿定了：目标复用旧 Project（Name / Description / TargetDate / Status），旧 9 个项目还在。
/// 路标 / 已走过 / 下一段存进 projects 新增的 4 列（JSON 旁路），不新建表、不删旧阶段数据。
/// 这个仓储就是「Project 的四列」和「Goal 域模型」之间唯一的翻译层：
/// 界面、AI 工具、撤销快照都只认 Goal，不直接碰 JSON 字符串。
///
/// 【和旧 ProjectRepository 的关系】
/// 旧大任务页 / AI 视野还在用 ProjectRepository（它只看 Name/Description/TargetDate/Status）。
/// 这边写入的 Status 也包含新值 Achieved=2——旧页面按 Archived 过滤时不会看到已达成目标，
/// 这是预期：已达成只属于目标页。
/// </summary>
public sealed class GoalRepository
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ItemRepository _items;

    public GoalRepository(IDbContextFactory<AppDbContext> dbFactory, ItemRepository items)
    {
        _dbFactory = dbFactory;
        _items = items;
    }

    /// <summary>
    /// 全部目标（不含软删）。
    ///
    /// 排序：进行中在前（离截止日近的在前，没定截止的垫底，再按创建先后）；
    /// 然后先放下、已达成（各自按最近动过倒序）。目标页自己再按状态分组，
    /// 这里给一个稳定顺序，AI 查询和界面都不会每次刷新换一个样。
    /// </summary>
    public async Task<List<Goal>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var projects = await db.Projects.AsNoTracking().ToListAsync(ct);

        var active = projects
            .Where(p => p.Status == ProjectStatus.Active)
            .OrderBy(p => p.TargetDate ?? DateTimeOffset.MaxValue)
            .ThenBy(p => p.CreatedAt);
        var archived = projects
            .Where(p => p.Status == ProjectStatus.Archived)
            .OrderByDescending(p => p.UpdatedAt);
        var achieved = projects
            .Where(p => p.Status == ProjectStatus.Achieved)
            .OrderByDescending(p => p.UpdatedAt);
        // 枚举里只有三个值；留这个兜底是为了将来加状态时不会悄悄把数据从列表里弄丢。
        var other = projects
            .Where(p => p.Status is not (ProjectStatus.Active or ProjectStatus.Archived or ProjectStatus.Achieved))
            .OrderByDescending(p => p.UpdatedAt);

        return active.Concat(archived).Concat(achieved).Concat(other)
            .Select(Goal.FromProject)
            .ToList();
    }

    /// <summary>按 Id 取一个目标；不存在或已软删 → null。</summary>
    public async Task<Goal?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return project is null ? null : Goal.FromProject(project);
    }

    /// <summary>
    /// 新建目标：Active、可以带路标和第一段下一段。
    ///
    /// 新建时路标若有 Done=true 而没给 DoneAt，补 now（界面允许直接录入「已经在途」的目标）；
    /// 空 id 的路标当场生成 Guid，重复 id 也换成新 Guid（新目标里不该有共用 id 的两站）。
    /// </summary>
    public async Task<Goal> CreateAsync(string name, string? why, DateTimeOffset? deadline,
        IReadOnlyList<GoalMilestone>? milestones = null, GoalNextStep? nextStep = null, CancellationToken ct = default)
    {
        var cleanName = name?.Trim() ?? string.Empty;
        if (cleanName.Length == 0)
        {
            throw new ArgumentException("目标名称不能为空", nameof(name));
        }

        var now = DateTimeOffset.Now;

        var normalizedMilestones = new List<GoalMilestone>();
        var seenIds = new HashSet<Guid>();
        if (milestones is not null)
        {
            foreach (var m in milestones)
            {
                var title = (m.Title ?? string.Empty).Trim();
                if (title.Length == 0)
                {
                    throw new ArgumentException("路标标题不能为空", nameof(milestones));
                }

                var id = m.Id == Guid.Empty || !seenIds.Add(m.Id) ? Guid.NewGuid() : m.Id;
                seenIds.Add(id);

                var done = m.Done;
                normalizedMilestones.Add(new GoalMilestone
                {
                    Id = id,
                    Title = title,
                    Done = done,
                    DoneAt = done ? (m.DoneAt ?? now) : null
                });
            }
        }

        var project = new Project
        {
            Name = cleanName,
            Description = string.IsNullOrWhiteSpace(why) ? null : why.Trim(),
            TargetDate = deadline,
            Status = ProjectStatus.Active,
            GoalMilestonesJson = GoalJson.SerializeMilestones(normalizedMilestones),
            GoalWalkedJson = null,
            GoalNextStepJson = GoalJson.SerializeNextStep(nextStep),
            GoalNextStepItemId = null
        };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);

        return Goal.FromProject(project);
    }

    /// <summary>改名。空名抛 ArgumentException（不静默保留旧名，免得调用方以为改了）。</summary>
    public async Task<Goal?> RenameAsync(Guid id, string name, CancellationToken ct = default)
    {
        var cleanName = name?.Trim() ?? string.Empty;
        if (cleanName.Length == 0)
        {
            throw new ArgumentException("目标名称不能为空", nameof(name));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        project.Name = cleanName;
        await db.SaveChangesAsync(ct);
        return Goal.FromProject(project);
    }

    /// <summary>改「为什么 / 终点」。null / 空白 → 清空（存 null）。</summary>
    public async Task<Goal?> SetWhyAsync(Guid id, string? why, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        project.Description = string.IsNullOrWhiteSpace(why) ? null : why.Trim();
        await db.SaveChangesAsync(ct);
        return Goal.FromProject(project);
    }

    /// <summary>改截止时间。null → 清空（没定截止日）。</summary>
    public async Task<Goal?> SetDeadlineAsync(Guid id, DateTimeOffset? deadline, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        project.TargetDate = deadline;
        await db.SaveChangesAsync(ct);
        return Goal.FromProject(project);
    }

    /// <summary>改状态：Active 进行中 / Archived 先放下 / Achieved 已达成。</summary>
    public async Task<Goal?> SetStatusAsync(Guid id, ProjectStatus status, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        project.Status = status;
        await db.SaveChangesAsync(ct);
        return Goal.FromProject(project);
    }

    /// <summary>
    /// 全量替换路标并重排。
    ///
    /// 【按 Id 匹配的规则】
    ///   - 带 id 且原来有：沿用原 Done / DoneAt；传入 Done=true 且原来 DoneAt 为空 → 补 now；
    ///     传入 Done=false 覆盖原来 true（允许取消点亮，DoneAt 随之为空）。
    ///   - 空 id / 不认识的 id：当新增（仓库层不拒绝未知 id；AI 工具层会先拦「编造的 id」）。
    ///   - 原来的路标没出现在新列表里：若它已完成，追加进 Walked（Kind="milestone"，DoneAt=原 DoneAt??now），
    ///     不抹掉已经走到的地方；没完成的直接消失。
    /// </summary>
    public async Task<Goal?> SetMilestonesAsync(Guid id, IReadOnlyList<GoalMilestone> milestones,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(milestones);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        var now = DateTimeOffset.Now;
        var old = GoalJson.ParseMilestones(project.GoalMilestonesJson);
        var oldById = old.Where(m => m.Id != Guid.Empty).GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
        var walked = GoalJson.ParseWalked(project.GoalWalkedJson);

        var next = new List<GoalMilestone>();
        var seen = new HashSet<Guid>();

        foreach (var m in milestones)
        {
            var title = (m.Title ?? string.Empty).Trim();
            if (title.Length == 0)
            {
                throw new ArgumentException("路标标题不能为空", nameof(milestones));
            }

            Guid milestoneId;
            if (m.Id != Guid.Empty && seen.Add(m.Id))
            {
                milestoneId = m.Id;
            }
            else
            {
                // 空 id（新增）或重复 id：给一个全新的，避免两站共用一个 key 让界面高亮错位。
                do
                {
                    milestoneId = Guid.NewGuid();
                } while (seen.Contains(milestoneId) || oldById.ContainsKey(milestoneId));

                seen.Add(milestoneId);
            }

            oldById.TryGetValue(milestoneId, out var existing);

            // 传入的 Done 是「最终状态」：没有沿用语义（AiAction 的 done 可空由 GoalTools 先折算）。
            var done = m.Done;
            DateTimeOffset? doneAt = done
                ? (existing?.DoneAt ?? m.DoneAt ?? now)
                : null;

            next.Add(new GoalMilestone
            {
                Id = milestoneId,
                Title = title,
                Done = done,
                DoneAt = doneAt
            });
        }

        // 被移出地图、但曾经点亮过的路标 → 记入已走过（「只改未来，不抹过去」）。
        foreach (var o in old)
        {
            if (o.Done && next.All(x => x.Id != o.Id))
            {
                walked.Add(new GoalWalkedStep
                {
                    Id = Guid.NewGuid(),
                    Title = o.Title,
                    Kind = GoalWalkedStep.MilestoneKind,
                    DoneAt = o.DoneAt ?? now
                });
            }
        }

        project.GoalMilestonesJson = GoalJson.SerializeMilestones(next);
        project.GoalWalkedJson = GoalJson.SerializeWalked(walked);
        await db.SaveChangesAsync(ct);
        return Goal.FromProject(project);
    }

    /// <summary>
    /// 换 / 清下一段。
    ///
    /// null（或空白标题）→ 清掉下一段与已排链接；已排的那条日程不删，仍是普通日程。
    /// 标题变了 → 清 NextStepItemId（旧日程留在原地，不再挂在目标上）；标题没变则保留链接。
    /// </summary>
    public async Task<Goal?> SetNextStepAsync(Guid id, GoalNextStep? nextStep, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        if (nextStep is null || string.IsNullOrWhiteSpace(nextStep.Title))
        {
            project.GoalNextStepJson = null;
            project.GoalNextStepItemId = null;
            await db.SaveChangesAsync(ct);
            return Goal.FromProject(project);
        }

        var old = GoalJson.ParseNextStep(project.GoalNextStepJson);
        var newTitle = nextStep.Title.Trim();
        if (!string.Equals(old?.Title ?? string.Empty, newTitle, StringComparison.Ordinal))
        {
            project.GoalNextStepItemId = null;
        }

        project.GoalNextStepJson = GoalJson.SerializeNextStep(nextStep);
        await db.SaveChangesAsync(ct);
        return Goal.FromProject(project);
    }

    /// <summary>
    /// 把下一段和一条已存在的日程挂上（目标页「排到…」走 ItemEditPage 新建后回调这里）。
    /// 只改链接，不碰那条日程的内容。
    /// </summary>
    public async Task<Goal?> LinkNextStepItemAsync(Guid id, Guid itemId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        project.GoalNextStepItemId = itemId;
        await db.SaveChangesAsync(ct);
        return Goal.FromProject(project);
    }

    /// <summary>
    /// 把下一段排成一条普通日程（ProjectId = 目标 Id）。
    ///
    /// 【复用已有日程还是新建】
    /// 已有挂着且还没做完（Pending / InProgress）的日程 → 改期那一条（不制造重复条目）；
    /// 否则（没排过 / 旧日程已删 / 已完成 / 已放弃 / 已跳过）→ 新建一条，旧日程原样保留。
    ///
    /// 【有 time / 没 time 的形态】
    /// 有 time → 定点（StartAt = 那天那个时刻，DueAt = null）；没 time → 定日（StartAt = null，DueAt = 当天最后一刻）。
    /// 两种都进今日清单；带 time 的到点提醒，无 time 的是全天条目。
    ///
    /// 返回挂上的 itemId；目标不存在或没有下一段 → null。
    /// </summary>
    public async Task<Guid?> ScheduleNextStepAsync(Guid id, DateOnly day, TimeSpan? time, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        var nextStep = GoalJson.ParseNextStep(project.GoalNextStepJson);
        if (nextStep is null)
        {
            return null;
        }

        // 只有在「挂着且还没做完」时才复用；其余情况都新建一条。
        Item? existing = null;
        if (project.GoalNextStepItemId is { } linkedId)
        {
            existing = await db.Items.FirstOrDefaultAsync(x => x.Id == linkedId, ct);
        }

        var reusable = existing is not null
                       && existing.Status is ItemStatus.Pending or ItemStatus.InProgress;

        if (reusable)
        {
            // 标题 / 备注 / 估时跟着「下一段」走；优先级保留用户原来给那条日程设的。
            var updated = await _items.UpdateDetailsAsync(
                existing!.Id, nextStep.Title, nextStep.Notes, nextStep.EstimateMinutes, existing.Priority, ct);
            reusable = updated is not null;
        }

        if (reusable)
        {
            // 形态与截止时刻的口径统一交给 SaveScheduleAsync，不在这里另抄一套。
            var saved = await _items.SaveScheduleAsync(
                existing!.Id, day, time, endTime: null,
                shape: time is null ? ItemShape.DayTask : ItemShape.Timed,
                daily: false, rrule: null, ct: ct);
            reusable = saved is not null;
        }

        if (reusable)
        {
            project.GoalNextStepItemId = existing!.Id;
            await db.SaveChangesAsync(ct);
            return existing.Id;
        }

        // 新建：startAt 有值 = 定点；没 time = 定日（DueAt = 当天最后一刻，保证进那天的清单）。
        var startAt = time is null ? (DateTimeOffset?)null : DateHelper.StartOfDay(day).Add(time.Value);
        var dueAt = time is null ? DateHelper.EndOfDay(day) : (DateTimeOffset?)null;

        var created = await _items.AddAsync(
            nextStep.Title, startAt: startAt, dueAt: dueAt, projectId: project.Id, ct: ct,
            shape: time is null ? ItemShape.DayTask : ItemShape.Timed,
            completionMode: CompletionMode.Once,
            verdictMode: VerdictMode.Judged);

        // AddAsync 只写标题和时间；备注 / 估时在这里补（否则下一段卡上写着「约 25 分钟」，日程里却是空的）。
        await _items.UpdateDetailsAsync(
            created.Id, nextStep.Title, nextStep.Notes, nextStep.EstimateMinutes, Priority.Normal, ct);

        project.GoalNextStepItemId = created.Id;
        await db.SaveChangesAsync(ct);
        return created.Id;
    }

    /// <summary>
    /// 「做完了」：下一段记进已走过（Kind="step"），清掉下一段与链接；
    /// 若挂着一条 Pending / InProgress 的日程，也把它勾完成（走 ItemRepository.ToggleDoneAsync，
    /// 计时结算 / 完成时刻那套逻辑不在目标这边重写）。
    ///
    /// 目标不存在 → null；目标存在但没有下一段 → 原样返回（不改任何东西）。
    /// </summary>
    public async Task<Goal?> CompleteNextStepAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        var nextStep = GoalJson.ParseNextStep(project.GoalNextStepJson);
        if (nextStep is null)
        {
            return Goal.FromProject(project);
        }

        var now = DateTimeOffset.Now;
        var walked = GoalJson.ParseWalked(project.GoalWalkedJson);
        walked.Add(new GoalWalkedStep
        {
            Id = Guid.NewGuid(),
            Title = nextStep.Title,
            Kind = GoalWalkedStep.StepKind,
            DoneAt = now
        });

        var linkedItemId = project.GoalNextStepItemId;
        project.GoalWalkedJson = GoalJson.SerializeWalked(walked);
        project.GoalNextStepJson = null;
        project.GoalNextStepItemId = null;
        await db.SaveChangesAsync(ct);

        // 勾日程放在目标落库之后：先让「下一段已记入已走过」成立，再同步日程状态。
        // 只勾 Pending / InProgress：ToggleDoneAsync 对 Done 是「取消完成」，绝不能误触。
        if (linkedItemId is { } itemId)
        {
            var item = await _items.GetByIdAsync(itemId, ct);
            if (item is not null && item.Status is ItemStatus.Pending or ItemStatus.InProgress)
            {
                await _items.ToggleDoneAsync(itemId, ct);
            }
        }

        return Goal.FromProject(project);
    }

    /// <summary>
    /// 某条 Item 被勾完成时调用：找 Active 且 NextStepItemId == itemId 的目标，
    /// 自动把它的下一段记进已走过并清掉下一段 / 链接；返回改前 / 改后（给 ActionLog 用）。
    ///
    /// 【写进 walked 的不只是标题】
    /// 带 SourceItemId = 来源日程、RestoreNextStep = 被清掉的下一段原样快照（标题 / 说明 / 预计分钟）。
    /// 取消勾完成时 <see cref="OnItemUncompletedAsync"/> 靠这两样把目标退回勾之前的样子（P2-1）；
    /// 手动「做完了」（<see cref="CompleteNextStepAsync"/>）写的 walked 没有 SourceItemId，不会被回滚。
    ///
    /// 【为什么返回 before/after 而不是自己写日志】
    /// 调用方不同，日志归属不同：界面自己勾完成是用户操作，不该进 AI 的撤销栈；
    /// AI 的 set_status done 才需要写 ActionLog 并和 item 的改动共用一个撤销批次。
    /// 所以这里只动业务数据、把前后样子交出去，写不写日志由调用方定。
    /// 没有命中任何目标 → 空列表。
    /// </summary>
    public async Task<List<(Goal Before, Goal After)>> OnItemCompletedAsync(Guid itemId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var projects = await db.Projects
            .Where(x => x.Status == ProjectStatus.Active && x.GoalNextStepItemId == itemId)
            .ToListAsync(ct);

        if (projects.Count == 0)
        {
            return new List<(Goal Before, Goal After)>();
        }

        var now = DateTimeOffset.Now;
        var touched = new List<(Goal Before, Project Project)>();

        foreach (var project in projects)
        {
            var nextStep = GoalJson.ParseNextStep(project.GoalNextStepJson);
            if (nextStep is null)
            {
                // 只挂着 itemId、却没有下一段文本（数据异常 / 正被别的操作改）：没有可记的，不动它。
                continue;
            }

            var before = Goal.FromProject(project);
            var walked = GoalJson.ParseWalked(project.GoalWalkedJson);
            walked.Add(new GoalWalkedStep
            {
                Id = Guid.NewGuid(),
                Title = nextStep.Title,
                Kind = GoalWalkedStep.StepKind,
                DoneAt = now,
                SourceItemId = itemId,
                RestoreNextStep = nextStep
            });

            project.GoalWalkedJson = GoalJson.SerializeWalked(walked);
            project.GoalNextStepJson = null;
            project.GoalNextStepItemId = null;
            touched.Add((before, project));
        }

        if (touched.Count == 0)
        {
            return new List<(Goal Before, Goal After)>();
        }

        await db.SaveChangesAsync(ct);

        // SaveChanges 之后 UpdatedAt 才是最终值，after 在这里现取。
        return touched.Select(x => (x.Before, Goal.FromProject(x.Project))).ToList();
    }

    /// <summary>
    /// 某条 Item 被取消完成时调用（P2-1）：把勾完成时自动推进出去的那一步收回来。
    ///
    /// 【什么时候才算「撤销那次自动推进」】
    ///   - 只找 Active 目标；先放下 / 已达成不碰。
    ///   - 只认「最近一条已走过」：它必须是自动推进写进去的 step（Kind="step"、SourceItemId == itemId、
    ///     带下一段快照）。之后又记了别的已走过（手动「做完了」/ 又自动推进了下一段）→ 目标已经往前走，
    ///     取消一条旧日程的完成不能把目标拖回过去，不动。
    ///   - 目标现在已经有新的下一段（用户 / AI 已经重新拆了一段）→ 不拿旧快照覆盖新计划，不动。
    ///
    /// 【命中时改什么】
    /// 删掉那条 walked step；把 NextStep 的标题 / 说明 / 预计分钟按快照恢复；
    /// NextStepItemId 挂回这条日程（回到勾之前的状态：再勾完成能再次自动推进，也不会被「排到…」当成没排过）。
    /// 手动「做完了」（<see cref="CompleteNextStepAsync"/>）写的 walked step 没有 SourceItemId，
    /// 被移出地图的已完成路标 Kind="milestone" 也没有 → 永远不会被这里回滚。
    /// 没有命中 → 空列表（调用方不需要自己判断）。
    /// </summary>
    public async Task<List<(Goal Before, Goal After)>> OnItemUncompletedAsync(Guid itemId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var projects = await db.Projects
            .Where(x => x.Status == ProjectStatus.Active)
            .ToListAsync(ct);

        var touched = new List<(Goal Before, Project Project)>();

        foreach (var project in projects)
        {
            var walked = GoalJson.ParseWalked(project.GoalWalkedJson);
            if (walked.Count == 0)
            {
                continue;
            }

            var last = walked[^1];
            if (last.SourceItemId != itemId
                || last.Kind != GoalWalkedStep.StepKind
                || last.RestoreNextStep is null)
            {
                continue;
            }

            // 已经有新的下一段了：用户 / AI 在勾完成之后重新拆了一段，不能拿旧快照把它盖掉。
            if (GoalJson.ParseNextStep(project.GoalNextStepJson) is not null)
            {
                continue;
            }

            var before = Goal.FromProject(project);
            walked.RemoveAt(walked.Count - 1);
            project.GoalWalkedJson = GoalJson.SerializeWalked(walked);
            project.GoalNextStepJson = GoalJson.SerializeNextStep(last.RestoreNextStep);
            project.GoalNextStepItemId = itemId;
            touched.Add((before, project));
        }

        if (touched.Count == 0)
        {
            return new List<(Goal Before, Goal After)>();
        }

        await db.SaveChangesAsync(ct);

        return touched.Select(x => (x.Before, Goal.FromProject(x.Project))).ToList();
    }

    /// <summary>
    /// 软删目标（DeletedAt=now）。挂着的日程一条都不动（不删、不置空 ProjectId）——
    /// 删除目标只是「这张地图不要了」，已经排进日历的事仍然是用户的事实。
    /// 返回删除后的 Goal（IsDeleted=true，供撤销快照的 afterJson 用）；目标不存在 → null。
    /// </summary>
    public async Task<Goal?> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null)
        {
            return null;
        }

        project.DeletedAt = DateTimeOffset.Now;
        await db.SaveChangesAsync(ct);
        return Goal.FromProject(project);
    }
}
