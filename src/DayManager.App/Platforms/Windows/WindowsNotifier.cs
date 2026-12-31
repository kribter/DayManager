using System.Runtime.InteropServices;
using DayManager.App.Services;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Chat;
using DayManager.App.Modules.Schedule;
using DayManager.Core.Common;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Platforms.Windows;

/// <summary>
/// 干预提醒的出口：Windows 系统通知。
///
/// 【为什么用系统通知，而不是 App 里弹一个自绘的窗】
/// 需要被拦的那一刻，你正在别的应用里（B 站、Steam 全屏）。
/// App 内的横幅那时候在后台，根本看不见——看不见的干预等于没做。
/// 系统通知由 Windows 负责显示在最上层，全屏也能出来，这是唯一一条
/// 不依赖"用户先切回本程序"的通路。
///
/// 【为什么必须用 reminder 场景】
/// 普通 toast 会自己滑走，三五秒后就只剩通知中心里一条没人看过的记录。
/// 需求里定的是"提示必须点一下才消失"——那不是为了烦人，
/// 而是因为**自动消失等于没提过**：手在刷视频，眼睛扫到一行字，两秒后就没了。
/// reminder（提醒）场景的通知会停在屏幕上直到用户处理，这是系统提供的唯一一种"不点不走"。
///
/// 【为什么是 unpackaged 应用还要多做一步】
/// 本项目没有打 MSIX 包（WindowsPackageType=None，双击 exe 就能跑）。
/// 没有包身份时，系统不知道"这个进程对应哪个应用"，通知就发不出去。
/// 解法是给进程指定一个固定的 AppUserModelID，再调用 Register 把 COM 激活器注册上。
/// 这一步只在启动时做一次，失败了就退化成"没有通知"——不能因为通知坏了程序起不来。
/// </summary>
public sealed class WindowsNotifier : IInterventionNotifier, IDisposable
{
    /// <summary>
    /// 本应用的通知身份。**不能带空格**，最长 128 字符。
    /// 一旦定下来就别改：改了之后 Windows 会把它当成另一个应用，
    /// 用户之前对通知做的设置（静音、关闭）全部失效，而且旧的通知也会留在通知中心里点不开。
    /// </summary>
    private const string AppUserModelId = "DayManager.Desktop";

    /// <summary>通知分组。同一组里用 Tag 区分，方便按应用替换而不是堆一屏。</summary>
    private const string NoticeGroup = "intervention";

    private bool _registered;
    private bool _disposed;

    /// <summary>
    /// 用户点了通知上的按钮。参数是（应用标识, 点了什么）。
    ///
    /// 【为什么用事件而不是直接在这里写库】
    /// 这个类只负责"把话送出去、把点击收回来"，它不该知道 PolicyRepository 长什么样。
    /// 否则将来要在按钮上再加一个动作（比如"带我去日程页"），
    /// 改动会落在一个纯平台文件里，而那里本来看不见任何业务概念。
    /// </summary>
    public event Action<string, NoticeAction>? Invoked;

    /// <summary>通知系统是否可用。不可用时界面上要能说清原因，而不是点了没反应。</summary>
    public bool IsAvailable => _registered;

    /// <summary>
    /// 注册通知通道。启动时调用一次。
    ///
    /// 【为什么整个方法都包在 try 里】
    /// 通知依赖系统组件（COM 注册、通知服务、用户的通知设置）。
    /// 这些都不归程序管，任何一种不可用都只该导致"没有提醒"，
    /// 而不是"打开程序就崩"。这也符合这个软件的分层：
    /// 采集和提醒是配角，日程本身才是主角，配角坏了不能把主角带走。
    /// </summary>
    public void Initialize()
    {
        if (_registered)
        {
            return;
        }

        try
        {
            // 没有包身份的应用必须先告诉系统"我是谁"。
            // 返回值是 HRESULT，非 0 说明系统拒绝了（极少见），此时继续走 Register 也没有意义。
            var hr = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            if (hr != 0)
            {
                CrashLogger.Write(
                    "通知初始化",
                    new InvalidOperationException($"SetCurrentProcessExplicitAppUserModelID 返回 0x{hr:X8}"));
                return;
            }

            AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
            AppNotificationManager.Default.Register();

            _registered = true;
        }
        catch (Exception ex)
        {
            // 通知发不出来不是致命错误，但要留下原因：
            // 用户看到的现象是"说好的提醒一条都没有"，排查时第一句话就是"初始化成功了吗"。
            CrashLogger.Write("通知初始化", ex);
        }
    }

    /// <summary>
    /// 发一条提醒。返回是否真的发出去了。
    ///
    /// 【为什么同一个应用要用固定的 Tag】
    /// 同 Tag 的通知会**替换**而不是叠加。刷视频时每 30 分钟一条，
    /// 一晚上下来通知中心里堆十条"你已经看了 X 分钟"，那已经不叫提醒，叫刷屏。
    /// 替换之后，用户点开通知中心只看到最新的一条。
    /// </summary>
    public bool Show(string appId, string title, string body, NoticeKind kind = NoticeKind.Intervention)
    {
        if (!_registered)
        {
            return false;
        }

        try
        {
            var builder = new AppNotificationBuilder()
                .AddText(title)
                .AddText(body)
                // 【顶层也要带 app】2026-12-20 第二刀：
                // 以前只有按钮上带 app；用户直接点通知正文时 args 里没有 action、也没有 app，
                // OnNotificationInvoked 会把这条当成别人的通知直接 return →
                // BeforeReminderService 的 Dismissed → OpenItemAsync 永远到不了。
                // 顶层参数让「点正文」也能认出是哪个 app；按钮上的同名 app 参数会覆盖顶层，按钮行为不变。
                .AddArgument("app", appId);

            if (kind == NoticeKind.UpcomingTask)
            {
                // 定稿 5.3：左边 = 做一个动作（开始），右边 = 别管我（推后 10 分钟）。
                builder
                    .AddButton(new AppNotificationButton("开始")
                        .AddArgument("action", "start")
                        .AddArgument("app", appId))
                    .AddButton(new AppNotificationButton("推后 10 分钟")
                        .AddArgument("action", "delay")
                        .AddArgument("app", appId));
            }
            else if (kind == NoticeKind.Missed)
            {
                // 到点没动（2026-12-14）：标题/正文是系统说的事实（几件、哪几件），
                // 只有一个动作「去处理」——带他去日程页的处理列表。
                // 【为什么没有"别管我"按钮】定稿：到点没动不可关，但可提前豁免——
                // 不想被问的条目右滑跳过或改期就不在列表里了，不是整条提醒关掉。
                builder
                    .AddButton(new AppNotificationButton("去处理")
                        .AddArgument("action", "open")
                        .AddArgument("app", appId));
            }
            else if (kind == NoticeKind.Standup)
            {
                builder
                    .AddButton(new AppNotificationButton("起来走走")
                        .AddArgument("action", "ok")
                        .AddArgument("app", appId))
                    .AddButton(new AppNotificationButton("再坐 30 分钟")
                        .AddArgument("action", "later30")
                        .AddArgument("app", appId));
            }
            else if (kind == NoticeKind.Proactive)
            {
                // 早晨计划 / 晚间总结 / 委托追问：一段话，按了只是"去读它"。
                //
                // 【为什么不是干预那套 5/10/30】那些按钮的意思是"先别拦我，X 分钟再说"，
                // 而这里根本没有拦的动作可以延后——四个按钮按下去只会是四种什么都没发生。
                // 左边「打开」把窗口叫到前面并切到对话页（那段话就存在那儿），
                // 右边「知道了」纯收起，仍然符合"左边做动作、右边别管我"。
                // 【为什么右边是「别再提」而不是「知道了」】右边那一格按定稿永远是"别管我"；
                // 而"知道了"和点 X 收起是同一件事，占一个按钮不增加任何信息。
                // 「别再提」是唯一能改变之后行为的动作，也保住了原来的整日赦免。
                builder
                    .AddButton(new AppNotificationButton("打开")
                        .AddArgument("action", "open")
                        .AddArgument("app", appId))
                    .AddButton(new AppNotificationButton("别再提")
                        .AddArgument("action", "snooze")
                        .AddArgument("app", appId));
            }
            else if (kind == NoticeKind.RunawayTimer)
            {
                // 忘停保护问的是"表还要不要继续走"，两个按钮对应两个动作。
                // 这里不能沿用「知道了 / 今天别再提了」——用户按「知道了」
                // 在他心里只是"我看到了"，程序却会理解成"继续计时"。
                builder
                    .AddButton(new AppNotificationButton("还在做")
                        .AddArgument("action", "keep")
                        .AddArgument("app", appId))
                    .AddButton(new AppNotificationButton("已经停了")
                        .AddArgument("action", "stop")
                        .AddArgument("app", appId));
            }
            else if (kind == NoticeKind.FocusDone)
            {
                // 【2026-12-23 接回】先做 10 分钟到点：正文是这句 AI 写的收尾话。
                // 左边「打开」= 去对话页读它（窗口还原 + 切 ChatPage）；右边「知道了」= 只收起。
                // 旧版套了干预按钮「知道了 / 今天别再提」——"今天别再提"对一次到点收尾没有意义。
                builder
                    .AddButton(new AppNotificationButton("打开")
                        .AddArgument("action", "open")
                        .AddArgument("app", appId))
                    .AddButton(new AppNotificationButton("知道了")
                        .AddArgument("action", "dismiss")
                        .AddArgument("app", appId));
            }
            else
            {
                // 【「等会儿」必须量化】（定稿：给选择，不给反问）
                // 旧版只有「知道了 / 今天别再提」：前者等于什么都没做，后者太狠。
                // 现实里最常见的是"我还在忙/我正看到一半，等一会儿"——
                // 给他 5/10/30 三档具体时间，比让他自己回来重新触发一次有用得多。
                // 右边仍然是「别管我」（整日赦免），符合"左做动作、右别管我"。
                //
                // 【文案为什么短到只有三个字】2026-12-04 实测截图：四个按钮挤在通知
                // 那一条窄带里，系统按按钮均分宽度，「等 5 分钟」被折成两行（"等 5 分 / 钟"）。
                // 按钮宽度我们控制不了，只能压字数；语义靠标题里的"你已经刷了 X 分钟"补。
                builder
                    .AddButton(new AppNotificationButton("5 分钟")
                        .AddArgument("action", "later5")
                        .AddArgument("app", appId))
                    .AddButton(new AppNotificationButton("10 分钟")
                        .AddArgument("action", "later10")
                        .AddArgument("app", appId))
                    .AddButton(new AppNotificationButton("30 分钟")
                        .AddArgument("action", "later30")
                        .AddArgument("app", appId))
                    .AddButton(new AppNotificationButton("别再提")
                        .AddArgument("action", "snooze")
                        .AddArgument("app", appId));
            }

            var notification = builder
                // 不点不收：见类注释里关于自动消失的那段。
                .SetScenario(AppNotificationScenario.Reminder)
                // 提醒场景默认可能循环播放提示音。这里是"提醒"不是"报警"，
                // 一条普通提示音就够——循环音会让人第一反应是去找怎么关掉这个软件。
                .SetAudioEvent(AppNotificationSoundEvent.Default)
                .SetTag(appId)
                .SetGroup(NoticeGroup)
                .BuildNotification();

            AppNotificationManager.Default.Show(notification);
            return true;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("发通知", ex);
            return false;
        }
    }

    /// <summary>把某个应用还挂着的通知撤掉（比如用户已经自己把这段用完了）。</summary>
    public void Clear(string appId)
    {
        if (!_registered)
        {
            return;
        }

        try
        {
            // 这是个"顺手清一下"的动作，调用方不需要等它完成；
            // 显式写成 _ = 是为了告诉编译器"这里故意不 await"，而不是漏了。
            _ = AppNotificationManager.Default.RemoveByTagAsync(appId);
        }
        catch
        {
            // 通知已经不在了、或者系统组件短暂不可用，都不影响任何数据。
            // 这类"清屏没成功"不值得留日志，更不值得打断调用方。
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        // 参数已经是拆好的字典（键就是 AddArgument 里写的那两个），不需要自己解析字符串。
        var values = args.Arguments;

        // 没有 app 参数说明不是我们发的通知（比如系统自己的提醒被误接）——
        // 不能猜一个应用去赦免，那会把无关的应用静音一整天。
        if (!values.TryGetValue("app", out var appId) || string.IsNullOrWhiteSpace(appId))
        {
            return;
        }

        var action = values.TryGetValue("action", out var raw)
            ? raw switch
            {
                "snooze" => NoticeAction.Snooze,
                "keep" => NoticeAction.KeepGoing,
                "later5" => NoticeAction.Later5,
                "start" => NoticeAction.Start,
                "delay" => NoticeAction.Delay,
                "later10" => NoticeAction.Later10,
                "later30" => NoticeAction.Later30,
                "stop" => NoticeAction.Stopped,
                "open" => NoticeAction.Open,
                "dismiss" => NoticeAction.Dismissed,
                _ => NoticeAction.Dismissed
            }
            : NoticeAction.Dismissed;

        try
        {
            Invoked?.Invoke(appId, action);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("处理通知点击", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (!_registered)
        {
            return;
        }

        try
        {
            AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
            AppNotificationManager.Default.Unregister();
        }
        catch
        {
            // 退出路径上的失败不值得报错：进程马上要结束了，注册表里的项下次启动会重新写。
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appUserModelId);
}
