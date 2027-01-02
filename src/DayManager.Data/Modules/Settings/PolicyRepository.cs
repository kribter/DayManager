using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Core.Modules.Chat;

namespace DayManager.Data.Modules.Settings;

/// <summary>
/// 干预相关的参数名。
///
/// 【为什么键要集中成常量，而不是散在调用处写字符串】
/// 这些字符串同时被写入方（设置页）和读取方（干预引擎、AI 提示词）使用。
/// 散着写的话，一处拼错一个字符，表现是"设置改了但没生效"——
/// 不报错、不进日志，只有对着数据库看才能发现。
/// </summary>
public static class PolicyKeys
{
    /// <summary>干预总开关。"true" / "false"。</summary>
    public const string InterventionEnabled = "intervention.enabled";

    /// <summary>连续用多久开始提醒（分钟）。注意这是**同一段不中断的使用**，不是当天累计。</summary>
    public const string ThresholdMinutes = "intervention.threshold_minutes";

    /// <summary>同一个应用两次提醒之间至少隔多久（分钟）。</summary>
    public const string CooldownMinutes = "intervention.cooldown_minutes";

    /// <summary>点窗口的 X 时是"藏起来继续跑"还是"真的退出"。默认藏着。</summary>
    public const string CloseToTray = "app.close_to_tray";

    /// <summary>
    /// 界面深浅。"system"（跟随系统）/ "light" / "dark"，默认 system。
    ///
    /// 【为什么非要有"强制深浅"这一档，只跟随系统不够】
    /// 典型的一台机器：系统是浅色（很多人从来没改过），
    /// 但编辑器、浏览器、终端全都被他自己设成了深色。
    /// 这时候一个"跟随系统"的软件会变成桌面上唯一一块白的——
    /// 尤其晚上，点开它像开了一盏灯。
    /// 系统主题表达的是"系统默认什么样"，不是"这个人此刻想看什么样"，
    /// 所以这个开关必须存在，而且值要存下来（重启后还按用户选的来）。
    /// </summary>
    public const string AppTheme = "app.theme";

    /// <summary>Phase 2 · P2-4：当前启用的 L3 外观主题包 id（空 = 默认主题）。</summary>
    public const string ActiveThemePack = "app.theme_pack";

    /// <summary>
    /// 他自己写的一句话人设（可空）。比如"像个一起熬夜的朋友，别叫我加油"。
    ///
    /// 【2026-12-22 修稳单 §2】语气三档已删，「它怎么说话」只由这段人设管：
    /// 没写人设就走 FriendPrompt 的默认风格段，写了就按人设来。
    /// 库里的旧语气行 / 旧印象行不迁移、不删、也不再被读。
    ///
    /// 它插在硬约束之前，能改说话的分寸，但改不动输出格式和不许编造这类规矩
    /// ——那些排在它后面，对模型的约束力更强。
    /// </summary>
    public const string AiPersona = "ai.persona";

    /// <summary>
    /// 是否允许 AI 做「高影响」操作：删任务（delete_item）、删记忆（delete_memory）。
    /// "true" / "false"，**默认关**。
    ///
    /// 【为什么默认关】删除不可逆（软删只是可撤销，不是没发生）；用户授权前 AI 不能删。
    /// 打开之后每一次删除仍要用户在对话里明确确认（见 Core 的 HighImpactConfirmGate）。
    /// 只有设置页（用户）能改这个键——AI 没有任何工具能写权限。
    /// </summary>
    public const string AiHighImpactAllowed = "ai.permission.high_impact";

    /// <summary>AI 主动开口的总开关。"true" / "false"，默认开。</summary>
    public const string ProactiveEnabled = "proactive.enabled";

    /// <summary>
    /// 某一种场合今天已经说过了。后面接场合名 + 日期。
    ///
    /// 【为什么要按日期存而不是只存"说过没有"】
    /// 明天要重新说。只存布尔值的话，第二天早晨它还是"说过了"，
    /// 于是早晨计划这个功能只在第一天生效过一次。
    /// </summary>
    public const string ProactiveFiredPrefix = "proactive.fired.";

    /// <summary>
    /// 某一条日程已经提醒过了。后面接条目 id。
    ///
    /// 【为什么不按日期】同一条日程不会天天有，按条目记一次就够；
    /// 记成日期反而是给数据库添无限增长的垃圾。
    /// </summary>
    public const string ProactiveBeforePrefix = "proactive.before.";

    /// <summary>上一次开口的时刻（yyyy-MM-dd HH:mm），用来做冷却。</summary>
    public const string ProactiveLastAt = "proactive.last_at";

    /// <summary>
    /// 点过通知上「今天别再提了」的那一天（yyyy-MM-dd）。
    ///
    /// 【为什么主动开口也要有赦免权】
    /// 它比干预提醒更容易招人烦——干预至少是在你真的刷了半小时之后才响，
    /// 而这个是它自己找上门。没有一次性关掉今天的办法，
    /// 用户关掉的就是整个软件。
    /// </summary>
    public const string ProactiveSnoozed = "proactive.snoozed";

    /// <summary>晚间总结的时刻（HH:mm，默认 21:30，上限是「日界那一刻」）。</summary>
    public const string ProactiveEveningStart = "proactive.evening_start";

    /// <summary>
    /// 日界：一天从几点算起（0–6，默认 0 = 日历日）。
    ///
    /// 【为什么它和 ProactiveEveningStart 是两个键】
    /// 一个是"今天到哪天为止"，一个是"几点说晚间总结"。它们以前被同一个常量
    /// 绑在一起（都取 5），2026-12-05 拆开：日界可调 0–6，口吻仍固定 5/11/18，
    /// 晚间总结的上限跟着日界走。
    /// </summary>
    public const string DayStartHour = "day.start_hour";

    /// <summary>「今天别再提了」的前缀，后面接进程名。</summary>
    public const string SnoozePrefix = "intervention.snooze.";

    /// <summary>起身提醒总开关。**默认关**（定稿：连续坐的健康提醒默认关，用户可开）。</summary>
    public const string StandupEnabled = "standup.enabled";

    /// <summary>连续坐多久提醒一次（分钟，默认 90）。</summary>
    public const string StandupMinutes = "standup.minutes";

    /// <summary>平时一天大概有多少时间能做事（分钟）。0 / 不存在 = 还没问过。容量校准改的也是它。</summary>
    public const string BalanceDailyMinutes = "balance.daily_minutes";

    /// <summary>
    /// 用户亲手设的容量锚点（分钟）；0 / 不存在 = 没有手动锚点，直接按自动校准走。
    /// 【为什么和 BalanceDailyMinutes 分开存】手动值有"期限内不覆盖"的语义，
    /// 自动校准后 BalanceDailyMinutes 会变，锚点本身要留着做对比和到期询问。
    /// </summary>
    public const string CapacityManualMinutes = "capacity.manual_minutes";

    // ================= Phase 1 · WP2 约定与 WakeupPipeline =================
    /// <summary>「约定」全部暂停总开关。"true"/"false"，默认 false。开启后拦截全部约定（含强时效）。</summary>
    public const string PromisesPausedAll = "promises.paused_all";

    /// <summary>「勿扰」截止时刻（ISO 8601 UTC 字符串，空 = 未开勿扰）。</summary>
    public const string DndUntil = "wakeup.dnd_until";

    /// <summary>后台主动调模型每日熔断上限（默认 30，不含用户手动聊天，设置页可调）。</summary>
    public const string WakeupDailyLimit = "wakeup.daily_limit";

    /// <summary>当日后台主动调模型计数前缀（后接 yyyy-MM-dd）。</summary>
    public const string WakeupDailyCountPrefix = "wakeup.daily_count.";

    /// <summary>勿扰期间暂存的弱时效候选 JSON 队列（勿扰结束立刻合并补发 1 条）。</summary>
    public const string WakeupDndQueue = "wakeup.dnd_queue";

    /// <summary>主动招呼连续未回应次数（≥3 次自动退避为每 3 天最多 1 次）。</summary>
    public const string GreetingConsecutiveIgnored = "wakeup.greeting_ignored";

    /// <summary>上次主动招呼日期（yyyy-MM-dd）。</summary>
    public const string GreetingLastDay = "wakeup.greeting_last_day";

    /// <summary>一般作息起始时刻（HH:mm，默认 08:00）。</summary>
    public const string WorkHoursStart = "schedule.work_start";

    /// <summary>一般作息结束时刻（HH:mm，默认 23:00）。</summary>
    public const string WorkHoursEnd = "schedule.work_end";

    // ================= Phase 1 · WP3 长对话滚动摘要 =================
    /// <summary>滚动摘要正文（≤200 字）。</summary>
    public const string ChatRollingSummary = "chat.rolling_summary";

    /// <summary>滚动摘要已覆盖到的最新消息 Id。</summary>
    public const string ChatRollingSummaryUptoId = "chat.rolling_summary_upto_id";

    /// <summary>冷启动示范短句是否已完成（发完第一句后永久为 true）。</summary>
    public const string ChatColdStartDone = "chat.cold_start_done";

    /// <summary>手动锚点的期限（yyyy-MM-dd，含当天）；空 = 没设期限。</summary>
    public const string CapacityManualUntil = "capacity.manual_until";

    /// <summary>「固定，不自动调」开关（true / false）。</summary>
    public const string CapacityFixed = "capacity.fixed";

    /// <summary>上一次自动校准的日期（yyyy-MM-dd）。一周最多调一次。</summary>
    public const string CapacityLastCalibrated = "capacity.last_calibrated";

    /// <summary>
    /// 到期时要问用户的那一句：JSON `{ "old": 360, "target": 240 }`；没有待问的就空/不存在。
    /// </summary>
    public const string CapacityAskPending = "capacity.ask_pending";

    /// <summary>「到点没动」今天问过没有（按天记，一天只弹一次通知）。</summary>
    public const string MissedNotifiedPrefix = "missed.notified.";

    /// <summary>拼出某一天的「到点没动已问过」键。</summary>
    public static string MissedNotifiedFor(DateOnly day) =>
        MissedNotifiedPrefix + day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// 用户点过「这条别记」的记忆内容（JSON 字符串数组）。
    /// 蒸馏时既写进提示词、也在代码里过滤一遍——只听提示词拦不住。
    /// </summary>
    public const string MemoryExclusions = "memory.exclusions";

    /// <summary>
    /// 「它现在眼里的你」：从记忆条目提炼的 200–300 字摘要（2026-12 记忆系统）。
    /// 常驻 system prompt；我页只读展示。和条目冲突时以条目为准。
    /// </summary>
    public const string AiMemorySummary = "ai.memory.summary";

    /// <summary>生成上面那段摘要时，条目集合的签名（内容变了签名就变 → 重算；不拿旧摘要滚雪球）。</summary>
    public const string AiMemorySummarySignature = "ai.memory.summary.sig";

    /// <summary>
    /// 上次自动做记忆整理（蒸馏）的日期（yyyy-MM-dd，日界当天）。
    /// 每天第一次打开 App 时看它：不是今天才跑一次，避免每次开 App 都花一次模型调用。
    /// </summary>
    public const string AiMemoryLastDistillDay = "ai.memory.last_distill_day";

    /// <summary>拼出某个应用的赦免键。</summary>
    public static string SnoozeFor(string appId)
    {
        // Key 列有 64 字符上限。进程名一般十几二十个字符，
        // 但"用户改过路径的绿色版"偶尔会给个长名字，截一下比让数据库报错强。
        var trimmed = appId.Length > 40 ? appId[..40] : appId;
        return SnoozePrefix + trimmed;
    }
}

/// <summary>
/// 干预参数的读写，以及"今天别再提了"的赦免记录。
///
/// 【为什么赦免也存这张表，而不是内存里放个集合】
/// 你说过想要的是"今天别再提了"，不是"本次运行别再提了"。
/// 只放内存的话，重启一次客户端它又开始提——而重启是很常见的事（编译、断电、随手关掉）。
/// 存库之后这条承诺才立得住。日期到了自然失效，不需要谁去清理。
/// </summary>
public class PolicyRepository
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public PolicyRepository(IDbContextFactory<AppDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<string?> GetRawAsync(string key, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PolicySettings.AsNoTracking()
            .Where(x => x.Key == key)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// 读一个整数参数。没设过、或者存进去的东西解析不出来，都返回 fallback。
    ///
    /// 【为什么解析失败要悄悄退回默认值，而不是抛异常】
    /// 参数是给人调的（设置页、将来的 AI），写坏一次不该让整个干预功能停摆。
    /// 提醒晚一分钟可以接受，软件因为一个数字崩掉不可以。
    /// </summary>
    public async Task<int> GetIntAsync(string key, int fallback, CancellationToken ct = default)
    {
        var raw = await GetRawAsync(key, ct);
        return int.TryParse(raw, out var value) ? value : fallback;
    }

    public async Task<bool> GetBoolAsync(string key, bool fallback, CancellationToken ct = default)
    {
        var raw = await GetRawAsync(key, ct);
        return bool.TryParse(raw, out var value) ? value : fallback;
    }

    /// <summary>
    /// 写一个参数。第一次写入时顺便把默认值也记下来（"恢复默认"和校准基线都要用它）。
    /// </summary>
    public async Task SetAsync(
        string key,
        string value,
        PolicySource source,
        string? reason = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var setting = await db.PolicySettings.FirstOrDefaultAsync(x => x.Key == key, ct);

        if (setting is null)
        {
            db.PolicySettings.Add(new PolicySetting
            {
                Id = Guid.NewGuid(),
                Key = key,
                Value = value,
                // DefaultValue 记的是"出厂值"，不是"上一次的值"。
                // 第一次写入时两者相同，之后只更新 Value。
                DefaultValue = value,
                Source = source,
                Reason = reason,
                CreatedAt = DateTimeOffset.Now,
                UpdatedAt = DateTimeOffset.Now,
                Version = 1
            });
        }
        else
        {
            setting.Value = value;
            setting.Source = source;

            if (reason is not null)
            {
                setting.Reason = reason;
            }

            setting.UpdatedAt = DateTimeOffset.Now;
            setting.Version++;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 读日界（小时，0–6）。没设过、存坏了都退回 0 点（= 日历日）。
    ///
    /// 【为什么读出来还要收一次边界】历史值、手改值都可能越界；
    /// 一个 25 会让所有日期算飞，而"退回日历日"最多是"熬夜的人觉得没生效"。
    /// </summary>
    public async Task<int> GetDayStartHourAsync(CancellationToken ct = default)
    {
        var raw = await GetIntAsync(PolicyKeys.DayStartHour, DayBoundary.DefaultStartHour, ct);
        return DayBoundary.ClampSetting(raw);
    }

    /// <summary>写日界（先收进 0–6）。</summary>
    public async Task SetDayStartHourAsync(int hour, CancellationToken ct = default)
    {
        var value = DayBoundary.ClampSetting(hour);

        await SetAsync(
            PolicyKeys.DayStartHour,
            value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PolicySource.User,
            "用户在设置里改了「一天从几点开始」",
            ct);
    }

    /// <summary>某个应用今天被赦免到了哪一天。没赦免过返回 null。</summary>
    public async Task<DateOnly?> GetSnoozeDateAsync(string appId, CancellationToken ct = default)
    {
        var raw = await GetRawAsync(PolicyKeys.SnoozeFor(appId), ct);

        return DateOnly.TryParse(raw, out var day) ? day : null;
    }

    /// <summary>记下"今天别再提这个应用了"。</summary>
    public Task SnoozeAsync(string appId, DateOnly day, CancellationToken ct = default) =>
        SetAsync(
            PolicyKeys.SnoozeFor(appId),
            day.ToString("yyyy-MM-dd"),
            PolicySource.User,
            "用户在这一天按了「今天别再提了」",
            ct);

    // ==================== 记忆排除（「这条别记」） ====================

    /// <summary>读「这条别记」的清单（内容原文）。存坏了就当没有。</summary>
    public async Task<List<string>> GetMemoryExclusionsAsync(CancellationToken ct = default)
    {
        var raw = await GetRawAsync(PolicyKeys.MemoryExclusions, ct);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return new List<string>();
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(raw) ?? new List<string>();
        }
        catch (System.Text.Json.JsonException)
        {
            return new List<string>();
        }
    }

    /// <summary>把一条记忆内容加进「这条别记」（去重；同一条不会加两遍）。</summary>
    public async Task AddMemoryExclusionAsync(string content, CancellationToken ct = default)
    {
        var clean = content?.Trim() ?? string.Empty;
        if (clean.Length == 0)
        {
            return;
        }

        var list = await GetMemoryExclusionsAsync(ct);

        if (list.Any(x => string.Equals(x.Trim(), clean, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        list.Add(clean);

        await SetAsync(
            PolicyKeys.MemoryExclusions,
            System.Text.Json.JsonSerializer.Serialize(list),
            PolicySource.User,
            "用户点了「这条别记」",
            ct);
    }

    // ==================== 容量校准 ====================

    /// <summary>读手动容量锚点（分钟）。0 = 没有锚点。</summary>
    public async Task<int> GetCapacityManualMinutesAsync(CancellationToken ct = default) =>
        await GetIntAsync(PolicyKeys.CapacityManualMinutes, 0, ct);

    /// <summary>读手动锚点的期限（含当天）；没设过或解析不了返回 null。</summary>
    public async Task<DateOnly?> GetCapacityManualUntilAsync(CancellationToken ct = default)
    {
        var raw = await GetRawAsync(PolicyKeys.CapacityManualUntil, ct);
        return DateOnly.TryParse(raw, out var day) ? day : null;
    }

    /// <summary>「固定，不自动调」开着没有。</summary>
    public Task<bool> GetCapacityFixedAsync(CancellationToken ct = default) =>
        GetBoolAsync(PolicyKeys.CapacityFixed, false, ct);

    /// <summary>上一次自动校准的日期；没校准过返回 null。</summary>
    public async Task<DateOnly?> GetCapacityLastCalibratedAsync(CancellationToken ct = default)
    {
        var raw = await GetRawAsync(PolicyKeys.CapacityLastCalibrated, ct);
        return DateOnly.TryParse(raw, out var day) ? day : null;
    }

    /// <summary>读「到期要问一句」的待办（旧分钟数 + 校准出的目标分钟数）；没有返回 null。</summary>
    public async Task<(int Old, int Target)?> GetCapacityAskPendingAsync(CancellationToken ct = default)
    {
        var raw = await GetRawAsync(PolicyKeys.CapacityAskPending, ct);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;

            if (root.TryGetProperty("old", out var o) && root.TryGetProperty("target", out var t))
            {
                return (o.GetInt32(), t.GetInt32());
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // 存坏了就当没有待问项——宁可少问一次，也别让设置页和日程页读崩。
        }

        return null;
    }
}
