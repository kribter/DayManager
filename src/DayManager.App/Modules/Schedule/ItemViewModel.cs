using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.UI;
using DayManager.Core.Modules.Schedule;
using DayManager.Core.Modules.Timer;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 列表里"一行"对应的视图模型。
///
/// 【为什么不让界面直接绑定数据库中的 Item，而要再包一层】
/// 界面需要的东西和数据库存的东西经常不是一个东西：
///   数据库里存 Status = 2（一个整数），界面上要显示"已完成"和灰色文字；
///   数据库里存三个可能为空的时间字段，界面上要显示成一句话"逾期 3 天"。
/// 如果把这些格式化代码写进 XAML，XAML 会变得没法读；
/// 如果写进 Item 实体，Core 层就被界面细节污染了。
/// 所以中间加一层专门做"翻译"，这是 MVVM 里的 VM 的本职工作。
///
/// 【MVVM 三个字母分别是什么】
///   Model    = Item          数据本身，不知道界面的存在
///   View     = MainPage.xaml 界面本身，不含业务逻辑
///   ViewModel= 本类          把 Model 翻译成 View 能直接显示的样子，并处理用户操作
/// 三者分工的意义在于：界面改版不用动数据层，数据层加字段也不用重写界面。
/// </summary>
public partial class ItemViewModel : ObservableObject
{
    private Item _item;

    /// <summary>
    /// 这一行是不是「一直悬着、还没到截止日」那一带的。
    ///
    /// 【为什么由外面传进来，而不是自己根据 DueAt 判】
    /// 「算不算常驻」的判定已经在 Core 的 ItemPresence 里只有一份，
    /// 取数时就用它筛过了。这里再判一遍就是第二处口径，迟早不一致。
    /// 界面只负责「这一行该长什么样」，不负责「它属不属于这一带」。
    /// </summary>
    private readonly bool _isFloating;

    /// <summary>
    /// 这一行是给「哪一天」的清单看的。
    ///
    /// 【为什么要有它】
    /// 「逾期 N 天」原来的减数是系统时钟的今天，跟界面翻到哪天无关：
    /// 翻回 11-20 看一条那天到期的任务，也会写「逾期 5 天」。
    /// 逾期是对"此刻"的判断，回看历史时该以那一天为准。
    ///
    /// 【为什么默认是真实今天】
    /// 常驻带（isFloating）和大任务详情页没有"翻到哪天"这回事，
    /// 它们表达的是「从现在到截止日这一整段」，锚定真实今天才对。
    /// 只有日程页的清单行会传 SelectedDay。
    /// </summary>
    private readonly DateOnly _listDay;

    /// <summary>
    /// 副标题开头要不要带形态词（今天 / 定点 / 期限 / 每天）。
    ///
    /// 【为什么不是所有地方都要】
    /// 日程页需要：十几件事混在一张清单里，不标就分不清哪条明天还会自己回来、
    /// 哪条只到某一天。大任务详情页不需要：那里每行都在同一个项目下，
    /// 层级靠缩进和「几 / 几 件完成」表达，再给每行加两个字只会和缩进打架。
    /// </summary>
    public bool ShowShapeLabel { get; private set; } = true;

    /// <summary>大任务详情页用：关掉形态词并重算副标题。</summary>
    public void HideShapeLabel()
    {
        if (!ShowShapeLabel)
        {
            return;
        }

        ShowShapeLabel = false;
        Refresh();
    }

    public ItemViewModel(Item item, bool isFloating = false, DateOnly? listDay = null, bool isSkippedToday = false)
    {
        _item = item;
        _isFloating = isFloating;
        _isSkippedToday = isSkippedToday;
        // 不传 = 真实今天。常驻带和详情页走这条，行为不变。
        _listDay = listDay ?? DateOnly.FromDateTime(DateTime.Now);
        Refresh();
    }

    /// <summary>
    /// 这一行是「今天跳过的事」那一段里的，不是今日清单里的。
    ///
    /// 【为什么要这个标记】同一个 Skipped 状态有两种出现场合，意思完全不同：
    ///   今日清单里的 Skipped —— 昨天跳的、今天回来了，它就是今天该做的事（标"待办"）；
    ///   跳过那一段里的 Skipped —— 今天刚跳过的，它就是"今天不做了"（标"已跳过"）。
    /// 同一个数据、两种话，只能靠"它在哪一段"来分。
    /// </summary>
    private readonly bool _isSkippedToday;

    /// <summary>这一行是「今天跳过的事」里那一条（不是"昨天跳过、今天回来"的正常待办）。</summary>
    public bool IsSkippedToday => _isSkippedToday;

    /// <summary>底层数据。ViewModel 不隐藏它，方便必要时直接读原始字段。</summary>
    public Item Item => _item;
    public bool IsRoutine => _item.CompletionMode == CompletionMode.PerOccurrence;

    // 仅用于时段排序。留空的开始时间不写入时刻，也不触发定点提醒。
    public int DayOrder
    {
        get
        {
            if (_item.StartAt?.ToLocalTime() is { } start) return start.Hour * 60 + start.Minute;
            if (_item.Shape == ItemShape.DeadlineOnly && _item.DueAt?.ToLocalTime() is { } due)
                return due.Hour * 60 + due.Minute;
            return DayPeriod.Read(_item.Notes) switch
            {
                "上午" => 6 * 60,
                "中午" => 12 * 60,
                "下午" => 13 * 60,
                "课后" => 16 * 60,
                "傍晚" => 17 * 60,
                "晚上" => 19 * 60,
                _ => 24 * 60
            };
        }
    }
    public string When
    {
        get
        {
            if (IsDone) return "";
            if (IsSkippedToday) return Subtitle;
            if (IsCounting) return $"计时中 · {ElapsedMinutes} 分钟";
            if (IsPaused) return $"{DayPeriod.Read(_item.Notes)} 已暂停".Trim();
            if (_item.Shape == ItemShape.DeadlineOnly && _item.DueAt is { } deadline)
            {
                var local = deadline.ToLocalTime();
                if (_isFloating)
                {
                    var days = ItemPresence.DaysLeft(deadline, _listDay);
                    return local is { Hour: 23, Minute: 59 } ? $"还剩 {days} 天" : $"还剩 {days} 天 · {local:HH:mm}";
                }
                return local is { Hour: 23, Minute: 59 } ? "截止" : $"{local:HH:mm} 截止";
            }
            if (_item.StartAt is { } start)
            {
                var end = _item.EndAt?.ToLocalTime();
                return start.ToLocalTime().ToString("HH:mm") + (end is null ? "" : $" – {end:HH:mm}");
            }
            return DayPeriod.Read(_item.Notes) ?? (_item.EstimateMinutes is > 0 ? $"约 {_item.EstimateMinutes} 分钟" : "");
        }
    }

    partial void OnSubtitleChanged(string value) => OnPropertyChanged(nameof(When));


    public Guid Id => _item.Id;

    // 【下面这些带 [ObservableProperty] 的 partial 属性是 CommunityToolkit.Mvvm 的用法】
    // 你只负责声明属性本身，工具会在编译时自动生成它的实现——
    // 除了常规的取值赋之外，还会在值变化时发出"变了"的通知（INotifyPropertyChanged）。
    // 这个通知正是数据绑定的基础：属性值一变，绑了它的控件就自动刷新，
    // 不需要你手动写 Label.Text = xxx。
    // 手写这套通知每个属性要十几行样板代码，用这个特性一行搞定。
    //
    // 【为什么要写成 public partial 属性，而不是老教程里的"私有字段"写法】
    // 老写法是声明 private string title; 让工具去生成 Title 属性。
    // 但在 WinUI 3 / AOT 场景下它生成不了 WinRT 需要的封送代码，编译器会报警告（MVVMTK0045）。
    // 所以现在推荐这种"部分属性"写法：属性由你声明，实现由工具在编译时补全，
    // 看到 partial 就说明"另一半不在这个文件里"。

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Subtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsDone { get; set; }

    [ObservableProperty]
    public partial Color TitleColor { get; set; } = AppColors.Text;

    [ObservableProperty]
    public partial Color CheckColor { get; set; } = AppColors.Muted;

    /// <summary>
    /// 状态徽章要不要显示。待办时不显示——
    /// 每一条都挂个"待办"标签是纯噪音，徽章的价值在于标出**例外**。
    /// </summary>
    [ObservableProperty]
    public partial bool HasStatusBadge { get; set; }

    /// <summary>
    /// 最小启动步骤：「打开文档写个标题」这种两分钟能做完的第一步。
    ///
    /// 【为什么现在要把它显示出来】
    /// 这个字段从数据模型建好那天就在，AI 拆解时也一直给每条都填，
    /// 可它只在拆解结果页露过面——一旦落到日程清单里就再也看不见了。
    /// 于是实际效果是：拆完那会儿看得见"第一步"，过一天想动手时反而没了。
    /// **凡是算出来的东西，一定要显示出来**，不然跟没算一样。
    ///
    /// 【为什么不放在副标题那一行】
    /// 副标题是"什么时候做"（估时 / 截止 / 逾期），
    /// 第一步是"怎么开始"——两件事挤在一行会读成一句话，扫视时两边都丢。
    /// 它单独占一行，正好落在标题下方，也就是人判断"这条怎么下手"时看的地方。
    /// </summary>
    [ObservableProperty]
    public partial string StepText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMinimalStep { get; set; }

    /// <summary>note 的一行摘要（有 note 才显示，清单第三行）。</summary>
    [ObservableProperty]
    public partial string NoteSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasNoteSummary { get; set; }

    /// <summary>
    /// 备注全文（收进卡片 tooltip，2026-12-14 走查 #6：小字三行合两行）。
    /// 卡片上不再常驻显示备注；鼠标悬停卡片能看到原文。
    /// </summary>
    [ObservableProperty]
    public partial string NoteTooltip { get; set; } = string.Empty;

    /// <summary>
    /// 未排时间（黄色小标）：只有日期、没有钟点，且还没了结。
    /// 判据走 Core 的 <c>DayLoadCalculator.IsUnplaced</c>——和提示带、晚间总结同一份。
    /// </summary>
    [ObservableProperty]
    public partial bool IsUnscheduled { get; set; }

    /// <summary>
    /// 推进 / 第一步合并后的那一行（最多一行）：有推进就"推进到：X"，有第一步就"第一步：Y"，
    /// 两者都有用「 · 」接起来。走查 #6 要把小字收到两行以内。
    /// </summary>
    [ObservableProperty]
    public partial string ExtraText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasExtra { get; set; }

    /// <summary>优先级"重要"星标（Priority.High 才亮）。</summary>
    [ObservableProperty]
    public partial bool IsImportant { get; set; }

    /// <summary>拖动时的提示字（"完成"/"跳过"），松手或弹回后清空。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDragHint))]
    public partial string DragHint { get; set; } = string.Empty;

    public bool HasDragHint => !string.IsNullOrEmpty(DragHint);

    /// <summary>
    /// 这一条现在能不能开「先做 10 分钟」。
    ///
    /// 完成和放弃已经了结，再给一个"先做 10 分钟"是自相矛盾；
    /// 跳过过的任务正需要它——那正是"启动不了"的典型。
    /// </summary>
    [ObservableProperty]
    public partial bool CanFocus { get; set; }

    /// <summary>
    /// 状态徽章的颜色。
    ///
    /// 【为什么这里写死色值，而不是去 XAML 里取资源】
    /// 这个文件里 TitleColor / CheckColor 一直都是直接给 Color 对象，
    /// 保持一致比追求"单一来源"重要。代价是改配色时要改两处，
    /// 所以每个值都注明它对应 Colors.xaml 里的哪个语义色。
    /// </summary>
    [ObservableProperty]
    public partial Color StatusColor { get; set; } = AppColors.Muted;

    /// <summary>
    /// 徽章描边用的画刷。
    ///
    /// 【为什么不直接把 StatusColor 绑到 Border.Stroke 上】
    /// Stroke 是 Brush（画刷），不是 Color（颜色）。实测 MAUI 会在赋值时
    /// 帮你把 Color 转成 Brush，所以直接绑也能显示——
    /// 但那是靠框架的一次隐式转换，换版本、换平台都可能变。
    /// 这里在颜色变化时顺手生成同类型的画刷，绑定两端类型严丝合缝，
    /// 不依赖框架的隐式行为。
    /// </summary>
    [ObservableProperty]
    public partial Brush StatusBrush { get; set; } = new SolidColorBrush(AppColors.Muted);

    partial void OnStatusColorChanged(Color value) => StatusBrush = new SolidColorBrush(value);

    /// <summary>
    /// 暂停时整张卡片换的底色。
    ///
    /// 【为什么连卡片底都要换，不只换徽章】
    /// 徽章只有 10px，扫清单的时候眼睛是跳过它的——靠它区分"进行中/暂停"
    /// 等于没有区分。底和边一起换，那一条才会在整列里"安静下来"，
    /// 不需要读字就知道"这些停着"。
    ///
    /// 【为什么默认值必须显式给】
    /// 一旦这里有绑定，Style 里 CardStyle 的 Setter 就被压过去了，
    /// 不再是"没设就跟着样式走"。所以平时要自己填回卡片本来那个底色。
    /// </summary>
    [ObservableProperty]
    public partial Color StatusCardBackground { get; set; } = AppColors.CardPending;

    /// <summary>暂停止色（能透出卡片底）。其余状态透明，徽章只有描边和字。</summary>
    [ObservableProperty]
    public partial Color StatusBadgeBackground { get; set; } = Colors.Transparent;

    /// <summary>
    /// 卡片左边那道竖条的颜色 —— 一个状态最先被看见的地方。
    ///
    /// 【为什么条比底色更早被看见】底色是大面积、低对比的，它决定"这条给人的整体温度"；
    /// 竖条只有 3px，但它是饱和色，扫视时先落到它上面。两者一起换，一条才有"状态"。
    /// </summary>
    [ObservableProperty]
    public partial Color AccentColor { get; set; } = AppColors.AccentPending;

    partial void OnAccentColorChanged(Color value) => AccentBrush = new SolidColorBrush(value);

    /// <summary>竖条的画刷（Stroke/Color 参数类型不同，见 StatusBrush 那段说明）。</summary>
    [ObservableProperty]
    public partial Brush AccentBrush { get; set; } = new SolidColorBrush(AppColors.AccentPending);

    /// <summary>
    /// 标题的删除线。
    ///
    /// 【为什么完成和放弃都要划掉，而只靠变灰不够】
    /// 变灰是一个弱信号：在深色模式下灰字和次要说明文字的灰几乎一样，
    /// 扫一眼分不清"这条做完了"还是"这条是注释"。
    /// 删除线是唯一一个不需要读字就能看出来的"此事已了结"标记。
    ///
    /// 【为什么必须在每次 Refresh 开头先清成"无"】
    /// 它原先只在"完成"和"不做了"两个分支里赋值，其余分支根本不碰。
    /// 后果是具体的一幕：勾上完成 → 划掉；再点一下取消勾选 → **删除线还在**。
    /// （从「更多」菜单里改状态看不出这个毛病，因为那条路会整页重查、
    /// 重新 new 一行 ViewModel，属性回到默认值——同一个 bug 换个入口就藏起来了。）
    ///
    /// 这类 bug 的形态是固定的：**某个属性只在部分分支里被设置**，
    /// 一旦走进另一个分支，它就留在上一次的值上，不报错、也不容易被发现。
    /// 所以凡是"只有少数状态要显示、其余状态不该显示"的显示属性，
    /// 一律先清到默认值，再按需设——不要指望别的分支替你清。
    /// </summary>
    [ObservableProperty]
    public partial TextDecorations TitleDecorations { get; set; }

    /// <summary>
    /// 这一条现在是不是正在走表。
    ///
    /// 【为什么判定必须把"进行中"和"StartedAt 有值"两个数一起看】
    /// 因为暂停是用"把 StartedAt 清空"来表示的（见 ItemRepository.ToggleStartPauseAsync）：
    /// 状态照样是进行中，只是这会儿没在计时。
    /// 只看状态的话，暂停中的条目会被当成"正在计时"，于是继续往上加时间。
    /// </summary>
    /// 【2026-12-23 接回】计时 / 先做 10 分钟回来了：这里恢复旧判据。
    /// 20 秒刷新器（MainViewModel.StartElapsedTicker）只看 IsCounting 的条目，
    /// 界面上的「已进行 N 分钟」和「暂停 / 继续 / 启动」按钮文案也都由它驱动。
    public bool IsCounting =>
        _item.Status == ItemStatus.InProgress && _item.RunningSince is not null;

    /// <summary>是不是"开始过、但现在停着"。</summary>
    public bool IsPaused =>
        _item.Status == ItemStatus.InProgress && _item.RunningSince is null;

    /// <summary>是否进行中（不管此刻在不在计时）。卡片用它加"正在做"的视觉。</summary>
    public bool IsInProgress => _item.Status == ItemStatus.InProgress;

    // 【这里原来还有一个 RunningText：「进行 12 分钟」】
    // 12-02 删掉：徽章右边写「进行 1 分钟」、下一行副标题又写「已进行 1 分钟」，
    // 同一件事在一张卡上说了两遍，而且两个数还会因为刷新节奏不同差一分钟。
    // 计时信息只保留副标题一处（它还顺带说了累计和"超时自动停"）。

    /// <summary>
    /// 启动按钮上写什么：启动 / 暂停 / 继续。
    ///
    /// 【为什么按钮要换字而不是换个图标】
    /// 同一个位置在两种时刻做两件事，靠图标区分要人先记住图标的含义；
    /// 换成字，"点下去会发生什么"就写在那儿了——这也是把二级菜单挪出来的前提：
    /// 挪出来之后每个按钮都得自己说清楚自己是干什么的。
    /// </summary>
    /// <summary>「推进到：第三节第一段」。空 = 没写过。</summary>
    public string ProgressText { get; private set; } = string.Empty;

    /// <summary>有没有写过"停在哪"（卡片上那一行只在写了时才显示）。</summary>
    public bool HasProgress { get; private set; }

    public string StartButtonText =>
        IsCounting ? "暂停" : IsPaused ? "继续" : "启动";

    /// <summary>
    /// 这一条还能不能点启动。
    ///
    /// 完成和「不做了」不给按钮：那两件都已经了结，再给个开始是自相矛盾。
    ///
    /// 【「今天跳过」也不给（2026-12-05 定）】
    /// 跳过 = 今天明确不做。以前这里放行，点了会静默开始计时却仍留在跳过段，
    /// 数字还不刷新，看起来像卡住了。要反悔请走「撤销跳过」——那才是明确的意思。
    /// </summary>
    public bool CanStartPause =>
        _item.Status is ItemStatus.Pending or ItemStatus.InProgress
        || (_item.Status is ItemStatus.Skipped && !_isSkippedToday);

    /// <summary>
    /// 到目前为止累计花了多少分钟。
    ///
    /// 【为什么不把它存成一个固定值，而是每次问都重算】
    /// 正在计时的时候这个值每分钟都在变，
    /// 存下来就得配一套机制去同步它——不如随问随算，永远不会过期。
    /// 算法在 Core 里，跟暂停结算、完成回填共用同一份（见 Core/Planning/Elapsed）。
    ///
    /// 【为什么做完之后要拿 CompletedAt 当截止】
    /// 做完之后 StartedAt 还留着（那是有价值的历史），
    /// 还拿"现在"去算的话，这条的用时会随着你放得越久越长——
    /// 昨天做完的事，今天看能用了一天。
    /// </summary>
    public int ElapsedMinutes =>
        Elapsed.TotalMinutes(
            _item.ActualMinutes,
            _item.RunningSince,
            _item.Status == ItemStatus.Done && _item.CompletedAt is not null
                ? _item.CompletedAt.Value
                : DateTimeOffset.Now);

    /// <summary>
    /// 只把"走表相关的几个值"通知界面刷新一次。
    ///
    /// 【为什么这些 computed 属性要手动发通知】
    /// 它们是每次取值都重新算一遍的只读属性，底下没有存值的字段，
    /// 所以框架无从知道"什么时候变了"。Refresh 之后、每次走字之后都得叫一次，
    /// 否则界面上那句"已进行 12 分钟"会一直停在第一次显示的数字上。
    /// </summary>
    private void NotifyTiming()
    {
        OnPropertyChanged(nameof(ElapsedMinutes));
        OnPropertyChanged(nameof(IsCounting));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(IsInProgress));
        OnPropertyChanged(nameof(StartButtonText));
        OnPropertyChanged(nameof(CanStartPause));
        OnPropertyChanged(nameof(ShowTimerButton));
    }

}
