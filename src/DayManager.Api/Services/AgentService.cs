using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Ai;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Core.Profile;
using DayManager.Data.Repositories;

namespace DayManager.Api.Services;

/// <summary>
/// 「会动手的 AI」。
///
/// 【和 AiProxy 的分工】
/// AiProxy 只负责把话传过去、把回答拿回来，它不知道日程是什么。
/// 这里负责三件它做不到的事：
///   1. 把当前日程状况**喂给模型**（不然它只能凭空编）；
///   2. 把模型说的"把这三件事推到明天"**翻译成真的操作**；
///   3. 把执行结果**说清楚**（做了哪几条、有没有失败的、批次号是多少）。
///
/// 【为什么上下文要在服务端拼，而不是让客户端把清单传上来】
/// 客户端当然也拿得到清单，但那样每加一种上下文（使用时长、画像、干预记录）
/// 都要改一次客户端的请求结构，而且客户端要自己决定"传多少条"。
/// 服务端直接读库，永远是完整且最新的，也不会因为客户端版本旧而缺字段。
/// </summary>
public sealed partial class AgentService
{
    private readonly AiProxy _proxy;
    private readonly ItemTools _tools;
    private readonly ItemRepository _items;
    private readonly ProjectRepository _projects;
    private readonly PolicyRepository _policy;
    private readonly ProfileService _profile;
    private readonly ILogger<AgentService> _logger;
    private readonly AgentPromptBuilder _promptBuilder;
    private readonly WebSearchService _search;
    private readonly WeatherService _weather;
    private readonly UsageRepository _usage;
    private readonly PromiseRepository _promises;
    private readonly AchievementRepository _achievements;
    private readonly RuleRepository _rules;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// 最多允许几次「查完再答」的回喂。1 = 最多两次模型调用。
    ///
    /// 【为什么必须封顶】
    /// 模型可能每一轮都再发一个 query（觉得还没看够），不封顶就是无限烧 token。
    /// 一次查询已经能覆盖 31 天，足够回答"更早的某天有什么"。
    /// </summary>
    private const int MaxQueryRounds = 2;

    public AgentService(
        AiProxy proxy,
        ItemTools tools,
        ItemRepository items,
        ProjectRepository projects,
        PolicyRepository policy,
        ProfileService profile,
        AgentPromptBuilder promptBuilder,
        WebSearchService search,
        WeatherService weather,
        UsageRepository usage,
        PromiseRepository promises,
        AchievementRepository achievements,
        RuleRepository rules,
        ILogger<AgentService> logger)
    {
        _proxy = proxy;
        _tools = tools;
        _items = items;
        _projects = projects;
        _policy = policy;
        _profile = profile;
        _promptBuilder = promptBuilder;
        _search = search;
        _weather = weather;
        _usage = usage;
        _promises = promises;
        _achievements = achievements;
        _rules = rules;
        _logger = logger;
    }

    /// <summary>
    /// 一轮对话：说完话，该动手的顺便动手。
    /// </summary>
    public async Task<AgentResult> ChatAsync(
        IReadOnlyList<ChatMessage> history,
        DateOnly? today = null,
        AiOverride? ai = null,
        IReadOnlyList<string>? images = null,
        CancellationToken ct = default)
    {
        // 日界读设置（0–6）：AI 看到的"今天"必须和日程页同一个答案，
        // 否则它会说"今天你还有三件"而界面上是另一份清单。
        var dayStartHour = await _policy.GetDayStartHourAsync(ct);
        var day = today ?? DayBoundary.Resolve(DateTimeOffset.Now, dayStartHour);

        // ---------- ① 准备上下文 ----------

        var items = await _items.GetDayListAsync(day, dayStartHour, ct);
        var stats = await _items.GetDayStatsAsync(day, dayStartHour, ct);

        // 「一直悬着、还没到截止日的事」单独取。它们不在【今天的清单】里
        // （不算今天该做完），可 AI 必须看得见：5.2 定了这类事允许提醒、给动力，
        // 而且「软件里所有信息 AI 都能看到」是已经修过的口径。
        // 走同一个 GetFloatingDeadlinesAsync，界面和 AI 才是同一份事实。
        var floating = await _items.GetFloatingDeadlinesAsync(day, dayStartHour, ct);

        // 阶段性目标（容器）同样不进今日清单，但也得让模型看见：
        // 否则他刚说过「第一章」，下一句问「我那个竞赛拆到哪了」，
        // AI 会答「没看到」，正好破坏「软件里所有信息 AI 都能看到」。
        var stages = await _items.GetStagesAsync(ct);

        // 大任务（项目）和挂在它们下面的任务，同样不进今日清单，
        // 但他问「这条挂 aaa 还是 abc 下面」时必须答得出来。
        // 之前只喂了上面那段容器，模型视野里就只有一个孤零零的壳名，
        // 只好回「我看不到 / 你截个图给我」——那正是要修的那一处。
        // 只补视野：项目名、归属、项目下清单都从这一份事实里读，不加动作、不改模型。
        var projectGroups = await _projects.GetAllWithItemsAsync(ct);

        // 未来几天。
        //
        // 【为什么一天一天地查，而不是写一个"查某段日期"的新方法】
        // 一天该包含哪些条目，是有讲究的（逾期未完成会自动并进今天、
        // 放弃的不出现、跳过的不算），那套规则只有 GetDayListAsync 里那份是对的。
        // 另写一个范围查询，等于把这条规则抄第二遍——
        // 抄的那份迟早和原版不一致，而这类不一致的表现是"AI 说的和界面上看到的不一样"，
        // 极难查。七天就是七次查询，一个人用的数据量，这个代价换口径唯一，值。
        var upcoming = new List<AgentPromptBuilder.DayList>();
        for (var i = 1; i <= AgentPromptBuilder.UpcomingDays; i++)
        {
            var future = day.AddDays(i);
            upcoming.Add(new AgentPromptBuilder.DayList(future, await _items.GetDayListAsync(future, dayStartHour, ct)));
        }

        // 过去几天的回顾。走的是 GetDayReviewAsync（那天实际发生了什么），
        // 不是界面翻页口径——后者会把同一条逾期欠账在 7 天里各带一遍。
        var review = new List<AgentPromptBuilder.DayList>();
        for (var i = AgentPromptBuilder.ReviewDays; i >= 1; i--)
        {
            var past = day.AddDays(-i);
            review.Add(new AgentPromptBuilder.DayList(past, await _items.GetDayReviewAsync(past, dayStartHour, ct)));
        }

        // ---------- ② 拼提示 ----------

        var now = DateTime.Now;
        // 先物化一次：下面既要逐条标注，又要从「当前这句之前」算出距上次说话多久。
        var recentHistory = history.Skip(Math.Max(0, history.Count - 20)).ToList();

        var messages = new List<ChatMessage>
        {
            new() { Role = "system", Content = await _promptBuilder.Build(day, items, stats, upcoming, review, floating, stages, projectGroups, ct) }
        };

        // 只带最近几轮历史：全部带上的话，聊久了 token 会失控，
        // 而真正影响当前判断的只有最近这几句。
        // （更长的历史压缩进 daily_context 是 M9 的事）
        //
        // 【为什么每条要打时间标注】
        // 纯文本历史会让模型把昨晚深夜和今早当成连续一场（实测上午 10:57 还在说晚安）。
        // "隔了一夜 / 这条是几点说的"必须由代码算好、写成看得见的字，
        // 而不是留一个「现在 HH:mm」让它自己减。标注由 ChatTime 统一生成，
        // 主动开口链路用的是同一个函数，口径只有一份。
        foreach (var m in recentHistory)
        {
            messages.Add(new ChatMessage
            {
                Role = m.Role,
                Content = ChatTime.Mark(m.Content, m.CreatedAt, now),
                CreatedAt = m.CreatedAt
            });
        }

        // 【为什么坐标段要单列一条、且放在历史之后】
        // 模型对靠后的指令权重最高（项目里实测过多次）。把"现在是上午 /
        // 距上次说话隔了多久 / 旧状态默认过期"写成一段硬事实放在这里，
        // 是吃饭事件（18:03 去吃饭、20:10 还劝饭先吃）和催睡觉的直接解药。
        // 最后一条是用户本次说的这句，所以"上一句话"取它之前的最后一条有时间的。
        var lastBeforeCurrent = recentHistory.Count >= 2
            ? recentHistory.Take(recentHistory.Count - 1).LastOrDefault(x => x.CreatedAt.HasValue)?.CreatedAt
            : null;
        messages.Add(new ChatMessage
        {
            Role = "system",
            Content = ChatTime.Coordinate(now, lastBeforeCurrent)
        });

        // 【视野校正，11-22 16:36 截图实测】数据进了最前面的系统提示还不够：
        // 他在同一个会话里连着问「你现在能看到了吗」「你再看看？」，模型被自己前几轮
        // 说过的「看不到 aaa / abc」锚住，顺着旧结论又答了一遍「还是没有喵」。
        // 这类问的是「你自己的状态」，不是「某条挂哪」——所以光写「问归属照那段答」覆盖不到。
        // 靠后的一条 system 权重最高，且直接给出能引用的具体名字，比反复叮嘱「别说看不到」管用。
        var projectNames = string.Join("、", projectGroups.Take(5).Select(g => g.Project.Name));
        var visionNote = $"【视野校正】你现在看得见 {projectGroups.Count} 个大任务（项目），"
            + (string.IsNullOrEmpty(projectNames) ? "" : $"名字包括 {projectNames} 等，")
            + "完整清单和各自下面的任务在【大任务（项目）】段。阶段性目标是另一类壳，别混。";
        messages.Add(new ChatMessage
        {
            Role = "system",
            Content = visionNote
                + "他问「你现在能看到了吗」「你再看看」时，照这段答「能」，并说出具体项目名；"
                + "别说看不到、别让他截图。"
        });

        // 【为什么格式要求要在最后再说一遍】
        // 模型对**靠后**的指令权重最高。系统提示写在最前面，
        // 聊过几轮之后它的约束力会明显下降——实测就是这样：
        // 用户说"你只要回一句话"，它就真只回一句中文，连大括号都不给，
        // 哪怕 API 层已经开了 json_object 模式。
        // 在末尾补一句提醒能把它拉回来，比事后兜底有用得多。
        // 这条消息只发给模型，不进对话记录——它不是任何人说过的话。
        //
        // 【为什么措辞里没有"先确认"三个字】
        // 上一版写的是"回覆前先确认：输出必须是……"，
        // 模型把它理解成"把确认的过程写出来"，于是 reply 里出现了
        // "他只是在打招呼……保持两三句。actions 为空。"这种自言自语。
        // 现在改成直接说两个字段各放什么，不给它发挥的余地。
        messages.Add(new ChatMessage
        {
            Role = "system",
            Content = "输出必须是那个 JSON：think 放你的判断（只有你看得到），reply 放你要对他说的原话。"
                + "不要把你的想法、格式说明或任何备注写进 reply。不要输出 JSON 以外的任何文字。"
        });

        // 【本轮附的图片（2026-12-14「+」截图/粘贴）】
        // 只挂在最后一条 user 消息上（他这一轮说的那句）；历史消息不带图。
        // 只收 data:image/ 开头的 data URL；一条消息最多 4 张。
        var imageUrls = (images ?? Array.Empty<string>())
            .Where(u => !string.IsNullOrWhiteSpace(u) && u.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .ToList();

        if (imageUrls.Count > 0)
        {
            var lastUser = messages.LastOrDefault(m =>
                string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase));

            if (lastUser is not null)
            {
                lastUser.ImageUrls = imageUrls;

                // 明说"这轮带图"：模型看到 content 变成块数组后，需要知道那是他发来的图，
                // 而不是系统塞的什么上下文。看不清就说看不清，别猜。
                messages.Add(new ChatMessage
                {
                    Role = "system",
                    Content = "【这一轮他附带了图片】图片就在他这条消息里，直接看图片回答/办事；"
                        + "看不清或图里没有的信息就说看不清，别猜、别编。"
                });
            }
        }

        var request = new ChatRequest
        {
            Messages = messages,
            JsonMode = true,
            // 把调用者带来的密钥/地址/模型一路带下去：
            // 服务端自己未必配了密钥（分发时不能带），这条链路是唯一的来源。
            Ai = ai,
            // 【为什么 max_tokens 必须给足】
            // V4 系列会先消耗 reasoning token，再输出正式内容。
            // 给小了的表现不是报错，而是"调用成功但内容是空的"——
            // 最难查的那类问题。
            MaxTokens = 8000
        };

        // ---------- ③ 调模型：可能调两次（第一次只是「我要查一下」） ----------
        //
        // 【为什么这里成了循环】
        // 默认视野是「过去 7 天 + 今天 + 未来 7 天」。窗口外的日子模型看不到，
        // 但它可以声明一个只读的 query 动作，系统查完把清单回喂，它再出最终答复。
        // 这就是文档里 L1「工具结果回喂」的第一道门，也是「用户能看到的 AI 都能看到」
        // 这条原则第一次真正落地。查询只读：不写库、不进撤销批次、不经过 ItemTools。
        //
        // 【为什么要有上限】
        // 模型可能每轮都再发一个 query（觉得还没看够），不封顶就是无限烧 token。
        // 所以最多回喂 MaxQueryRounds 次；到上限仍要查，就忽略 query 直接给答复。
        AgentReply? reply = null;

        for (var round = 0; round <= MaxQueryRounds; round++)
        {
            var once = await CallOnceAsync(request, ct);
            if (once.Error is not null)
            {
                return AgentResult.Failed(once.Error);
            }

            var content = once.Content!;

            // 解析：JSON 里截一段、或干脆是纯文本，两条兜底都留着。
            var parsed = ParseReply(content);
            if (parsed is null && round == 0)
            {
                // 坏 JSON：先让它重写一次，多数能救回原话，不用让用户重问。
                // 把坏的原话接回去、补一句「重新按格式输出」，再调一次。
                messages.Add(new ChatMessage { Role = "assistant", Content = content });
                messages.Add(new ChatMessage
                {
                    Role = "system",
                    Content = "你刚才的输出不是合法 JSON。重新输出一次，严格按要求的格式：think / reply / actions / suggestions 四个字段，不要夹任何解释文字。"
                });
                request.Messages = messages;
                request.JsonMode = true;

                var retryOnce = await CallOnceAsync(request, ct);
                if (retryOnce.Error is null && !string.IsNullOrWhiteSpace(retryOnce.Content))
                {
                    content = retryOnce.Content!;
                    parsed = ParseReply(content);
                }
            }

            if (parsed is null)
            {
                // 它没按格式来。先试着从坏 JSON 里捞出「reply」那句话，捞不到就
                // 给一句能接住的话——绝不能把坏 JSON（连同 think 里的自言自语）
                // 原样甩给用户看。这种轮次不会有 query。
                var salvaged = ReplySalvage.Salvage(content);
                return new AgentResult
                {
                    Success = true,
                    Reply = string.IsNullOrWhiteSpace(salvaged)
                        ? "（这句没接好，你再说一遍？）"
                        : CleanReply(salvaged),
                    Outcomes = new List<ActionOutcome>(),
                    BatchId = null,
                    Suggestions = null
                };
            }

            reply = parsed;

            var queries = parsed.Actions.Where(IsQuery).ToList();
            var searches = parsed.Actions.Where(IsSearch).ToList();
            var weathers = parsed.Actions.Where(IsWeather).ToList();
            var usages = parsed.Actions.Where(IsUsage).ToList();
            if ((queries.Count == 0 && searches.Count == 0 && weathers.Count == 0 && usages.Count == 0) || round == MaxQueryRounds)
            {
                break;
            }

            // 【为什么这一轮的其它动作一律不执行】
            // 它同时说「我要查」和「把那条删了」时，那个写动作是基于**还没查到**的信息做的。
            // 先读后写：这一轮只当查询/搜索/天气/使用时长请求，查完让它重新给一次完整的 actions。
            var gathered = new List<string>();
            if (queries.Count > 0)
            {
                gathered.Add(await RunQueriesAsync(queries, ct));
            }
            if (searches.Count > 0)
            {
                // 搜索 key 跟聊天 key 一样随请求带来：谁在用，就烧谁的额度。
                gathered.Add(await RunSearchesAsync(searches, ai?.ApiKey, ai?.SearchApiKey, ct));
            }
            if (weathers.Count > 0)
            {
                gathered.Add(await RunWeathersAsync(weathers, ct));
            }
            if (usages.Count > 0)
            {
                gathered.Add(await RunUsagesAsync(usages, ct));
            }

            var gatherText = string.Join("\n\n", gathered);

            // 把它这一轮的原话接回去，再接上系统查回来的结果。
            // 两条都只在本次请求里，不进对话记录——不是任何人说过的话。
            // 【为什么还要补一条格式提醒】
            // 模型对靠后的指令权重最高（项目里实测过多次）。末尾这条既说清
            // 「现在才是最终答复」，也把格式再压一遍，免得它把查库结果复述给用户。
            // assistant 那条只是它自己申请查询时写下的 JSON，不是对用户说过的话。
            // 不说破，第二轮它可能以为"我已经回过他了"，于是回一句空话或不肯重写 actions。
            messages.Add(new ChatMessage { Role = "assistant", Content = content });
            messages.Add(new ChatMessage
            {
                Role = "system",
                Content = "【系统按你的要求查回来的结果】\n" + gatherText
                    + "\n\n上面是系统查回来的真实结果（日程库或联网搜索），不是他说的原话。"
                    + "紧接着那条 assistant 消息只是你刚才申请查询/搜索时写的东西，**不算你已经回答过他**。"
                    + (round == MaxQueryRounds - 1
                        ? "现在给出**最终**答复：仍按原来的 JSON 格式，reply 放你要对他说的那句话，"
                          + "actions 里放这次真正要做的改动（刚才那一轮的其它动作没有执行，要重新给）。不要再发 query 或 search。"
                        : "如果你还需要查别的（比如时间账、另一天的清单），可以再发一次 query / search；否则现在给出答复，仍按原来的 JSON 格式。")
                    + "搜索结果里没有的信息别自己补，拿不准就标「存疑」；关键事实说「据 XX」。"
                    + "不要把查回来的结果、你的判断或任何格式说明写进 reply。"
            });
            request.Messages = messages;
            request.JsonMode = true;
        }

        // ---------- ④ 执行 ----------
        // query 是只读动作，ItemTools 不认识它，必须在这里剔掉，
        // 否则会多出一条「不认识这个操作」的失败结果显示给他看。
        // 委托（promise）单独处理：写进 promises 表，不进 items、不进撤销批次。
        var growths = reply!.Actions.Where(IsRecordGrowth).ToList();
        var ruleActions = reply!.Actions.Where(IsAddRule).ToList();
        var promises = reply!.Actions.Where(IsPromise).ToList();
        var cancels = reply!.Actions.Where(IsCancelPromise).ToList();
        var actions = reply!.Actions
            .Where(a => !IsQuery(a) && !IsSearch(a) && !IsWeather(a) && !IsUsage(a)
                        && !IsPromise(a) && !IsCancelPromise(a) && !IsFulfillPromise(a)
                        && !IsRecordGrowth(a) && !IsAddRule(a))
            .ToList();

        var outcomes = new List<ActionOutcome>();
        Guid? batchId = null;

        // 【规矩确认：用户这一轮有没有明确同意】
        // 模型说"他同意了"不算数——取最后一条 user 消息自己看一眼。
        // 认不出来宁可拒收（让模型先问一句），也不要替用户把长期约束记下去。
        var currentUserText = history.LastOrDefault(x =>
            string.Equals(x.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content ?? string.Empty;
        var userAgreed = RuleConfirmGate.UserAgreed(currentUserText);

        // 【规矩：落成结构化约束，之后由代码执行】
        foreach (var r in ruleActions)
        {
            var kindText = r.RuleKind?.Trim().ToLowerInvariant();
            var value = r.RuleValue?.Trim() ?? string.Empty;

            var kind = kindText switch
            {
                "time" => RuleKind.TimeUnavailable,
                "object" => RuleKind.ObjectExempt,
                _ => RuleKind.Tone
            };

            // 没带 userConfirmed=true、或用户这轮话里看不出同意 → 拒收，让它先问一句。
            if (r.UserConfirmed != true)
            {
                outcomes.Add(new ActionOutcome { Op = "add_rule", Ok = false, Detail = RuleConfirmGate.AskFirstDetail });
                continue;
            }

            if (!userAgreed)
            {
                outcomes.Add(new ActionOutcome { Op = "add_rule", Ok = false, Detail = RuleConfirmGate.NotAgreedDetail });
                continue;
            }

            // 时间型必须有具体星期几，否则这条规矩执行不了——宁可回一句"没听懂"。
            if (kind == RuleKind.TimeUnavailable && value.Length == 0)
            {
                outcomes.Add(new ActionOutcome { Op = "add_rule", Ok = false, Detail = "没听清是哪天，没记这条规矩" });
                continue;
            }

            var created = await _rules.AddAsync(
                kind,
                kind == RuleKind.TimeUnavailable ? RuleScope.Weekday
                    : kind == RuleKind.ObjectExempt ? RuleScope.Project : RuleScope.Global,
                value,
                r.Title?.Trim() ?? string.Empty,
                ct: ct);

            outcomes.Add(new ActionOutcome
            {
                Op = "add_rule",
                Ok = true,
                Detail = created is null ? "这条规矩没落成" : $"记下了规矩：{created.Summary}（可在「我」页改）",
                Title = created?.Summary
            });
        }

        // 【成就：只进 achievements 表，不进 items、不进撤销批次】
        // 校验放在这里同样是不指望模型自觉：标题空的"成就"落进去，
        // 展柜里就会出现一条谁也看不懂的空条目，而它删起来还得用户动手。
        foreach (var g in growths)
        {
            var title = g.Title?.Trim() ?? string.Empty;

            if (title.Length == 0)
            {
                outcomes.Add(new ActionOutcome { Op = "record_growth", Ok = false, Detail = "没说是哪件事，没有记" });
                continue;
            }

            var created = await _achievements.AddAsync(
                title,
                rank: g.Rank,
                topic: g.Topic,
                note: g.Reason,
                achievedAt: ParseAchievedAt(g.Date),
                relatedItemId: g.Id,
                ct: ct);

            outcomes.Add(created is null
                ? new ActionOutcome { Op = "record_growth", Ok = false, Detail = "没说是哪件事，没有记" }
                : new ActionOutcome { Op = "record_growth", Ok = true, Detail = "已记下这件事", Title = title });
        }

        // 【委托的准入校验放在服务端，不指望模型自觉】
        // 提示词已经写明"要有具体日期、内容要具体"，但模型会漏。
        // 漏掉的后果不是一个错误提示，而是列表里多一条到点问不出来的空委托，
        // 所以这里宁可拒收并告诉它原因（模型会据此重发一条合格的）。
        foreach (var p in promises)
        {
            var content = p.Title?.Trim() ?? "";
            var due = ParseDelegationDue(p.Date, p.Time, dayStartHour);

            if (content.Length == 0)
            {
                outcomes.Add(new ActionOutcome { Op = "promise", Ok = false, Detail = "委托内容为空，没有记" });
                continue;
            }

            if (due is null)
            {
                outcomes.Add(new ActionOutcome { Op = "promise", Ok = false, Detail = "委托缺具体日期，没有记" });
                continue;
            }

            // 带 id = 「等我做完那条再提醒我」：触发条件从时间换成事件。
            var triggerKind = p.Id is null ? PromiseTriggerKind.Time : PromiseTriggerKind.ItemDone;

            var created = await _promises.AddDelegationAsync(
                content, due.Value, null, triggerKind, p.Id, ct);

            outcomes.Add(created is null
                ? new ActionOutcome { Op = "promise", Ok = true, Detail = "同一天已经有这条委托了，没重复记" }
                : new ActionOutcome { Op = "promise", Ok = true, Detail = "已记下委托", Title = content });
        }

        foreach (var c in cancels)
        {
            var ok = c.Id is { } pid && await _promises.CancelAsync(pid, ct);
            outcomes.Add(ok
                ? new ActionOutcome { Op = "cancel_promise", Ok = true, Detail = "已作废这条委托", Id = c.Id }
                : new ActionOutcome { Op = "cancel_promise", Ok = false, Detail = "没找到这条委托，没法作废" });
        }

        // 【时间型规矩：在排程候选被执行之前拦】
        // 他说过"周五别给我排事"，那 AI 自己排到周五的就要拦下来并说清原因；
        // 但手动在界面上排到周五照做（手动操作优先，这条只拦"系统自己决定"的路径）。
        var activeRules = await _rules.GetActiveAsync(ct);

        if (activeRules.Count > 0)
        {
            var blocked = new List<AiAction>();

            foreach (var a in actions)
            {
                if (!string.Equals(a.Op?.Trim(), "create", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(a.Date))
                {
                    continue;
                }

                if (!DateOnly.TryParseExact(a.Date.Trim(), "yyyy-MM-dd", out var targetDay))
                {
                    continue;
                }

                var rule = RuleFilter.BlockingRuleFor(activeRules, targetDay);

                if (rule is not null)
                {
                    blocked.Add(a);
                    outcomes.Add(new ActionOutcome
                    {
                        Op = "create",
                        Ok = false,
                        Detail = $"你说过「{rule.Summary}」，所以 {targetDay:MM-dd} 这条没有排。"
                                 + "要排的话你手动加一次，或者说一句「这次例外」。",
                        Title = a.Title
                    });
                }
            }

            actions = actions.Except(blocked).ToList();
        }

        if (actions.Count > 0)
        {
            var (writeOutcomes, writeBatch) = await _tools.ExecuteAsync(actions, Summarize(actions), ct);
            outcomes.AddRange(writeOutcomes);
            batchId = writeBatch;
        }

        var said = CleanReply(reply.Reply);

        // 【最后一道闸门：不许说空话】
        //
        // 提示词里写了好几遍「reply 必须和实际做的完全一致」，实测没用——
        // 于是这里不靠它自觉：本轮没有一次成功的工具调用，
        // 说「已经帮你勾了 / 记下了 / 排好了」的句子直接删掉；
        // 本轮没有真的落委托，说「我会提醒你 / 我盯着钟」的句子也删掉。
        //
        // 删到一句不剩、而这一轮又确实有失败的操作时，补一句把失败说出来——
        // 宁可承认「没找到那条」，也不让界面上出现一句空的「好的，帮你勾了」。
        var hasSuccess = outcomes.Any(o => o.Ok);
        var hasPromise = outcomes.Any(o => o.Op == "promise" && o.Ok);
        var guard = ReplyGuard.Apply(said, hasSuccess, hasPromise);

        if (guard.RemovedCount > 0)
        {
            _logger.LogWarning(
                "回复里有 {Count} 句「说了没做」被删（动作空话={Action}，机制空话={Mechanism}）",
                guard.RemovedCount,
                guard.RemovedActionClaim,
                guard.RemovedMechanismClaim);
        }

        said = guard.Reply;

        if (string.IsNullOrWhiteSpace(said))
        {
            var failure = outcomes.FirstOrDefault(o => !o.Ok);

            said = failure switch
            {
                null => "（刚才那句没组织好）你说的是这个意思吗？",

                // 「id 不存在」是最常见的一种：这时他要的不是"失败"，是"是哪一条"。
                { Detail: var detail } when detail.Contains("没找到", StringComparison.Ordinal)
                    => "没找到这条，是哪一件？",

                // 规矩没确认就被拒收：把"先问一句"翻译成对他说的问话，而不是复述给模型的指令。
                { Detail: var detail } when detail.Contains("先问一句", StringComparison.Ordinal)
                    => "这条要不要记成规矩？你说了我再记。",

                _ => "没办成：" + failure.Detail + "。"
            };
        }

        return new AgentResult
        {
            Success = true,
            Reply = said,
            Outcomes = outcomes,
            BatchId = batchId,
            Suggestions = SuggestionCleaner.Clean(reply.Suggestions)
        };
    }

}
