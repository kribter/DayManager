using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.App.Drawables;
using DayManager.App.Services;
using DayManager.Core.Ai;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// ChatViewModel 的一部分（承诺账浮层）。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class ChatViewModel
{
    // ================= 承诺账（从时间页挪过来的浮层） =================

    /// <summary>承诺账（AI 答应过、还没兑现的事）。</summary>
    public ObservableCollection<Promise> Promises { get; } = new();

    /// <summary>承诺账浮层开没开。</summary>
    [ObservableProperty]
    public partial bool IsPromisesOpen { get; set; }

    [ObservableProperty]
    public partial bool HasPromises { get; set; }

    [ObservableProperty]
    public partial bool HasNoPromises { get; set; } = true;

    /// <summary>点左上角圆形图标：加载并打开承诺账。</summary>
    [RelayCommand]
    private async Task OpenPromisesAsync()
    {
        await LoadPromisesAsync();
        IsPromisesOpen = true;
    }

    /// <summary>关闭承诺账浮层。</summary>
    [RelayCommand]
    private void ClosePromises()
    {
        IsPromisesOpen = false;
    }

    /// <summary>删一条承诺。</summary>
    [RelayCommand]
    private async Task DeletePromiseAsync(Promise promise)
    {
        if (promise is null)
        {
            return;
        }

        await _promises.DeleteAsync(promise.Id);
        Promises.Remove(promise);
        HasPromises = Promises.Count > 0;
        HasNoPromises = !HasPromises;
    }

    private async Task LoadPromisesAsync()
    {
        var list = await _promises.GetRecentAsync(50);

        Promises.Clear();
        // 只列还挂着的。兑现 / 作废 / 过期的那几条已经在账上结清了，
        // 留在列表里等于把"我答应过的事"变成一份历史记录——那就没人看了。
        foreach (var p in list.Where(x => x.Status == PromiseStatus.Pending))
        {
            Promises.Add(p);
        }

        HasPromises = Promises.Count > 0;
        HasNoPromises = !HasPromises;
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
