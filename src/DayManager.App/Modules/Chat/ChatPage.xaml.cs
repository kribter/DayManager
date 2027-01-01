using DayManager.App.Modules.Timer;
using DayManager.App.Modules.Schedule;
using DayManager.Core.Common;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.UI;
using DayManager.App.UI.Messages;

namespace DayManager.App.Modules.Chat;

/// <summary>
/// 对话页的后台代码。刻意写得很薄：这里只处理"这一页自己的事"
/// ——注入 ViewModel、页面出现时探一次后端、新消息来时把列表滚到底——
/// 其余全在 ChatViewModel 里。
///
/// 【为什么后台代码要薄】
/// 写在 .xaml.cs 里的逻辑没法单独测试，改起来还容易和界面生命周期纠缠不清
/// （比如"页面还没显示完就去刷新数据"这类问题）。
/// 能放进 ViewModel 的就别留在这一层。
/// </summary>
public partial class ChatPage : ContentPage
{
    private readonly ChatViewModel _viewModel;
    private bool _serverChecked;
    private bool? _lastDarkTheme;

    /// <summary>
    /// 上一次滚动任务的取消令牌。
    ///
    /// 【为什么需要它】
    /// 每加一条消息都会触发一次滚动，而一次滚动要分三个时间点执行。
    /// 首次加载历史是一口气加几十条——不取消的话会攒出几十个滚动任务、
    /// 上百次滚动，页面会明显卡一下。只留最后一个就够了：
    /// 反正它们的目标都是"最后一条"，中间的都白做。
    /// </summary>
    private CancellationTokenSource? _scrollCts;

    /// <summary>翻更早历史之前记下的滚动位置和内容高度，用来把视口锚回原来那条。</summary>
    private double _anchorScrollY;
    private double _anchorHeight;
    private CancellationTokenSource? _anchorCts;

    public ChatPage(ChatViewModel viewModel)
    {
        InitializeComponent();

        BindingContext = _viewModel = viewModel;

        // 侧边栏占位补偿：见 UI/ShellPageFrame.cs
        UI.ShellPageFrame.Fit(this);
        if (MauiProgram.Services.GetService<FocusSessionService>() is { } focus)
            BindableLayout.SetItemsSource(FocusStrip, focus.Sessions);
        ApplyScene(Preferences.Default.Get("LakeScene", "晚霞"));

        MessageScroll.Scrolled += (_, args) =>
        {
            if (args.ScrollY < _lastScrollY - 2 && !_viewModel.IsPrepending)
                _scrollCts?.Cancel();
            _lastScrollY = args.ScrollY;
        };

        // 保留回看位置，发送消息或已接近底部时才继续跟随。
        _viewModel.Messages.CollectionChanged += (_, args) =>
        {
            if (args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
            if (_viewModel.IsPrepending) return;
            var distanceFromEnd = MessageStack.Height - MessageScroll.Height - MessageScroll.ScrollY;
            if (distanceFromEnd < 100 || args.NewItems?.Cast<ChatBubble>().Any(message => message.IsUser) == true)
                ScrollToLast();
        };

        // 翻更早的历史是往**顶部**插内容，不是来新消息。
        // 插之前量一次，插完之后按新增高度把滚动位置补回去，
        // 否则用户正看着的那条会被顶到屏幕下面去，越翻越找不到刚才读到哪。
        WeakReferenceMessenger.Default.Register<ChatHistoryPrependStarted>(this, (_, _) =>
        {
            _anchorScrollY = MessageScroll.ScrollY;
            _anchorHeight = MessageStack.Height;
        });

        WeakReferenceMessenger.Default.Register<ChatHistoryPrepended>(this, (_, _) => RestoreAnchor());

        // 回车发送、Shift+回车换行。
        //
        // 【为什么写成 partial 方法，而不是在这里写 #if WINDOWS】
        // 这两个平台的做法毫无共同点：Windows 要挂 WinUI 的 PreviewKeyDown，
        // Android 要监听 Editor 的 ImeAction。塞进同一个文件只会变成一堆条件编译。
        // partial 方法在没有实现的平台上，调用会被编译器直接删掉——
        // 将来接 Android 时即使暂时没实现也不会编译失败，只是回车还不响应，
        // 比一堆 #if 少一个"改了条件忘了另一边"的出错机会。
        AttachEnterToSend();

        // 换了头像要让已经在屏幕上的那些圆重画一次。
        // 【为什么必须有人显式叫一次】
        // 头像是画出来的，不是绑出来的：改了图不会触发任何属性变化，
        // GraphicsView 也就不会自己重绘。不叫的话，
        // 换完头像回到对话页看到的还是旧的那张，看着像设置没生效。
        WeakReferenceMessenger.Default.Register<AvatarChangedMessage>(this, (_, _) => RedrawAvatars());
    }

    /// <summary>
    /// 把回车接到发送上。实现见各平台目录（Windows 版在
    /// <c>Platforms/Windows/ChatPage.Windows.cs</c>）。
    /// </summary>
    partial void AttachEnterToSend();

    private async void PauseSession(object? sender, EventArgs args)
    {
        if (sender is not Button { BindingContext: FocusSession session } button) return;
        button.IsEnabled = false;
        try
        {
            await MauiProgram.Services.GetRequiredService<FocusSessionService>().EndAsync(session);
        }
        catch (Exception ex)
        {
            button.IsEnabled = true;
            await DisplayAlertAsync("无法暂停", ex.Message, "好");
        }
    }

    private void ContinueSession(object? sender, EventArgs args)
    {
        if (sender is Button { BindingContext: FocusSession session })
            MauiProgram.Services.GetRequiredService<FocusSessionService>().Continue(session);
    }

    private async void PickScene(object? sender, EventArgs e)
    {
        var scene = await DisplayActionSheetAsync("聊天背景", "取消", null, "晴日", "晚霞", "星夜", "素色");
        if (scene is null or "取消") return;
        Preferences.Default.Set("LakeScene", scene);
        ApplyScene(scene);
    }

    private void ApplyScene(string scene)
    {
        SceneButton.Text = scene;
        Lake.Source = scene switch
        {
            "晴日" => "lake_day.png",
            "星夜" => "lake_night.png",
            _ => "lake_dusk.png"
        };
        Lake.IsVisible = scene != "素色";
        var ink = scene == "星夜" || (scene == "素色" && AppColors.IsDark)
            ? Colors.White : Color.FromArgb("#243F65");
        BuddyTitle.TextColor = PromiseButton.TextColor = SceneButton.TextColor = ChatOptions.TextColor = ink;
    }

    private async void OpenOptions(object? sender, EventArgs e)
    {
        var choice = await DisplayActionSheetAsync("对话", "取消", null, "连接状态", "记一件事", "清空对话");
        if (choice == "清空对话") await _viewModel.ClearHistoryCommand.ExecuteAsync(null);
        if (choice == "记一件事") NewItem(sender, e);
        if (choice == "连接状态") await DisplayAlertAsync("连接状态", _viewModel.StatusText, "好");
    }

    private void GoToday(object? sender, EventArgs e) => AppShell.OpenSchedule();

    private async void NewItem(object? sender, EventArgs e)
    {
        var items = MauiProgram.Services.GetRequiredService<IItemStore>();
        var today = MauiProgram.Services.GetRequiredService<DayClock>().Today;
        await Navigation.PushModalAsync(new ItemEditPage(null, items, () => WeakReferenceMessenger.Default.Send(new ItemsChangedMessage()), initialDay: today));
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        // 回来时也重画一次：切去设置页换头像的时候，这一页的画还是旧的，
        // 而 Shell 切回来不保证会重排这些圆。
        // 气泡颜色兜底刷新。在设置页换过主题的话，气泡的底色/文字色
        // 是 C# 里按"取值那一刻的主题"算的，没人重新取就停在旧色上。
        // 从设置页回到这里必然触发 OnAppearing，正好补上这一刀——
        // 就算换主题的广播消息没送到 ViewModel，回来时也能修正。
        var dark = AppColors.IsDark;
        if (_lastDarkTheme != dark)
        {
            _lastDarkTheme = dark;
            _viewModel.RefreshBubblesForTheme();
        }

        // 每次回到这一页都重读一次委托：到点开口被系统结账之后，
        // 入口应该跟着消失；而"回到对话页"正是用户会确认这件事的时刻。
        // 约定抽屉自己加载最新数据，切回聊天时无需查询。

        // 只探一次：切个 Tab 回来就再等一轮健康检查，既慢又没意义。
        if (_serverChecked)
        {
            return;
        }

        _serverChecked = true;
        var check = _viewModel.CheckServerCommand.ExecuteAsync(null);

        // 历史要在探活之后加载：万一加载失败，页面上的提示会盖在
        // "准备好了"这类状态后面，用户看到的最后一句话才是有用的那句。
        await _viewModel.LoadHistoryCommand.ExecuteAsync(null);
        await check;
    }

    /// <summary>
    /// 让消息列表里所有头像圆重画一次。
    ///
    /// 【为什么是遍历可视树，而不是让 ViewModel 发一个属性变化】
    /// 气泡是 DataTemplate 生成的，ViewModel 里没有"那几十个圆"这回事；
    /// 而 GraphicsView 只有被 Invalidate 才会重绘，
    /// 改了 drawable 内部的图不会自动通知到它们。
    /// 遍历是本页内部的事，不值得为此在 ViewModel 里造一套控件引用。
    /// </summary>
    private void RedrawAvatars()
    {
        void Walk(IVisualTreeElement element)
        {
            if (element is GraphicsView view)
            {
                view.Invalidate();
                return;
            }

            foreach (var child in element.GetVisualChildren())
            {
                Walk(child);
            }
        }

        MainThread.BeginInvokeOnMainThread(() => Walk(MessageStack));
    }

    /// <summary>
    /// 插完旧消息后把视口锚回原来那条。
    /// 跟 ScrollToLast 一样要分几个时间点重试：内容高度是排版之后才涨上来的，
    /// 只量一次会量到还没排完的旧高度，补偿就少了一截。
    /// </summary>
    private void RestoreAnchor()
    {
        _scrollCts?.Cancel();
        _anchorCts?.Cancel();
        _anchorCts = new CancellationTokenSource();
        var token = _anchorCts.Token;

        MainThread.BeginInvokeOnMainThread(async () =>
        {
            foreach (var wait in new[] { 30, 120, 320 })
            {
                try
                {
                    await Task.Delay(wait, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var grown = MessageStack.Height - _anchorHeight;
                if (grown <= 0)
                {
                    continue;
                }

                await MessageScroll.ScrollToAsync(0, _anchorScrollY + grown, false);
            }
        });
    }

    private double _lastScrollY;

    private void ScrollToLast()
    {
        // 往顶部插旧消息不是"来了新消息"，千万别滚到底——
        // 那正好把用户刚翻到的位置丢掉。
        if (_viewModel.IsPrepending || _viewModel.Messages.Count == 0)
        {
            return;
        }

        _scrollCts?.Cancel();
        _scrollCts = new CancellationTokenSource();
        var token = _scrollCts.Token;

        MainThread.BeginInvokeOnMainThread(async () =>
        {
            // 【为什么要滚三次】
            // 内容高度是**文字排版之后**才涨上来的。第一次消息刚进集合时，
            // MessageStack.Height 还是旧值，照它滚等于没滚；
            // 三个时间点覆盖了"短回复一下就成"和"长回复要排一会儿"两种情况。
            //
            // 这里和"滚到某一条"有个本质区别：**多滚一次是无害的**。
            // 目标位置每次都重新算，重复执行只是把同一个动作再做一遍；
            // 而"滚到某项"的每次结果取决于当时的布局，做多了反而会越滚越偏。
            foreach (var wait in new[] { 30, 120, 320 })
            {
                try
                {
                    await Task.Delay(wait, token);
                }
                catch (OperationCanceledException)
                {
                    // 已经有更新的滚动任务接手了，这次不用管了。
                    return;
                }

                var height = MessageStack.Height;

                // 还没量过（页面刚出来），这一趟先算了，等下一次。
                if (height <= 0)
                {
                    continue;
                }

                // 给的是**具体位置**而不是"某一项"：滚到内容的总高度，
                // ScrollView 会自己夹到能滚的最远处，也就是最底下。
                // 这个动作跟"气泡现在多高"无关，所以排完版再滚也是同一个结果。
                await MessageScroll.ScrollToAsync(0, height, false);
            }
        });
    }
}
