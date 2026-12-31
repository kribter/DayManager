using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Common;

namespace DayManager.Core.Modules.Schedule;

/// <summary>
/// 一条「只有截止日的事」相对今天落在哪一格。
///
/// 【11-21 事故后改版：不再推断，改读 Shape】
/// 旧版这里的判据是 StartAt 空 + DueAt 在未来，注释写着「不用新字段、不用迁移」。
/// 结果把 18 条按天摊出来的待办（同样 StartAt 空 + DueAt 在未来）全收进了常驻带，
/// 显示成「还有 N 天 · X月X日 截止」。措辞不准只是表象，
/// 真正的错是**形态从来没被存下来，只能靠时间字段的组合去猜**。
/// 现在第一句判据是 Shape == DeadlineOnly，那是创建时写死的声明。
///
/// 【三条完成语义仍然不是状态机】
/// 提前完成收起 / 到截止日当天转正经待办 / 过期滚欠账，
/// 依旧是 GetDayListAsync 的 due 分支在 DueAt 时间轴上自然滑动的结果：
///   DueAt 在未来   → 不满足 due 的「DueAt &lt; 这天结束」，不进今天清单
///   DueAt 落在今天 → 命中 due 分支，变成正经待办
///   DueAt 过去且没做 → 命中 due 分支，滚成逾期欠账
///   标了 Done      → due 排除、completedThatDay 接住，从所有天一起收起
/// Shape 只负责「是不是这一整段」，不负责「今天算不算」——后者归时间轴。
///
/// 【为什么是纯函数】
/// 参数全是值，不碰数据库也不碰时钟。冒烟能直接逐条断言边界，
/// 不用等真跑起界面才发现「差一天」。
/// </summary>
public static class ItemPresence
{
    /// <summary>按本地时间取这一天。与清单口径一致，不用 DayBoundary 的 5 点起点。</summary>
    public static DateOnly LocalDay(DateTimeOffset at) =>
        DateOnly.FromDateTime(at.ToLocalTime().DateTime);

    /// <summary>
    /// 这条此刻是不是「还悬着、没到截止日」—— 常驻可见但不算今天该做完。
    ///
    /// 【第一句判据必须是 Shape】
    /// 定日（DayTask）哪怕 DueAt 在很远的未来，也不是常驻项：
    /// 那是「安排在未来某天做」，不是「只有截止日」。这正是旧版猜错的地方。
    /// </summary>
    public static bool IsFloatingDeadline(
        ItemShape shape,
        VerdictMode mode,
        DateTimeOffset? dueAt,
        ItemStatus status,
        DateTimeOffset? skippedAt,
        DateOnly today,
        int dayStartHour = DayBoundary.DefaultStartHour)
    {
        if (shape != ItemShape.DeadlineOnly)
        {
            return false;
        }

        // 守住类永不判成败，也不该挂在常驻带里被催。
        if (mode == VerdictMode.Never)
        {
            return false;
        }

        if (dueAt is null)
        {
            return false;
        }

        // 做完和放弃都已经了结，不再悬着。
        // 「进行中」仍算悬着：动过手但没到终点。
        if (status is ItemStatus.Done or ItemStatus.Abandoned)
        {
            return false;
        }

        // 【今天跳过 = 今天先从「以后」收起（2026-12-05 定）】
        // 跳过表示"我今天明确不管它"，那它今天就不该继续挂在「以后」那栏被催；
        // 明天自动回来（SkippedAt 不再是今天）。
        // 以前它既在「以后」又在「今天跳过的事」里，而且是两个独立对象，
        // 一边勾完成另一边不动——同一个实体两个实例。
        if (status == ItemStatus.Skipped
            && skippedAt is { } skipped
            && DayBoundary.Resolve(skipped, dayStartHour) == today)
        {
            return false;
        }

        // 今天到期 = 正经待办；过去 = 逾期欠账。两者都归「今天该做完」那一带。
        return LocalDay(dueAt.Value) > today;
    }

    /// <summary>便捷重载：直接吃实体，读它的 Shape / VerdictMode。仓储和界面走这个。</summary>
    public static bool IsFloatingDeadline(Item item, DateOnly today, int dayStartHour = DayBoundary.DefaultStartHour) =>
        IsFloatingDeadline(item.Shape, item.VerdictMode, item.DueAt, item.Status, item.SkippedAt, today, dayStartHour);

    /// <summary>离截止日还剩几天。只在常驻态调用，恒 >= 1。</summary>
    public static int DaysLeft(DateTimeOffset dueAt, DateOnly today) =>
        LocalDay(dueAt).DayNumber - today.DayNumber;

    /// <summary>
    /// 截止那一天怎么写。「12月15日」，跨年时补上年份。
    ///
    /// 【为什么要单独抽出来】
    /// 界面现在把形态词放在最前面（「期限 · 还有 6 天 · 12月15日」），
    /// 后面再接一句"截止"就成了「期限……截止」，同一个意思说两遍。
    /// 而 AI 提示词里那句必须保留"截止"才读得通（它没有形态词打头）。
    /// 所以拆成"只给日期"和"整句"两层：界面取前者，AI 取后者，跨年规则仍只有一份。
    /// </summary>
    public static string DeadlineDayText(DateTimeOffset dueAt, DateOnly today)
    {
        var local = dueAt.ToLocalTime();
        return local.Year != today.Year
            ? $"{local.Year}年{local.Month}月{local.Day}日"
            : $"{local.Month}月{local.Day}日";
    }

    /// <summary>
    /// 界面用的短句：「还有 6 天 · 12月15日」。
    ///
    /// 界面上形态词已经写在最前面（「期限 · 还有 6 天 · 12月15日」），
    /// 后面再接"截止"就成了同义反复，所以界面取这一句；
    /// AI 提示词里没有形态词打头，取下面的 DeadlineLine 才读得通。
    /// </summary>
    public static string DeadlineShortLine(DateTimeOffset dueAt, DateOnly today) =>
        $"还有 {DaysLeft(dueAt, today)} 天 · {DeadlineDayText(dueAt, today)}";



    /// <summary>
    /// 清单行里那些"是默认值就省略"的属性：重复 / 标签 / 高优先级 / 不判成败 / 第一步 / 跳过原因。
    ///
    /// 【为什么这些也要给模型看（2026-12-05，与「看不到钟点」同一个病）】
    /// 界面显示、但提示词里没有的字段，模型只能绕过或者编：
    /// 重复规则看不到 → 把每天的任务当一次性说「明天就没了」；
    /// 不判成败看不到 → 去劝人「完成」0 点睡觉这种守住类事项；
    /// 第一步看不到 → 建议重排时不知道它已经给过一次启动动作。
    /// 规律是死的：**它看不到的字段就会绕过或编造，它写不了的字段就会硬塞进能写的那一个。**
    ///
    /// 【为什么默认值不写】这段会进每一行，几十条任务时多出来的全是噪音。
    /// 只写"跟默认不一样"的：单次 / 普通优先级 / 判成败 都不出现。
    /// </summary>
    public static string PromptExtras(Item item)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(item.RRule))
        {
            parts.Add("重复 " + (RepeatRule.PresetLabelOf(item.RRule) ?? "自定义"));
        }

        if (!string.IsNullOrWhiteSpace(item.Tags))
        {
            // 存的是 JSON 数组字符串；进度词里只要"人话"，不去真解析——
            // 解析失败（历史脏数据）会把整行提示词打断，得不偿失。
            var raw = item.Tags!
                .Replace("[", "", StringComparison.Ordinal)
                .Replace("]", "", StringComparison.Ordinal)
                .Replace("\"", "", StringComparison.Ordinal)
                .Trim();

            if (raw.Length > 0)
            {
                parts.Add("标签 " + raw);
            }
        }

        if (item.Priority == Priority.High)
        {
            parts.Add("优先级 高");
        }

        if (item.VerdictMode == VerdictMode.Never)
        {
            parts.Add("不判成败（没有「完成」这个动作）");
        }

        if (!string.IsNullOrWhiteSpace(item.MinimalStep))
        {
            var step = item.MinimalStep!.Replace('\n', ' ').Trim();
            parts.Add("第一步 " + (step.Length <= 40 ? step : step[..40] + "…"));
        }

        if (item.Status == ItemStatus.Skipped && !string.IsNullOrWhiteSpace(item.SkipReason))
        {
            parts.Add("跳过原因 " + item.SkipReason!.Trim());
        }

        return parts.Count == 0 ? string.Empty : " | " + string.Join(" | ", parts);
    }

    /// <summary>
    /// 一条在清单里该显示的「时段」。
    ///
    /// 【为什么 AI 必须看到它（2026-12-05）】
    /// 提示词里只有标题 / 状态 / 预计 / 实际 / 备注，**没有钟点**。
    /// 结果模型被问"今天几点做什么"时会自己造一个时间——用户以为它在读日程，
    /// 其实那是它捡来的或者编的。用户原话：「AI 看不到日程的时间」。
    ///
    /// 【四种情况，一个都不能省】
    /// - 有起止：<c>14:00–15:30</c>
    /// - 只有开始：<c>14:00</c>
    /// - 只定了哪一天（定日）：<c>全天</c>
    /// - 完全没排：<c>未排时间</c>——**这一句必须写出来**，
    ///   否则模型会把"没排"当成"随时"，也就没法知道今天还有几件没占位置。
    /// 只有截止日的（定段）给 <c>截止 12-15</c>：它不是"全天"，也不是"没排"。
    ///
    /// 【为什么取本地时间】库里的 StartAt 带偏移，直接格式化会按原始偏移显示，
    /// 跨时区/夏令时下会差一小时；ToLocalTime 之后才是他墙上看到的那个钟点。
    /// </summary>
    public static string TimeLine(Item item)
    {
        if (item.StartAt is { } start)
        {
            var s = start.ToLocalTime();

            if (item.EndAt is { } end && end > start)
            {
                var e = end.ToLocalTime();
                return $"{s:HH:mm}–{e:HH:mm}";
            }

            return $"{s:HH:mm}";
        }

        if (item.Shape == ItemShape.DeadlineOnly && item.DueAt is { } due)
        {
            return $"截止 {due.ToLocalTime():MM-dd}";
        }

        return item.Shape == ItemShape.DayTask ? "全天" : "未排时间";
    }

    /// <summary>
    /// 常驻带整句。「还有 6 天 · 12月15日 截止」。
    ///
    /// 【为什么天数要代码算】
    /// 同「时间差交给代码」那条硬规矩：不让它（也不让模型）自己推。
    /// 跨年补上年份，免得 1 月看到「12月15日」以为早过了。
    /// </summary>
    public static string DeadlineLine(DateTimeOffset dueAt, DateOnly today) =>
        DeadlineShortLine(dueAt, today) + " 截止";
}
