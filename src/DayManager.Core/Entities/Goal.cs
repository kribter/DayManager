using System.Text.Json;
using System.Text.Json.Serialization;
using DayManager.Core.Enums;

namespace DayManager.Core.Entities;

/// <summary>
/// 目标的一条路标（粗阶段）：「定题 → 查文献 → 写提纲 → 初稿 → 定稿」里的一站。
///
/// 【为什么存成 Goal 里的 JSON 而不是新建一张表】
/// 目标本体复用旧 Project（旧 9 个项目还在），路标 / 已走过 / 下一段是这一刀新加的东西。
/// 新建三张表要配套迁移、外键、级联、仓储，收益却只有"能按路标查询"——
/// 而我们从来不会按路标查，只会把整张目标卡读出来。JSON 旁路存进 projects 的 4 个新列，
/// 旧数据一行不动、旧阶段/拆解数据不删，是这一刀代价最小的落法。
/// </summary>
public sealed class GoalMilestone
{
    /// <summary>路标 id。重排 / 改路标时靠它认出「这是原来那一站」，从而保留已完成状态。</summary>
    public Guid Id { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>这一站到了吗。点亮后不再靠百分比，只看哪几站被勾了。</summary>
    public bool Done { get; set; }

    /// <summary>点亮时刻。取消点亮时清掉；重新点亮时重新记。</summary>
    public DateTimeOffset? DoneAt { get; set; }
}

/// <summary>
/// 「已走过」里的一条：做过的一段（step），或从路标里删掉但曾经点亮的站点（milestone）。
///
/// 【为什么删掉一个已完成路标不能直接抹掉】
/// 设计三条原则第一条是「只改未来，不抹过去」：地图可以重排，但已经走到的地方要留下记录。
/// 所以被删掉的已完成路标不消失，转成一条 Kind="milestone" 的已走过记录。
///
/// 【自动推进与取消勾回滚（P2-1）】
/// 勾完成「下一段」挂着的那条日程时，仓储会把这一段追加进来、清掉下一段；
/// 为了取消勾完成时能把目标退回原样，这条自动写入的 step 会带上来源日程（SourceItemId）
/// 和被清掉的下一段快照（RestoreNextStep）。手动「做完了」/ 被移出的已完成路标没有来源日程，
/// 因此永远不会被取消勾回滚。这三个字段都在 JSON 里，可空、不用迁移；旧数据读出来是 null。
/// </summary>
public sealed class GoalWalkedStep
{
    public const string StepKind = "step";
    public const string MilestoneKind = "milestone";

    public Guid Id { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>"step" = 做完的下一段；"milestone" = 被移出地图的已完成路标。</summary>
    public string Kind { get; set; } = StepKind;

    public DateTimeOffset? DoneAt { get; set; }

    /// <summary>
    /// 自动推进时来源的那条日程 Id（勾完成挂着下一段的日程 → 写 walked）。
    /// 取消勾完成时靠它认出「这条已走过是哪次自动推进写的」；手动「做完了」/ 被移出的路标 → null。
    /// </summary>
    public Guid? SourceItemId { get; set; }

    /// <summary>
    /// 自动推进时被清掉的「下一段」原样快照（标题 / 说明 / 预计分钟）。
    /// 取消勾完成时用它把下一段恢复回去；只有自动推进写入的 step 才有。
    /// </summary>
    public GoalNextStep? RestoreNextStep { get; set; }
}

/// <summary>
/// 目标的「下一段」：一个具体、能开始的小步（建议 20–40 分钟）。
///
/// 【为什么只存一个，而不是列全流程】
/// 设计稿明确「未来阶段只有名字、不列步骤清单」：拆太远会变成一张永远完不成的计划表。
/// 所以只留眼前这一段；做完再拆下一段（滚动拆解）。
/// </summary>
public sealed class GoalNextStep
{
    public string Title { get; set; } = string.Empty;

    /// <summary>补充说明：从哪开始、做到什么程度。</summary>
    public string? Notes { get; set; }

    /// <summary>预计分钟数。可空；有值时给「排到…」的日程做估时。</summary>
    public int? EstimateMinutes { get; set; }
}

/// <summary>
/// 目标（2026-12-20 第二刀）：一件跨天大事的「路标 + 下一段 + 已走过」。
///
/// 【为什么目标本体还是 Project】
/// 旧「大任务」的项目数据（9 个）还在库里，复用 Project 意味着旧数据一个字段都不用动；
/// 旧的阶段 / 拆解数据不删、不要求展示。目标只额外用 4 列：路标 / 已走过 / 下一段 / 下一段挂的日程。
///
/// 【和目标页的关系】
/// 这是一个「算好给你」的域模型：路标 / 已走过 / 下一段已经解析成对象，进度是算出来的，
/// 界面和 AI 工具都不用再碰 JSON 字符串。存储细节（Project 的四列）留在 Data 层。
/// </summary>
public sealed class Goal
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>「为什么 / 终点」一句（复用 Project.Description）。</summary>
    public string? Why { get; set; }

    /// <summary>目标 DDL（复用 Project.TargetDate）。无具体时刻 = 当天 23:59:59.999（本地）。</summary>
    public DateTimeOffset? Deadline { get; set; }

    public ProjectStatus Status { get; set; } = ProjectStatus.Active;

    public List<GoalMilestone> Milestones { get; set; } = new();

    public List<GoalWalkedStep> Walked { get; set; } = new();

    public GoalNextStep? NextStep { get; set; }

    /// <summary>下一段排进日程后挂的那条 Item。没排 / 标题变了 / 下一段清了 → null。</summary>
    public Guid? NextStepItemId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// 被软删了吗。
    ///
    /// 【域模型为什么也要带这个】
    /// 目标领域字段里没有 DeletedAt（只有 Project 有），但撤销快照必须能区分
    /// 「删除前」和「删除后」——否则撤销删除时冲突检测会把墓碑当成正常目标。
    /// 所以读取时把它翻成一个布尔带出来，和 ItemSnapshot 的 IsDeleted 同一个角色。
    /// 普通列表 / 详情拿到的都是 false，只有 DeleteAsync 的返回值是 true。
    /// </summary>
    public bool IsDeleted { get; set; }

    /// <summary>已点亮的路标数。</summary>
    public int DoneMilestoneCount => Milestones.Count(m => m.Done);

    /// <summary>路标总数。0 表示旧目标 / 还没拆路标。</summary>
    public int TotalMilestones => Milestones.Count;

    /// <summary>
    /// 「你在这」：第一个未完成路标的下标 + 1；全部完成 = 总数；没有路标 = 0。
    ///
    /// 【为什么用 1 起算、没有路标给 0】
    /// 界面写「第 3 / 5 站」；0 个路标时界面整行不显示，给 0 比给 1 更不容易被误读成「第一站」。
    /// </summary>
    public int CurrentStop
    {
        get
        {
            if (Milestones.Count == 0)
            {
                return 0;
            }

            var firstOpen = Milestones.FindIndex(m => !m.Done);
            return firstOpen < 0 ? Milestones.Count : firstOpen + 1;
        }
    }

    /// <summary>从存储实体（Project）拼出域模型。JSON 列损坏时按空处理，不让一条脏数据把整页打崩。</summary>
    public static Goal FromProject(Project project) => new()
    {
        Id = project.Id,
        Name = project.Name,
        Why = project.Description,
        Deadline = project.TargetDate,
        Status = project.Status,
        Milestones = GoalJson.ParseMilestones(project.GoalMilestonesJson),
        Walked = GoalJson.ParseWalked(project.GoalWalkedJson),
        NextStep = GoalJson.ParseNextStep(project.GoalNextStepJson),
        NextStepItemId = project.GoalNextStepItemId,
        CreatedAt = project.CreatedAt,
        UpdatedAt = project.UpdatedAt,
        IsDeleted = project.DeletedAt != null
    };
}

/// <summary>
/// 目标状态的中文显示名。全局唯一一份（和 ItemStatusDisplay 同一个思路）。
/// </summary>
public static class GoalStatusDisplay
{
    public static string ToDisplayName(this ProjectStatus status) => status switch
    {
        ProjectStatus.Active => "进行中",
        ProjectStatus.Archived => "先放下",
        ProjectStatus.Achieved => "已达成",
        _ => status.ToString()
    };
}

/// <summary>
/// 目标三列 JSON 的唯一读写口径（路标 / 已走过 / 下一段）。
///
/// 【为什么集中在这里、不用默认序列化】
/// 同一份数据会被三个地方读：目标页、AI 查询、撤销快照。三处各自序列化，哪怕只差一个
/// 空字段写不写、时间精度、字段大小写，撤销的冲突检测就会永远不相等——撤销悄悄失效。
/// 所以只有这一套选项：camelCase、null 省略、ISO 8601；读写都从这里走。
///
/// 【空集合为什么写回 null】
/// 旧项目的这些列是 null；如果空路标存成 "[]"、快照又写 null，撤销前后就会对不上。
/// 统一成「空 = null」，读时 null 也当空列表，两个方向都稳定。
/// </summary>
public static class GoalJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // ---------- 路标 ----------

    public static string? SerializeMilestones(IReadOnlyList<GoalMilestone>? milestones)
    {
        if (milestones is null || milestones.Count == 0)
        {
            return null;
        }

        // 先归一化再写：标题去首尾空白；没点亮就不该带 DoneAt（否则取消点亮还会留下旧时刻）。
        var canonical = milestones.Select(m => new GoalMilestone
        {
            Id = m.Id,
            Title = (m.Title ?? string.Empty).Trim(),
            Done = m.Done,
            DoneAt = m.Done ? m.DoneAt : null
        }).ToList();

        return JsonSerializer.Serialize(canonical, Options);
    }

    public static List<GoalMilestone> ParseMilestones(string? json)
    {
        var list = ParseList<GoalMilestone>(json);
        foreach (var m in list)
        {
            m.Title ??= string.Empty;
            if (!m.Done)
            {
                m.DoneAt = null;
            }
        }

        return list;
    }

    // ---------- 已走过 ----------

    public static string? SerializeWalked(IReadOnlyList<GoalWalkedStep>? walked)
    {
        if (walked is null || walked.Count == 0)
        {
            return null;
        }

        var canonical = walked.Select(w => new GoalWalkedStep
        {
            Id = w.Id,
            Title = (w.Title ?? string.Empty).Trim(),
            Kind = NormalizeKind(w.Kind),
            DoneAt = w.DoneAt,
            SourceItemId = w.SourceItemId,
            RestoreNextStep = NormalizeRestoreNextStep(w.RestoreNextStep)
        }).ToList();

        return JsonSerializer.Serialize(canonical, Options);
    }

    public static List<GoalWalkedStep> ParseWalked(string? json)
    {
        var list = ParseList<GoalWalkedStep>(json);
        foreach (var w in list)
        {
            w.Title ??= string.Empty;
            w.Kind = NormalizeKind(w.Kind);
            w.RestoreNextStep = NormalizeRestoreNextStep(w.RestoreNextStep);
        }

        return list;
    }

    /// <summary>
    /// 已走过里带的「下一段快照」归一化：和下一段本身同一套口径（去首尾空白、空说明 / 非正估时存 null）。
    /// 快照会随 GoalSnapshot 一起进撤销日志，所以写进去和读出来必须逐字节一致。
    /// </summary>
    private static GoalNextStep? NormalizeRestoreNextStep(GoalNextStep? step)
    {
        if (step is null)
        {
            return null;
        }

        var title = (step.Title ?? string.Empty).Trim();
        if (title.Length == 0)
        {
            return null;
        }

        return new GoalNextStep
        {
            Title = title,
            Notes = string.IsNullOrWhiteSpace(step.Notes) ? null : step.Notes.Trim(),
            EstimateMinutes = step.EstimateMinutes is > 0 ? step.EstimateMinutes : null
        };
    }

    private static string NormalizeKind(string? kind) =>
        string.Equals(kind, GoalWalkedStep.MilestoneKind, StringComparison.OrdinalIgnoreCase)
            ? GoalWalkedStep.MilestoneKind
            : GoalWalkedStep.StepKind;

    // ---------- 下一段 ----------

    public static string? SerializeNextStep(GoalNextStep? nextStep)
    {
        if (nextStep is null || string.IsNullOrWhiteSpace(nextStep.Title))
        {
            return null;
        }

        var canonical = new GoalNextStep
        {
            Title = nextStep.Title.Trim(),
            Notes = string.IsNullOrWhiteSpace(nextStep.Notes) ? null : nextStep.Notes.Trim(),
            EstimateMinutes = nextStep.EstimateMinutes is > 0 ? nextStep.EstimateMinutes : null
        };

        return JsonSerializer.Serialize(canonical, Options);
    }

    public static GoalNextStep? ParseNextStep(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var step = JsonSerializer.Deserialize<GoalNextStep>(json, Options);
            return step is null ? null : NormalizeNextStep(step);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static GoalNextStep? NormalizeNextStep(GoalNextStep step)
    {
        var title = (step.Title ?? string.Empty).Trim();
        if (title.Length == 0)
        {
            return null;
        }

        return new GoalNextStep
        {
            Title = title,
            Notes = string.IsNullOrWhiteSpace(step.Notes) ? null : step.Notes.Trim(),
            EstimateMinutes = step.EstimateMinutes is > 0 ? step.EstimateMinutes : null
        };
    }

    private static List<T> ParseList<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<T>();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<T>>(json, Options);
            if (parsed is null)
            {
                return new List<T>();
            }

            // JSON 里混进 null 元素（手改库 / 旧脏数据）时直接丢掉：下游每个元素都按非空用。
            return parsed.Where(x => x is not null).ToList();
        }
        catch (JsonException)
        {
            return new List<T>();
        }
        catch (NotSupportedException)
        {
            return new List<T>();
        }
    }
}
