using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Ai;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Data.Repositories;

namespace DayManager.Api.Services;

/// <summary>
/// 「会动手的 AI」（2026-12-19 朋友核心第一刀重写）。
///
/// 【和旧版最大的区别】
/// 旧版每轮把整个日程/画像/记忆/项目/回顾塞进 system prompt，再让模型输出
/// create / reschedule / rename / delete / promise / add_rule / record_growth 等 13 种动作。
/// 现在：
///   1. 常驻上下文只有人设 + 底线 + 现在 + 回复方式；要看数据 → 自己调读工具
///      （query_items / recall_memory），系统把结果回喂，再出最终答复；
///   2. 写工具只覆盖这一刀保留的核心动作：create_item / update_item / set_status /
///      delete_item / undo_last / save_memory / delete_memory；
///   3. 删除类是高影响：默认关（设置页「AI 权限」），打开后仍要两轮确认——
///      模型带 confirmed=true 且用户这一轮明确同意（HighImpactConfirmGate）；
///   4. suggestions 不再生成（AgentResult.Suggestions 恒为 null，界面自然不显示快捷回复）。
///
/// 【为什么仍然走「JSON 里声明 actions」而不是 function calling】
/// 沿用旧架构：不依赖供应商 tools 协议、每个动作都能被服务端校验、天然可记 ActionLog 撤销。
/// 这次只是把「动作集合」换成了「工具集合」，并把只读工具接进了工具回喂循环。
/// </summary>
public sealed partial class AgentService
{
    private readonly AiProxy _proxy;
    private readonly ItemTools _tools;
    private readonly GoalTools _goalTools;
    private readonly ItemRepository _items;
    private readonly GoalRepository _goals;
    private readonly PolicyRepository _policy;
    private readonly MemoryRepository _memories;
    private readonly ActionLogRepository _logs;
    private readonly ILogger<AgentService> _logger;
    private readonly AgentPromptBuilder _promptBuilder;

    /// <summary>工具注册表（核心 + 以后已启用的插件）：schema / 已知工具 / 读工具判定都从这里来。</summary>
    private readonly ToolRegistry _registry;

    /// <summary>「它现在眼里的你」摘要：每次对话前确保跟上条目（2026-12-23 记忆轮）。测试里可不传。</summary>
    private readonly MemorySummaryService? _summary;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// 最多允许几次「读完再答」的回喂（1 = 最多两次模型调用）。
    /// 读工具是只读的；到上限仍要读就忽略，直接出最终答复。
    /// 封顶理由和旧版一样：模型可能每轮都觉得没看够，不封顶就是无限烧 token。
    /// </summary>
    private const int MaxToolRounds = 3;

    /// <summary>
    /// 高影响删除的「上一轮刚问过、等用户确认」记录：目标 id → 记下的时刻（UTC）。
    ///
    /// 【为什么服务端要自己记，而不是只信模型 / 用户这一句】
    /// 模型可能在同一轮直接带 confirmed=true（首轮用户说「删了吧」），或者用户只是接着
    /// 别的话题说了句「好」。只凭「用户这句像同意」就放行，等于任何一句「好 / 确认」
    /// 都能给任意一次删除授权。记下「问的是哪一条」之后，下一轮只有同一个 id 才能凭
    /// pending（或上一轮 assistant 的删除确认问句）过门；10 分钟没确认就作废。
    ///
    /// 【2026-12-22 P1-D2】pending 只在**紧邻的下一条 user 消息**上有效、且一次性：
    /// 每次进 GateHighImpactAsync 先把已有的 pending 取成快照、再把整表取空（见该方法的注释）；
    /// 本轮新记的留给下一条 user 消息。隔一轮聊别的说「好」不能捡回旧 pending。
    ///
    /// 【AgentService 是 singleton】所以字段放实例上、用 ConcurrentDictionary（跨请求保留、并发安全）。
    /// 数量很小：每次删除最多记一条，顺手清过期的；起新确认时覆盖旧时刻。
    /// </summary>
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _highImpactAsked = new();

    public AgentService(
        AiProxy proxy,
        ItemTools tools,
        GoalTools goalTools,
        ItemRepository items,
        GoalRepository goals,
        PolicyRepository policy,
        MemoryRepository memories,
        ActionLogRepository logs,
        AgentPromptBuilder promptBuilder,
        ILogger<AgentService> logger,
        ToolRegistry? registry = null,
        MemorySummaryService? summary = null)
    {
        _proxy = proxy;
        _tools = tools;
        _goalTools = goalTools;
        _items = items;
        _goals = goals;
        _policy = policy;
        _memories = memories;
        _logs = logs;
        _promptBuilder = promptBuilder;
        _logger = logger;
        _registry = registry ?? ToolRegistry.CreateCore();
        _summary = summary;
    }

    /// <summary>一轮对话：说完话，该动手的顺便动手。</summary>
    public async Task<AgentResult> ChatAsync(
        IReadOnlyList<ChatMessage> history,
        DateOnly? today = null,
        AiOverride? ai = null,
        IReadOnlyList<string>? images = null,
        CancellationToken ct = default)
    {
        // 日界读设置（0–6）：AI 看到的「今天」必须和日程页同一个答案。
        var dayStartHour = await _policy.GetDayStartHourAsync(ct);
        var day = today ?? DayBoundary.Resolve(DateTimeOffset.Now, dayStartHour);
        var now = DateTime.Now;
        var nowOffset = new DateTimeOffset(now);

        // ---------- ① 拼提示（薄上下文：不再注入任何清单 / 画像 / 记忆 / 项目） ----------
        // 【2026-12-23 记忆轮】常驻多一段「它现在眼里的你」摘要（200–300 字，从条目提炼；签名变了先重算）。
        // 条目原文仍不常驻：下面会自动想起相关的 2–5 条，其余靠 recall_memory。摘要失败不拦对话。
        if (_summary is not null)
        {
            try
            {
                await _summary.EnsureFreshAsync(ai, ct: ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "刷新记忆摘要失败，用已存的摘要继续");
            }
        }

        var recentHistory = history.Skip(Math.Max(0, history.Count - 20)).ToList();

        var messages = new List<ChatMessage>
        {
            new() { Role = "system", Content = await _promptBuilder.Build(day, nowOffset, ct) },
            new() { Role = "system", Content = _promptBuilder.BuildToolSchema() }
        };

        // 只带最近几轮历史；每条打时间标注（口径同旧版 ChatTime）。
        foreach (var m in recentHistory)
        {
            messages.Add(new ChatMessage
            {
                Role = m.Role,
                Content = ChatTime.Mark(m.Content, m.CreatedAt, now),
                CreatedAt = m.CreatedAt
            });
        }

        // 时间坐标段（时段 / 距上次说话多久 / 旧状态过期）——短、硬事实，放在历史之后。
        var lastBeforeCurrent = recentHistory.Count >= 2
            ? recentHistory.Take(recentHistory.Count - 1).LastOrDefault(x => x.CreatedAt.HasValue)?.CreatedAt
            : null;
        messages.Add(new ChatMessage
        {
            Role = "system",
            Content = ChatTime.Coordinate(now, lastBeforeCurrent)
        });

        // 【2026-12-23 记忆轮】自动想起：拿他这一句去记忆里找最相关的 1–5 条原文，当背景附上（不命中就不附）。
        // 只是背景：prompt 里写了「不主动提；无关就忽略」。带 id，本轮可据此 update_memory / delete_memory。
        var lastUserForRecall = recentHistory.LastOrDefault(x =>
            string.Equals(x.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content;
        if (!string.IsNullOrWhiteSpace(lastUserForRecall))
        {
            try
            {
                var allMemories = await _memories.GetAllAsync(ct);
                var recallBlock = MemoryRecall.BuildBlock(lastUserForRecall, allMemories);
                if (!string.IsNullOrWhiteSpace(recallBlock))
                {
                    messages.Add(new ChatMessage { Role = "system", Content = recallBlock });
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "自动想起记忆失败，跳过这块背景");
            }
        }

        // 格式提醒放最后（模型对靠后指令权重最高）。措辞沿用旧版：不给它发挥空间。
        messages.Add(new ChatMessage
        {
            Role = "system",
            Content = "输出必须是那个 JSON：think 放你的判断（只有你看得到），reply 放你要对他说的原话。"
                + "不要把你的想法、格式说明或任何备注写进 reply。不要输出 JSON 以外的任何文字。"
        });

        // 本轮附的图片（只挂在最后一条 user 消息上；历史不带图）。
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
            Ai = ai,
            MaxTokens = 8000
        };

        // ---------- ② 调模型：读工具 → 回喂结果 → 再调，直到最终答复 ----------
        AgentReply? reply = null;
        var retriedClaim = false;
        var retriedBadId = false;
        // 本轮是否真的成功跑过读工具并回喂了结果（ReplyGuard 据此放行「我帮你查了 / 看了」）。
        var hasReadSuccess = false;

        for (var round = 0; round <= MaxToolRounds; round++)
        {
            var once = await CallOnceAsync(request, ct);
            if (once.Error is not null)
            {
                return AgentResult.Failed(once.Error);
            }

            var content = once.Content!;

            var parsed = ParseReply(content);
            if (parsed is null && round == 0)
            {
                // 坏 JSON：先让它重写一次，多数能救回原话，不用让用户重问。
                messages.Add(new ChatMessage { Role = "assistant", Content = content });
                messages.Add(new ChatMessage
                {
                    Role = "system",
                    Content = "你刚才的输出不是合法 JSON。重新输出一次，严格按要求的格式：think / reply / actions 三个字段，不要夹任何解释文字。"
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
                // 没按格式来：先试着从句子里捞 reply，捞不到给一句能接住的；绝不把坏 JSON 甩给用户。
                var salvaged = ReplySalvage.Salvage(content);
                return new AgentResult
                {
                    Success = true,
                    Reply = string.IsNullOrWhiteSpace(salvaged) ? "（这句没接好，你再说一遍？）" : CleanReply(salvaged),
                    Outcomes = new List<ActionOutcome>(),
                    BatchId = null,
                    Suggestions = null
                };
            }

            AiDiagnostics.Log($"[agent] 第 {round + 1} 轮解析：replyLen={parsed.Reply?.Length ?? 0} "
                + $"actions=[{string.Join(",", parsed.Actions.Select(OpOf))}] reply=「{parsed.Reply}」");

            // 空 reply：模型把话只说进了 think（实测 deepseek-flash 偶发），先给它一次重说机会
            // （这一轮还没执行任何动作，重说不改库）。重说仍空才走下面的兜底话。
            if (round == 0 && string.IsNullOrWhiteSpace(parsed.Reply))
            {
                var retryMessages = new List<ChatMessage>(messages)
                {
                    new() { Role = "assistant", Content = content },
                    new()
                    {
                        Role = "system",
                        Content = "你刚才的 reply 是空的（只有 think）。重新输出一次：think 里放判断，"
                            + "reply 里放你要对他说的那句完整的话；要办事就把动作放进 actions，纯聊天就 actions 空数组。"
                    }
                };
                request.Messages = retryMessages;
                request.JsonMode = true;

                var retryEmpty = await CallOnceAsync(request, ct);
                request.Messages = messages;

                if (retryEmpty.Error is null && !string.IsNullOrWhiteSpace(retryEmpty.Content))
                {
                    var retryParsed = ParseReply(retryEmpty.Content!);
                    if (retryParsed is not null && !string.IsNullOrWhiteSpace(retryParsed.Reply))
                    {
                        // 【2026-12-23 真机抓到的 bug：重说时把第一轮的读工具动作丢了】
                        // 真机 00:10 用户问「现在还有什么事情要做」：第一轮模型给了
                        // actions=[query_items,query_items] 但 reply 是空的；空 reply 重说时模型只补了 reply、
                        // actions 成了空数组 → 这个分支直接把 parsed 换成重说版，查询动作就丢了——
                        // 系统没查、hasReadSuccess=false，它却按旧上下文编出「19:30 继续看操作系统…还挂着」
                        // 这种不存在的条目（数据库里那两条其实 00:07 已经勾完）。
                        // 修法：重说没给动作时，把第一轮已经发过的 actions 原样并回来（重说给了动作就用重说的）。
                        // 这样读工具照样执行、拿到真实清单后再答；写动作也同理，不会因为补一句 reply 就丢掉。
                        if (retryParsed.Actions.Count == 0 && parsed.Actions.Count > 0)
                        {
                            retryParsed.Actions = new List<AiAction>(parsed.Actions);
                        }

                        content = retryEmpty.Content!;
                        parsed = retryParsed;
                    }
                }
            }

            reply = parsed;

            // 「嘴上说做了、却一个动作都没发」：实测 deepseek-flash 在「确认删除」这种短回复上
            // 偶发只写 reply 不写 actions（回声式地说「删掉了」）。这里在**执行前**给它一次补发机会，
            // 比事后删句有用：删句只能得到一句兜底，补发才知道它是不是真想办。
            // 只在这一轮没有任何动作、且 reply 确实命中 ReplyGuard 的「做了」词表时触发，最多一次。
            if (!retriedClaim && round < MaxToolRounds && parsed.Actions.Count == 0)
            {
                // 预检发生在执行之前：写还没发生，hasSuccessfulAction 传 false；但读可能已经成功回喂过
                // （hasReadSuccess=true 在本轮读回喂分支里置位）。【2026-12-22 P1-B】旧版把读也写死成
                // false，于是「先 query → 最终答『我帮你查了，今天两件事。』」还会被当成空话，多问一轮。
                // 现在：读过了就放行这句；没读过还说「查了」→ hasSuccessfulRead=false，照旧算「声称做了
                // 但没动作」，先让它补发 query_items。
                var preGuard = ReplyGuard.Apply(CleanReply(parsed.Reply!), hasSuccessfulAction: false, hasPromise: false, hasSuccessfulRead: hasReadSuccess);
                if (preGuard.RemovedActionClaim)
                {
                    retriedClaim = true;
                    AiDiagnostics.Log($"[agent] 回复声称做了但 actions 为空，重说一次：reply=「{parsed.Reply}」");
                    messages.Add(new ChatMessage { Role = "assistant", Content = content });
                    messages.Add(new ChatMessage
                    {
                        Role = "system",
                        Content = "你刚才的 reply 声称已经做了某件事，但这一轮 actions 是空的，所以什么都没发生——那句话会被系统删掉。"
                            + "如果这件事确实要办，现在把动作放进 actions 重新输出（删除类先按两轮规则：用户还没明确同意前只问、不发）；"
                            + "如果只是聊天，就照实说没做。不要只声称做了。"
                    });
                    request.Messages = messages;
                    request.JsonMode = true;
                    continue;
                }
            }

            var reads = parsed.Actions.Where(IsReadTool).ToList();

            // 【执行前先核对 id】实测 deepseek-flash 会编一个占位 Guid（如 9e1d4a8c-…-1a2b3c4d5e6f）
            // 直接发 set_status/update_item/delete_item，然后得到「找不到这条记录」。
            // 跨轮的工具结果本来就不会留在对话里，它记不住真实 id 是正常的——
            // 这里在**执行前**拦一次：id 缺失或库里查不到时，不给它执行，而是让它先 query_items 查真实 id，
            // 系统把结果回喂后再重发动作。只重试一次，之后仍错就照常走失败结果。
            if (reads.Count == 0 && round < MaxToolRounds && !retriedBadId)
            {
                var badIds = new List<string>();
                foreach (var a in parsed.Actions.Where(a => OpOf(a) is "update_item" or "set_status" or "delete_item"))
                {
                    if (a.Id is null)
                    {
                        badIds.Add($"{OpOf(a)}（没给 id）");
                    }
                    else if (await _items.GetByIdAsync(a.Id.Value, ct) is null)
                    {
                        badIds.Add($"{OpOf(a)} id={a.Id}");
                    }
                }

                // 【2026-12-20 第二刀：目标 action 同样先核对 id】真实 E2E 实测 deepseek-flash 在
                // 「先放一放」「删目标」这种短句上会编一个占位 Guid（xxx-0000-…）直接发 update_goal /
                // delete_goal，然后得到「找不到这个目标」，它还会照常说「已经放下了 / 删了」。
                // 和 item 同一个办法：id 缺失或库里查不到 → 不执行，先让它 query_goals 查真实 id 再重发。
                // （delete_goal 也在这里拦：否则假的 id 还会污染高影响门的 pending 记录。）
                foreach (var a in parsed.Actions.Where(a => OpOf(a) is "update_goal" or "set_goal_milestones"
                             or "set_goal_next_step" or "schedule_next_step" or "complete_next_step" or "delete_goal"))
                {
                    if (a.Id is null)
                    {
                        badIds.Add($"{OpOf(a)}（没给 id）");
                    }
                    else if (await _goals.GetByIdAsync(a.Id.Value, ct) is null)
                    {
                        badIds.Add($"{OpOf(a)} id={a.Id}");
                    }
                }

                if (badIds.Count > 0)
                {
                    retriedBadId = true;
                    AiDiagnostics.Log($"[agent] id 核对失败，先让它查真实 id：{string.Join("；", badIds)}");
                    messages.Add(new ChatMessage { Role = "assistant", Content = content });
                    messages.Add(new ChatMessage
                    {
                        Role = "system",
                        Content = "【系统先核对了一下 id】你刚发的动作里这些 id 不对："
                            + string.Join("；", badIds)
                            + "。这一轮动作没有执行。跨轮的工具结果不会留在对话里，你记不住旧 id 是正常的——"
                            + "现在先用 query_items（可带 keyword）或 query_goals（可带 keyword）查出真实的 id；系统会把结果回给你，"
                            + "下一轮再重新发写动作。不要编 id，也不要用历史里的旧 id。"
                    });
                    request.Messages = messages;
                    request.JsonMode = true;
                    continue;
                }
            }

            if (reads.Count == 0 || round == MaxToolRounds)
            {
                break;
            }

            // 这一轮只执行只读工具；同轮里的写动作不执行（它可能是基于还没查到的信息做的）。
            var readOps = string.Join(",", reads.Select(OpOf));
            _logger.LogInformation("读工具回喂（第 {Round} 轮）：{Ops}", round + 1, readOps);
            AiDiagnostics.Log($"[agent] 读工具回喂（第 {round + 1} 轮）：{readOps}");

            var gathered = new List<string>();

            var queries = reads.Where(IsQueryItems).ToList();
            if (queries.Count > 0)
            {
                gathered.Add(await RunQueryItemsAsync(queries, day, dayStartHour, ct));
            }

            var recalls = reads.Where(IsRecallMemory).ToList();
            if (recalls.Count > 0)
            {
                gathered.Add(await RunRecallMemoriesAsync(recalls, ct));
            }

            var goalQueries = reads.Where(IsQueryGoals).ToList();
            if (goalQueries.Count > 0)
            {
                gathered.Add(await RunQueryGoalsAsync(goalQueries, day, ct));
            }

            // 读工具确实执行了（结果马上回喂给模型）→ 最终答复可以说「我帮你查了 / 看了」。
            hasReadSuccess = true;

            messages.Add(new ChatMessage { Role = "assistant", Content = content });
            messages.Add(new ChatMessage
            {
                Role = "system",
                Content = "【系统按你的要求查回来的结果】\n" + string.Join("\n\n", gathered)
                    + "\n\n上面是系统查回来的真实结果（日程库 / 目标库 / 记忆库），不是他说的原话。"
                    + "紧接着那条 assistant 消息只是你刚才申请查询时写的东西，**不算你已经回答过他**。"
                    + "现在给出最终答复：仍按原来的 JSON 格式，reply 放你要对他说的那句话；"
                    + "actions 放这次真正要做的改动（刚才那一轮的其它动作没有执行，要重新给）。"
                    + "如果确实还要再查一次，可以再发读工具；否则不要。"
                    + "查回来的结果里没有的信息别自己补；不要把整段结果或格式说明写进 reply。"
            });
            request.Messages = messages;
            request.JsonMode = true;
        }

        // ---------- ③ 执行 ----------
        var actions = reply!.Actions.Where(a => !IsReadTool(a)).ToList();
        var currentUserText = history.LastOrDefault(x =>
            string.Equals(x.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content ?? string.Empty;

        var outcomes = new List<ActionOutcome>();
        Guid? batchId = null;

        // 1) undo_last：先撤上一批 AI 改动，再执行本轮其它写动作（避免把本轮刚写的又撤掉）。
        var undoActions = actions.Where(IsUndoLast).ToList();
        if (undoActions.Count > 0)
        {
            outcomes.AddRange(await RunUndoLastAsync(undoActions, ct));
            actions = actions.Where(a => !IsUndoLast(a)).ToList();
        }

        // 2) 高影响门（删除类）：权限关 → 拒；开了 → confirmed=true、用户这轮明确同意，
        //    并且这一轮确实是在「问过之后」确认的（pending / 上一轮 assistant 问过）。
        //    lead 接 goal 工具时：只需在 Helpers 的 IsHighImpactDelete 里加 delete_goal；
        //    门本身在 GateHighImpactAsync，删除成功后的 pending 清理按 outcome.Id 匹配，不用改。
        // 【2026-12-22 P1-D1】「上一轮问过」不再是一个全局布尔：先取出上一轮 assistant 的删除确认
        // 问句全文，进闸门后再按目标名逐个核对（上轮问 A、这轮发 A+B 只认 A；问 A 发 B 不认）。
        // WasAskedInPreviousTurn 保留为收紧后的粗判（旧断言 / 语义兼容）；细化绑定在 GateHighImpactAsync。
        var historyForGate = recentHistory.Select(m => new DayManager.Core.Entities.ChatMessage
        {
            Role = m.Role,
            Text = m.Content
        }).ToList();
        var previousDeleteQuestion = HighImpactConfirmGate.WasAskedInPreviousTurn(historyForGate)
            ? HighImpactConfirmGate.GetPreviousDeleteQuestion(historyForGate)
            : null;
        var (allowed, gateRefused) = await GateHighImpactAsync(actions, currentUserText, previousDeleteQuestion, ct);
        outcomes.AddRange(gateRefused);

        // 3) 不认识的工具：明确报错并列出可用工具（不猜一个相近的去做）。
        // 【2026-12-23】可用工具 / 是否登记以注册表为准（核心 + 已启用插件）；处理路由仍按名字分派。
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "create_item", "update_item", "set_status", "delete_item", "undo_last"
        };
        var itemActions = new List<AiAction>();
        var goalActions = new List<AiAction>();
        var memoryActions = new List<AiAction>();

        foreach (var a in allowed)
        {
            var op = a.Op?.Trim() ?? string.Empty;
            if (IsSaveMemory(a) || IsUpdateMemory(a) || IsDeleteMemory(a)) memoryActions.Add(a);
            else if (IsGoalWrite(a)) goalActions.Add(a);
            else if (known.Contains(op)) itemActions.Add(a);
            else
            {
                // 【2026-12-22 P1-F Agent 侧】用户只看到一句短的；工具清单是给模型看的内部说明，
                // 放 ModelDetail（回喂模型 / 日志用），不再拼进用户气泡的 Detail。
                outcomes.Add(Fail(a,
                    $"不认识这个操作「{op}」，这次没有执行。",
                    $"不认识这个操作「{op}」。可用的工具只有：{_registry.KnownOpsForError()}。"));
            }
        }

        // 4) 任务写操作：走 ItemTools（同一个仓储校验、同一个 ActionLog 撤销批次）。
        //    同一轮若还有目标写动作，两边共用一个批次号（undo_last 一次全撤）。
        //    【2026-12-22 P2-5b】sharedBatch 只是「传给两边的候选批次号」：最终 AgentResult.BatchId
        //    只取两边实际返回的 batch（writeBatch / goalBatch）；没写出任何日志时必须是 null，
        //    不能把 sharedBatch 赋回（否则库里 0 条 log、气泡却出现「撤回」按钮）。
        var sharedBatch = itemActions.Count > 0 && goalActions.Count > 0 ? Guid.NewGuid() : (Guid?)null;
        if (itemActions.Count > 0)
        {
            var (writeOutcomes, writeBatch) = await _tools.ExecuteAsync(
                itemActions, Summarize(itemActions), ct, sharedBatch);
            outcomes.AddRange(writeOutcomes);
            // 只认 ItemTools 实际返回的批次：entries 为空时它返回 null（P2-5b），这里不拿 sharedBatch 顶上。
            batchId = writeBatch;

            // 【顺手推进目标】AI 用 set_status 把一条「挂着下一段」的日程勾完成（done）时，
            // 和界面勾完成同效：把目标的下一段记进「已走过」并清空下一段。
            // 目标侧的这份改动也写进同一个撤销批次（undo_last 会把 item 和 goal 一起还原）。
            foreach (var a in itemActions.Where(x => OpOf(x) == "set_status"))
            {
                if (ParseStatus(a.Status) != ItemStatus.Done || a.Id is not { } doneItemId)
                {
                    continue;
                }

                if (!writeOutcomes.Any(o => o.Ok && o.Op == "set_status" && o.Id == doneItemId))
                {
                    continue;
                }

                // 【P2-5b】这里只传「已经实际存在的 batchId」当候选，**不传 sharedBatch**：
                // LogNextStepAutoCompletedAsync 在没命中目标时原样退回传入的候选号；若候选是
                // 还没落过日志的 sharedBatch，就会在 AgentResult 里复活出一个幽灵批次。
                // 没有 item 批次时传 null：命中目标它会自己开新批并返回真实批次，没命中就回 null。
                var autoBatch = await _goalTools.LogNextStepAutoCompletedAsync(
                    doneItemId, "完成日程，自动记入已走过", ct, batchId);
                if (autoBatch is not null)
                {
                    batchId = autoBatch;
                }
            }
        }

        // 4b) 目标写操作：走 GoalTools（GoalSnapshot before/after 写 ActionLog，TargetType="goals"）。
        if (goalActions.Count > 0)
        {
            // sharedBatch 只当「候选」传进去：GoalTools 只在真有 entries 时采用并原样返回；
            // 全失败时返回 null → 下面保留 item 侧已实际产生的批次（如有），不会复活 sharedBatch。
            var (goalOutcomes, goalBatch) = await _goalTools.ExecuteAsync(
                goalActions, Summarize(goalActions), ct, batchId ?? sharedBatch);
            outcomes.AddRange(goalOutcomes);
            batchId = goalBatch ?? batchId;
        }

        // 5) 记忆：save_memory / update_memory 日常写、delete_memory 已过高影响门。
        //    三条路都写 ActionLog（TargetType=memories）→ 与同轮日程 / 目标共用一个撤销批次；失败 / 没变化不产生新批。
        foreach (var a in memoryActions)
        {
            ActionOutcome outcome;
            Guid? memBatch;
            if (IsSaveMemory(a))
            {
                (outcome, memBatch) = await SaveMemoryAsync(a, currentUserText, batchId, ct);
            }
            else if (IsUpdateMemory(a))
            {
                (outcome, memBatch) = await UpdateMemoryAsync(a, batchId, ct);
            }
            else
            {
                (outcome, memBatch) = await DeleteMemoryAsync(a, batchId, ct);
            }

            outcomes.Add(outcome);
            batchId = memBatch ?? batchId;
        }

        // 删除成功 → 清掉这条可能刚记下的 pending（本轮 AskFirst / NotAgreed / NotAsked 留下的，
        // 本来是给下一条 user 消息用的；既然已经删成了，就不该再让同一 id 凭它过门）。
        // 进闸门时上一轮的旧 pending 已整表取空；没删成的保留本轮新记的 pending，下一条消息仍可直接确认。
        foreach (var a in allowed.Where(IsHighImpactDelete))
        {
            if (a.Id is { } deletedId && outcomes.Any(o => o.Ok && o.Id == deletedId))
            {
                ForgetHighImpactAsked(deletedId);
            }
        }

        if (outcomes.Count > 0)
        {
            // 回喂模型 / 日志用 ModelDetail（内部原文）；用户气泡只拿 Detail。
            var resultLine = string.Join("；", outcomes.Select(o => $"{o.Op}:{(o.Ok ? "ok" : "fail")}:{o.ModelDetail ?? o.Detail}"));
            _logger.LogInformation("本轮工具结果：{Result}", resultLine);
            AiDiagnostics.Log($"[agent] 本轮工具结果：{resultLine}");
        }

        // ---------- ④ 最后一道闸门：不许说空话 ----------
        // reply 在上面循环里必定已赋值（parsed 非空才会走到 reply = parsed）；! 只是让可空分析闭嘴。
        var said = CleanReply(reply!.Reply!);

        // 这一刀没有「委托」了；但定时任务（create/update 带 time）会由系统在开始前 10 分钟提醒。
        // 所以「到点会提醒你」只有在真的新排/改了一个带钟点的任务时才算真话；其余机制空话照删。
        var hasSuccess = outcomes.Any(o => o.Ok);
        // dueDate + time 是「几点截止」，不会触发开始前 10 分钟提醒（那只认 StartAt）——
        // 所以带了 dueDate 的不能算「到点会提醒你」；schedule_next_step 带 time 才算（它排的是定时日程）。
        var hasTimedReminder = hasSuccess
            && actions.Any(a => ((OpOf(a) is "create_item" or "update_item")
                                 && !string.IsNullOrWhiteSpace(a.Time)
                                 && string.IsNullOrWhiteSpace(a.DueDate))
                                || (OpOf(a) == "schedule_next_step" && !string.IsNullOrWhiteSpace(a.Time)));
        // hasSuccessfulRead：本轮进过读工具回喂分支（读成功）→ 允许「我帮你查了 / 看了」。
        var guard = ReplyGuard.Apply(said, hasSuccess, hasPromise: hasTimedReminder, hasSuccessfulRead: hasReadSuccess);

        AiDiagnostics.Log($"[agent] 回复闸门：before=「{said}」 hasSuccess={hasSuccess} reminder={hasTimedReminder} "
            + $"read={hasReadSuccess} removed={guard.RemovedCount} after=「{guard.Reply}」");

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
            // 兜底按内部原因（ModelDetail）分流；给用户的话保持原来的短句。
            // 旧版拿 Detail 比常量；现在 Detail 是用户可读版，内部原文在 ModelDetail。
            var detail = failure?.ModelDetail ?? failure?.Detail;

            if (failure is not null)
            {
                said = failure switch
                {
                    _ when detail == HighImpactConfirmGate.PermissionOffDetail
                        => "这次没删。删除类操作默认没开——要删的话，得你自己去「设置 → AI → AI 权限」里打开「高影响操作」。",
                    _ when detail == HighImpactConfirmGate.AskFirstDetail
                        || detail == HighImpactConfirmGate.NotAskedDetail
                        || detail == HighImpactConfirmGate.NotAgreedDetail
                        => "还没删——先确认一下：真的要删掉吗？",
                    { Detail: var userDetail } when userDetail.Contains("没找到", StringComparison.Ordinal)
                        => "没找到这条，是哪一件？",
                    _ => "没办成：" + failure.Detail + "。"
                };
            }
            else
            {
                // 【2026-12-22 P2-4】success 且无失败时，不再说「（刚才那句没组织好）你说的是这个意思吗？」
                // （E2E G11：delete_goal 已成功，却回了这句）。改成基于成功 outcome 的中性事实陈述：
                // 「已办好：{Detail}；{Detail}。」最多 3 条。
                var facts = outcomes.Where(o => o.Ok)
                    .Select(o => OutcomeFact(o.Detail))
                    .Where(f => f.Length > 0)
                    .Take(3)
                    .ToList();
                said = facts.Count > 0
                    ? "已办好：" + string.Join("；", facts) + "。"
                    : "（刚才那句没组织好）你说的是这个意思吗？";
            }
        }

        // 【2026-12-22 P2-4】undo_last 成功时，模型仍可能说反话（E2E G12：「我这边没删，所以也谈不上恢复」，
        // 但撤销其实成功了）。撤销结果是硬事实：最终回复直接用成功 outcome 的用户可读事实句覆盖模型原话；
        // 同轮还有别的成功动作就一起拼上（最多 3 条）；还有失败的如实补一句——真失败不能说成成功。
        var undoOk = outcomes.Where(o => o.Op == "undo_last" && o.Ok).ToList();
        if (undoOk.Count > 0)
        {
            var facts = new List<string>();
            foreach (var o in undoOk.Concat(outcomes.Where(o => o.Ok && o.Op != "undo_last")))
            {
                var fact = OutcomeFact(o.Detail);
                if (fact.Length > 0 && !facts.Contains(fact))
                {
                    facts.Add(fact);
                }

                if (facts.Count >= 3)
                {
                    break;
                }
            }

            var text = facts.Count > 0 ? string.Join("；", facts) + "。" : "已撤销上一批 AI 改动。";
            var failedFacts = outcomes.Where(o => !o.Ok)
                .Select(o => OutcomeFact(o.Detail))
                .Where(f => f.Length > 0)
                .Take(2)
                .ToList();
            if (failedFacts.Count > 0)
            {
                text += "另外没办成：" + string.Join("；", failedFacts) + "。";
            }

            said = text;
        }

        return new AgentResult
        {
            Success = true,
            Reply = said,
            Outcomes = outcomes,
            BatchId = batchId,
            // suggestions 先去掉：不再默认冒「现在开始」这类快捷回复。
            Suggestions = null
        };
    }

    // ==================== 高影响确认门（删除类） ====================

    /// <summary>
    /// 高影响删除门：逐个动作判定，返回「放行」与「拒绝的 outcome」。
    ///
    /// 判定顺序（与评审 §2.4 一致；2026-12-22 P1-D1 / P1-D2 收紧）：
    ///   0. 一进闸门：把「本轮之前已有且未过期的 pending」取成快照，然后整表清空（一次性、只对紧邻的
    ///      下一条 user 消息有效）；本轮新记的 pending 留给下一条 user 消息；
    ///   1. 权限没开 → PermissionOff；
    ///   2. 模型没带 confirmed=true → AskFirst（记 pending 给下一轮）；
    ///   3. 用户这一轮的话不算明确同意 → NotAgreed（否定不记；问句 / 含糊话记 pending 给下一轮）；
    ///   4. 快照里没有这个 id，且上一轮 assistant 的删除确认问句没有**点名**这个目标 → NotAsked
    ///      （视为 AskFirst；记 pending 给下一轮）；
    ///   5. 都过 → 放行。
    ///
    /// 目标名解析（P1-D1）：delete_item → 条目标题；delete_goal → 目标名；delete_memory → 记忆内容。
    /// 解析不到名字 → 只能靠 pending 快照，不能靠上一轮问句（安全侧）。
    ///
    /// 拒绝的 outcome：Detail = 用户可读的一句话（App 气泡显示）；ModelDetail = 给模型的原文。
    ///
    /// 【lead 接 goal（delete_goal）时改哪里】
    ///   - Helpers 的 IsHighImpactDelete 加 delete_goal；
    ///   - 本方法不用改：所有删除类都走同一套门和文案；
    ///   - 删除成功后的 pending 清理也不用改（按 outcome.Id 匹配）。
    /// </summary>
    private async Task<(List<AiAction> Allowed, List<ActionOutcome> Refused)> GateHighImpactAsync(
        IReadOnlyList<AiAction> actions,
        string currentUserText,
        string? previousDeleteQuestion,
        CancellationToken ct)
    {
        var allowed = new List<AiAction>();
        var refused = new List<ActionOutcome>();

        // 【2026-12-22 P1-D2】pending 只对「紧邻的下一条 user 消息」有效、且是一次性的：
        // 一进闸门就先把本轮之前已有且未过期的 pending 取成局部快照，然后整表取空。
        //   - 本轮判定只看快照（看不到更早残留的 / 本轮刚记的）；
        //   - 本轮新 Remember（AskFirst / NotAgreed / NotAsked）留给下一条 user 消息；
        //   - 用户否定也一样：快照作废（不恢复），本轮也不记新的；
        //   - 即使这轮模型没发删除动作（actions=[]）也要清——否则隔一轮说句「好」还能捡回旧 pending。
        var now = DateTimeOffset.UtcNow;
        var pendingSnapshot = TakeHighImpactAskedSnapshot(now);

        // 用户这轮明确否定（「不要删」「算了」「我没同意删除」）：本轮不记任何 pending。
        var userNegated = HighImpactConfirmGate.IsExplicitNegation(currentUserText);

        var highAllowed = await _policy.GetBoolAsync(PolicyKeys.AiHighImpactAllowed, false, ct);

        foreach (var a in actions)
        {
            if (!IsHighImpactDelete(a))
            {
                allowed.Add(a);
                continue;
            }

            if (!highAllowed)
            {
                refused.Add(Fail(a, HighImpactConfirmGate.PermissionOffUserText, HighImpactConfirmGate.PermissionOffDetail));
                continue;
            }

            if (a.Confirmed != true)
            {
                // 记 pending（用户没否定时）：下一轮他若说「好 / 确认」并带 confirmed=true，就认这次问过。
                if (!userNegated)
                {
                    RememberHighImpactAsked(a.Id, now);
                }

                refused.Add(Fail(a, HighImpactConfirmGate.AskFirstUserText, HighImpactConfirmGate.AskFirstDetail));
                continue;
            }

            if (!HighImpactConfirmGate.UserConfirmed(currentUserText))
            {
                // 否定 → 不记；问句 / 含糊话（「可以删吗？」「再想想」）→ 记 pending 给下一条 user 消息，
                // 下一轮用户明确同意还能接着确认，不用模型重问一遍。
                if (!userNegated)
                {
                    RememberHighImpactAsked(a.Id, now);
                }

                refused.Add(Fail(a, HighImpactConfirmGate.NotAgreedUserText, HighImpactConfirmGate.NotAgreedDetail));
                continue;
            }

            // 【P1-D1】上一轮 assistant 的删除确认问句必须点名这个目标，才算「上一轮问过」。
            // 问 A 发 B / 问 A 发 A+B → 只有问句里点名的那个放行；问句没提名字 → 都不算。
            var askedInPreviousTurn = false;
            if (previousDeleteQuestion is not null)
            {
                var targetName = await ResolveHighImpactTargetNameAsync(a, ct);
                if (targetName is not null)
                {
                    askedInPreviousTurn = HighImpactConfirmGate.MentionsTarget(
                        previousDeleteQuestion,
                        targetName,
                        IsDeleteMemory(a) ? MemoryTargetPrefixLength : 4);
                }
            }

            if (!IsHighImpactAsked(a.Id, now, pendingSnapshot) && !askedInPreviousTurn)
            {
                // 这一轮还没问过他：首轮一句「删了吧」、或者接着别的话题说「好」都落在这里。
                // 记 pending 给下一条 user 消息；这轮不删。
                if (!userNegated)
                {
                    RememberHighImpactAsked(a.Id, now);
                }

                refused.Add(Fail(a, HighImpactConfirmGate.NotAskedUserText, HighImpactConfirmGate.NotAskedDetail));
                continue;
            }

            allowed.Add(a);
        }

        return (allowed, refused);
    }

    /// <summary>记忆内容通常比事项标题长：点名核对时用前 6 字片段（事项 / 目标用前 4 字）。</summary>
    private const int MemoryTargetPrefixLength = 6;

    /// <summary>
    /// 【P1-D1】解析高影响删除目标的名字，用来核对上一轮 assistant 的删除确认问句有没有点名它。
    /// delete_item → 条目标题；delete_goal → 目标名；delete_memory → 记忆内容。
    /// 解析不到（没 id / 记录不存在 / 已删）→ null：只能靠 pending 快照，不能靠上一轮问句。
    /// </summary>
    private async Task<string?> ResolveHighImpactTargetNameAsync(AiAction a, CancellationToken ct)
    {
        if (a.Id is not { } id)
        {
            return null;
        }

        if (IsDeleteItem(a))
        {
            return (await _items.GetByIdAsync(id, ct))?.Title;
        }

        if (IsDeleteGoal(a))
        {
            return (await _goals.GetByIdAsync(id, ct))?.Name;
        }

        if (IsDeleteMemory(a))
        {
            var all = await _memories.GetAllAsync(ct);
            return all.FirstOrDefault(m => m.Id == id)?.Content;
        }

        return null;
    }

    // ---------- pending：这一轮问过、等用户确认的删除目标（按 id，10 分钟过期） ----------

    /// <summary>
    /// 【P1-D2】进闸门时把「本轮之前已有且未过期」的 pending 取成快照，并把整表取空（一次性）。
    /// 用 TryRemove 逐个取走：过期的、以及不会再被本轮用到的旧记录都一并清掉。
    /// </summary>
    private Dictionary<Guid, DateTimeOffset> TakeHighImpactAskedSnapshot(DateTimeOffset now)
    {
        var snapshot = new Dictionary<Guid, DateTimeOffset>();
        foreach (var key in _highImpactAsked.Keys)
        {
            if (_highImpactAsked.TryRemove(key, out var askedAt)
                && now - askedAt <= HighImpactConfirmGate.PendingTtl)
            {
                snapshot[key] = askedAt;
            }
        }

        return snapshot;
    }

    private void RememberHighImpactAsked(Guid? id, DateTimeOffset now)
    {
        if (id is not { } key)
        {
            return;
        }

        _highImpactAsked[key] = now;
        ForgetExpiredHighImpactAsked(now);
    }

    /// <summary>本轮能不能凭 pending 放行：只看进闸门时取的快照（P1-D2：一次性、紧邻下一条 user）。</summary>
    private static bool IsHighImpactAsked(Guid? id, DateTimeOffset now, IReadOnlyDictionary<Guid, DateTimeOffset> snapshot)
    {
        if (id is not { } key || !snapshot.TryGetValue(key, out var askedAt))
        {
            return false;
        }

        return now - askedAt <= HighImpactConfirmGate.PendingTtl;
    }

    private void ForgetHighImpactAsked(Guid? id)
    {
        if (id is { } key)
        {
            _highImpactAsked.TryRemove(key, out _);
        }
    }

    /// <summary>顺手清过期的（不另开定时器；每次记新 pending 时最多扫几条）。</summary>
    private void ForgetExpiredHighImpactAsked(DateTimeOffset now)
    {
        foreach (var pair in _highImpactAsked)
        {
            if (now - pair.Value > HighImpactConfirmGate.PendingTtl)
            {
                _highImpactAsked.TryRemove(pair.Key, out _);
            }
        }
    }

    private static ActionOutcome Fail(AiAction action, string detail, string? modelDetail = null) => new()
    {
        Op = action.Op ?? string.Empty,
        Ok = false,
        Detail = detail,
        ModelDetail = modelDetail,
        Id = action.Id,
        Title = action.Title
    };

    /// <summary>
    /// 把 outcome.Detail 变成可拼进兜底句的事实片段：去首尾空白、去掉句末标点，避免「。。」「；；」。
    /// 只用于 P2-4 的兜底 / undo_last 成功覆盖，不改 outcome.Detail 本身（界面气泡仍显示原句）。
    /// </summary>
    private static string OutcomeFact(string? detail) =>
        (detail ?? string.Empty).Trim().TrimEnd('。', '；', ';', '，', ',', '、', ' ', '\t', '\r', '\n');
}
