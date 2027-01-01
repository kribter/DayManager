namespace DayManager.Core.Enums;

/// <summary>
/// 一条记录（日程或待办）的生命周期状态。
/// </summary>
public enum ItemStatus
{
    /// <summary>还没开始</summary>
    Pending = 0,

    /// <summary>
    /// 进行中：已经开工，但还没做完。
    ///
    /// 【为什么不能只有 pending 和 done 两种状态】
    /// 这个状态是为你的核心痛点设计的。你说过瓶颈是"知道该做但启动不了"，
    /// 如果只有"未开始/已完成"，那么做到一半的事情在数据上和完全没碰过是一样的，
    /// 既没法告诉你"你已经迈出第一步了"，也没法统计启动到底花了多久。
    /// 有了这个状态，"开始"本身就成为一个值得记录的进步。
    /// </summary>
    InProgress = 1,

    /// <summary>已完成</summary>
    Done = 2,

    /// <summary>
    /// 放弃：承认这件事不做了，永不再出现。
    ///
    /// 【为什么要有"放弃"而不是让用户直接删除】
    /// 放弃和删除在数据意义上是完全不同的：删除是"这条记录是误建的"，
    /// 放弃是"这件事确实存在过，但我决定不做了"。
    /// 保留放弃状态，AI 才能从历史里发现"你常常放弃这一类任务"这类规律。
    ///
    /// 【为什么叫 Abandoned 而不叫 Cancelled】
    /// 需求文档（2.2）里定的五态用的就是"放弃"，代码和文档用同一个词，
    /// 将来读代码不用在脑子里做一次翻译。数值仍是 3，不影响已有的数据。
    /// </summary>
    Abandoned = 3,

    /// <summary>
    /// 跳过：今天不做了，但明天照常回来。
    ///
    /// 【为什么"跳过"要和"放弃"分开——这是五态里最容易做错的一处】
    /// 两者的区别不是文案，是**统计口径**：
    ///   跳过 = 我今天明确决定不做它，那它今天就不该算数（不计入完成率分母）
    ///   放弃 = 真的不做了，必须计入分母
    /// 合成一个态的后果是完成率失真：要么把合理的休息算成失败（挫败感），
    /// 要么把真正的放弃藏起来（自欺）。
    ///
    /// 【"明天照常回来"靠什么实现】
    /// 光有这个状态不够——第二天软件无从知道它是被跳过了还是该重新出现。
    /// 所以配一个 SkippedAt（跳过的时刻），判定规则见 ItemRepository：
    /// **只有"跳过发生在这一天或之后"才算处于跳过态**。
    /// 昨天跳过的，今天自动当作未开始重新出现，不需要每天跑批处理去改状态。
    /// </summary>
    Skipped = 4
}

/// <summary>
/// 第一根轴：这条记录的时间锚点是什么形状（落哪天）。
///
/// 【为什么必须是一个字段，而不是继续靠 StartAt / DueAt 推断】
/// 11-21 出过一次真实事故：定日（「15 号那天做」）和定段（「15 号是最后期限」）
/// 在数据上长得一模一样（StartAt 空 + DueAt 当天最后一刻），
/// 于是常驻带把 18 条按天摊出来的待办全收了进去，显示成「还有 N 天截止」。
/// 根不是阈值调宽调窄，是**形态从来没被当成数据存过，只能被推断**。
/// Item.cs 开头那句「靠可空的时间字段来区分形态」就是当时的写法，现已作废。
///
/// 【为什么默认值是 DayTask】
/// 迁移给历史记录回填时，0 是最保守的一档：绝大多数记录是「某天该做完的事」。
/// 猜错成 DeadlineOnly 会让一堆正经待办突然变成不判成败的常驻项，代价大得多。
///
/// 【这根轴不回答什么】
/// 不回答「是不是每天重复」——那是叠加在它之上的重复轴（RRule / ExDates）。
/// 一条定日记录完全可以同时每周重复，两者正交。
/// </summary>
public enum ItemShape
{
    /// <summary>定日：属于某一天，但没有具体钟点。「今天把作业写了」。</summary>
    DayTask = 0,

    /// <summary>定点：落在某一天的某个钟点。「9 点开会」。</summary>
    Timed = 1,

    /// <summary>定段：不属于任何一天，挂在「从现在到截止日」这一整段。「12-15 交报告」。</summary>
    DeadlineOnly = 2,

    /// <summary>无锚：什么时间都没定，想到什么随手记的。</summary>
    Unanchored = 3
}

/// <summary>
/// 第三根轴：怎么算完成、算几次。
///
/// 【为什么只有三个值】
/// 「守住」（0 点上床睡觉）没有「完成」这个动作，回答不了「算几次」，
/// 所以它不在这里，归到 VerdictMode 那根判成败的线上。
/// 频率相同（每天一次）而判成败相反，靠的正是这两根轴分开。
///
/// 【和重复轴的关系】
/// PerOccurrence 只是**声明**「每一次独立结算、漏做当天封账不滚欠账」；
/// 「每天真的生成一次实例」由 RRule 展开负责，那一套目前有字段零逻辑，本轮不实现。
/// 声明先行，行为后补，界面/统计/AI 才不用各自猜一遍。
/// </summary>
public enum CompletionMode
{
    /// <summary>做一次：整条记录完成一回，默认。</summary>
    Once = 0,

    /// <summary>每次各算一次：重复事项的每一次独立结算，漏做不补、不欠。</summary>
    PerOccurrence = 1,

    /// <summary>按子项汇总：容器自己没有完成按钮，进度由下级叶子算出来。</summary>
    ByChildren = 2
}

/// <summary>
/// 从三根轴读出来的「判不判成败」——但只有「一直不判」需要存。
///
/// 【为什么只有两个值，没有「暂时不判」】
/// 暂时不判是 Shape=DeadlineOnly 且截止日在未来时**算出来的**，
/// 同一条 DueAt 会随时间轴自己翻成判（到期当天）或欠账（过期）。
/// 存成字段就会和 DueAt 打架：到点了谁去改它？改漏了就成了永久不判。
/// 跟项目里「长/中/短是过期规则算出来的，不是入库时手选的标签」同一条规矩。
///
/// 【Never 是干什么的】
/// 「0 点上床睡觉」这类约束没有完成动作，不进清单、不进分母、不滚欠账、不许念。
/// 它不该是可打勾的 item——但只要还是一条 item，就必须有个字段让离线兜底
/// 和各条链路读到「这条不该被点名」，否则「先睡 10 分钟」那种话还会冒出来。
/// </summary>
public enum VerdictMode
{
    /// <summary>判：进清单、进完成率分母，没做会滚欠账。默认。</summary>
    Judged = 0,

    /// <summary>一直不判：守住类，永不进分母，只看长期趋势。</summary>
    Never = 1
}

/// <summary>
/// 这件事的性质：该做的，还是想做的。
///
/// 【为什么要把这两种分开（这是需求第三轮里最关键的一条，编号 C1）】
/// 逃避行为有一条隐藏的成因：一直在还「该做的事」的债，
/// 「想做的事」永远排不上号，于是人只能靠刷视频、打游戏来补偿自己。
/// 封杀娱乐应用没用（替代品是无限的），因为被堵住的是出口，不是缺口。
///
/// 把两类任务放进同一个列表之后，才可能给出一个真正的奖励：
/// 当你做完该做的事，系统主动把「想做的事」顶上来。
/// 这比任何一句"你真棒"都实在——它是真实的、具体的、你本来就想要的。
///
/// 【为什么用枚举而不是往 Tags 里塞一个标记】
/// Tags 是给人看的自由标签，今天写 "想做的"、明天写 "want"、后天写成 "娱乐"，
/// 代码就没法可靠地判断了。这是一个有明确业务含义的分类，必须是强类型。
/// </summary>
public enum ItemKind
{
    /// <summary>该做的：有外部约束或责任，不做会有后果。</summary>
    MustDo = 0,

    /// <summary>想做的：出于兴趣或自我提升，不做也没人追。</summary>
    WantToDo = 1
}

/// <summary>
/// 优先级。刻意只做三档。
///
/// 【为什么不做五档或者"重要紧急四象限"】
/// 选项越多，每次填写的决策成本越高，最后要么全部标成最高优先级失去意义，
/// 要么干脆懒得填。三档是"够用"和"不烦"之间的平衡点。
/// </summary>
public enum Priority
{
    Low = 0,
    Normal = 1,
    High = 2
}

/// <summary>
/// 项目状态。
///
/// 【2026-12-20 第二刀：这个枚举同时是「目标状态」】
/// 目标复用 Project 存，所以状态也复用这一个枚举：
///   Active   = 进行中（还在走）
///   Archived = 先放下（不做了 / 暂时搁置，不是失败）
///   Achieved = 已达成（做成了；「就这样，够了」提前结束也算）
/// 新增的 Achieved 只加值、不改旧值，旧库里 0/1 的含义原样不动。
/// </summary>
public enum ProjectStatus
{
    /// <summary>进行中的项目</summary>
    Active = 0,

    /// <summary>
    /// 已归档。
    ///
    /// 【为什么归档而不是删除】
    /// 项目完成后删除会把里面的任务一并抹掉，历史完成率数据就断了。
    /// 归档保留全部数据，但不再出现在日常界面里。
    /// </summary>
    Archived = 1,

    /// <summary>
    /// 已达成：这件事真的做成了（或用户说「就这样，够了」提前收尾）。
    ///
    /// 【为什么必须和 Archived 分开】
    /// 「先放下」是暂时不做了，不是失败；「已达成」是做成了、值得被记住。
    /// 以前两者共用 Archived，结果「做完了」和「不想做了」在数据上分不开——
    /// 已达成区里混着先放下的目标，用户看到的是「我做成过的事」里躺着一堆没做完的。
    /// </summary>
    Achieved = 2
}

/// <summary>
/// 记录这条数据来自哪类设备。
/// </summary>
public enum DevicePlatform
{
    Windows = 0,
    Android = 1
}

/// <summary>
/// 某一天的性质。干预引擎要根据它调整松紧。
/// </summary>
public enum DayType
{
    /// <summary>普通工作日</summary>
    Workday = 0,

    /// <summary>周末</summary>
    Weekend = 1,

    /// <summary>
    /// 法定节假日。
    ///
    /// 【为什么把节假日和周末分开】
    /// 你的干预规则里，"节假日可以彻底放松"和"周末可以松一点但还是要动一动"
    /// 是两种不同的松紧程度，合并成一个就没法区分了。
    /// </summary>
    Holiday = 2,

    /// <summary>
    /// 调休上班日。
    ///
    /// 【为什么要专门定义这一个】
    /// 这是中国特色：为了凑长假，某些周日要正常上班，某些周五反而放假。
    /// 如果只按"周六周日就是周末"来判断，调休那天的干预力度会错得离谱——
    /// 明明要上班，软件却用周末的宽松标准对待你。
    /// </summary>
    AdjustedWorkday = 3
}

/// <summary>
/// 一次写操作是谁做的。
///
/// 【为什么要区分】
/// 撤销只覆盖 AI 的操作（决策 D4），所以"这条日志能不能撤"首先要看这里。
/// 用户自己的操作不建 undo 栈——改错了改回来就是一步的事。
/// </summary>
public enum ActionActor
{
    User = 0,
    Ai = 1
}

/// <summary>
/// 写操作的类型。
///
/// 【为什么要单独记，而不是统一叫"改了"】
/// 撤销时不同的操作要走不同的反向动作：
///   Create  → 撤销是把它软删掉（它本来就不存在）
///   Update  → 撤销是把改前的快照写回去
///   SoftDelete → 撤销是把墓碑清掉
/// 不分开记，撤销代码里就全是 if 猜。
/// </summary>
public enum ActionType
{
    Create = 0,
    Update = 1,
    StatusChange = 2,
    SoftDelete = 3,
    PolicyChange = 4
}

/// <summary>
/// 一个参数是"怎么变成现在这个值的"。
///
/// 【为什么要记来源】
/// 决策 D8 定了参数由 AI 动态校准，但**用户手动改过的项 AI 不再自动覆盖**（2.7）。
/// 没有这个字段，AI 就分不清"这个值是它上次调的"还是"用户自己定的"，
/// 于是要么把用户的设置改掉，要么永远不敢再调。
/// </summary>
public enum PolicySource
{
    /// <summary>冷启动的默认值，还没被任何人动过。</summary>
    Default = 0,

    /// <summary>AI 依据数据调过。</summary>
    Ai = 1,

    /// <summary>用户自己设的，AI 不得自动覆盖。</summary>
    User = 2,

    /// <summary>
    /// 系统按写死的规则自动算出来的（容量校准这类：不是 AI 拍的，也不是用户设的）。
    /// 单独一类是为了排查时一眼看出"这个数是谁改的"。
    /// </summary>
    System = 3
}

/// <summary>
/// 一个应用属于哪一类。
///
/// 【为什么只有三类，没有"游戏""视频""购物"这种细分】
/// 干预只需要回答一个问题：**现在该不该拦**。
/// 细分标签看起来更聪明，但每个标签都要用户自己维护，而他真正会点的是
/// "这个算娱乐"和"这个别管"两个按钮。多出来的分类只会让设置页变长、让人不想去设。
/// 以后真要做"哪类娱乐最耗时"的统计，再细分也不迟——那时是数据驱动，不是预设。
/// </summary>
public enum AppKind
{
    /// <summary>
    /// 还没标记。判定时先看内置名单，名单里没有就不干预。
    ///
    /// 【为什么"未标记"不能等同于"工作"】
    /// 等同于工作的话，新装的游戏永远拦不住——而你最可能忘记标记的，
    /// 恰恰是刚装上的那个东西。
    /// </summary>
    Neutral = 0,

    /// <summary>娱乐。连续用超过阈值就会被提醒。</summary>
    Entertainment = 1,

    /// <summary>工作。永不提醒，哪怕内置名单里把它算成娱乐（比如用 B 站看网课）。</summary>
    Work = 2
}

/// <summary>
/// ItemStatus 的中文显示名。全局唯一一份。
/// 之前在三处（AgentService / ItemTools / ProactiveService）各写一份，已经漂移
/// （Pending 有「未开始/待办」、Done 有「已完成/完成」、Abandoned 有「放弃/不做了」）。
/// 要改措辞只改这里。
/// </summary>
public static class ItemStatusDisplay
{
    public static string ToDisplayName(this ItemStatus status) => status switch
    {
        ItemStatus.Pending => "未开始",
        ItemStatus.InProgress => "进行中",
        ItemStatus.Done => "已完成",
        ItemStatus.Skipped => "今天跳过",
        ItemStatus.Abandoned => "放弃",
        _ => status.ToString()
    };
}

/// <summary>
/// 承诺账里一条承诺的状态。
///
/// 【为什么"到期"不是状态】
/// 到期是"挂起 + 兑现时间已过"派生出来的触发点，不是存进库的离散状态。
/// 系统在兑现时间到时，把"挂起"的承诺送去兑现：兑现成功 → Done，没兑现 → Expired。
/// </summary>
/// <summary>
/// 委托靠什么触发。
///
/// 【为什么要两种】「明天 20:00 问我报告」是按时间；
/// 「等我写完报告提醒我交」是按事件——时间说不准，那条做完了才有意义。
/// 两种都走同一个 FollowUp 开口（不新开场合），区别只在"什么时候算到点"。
/// </summary>
public enum PromiseTriggerKind
{
    /// <summary>按时间到点。</summary>
    Time = 0,

    /// <summary>等他做完某条任务（TriggerItemId）时触发。</summary>
    ItemDone = 1
}

/// <summary>规矩的类别（定稿 2026-12-04）：时间免打扰 / 对象豁免 / 说话方式。</summary>
public enum RuleKind
{
    /// <summary>某段时间不排事（周五、考试周）。</summary>
    TimeUnavailable = 0,

    /// <summary>某些对象别提、别催（某个项目 / 某类应用）。</summary>
    ObjectExempt = 1,

    /// <summary>说话方式（短一点、别报数字）。只影响措辞，不拦行为。</summary>
    Tone = 2
}

/// <summary>规矩的作用范围。</summary>
public enum RuleScope
{
    /// <summary>按星期几（ScopeValue = Monday…Sunday / Weekend）。</summary>
    Weekday = 0,

    /// <summary>按时间段（考试周之类，用 FromAt/ToAt 圈）。</summary>
    DateRange = 1,

    /// <summary>按项目名。</summary>
    Project = 2,

    /// <summary>按应用名。</summary>
    App = 3,

    /// <summary>全局（主要是语气类）。</summary>
    Global = 4
}

/// <summary>规矩的状态。停用 ≠ 删除。</summary>
public enum RuleStatus
{
    /// <summary>生效中。</summary>
    Active = 0,

    /// <summary>停用了（这周先不管）。</summary>
    Disabled = 1
}

public enum PromiseStatus
{
    /// <summary>挂起：等着到期兑现。</summary>
    Pending = 0,

    /// <summary>已兑现：到期真的做了。</summary>
    Done = 1,

    /// <summary>已过期：到期没做，要交代。</summary>
    Expired = 2,

    /// <summary>已取消：用户说"不用了"。</summary>
    Cancelled = 3
}

/// <summary>
/// 一条记忆属于哪一本（2026-12-22 记忆系统定稿的「三主体」）。
///
/// 【为什么是三本而不是一个标签】
/// 记忆里有三类来源完全不同的话：
///   - 你：他自己的偏好、习惯、重要的人和事 —— 必须来自他真说过的话，不能编；
///   - 它：角色自己的小事（喜好、小习惯、背景小细节）—— 可以从人设出发自己长；
///   - 你们：约定、共同经历 —— 必须真实发生过。
/// 混在一本里，模型分不清哪句可以自己长、哪句必须真实；用户也没法只看「关于我」的那本。
/// 旧数据（72 条）全部默认「你」。
/// </summary>
public enum MemorySubject
{
    /// <summary>关于你（旧数据全部归这里）。</summary>
    You = 0,

    /// <summary>它自己的事（角色设定的小细节，可以虚构）。</summary>
    Ai = 1,

    /// <summary>你们之间（约定 / 共同经历，必须真实）。</summary>
    We = 2
}

/// <summary>
/// 记忆三分类（2027-01-01 生活搭子 Phase 1 · WP1）：按用途分。
/// </summary>
public enum MemoryCategory
{
    /// <summary>偏好：关于用户的客观事实、固定节奏、喜好、重要日子。</summary>
    Preference = 0,

    /// <summary>规矩：明确的“如何对待我 / 如何排程”的行为约束。</summary>
    Rule = 1,

    /// <summary>近况：有时效的短期状态、阶段性在忙的事与近期事件。</summary>
    Recent = 2
}

/// <summary>
/// 记忆四档生命周期（2027-01-01 生活搭子 Phase 1 · WP1）。
/// </summary>
public enum MemoryLifecycle
{
    /// <summary>常驻：长期有效，直到用户改/删或被新话覆盖。</summary>
    Permanent = 0,

    /// <summary>阶段：带大致结束点，到期不删，自动转为待确认。</summary>
    Phase = 1,

    /// <summary>短期：到期直接自动删除（事件日+1天 / 提前结案 / 7天未提及兜底）。</summary>
    ShortTerm = 2,

    /// <summary>待确认：阶段到期或被连续否掉 2 次，立刻停止主动约束，等待用户确认。</summary>
    NeedsConfirm = 3
}

/// <summary>约定的强弱时效（2027-01-01 Phase 1 · WP2）。</summary>
public enum PromiseUrgency
{
    /// <summary>弱时效：受「勿扰」与每日主动熔断上限约束。</summary>
    Weak = 0,

    /// <summary>强时效定点提醒：不受「勿扰」拦截；断网或模型超时 >30s 走本地模板兜底。</summary>
    Strong = 1
}

/// <summary>日程粗颗粒度时段（2027-01-01 Phase 1 · WP4）：仅作排序与避让参考，不锁死具体分钟。</summary>
public enum TimePeriod
{
    /// <summary>未指定粗时段（精确时刻或仅日期无时刻）。</summary>
    None = 0,

    /// <summary>上午（08:00–12:00）。</summary>
    Morning = 1,

    /// <summary>下午（13:00–18:00）。</summary>
    Afternoon = 2,

    /// <summary>晚上（18:00–23:00）。</summary>
    Evening = 3
}

/// <summary>足迹写入来源（Phase 1 · WP5）：用户自记无角标，AI 写入带 AI 角标且 AI 只增不改删。</summary>
public enum AchievementSource
{
    User = 0,
    Ai = 1
}

/// <summary>足迹双维度分类（Phase 1 · WP5）：做成的事 / 非例行生活时刻。</summary>
public enum AchievementCategory
{
    DoneThing = 0,
    LifeMoment = 1
}
