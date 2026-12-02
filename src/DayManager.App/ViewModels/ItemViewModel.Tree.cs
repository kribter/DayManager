using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.App.Services;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;

namespace DayManager.App.ViewModels;

/// <summary>
/// ItemViewModel 的一部分（大任务详情页：缩进、阶段进度、是否可以往里加）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ItemViewModel
{
    // ---------- 大任务详情页：这一行在树里的位置 ----------
    //
    // 日程页不用这几个（默认第 0 层、不是容器、没有阶段进度文案），
    // 所以同一行 ViewModel 能在两个页面复用，不必为详情页另造一套模板。
    // 树怎么组装是 Core/Planning/ProjectTree 的纯函数，这里只负责「摆出来」。

    /// <summary>第几层：0 = 顶层阶段，或直接挂在大任务下的叶子。</summary>
    [ObservableProperty]
    public partial int Depth { get; set; }

    /// <summary>整行左缩进。直接绑 Grid.Padding，不需要值转换器。</summary>
    /// 【为什么每层从 16 收到 10】
    /// 框套框之后，层级已经靠「框线 + 底色」表达，缩进只做轻微辅助；
    /// 16px 一档叠三四层就把横向空间吃光了，手机端尤其明显。
    public Thickness RowPadding => new(4 + Depth * 10, 8, 4, 8);

    /// <summary>容器框的底色，按层数逐级加深一档蓝。</summary>
    /// 【为什么封顶在 3 档】超过 3 层再加深会越来越黑，看着像色块糊成一团；
    /// 4 层及以上停在同一档，层级改由缩进和框线表达。
    /// 【深色模式待做】现在只做浅色，深色下这几个浅蓝会偏亮，后面统一配。
    public Color ContainerBackground => Depth switch
    {
        0 => Color.FromArgb("#F3F7FC"),
        1 => Color.FromArgb("#EAF1F9"),
        2 => Color.FromArgb("#E0EAF5"),
        _ => Color.FromArgb("#E0EAF5"),
    };

    partial void OnDepthChanged(int value)
    {
        OnPropertyChanged(nameof(RowPadding));
        OnPropertyChanged(nameof(ContainerBackground));
    }

    /// <summary>
    /// 容器（阶段性目标）：没有完成按钮、不进分母，只显示下级进度。
    /// 是不是容器由 Core 的 ItemAxes.IsContainer 判，这里不另写一遍。
    /// </summary>
    [ObservableProperty]
    public partial bool IsContainer { get; set; }

    public bool IsLeaf => !IsContainer;
    public bool ShowTimerButton => !IsContainer && CanStartPause;
    public bool HasStageProgress => IsContainer && !string.IsNullOrEmpty(StageProgressText);

    partial void OnIsContainerChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLeaf));
        OnPropertyChanged(nameof(ShowTimerButton));
        OnPropertyChanged(nameof(HasStageProgress));
    }

    /// <summary>容器行的下级进度，例如「1 / 3 件完成」。叶子行留空。</summary>
    [ObservableProperty]
    public partial string StageProgressText { get; set; } = string.Empty;

    partial void OnStageProgressTextChanged(string value) =>
        OnPropertyChanged(nameof(HasStageProgress));

    /// <summary>容器是否已展开（「以后」栏大任务树用）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StageToggleText))]
    public partial bool IsExpanded { get; set; }

    public string StageToggleText => IsExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight;

    /// <summary>
    /// 每过一小会儿叫一次：重算那句"已进行几分钟"，值变了就让绑定自己刷新。
    ///
    /// 【为什么不等用户操作再刷】
    /// 计时数字存在的全部意义就是"它在走"。
    /// 一个不会自己动的秒表等于没有计时，人只会去别处看时间。
    /// </summary>
    public void RefreshElapsed()
    {
        Subtitle = BuildSubtitle();
        NotifyTiming();
    }

    /// <summary>
    /// 用新的数据替换内部实体，并重算所有展示用的属性。
    /// 状态改变后调用它，界面上对应的那一行就会自动更新。
    /// </summary>
    public void Update(Item item)
    {
        _item = item;
        Refresh();
    }

    /// <summary>
    /// 正文文字的颜色必须跟着当前主题走。
    ///
    /// 【为什么不能写死 Colors.Black】
    /// 深色模式下黑色文字会直接消失在黑背景里。
    /// 这是新手做界面最容易踩的坑之一：本机看着没问题，换个主题就瞎。
    ///
    /// 【为什么走 AppColors 而不是在这里判断 RequestedTheme】
    /// 这个软件允许用户在软件内部选深浅（多数人的系统是浅色，
    /// 但编辑器、浏览器都被他自己设成了深色），
    /// 只看系统的 RequestedTheme 会跟用户在软件里选的结果不一致。
    /// 判断逻辑收在 AppColors 里，这里只管说"我要正文色"。
    /// </summary>
    private static Color PrimaryTextColor => AppColors.Text;

    private void Refresh()
    {
        // 每个显示属性在每一轮都要有一个确定的值：
        // 尤其是"只有部分状态才显示"的那些（删除线、徽章），先清干净，
        // 否则上一次的残留会留到下一次——详见 TitleDecorations 的注释。
        TitleDecorations = TextDecorations.None;
        HasStatusBadge = false;
        HasMinimalStep = false;
        CanFocus = false;
        StepText = string.Empty;
        // 边框色跟着状态走（未开始灰 / 进行中橙 / 完成绿），所以每一轮先把状态色
        // 清回默认灰，再让各分支按需覆盖——否则「进行中 → 待办」会残留橙色边框。
        StatusColor = AppColors.Muted;

        // 【卡片皮肤也每轮先清回"未开始"那一套】
        // 不清的话，暂停过的那条一旦变成别的状态（比如点了完成），
        // 卡片还会留着那块暖色底，像没保存成功。橙条同理。
        StatusCardBackground = AppColors.CardPending;
        StatusBadgeBackground = Colors.Transparent;
        AccentColor = AppColors.AccentPending;

        Title = _item.Title;
        IsDone = _item.Status == ItemStatus.Done;

        // 下面每个分支还要把徽章的两个属性（显示与否 / 颜色）一起设：
        // 漏掉 HasStatusBadge 的表现是"颜色对了但看不见"，
        // 漏掉 StatusColor 的表现是"看见了但是灰色"，两种都不会报错。
        switch (_item.Status)
        {
            case ItemStatus.Pending:
                // 白底 + 灰条：清单上大多数行都是它，不能给底色——
                // 每行都有颜色的话，"特别的那几条"就不特别了。
                StatusText = "待办";
                HasStatusBadge = false;
                TitleColor = PrimaryTextColor;
                CheckColor = AppColors.Muted;
                break;

            case ItemStatus.InProgress:
                // 【这里分两支：表在走 = "进行中"，表停着 = "暂停"】
                // 数据层只有 InProgress 一个状态，暂停是用"清空 StartedAt"表示的
                // （见 ItemRepository.ToggleStartPauseAsync）。所以卡片必须自己分，
                // 否则两件不同的事会顶着同一个橙色徽章，用户看见"进行中"却找不到人，
                // 只有心里知道"我好像停过"——状态显示就白设了。
                if (IsPaused)
                {
                    StatusText = "暂停";
                    HasStatusBadge = true;
                    // 字和边不是一个色：边走浅一号的 #F0C99A，字走 #8A5420。
                    // StatusBrush 平时是从 StatusColor 推出来的，这里得手动改，
                    // 否则徽章边框会跟着字一起变成深褐，卡片就"重"回去了，不再是暂停的静。
                    StatusColor = AppColors.BadgePausedText;
                    StatusBrush = new SolidColorBrush(AppColors.BadgePausedBorder);
                    StatusCardBackground = AppColors.CardPaused;
                    StatusBadgeBackground = AppColors.BadgePausedBg;
                    AccentColor = AppColors.AccentPaused;
                    TitleColor = AppColors.BadgePausedText;
                    CheckColor = AppColors.BadgePausedText;
                }
                else
                {
                    StatusText = "进行中";
                    HasStatusBadge = true;
                    StatusColor = AppColors.BadgeProgressText;
                    StatusBrush = new SolidColorBrush(AppColors.BadgeProgressBorder);
                    StatusCardBackground = AppColors.CardProgress;
                    StatusBadgeBackground = AppColors.BadgeProgressBg;
                    AccentColor = AppColors.AccentProgress;
                    TitleColor = PrimaryTextColor;
                    CheckColor = AppColors.AccentProgress;
                }
                break;

            case ItemStatus.Done:
                StatusText = "完成";
                HasStatusBadge = true;
                StatusColor = AppColors.BadgeDoneText;
                StatusBrush = new SolidColorBrush(AppColors.BadgeDoneBorder);
                StatusCardBackground = AppColors.CardDone;
                StatusBadgeBackground = AppColors.BadgeDoneBg;
                AccentColor = AppColors.AccentDone;
                // 完成的事项降低视觉权重，让视线自然落到还剩下的事情上。
                // 用 AppColors.Faint 而不是 Colors.Gray：深色模式下的灰太亮，
                // 划掉的和没划的看着差不多，等于没划。
                TitleColor = AppColors.Faint;
                CheckColor = AppColors.AccentDone;
                TitleDecorations = TextDecorations.Strikethrough;
                break;

            case ItemStatus.Abandoned:
                StatusText = "不做了";
                HasStatusBadge = true;
                StatusColor = AppColors.Muted;
                TitleColor = AppColors.Faint;
                CheckColor = AppColors.Muted;
                TitleDecorations = TextDecorations.Strikethrough;
                break;

            case ItemStatus.Skipped:
                // 【为什么走到这里它就不是"跳过"，而是正常待办】
                // "跳过"只对跳过发生的那一天有效，这是个查询层面的保证：
                // 当天跳过的记录根本不会出现在这一天的清单里（见 ItemRepository.IsHiddenOn）。
                // 所以凡是能出现在清单上的 Skipped，都是**已经回来**的——
                // 昨天说"今天再做"，今天打开就看见它，那它就是今天该做的事。
                // 要是这时还顶着"已跳过"的灰色标记，用户会以为自己昨天已经处理过它了，
                // 于是一个本来要做的东西被安静地晾在那儿。
                //
                // 跳过次数不是用来责备人的，是给"这事是不是根本不该做"留线索：
                // 反复跳过 = 启动成本可能远高于预估，交给 AI 主动提出来谈。
                //
                // 【跳过次数为什么要显示出来】
                // 它同时是两个信号：
                //   对用户——"这件事我已经推了三次了"，是个不带指责的提醒；
                //   对 AI——反复跳过是"启动成本远高于预估"的最强线索，
                //          后面要靠它来主动提出"是不是该拆小一点"。
                // 隐藏它的代价是：这个线索只有数据库知道，界面和 AI 都不知道。
                AccentColor = AppColors.AccentSkipped;
                StatusColor = AppColors.Muted;
                CheckColor = AppColors.Muted;

                if (_isSkippedToday)
                {
                    // 「今天跳过的事」那一段：它就是"今天不做"，
                    // 所以写"已跳过"，整行压成灰，跟没做的白卡分开。
                    StatusText = "已跳过";
                    HasStatusBadge = true;
                    TitleColor = AppColors.Muted;
                    break;
                }

                HasStatusBadge = _item.SkipCount > 1;
                StatusText = _item.SkipCount > 1
                    ? $"跳过过 {_item.SkipCount} 次"
                    : "待办";
                TitleColor = PrimaryTextColor;
                break;
        }

        Subtitle = BuildSubtitle();

        // 【第一步只在"还没了结"的时候出现】
        // 已经做完、或者已经决定不做的事，不需要再教人怎么开头。
        HasMinimalStep = !string.IsNullOrWhiteSpace(_item.MinimalStep)
                         && _item.Status is not (ItemStatus.Done or ItemStatus.Abandoned);

        StepText = HasMinimalStep ? $"第一步：{_item.MinimalStep}" : string.Empty;

        // note 摘要：有 note 才显示，取第一行、截断到 40 字。
        var note = _item.Notes?.Trim();
        HasNoteSummary = !string.IsNullOrEmpty(note);
        NoteSummary = HasNoteSummary ? SummarizeNote(note!) : string.Empty;

        IsImportant = _item.Priority == Priority.High;

        // 容器（ByChildren）没有完成按钮，守住类（Never）不判成败——
        // 「先睡 10 分钟」那种话就是从「还能点一下」这条路冒出来的。
        // 判定走 Core 的 ItemAxes，跟离线兜底、AI 提示词同一份判据，不在这里另写一遍。
        // 主界面的清单和常驻带本来就不收这两类（GetDayListAsync / GetFloatingDeadlinesAsync
        // 已过滤），这里是第二道保险：大任务详情页会直接列项目下的全部 item。
        // 【为什么界面按钮比 AI 点名宽】
        // CanNudge 是 AI/离线兜底「主动点名」的判据，定段期限项（Verdict=Deferred）不算今天该做完、不该催；
        // 但界面上的「先做 10 分钟」是用户主动点，期限项恰恰最需要它（原设计"期限 → 先做 10 分钟"）。
        // 所以按钮只排除「容器 + 守住类 + 已了结」，不套 VerdictOf——守住类仍要挡，它没有"做 10 分钟"这个动作。
        CanFocus = ItemAxes.IsLeaf(_item)
                   && _item.VerdictMode != VerdictMode.Never
                   && _item.Status is ItemStatus.Pending or ItemStatus.Skipped or ItemStatus.InProgress;

        // 上面那几个 derived 属性（用时、按钮文案）底层没有存值字段，
        // 换了新实体之后必须自己喊一声，否则按钮上的字还停在上一轮。
        NotifyTiming();
    }

    /// <summary>note 的第一行、截断到 40 字，做清单里的一行摘要。</summary>
    private static string SummarizeNote(string note)
    {
        var firstLine = note.Split('\n')[0].Trim();
        return firstLine.Length <= 40 ? firstLine : firstLine[..40] + "…";
    }

    /// <summary>
    /// 把三个可能为空的时间字段，翻译成一句人话。
    ///
    /// 【刻意没有显示的东西】
    /// CreatedAt 到 StartedAt 的间隔（启动延迟）虽然已经记录在库里了，但这里不显示。
    /// 因为它同时是一个会产生压力的数字：如果每天盯着"我又花了 40 分钟才肯动手"，
    /// 反而会强化挫败感。它应该出现在周/月的趋势回顾里（那时候是"这周比上周快了 8 分钟"），
    /// 而不是出现在每天的待办列表里。
    /// </summary>
    private string BuildSubtitle()
    {
        var parts = new List<string>();

        // 【形态词排第一】
        // 它说的是"这条会怎么对待我"，比耗时和钟点都靠前：
        // 「每天」和「就今天一次」是两种完全不同的事，而这两者在时间字段上
        // 长得一模一样（都是 StartAt 空 + 今天 23:59），只能靠声明读出来。
        // 判定在 Core 的 ItemLabels，界面不另写一遍。
        if (ShowShapeLabel)
        {
            var shapeLabel = ItemLabels.ShapeLabel(_item);

            if (shapeLabel is not null)
            {
                parts.Add(shapeLabel);
            }
        }

        // 预计耗时：判断"这一条值不值得现在做"的第一信息，
        // 比几点截止更影响当下的决策。
        //
        // 【为什么这一版要把它加上】
        // AI 拆解时给每条都估了时，也确实写进了数据库，但界面上一个字没显示。
        // 结果是用户在今日清单里只看到一串标题，
        // 完全不知道今天 collectively 要花多久——而"今天要做多久"恰恰是他决定要不要开始的关键。
        if (_item.EstimateMinutes is > 0)
        {
            parts.Add(DurationText.Format(_item.EstimateMinutes.Value));
        }

        // 【显示时间前一定要 ToLocalTime()】
        // 数据库里存的是 UTC 毫秒，读出来的 DateTimeOffset 偏移量是 0。
        // 直接格式化它，你看到的就是 UTC 时间——北京时间会整整少 8 个小时。
        // 这条规则很简单，但一旦漏掉就会得到"看起来对但差几小时"的结果，非常难查。
        var startLocal = _item.StartAt?.ToLocalTime();
        var dueLocal = _item.DueAt?.ToLocalTime();
        var completedLocal = _item.CompletedAt?.ToLocalTime();

        if (_item.Status == ItemStatus.Done)
        {
            // 【为什么做完的事一定要把实际用时写出来】
            // 这是"你做事到底要花多久"的唯一现场记录，也是 AI 下次排程的唯一依据
            // （没有它，AI 只能照你的乐观估计排，于是天天排不下）。
            // 上一版这里只有"完成于 16:43"，做完之后连自己花了多久都不知道。
            if (_item.ActualMinutes is > 0)
            {
                parts.Add($"用了 {DurationText.Format(_item.ActualMinutes.Value)}");
            }

            if (completedLocal.HasValue)
            {
                parts.Add($"完成于 {completedLocal.Value:HH:mm}");
            }
        }
        else if (_item.Status == ItemStatus.Skipped && _isSkippedToday)
        {
            // 设计稿的就地说明：「已跳过 · 明天回来」。
            // 只说"已跳过"会让人以为今天没救了；补上"明天回来"，
            // 他才不会为了"别让它欠着"硬着头皮去做一件今天已经决定不做的事。
            parts.Add("明天回来");
        }
        else if (_item.Status == ItemStatus.InProgress)
        {
            // 【为什么已经在做的事要写出"走了多久"】
            // "已经开了头"这件事本身就值钱：它把最难的"要不要开始"
            // 变成了"要不要停下"。数字在那儿自己变大，
            // 半途而废的代价不用谁提醒，自己看得见。
            var elapsed = ElapsedMinutes;

            if (IsCounting)
            {
                parts.Add(elapsed > 0 ? $"已进行 {elapsed} 分钟" : "刚开始");
            }
            else
            {
                // 暂停态：表停了，但之前各段都还在。
                // 【"已暂停"这三个字这里不再写】12-02 起卡片上有了暂停徽章，
                // 副标题再写一遍就是同一句话说两次；这里只留"累计多少"——
                // 那才是暂停时唯一想知道的事（前面那段没白做）。
                parts.Add(elapsed > 0 ? $"累计 {elapsed} 分钟" : "还没计时");
            }
        }

        // 【已经做完的事，到这里就结束】
        // 上面那句（「用了 18 分钟 · 完成于 22:00」）已经是做完之后全部有用的信息。
        // 再往下是"几点开始 / 哪天截止 / 逾期几天"——那几项都是**还欠着**才需要看的：
        // 一条 23 号才到期的事今天提前做完了，副标题还挂着「11月23日 截止」，
        // 读起来像它还没了结（11-22 22:00 用户指出的那处别扭）。
        if (_item.Status == ItemStatus.Done)
        {
            return string.Join(" · ", parts);
        }

        if (startLocal.HasValue)
        {
            // 有结束时间 → 「9:00–10:30」；没有 → 「9:00 开始」。
            var endLocal = _item.EndAt?.ToLocalTime();
            parts.Add(endLocal.HasValue
                ? $"{startLocal.Value:HH:mm}–{endLocal.Value:HH:mm}"
                : $"{startLocal.Value:HH:mm} 开始");
        }
        else if (dueLocal.HasValue)
        {
            // 【基准是「正在看的那天」，不是系统时钟的今天】
            // 翻回 11-20 那一页，那天到期的任务就是当天到期，不是欠账。
            // 这一行属于哪天由外面给（日程页传 SelectedDay，常驻带/详情页默认真实今天）。
            var today = _listDay;
            var dueDay = DateOnly.FromDateTime(dueLocal.Value.DateTime);

            if (_isFloating && dueDay > today && _item.DueAt is { } floatingDue)
            {
                // 【常驻项显示"还剩几天"，绝不显示"逾期"】
                // 它的截止日在未来，"逾期"是错的，而且会重新变成每天的压力——
                // 正是这一形态要消除的东西。剩余天数由 Core 算好（不自己减日期），
                // 跟 AI 提示词里那条用的是同一个函数，界面和 AI 说同一个数。
                // 这里取短句（不带"截止"）——前面已经有「期限」两个字，
                // 再接一句"截止"就是同一个意思说两遍。
                // 【详情页例外】那里关掉了形态词，没有「期限」打头，
                // 就得用整句才读得通，否则只剩「还有 1 天 · 11月23日」。
                parts.Add(ShowShapeLabel
                    ? ItemPresence.DeadlineShortLine(floatingDue, today)
                    : ItemPresence.DeadlineLine(floatingDue, today));
            }
            else if (ItemAxes.OverdueDays(_item, today) is { } overdueDays)
            {
                // 逾期天数必须显式说出来。这是"欠账清单"，
                // 让它自动滚到今天还不够，必须让用户知道欠了多久。
                // 【谁不算逾期，判据全在 ItemAxes.OverdueDays 一处】
                // 已完成（还了）、每天（漏做当天封账）、容器（子项汇总）、
                // 守住类（永不进分母）——各写一遍迟早不一致，这里只负责把算好的数写成一句话。
                parts.Add($"逾期 {overdueDays} 天");
            }
            else if (dueDay == today)
            {
                // 23:59 是落库时"只给了日期、没给钟点"的形态（DateHelper.EndOfDay）。
                //
                // 【为什么不再写"没安排时间"那句话】
                // 形态词已经在最前面说了它是「今天」或「每天」，再说一句"没安排"自相矛盾；
                // 对「每天」那条更是假话——它天天都安排好了，只是没有钟点。
                // 只有「期限」当天需要补一句，否则它和普通待办看不出区别。
                if (dueLocal.Value is not { Hour: 23, Minute: 59 })
                {
                    parts.Add($"{dueLocal.Value:HH:mm} 截止");
                }
                else if (_item.Shape == ItemShape.DeadlineOnly)
                {
                    parts.Add("今天截止");
                }
            }
            else if (dueDay > today)
            {
                parts.Add($"{dueLocal.Value:M月d日} 截止");
            }

            // 剩下的（dueDay 已过去但不算逾期）：什么都不加。
            // 每天形态的任务翻回它自己那天、已完成但没被上面提前 return 的情况，
            // 都不该再补一句"截止"——那等于把结掉的账重新说成还没了。
        }
        else
        {
            // 没有任何时间字段：只有容器会是这里（它不进清单，详情页靠进度行自辨）。
            // 【为什么不再写"没有安排时间"那句话】对容器来说它压根不需要"排时间"，
            // 那不是没排，是不适用。说「未排期」至少不撒谎，也不会被误读成漏了什么。
            parts.Add("未排期");
        }

        return string.Join(" · ", parts);
    }
}
