using System.Globalization;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.Core.Common;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Memory;

/// <summary>
/// 每天第一次打开时，让后端整理一次昨天的对话（记忆蒸馏）——一天只跑一次。
///
/// 【为什么要有它（2026-12-23 记忆轮）】
/// 以前蒸馏只在「想立刻看到效果」时手动点；而记忆要像人一样平时自己补漏，
/// 最自然的时机就是「每天第一次打开」：把昨天聊到、但当时没记下的事捡回来。
/// 设计稿定的是「每天一次（日界后 / 首次打开时 / 后台）」，这里取首次打开。
///
/// 【为什么「成功才记今天」】
/// 记的是 PolicyKeys.AiMemoryLastDistillDay。只有后端真的收下这次请求（2xx）才写；
/// 连不上 / 非 2xx 就不写，下次打开还会再试——否则一天里第一次失败就整天不整理了。
/// 写进去之后，当天再开 App 只读这一行就返回，不会反复花模型调用。
///
/// 【为什么先 BackendGuard.EnsureAsync()】
/// App 刚起来时后端可能还没被拉起来（启动预热是并行跑的）。直接 POST 会连不上、
/// 白白把这次机会耗掉。EnsureAsync 和预热共用同一道闸，会等后端真的能响应；
/// 它最多等二十来秒，整段都在后台线程上，不挡界面。
///
/// 【为什么失败完全静默】
/// 这是后台的补漏：没成最多是今天少整理一次，下次打开再来。弹窗、状态条都不该为它出现。
/// 只有意料之外的异常才记进崩溃日志，平时连日志都不写。
/// </summary>
public sealed class DailyMemoryService
{
    private readonly PolicyRepository _policy;
    private readonly ApiClient _api;
    private readonly BackendGuard _guard;
    private readonly DayClock _clock;

    /// <summary>0 = 本次进程还没试过；1 = 已经触发过（不管成没成，一个进程只试一次）。</summary>
    private int _started;

    public DailyMemoryService(PolicyRepository policy, ApiClient api, BackendGuard guard, DayClock clock)
    {
        _policy = policy;
        _api = api;
        _guard = guard;
        _clock = clock;
    }

    /// <summary>
    /// 每天第一次打开时调一次；重复调用（或当天已经成功整理过）直接返回。
    ///
    /// 真正的活儿扔到线程池上（<see cref="Task.Run(Func{Task})"/>）：调用方在 Shell 构造里，
    /// 不能让它等一次网络往返；返回的 Task 只是方便测试 / 需要时可观察，界面侧一律不 await。
    /// </summary>
    public Task TryDistillOnFirstOpenAsync()
    {
        // 一个进程只触发一次：Shell 只建一次；就算哪天被多处调用，也不会重复 POST。
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            // 「今天」必须和日程 / 日结 / 后端蒸馏用同一个日界（凌晨 5 点算新一天那种）。
            var today = _clock.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var last = await _policy.GetRawAsync(PolicyKeys.AiMemoryLastDistillDay);
            if (string.Equals(last?.Trim(), today, StringComparison.Ordinal))
            {
                return;
            }

            // 后端没起来就自己拉起来（和启动预热共用一道闸）；一直起不来就放弃，今天不写。
            var health = await _guard.EnsureAsync();
            if (!health.Ok)
            {
                return;
            }

            // days = 1：只整理昨天（后端按自己的日界算「昨天」），不一次翻一周。
            if (!await _api.DistillMemoriesAsync(1))
            {
                return;
            }

            // 2xx 才算成功：写「今天已整理」。写失败（极少见）就算了，下次打开再整理一次也无害。
            await _policy.SetAsync(
                PolicyKeys.AiMemoryLastDistillDay,
                today,
                PolicySource.System,
                "每天第一次打开自动整理记忆（只记成功的那天）");
        }
        catch (Exception ex)
        {
            // 离线 / 后端未起 / 数据库忙：都静默——不弹窗、不挡界面；只给排查留一条痕迹。
            CrashLogger.Write("每日记忆整理失败", ex);
        }
    }
}
