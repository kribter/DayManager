using System.Text.Json.Serialization;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Memory;

namespace DayManager.Api.Models;

/// <summary>
/// 模型要求执行的一个动作。
///
/// 【为什么用这种"结构化动作指令"，而不是行业里更常见的 function calling】
/// function calling 是标准做法，但它要求模型供应商严格支持 tools 协议，
/// 而不同供应商的实现细节（tool_calls 的返回格式、并行调用、参数纠错）差异很大，
/// 一旦某次返回格式不合规，整轮对话就废了。
/// 这里走的是另一条路：让模型在 JSON 里**声明它想做什么**，由我们自己的代码执行。
/// 好处有三个：
///   1. 完全不依赖供应商的 tools 支持，换模型不用改代码；
///   2. 每个动作在执行前都能被我们校验（不存在的 id、非法状态、超出范围），
///      模型说错也不会把数据写坏；
///   3. 天然能记 action_log —— 执行前存 before、执行后存 after，撤销立刻可用。
/// 代价是模型有时会输出我们没定义的 op，那时的处理是**明确报错并告诉它**，
/// 而不是猜一个近似操作去执行。
/// </summary>
public sealed class AiAction
{
    /// <summary>
    /// 工具名（op）。2026-12-19 朋友核心第一刀后的全集：
    ///   读：query_items / recall_memory
    ///   日常写：create_item / update_item / set_status / undo_last / save_memory
    ///   高影响（默认关 + 每次确认）：delete_item / delete_memory
    ///
    /// 读工具由 AgentService 在本轮消化（结果回喂模型，再出最终答复），
    /// 不进 ItemTools；写工具进撤销批次（undo_last 自己不走 ItemTools）。
    /// </summary>
    public string Op { get; set; } = string.Empty;

    /// <summary>目标记录的 Id。create 时不需要。</summary>
    public Guid? Id { get; set; }

    /// <summary>标题。create 与 rename 需要。</summary>
    public string? Title { get; set; }

    /// <summary>
    /// 备注（细节都放这儿）。create / rename 可带，上限 4000。
    ///
    /// 【为什么必须有这个字段】用户报的问题：AI 把材料、链接、步骤全塞进标题，
    /// 清单上一条占三行还没法扫。标题只该是一句话的动作，其余都进备注——
    /// 而在这个字段存在之前，模型**没有任何地方**可以写它们。
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>目标状态（英文枚举名）：pending / in_progress / done / skipped / abandoned。</summary>
    public string? Status { get; set; }

    /// <summary>
    /// 名次或等级，可空。只有 record_growth 用："省三" / "第 12 名" / "一等奖"。
    /// 存文本而不是数字：名次有"前 5%"、等级有"A"，强行数字化会让一半的成就记不下来。
    /// </summary>
    public string? Rank { get; set; }

    /// <summary>主题，可空。只有 record_growth 用：算法 / 前端 / 英语。自述型靠它聚合。</summary>
    public string? Topic { get; set; }

    /// <summary>
    /// 规矩的类别（只有 add_rule 用）：time（时间免打扰）/ object（对象豁免）/ tone（说话方式）。
    /// </summary>
    public string? RuleKind { get; set; }

    /// <summary>
    /// 规矩的范围值（只有 add_rule 用）：星期几（Friday）/ Weeked / 项目名 / 应用名。
    /// </summary>
    public string? RuleValue { get; set; }

    /// <summary>
    /// 用户是否明确同意记这条规矩（只有 add_rule 用）。
    ///
    /// 【为什么让模型显式带这个字段】
    /// 规矩是长期约束，落表就真的由代码执行；缺的是"模型可能不问就落"。
    /// 只靠提示词写"必须问过"拦不住，所以服务端要求显式 true，
    /// 并且还会再看一眼用户这一轮的话是否确实像同意（见 RuleConfirmGate）。
    /// </summary>
    public bool? UserConfirmed { get; set; }

    /// <summary>
    /// 日期，yyyy-MM-dd。create 与 reschedule 里表示「安排/挪到哪一天做」；
    /// query 时是查询起始日。
    ///
    /// 【和 DueDate 的区别，别混】
    /// 只说「12-15 交报告」「下周三之前」、没说哪天动手 → 用 DueDate，
    /// 那是「只有截止日的事」：中间不属于任何一天，一直挂着但不算今天该做完。
    /// 说「明天下午写」「15 号那天做」→ 用 Date，那是把事安排在了具体一天。
    /// </summary>
    public string? Date { get; set; }

    /// <summary>
    /// 只有截止日，yyyy-MM-dd，可空。仅 create 使用。
    ///
    /// 【为什么不能复用 Date】
    /// 复用的话系统分不清「12-15 那天做」和「12-15 是最后期限」——
    /// 后者中间哪天做都行，一旦按 Date 建就会被当成那一天的事，
    /// 到期前整天不出现、AI 还容易顺手把它摊派到各天去拆。
    /// 单独一个字段，AI 才有一句明确的话能说「这条别定死在哪天」。
    /// </summary>
    public string? DueDate { get; set; }

    /// <summary>
    /// 查询结束日，yyyy-MM-dd，可空（不给就只查 date 这一天）。只用于 query。
    /// 一次最多 31 天，超出的由 DayQuery 裁掉并说明。
    /// </summary>
    public string? DateTo { get; set; }

    /// <summary>
    /// 外部查询的查询词 / 地点，可空。search 用它当搜索词，weather 用它当地点（城市名）。
    ///
    /// 【为什么这里要 JsonPropertyName("query")】
    /// 提示词告诉模型「参数：query」，它就写 {"op":"search","query":"..."} 或
    /// {"op":"weather","query":"北京"}。本字段叫 Query，反序列化本来就对得上 query；
    /// 显式写出来是为了钉死这个约定，防止以后有人把它改名成 QueryText 之类，
    /// 又把「接不住 query、搜索词变空、压根没发出去」的坑踩回来
    /// （11-24 实测「连查询词都没送出去」就是字段名和 query 对不上）。
    /// </summary>
    [JsonPropertyName("query")]
    public string? Query { get; set; }

    /// <summary>具体几点，HH:mm。可空，给了就表示"到点开始"。</summary>
    public string? Time { get; set; }

    /// <summary>原因。设为 skipped 时写进来（"今天有事"）。</summary>
    public string? Reason { get; set; }

    /// <summary>预计用时（分钟）。create 时可给。</summary>
    public int? EstimateMinutes { get; set; }

    /// <summary>
    /// 这条是不是阶段性目标（容器），可空。仅 create 使用。
    ///
    /// 【为什么单独一个字段，而不是让 AI 直接填枚举】
    /// ① 形态（定日/定段/定点）由 date / dueDate / time 二选一推导，代码说了算，
    /// 不让模型自己填枚举——它分不清「15 号做」和「15 号截止」，11-21 就栽在这。
    /// ② 容器没有这种歧义：一条要么是装别的事的壳，要么是一件能做完的事。
    /// 只把这一个布尔交给模型，其余分类仍由创建入口写死。
    ///
    /// 【可递归】阶段性目标本身也是一条记录，可以再挂到另一个阶段性目标下
    /// （用 parentTitle），所以「数学竞赛 → 第一章 → 做题」这样的三层能建出来。
    /// </summary>
    public bool? IsStage { get; set; }

    /// <summary>
    /// 父任务（阶段性目标）的标题，可空。仅 create 使用。
    /// 同一批 actions 里先建容器、再建子项，执行器按顺序跑，后一条能找到前一条。
    /// 找不到就明确报错，不猜一个相近的（执行器「不猜」原则）。
    /// </summary>
    public string? ParentTitle { get; set; }

    /// <summary>
    /// 是不是「每次各算一次」的事（每天背单词、每天跑 5km），可空。仅 create 使用。
    ///
    /// 跟 IsStage 同一条规矩：只给模型一个布尔，枚举由创建入口写死，不让它自己填。
    /// 它只是**声明**「每一次独立结算、漏做在那天封账、不滚到明天」；
    /// RRule 的真实展开还没做——**不会自动生成后面几天的实例**，
    /// 所以别在 reply 里许诺「已经排好一周」。
    ///
    /// 只适用于普通定日 / 定点待办；和 dueDate（定段）或 isStage（容器）同给会报错。
    /// </summary>
    public bool? RepeatsDaily { get; set; }

    /// <summary>
    /// 这条是不是「不判成败」的（0 点上床睡觉这类没有完成动作的约束），可空。仅 create 使用。
    ///
    /// **它不是另一类任务**，只是这条记录的一种待遇：不进完成率分母、不算今天该做完、
    /// 不滚欠账、不许被点名催，也不递「先做 10 分钟」。
    /// 之所以要个字段，是因为离线兜底和各条链路得能直接读到「别碰这条」，
    /// 而不是靠标题里有没有「睡」字去猜（11-21 那张「先睡 10 分钟」就栽在猜上）。
    ///
    /// 只适用于普通定日 / 定点待办；和 dueDate（定段）或 isStage（容器）同给会报错。
    /// </summary>
    public bool? NoVerdict { get; set; }

    /// <summary>
    /// 所属项目名，可空。
    ///
    /// 【为什么拆一件事时必须带上它】
    /// 大任务页的进度是"子任务完成比例"算出来的，子任务没有项目归属，
    /// 那个页面就永远是空的——用户拆了八条，却没地方看到"这件事做到哪了"。
    /// 同一件事拆出来的每条都要写**同一个项目名**，系统会把它们归到一起；
    /// 名字相同的项目会被复用，不会每拆一次多建一个。
    /// </summary>
    public string? Project { get; set; }

    /// <summary>
    /// 这个项目的目标完成日期，yyyy-MM-dd，可空。
    /// 只需在拆这件事的第一条上给一次，后面的给不给都一样。
    /// </summary>
    public string? ProjectTarget { get; set; }

    // ================= 2026-12-19 第一刀新增的工具参数 =================

    /// <summary>关键词。query_items 用来搜标题 / 备注；recall_memory 用来搜记忆内容。</summary>
    public string? Keyword { get; set; }

    /// <summary>出处（原话 / 事件）。save_memory 必填：记忆必须带得出它是从哪句话来的。</summary>
    public string? Source { get; set; }

    /// <summary>
    /// 记忆主体（2026-12-23 记忆轮）：you = 关于他的真实事实 / ai = 它自己角色的小事 / we = 你们之间。
    /// 只有 save_memory / update_memory / recall_memory 用；不认识的词按 you 兜底（见 MemorySubjectText.Parse）。
    /// </summary>
    public string? Subject { get; set; }

    /// <summary>记忆内容。save_memory 必填：一句关于用户的事实（不是评价）。</summary>
    public string? Content { get; set; }

    /// <summary>记忆三分类（WP1）：preference / rule / recent。</summary>
    public string? Category { get; set; }

    /// <summary>记忆四档生命周期（WP1）：permanent / phase / short_term / needs_confirm。</summary>
    public string? Lifecycle { get; set; }

    /// <summary>短期或阶段记忆的事件日 / 结束日（yyyy-MM-dd，WP1）。</summary>
    public string? EventDate { get; set; }

    /// <summary>事件驱动提前结案短期记忆（WP1）：true 表示该短期近况已结束，自动结案删除。</summary>
    public bool? EarlyClose { get; set; }

    // ================= Phase 1 · WP2 约定工具参数 =================
    /// <summary>约定第 1 行「触发」规则（create_promise / update_promise）。</summary>
    public string? TriggerRule { get; set; }

    /// <summary>约定第 2 行「动作」规则（create_promise / update_promise）。</summary>
    public string? ActionRule { get; set; }

    /// <summary>约定第 3 行「边界」规则（create_promise / update_promise）。</summary>
    public string? BoundaryRule { get; set; }

    /// <summary>约定强弱时效：strong / weak（create_promise）。</summary>
    public string? Urgency { get; set; }

    /// <summary>是否周期性约定（create_promise）。</summary>
    public bool? IsRecurring { get; set; }

    /// <summary>周期触发表达式（create_promise）。</summary>
    public string? ScheduleExpr { get; set; }

    /// <summary>是否静默/停用（update_promise）。</summary>
    public bool? IsSilenced { get; set; }

    /// <summary>
    /// 高影响操作（delete_item / delete_memory）的确认标记。
    /// 必须**先问过用户、用户这一轮明确同意**，才允许带 true；
    /// 服务端还会再看一眼用户这一轮的话（HighImpactConfirmGate），不是模型说了算。
    /// </summary>
    public bool? Confirmed { get; set; }

    /// <summary>
    /// 重复方式（create_item / update_item）：daily / workdays / weekend；"none" = 取消重复。
    /// 空 = 不改（update_item）或不重复（create_item）。
    /// </summary>
    public string? Repeat { get; set; }

    /// <summary>第一步（最小启动动作），create_item / update_item 可给；update_item 传 "" 清空。</summary>
    public string? MinimalStep { get; set; }

    /// <summary>优先级（create_item / update_item）：high / normal。</summary>
    public string? Priority { get; set; }

    // ================= 2026-12-20 第二刀新增（目标 / 截止时刻） =================

    /// <summary>目标的「为什么 / 终点」一句（create_goal / update_goal）；"" 表示清空。</summary>
    public string? Why { get; set; }

    /// <summary>目标截止日的时刻 HH:mm（create_goal / update_goal）；空 = 没具体时刻（当天 23:59）。</summary>
    public string? DueTime { get; set; }

    /// <summary>
    /// 目标的路标（set_goal_milestones 用：完整、有序的一份；create_goal 时也可以给）。
    /// 带 id = 保留原有路标（及已完成状态）；不带 id = 新增；缺省 = 删掉；顺序 = 新顺序。
    /// </summary>
    public List<AiMilestone>? Milestones { get; set; }

    /// <summary>目标的下一段：标题（create_goal / set_goal_next_step 必填）。</summary>
    public string? NextStepTitle { get; set; }

    /// <summary>目标的下一段：补充说明（可空，可以写「从哪开始 / 做到什么程度」）。</summary>
    public string? NextStepNotes { get; set; }

    /// <summary>目标的下一段：预计分钟数（可空，建议 20–40）。</summary>
    public int? NextStepMinutes { get; set; }

    // ================= Phase 1.5 · W2 / W3 新增 =================

    /// <summary>W2：本次愿意投入时长（分钟），与 EstimateMinutes（预计总用时）和 DueDate（截止日）分离。</summary>
    public int? SessionMinutes { get; set; }

    /// <summary>W3：control_timer 动作（start / pause / complete / focus_10m）。</summary>
    public string? TimerAction { get; set; }

    /// <summary>W3：set_dnd 预设（1h / today / tomorrow / off）。</summary>
    public string? DndPreset { get; set; }

    /// <summary>W3：resolve_memory_confirm 决策（confirm / delete）。</summary>
    public string? ConfirmDecision { get; set; }

    /// <summary>W3：query_time_summary 范围（today / week）。</summary>
    public string? TimeRange { get; set; }

    /// <summary>W3：query_footprints 返回上限。</summary>
    public int? Limit { get; set; }
}

/// <summary>一条路标的输入（给 set_goal_milestones / create_goal 用）。</summary>
public sealed class AiMilestone
{
    /// <summary>已有路标的 Id（来自 query_goals）；不带 = 新增一站。</summary>
    public Guid? Id { get; set; }

    /// <summary>路标名（一句话）。</summary>
    public string? Title { get; set; }

    /// <summary>这一站到了吗。不给 = 沿用原来的状态（新增默认 false）。</summary>
    public bool? Done { get; set; }
}

/// <summary>
/// 模型返回的完整结果：要说的话 + 要做的事。
///
/// 【为什么 reply 和 actions 放在同一个 JSON 里】
/// 决策 B8 定的是"乐观更新"：AI 直接做，做完告诉用户。
/// 如果要求它先问再做，每改一条都要多一轮往返，等二三十秒再问一遍"可以吗"——
/// 那是在给逃避找借口的时间。
/// 所以让它一次把"我做了什么"和"我为什么这么改"说清楚，
/// 用户不同意就点撤销（action_log 已经记好了）。
/// </summary>
public sealed class AgentReply
{
    /// <summary>
    /// 模型的草稿纸：**不给用户看**，后端读完就丢。
    ///
    /// 【为什么要有这个字段】
    /// deepseek-flash 是推理模型，它本来会先把"他在问什么、我该怎么答"想一遍。
    /// 但输出被强制成 JSON 之后，那一段思考没有地方放，
    /// 它就把思考过程写进了 reply —— 实测库里出现过这样的回复：
    /// "他只是在打招呼，我上一条把他当成要启动任务了。要承认这一点，短，不啰嗦……
    ///  保持两三句。actions 为空。"
    /// 用户看到的是 AI 在自言自语，而且它会越学越像：
    /// 那条脏回复进了历史之后，模型照着自己的上一条继续这么写。
    ///
    /// 给一个明确的落点，它就不用往 reply 里塞了。这比事后清洗可靠——
    /// 判断"这句话是不是自言自语"永远是猜，而让它没理由自言自语不用猜。
    /// </summary>
    public string? Think { get; set; }

    /// <summary>给用户看的话。</summary>
    public string Reply { get; set; } = string.Empty;

    /// <summary>要执行的动作。可以为空（只是聊天，不改数据）。</summary>
    public List<AiAction> Actions { get; set; } = new();

    /// <summary>
    /// 你猜他下一句会说什么，界面上做成输入框上方的一排快捷回复。
    ///
    /// 【为什么是"他可能说的话"，而不是"我要问他的问题"】
    /// 原先这里叫 questions（AI 追问 + 它的猜测），渲染成回复下方的一组输入框。
    /// 实测的问题是：那一组输入框把 AI 的回复顶出了屏幕——
    /// 用户问完一句，想看它说什么，结果先看到三行要填的框。
    /// 追问的入口不该是表单，话说不该被控件挤走。
    ///
    /// 改成：缺的信息**直接在 reply 里问出来**（一句话，一个问号）；
    /// 这里只放"他看到这句话之后最可能回的那几句"，
    /// 点一下就发出去，省掉打字——对一个启动困难的人来说，
    /// "点一下"和"想一句完整的回答"是两种代价。
    /// </summary>
    public List<string>? Suggestions { get; set; }
}

/// <summary>
/// 一轮对话的完整结果。
///
/// 【为什么要把执行结果和批次号一起返回】
/// 客户端拿到回复后要能立刻显示两件事：
///   1. 改了哪几条（一条都没说清楚的话，用户会以为 AI 在吹牛）
///   2. 撤销入口（batchId 直接就是撤销按钮的参数）
/// 分开两次请求去拿，界面上就会出现"话先出来了、改动列表后到"的错位。
/// </summary>
public sealed class AgentResult
{
    public bool Success { get; set; }

    /// <summary>失败原因。成功时为空。</summary>
    public string? Error { get; set; }

    /// <summary>AI 说的话。</summary>
    public string Reply { get; set; } = string.Empty;

    /// <summary>实际执行的动作与结果。</summary>
    public List<ActionOutcome> Outcomes { get; set; } = new();

    /// <summary>这批改动的批次号。非空表示可撤销。</summary>
    public Guid? BatchId { get; set; }

    /// <summary>猜他下一句会说什么，界面上做成输入框上方的一排快捷回复。</summary>
    public List<string>? Suggestions { get; set; }

    /// <summary>Phase 4 · P4-1：随本轮回复下发的声明式 JSON 交互卡片（纯原生渲染，零脚本注入）。</summary>
    public List<DayManager.Core.Modules.Plugins.DeclarativeCardPayload>? Cards { get; set; }

    /// <summary>有没有真的改动数据。</summary>
    public bool Changed => Outcomes.Count > 0;

    public static AgentResult Failed(string error) => new() { Success = false, Error = error };
}

/// <summary>一个动作的执行结果。执行失败也要说清楚，不能静默跳过。</summary>
public sealed class ActionOutcome
{
    [JsonPropertyName("op")]
    public string Op { get; set; } = string.Empty;

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    /// <summary>一句话说明做了什么，或为什么没做。</summary>
    [JsonPropertyName("detail")]
    public string Detail { get; set; } = string.Empty;

    /// <summary>
    /// 只给模型看的原文（例如「先问用户一句…」这类内部指令）；**绝不显示给用户**。
    /// Detail 只放用户可读的一句话；回喂模型时用 ModelDetail ?? Detail。
    /// 这样模型内部指令不会再从 Outcome 气泡里漏出去（2026-12-20 评审 P1-4）。
    /// </summary>
    [JsonPropertyName("modelDetail")]
    public string? ModelDetail { get; set; }

    /// <summary>受影响的记录 Id（新建时是新的 Id）。</summary>
    [JsonPropertyName("id")]
    public Guid? Id { get; set; }

    /// <summary>标题，界面上用来显示"改了哪几条"。</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }
}
