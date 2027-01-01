using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.App.UI;
using DayManager.App.UI.Drawables;

namespace DayManager.App.Modules.Chat;

/// <summary>
/// ChatViewModel 的一部分（承诺账浮层）。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class ChatViewModel
{
    // ================= 委托（原「承诺账」，2026-12-03 换形态） =================
    //
    // 【和旧承诺账的区别】
    // 旧的是"AI 自己表的态"——「我会盯着你」「我为你高兴」都落账，结果它每轮都在汇报
    // 自己欠了几件事。现在的准入只有一种：**用户明确让它到点做/说一件具体的事**。
    // 到点由主动开口读出来、系统自动结账；这里只负责"还差哪几条没到"。

    /// <summary>未到期的委托（通常 0~2 条）。</summary>
    public ObservableCollection<Promise> Promises { get; } = new();

    /// <summary>委托浮层开没开。</summary>
    [ObservableProperty]
    public partial bool IsPromisesOpen { get; set; }

    [ObservableProperty]
    public partial bool HasPromises { get; set; }

    [ObservableProperty]
    public partial bool HasNoPromises { get; set; } = true;

    /// <summary>左上角那个入口要不要显示：0 条时不显示。</summary>
    /// <remarks>
    /// 【为什么 0 条要藏起来】一个永远点开是空的入口，是在提醒他"你没什么事交代给我"。
    /// 委托不是常设功能，它只在真有一条时才应该出现。
    /// </remarks>
    [ObservableProperty]
    public partial bool HasDelegations { get; set; }

    /// <summary>WP2：顶栏「约定 · N」按钮文案。</summary>
    [ObservableProperty]
    public partial string PromisesButtonText { get; set; } = "约定 · 0";

    /// <summary>WP2：约定总暂停开关。</summary>
    [ObservableProperty]
    public partial bool AllPromisesPaused { get; set; }

    public string PauseAllPromisesText => AllPromisesPaused ? "已全部暂停（点此恢复）" : "全部暂停";

    /// <summary>WP2：勿扰按钮文案。</summary>
    [ObservableProperty]
    public partial string DndButtonText { get; set; } = "勿扰";

    /// <summary>点顶栏「约定 · N」：加载并打开约定抽屉浮层。</summary>
    [RelayCommand]
    private async Task OpenPromisesAsync()
    {
        await LoadPromisesAsync();
        await RefreshPolicyStateAsync();
        IsPromisesOpen = true;
    }

    /// <summary>WP2：切换全部暂停总开关。</summary>
    [RelayCommand]
    private async Task TogglePauseAllPromisesAsync()
    {
        AllPromisesPaused = !AllPromisesPaused;
        OnPropertyChanged(nameof(PauseAllPromisesText));
        if (_policy is not null)
        {
            await _policy.SetAsync(
                DayManager.Data.Modules.Settings.PolicyKeys.PromisesPausedAll,
                AllPromisesPaused ? "true" : "false",
                PolicySource.User,
                "用户在约定列表切换全部暂停");
        }
    }

    /// <summary>WP2：单条约定静默/恢复切换。</summary>
    [RelayCommand]
    private async Task ToggleSilencePromiseAsync(Promise promise)
    {
        if (promise is null) return;
        await _promises.UpdateRulesAsync(promise.Id, isSilenced: !promise.IsSilenced);
        await LoadPromisesAsync();
    }

    /// <summary>WP2：顶栏「勿扰」菜单（1 小时 / 今日 / 至明早 / 关闭勿扰）。</summary>
    [RelayCommand]
    private async Task OpenDndMenuAsync()
    {
        var page = Application.Current?.Windows.FirstOrDefault()?.Page;
        if (page is null || _policy is null) return;

        var choice = await page.DisplayActionSheetAsync(
            "勿扰模式（强提醒不受拦截，结束后合并补说）",
            "取消", null, "1 小时", "今日", "至明早 08:00", "关闭勿扰");

        DateTimeOffset? until = choice switch
        {
            "1 小时" => DateTimeOffset.Now.AddHours(1),
            "今日" => new DateTimeOffset(DateTime.Today.AddDays(1).AddMinutes(-1), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now)),
            "至明早 08:00" => new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(8), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now)),
            "关闭勿扰" => null,
            _ => DateTimeOffset.MinValue
        };

        if (until == DateTimeOffset.MinValue) return;

        await _policy.SetAsync(
            DayManager.Data.Modules.Settings.PolicyKeys.DndUntil,
            until is { } u ? u.ToUniversalTime().ToString("O") : string.Empty,
            PolicySource.User,
            "用户切换勿扰");
        await RefreshPolicyStateAsync();
    }

    /// <summary>WP2：点击气泡下极淡 [依据]，弹窗显示触发来源。</summary>
    [RelayCommand]
    private async Task ShowWhyRefAsync(ChatBubble? bubble)
    {
        if (bubble is null || string.IsNullOrWhiteSpace(bubble.WhyRefJson)) return;
        var page = Application.Current?.Windows.FirstOrDefault()?.Page;
        if (page is null) return;

        await page.DisplayAlertAsync("消息依据", bubble.WhyRefJson, "知道了");
    }

    private async Task RefreshPolicyStateAsync()
    {
        if (_policy is null) return;
        AllPromisesPaused = await _policy.GetBoolAsync(
            DayManager.Data.Modules.Settings.PolicyKeys.PromisesPausedAll, false);
        OnPropertyChanged(nameof(PauseAllPromisesText));

        var dndRaw = await _policy.GetRawAsync(DayManager.Data.Modules.Settings.PolicyKeys.DndUntil);
        if (DateTimeOffset.TryParse(dndRaw, out var until) && DateTimeOffset.Now < until)
        {
            DndButtonText = $"勿扰至 {until.LocalDateTime:HH:mm}";
        }
        else
        {
            DndButtonText = "勿扰";
        }
    }

    /// <summary>关闭委托浮层。</summary>
    [RelayCommand]
    private void ClosePromises()
    {
        IsPromisesOpen = false;
    }

    /// <summary>「不用了」：作废一条委托。</summary>
    /// <remarks>
    /// 【为什么不删行】作废和删除对下游效果一样（都不再读），
    /// 但 Cancelled 能留下"他撤过这条"，而且不需要为一次性动作用软删标记。
    /// </remarks>
    [RelayCommand]
    private async Task CancelPromiseAsync(Promise promise)
    {
        if (promise is null)
        {
            return;
        }

        await _promises.CancelAsync(promise.Id);
        Promises.Remove(promise);
        RefreshDelegationFlags();
    }

    /// <summary>重新读一遍未到期的委托。对话页出现时、以及 AI 说完话之后调。</summary>
    public async Task RefreshDelegationsAsync()
    {
        await LoadPromisesAsync();
    }

    private async Task LoadPromisesAsync()
    {
        var list = await _promises.GetPendingAsync();

        Promises.Clear();
        foreach (var p in list)
        {
            Promises.Add(p);
        }

        RefreshDelegationFlags();
        await RefreshPolicyStateAsync();
    }

    private void RefreshDelegationFlags()
    {
        var activeCount = Promises.Count(p => !p.IsSilenced);
        HasPromises = Promises.Count > 0;
        HasNoPromises = !HasPromises;
        HasDelegations = HasPromises;
        PromisesButtonText = $"约定 · {activeCount}";
    }

    /// <summary>
    /// 通知所有气泡：主题变了，颜色重新取一遍。
    ///
    /// 【为什么不在收到消息时顺手把页面级的东西也刷】
    /// 页面级（背景、状态条）走的是 XAML 的 AppThemeBinding，框架自己跟；
    /// 这里只管 C# 里算出来的那几个值。设置页返回对话页时 ChatPage.OnAppearing
    /// 还会再调一次本方法兜底——消息万一没送到，回到页面时也能修正。
    /// </summary>
    public void RefreshBubblesForTheme()
    {
        foreach (var bubble in Messages)
        {
            bubble.RefreshTheme();
        }
    }

    /// <summary>
    /// 把最新一条记录追加到界面上（AI 主动说话后调用）。
    ///
    /// 【为什么重新读库而不是把文字传过来】
    /// 消息里带上文字当然更省事，但那样这份显示逻辑就有了两条路：
    /// 一条从库里读、一条从消息里拿，两条路的字段迟早不一致（撤回状态就是个例子）。
    /// 重读一次库很便宜，口径只有一份。
    /// </summary>
    private async Task AppendLatestAsync()
    {
        // 历史还没加载过的话不用管：等打开页面时那一次加载自然会带上它。
        if (!_loaded)
        {
            return;
        }

        try
        {
            var records = await _chat.GetRecentAsync(1);

            if (records.Count == 0)
            {
                return;
            }

            var bubble = ChatBubble.FromRecord(records[0]);

            // 集合只能在 UI 线程上改——后台线程改 ObservableCollection
            // 抛的异常会被静默吞掉，表现是"界面一动不动"。
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                // 重复追加要防：消息可能因为重试到了两次。
                if (Messages.Count > 0 && Messages[^1].Text == bubble.Text)
                {
                    return;
                }

                Messages.Add(bubble);
            });

            // AI 刚说完话，它可能刚落了一条委托（或刚到点被系统结账），
            // 入口的显隐要跟着变——不然"说好了"之后左上角还是空的。
            await RefreshDelegationsAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("追加 AI 主动说的话", ex);
        }
    }

    /// <summary>有没有聊过。决定「清空」按钮要不要出现。</summary>
    public bool HasMessages => Messages.Count > 0;

    /// <summary>对话气泡。最新的在最后。</summary>
    public ObservableCollection<ChatBubble> Messages { get; } = new();

    /// <summary>
    /// 两侧头像各一支笔。全部气泡共用这两个实例：
    /// 它们不存"某个气泡的头像"，只是每次重绘时去问一次"现在是哪张图"。
    ///
    /// 【为什么放在 ViewModel 上而不是每个气泡一份】
    /// 气泡是数据，笔是画法。五十个气泡各造一支笔，
    /// 换头像时要挨个通知一遍——放在外面就只需要在页面上重画一次。
    /// </summary>
    public AvatarDrawable AiAvatar { get; }

    /// <summary>同上，你自己这一侧。</summary>
    public AvatarDrawable MyAvatar { get; }

    /// <summary>
    /// AI 猜的、你接下来最可能说的几句。显示在输入框上方，点一下就发出去。
    ///
    /// 【为什么放在输入框上方这一条窄窄的位置】
    /// 它原先是输入框下方的一排预填输入框（questions），
    /// 实测的问题是那一片把 AI 的回复顶出了屏幕——问完一句想看它说什么，
    /// 结果先看见三行要填的框。话说被控件挤走了，这是最坏的一种排布。
    /// 挪到输入框上方：视线从"AI 说了什么"往下走到"我要说什么"的路上
    /// 正好经过它，既不挡回复，也正好落在手要按的地方。
    ///
    /// 【为什么存的是完整句子，而不是"填进输入框等他改"】
    /// 点一下就真的发出去。若只是填进输入框再等他按发送，
    /// 中间就多了一个"要不要发"的路口——而这个路口正是最容易拐去别处的地方。
    /// </summary>
    public ObservableCollection<string> Suggestions { get; } = new();

    [ObservableProperty]
    public partial string InputText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSuggestions))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsServerReady { get; set; }

    /// <summary>
    /// 状态条上那个小圆点的颜色。
    ///
    /// 【为什么不写在 XAML 里用转换器】
    /// 写成 `{Binding IsServerReady, Converter=...}` 需要一个额外的转换器类，
    /// 而且绑定写错时 XAML 不会报错，只是颜色不对——很难查。
    /// 一个属性就能说清的事，就别多一个类。
    /// </summary>
    [ObservableProperty]
    public partial Color StatusColor { get; set; } = Colors.Gray;

    partial void OnIsServerReadyChanged(bool value) =>
        StatusColor = value ? AppColors.Done : AppColors.Muted;

    /// <summary>
    /// 有没有候选回复可显示。
    ///
    /// 【为什么 AI 在想的时候要收起来】
    /// 等回复的那二三十秒里，这一排按钮还是上一轮的猜测——
    /// 它描述的是"上一个状态的你可能说的话"，点下去答非所问。
    /// 留着不消失，用户会以为是 AI 已经回了、只是还显示着旧内容。
    /// </summary>
    public bool HasSuggestions => Suggestions.Count > 0 && !IsBusy;

}
