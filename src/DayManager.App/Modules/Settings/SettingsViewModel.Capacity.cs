using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Profile;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Settings;

/// <summary>
/// SettingsViewModel 的一部分：一天的容量（容量校准，2026-12-14）。
///
/// 【为什么单开一个文件】容量有自己的一小组状态：当前值、手动锚点、期限、固定开关、
/// 到期待问项。塞进 Behaviour 会让那 500 行再长一截；这里改容量只开这一个文件。
///
/// 【为什么页面上要显示"现在按几小时估算"】这是设置页——用户来调它，就得看见它现在是多少。
/// 主页面仍然不显示容量数字（只显示「比平时多」），那条"不制造倒计时压力"的约束没变。
/// </summary>
public partial class SettingsViewModel
{
    private const string CapacityTwoWeeks = "这两周（默认）";
    private const string CapacityThisMonth = "这个月";
    private const string CapacityLongTerm = "长期";

    private bool _suppressCapacitySave;

    /// <summary>当前生效容量（分钟）。</summary>
    [ObservableProperty]
    public partial int CapacityMinutes { get; set; }

    /// <summary>有没有设过容量（没设过时只提示"点「改」"）。</summary>
    [ObservableProperty]
    public partial bool HasCapacity { get; set; }

    /// <summary>
    /// 「自动校准」开关（开 = 自动）。
    ///
    /// 【为什么属性名和落库的意思反过来】策略表和 <see cref="CapacityCalibrationService"/> 里存的是
    /// "固定"（fixed）；界面上原来是否定说法（关 = 固定），用户得在脑子里再翻一次。
    /// 2026-12-15 走查把标签改成「自动校准」、开关"开 = 自动"：
    /// 视图这一侧跟着反过来，落库仍走 <see cref="SaveCapacityFixedAsync"/>（传 !value）。
    /// </summary>
    [ObservableProperty]
    public partial bool IsCapacityAuto { get; set; } = true;

    /// <summary>现在按多少估算。</summary>
    [ObservableProperty]
    public partial string CapacityText { get; set; } = string.Empty;

    /// <summary>当前处于哪种状态：手动期限内 / 自动校准 / 固定。</summary>
    [ObservableProperty]
    public partial string CapacityStateText { get; set; } = string.Empty;

    /// <summary>
    /// 有没有状态行要显示。自动校准中时为空——状态交给「自动校准」开关和上面的数值表达，
    /// 空字符串的 Label 不该在卡片里留一段空行（2026-12-15 删掉了原来那句指向下方规则的状态说明）。
    /// </summary>
    public bool HasCapacityState => !string.IsNullOrEmpty(CapacityStateText);

    partial void OnCapacityStateTextChanged(string value) =>
        OnPropertyChanged(nameof(HasCapacityState));

    /// <summary>到期要问的那一句；没有待问项时为空。</summary>
    [ObservableProperty]
    public partial string CapacityAskText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasCapacityAsk { get; set; }

    partial void OnIsCapacityAutoChanged(bool value)
    {
        if (_suppressCapacitySave || _capacity is null)
        {
            return;
        }

        _ = SaveCapacityFixedAsync(!value);
    }

    private async Task SaveCapacityFixedAsync(bool value)
    {
        try
        {
            await _capacity!.SetFixedAsync(value);
            await LoadCapacityAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("保存容量固定开关", ex);
        }
    }

    /// <summary>
    /// 「改」：问小时数 → 问这次手动设的管多久（这两周 / 这个月 / 长期）→ 落库。
    ///
    /// 【为什么期限要问】手动值只是锚点，不是锁定：一个过时的手动值会连着几周劝你做超量的事。
    /// 问清"管多久"，期限一到就恢复自动；到期若差得多还会再问一句。
    /// </summary>
    [RelayCommand]
    private async Task EditCapacityAsync()
    {
        if (_capacity is null)
        {
            return;
        }

        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        var currentHours = Math.Max(1, (int)Math.Round(CapacityMinutes / 60.0));

        var raw = await page.DisplayPromptAsync(
            "一天大概有几小时能做事？",
            "填个大概数（小时）。只用来判断今天排不排得下，不会显示成倒计时。",
            initialValue: currentHours.ToString(),
            accept: "下一步",
            cancel: "取消",
            keyboard: Keyboard.Numeric,
            maxLength: 2);

        if (raw is null)
        {
            return;
        }

        if (!int.TryParse(raw.Trim(), out var hours) || hours <= 0 || hours > 24)
        {
            return;
        }

        var choice = await page.DisplayActionSheetAsync("这次手动设的管多久？", "取消", null,
            CapacityTwoWeeks, CapacityThisMonth, CapacityLongTerm);

        if (string.IsNullOrEmpty(choice) || choice == "取消")
        {
            return;
        }

        var today = _clock.Today;
        DateOnly? until = choice switch
        {
            CapacityTwoWeeks => today.AddDays(14),
            CapacityThisMonth => new DateOnly(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month)),
            _ => null
        };

        try
        {
            await _capacity.SetManualAsync(hours * 60, until);
            await LoadCapacityAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("保存容量", ex);
        }
    }

    /// <summary>到期询问：改成新的（校准出的目标值）。</summary>
    [RelayCommand]
    private async Task AcceptCapacityAskAsync()
    {
        if (_capacity is null)
        {
            return;
        }

        try
        {
            await _capacity.AnswerPendingAsync(accept: true);
            await LoadCapacityAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("接受容量校准", ex);
        }
    }

    /// <summary>到期询问：保持原样（容量不动，恢复自动校准）。</summary>
    [RelayCommand]
    private async Task DismissCapacityAskAsync()
    {
        if (_capacity is null)
        {
            return;
        }

        try
        {
            await _capacity.AnswerPendingAsync(accept: false);
            await LoadCapacityAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("拒绝容量校准", ex);
        }
    }

    private async Task LoadCapacityAsync()
    {
        if (_capacity is null)
        {
            return;
        }

        try
        {
            var current = await _policy.GetIntAsync(PolicyKeys.BalanceDailyMinutes, 0);
            var fixedOn = await _policy.GetCapacityFixedAsync();
            var manual = await _policy.GetCapacityManualMinutesAsync();
            var until = await _policy.GetCapacityManualUntilAsync();
            var ask = await _policy.GetCapacityAskPendingAsync();
            var today = _clock.Today;

            _suppressCapacitySave = true;
            CapacityMinutes = current;
            HasCapacity = current > 0;
            IsCapacityAuto = !fixedOn;
            CapacityText = current > 0
                ? $"按每天 {CapacityHoursText(current)} 估算。"
                : "还没设过。点「改」填个大概数（比如 6 小时）。";
            CapacityStateText = fixedOn
                ? "固定，不自动调。"
                : ask is not null
                    ? "手动设的期限到了，下面那句在等你回答。"
                    : manual > 0 && until is { } u && today <= u
                        ? $"手动设的，到 {u:MM-dd} 前不自动调；到期后恢复自动校准。"
                        : string.Empty;   // 自动校准中：状态交给开关和上面的数值，不再另写一句
            HasCapacityAsk = ask is not null;
            CapacityAskText = ask is { } p
                ? $"你设的 {CapacityHoursText(p.Old)}，最近两周实际只做到 {CapacityHoursText(p.Target)}，要改吗？"
                : string.Empty;
            _suppressCapacitySave = false;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("读取容量设置", ex);
        }
    }

    private static string CapacityHoursText(int minutes)
    {
        var hours = minutes / 60.0;
        return Math.Abs(hours - Math.Round(hours)) < 0.05
            ? $"{Math.Round(hours)} 小时"
            : $"{hours:0.#} 小时";
    }
}
