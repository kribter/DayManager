using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Settings;
using DayManager.App.UI;
using DayManager.App.UI.Drawables;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Data.Common;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Chat;

/// <summary>
/// 对话页的大脑。这是整个软件的核心界面。
///
/// 【这个页面和之前「拆解」页的根本区别】
/// 拆解页是一个表单：填一件事、点按钮、拿到一份计划。
/// 它能做的事从一开始就被限定成"拆任务"这一件。
/// 对话页没有这个限制——你随口说一句，AI 可以新建、改期、改状态、改名、删除，
/// 也可以什么都不改只是回你一句话。
/// 换句话说：**这里是唯一一个"什么都能操作"的地方**，另外三个页面是它的手和眼睛。
///
/// 【为什么改数据不用先确认】
/// 每改一条都弹一次"确定吗"，用起来像在填审批单，
/// 而正在逃避的人最受不了多一道手续。
/// 所以改成：直接改 → 说清楚改了哪几条 → 旁边给一个「撤回」。
/// 撤回的代价低，事前确认的代价高（它拦住的不只是错误，还有正常的动作）。
/// </summary>
public partial class ChatViewModel : ObservableObject
{
    // 【文件地图】2026-12-02 拆分（这个类一度 932 行）：
    //   本文件            —— 常量、构造、以及这张地图
    //   ChatViewModel.Promises.cs —— 承诺账浮层与它用的集合
    //   ChatViewModel.History.cs  —— 历史加载与往上翻页
    //   ChatViewModel.Send.cs     —— 说话：发一条、失败重发、候选回复
    //   ChatViewModel.Undo.cs     —— 撤回 AI 的改动
    // 分部类不改调用点，只是为了「改哪一块就开哪个文件」。


    /// <summary>
    /// 带去给模型的历史条数上限。
    ///
    /// 【为什么要截断】
    /// 对话是跨天延续的（决策 D9），不截断的话三个月后每一轮都要带上几千条历史，
    /// 既慢又贵，而且模型会被早期内容带偏。
    /// 真正的长期记忆不靠堆历史，靠每天结束时的摘要——那是后面要做的事。
    /// </summary>
    private const int HistoryLimit = 20;

    /// <summary>
    /// 打开页面时往回加载多少条。
    ///
    /// 【为什么比带给模型的条数多】
    /// 模型只看最近 20 条就够判断当前情况，但人是往上翻着看的——
    /// 他可能想确认"上次那件事说到哪了"。50 条大约是一周的量，
    /// 再多就该做分页了，现在还没有这个需求。
    /// </summary>
    private const int LoadLimit = 50;

    /// <summary>AI 没回上来时，最多再把同一句原样重问几遍（不含第一次）。</summary>
    private const int MaxRetries = 2;

    /// <summary>两次之间隔多久。1 秒够后端缓过来，又不至于让人干等着。</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly ApiClient _api;
    private readonly BackendGuard _guard;
    private readonly ChatRepository _chat;
    private readonly AiSettings _ai;
    private readonly PromiseRepository _promises;
    private readonly PolicyRepository? _policy;
    private readonly ItemRepository? _items;
    private readonly ActionLogRepository? _actionLogs;

    /// <summary>对话「+」的剪贴板 / 截图能力（Windows 有实现；没有时菜单只剩读文件）。</summary>
    private readonly IChatAttachmentService? _attachments;

    /// <summary>待发图片（截图 / 粘贴进来的）。发送时随这条消息一起给 AI，发完清空。</summary>
    private ChatImageAttachment? _pendingImage;

    /// <summary>输入区上面那条「已附图片」提示显不显示。</summary>
    [ObservableProperty]
    public partial bool HasPendingImage { get; set; }

    /// <summary>「已附 1 张图片（来自截图）……」那句话。</summary>
    [ObservableProperty]
    public partial string PendingImageText { get; set; } = string.Empty;

    /// <summary>「今天从几点算起」的唯一出处（2026-12-05 统一日界）。</summary>
    private readonly DayClock _clock;

    /// <summary>历史只加载一次。切 Tab 回来时 Shell 会再触发，重复加载会把列表翻倍。</summary>
    private bool _loaded;

    /// <summary>
    /// 界面上已经显示了多少条**库里的**记录。翻页时当 skip 用。
    /// 从集合现算，而不是自己维护一个计数器：新消息追加、单条删除、清空都会改变它，
    /// 计数器漏加一次，下一页就会把同一条再捞一遍。
    /// 系统提示（连不上后端之类）没有 id、也不在库里，正好不算。
    /// </summary>
    private int ShownCount => Messages.Count(x => x.Id != Guid.Empty);

    /// <summary>还有没有更早的消息没翻出来。</summary>
    [ObservableProperty]
    public partial bool HasMore { get; set; }

    /// <summary>正在翻上一页。防连点，也用来告诉页面别在这期间滚到底。</summary>
    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    /// <summary>正在往列表**顶部**插旧消息。页面读到它就跳过"新消息滚到底"。</summary>
    public bool IsPrepending { get; private set; }

    public ChatViewModel(ApiClient api, BackendGuard guard, ChatRepository chat, AiSettings ai, AvatarService avatars, PromiseRepository promises, DayClock clock, IChatAttachmentService? attachments = null, PolicyRepository? policy = null, ItemRepository? items = null, ActionLogRepository? actionLogs = null)
    {
        _clock = clock;
        _api = api;
        _guard = guard;
        _chat = chat;
        _ai = ai;
        _promises = promises;
        _attachments = attachments;
        _policy = policy;
        _items = items;
        _actionLogs = actionLogs;
        AiAvatar = new AvatarDrawable(avatars.Ai);
        MyAvatar = new AvatarDrawable(avatars.Me);

        StatusText = "还没说话";

        // 「清空」按钮只在聊过之后出现，集合变了要通知一次，不然它永远不显示。
        // 日期条也一样：从顶部插入一批旧消息后，分界点会整段往后移，
        // 必须按新的顺序重算一遍，不能只给新来的那几条算。
        Messages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasMessages));
            RefreshDayDividers();
        };

        // AI 主动说的话要能立刻看见。它是在后台线程上写进库的，
        // 不订阅就只有下次重新进这个页面时才出现——
        // 而"通知弹了、打开对话页却找不到那句话"是最让人怀疑自己记错的情况。
        WeakReferenceMessenger.Default.Register<ProactiveSpokeMessage>(
            this, (_, _) => _ = AppendLatestAsync());

        // 气泡的底色和文字色是每个气泡取值的那一瞬间算的（BubbleColor / BubbleTextColor），
        // 没人重新取它就永远停在旧值。换主题时对每个气泡叫一遍，让绑定重取。
        WeakReferenceMessenger.Default.Register<ThemeChangedMessage>(
            this, (_, _) => RefreshBubblesForTheme());

        // 右键菜单的「删除这一句」从原生层发过来（菜单挂在 WinUI 控件上，
        // 平台代码拿不到这个 ViewModel）。收到就按命令的规矩走：软删、不弹确认。
        WeakReferenceMessenger.Default.Register<DeleteChatBubbleMessage>(
            this, (recipient, m) => ((ChatViewModel)recipient).DeleteCommand.Execute(m.Bubble));
    }

}
