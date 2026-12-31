using DayManager.Core.Common;

namespace DayManager.App.Modules.Time;

/// <summary>
/// 屏幕使用采集器的开关。Windows 和将来的 Android 各一个实现。
///
/// 【为什么现在就要这层接口——手机端就在路上】
/// 现在这份采集只有 Windows 一份实现（user32.dll + 音频电平判"人在"）。
/// Android 要用 UsageStatsManager，是完全不同的代码，但**生命周期是一样的**：
/// 随程序启动、随程序退出礼貌收尾、退出路径上不留定时器。
/// 上层（App 启动、关窗收尾）只该知道"开始/停止"，不该知道具体哪个平台。
///
/// 【为什么不把 ICurrentUsageSource 合进来】
/// 那个接口回答的是"他此刻在用什么"，是给干预引擎读的；
/// 这个接口回答的是"采集开没开"。一个读、一个控，混在一起会让
/// 干预服务被迫依赖一堆它用不上的启停方法。
/// </summary>
public interface IUsageTracker
{
    /// <summary>开始采集（幂等）。</summary>
    Task<int> StartAsync(CancellationToken ct = default);

    /// <summary>停止采集并收尾：让最后一段有个干净的结束时间。</summary>
    Task StopAsync();
}
