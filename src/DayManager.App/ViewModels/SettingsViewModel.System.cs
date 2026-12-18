using CommunityToolkit.Mvvm.ComponentModel;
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
///
/// 【2026-12-15 UI 瘦身】原来三个「状态按钮」改成两个开关行
/// （开机自启 / 关窗口时藏到托盘）：和娱乐、起身、主动开口那几张卡一样用开关，
/// 不用再从按钮文案里读"现在到底是开还是关"；那个立即藏托盘的一次性按钮
/// 不是设置项，删掉。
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

    /// <summary>正在把库/服务里的值回显到开关上：这时不要反过来写注册表或落库。</summary>
    private bool _suppressSystemSave;

    // ---------- 开机自启 ----------

    /// <summary>注册表里现在登记了没有。开关一动就写注册表，写完再按真实状态回显。</summary>
    [ObservableProperty]
    public partial bool IsAutoStartOn { get; set; }

    partial void OnIsAutoStartOnChanged(bool value)
    {
        if (_suppressSystemSave)
        {
            return;
        }

        _ = ApplyAutoStartAsync(value);
    }

    /// <summary>
    /// 按开关的目标值登记 / 取消开机自启。
    ///
    /// 【为什么失败要弹框而不是静默】
    /// 写注册表失败（权限、被策略软件拦、不是从 exe 启动）不会自己好转；
    /// 开关自己弹回去却不解释，用户只会以为"点了没反应"。
    /// 失败时把开关拨回服务里的真实状态，不让它停在一个假的开/关上。
    /// </summary>
    private async Task ApplyAutoStartAsync(bool enabled)
    {
        if (_autoStart is null)
        {
            SyncAutoStartFromService();
            return;
        }

        try
        {
            if (!_autoStart.TrySetEnabled(enabled, out var error))
            {
                SyncAutoStartFromService();
                await ShowMessageAsync("没改成", error);
                return;
            }

            SyncAutoStartFromService();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("切换开机自启", ex);
            SyncAutoStartFromService();
        }
    }

    /// <summary>按服务里的真实状态回显开关（加载、失败回滚、成功后对齐都走这里，不触发写回）。</summary>
    private void SyncAutoStartFromService()
    {
        _suppressSystemSave = true;
        IsAutoStartOn = _autoStart?.IsEnabled == true;
        _suppressSystemSave = false;
    }

    /// <summary>进页面时把注册表里的真实状态回显到开关。</summary>
    private void LoadAutoStart()
    {
        if (_autoStart is null)
        {
            return;
        }

        _suppressSystemSave = true;
        IsAutoStartOn = _autoStart.IsEnabled;
        _suppressSystemSave = false;
    }

    // ---------- 关窗口时藏到托盘 ----------

    /// <summary>
    /// 点 X 时是藏起来还是真退出。
    ///
    /// 【为什么默认是"藏"】
    /// 这个软件要拦的是"打开电脑就开始刷"——那一刻没有人会先打开它。
    /// 默认藏起来意味着它不会因为你关过一次窗口就整天缺席；
    /// 想要它彻底停下来，从托盘菜单里退出，那是一个明确的动作。
    /// </summary>
    [ObservableProperty]
    public partial bool IsCloseToTray { get; set; } = true;

    partial void OnIsCloseToTrayChanged(bool value)
    {
        if (_suppressSystemSave)
        {
            return;
        }

        _shell?.SetCloseToTray(value);
        _ = SavePolicyAsync(PolicyKeys.CloseToTray, value ? "true" : "false");
    }

    /// <summary>
    /// 进页面时回显「关窗口时藏到托盘」，并立刻告诉托盘：
    /// 它在任何界面操作之前就得按这个偏好拦住"关闭"。
    /// </summary>
    private void LoadCloseToTray(bool closeToTray)
    {
        _suppressSystemSave = true;
        IsCloseToTray = closeToTray;
        _suppressSystemSave = false;

        _shell?.SetCloseToTray(IsCloseToTray);
    }
}
