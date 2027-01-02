using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Proactive;
using DayManager.App.Modules.Profile;
using DayManager.App.Modules.Sync;
using DayManager.App.UI;
using DayManager.App.UI.Drawables;
using DayManager.Core.Common;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Settings;
using DayManager.Data.Infrastructure;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Settings;

/// <summary>
/// 设置页的大脑：所有"填一次就再也不看"的东西。
///
/// 【为什么单独开一页，而不是继续堆在时间页】
/// 时间页原本装着统计（本职）+ 五张设置卡，越堆越长，
/// 而其中四张（外观、AI 说话方式、AI 接入、后台与开机）跟"时间去了哪"毫无关系。
/// 时间页是每天要翻的，设置是一年不点几次的，混在一起的结果是
/// 每次想看今天的时长都要先滚过一堆偏好设置。
///
/// 【为什么这一页不占 Tab】
/// Tab 的顺序是优先级的表达（对话放第一）。设置不是工作流目的地，
/// 是"偶尔去一次"的地方——占一个 Tab 等于天天给它留着一块没人看的位子。
/// 所以和「拆解」一样注册成普通页面，从时间页底部一行入口进来，
/// 左侧侧边栏就是入口，来回都走它。
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly PolicyRepository _policy;
    private readonly AiSettings _ai;
    private readonly ApiClient? _api;
    private readonly AvatarService _avatars;

    /// <summary>「今天从几点算起」的唯一出处（2026-12-05 统一日界）。</summary>
    private readonly DayClock _clock;

    /// <summary>
    /// 托盘与开机自启。可空：这是 Windows 特有的能力，
    /// Android 上没有托盘这回事，注入 null 时这一块就不显示。
    /// </summary>
    private readonly IWindowShell? _shell;
    private readonly IAutoStartService? _autoStart;

    private readonly ThemeService _theme;
    private readonly InterventionService? _intervention;
    private readonly ProactiveNudgeService? _proactive;
    private readonly CapacityCalibrationService? _capacity;

    /// <summary>整理长标题要扫 Item 表、改标题备注（2026-12-14）。可空：设置页其它功能不依赖它。</summary>
    private readonly ItemRepository? _items;
    private readonly CloudSyncService? _cloudSync;
    private readonly DayManager.Data.Modules.Memory.MemoryRepository? _memories;
    private readonly DayManager.Data.Modules.Time.UsageRepository? _usage;

    public SettingsViewModel(
        PolicyRepository policy,
        AiSettings ai,
        AvatarService avatars,
        DayClock clock,
        ApiClient? api = null,
        IWindowShell? shell = null,
        IAutoStartService? autoStart = null,
        ThemeService? theme = null,
        InterventionService? intervention = null,
        ProactiveNudgeService? proactive = null,
        DataExportService? export = null,
        DatabaseBackupService? backup = null,
        CapacityCalibrationService? capacity = null,
        ItemRepository? items = null,
        CloudSyncService? cloudSync = null,
        DayManager.Data.Modules.Memory.MemoryRepository? memories = null,
        DayManager.Data.Modules.Time.UsageRepository? usage = null)
    {
        AiAvatar = new AvatarDrawable(avatars.Ai);
        MyAvatar = new AvatarDrawable(avatars.Me);
        _policy = policy;
        _ai = ai;
        _api = api;
        _avatars = avatars;
        _clock = clock;
        _shell = shell;
        _autoStart = autoStart;
        _theme = theme ?? new ThemeService(policy);
        _intervention = intervention;
        _proactive = proactive;
        _export = export;
        _backup = backup;
        _capacity = capacity;
        _items = items;
        _cloudSync = cloudSync;
        _memories = memories;
        _usage = usage;

        if (_proactive is not null)
        {
            // 服务那边状态一变就同步过来。它是定时跑的，平时完全静默——
            // 界面上没有这句话，用户没法区分"还没到点儿"和"坏了"。
            _proactive.StatusChanged += () =>
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    ProactiveStatusText = _proactive.StatusText;
                    OnPropertyChanged(nameof(ProactiveStatusText));
                });
        }

        // 设置从库里读一次（构造函数不能 await，后台跑）。
        // 【为什么不再按"有没有干预/主动开口"来条件加载】2026-12-05 起「一天从几点开始」
        // 是一张独立的系统卡，任何平台都要能改——它不属于那两个可选服务。
        // 上次停在哪一段是视图偏好（Preferences），构造函数里同步回显即可。
        RestoreTab();
        _ = LoadPolicyAsync();
    }

    // ==================== 三段 tab（2026-12-15 UI 瘦身） ====================

    /// <summary>
    /// 设置页从一条长卷拆成三段：AI / 提醒与时间 / 数据与系统，每段只显示自己的卡。
    /// 上次停在哪一段记在 Preferences 里——这只是视图偏好，不算一个新的设置项。
    /// </summary>
    private const string SettingsTabKey = "ui.settingsTab";

    private const string TabAi = "ai";
    private const string TabReminders = "reminders";
    private const string TabDataSystem = "dataSystem";

    [ObservableProperty]
    public partial bool IsAiTab { get; set; } = true;

    [ObservableProperty]
    public partial bool IsRemindersTab { get; set; }

    [ObservableProperty]
    public partial bool IsDataSystemTab { get; set; }

    /// <summary>切到某一段，并记住这次的选择（下次打开还停在这里）。</summary>
    [RelayCommand]
    private void SelectTab(string value)
    {
        var tab = NormalizeTab(value);
        ApplyTab(tab);
        Preferences.Default.Set(SettingsTabKey, tab);
    }

    /// <summary>打开设置页时回到上次停的那一段；没记过（或记录坏了）就回到 AI。</summary>
    private void RestoreTab() => ApplyTab(NormalizeTab(Preferences.Default.Get(SettingsTabKey, TabAi)));

    /// <summary>只认三个值；CommandParameter 永远来自 XAML 的字符串，认不出来就当 AI。</summary>
    private static string NormalizeTab(string value) =>
        value == TabReminders || value == TabDataSystem ? value : TabAi;

    private void ApplyTab(string tab)
    {
        IsAiTab = tab == TabAi;
        IsRemindersTab = tab == TabReminders;
        IsDataSystemTab = tab == TabDataSystem;
    }

    // ==================== AI 接入（密钥） ====================

    /// <summary>
    /// 密钥输入框里的内容。**注意它只在内存里和 Preferences（注册表）里**，
    /// 不会被写进任何随程序目录分发的配置文件。
    /// </summary>
    [ObservableProperty]
    public partial string AiKeyInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AiBaseUrlInput { get; set; } = AiSettings.DefaultBaseUrl;

    [ObservableProperty]
    public partial string AiModelInput { get; set; } = AiSettings.DefaultModel;

    // Phase 4 · P4-4：强推理模型（可选，留空自动回退日常模型）
    [ObservableProperty]
    public partial string ReasoningKeyInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReasoningBaseUrlInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReasoningModelInput { get; set; } = string.Empty;

    // Phase 3 · P3-3：云端多端同步（可选，留空保持纯本地单机模式）
    [ObservableProperty]
    public partial string CloudUrlInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CloudEmailInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CloudPasswordInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CloudTokenInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CloudDevicesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ReasoningStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CloudSyncStatusText { get; set; } = "当前为纯本地单机模式（填写云端地址与令牌后可跨端增量同步）。";

    [ObservableProperty]
    public partial bool IsCloudSyncing { get; set; }

    [ObservableProperty]
    public partial string AiStatusText { get; set; } = "还没填密钥";

    [ObservableProperty]
    public partial bool AiStatusOk { get; set; }

    [ObservableProperty]
    public partial bool IsTestingAi { get; set; }

    public string AiTestButtonText => IsTestingAi ? "正在试…" : "保存并试一下";

    /// <summary>把界面上的三行写回 Preferences。</summary>
    [RelayCommand]
    private void SaveAi()
    {
        _ai.ApiKey = (AiKeyInput ?? string.Empty).Trim();
        _ai.BaseUrl = (AiBaseUrlInput ?? string.Empty).Trim();
        _ai.Model = (AiModelInput ?? string.Empty).Trim();
        _ai.ReasoningApiKey = (ReasoningKeyInput ?? string.Empty).Trim();
        _ai.ReasoningBaseUrl = (ReasoningBaseUrlInput ?? string.Empty).Trim();
        _ai.ReasoningModel = (ReasoningModelInput ?? string.Empty).Trim();
        _ai.Save();

        AiStatusText = _ai.HasKey ? "已保存。点右边的按钮试一下能不能通。" : "密钥还没填。";
        AiStatusOk = false;
    }

    [RelayCommand]
    private async Task SaveAndSyncCloudAsync()
    {
        var url = (CloudUrlInput ?? string.Empty).Trim().TrimEnd('/');
        var token = (CloudTokenInput ?? string.Empty).Trim();
        Preferences.Default.Set(CloudSyncService.KeyCloudUrl, url);
        Preferences.Default.Set(CloudSyncService.KeyCloudToken, token);

        if (_cloudSync is null)
        {
            CloudSyncStatusText = "云同步服务未启用。";
            return;
        }

        IsCloudSyncing = true;
        CloudSyncStatusText = "正在与云端增量同步…";
        try
        {
            var (_, msg) = await _cloudSync.SyncNowAsync();
            CloudSyncStatusText = msg;
        }
        finally
        {
            IsCloudSyncing = false;
        }
    }

    [RelayCommand]
    private void ClearCloudSync()
    {
        CloudUrlInput = string.Empty;
        CloudTokenInput = string.Empty;
        CloudDevicesText = string.Empty;
        AccountStatusText = "本地默认账号（单机免登录）";
        Preferences.Default.Remove(CloudSyncService.KeyCloudUrl);
        Preferences.Default.Remove(CloudSyncService.KeyCloudToken);
        CloudSyncStatusText = "已切回纯本地单机模式，所有数据仅保存在本机。";
    }

    [RelayCommand]
    private Task LoginCloudAsync() => AuthCloudAsync(isRegister: false);

    [RelayCommand]
    private Task RegisterCloudAsync() => AuthCloudAsync(isRegister: true);

    private async Task AuthCloudAsync(bool isRegister)
    {
        if (_cloudSync is null)
        {
            CloudSyncStatusText = "云同步服务未启用。";
            return;
        }

        IsCloudSyncing = true;
        CloudSyncStatusText = isRegister ? "正在注册云端账号…" : "正在登录云端账号…";
        try
        {
            var (ok, token, msg) = await _cloudSync.LoginOrRegisterAsync(
                CloudUrlInput, CloudEmailInput, CloudPasswordInput, isRegister);
            CloudSyncStatusText = msg;
            if (ok)
            {
                CloudTokenInput = token;
                CloudPasswordInput = string.Empty;
                AccountStatusText = $"云端账号：{CloudEmailInput.Trim()}";
                await RefreshCloudDevicesAsync();
            }
        }
        finally
        {
            IsCloudSyncing = false;
        }
    }

    private async Task RefreshCloudDevicesAsync()
    {
        if (_cloudSync is null || !_cloudSync.IsCloudConfigured)
        {
            CloudDevicesText = string.Empty;
            return;
        }

        var devices = await _cloudSync.GetDevicesAsync();
        CloudDevicesText = devices.Count == 0
            ? "已连设备：暂无"
            : "已连设备：" + string.Join("、", devices.Select(d => $"{d.DeviceName}({d.Platform})"));
    }

    [RelayCommand]
    private async Task TestReasoningAiAsync()
    {
        SaveAi();
        if (_api is null)
        {
            ReasoningStatusText = "AI 服务还没连上，稍等几秒再试。";
            return;
        }

        ReasoningStatusText = "正在测试强推理模型…";
        var reply = await _api.TestReasoningChatAsync();
        ReasoningStatusText = reply.Success
            ? $"强推理模型已连通（{reply.Model ?? "已连接"}）。"
            : $"测试未通过：{reply.ErrorMessage ?? "请检查模型配置"}";
    }

    /// <summary>
    /// 真的发一条最小的请求，确认这条路走得通。
    ///
    /// 【为什么要真发一条，而不是只看"填了没有"】
    /// 密钥错一位也能填进去。填完以为能用、到真要用的时候才发现不对，
    /// 那次失败正好发生在他开口说正事的当下——最打击人的时机。
    /// 一个字的请求只花几分钱，换"填完就知道能不能用"，值。
    /// </summary>
    [RelayCommand]
    private async Task TestAiAsync()
    {
        SaveAi();

        if (_api is null)
        {
            AiStatusText = "AI 服务还没连上，稍等几秒再试。";
            return;
        }

        if (!_ai.HasKey)
        {
            AiStatusText = "先填密钥再试。";
            return;
        }

        IsTestingAi = true;
        AiStatusText = "正在试…";
        OnPropertyChanged(nameof(AiTestButtonText));

        try
        {
            var reply = await _api.ChatAsync(
                new List<ChatMessageDto> { new() { Role = "user", Content = "只回一个字：好" } },
                jsonMode: false,
                maxTokens: 8);

            AiStatusOk = reply.Success;
            AiStatusText = reply.Success
                ? $"通了（{reply.Model ?? "已连接"}）。回对话页说句话试试。"
                : reply.ErrorMessage ?? "没通过，看看密钥对不对。";
        }
        catch (Exception ex)
        {
            AiStatusOk = false;
            AiStatusText = "连不上 AI 服务。";
            CrashLogger.Write("测试 AI 密钥", ex);
        }
        finally
        {
            IsTestingAi = false;
            OnPropertyChanged(nameof(AiTestButtonText));
        }
    }

    // ==================== AI 怎么说话 ====================

    /// <summary>
    /// 2026-12-22 修稳单 §2：语气三档已删，这里只剩人设。
    /// 「它怎么说话」由下面这段人设管；没写人设时由 FriendPrompt 的默认风格段兜底。
    /// 库里的旧语气行不迁移、不删、也不再读。
    /// </summary>
    /// <remarks>
    /// 他自己写的那段人设。可空；能写多行，最多 <see cref="AiTone.MaxPersonaLength"/> 字。
    /// </remarks>
    [ObservableProperty]
    public partial string AiPersona { get; set; } = string.Empty;

    /// <summary>字数提示。写在输入框右下角，让人知道还能写多少。</summary>
    public string PersonaCountText =>
        $"{AiTone.NormalizePersona(AiPersona).Length} / {AiTone.MaxPersonaLength} 字";

    /// <summary>
    /// 停手一会儿就自己存。
    ///
    /// 【为什么改成"停手就存"而不是只靠失焦】
    /// 失焦存对人设框来说不再够用：现在能写几百字，
    /// 写到一半被别的窗口抢走焦点、或者压根忘了点别处直接关掉页面，
    /// 丢的就不是"最后几个字"而是一整段设定。
    /// 延迟排队的写法能兼顾两头——连续打字只在最后一次停手时写一次库，
    /// 不会像每敲一个字存一次那样把一行设置变成几十行垃圾。
    /// </summary>
    private CancellationTokenSource? _personaSaveCts;

    partial void OnAiPersonaChanged(string value)
    {
        OnPropertyChanged(nameof(PersonaCountText));
        QueuePersonaSave();
    }

    private void QueuePersonaSave()
    {
        _personaSaveCts?.Cancel();
        _personaSaveCts?.Dispose();

        var cts = new CancellationTokenSource();
        _personaSaveCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200, cts.Token);
                await SavePolicyAsync(PolicyKeys.AiPersona, AiTone.NormalizePersona(AiPersona));
            }
            catch (OperationCanceledException)
            {
                // 又接着打了：这一次取消，新的那次会负责存。
            }
        });
    }

    /// <summary>
    /// 存这段人设。失焦时也会走一次（<see cref="QueuePersonaSave"/> 负责打字中途的自动存）。
    ///
    /// 【为什么不丢那个自动存的时机】
    /// 两边都存同一个地方、同一个值，重复写一次的成本远小于"他以为存了其实没存"。
    /// </summary>
    [RelayCommand]
    private async Task SavePersonaAsync()
    {
        // 已经有自动存在排队了，先把它撤掉，免得紧接着再写一遍同样的内容。
        _personaSaveCts?.Cancel();
        await SavePolicyAsync(PolicyKeys.AiPersona, AiTone.NormalizePersona(AiPersona));
    }

    // ==================== 读库 / 存库 ====================

    /// <summary>插值一次就够：这一页只在打开时读一次库。</summary>
    private bool _loaded;

    /// <summary>
    /// 进页面时把所有设置读一次。
    ///
    /// 【为什么每次进来都重读，而不是只第一次】
    /// 密钥可能在别处改过（比如别人在这台机器上填过），
    /// 而这一页是 Transient，每次进来都是新的实例——重读一次的成本比"显示旧值"小得多。
    /// </summary>
    [RelayCommand]
    private async Task LoadAsync()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        try
        {
            var closeToTray = await _policy.GetBoolAsync(PolicyKeys.CloseToTray, true);
            var persona = await _policy.GetRawAsync(PolicyKeys.AiPersona);

            SelectThemeOnly(_theme.Mode);
            AiPersona = AiTone.NormalizePersona(persona);
            OnPropertyChanged(nameof(PersonaCountText));
            HasCustomAiAvatar = _avatars.Ai.HasCustom;
            HasCustomMyAvatar = _avatars.Me.HasCustom;

            // 刚读出来就被排了一次自动存，那是把已经存好的东西再写一遍。撤掉。
            _personaSaveCts?.Cancel();
            LoadCloseToTray(closeToTray);

            // 密钥属于"连接设置"，不进 policy_settings：那张表在数据库里，
            // 而数据库是要能被拷给别人看数据的——密钥绝不能搭这趟车。
            AiKeyInput = _ai.ApiKey;
            AiBaseUrlInput = _ai.BaseUrl;
            AiModelInput = _ai.Model;
            ReasoningKeyInput = _ai.ReasoningApiKey;
            ReasoningBaseUrlInput = _ai.ReasoningBaseUrl;
            ReasoningModelInput = _ai.ReasoningModel;
            CloudUrlInput = Preferences.Default.Get(CloudSyncService.KeyCloudUrl, string.Empty);
            CloudTokenInput = Preferences.Default.Get(CloudSyncService.KeyCloudToken, string.Empty);
            CloudSyncStatusText = _cloudSync?.IsCloudConfigured == true
                ? $"已配置云端同步（{CloudUrlInput}），可点「保存并立即同步」。"
                : "当前为纯本地单机模式（填写云端地址与令牌后可跨端增量同步）。";
            if (_cloudSync?.IsCloudConfigured == true)
            {
                AccountStatusText = $"已连接云端（{CloudUrlInput}）";
                _ = RefreshCloudDevicesAsync();
            }

            var savedDailyLimit = await _policy.GetIntAsync(PolicyKeys.WakeupDailyLimit, 30);
            WakeupDailyLimitInput = savedDailyLimit.ToString();
            AiStatusOk = _ai.HasKey;
            AiStatusText = _ai.HasKey
                ? $"已保存（{AiSettings.Mask(_ai.ApiKey)}）。"
                : "还没填密钥，AI 现在没法回答。";

            LoadAutoStart();
            await RefreshWorkRoutineAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("读取设置", ex);
        }
    }

    // 【2026-12-05 删掉 BackCommand】设置页是侧边栏的常驻入口，
    // 左边点一下就能来回；左上角再放一个「< 返回」是同一个动作的第二遍。
    private async Task SavePolicyAsync(string key, string value, string? reason = null)
    {
        try
        {
            // Source 写 User：需求 2.7 定了用户手动改过的参数 AI 不得再自动覆盖。
            await _policy.SetAsync(key, value, PolicySource.User, reason);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("保存设置", ex);
        }
    }

    private static async Task ShowMessageAsync(string title, string message)
    {
        var page = Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;
        if (page is not null)
        {
            await page.DisplayAlertAsync(title, message, "好");
        }
    }
}
