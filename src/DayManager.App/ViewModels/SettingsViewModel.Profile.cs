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
/// SettingsViewModel 的一部分（AI 对你的理解 + 两边头像）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class SettingsViewModel
{
    // ==================== AI 对你的理解（画像里"聊出来的"那一半） ====================

    /// <summary>AI 对你的理解，画像里"聊出来的"那一半，你直接改。</summary>
    [ObservableProperty]
    public partial string AiUnderstanding { get; set; } = string.Empty;

    private CancellationTokenSource? _understandingSaveCts;

    partial void OnAiUnderstandingChanged(string value) => QueueUnderstandingSave();

    private void QueueUnderstandingSave()
    {
        _understandingSaveCts?.Cancel();
        _understandingSaveCts?.Dispose();

        var cts = new CancellationTokenSource();
        _understandingSaveCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200, cts.Token);
                await SavePolicyAsync(PolicyKeys.AiUnderstanding, AiUnderstanding);
            }
            catch (OperationCanceledException)
            {
                // 又接着打了：这一次取消，新的那次会负责存。
            }
        });
    }

    [RelayCommand]
    private async Task SaveUnderstandingAsync()
    {
        _understandingSaveCts?.Cancel();
        await SavePolicyAsync(PolicyKeys.AiUnderstanding, AiUnderstanding);
    }

    // ==================== 两边头像 ====================

    /// <summary>
    /// AI 那支笔。界面上所有 AI 头像圆共用同一个实例：
    /// 它不是每个圆一份的状态，只是"知道现在该画哪张图"的同一个对象。
    /// </summary>
    public AvatarDrawable AiAvatar { get; }

    /// <summary>你自己那支笔。同上。</summary>
    public AvatarDrawable MyAvatar { get; }

    /// <summary>
    /// 已经换过自定义头像（决定「恢复默认」那个按钮要不要露出来）。
    ///
    /// 【为什么按"图还在不在"算，而不是按"存没存过"】
    /// 头像文件在本机应用数据目录里，他有可能自己翻进去删掉。
    /// 那种情况下界面应该回到没换过的样子，而不是显示一个永远画不出来的设置。
    /// </summary>
    [ObservableProperty]
    public partial bool HasCustomAiAvatar { get; set; }

    /// <summary>同上，你自己那一侧。</summary>
    [ObservableProperty]
    public partial bool HasCustomMyAvatar { get; set; }

    /// <summary>
    /// 给 AI 换一张。
    ///
    /// 【为什么失败要说一句，而不是静默】
    /// 选图失败几乎都发生在他确实选了东西之后（格式怪、读不出来），
    /// 静默的表现是"头像没变"，他会以为自己点错了。
    /// </summary>
    [RelayCommand]
    private async Task PickAiAvatarAsync()
    {
        var ok = await _avatars.Ai.PickAsync();
        HasCustomAiAvatar = _avatars.Ai.HasCustom;

        if (!ok)
        {
            await ShowMessageAsync("没换成", "没选到图片，或者这张图读不出来。换一张（png / jpg）试试。");
        }
    }

    /// <summary>AI 恢复成默认的那个格子。</summary>
    [RelayCommand]
    private void ClearAiAvatar()
    {
        _avatars.Ai.Clear();
        HasCustomAiAvatar = _avatars.Ai.HasCustom;
    }

    /// <summary>给自己换一张。</summary>
    [RelayCommand]
    private async Task PickMyAvatarAsync()
    {
        var ok = await _avatars.Me.PickAsync();
        HasCustomMyAvatar = _avatars.Me.HasCustom;

        if (!ok)
        {
            await ShowMessageAsync("没换成", "没选到图片，或者这张图读不出来。换一张（png / jpg）试试。");
        }
    }

    /// <summary>自己那侧恢复成默认的人影。</summary>
    [RelayCommand]
    private void ClearMyAvatar()
    {
        _avatars.Me.Clear();
        HasCustomMyAvatar = _avatars.Me.HasCustom;
    }

}
