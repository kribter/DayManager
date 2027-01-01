using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Proactive;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Proactive;
using DayManager.Data;
using DayManager.Data.Common;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Phase 1 · WP2（「约定」与 WakeupPipeline 主动触发引擎）验收测试。
/// </summary>
internal static class Phase1WP2
{
    public static void Run(Action<string, bool, string?> check)
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-wp2-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext())
            {
                db.Database.Migrate();
            }

            var promiseRepo = new PromiseRepository(factory);
            var policyRepo = new PolicyRepository(factory);
            var chatRepo = new ChatRepository(factory);
            var logRepo = new ActionLogRepository(factory);
            var now = new DateTimeOffset(2027, 1, 1, 14, 0, 0, TimeSpan.FromHours(8));

            var pipeline = new WakeupPipeline(
                promiseRepo,
                policyRepo,
                chatRepo,
                logRepo,
                null!,
                Array.Empty<IWakeupPrecheckHook>(),
                NullLogger<WakeupPipeline>.Instance);

            // 1. 强时效提醒在勿扰开启 + 模拟模型超时 >30s（测试用 50ms 模拟超时）时，走本地模板 100% 准时弹出
            policyRepo.SetAsync(PolicyKeys.DndUntil, now.AddHours(2).ToUniversalTime().ToString("O"), PolicySource.User, "开启勿扰").GetAwaiter().GetResult();

            var strongCandidate = new WakeupCandidate(
                "strong:interview",
                WakeupTriggerSource.ScheduledScan,
                PromiseUrgency.Strong,
                "14:00 实习面试",
                "腾讯会议号 123456",
                now);

            var strongRes = pipeline.ProcessBatchAsync(
                new[] { strongCandidate },
                now,
                customModelInvoker: async (_, ct) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return "{\"decision\":\"say\",\"message\":\"late\"}";
                },
                strongTimeoutOverride: TimeSpan.FromMilliseconds(50)).GetAwaiter().GetResult();

            check("WP2 强时效提醒在勿扰开启且模型超时时走本地模板 100% 准时弹出",
                strongRes.Decision == "say"
                && strongRes.UsedFallbackTemplate
                && !strongRes.QueuedForDnd
                && strongRes.Message.Contains("14:00 实习面试"),
                $"res={strongRes}");

            // 2. 勿扰期间拦截弱时效消息入队；勿扰到期瞬间合并补发 1 条
            var weak1 = new WakeupCandidate("weak:hw1", WakeupTriggerSource.ScheduledScan, PromiseUrgency.Weak, "计网新作业", "周五截止", now.AddSeconds(1));
            var weak2 = new WakeupCandidate("weak:hw2", WakeupTriggerSource.ScheduledScan, PromiseUrgency.Weak, "英语打卡提醒", "今天未完成", now.AddSeconds(2));

            var dndWeakRes = pipeline.ProcessBatchAsync(new[] { weak1, weak2 }, now).GetAwaiter().GetResult();
            check("WP2 勿扰期间拦截弱时效消息并入队暂存",
                dndWeakRes.Decision == "silent" && dndWeakRes.QueuedForDnd,
                $"res={dndWeakRes}");

            var catchup = pipeline.FlushDndQueueIfAnyAsync(now.AddHours(3)).GetAwaiter().GetResult();
            check("WP2 勿扰到期瞬间合并补发 1 条并清空队列",
                catchup is not null
                && catchup.Decision == "say"
                && catchup.Message.Contains("计网新作业")
                && catchup.Message.Contains("英语打卡提醒"),
                $"catchup={catchup}");

            var catchupAgain = pipeline.FlushDndQueueIfAnyAsync(now.AddHours(3).AddMinutes(1)).GetAwaiter().GetResult();
            check("WP2 勿扰队列补发后不再重复发送", catchupAgain is null, null);

            // 3. 处于工作软件前台时，主动招呼抽签 100% 沉默；非工作软件且命中真实由头才允许开口
            var workGreeting = WakeupRules.EvaluateGreeting(new GreetingContext(
                now, new TimeOnly(8, 0), new TimeOnly(23, 0),
                ForegroundAppId: "devenv",
                ForegroundAppRule: AppKind.Work,
                AlreadyFiredToday: false,
                ConsecutiveIgnored: 0,
                DaysSinceLastGreeting: 5,
                JustFinishedFocusMinutes: 120,
                AwayDays: 0,
                StayedUpLateWithFreeBlock: false,
                HasRecentCareTopic: true));
            check("WP2 处于工作软件前台时主动招呼 100% 沉默",
                !workGreeting.ShouldSpeak && workGreeting.SkipReason == "in_work_app",
                $"got {workGreeting}");

            var idleGreeting = WakeupRules.EvaluateGreeting(new GreetingContext(
                now, new TimeOnly(8, 0), new TimeOnly(23, 0),
                ForegroundAppId: "explorer",
                ForegroundAppRule: AppKind.Neutral,
                AlreadyFiredToday: false,
                ConsecutiveIgnored: 0,
                DaysSinceLastGreeting: 5,
                JustFinishedFocusMinutes: 95,
                AwayDays: 0,
                StayedUpLateWithFreeBlock: false,
                HasRecentCareTopic: false));
            check("WP2 非工作软件且刚结束 ≥90m 专注时允许冒泡",
                idleGreeting.ShouldSpeak && idleGreeting.ReasonTag == "focus_finished_90m",
                $"got {idleGreeting}");

            var noReasonGreeting = WakeupRules.EvaluateGreeting(new GreetingContext(
                now, new TimeOnly(8, 0), new TimeOnly(23, 0),
                ForegroundAppId: "explorer",
                ForegroundAppRule: AppKind.Neutral,
                AlreadyFiredToday: false,
                ConsecutiveIgnored: 0,
                DaysSinceLastGreeting: 5,
                JustFinishedFocusMinutes: 0,
                AwayDays: 0,
                StayedUpLateWithFreeBlock: false,
                HasRecentCareTopic: false));
            check("WP2 无真实由头时主动招呼保持沉默",
                !noReasonGreeting.ShouldSpeak && noReasonGreeting.SkipReason == "no_real_reason",
                $"got {noReasonGreeting}");

            // 4. 周期性约定连续 3 次未回应 / 连续 3 次报错自动切入已静默
            var pIgnore = promiseRepo.AddStructuredPromiseAsync(
                "每天早上查作业", "每天 08:30", "列出新作业", "不直接排期",
                PromiseUrgency.Weak, now.AddDays(1), isRecurring: true, scheduleExpr: "daily:08:30").GetAwaiter().GetResult();

            var s1 = promiseRepo.RecordIgnoredAsync(pIgnore.Id).GetAwaiter().GetResult();
            var s2 = promiseRepo.RecordIgnoredAsync(pIgnore.Id).GetAwaiter().GetResult();
            var s3 = promiseRepo.RecordIgnoredAsync(pIgnore.Id).GetAwaiter().GetResult();
            var pIgnoreAfter = promiseRepo.GetByIdAsync(pIgnore.Id).GetAwaiter().GetResult();
            check("WP2 周期性约定连续 3 次未回应自动切入已静默",
                !s1 && !s2 && s3 && pIgnoreAfter is not null && pIgnoreAfter.IsSilenced, null);

            var pErr = promiseRepo.AddStructuredPromiseAsync(
                "同步邮件", "每天 09:00", "查未读", "登录过期停下问",
                PromiseUrgency.Weak, now.AddDays(1), isRecurring: true).GetAwaiter().GetResult();
            var e1 = promiseRepo.RecordErrorAsync(pErr.Id).GetAwaiter().GetResult();
            var e2 = promiseRepo.RecordErrorAsync(pErr.Id).GetAwaiter().GetResult();
            var e3 = promiseRepo.RecordErrorAsync(pErr.Id).GetAwaiter().GetResult();
            var pErrAfter = promiseRepo.GetByIdAsync(pErr.Id).GetAwaiter().GetResult();
            check("WP2 周期性约定连续 3 次报错自动切入已静默",
                !e1 && !e2 && e3 && pErrAfter is not null && pErrAfter.IsSilenced, null);

            // 5. 单日后台主动调模型超 30 次自动熔断，弱时效拦截，强提醒仍走本地模板兜底
            var todayKey = PolicyKeys.WakeupDailyCountPrefix + now.LocalDateTime.ToString("yyyy-MM-dd");
            policyRepo.SetAsync(PolicyKeys.DndUntil, string.Empty, PolicySource.User, "关闭勿扰").GetAwaiter().GetResult();
            policyRepo.SetAsync(todayKey, "30", PolicySource.System, "模拟达到每日熔断上限 30").GetAwaiter().GetResult();

            var weakTripped = pipeline.ProcessBatchAsync(
                new[] { new WakeupCandidate("weak:over", WakeupTriggerSource.GreetingDraw, PromiseUrgency.Weak, "随便聊聊", "", now) },
                now).GetAwaiter().GetResult();
            check("WP2 每日主动调用达 30 次上限后弱时效自动熔断并轻提示",
                weakTripped.CircuitTripped && weakTripped.Decision == "silent" && weakTripped.Message.Contains("熔断"),
                $"res={weakTripped}");

            var strongUnderTrip = pipeline.ProcessBatchAsync(
                new[] { new WakeupCandidate("strong:over", WakeupTriggerSource.ScheduledScan, PromiseUrgency.Strong, "吃药提醒", "饭后", now) },
                now).GetAwaiter().GetResult();
            check("WP2 熔断期间强提醒仍通过本地模板兜底准时弹出",
                strongUnderTrip.CircuitTripped && strongUnderTrip.Decision == "say" && strongUnderTrip.UsedFallbackTemplate && strongUnderTrip.Message.Contains("吃药提醒"),
                $"res={strongUnderTrip}");

            // 6. 总暂停开关拦截全部（含强提醒）
            policyRepo.SetAsync(PolicyKeys.PromisesPausedAll, "true", PolicySource.User, "开启总暂停").GetAwaiter().GetResult();
            var pausedStrong = pipeline.ProcessBatchAsync(
                new[] { new WakeupCandidate("strong:paused", WakeupTriggerSource.ScheduledScan, PromiseUrgency.Strong, "被暂停的强提醒", "", now) },
                now).GetAwaiter().GetResult();
            check("WP2 约定总暂停开关可拦截全部（含强提醒）",
                pausedStrong.Decision == "silent", null);
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }
    }
}
