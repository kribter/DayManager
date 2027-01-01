using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.App.Infrastructure;
using DayManager.Data.Infrastructure;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Settings;

/// <summary>
/// SettingsViewModel 的一部分（数据：备份与导出）。
///
/// 【为什么单独开一节，而不是塞进"后台与开机"】
/// 那一节讲的是"程序怎么运行"，这一节讲的是"我的数据在哪儿"。
/// 这两件事混在一起时，用户找不到"我怎么把数据拿出来"——
/// 而这恰恰是他换电脑、想自己算一算的时候第一个要问的问题。
/// </summary>
public partial class SettingsViewModel
{
    private readonly DataExportService? _export;
    private readonly DatabaseBackupService? _backup;

    /// <summary>这一节的状态文字：上次导出/备份到哪儿了。</summary>
    /// <remarks>
    /// 【为什么需要一个文字位置】
    /// 备份是每天自动做的、导出是一次性动作，两件事都没有任何可见的产物留在界面上。
    /// 不给一个回话的地方，用户点完按钮只能靠"到底存到哪儿了"去猜——
    /// 而这个功能的价值就在于"我知道我的数据有第二份"。
    /// </remarks>
    [ObservableProperty]
    public partial string DataText { get; set; } =
        "每天自动备份（留 7 份）；导出 CSV，可直接用 Excel 打开。";

    /// <summary>这台机器上有没有可用的数据读写能力（没有时这一节整个不显示）。</summary>
    public bool HasDataTools => _export is not null || _backup is not null;

    /// <summary>WP6：当前账号状态展示（单机默认免登录 / 云端登录态）。</summary>
    [ObservableProperty]
    public partial string AccountStatusText { get; set; } = "本地默认账号（单机免登录）";

    /// <summary>WP2/WP6：后台主动调模型每日熔断上限输入（默认 30 次/天，不含手动聊天）。</summary>
    [ObservableProperty]
    public partial string WakeupDailyLimitInput { get; set; } = "30";

    [ObservableProperty]
    public partial string WakeupLimitStatusText { get; set; } = string.Empty;

    [RelayCommand]
    private async Task SaveWakeupDailyLimitAsync()
    {
        if (!int.TryParse(WakeupDailyLimitInput?.Trim(), out var limit) || limit < 1 || limit > 500)
        {
            WakeupLimitStatusText = "请输入 1–500 之间的整数。";
            return;
        }

        await _policy.SetAsync(
            PolicyKeys.WakeupDailyLimit,
            limit.ToString(),
            DayManager.Core.Enums.PolicySource.User,
            "设置页调整后台主动每日熔断上限");
        WakeupLimitStatusText = $"已保存：每日最多后台主动调模型 {limit} 次。";
    }

    /// <summary>导出全部数据为 CSV。</summary>
    [RelayCommand]
    private async Task ExportDataAsync()
    {
        if (_export is null)
        {
            return;
        }

        try
        {
            DataText = "正在导出……";

            var result = await _export.ExportAsync(DateTimeOffset.Now);

            DataText = $"已导出 {result.Rows} 行、{result.Files} 个文件到：{result.Directory}";
        }
        catch (Exception ex)
        {
            // 导出失败的最常见原因是目录被占用/没有写权限。
            // 必须把原因说出来，否则用户看到的就是"点了没反应"。
            CrashLogger.Write("导出数据", ex);
            DataText = $"导出失败：{ex.Message}";
        }
    }

    /// <summary>立刻备份一份（不受"一天一份"限制）。</summary>
    [RelayCommand]
    private void BackupNow()
    {
        if (_backup is null)
        {
            return;
        }

        try
        {
            var target = Path.Combine(
                _backup.BackupDirectory,
                $"手动备份-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.db");

            _backup.BackupNow(target);

            DataText = $"已备份到：{target}";
        }
        catch (Exception ex)
        {
            CrashLogger.Write("手动备份", ex);
            DataText = $"备份失败：{ex.Message}";
        }
    }
}
