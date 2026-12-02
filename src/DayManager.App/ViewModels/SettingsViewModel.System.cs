using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.App.Drawables;
using DayManager.App.Services;
using DayManager.Core.Ai;
using DayManager.Core.Enums;
using DayManager.Core.Intervention;
using DayManager.Core.Proactive;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// SettingsViewModel 的一部分（后台与开机（托盘、自启））。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class SettingsViewModel
{
    // ================= 后台与开机（托盘） =================

    /// <summary>
    /// 有没有"后台与开机"这一块。
    ///
    /// 【为什么按能力显示而不是永远显示】
    /// 这一整块只有在真能操作托盘的平台上才有意义。
    /// 显示一堆灰掉的按钮，比不显示更难受——它暗示"这里有，只是你点了没反应"。
    /// </summary>
    public bool HasShellControls => _shell?.IsSupported == true;

    /// <summary>注册表里现在登记了没有。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoStartText))]
    public partial bool IsAutoStartOn { get; set; }

    /// <summary>改不了自启时要说清为什么，而不是让按钮看起来像坏了。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoStartText))]
    public partial bool IsAutoStartSupported { get; set; }

    public string AutoStartText =>
        IsAutoStartSupported
            ? (IsAutoStartOn ? "开机自启：开" : "开机自启：关")
            : "开机自启：当前不能设置";

    /// <summary>
    /// 点 X 时是藏起来还是真退出。
    ///
    /// 【为什么默认是"藏"】
    /// 这个软件要拦的是"打开电脑就开始刷"——那一刻没有人会先打开它。
    /// 默认藏起来意味着它不会因为你关过一次窗口就整天缺席；
    /// 想要它彻底停下来，从托盘菜单里退出，那是一个明确的动作。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloseToTrayText))]
    public partial bool IsCloseToTray { get; set; } = true;

    public string CloseToTrayText => IsCloseToTray ? "关闭窗口时：藏到托盘继续跑" : "关闭窗口时：真的退出";

    /// <summary>
    /// 登记 / 取消开机自启。
    ///
    /// 【为什么失败要弹框而不是静默】
    /// 写注册表失败（权限、被策略软件拦）不会自己好转，
    /// 而用户看到的是"我点了开，它又跳回关"——比任何时候都需要一句解释。
    /// </summary>
    [RelayCommand]
    private async Task ToggleAutoStartAsync()
    {
        if (_autoStart is null)
        {
            return;
        }

        try
        {
            if (!_autoStart.TrySetEnabled(!IsAutoStartOn, out var error))
            {
                await ShowMessageAsync("没改成", error);
                return;
            }

            IsAutoStartOn = _autoStart.IsEnabled;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("切换开机自启", ex);
        }
    }

    /// <summary>切换"X 是藏还是退"。立刻告诉托盘，不用等下一次刷新。</summary>
    [RelayCommand]
    private void ToggleCloseToTray()
    {
        IsCloseToTray = !IsCloseToTray;
        _shell?.SetCloseToTray(IsCloseToTray);

        _ = SavePolicyAsync(PolicyKeys.CloseToTray, IsCloseToTray ? "true" : "false");
    }

    /// <summary>
    /// 现在就把窗口藏起来——用来立刻验证托盘通不通，
    /// 不必先琢磨 X 按钮按下去会发生什么。
    /// </summary>
    [RelayCommand]
    private void HideToTray() => _shell?.HideToTray(notify: true);

}
