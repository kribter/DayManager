using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;

// 两个命名空间里都有 ChatMessage：Core 那个是数据库实体（Role/Text），
// Api 这个是发给上游的消息（Role/Content）。这里要的是后者。
using ChatMessage = DayManager.Api.Models.ChatMessage;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Memory;
using DayManager.Api.Modules.Profile;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Proactive;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using DayManager.Data.Modules.Time;

namespace DayManager.Api.Modules.Proactive;

/// <summary>AI 主动开口的结果。</summary>
/// <param name="Ok">是否拿到了能说的话。</param>
/// <param name="Title">通知标题，一行、很短。</param>
/// <param name="Text">要说的话。</param>
/// <param name="Error">失败原因。成功时为空。</param>
/// <param name="ItemId">
/// 场合为「娱乐干预」时，模型选中了哪一件事（可以为 null，表示它决定不点名）。
///
/// 【为什么模型只回一个 id，而不是把话说完】
/// 让它自己把标题写进句子里，它就会改写——"12点前躺下来着"这种半句话
/// 听着还行，但列表里那件叫另一个名字时，人会对不上是哪件。
/// 所以它给 id，文案里写占位符，标题由我们按库里的原样替换回去。
/// </param>
public sealed record ProactiveResult(bool Ok, string Title, string Text, string? Error, Guid? ItemId = null)
{
    public static ProactiveResult Fail(string error) => new(false, string.Empty, string.Empty, error);
}

/// <summary>
/// AI 主动开口：**没有用户提问，它自己找话说**。
///
/// 【为什么这一层必须有，不能让客户端自己拼一句话发给 /api/ai/chat】
/// 要说出有价值的话，得先知道今天排了什么、做完了几件、在娱乐上花了多久、
/// 昨天聊过什么。这些东西全在数据库里，而**客户端不应该知道怎么查**
/// ——口径一旦在客户端和服务端各写一份，迟早不一致，
/// 表现是"AI 说的和界面上看到的不是一回事"，极难查。
/// 让后端自己查，客户端只需要说一句"该开口了"。
///
/// 【为什么它不改任何数据】
/// 主动开口本来就招人烦，再让它顺手动手改日程，风险太大：
/// 用户没开口、没确认，第二天发现清单被改过了。
/// 这一版它只说话——想改数据，等用户回一句，走 /api/ai/agent 那条路。
/// </summary>
public sealed partial class ProactiveService
{
    private readonly AiProxy _proxy;
    private readonly ItemRepository _items;
    private readonly UsageRepository _usage;
    private readonly ChatRepository _chat;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly PolicyRepository _policy;
    private readonly ProfileService _profile;
    private readonly MemoryRepository _memories;
    private readonly MemoryService _memoryService;
    private readonly PromiseRepository _promises;
    private readonly ILogger<ProactiveService> _logger;

    /// <summary>解析模型输出用的宽松选项：字段名大小写不一致时也能认。</summary>
    private static readonly JsonSerializerOptions ParseOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public ProactiveService(
        AiProxy proxy,
        ItemRepository items,
        UsageRepository usage,
        ChatRepository chat,
        IDbContextFactory<AppDbContext> dbFactory,
        PolicyRepository policy,
        ProfileService profile,
        MemoryRepository memories,
        MemoryService memoryService,
        PromiseRepository promises,
        ILogger<ProactiveService> logger)
    {
        _proxy = proxy;
        _items = items;
        _usage = usage;
        _chat = chat;
        _dbFactory = dbFactory;
        _policy = policy;
        _profile = profile;
        _memories = memories;
        _memoryService = memoryService;
        _promises = promises;
        _logger = logger;
    }

    /// <summary>
    /// 生成一句主动要说的话。
    /// </summary>
    /// <param name="kind">场合。</param>
    /// <param name="itemId">场合为「日程前提醒」时那一条的 id。</param>
    /// <param name="today">"今天"是哪天。</param>
    /// <param name="nudge">场合为「娱乐干预」时的现场情况：他在刷什么、刷了多久。</param>
    /// <param name="focus">场合为「专注到点」时的现场情况：他刚做了哪一件、这一轮多长。</param>
    public async Task<ProactiveResult> SpeakAsync(
        ProactiveKind kind,
        Guid? itemId,
        DateOnly today,
        AiOverride? ai = null,
        NudgeRequest? nudge = null,
        FocusFinishRequest? focus = null,
        string? delegationContent = null,
        CancellationToken ct = default)
    {
        // ---------- ① 把"它该知道的"查出来 ----------

        // 日界读设置：清单里的"逾期滚入 / 跳过"必须和日程页同一个答案。
        var dayStartHour = await _policy.GetDayStartHourAsync(ct);

        var items = await _items.GetDayListAsync(today, dayStartHour, ct);
        var stats = await _items.GetDayStatsAsync(today, dayStartHour, ct);
        var usage = await _usage.GetDaySummaryAsync(today, ct);

        // 最近几天：判断"是不是一直很差"要看趋势，不能只看今天。
        var recent = new List<(DateOnly Day, int Total, int Done)>();
        for (var i = 3; i >= 1; i--)
        {
            var d = today.AddDays(-i);
            var s = await _items.GetDayStatsAsync(d, dayStartHour, ct);
            recent.Add((d, s.Total, s.Done));
        }

        // 周回顾：只在周日晚上算本周 vs 上周，别的日子不额外查库。
        string weeklyText = string.Empty;
        if (kind == ProactiveKind.Evening && today.DayOfWeek == DayOfWeek.Sunday)
        {
            weeklyText = await BuildWeeklyTextAsync(today, ct);
        }

        // 最近聊过什么：不带上它，AI 会把昨天说过的计划再说一遍。
        // "重复劝"正是让人不想打开这个软件的事。
        var history = await _chat.GetRecentAsync(12, ct);

        Item? target = null;
        if (itemId is { } id)
        {
            target = items.FirstOrDefault(x => x.Id == id);
        }

        // "现在几点"要在查数据的同一刻取：隔了几秒再取，
        // 算出来的"还有几分钟"可能和通知弹出的时间对不上。
        var now = DateTimeOffset.Now;

        // ---------- ② 拼提示 ----------

        var messages = new List<ChatMessage>
        {
            new()
            {
                Role = "system",
                Content = await BuildSystemPrompt(
                    kind, today, now, items, stats, usage, recent, target,
                    await _profile.BuildAsync(today, ct),
                    await _memories.GetRecentAsync(30, ct),
                    weeklyText, nudge, focus, delegationContent, ct)
            }
        };

        // 物化一次：逐条标注，并从最后一条算出"距上次说话隔了多久"。
        var recentHistory = history.Skip(Math.Max(0, history.Count - 8)).ToList();
        foreach (var m in recentHistory)
        {
            // 历史里只带真正说过的话。系统提示一类的不进对话记录，自然也不会在这里。
            //
            // 【为什么必须标时间】
            // 实体里本来就有 CreatedAt，上一版只取了 m.Text，把它扔了。
            // 于是"18:03 他说去吃饭"和"现在 20:10"之间没有任何距离感，
            // 模型顺着最后一句的语气继续演，两小时后还在劝"饭先吃"。
            // 与聊天链路共用 ChatTime，口径只有一份。
            messages.Add(new ChatMessage
            {
                Role = m.Role == DayManager.Core.Entities.ChatMessage.RoleUser ? "user" : "assistant",
                Content = ChatTime.Mark(m.Text, m.CreatedAt, now.LocalDateTime),
                CreatedAt = m.CreatedAt
            });
        }

        // 和 AgentService 同一段坐标：现在是上午还是深夜、距上次说话多久、
        // 旧状态默认已结束、说话要合时段。主动开口没有"当前这句"，
        // 所以"上一句话"就是历史里最后一条。
        messages.Add(new ChatMessage
        {
            Role = "system",
            Content = ChatTime.Coordinate(now.LocalDateTime, recentHistory.LastOrDefault()?.CreatedAt)
        });

        // 【为什么格式要求要在最后再说一遍】
        // 和 AgentService 里同一个坑：模型对靠后的指令权重最高，
        // 写在系统提示最前面，聊过几轮它的约束力就明显下降。
        messages.Add(new ChatMessage
        {
            Role = "system",
            Content = "输出必须是那个 JSON：think 放你的判断（只有你看得到），"
                + "title 放不超过 8 个字的通知标题，text 放你要对他说的原话。"
                + "不要把想法、格式说明或任何备注写进 text。"
        });

        var request = new ChatRequest
        {
            Messages = messages,
            JsonMode = true,
            Ai = ai,
            // V4 系列会先消耗 reasoning token 再输出内容，给小了的表现是
            // "调用成功但内容是空的"——最难查的那类问题。
            MaxTokens = 2000
        };

        // ---------- ③ 调模型 ----------

        var upstream = await _proxy.ChatAsync(request, ct);

        // 网络闪断、上游 5xx/限流：隔半秒重发一次多半就好。
        if (!upstream.Success && IsTransientStatus(upstream.StatusCode))
        {
            await Task.Delay(500, ct);
            upstream = await _proxy.ChatAsync(request, ct);
        }

        if (!upstream.Success)
        {
            return ProactiveResult.Fail($"调用 AI 失败（{upstream.StatusCode}）");
        }

        var parsed = TryParse(upstream.Body);

        // 空内容重试一次：上游偶尔给回 200 加一个空字符串，
        // 重发一次通常就有内容了。直接放弃的话，用户那边看到的是"AI 什么都没说"。
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Value.Text))
        {
            _logger.LogWarning("主动开口返回空内容（kind={Kind}），重试一次", kind);
            upstream = await _proxy.ChatAsync(request, ct);
            parsed = TryParse(upstream.Body);
        }

        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Value.Text))
        {
            return ProactiveResult.Fail("AI 这次没说出话来");
        }

        var (title, text, pickedId) = parsed.Value;

        // ---------- 说过没的闸：落库前查最近有没有一模一样的话 ----------
        // 复读是主动开口最伤人的一类：同一句跨四天发五遍（11-17 实况），
        // 用户一眼看出"它又在念同一句"，比沉默更让人想关掉主动开口。
        // 这里只挡"完全同句"——同义但措辞不同的先不管（那要语义判断）。
        var saidBefore = history.Any(m =>
            m.Role == DayManager.Core.Entities.ChatMessage.RoleAssistant
            && string.Equals(m.Text.Trim(), text.Trim(), StringComparison.Ordinal));
        if (saidBefore)
        {
            _logger.LogInformation("主动开口命中复读闸（kind={Kind}），这次跳过", kind);
            return ProactiveResult.Fail("这句最近说过，跳过（防复读）");
        }

        // ---------- ④ 娱乐干预：把占位符换回库里那个原名 ----------

        // 【为什么要替换，而不是让模型直接写句子】
        // 模型写标题会改写：多一个字少一个字、把「交房租」写成「房租」，
        // 人看到通知要愣一下才对上是哪件——这一愣就抵消了"点名"的全部好处。
        // 所以它只负责 Sentence 的语气，标题这个词由我们原样嵌回去。
        // 顺带堵死另一种错：模型有时会挑一件清单外的事，id 对不上就当它没挑。
        Guid? resolvedId = null;
        if (kind == ProactiveKind.Nudge)
        {
            var picked = pickedId is { } pid ? items.FirstOrDefault(x => x.Id == pid) : null;

            if (picked is null)
            {
                // 它用了占位符却给不出能对上的 id：降级成不点名的说法，
                // 而不是让 {任务} 这种东西出现在通知里。
                text = text.Replace(NudgePlaceholder, "那件事");
            }
            else
            {
                text = text.Replace(NudgePlaceholder, picked.Title);
                resolvedId = picked.Id;
            }
        }

        // ---------- ⑤ 晚间总结顺便存进当天上下文 ----------

        // 【为什么要存】
        // 明天的 AI 要能看到"昨晚说过什么"，否则它每天早上重新认识你一遍，
        // 于是每天重新开始劝——重复劝是让人放弃使用的主要原因之一。
        // 这张表和字段早就建好了，一直空着。
        if (kind == ProactiveKind.Evening)
        {
            await SaveDailySummaryAsync(today, text, ct);

            // 晚间总结时顺带筛昨天的对话，提炼记忆（日结的时机）。
            await _memoryService.DistillAsync(today.AddDays(-1), ai, ct);
        }

        return new ProactiveResult(true, title, text, null, resolvedId);
    }

}
