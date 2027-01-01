using DayManager.Core.Enums;

namespace DayManager.Core.Entities;

/// <summary>
/// 一条成就：**用户认定的事实**，不是系统推断的趋势。
///
/// 【为什么它不放进 memories（2026-12-04 设计总纲 F 重写）】
/// 曾经把成就存成"挂在任务下的一条记忆"（`memories.RelatedItemId` 非空）。
/// 那个模型撑不住真实成就需要的三样东西：
///   - **名次/等级**（省三、第 12 名）——记忆只有一个自由文本字段，塞进去就再也算不出来了；
///   - **凭证**（证书截图、成绩单、获奖页面）——记忆没有附件位置；
///   - **不被动**——记忆会被蒸馏合并/改写，而"我拿过省三"这种事实不能被 AI 重写成"他在算法上很努力"。
/// 所以独立成表：成就只增、只由用户（或用户报喜时）写，AI 不得改写。
///
/// 【两类放同一个展柜】
/// 证明型（别人认的、有凭证）和自述型（自己认的、无凭证）在数据结构上是同一张表，
/// 差别只在有没有凭证、有没有名次。分成两张表会让"看我这三年做成了什么"要查两处。
/// </summary>
public class Achievement : SyncEntityBase
{
    /// <summary>做成的是什么（一句事实，不带评价）："把论文投出去了"。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>证明型 / 自述型。默认自述型——大多数"我学会了 X"没有凭证。</summary>
    public AchievementKind Kind { get; set; } = AchievementKind.SelfClaimed;

    /// <summary>
    /// 名次或等级，可空。"省三"、"第 12 名"、"一等奖"。
    /// 故意存文本而不是数字：名次有"前 5%"、等级有"A"，
    /// 强行数字化会让一半的成就没法记——而记不下来就是没有。
    /// </summary>
    public string? Rank { get; set; }

    /// <summary>
    /// 主题，可空。算法 / 前端 / 英语。自述型靠它聚合（"算法 · 12 项"）。
    /// 证明型有时也有主题，但凭证本身更说明问题。
    /// </summary>
    public string? Topic { get; set; }

    /// <summary>当时的一句心情，可空。这是给三年后的自己看的，不是给系统算的。</summary>
    public string? Note { get; set; }

    /// <summary>
    /// 这件事发生在什么时候。
    ///
    /// 【为什么和 CreatedAt 分开】报喜常常是"上个月的事"。
    /// 用 CreatedAt 当发生时间，展柜会把一整年的旧事全堆在"今天"。
    /// 这个字段**可改**，由用户确认；AI 记录时默认取它说的日期，没说就取今天。
    /// </summary>
    public DateTimeOffset AchievedAt { get; set; }

    /// <summary>关联的任务，可空。大任务详情里的「收获」就是按它查。</summary>
    public Guid? RelatedItemId { get; set; }

    /// <summary>
    /// 凭证的本地文件路径，可空。**原图存本地**，不进仓库、不传到任何地方。
    ///
    /// 【为什么存路径而不是 BLOB】库要能备份/导出成文本；图片塞进 SQLite 会让
    /// 每天的备份从几 MB 变成几十 MB，而备份的意义是"多留几份"，不是"存所有东西"。
    /// </summary>
    public string? AttachmentPath { get; set; }

    /// <summary>WP5 写入来源：用户自记无角标，AI 周日自动写入带 AI 角标且 AI 只增不改删。</summary>
    public AchievementSource Source { get; set; } = AchievementSource.User;

    /// <summary>WP5 双维度分类：做成的事 / 非例行生活时刻。</summary>
    public AchievementCategory Category { get; set; } = AchievementCategory.DoneThing;

    /// <summary>WP5 周日回顾自动写入的撤销批次号（气泡下 [撤回] 整批还原）。</summary>
    public Guid? BatchId { get; set; }

    public bool IsAiGenerated => Source == AchievementSource.Ai;

    public string AiBadgeText => IsAiGenerated ? "AI" : string.Empty;

    public string MonthGroupKey => AchievedAt == default
        ? string.Empty
        : AchievedAt.LocalDateTime.ToString("yyyy年M月");

    /// <summary>有没有凭证。界面上用它决定要不要显示缩略图（空路径不占位）。</summary>
    public bool HasAttachment => !string.IsNullOrWhiteSpace(AttachmentPath);

    /// <summary>
    /// 界面上那一行小字：「2026-11-20 · 省三 · 算法」。
    ///
    /// 【为什么放实体上】它纯粹是这几个字段的拼法。放 ViewModel 里要给每条包一层，
    /// 放 XAML 里要用 MultiBinding + StringFormat，还得处理空值——三处都比这里麻烦。
    /// get-only 属性 EF 不会映射成列（没有 setter），改字段名时这里会立刻编译报错。
    /// </summary>
    public string Meta
    {
        get
        {
            var parts = new List<string> { AchievedAt.LocalDateTime.ToString("yyyy-MM-dd") };

            if (!string.IsNullOrWhiteSpace(Rank))
            {
                parts.Add(Rank!);
            }

            if (!string.IsNullOrWhiteSpace(Topic))
            {
                parts.Add(Topic!);
            }

            return string.Join(" · ", parts);
        }
    }
}

/// <summary>成就的类型。</summary>
public enum AchievementKind
{
    /// <summary>自述型：自己认的，没有凭证（"学会了并查集"）。</summary>
    SelfClaimed = 0,

    /// <summary>证明型：别人认的，通常有凭证（"蓝桥杯省三"）。</summary>
    Certified = 1
}
