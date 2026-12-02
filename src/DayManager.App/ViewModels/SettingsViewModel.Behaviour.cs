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
/// SettingsViewModel 的一部分（娱乐超时提醒 + AI 主动开口（都是行为开关））。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class SettingsViewModel
{
    // ==================== 娱乐超时提醒（从时间页挪过来） ====================

    /// <summary>干预引擎，界面直接绑它的状态文字。</summary>
    public InterventionService? Intervention => _intervention;

    [ObservableProperty]
    public partial bool IsReminderOn { get; set; } = true;

    [ObservableProperty]
    public partial int ThresholdMinutes { get; set; } = 30;

    public string ThresholdText => $"连续用同一个娱乐应用超过 {ThresholdMinutes} 分钟，弹一条系统通知";

    public bool IsThreshold15 => ThresholdMinutes == 15;

    public bool IsThreshold30 => ThresholdMinutes == 30;

    public bool IsThreshold45 => ThresholdMinutes == 45;

    public bool IsThreshold60 => ThresholdMinutes == 60;

    public bool HasIntervention => _intervention is not null;

    // ==================== AI 主动开口（从时间页挪过来） ====================

    [ObservableProperty]
    public partial bool IsProactiveOn { get; set; } = true;

    [ObservableProperty]
    public partial string ProactiveStatusText { get; set; } = "还没检查过";

    public bool HasProactive => _proactive is not null;

    public string ProactiveRuleText =>
        "早晨（8–11 点首次启动）说今天的计划；有开始时间的日程提前 10 分钟提醒；"
        + "21 点后说一句晚间总结；连着三天完成率不到三成时会来谈一次。"
        + "同一种一天只说一次，两次之间至少隔一小时。";

    /// <summary>现在就让 AI 说一句（否则只能干等到晚上九点才知道它说得好不好）。</summary>
    [RelayCommand]
    private async Task TestProactiveAsync()
    {
        if (_proactive is null)
        {
            return;
        }

        ProactiveStatusText = "正在让 AI 想一句……";

        try
        {
            var kind = DateTime.Now.Hour is >= 8 and < 11
                ? DayManager.Core.Proactive.ProactiveKind.Morning
                : DateTime.Now.Hour >= 21
                    ? DayManager.Core.Proactive.ProactiveKind.Evening
                    : DayManager.Core.Proactive.ProactiveKind.LowRate;

            var text = await _proactive.SpeakNowAsync(kind, markAsFired: false);

            ProactiveStatusText = string.IsNullOrWhiteSpace(text)
                ? _proactive.StatusText
                : $"说了：{text}";
        }
        catch (Exception ex)
        {
            CrashLogger.Write("试一句主动开口", ex);
            ProactiveStatusText = $"没说出来：{ex.Message}";
        }
    }

    partial void OnIsProactiveOnChanged(bool value)
    {
        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.ProactiveEnabled, value ? "true" : "false");
    }

    private bool _suppressPolicySave;
    private bool _policyLoaded;

    partial void OnIsReminderOnChanged(bool value)
    {
        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.InterventionEnabled, value ? "true" : "false");
    }

    partial void OnThresholdMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(ThresholdText));
        OnPropertyChanged(nameof(IsThreshold15));
        OnPropertyChanged(nameof(IsThreshold30));
        OnPropertyChanged(nameof(IsThreshold45));
        OnPropertyChanged(nameof(IsThreshold60));

        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.ThresholdMinutes, value.ToString());
    }

    [RelayCommand]
    private void SetThreshold(string raw)
    {
        if (int.TryParse(raw, out var minutes) && minutes > 0 && minutes != ThresholdMinutes)
        {
            ThresholdMinutes = minutes;
        }
    }

    [RelayCommand]
    private async Task SendTestNoticeAsync()
    {
        if (_intervention?.SendTestNotice() == true)
        {
            return;
        }

        var page = CurrentPage;
        if (page is not null)
        {
            await page.DisplayAlertAsync(
                "没发出去",
                "系统通知被拦住了。到 Windows 设置 → 系统 → 通知里看看 DayManager 是不是被关掉或静音了。",
                "好");
        }
    }

    private async Task LoadPolicyAsync()
    {
        if (_policyLoaded)
        {
            return;
        }

        _policyLoaded = true;

        try
        {
            var enabled = await _policy.GetBoolAsync(PolicyKeys.InterventionEnabled, true);
            var threshold = await _policy.GetIntAsync(PolicyKeys.ThresholdMinutes, 30);
            var proactive = await _policy.GetBoolAsync(PolicyKeys.ProactiveEnabled, true);

            _suppressPolicySave = true;
            IsReminderOn = enabled;
            ThresholdMinutes = threshold;
            IsProactiveOn = proactive;
            _suppressPolicySave = false;

            if (_proactive is not null)
            {
                ProactiveStatusText = _proactive.StatusText;
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("读取干预设置", ex);
        }
    }

    private static Page? CurrentPage =>
        Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;

}
