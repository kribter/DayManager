using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Schedule;

/// <summary>
/// 到点提醒这一次检查对某一条该做什么（2026-12-20 第二刀抽出的纯决策）。
///
/// 【为什么从 BeforeReminderService 里抽出来】
/// 「什么时候该响、响哪一句」全是时间和键位的边界：前 10 分钟窗口、推后优先、
/// 已提醒过不重复、错过窗口 5 分钟内补一句、超过 5 分钟不补。
/// 这些留在服务里只能靠读代码 + 等真到点，抽成纯函数后冒烟可以直接拿固定时刻测。
/// 服务只负责：读清单 / 读 before 与 delay 键 / 调这里 / 弹通知 / 写回键。
/// </summary>
public enum BeforeReminderDecisionKind
{
    /// <summary>不提醒。</summary>
    None = 0,

    /// <summary>普通提醒：「还有 N 分钟开始」。</summary>
    Before = 1,

    /// <summary>「推后 10 分钟」到点了：「推后到点了」。</summary>
    Delayed = 2,

    /// <summary>已经过了开始时间、但还在补偿窗口内：「到点了」。</summary>
    CatchUp = 3,
}

/// <summary>一条到点提醒的决策：<see cref="Kind"/> + 普通提醒时的剩余分钟数（其余为 0）。</summary>
public readonly record struct BeforeReminderDecision(BeforeReminderDecisionKind Kind, int Minutes = 0)
{
    /// <summary>这一次要不要发通知。</summary>
    public bool ShouldNotify => Kind != BeforeReminderDecisionKind.None;

    public static BeforeReminderDecision None => default;

    public static BeforeReminderDecision Before(int minutes) =>
        new(BeforeReminderDecisionKind.Before, minutes);

    public static BeforeReminderDecision Delayed => new(BeforeReminderDecisionKind.Delayed);

    public static BeforeReminderDecision CatchUp => new(BeforeReminderDecisionKind.CatchUp);
}

/// <summary>
/// 到点提醒的判定规则（纯函数）。
///
/// 顺序与语义：
///   1) 只提醒「待办 + 有开始时间」的条目；进行中 / 已完成 / 跳过 / 放弃都不提醒。
///   2) delay 优先：有 delay 时——到点（delayAt &lt;= now）→ Delayed「推后到点了」；
///      没到点 → None（安静等到点，不按普通前 10 分钟提前响）。
///   3) 普通项已提醒过（before = "1"）→ None，不重复。
///   4) 前 10 分钟窗口：0 &lt; startAt - now &lt;= 10 分钟 → Before(ceil(分钟)，至少 1)。
///   5) 补偿窗口：startAt &lt;= now 且 now - startAt &lt;= 5 分钟 → CatchUp「到点了」；
///      超过 5 分钟就不补（那已经不算「到点」，再响只会让人莫名）。
/// </summary>
public static class BeforeReminderRules
{
    /// <summary>普通提醒提前量（分钟）：日程前 10 分钟。</summary>
    public const int LeadMinutes = 10;

    /// <summary>补偿窗口（分钟）：已经到点但不超过 5 分钟时补一句「到点了」。</summary>
    public const int CatchUpMinutes = 5;

    private static readonly TimeSpan LeadWindow = TimeSpan.FromMinutes(LeadMinutes);
    private static readonly TimeSpan CatchUpWindow = TimeSpan.FromMinutes(CatchUpMinutes);

    /// <summary>
    /// 判定某一条在 <paramref name="now"/> 这一刻要不要提醒、提醒什么。
    /// </summary>
    /// <param name="status">条目当前状态；只有 <see cref="ItemStatus.Pending"/> 才会提醒。</param>
    /// <param name="startAt">开始时间；没有开始时间（定日 / 截止 / 全天）不提醒。</param>
    /// <param name="now">本次检查的时刻（本地时间）。</param>
    /// <param name="alreadyBefore">before 键是否已经是 "1"（普通提醒已发过）。</param>
    /// <param name="delayAt">delay 键解析出的到点时刻；null = 没设过推后。</param>
    public static BeforeReminderDecision Decide(
        ItemStatus status,
        DateTimeOffset? startAt,
        DateTimeOffset now,
        bool alreadyBefore,
        DateTimeOffset? delayAt = null)
    {
        if (status != ItemStatus.Pending || startAt is not { } at)
        {
            return BeforeReminderDecision.None;
        }

        // ① 推后到点优先：不要求还在 10 分钟窗口内，也不看 before（按「推后」时 before 已清）。
        if (delayAt is { } due)
        {
            return due <= now ? BeforeReminderDecision.Delayed : BeforeReminderDecision.None;
        }

        // ② 已经提醒过的普通项不重复。
        if (alreadyBefore)
        {
            return BeforeReminderDecision.None;
        }

        var remain = at - now;

        // ③ 普通前 10 分钟：0 < 剩余 <= 10 分钟。剩余分钟数向上取整、至少 1
        //    （剩 9 分 05 秒 → 「还有 10 分钟开始」；剩 10 秒 → 「还有 1 分钟开始」）。
        if (remain > TimeSpan.Zero && remain <= LeadWindow)
        {
            var minutes = (int)Math.Ceiling(remain.TotalMinutes);
            return BeforeReminderDecision.Before(Math.Max(1, minutes));
        }

        // ④ 补偿窗口：已经到点（remaining <= 0）但还没过 5 分钟 → 「到点了」。
        //    刚启动 / 睡醒 / 上一个 tick 被别的条目占住时，用它兜住漏发。
        //    注意 remain == 0（正好到点）也走这里，不再说「还有 0 分钟」。
        if (remain <= TimeSpan.Zero && now - at <= CatchUpWindow)
        {
            return BeforeReminderDecision.CatchUp;
        }

        return BeforeReminderDecision.None;
    }

    /// <summary>
    /// 决策对应的通知正文；None 返回 null（调用方据此跳过）。
    /// 文案固定，不调 AI（和第一刀口径一致）。
    /// </summary>
    public static string? BodyFor(BeforeReminderDecision decision) => decision.Kind switch
    {
        BeforeReminderDecisionKind.Before => $"还有 {decision.Minutes} 分钟开始",
        BeforeReminderDecisionKind.Delayed => "推后到点了",
        BeforeReminderDecisionKind.CatchUp => "到点了",
        _ => null,
    };
}
