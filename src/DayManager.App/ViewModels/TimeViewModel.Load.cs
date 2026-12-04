using System.Collections.ObjectModel;

namespace DayManager.App.ViewModels;

/// <summary>
/// TimeViewModel 的一部分（刷新与时间账列表）。
///
/// 【2026-12-04 为什么文件变短了】
/// 这个文件原来还装着画像 / 趋势 / 记忆 / 成就 / 规矩的装载。
/// 那些东西只显示在「我」页，跟着 `MeViewModel` 搬走了；
/// 时间页每次自动刷新都顺手重算一遍画像（要读一千多条屏幕会话），纯属白干。
/// 现在这里只留时间页自己要用的：一次刷新、一份应用列表。
/// </summary>
public partial class TimeViewModel
{
    /// <summary>
    /// 刷新一次。`quiet` 表示"后台自动刷的"，出错也不弹框——
    /// 每 20 秒弹一个错误框，比数字暂时停留在旧值烦人得多。
    /// </summary>
    private async Task RefreshAsync(bool quiet)
    {
        // 已经有刷新在跑就直接跳过：这次错过没关系，20 秒后还有一轮。
        if (!await _refreshGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            await LoadCoreAsync(quiet);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>这段时间用过的应用（进程名 + 显示名，按用时降序）。</summary>
    public ObservableCollection<AppUsageRow> Apps { get; } = new();
}
