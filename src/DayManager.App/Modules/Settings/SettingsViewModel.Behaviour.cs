using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Proactive;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Core.Modules.Proactive;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Settings;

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

    /// <summary>
    /// 阈值说明。具体分钟数由下面那排 chip 表达，句子不再重复一个数字
    /// （2026-12-15：原文"超过 15 分钟"和已选 chip 说的是同一件事，说两遍）。
    /// </summary>
    public string ThresholdText => "同一娱乐应用连续用满阈值就提醒一次";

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

    /// <summary>
    /// 页底「测试与排查」有没有东西可测：娱乐干预通知或主动开口至少有一个服务在。
    /// 两个服务都没有时，整个折叠入口不显示（和两张卡各自的 IsVisible 规则一致）。
    /// </summary>
    public bool HasDiagnostics => HasIntervention || HasProactive;

    // ==================== 晚间总结时间 ====================

    /// <summary>
    /// 晚间总结的时刻。落库在 <c>proactive.evening_start</c>（HH:mm）。
    ///
    /// 【为什么是"点开一个只列合法时刻的面板"，而不是系统 TimePicker（2026-12-05 第二次改）】
    /// 第一版是一排 chip（日界可调后涨到 14 个以上，横着排不下）；
    /// 第二版换了 MAUI 的 <c>TimePicker</c>，结果两个问题：
    ///   ① WinUI 那个滚轮/表盘和这个软件的版式完全不搭（用户原话"好丑"）；
    ///   ② 它没有 min/max，选到越界值时要在 setter 里把值写回去，
    ///      **在控件自己的值变更回调里改它绑定的值**会把原生选择器卡死（用户实测"卡死了"）。
    /// 现在改成自己的面板：只列出日界之内、20:00 之后的时刻——
    /// **非法时间根本选不到**，也就不存在"选完再纠回来"这一步。版式沿用卡片/chip 那套。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EveningStartText))]
    public partial TimeSpan EveningStartTime { get; set; } = TimeSpan.FromHours(21.5);

    /// <summary>「晚间总结时间」按钮上的字（HH:mm）。</summary>
    public string EveningStartText => ClockText(EveningStartTime);

    partial void OnEveningStartTimeChanged(TimeSpan value)
    {
        // 只在"值真的变了"时落库。这里**不做纠边界**：
        // 能进来这个 setter 的值只来自两个地方——面板里合法的档位、或者从库里读出来的值
        // （读的那条在 LoadPolicyAsync 里已经收过边界了）。少一条热路径就少一类卡死。
        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.ProactiveEveningStart, ClockText(value));
    }

    /// <summary>
    /// 一句话说清晚间时间能被日界卡到哪儿。
    /// 【为什么带上"再晚就跨日界"】被日界截住是规则，不是限制；说清原因比只报一个上限好懂。
    /// </summary>
    public string EveningLatestText =>
        $"最晚 {ProactiveDecider.EveningLatestFor(DayStartHour):HH:mm}（再晚就跨日界）。";

    /// <summary>晚间时间面板是否打开。</summary>
    [ObservableProperty]
    public partial bool IsEveningPickerOpen { get; set; }

    /// <summary>面板里列出的合法档位（跟着日界变，不含任何"说不出去"的时刻）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ChipChoice> EveningOptions { get; } = new();

    [RelayCommand]
    private void OpenEveningPicker()
    {
        RebuildEveningOptions();
        IsEveningPickerOpen = true;
    }

    [RelayCommand]
    private void CloseEveningPicker() => IsEveningPickerOpen = false;

    /// <summary>
    /// 选了某一档。参数是字符串（XAML 的 CommandParameter 永远是字符串，同一个坑踩过）。
    /// </summary>
    [RelayCommand]
    private async Task PickEveningAsync(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !TimeOnly.TryParseExact(value, new[] { "HH:mm", "H:mm" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return;
        }

        IsEveningPickerOpen = false;
        EveningStartTime = parsed.ToTimeSpan();

        // 值没变时 setter 里那条保存不会触发（属性没变），所以这里补一次，
        // 保证"点回原来那一档"也算一次明确的选择。
        await SavePolicyAsync(PolicyKeys.ProactiveEveningStart, ClockText(parsed.ToTimeSpan()));
    }

    /// <summary>
    /// 按当前日界生成档位：晚上 20:00 起、每半小时一档，最后一档是"日界前一分钟"。
    ///
    /// 【为什么最后一档精确到分钟】日界 0 点时，用户想设的是"睡前最后一刻"（23:59），
    /// 半小时粒度会把这一档丢掉。
    /// </summary>
    private void RebuildEveningOptions()
    {
        EveningOptions.Clear();

        var hour = DayStartHour;
        var latest = ProactiveDecider.EveningLatestFor(hour);
        var current = ClockText(EveningStartTime);

        int Offset(TimeOnly t) => ((t.Hour * 60 + t.Minute) - hour * 60 + 24 * 60) % (24 * 60);

        var earliest = Offset(ProactiveDecider.EveningEarliest);
        var last = Offset(latest);

        for (var off = earliest; off < last; off += 30)
        {
            AddEveningOption(new TimeOnly(((hour * 60 + off) % (24 * 60)) / 60,
                ((hour * 60 + off) % (24 * 60)) % 60), current);
        }

        AddEveningOption(latest, current);
    }

    /// <summary>
    /// 把晚间时间收进 [20:00, 日界前一分钟]。
    ///
    /// 【什么时候会用】只有两处：从库里读出来的历史值（可能是在旧日界下存的）、
    /// 以及用户改了日界之后。面板本身只列合法档位，用不到它。
    /// 【为什么用"离日界多少分钟"的偏移来比】区间跨午夜（20:00–24:00 + 00:00–日界），
    /// 直接比大小会让 00:30 永远"小于 23:59"。
    /// </summary>
    private static TimeOnly ClampEvening(TimeOnly value, int dayStartHour) =>
        ProactiveDecider.ClampEvening(value, dayStartHour);

    private void AddEveningOption(TimeOnly value, string current)
    {
        var text = value.ToString("HH:mm", CultureInfo.InvariantCulture);

        if (EveningOptions.Any(x => x.Value == text))
        {
            return;
        }

        EveningOptions.Add(new ChipChoice(text, text) { IsPicked = text == current });
    }

    /// <summary>HH:mm（本地化到分钟，不带秒——这个设置本来就只到分钟）。</summary>
    private static string ClockText(TimeSpan value) =>
        new TimeOnly(value.Hours, value.Minutes).ToString("HH:mm", CultureInfo.InvariantCulture);

    // ==================== 起身提醒（默认关） ====================

    [ObservableProperty]
    public partial bool IsStandupOn { get; set; }

    [ObservableProperty]
    public partial int StandupMinutes { get; set; } = 90;

    public IReadOnlyList<int> StandupOptions { get; } = new[] { 60, 90, 120 };

    partial void OnIsStandupOnChanged(bool value)
    {
        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.StandupEnabled, value ? "true" : "false");
    }

    [RelayCommand]
    private async Task SetStandupMinutesAsync(string value)
    {
        // 【为什么参数是 string 而不是 int】XAML 里 CommandParameter="90" 传的永远是字符串。
        // 用 RelayCommand<int> 会在 CanExecute 阶段就抛 ArgumentException（实测：设置页一打开就崩），
        // 因为 MAUI 会用那个字符串去问"这个命令能不能执行"。
        if (!int.TryParse(value, out var minutes) || minutes <= 0)
        {
            return;
        }

        StandupMinutes = minutes;
        await SavePolicyAsync(PolicyKeys.StandupMinutes, minutes.ToString());
    }

    // ==================== 一天从几点开始（日界） ====================

    /// <summary>日界小时（0–6，0 = 日历日）。落库在 <c>day.start_hour</c>。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DayStartHourText))]
    [NotifyPropertyChangedFor(nameof(EveningLatestText))]
    public partial int DayStartHour { get; set; } = DayBoundary.DefaultStartHour;

    /// <summary>
    /// 一行说明当前档位（2026-12-15 起用"现在：……"的动态说法，和「一天从几点开始」对齐）。
    /// 0 点单独解释成"日历日"：说成"0 点前都算前一天"是句废话，用户还是不知道 0 点是什么意思。
    /// </summary>
    public string DayStartHourText => DayStartHour == 0
        ? "现在：一天就是日历日"
        : $"现在：{DayStartHour} 点前都算前一天";

    /// <summary>七个档位。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ChipChoice> DayStartChoices { get; } = new();

    /// <summary>
    /// 改日界。**这是全系统的一条口径**，不是某一个页面的显示偏好。
    ///
    /// 【为什么改完要立即告诉正在跑的页面】设置保存后，日程页可能正停在
    /// "旧今天"上。不通知它的话，界面显示旧今天、逾期滚入按新边界算，
    /// 又变回这次要消灭的两套口径。
    /// </summary>
    [RelayCommand]
    private async Task SetDayStartHourAsync(string value)
    {
        // XAML 的 CommandParameter 永远是字符串（同一个坑摔过一次，见 SetStandupMinutes）。
        if (!int.TryParse(value, out var hour))
        {
            return;
        }

        hour = DayBoundary.ClampSetting(hour);

        if (hour == DayStartHour)
        {
            return;
        }

        DayStartHour = hour;
        _clock.Set(hour);

        // 晚间时间可能因此越界（比如刚从 4 点调回 0 点，原来选的 00:30 就不成立了）：
        // 收进边界并写回去，而不是留一个永远说不出去的值。
        // 【为什么用抑制标志】赋值的 setter 会自己再走一遍保存，
        // 这里只要一次写入，否则同一条设置会被写两次。
        var previousEvening = EveningStartTime;
        var clampedEvening = ClampEvening(TimeOnly.FromTimeSpan(previousEvening), hour);

        _suppressPolicySave = true;
        EveningStartTime = clampedEvening.ToTimeSpan();
        RebuildDayStartChoices();
        _suppressPolicySave = false;
        IsEveningPickerOpen = false;

        if (clampedEvening.ToTimeSpan() != previousEvening)
        {
            await SavePolicyAsync(PolicyKeys.ProactiveEveningStart, ClockText(clampedEvening.ToTimeSpan()));
        }

        // 专用方法里已经带 0–6 收边界和来源标记，不要再走一遍通用的 SavePolicyAsync。
        await _policy.SetDayStartHourAsync(hour);

        // 界面跟着重算"今天"。
        WeakReferenceMessenger.Default.Send(new DayBoundaryChangedMessage());
    }

    /// <summary>按当前日界重建七个档位。</summary>
    private void RebuildDayStartChoices()
    {
        DayStartChoices.Clear();

        for (var hour = 0; hour <= DayBoundary.MaxSettingHour; hour++)
        {
            DayStartChoices.Add(new ChipChoice(hour == 0 ? "0 点（日历日）" : $"{hour} 点", hour.ToString())
            {
                IsPicked = hour == DayStartHour
            });
        }
    }

    // ==================== 一般作息（起止时间 + 自动推断） ====================

    private static readonly (string Label, string Value)[] WorkStartOptionDefs =
    [
        ("自动推断", RestRoutineRules.AutoPolicyValue),
        ("07:00", "07:00"),
        ("08:00", "08:00"),
        ("09:00", "09:00"),
        ("10:00", "10:00"),
        ("11:00", "11:00")
    ];

    private static readonly (string Label, string Value)[] WorkEndOptionDefs =
    [
        ("自动推断", RestRoutineRules.AutoPolicyValue),
        ("22:00", "22:00"),
        ("22:30", "22:30"),
        ("23:00", "23:00"),
        ("23:30", "23:30"),
        ("00:00", "00:00"),
        ("00:30", "00:30"),
        ("01:00", "01:00"),
        ("01:30", "01:30"),
        ("02:00", "02:00")
    ];

    [ObservableProperty]
    public partial string WorkRoutineSummaryText { get; set; } = "当前生效：08:00 – 23:00（自动推断 · 正在读取）";

    public System.Collections.ObjectModel.ObservableCollection<ChipChoice> WorkStartChoices { get; } = new();

    public System.Collections.ObjectModel.ObservableCollection<ChipChoice> WorkEndChoices { get; } = new();

    [RelayCommand]
    private async Task SetWorkStartChoiceAsync(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var clean = value.Trim();
        await SavePolicyAsync(PolicyKeys.WorkHoursStart, clean, "用户在设置里改了「一般作息开始时间」");
        await RefreshWorkRoutineAsync();
        WeakReferenceMessenger.Default.Send(new DayBoundaryChangedMessage());
    }

    [RelayCommand]
    private async Task SetWorkEndChoiceAsync(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var clean = value.Trim();
        await SavePolicyAsync(PolicyKeys.WorkHoursEnd, clean, "用户在设置里改了「一般作息结束时间」");
        await RefreshWorkRoutineAsync();
        WeakReferenceMessenger.Default.Send(new DayBoundaryChangedMessage());
    }

    private async Task RefreshWorkRoutineAsync()
    {
        try
        {
            var rawStart = await _policy.GetRawAsync(PolicyKeys.WorkHoursStart);
            var rawEnd = await _policy.GetRawAsync(PolicyKeys.WorkHoursEnd);

            var selectedStart = RestRoutineRules.IsAutoOrUnset(rawStart) ? RestRoutineRules.AutoPolicyValue : rawStart!.Trim();
            var selectedEnd = RestRoutineRules.IsAutoOrUnset(rawEnd) ? RestRoutineRules.AutoPolicyValue : rawEnd!.Trim();

            WorkStartChoices.Clear();
            foreach (var (label, val) in WorkStartOptionDefs)
            {
                WorkStartChoices.Add(new ChipChoice(label, val) { IsPicked = string.Equals(val, selectedStart, StringComparison.OrdinalIgnoreCase) });
            }

            WorkEndChoices.Clear();
            foreach (var (label, val) in WorkEndOptionDefs)
            {
                WorkEndChoices.Add(new ChipChoice(label, val) { IsPicked = string.Equals(val, selectedEnd, StringComparison.OrdinalIgnoreCase) });
            }

            var memories = _memories is not null ? await _memories.GetAllAsync() : null;
            List<NightActivitySample>? samples = null;
            if (_usage is not null && (RestRoutineRules.IsAutoOrUnset(rawStart) || RestRoutineRules.IsAutoOrUnset(rawEnd)))
            {
                samples = await _usage.GetRecentRoutineSamplesAsync(_clock.Today, 7);
            }

            var resolved = RestRoutineRules.Resolve(rawStart, rawEnd, memories, samples);
            WorkRoutineSummaryText = resolved.SummaryText;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("读取一般作息", ex);
        }
    }

    // ==================== 娱乐超时提醒的其余部分 ====================

    private bool _suppressPolicySave;
    private bool _policyLoaded;

    // ==================== AI 权限（2026-12-19「朋友核心第一刀」） ====================

    /// <summary>
    /// 「高影响操作」能不能让 AI 做：删任务（delete_item）、删记忆（delete_memory）。
    ///
    /// 【默认关，且只能由用户在这里改】落库在 <c>ai.permission.high_impact</c>，
    /// AI 没有任何工具能写这个键；开了之后每次删除前仍要用户在对话里明确确认。
    /// </summary>
    [ObservableProperty]
    public partial bool IsHighImpactAllowed { get; set; }

    partial void OnIsHighImpactAllowedChanged(bool value)
    {
        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(
            PolicyKeys.AiHighImpactAllowed,
            value ? "true" : "false",
            "用户在设置里改了 AI 权限（高影响操作）");
    }

    partial void OnIsProactiveOnChanged(bool value)
    {
        if (_suppressPolicySave)
        {
            return;
        }

        _ = SavePolicyAsync(PolicyKeys.ProactiveEnabled, value ? "true" : "false");
    }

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

    // ==================== 页底「测试与排查」（默认收起） ====================

    /// <summary>
    /// 页底折叠是否展开。默认收起：测试通知、试一句、状态这些是排障用的低频入口，
    /// 不和日常开关挤在一屏里（2026-12-15 UI 瘦身）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiagnosticsToggleText))]
    public partial bool IsDiagnosticsOpen { get; set; }

    /// <summary>折叠按钮上的字（后缀用小写 v，同大任务页归档区那条规矩：不用字体里可能缺的字形）。</summary>
    public string DiagnosticsToggleText => IsDiagnosticsOpen ? "收起 v" : "展开 v";

    [RelayCommand]
    private void ToggleDiagnostics() => IsDiagnosticsOpen = !IsDiagnosticsOpen;

    [RelayCommand]
    private async Task SendTestNoticeAsync()
    {
        if (_intervention?.SendTestNotice() == true)
        {
            return;
        }

        await ShowNoticeFailedAsync();
    }

    /// <summary>
    /// 发一条「AI 主动开口」样式的测试通知（打开 / 别再提）。
    ///
    /// 【为什么要多这一个按钮】那套按钮一天才出现一两次，而"文字折成两行"
    /// 只有真机看得见；等自然出现再发现，代价是一整天的排版难看。
    /// </summary>
    [RelayCommand]
    private async Task SendProactiveTestNoticeAsync()
    {
        if (_intervention?.SendProactiveTestNotice() == true)
        {
            return;
        }

        await ShowNoticeFailedAsync();
    }

    private async Task ShowNoticeFailedAsync()
    {
        var page = CurrentPage;
        if (page is not null)
        {
            await page.DisplayAlertAsync(
                "没发出去",
                "系统通知被拦住了。到 Windows 设置 → 系统 → 通知里看看 DayManager 是不是被关掉或静音了。",
                "好");
        }
    }

    /// <summary>「试一句」：现在就让 AI 说一句（否则只能干等到晚上九点才知道它说得好不好）。</summary>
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
            // 手动测试只是"让它说一句"，场合按当前时段挑一个像样的即可。
            var now = DateTimeOffset.Now;
            var kind = ProactiveDecider.IsEveningDue(
                    now, ProactiveDecider.DefaultEveningStart, _clock.StartHour)
                ? ProactiveKind.Evening
                : ProactiveKind.Morning;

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
            var eveningStart = await _policy.GetRawAsync(PolicyKeys.ProactiveEveningStart);
            var standupOn = await _policy.GetBoolAsync(PolicyKeys.StandupEnabled, false);
            var standupMinutes = await _policy.GetIntAsync(PolicyKeys.StandupMinutes, 90);
            var dayStartHour = await _policy.GetDayStartHourAsync();
            var highImpactAllowed = await _policy.GetBoolAsync(PolicyKeys.AiHighImpactAllowed, false);

            _suppressPolicySave = true;
            IsReminderOn = enabled;
            ThresholdMinutes = threshold;
            IsProactiveOn = proactive;
            IsHighImpactAllowed = highImpactAllowed;

            // 存进去的值可能在新日界下越界（比如以前存过 00:30，现在日界是 0 点）：
            // 收进边界再显示，否则面板里一个当前档位都不亮。
            var evening = TimeOnly.TryParseExact(eveningStart, new[] { "HH:mm", "H:mm" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedEvening)
                ? parsedEvening
                : ProactiveDecider.DefaultEveningStart;

            EveningStartTime = ClampEvening(evening, dayStartHour).ToTimeSpan();

            IsStandupOn = standupOn;
            StandupMinutes = standupMinutes;
            DayStartHour = dayStartHour;

            // 日界档位按读出来的值重建；晚间面板的档位在打开时才生成（依赖日界）。
            RebuildDayStartChoices();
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

        // 容量卡的状态跟着策略库走（在单独的分部文件里）。
        await LoadCapacityAsync();
        await RefreshWorkRoutineAsync();
    }

    private static Page? CurrentPage =>
        Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;
}
