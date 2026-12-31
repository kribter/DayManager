using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Common;

namespace DayManager.Core.Modules.Schedule;

/// <summary>
/// 记录上的判据，收在唯一一处。
///
/// 【为什么是纯函数、放在 Core】
/// 界面、完成率、AI 提示词、离线兜底、冒烟要用同一份答案。
/// 以前这些出口各猜一遍：界面看 StartAt 可空、AI 靠模型自己读标题、
/// 离线兜底把「压根没排时间」一律当成「随时能做」——
/// 22:44 那句「先做『0点上床睡觉』，就 10 分钟」就是各猜一遍的结果。
/// 分类落地之后，这里变成唯一真相源，谁都不许自己再推一遍。
///
/// 【分类不是一个能自由组合的坐标系】
/// 库里就是一个显式枚举（Shape）+ 几个可空属性 / 开关 + 一根父子关系。
/// 「是不是容器」读 CompletionMode，「判不判成败」由截止日和时间轴读出来，
/// 都不是额外一根轴。Deferred 随 DueAt 滑动、会自己翻成 Judged 或欠账；
/// Never 由 VerdictMode 声明、永不翻。这里这个枚举是「读出来的三带」，
/// 不是存进数据库的字段。
/// </summary>
public static class ItemAxes
{
    /// <summary>此刻这条判不判成败、要不要为它产生压力。</summary>
    public enum Verdict
    {
        /// <summary>判：进清单、进分母，没做滚欠账。</summary>
        Judged,

        /// <summary>暂时不判：定段常驻可见，到截止日翻成 Judged。</summary>
        Deferred,

        /// <summary>一直不判：守住类，永不进分母、不许被点名。</summary>
        Never
    }

    /// <summary>
    /// 一条记录此刻落在哪一格。参数全是值，不碰数据库也不碰时钟（today 由调用方给）。
    /// </summary>
    public static Verdict VerdictOf(
        ItemShape shape,
        VerdictMode mode,
        DateTimeOffset? dueAt,
        DateOnly today)
    {
        // 一直不判是声明，优先级最高——哪怕它长得像一条待办，也不该被催。
        if (mode == VerdictMode.Never)
        {
            return Verdict.Never;
        }

        // 暂时不判是算出来的：只有定段、且截止日还在未来时成立。
        // 到截止日当天，同一个条件自然变假，翻成正经待办；过期则交给既有逾期口径。
        // 这里自己按本地切天，不调 ItemPresence.LocalDay——
        // 让依赖保持单向（ItemPresence 会用本类算常驻），两个纯函数不互相引用。
        if (shape == ItemShape.DeadlineOnly
            && dueAt is { } due
            && DateOnly.FromDateTime(due.ToLocalTime().DateTime) > today)
        {
            return Verdict.Deferred;
        }

        return Verdict.Judged;
    }

    /// <summary>便捷重载：直接吃实体。冒烟和界面都走这个。</summary>
    public static Verdict VerdictOf(Item item, DateOnly today) =>
        VerdictOf(item.Shape, item.VerdictMode, item.DueAt, today);

    /// <summary>
    /// 这条该不该出现在「今天该做完」的清单里，进不进完成率分母。
    ///
    /// 【为什么容器和守住类都不进】
    /// 容器没有完成按钮，进度由叶子汇总；把它算进分母，同一件事会算两次。
    /// 守住类没有完成动作，算进去只会让分母天天难看——
    /// 正好撞上这个软件要对抗的「完不成 → 挫败 → 开摆」。
    /// 定段常驻项由 GetFloatingDeadlinesAsync 单独成带，天然不在这里。
    /// </summary>
    public static bool EntersDayList(Item item) =>
        !IsContainer(item)
        && item.VerdictMode != VerdictMode.Never;

    /// <summary>
    /// 这条是不是容器（阶段性目标 / 大任务壳）。
    ///
    /// 【为什么只有这一个答案】
    /// 11-22 之前这里有两套判据：一个读「有没有子项」，一个读 CompletionMode。
    /// 同一个问题两个答案，早晚会在某一处不一致（提案 2.3 点名的那处）。
    /// 现在统一到声明本身：容器靠 CompletionMode.ByChildren 认，
    /// 层级靠 ParentTaskId 自引用表达——两件事，别混。
    /// 清单准入、完成率分母、离线点名、大任务进度、树组装全走这里。
    /// </summary>
    public static bool IsContainer(Item item) =>
        item.CompletionMode == CompletionMode.ByChildren;

    /// <summary>叶子 = 不是容器。进度和完成率只数它。</summary>
    public static bool IsLeaf(Item item) => !IsContainer(item);

    /// <summary>
    /// 这一条要不要进**某一天的完成率**（分母 + 分子都走它）。
    ///
    /// 【口径（2026-12-02 设计定稿 A2）】
    /// 日完成率 = 已完成 ÷（已完成 + 到期未完成 + 当天放弃）。
    /// 不进分母的三类：**跳过**（当天说好了不做）、**提醒/守住类**（没有完成动作）、
    /// **未到期的期限项**（它的那一天还没到）；容器也不进（由叶子汇总）。
    /// 放弃**进分母、不进分子**：那是真的没做，藏起来就是自欺。
    ///
    /// 【为什么"当天跳过"在这里判不出来】
    /// 跳过只对跳过那一天有效，判定要拿 SkippedAt 和那一天比；
    /// 那一步在查询层就做掉了（当天的跳过根本不会出现在清单里，见 IsHiddenOn）。
    /// 所以到这里还看得见的 Skipped，都是"昨天跳过、今天回来"的——那些今天真的要做。
    /// </summary>
    /// <param name="dayStartHour">
    /// 日界（0–6）。到期日按它归属：日界 4 点时，00:30 到期的期限项属于前一天。
    /// 默认 0 = 日历日，老的调用方/测试不受影响。
    /// </param>
    public static bool CountsInDailyRate(
        Item item, DateOnly viewingDay, int dayStartHour = DayBoundary.DefaultStartHour)
    {
        if (!EntersDayList(item))
        {
            return false;
        }

        // 【做完的一律算】
        // 提前做完的期限项也出现在"今天做完的事"里。它虽然还没到期，
        // 但"今天完成了一件"是既成事实——把它排除，分子的条数会比
        // 「今天做完的事」那段显示的少一条，用户一眼就能看出两处打架。
        if (item.Status == ItemStatus.Done)
        {
            return true;
        }

        // 未到期的期限项：它不属于这一天（到期那天才滚进今天）。
        if (item.Shape == ItemShape.DeadlineOnly && item.DueAt is { } due)
        {
            var dueDay = DayBoundary.Resolve(due, dayStartHour);

            if (dueDay > viewingDay)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 这一条要不要进**大任务进度**（分母）。
    ///
    /// 【为什么和日完成率不同】
    /// 日完成率要诚实（放弃算没做完），项目进度要宽容（放弃 = 不再需要做）。
    /// 一个做了八条、放弃两条的项目，若把放弃算进分母，进度条永远卡在 80%，
    /// 而"永远走不完的进度条"正是这个软件要消灭的挫败感。
    /// 跳过同理：那是"那天没做"，不是"这件事不用做"，但也不该永远拖住项目。
    /// </summary>
    public static bool CountsInProjectProgress(Item item) =>
        IsLeaf(item)
        && item.Status is not (ItemStatus.Abandoned or ItemStatus.Skipped);

    /// <summary>
    /// 这条能不能被 AI / 离线兜底点名去「先做 10 分钟」。
    ///
    /// 【为什么不许点名守住类】
    /// 「0点上床睡觉」没有「做 10 分钟」这个动作；套上最小启动步骤就成了「先睡 10 分钟」。
    /// 离线兜底不需要语义理解，只要读到 VerdictMode 就知道不该点名。
    /// 定段常驻项也不点名：它明确不算今天该做完。
    /// </summary>
    public static bool CanNudge(Item item, DateOnly today) =>
        VerdictOf(item, today) == Verdict.Judged
        && IsLeaf(item)
        && item.Status is not (ItemStatus.Done or ItemStatus.Abandoned);

    /// <summary>
    /// 界面副标题要不要挂「逾期 N 天」，挂几天。null = 不显示。
    ///
    /// 【基准是「正在看的那一天」，不是系统时钟的今天】
    /// 「逾期」是对"此刻"的判断：翻回 11-20 那一页，那天到期的任务是当天到期，
    /// 不是欠账；只有站在今天看还没了结的旧账才叫逾期。基准由调用方给
    /// （日程页传 SelectedDay，常驻带和详情页传真实今天），
    /// 纯函数自己不碰时钟——冒烟能逐条断言边界。
    ///
    /// 【「每天」永不逾期】
    /// PerOccurrence 是「每次各算一次、漏做当天封账」的声明：
    /// 昨天那次已经封账了，今天是一条新实例，不是把旧的搬过来欠着。
    /// 给任何一次挂「逾期 N 天」都是把结掉的账重新翻出来。
    /// 查询（GetDayListAsync ②）已经按同一口径排除了每天旧账，
    /// 这里是判据自己再说一遍——两个出口各猜一遍是 11-22 之前的病，不复发。
    ///
    /// 其余不算逾期的：已做完（还了）、容器（进度由子项汇总）、
    /// 守住类和还没到截止日的定段项（VerdictOf 不是 Judged）。
    /// </summary>
    public static int? OverdueDays(Item item, DateOnly viewingDay)
    {
        if (item.Status is ItemStatus.Done or ItemStatus.Abandoned)
        {
            return null;
        }

        if (item.CompletionMode == CompletionMode.PerOccurrence)
        {
            return null;
        }

        // 容器没有完成动作，进度由子项汇总；给它挂「逾期」等于把同一件事说两遍。
        if (IsContainer(item))
        {
            return null;
        }

        if (VerdictOf(item, viewingDay) != Verdict.Judged)
        {
            return null;
        }

        if (item.DueAt is not { } due)
        {
            return null;
        }

        // 本地切天自己算，不调 ItemPresence.LocalDay——
        // 和 VerdictOf 同一条规矩：让依赖保持单向，两个纯函数不互相引用。
        var dueDay = DateOnly.FromDateTime(due.ToLocalTime().DateTime);

        return dueDay < viewingDay
            ? viewingDay.DayNumber - dueDay.DayNumber
            : null;
    }
}
