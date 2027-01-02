using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Proactive;
using DayManager.App.Modules.Profile;
using DayManager.App.Modules.Schedule;
using DayManager.App.Modules.Sync;
using DayManager.App.Modules.Time;
using DayManager.App.Modules.Timer;
using DayManager.Core.Common;
using DayManager.Data.Infrastructure;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using DayManager.Data.Modules.Time;

#if WINDOWS
using DayManager.App.Platforms.Windows;
#endif

namespace DayManager.App;

public static partial class MauiProgram
{
#if WINDOWS
	/// <summary>
	/// 开始采集使用时长。
	///
	/// 【为什么不在界面上放一个"开始记录"的开关】
	/// 人要记录自己的时间，还得先想起来去点一下开始——那这份数据永远缺最该记的那几天。
	/// 采集随程序启动，不需要用户做任何动作。
	///
	/// 【为什么扔到后台线程】
	/// 第一次采样会读库、读进程信息，放在启动路径上会让窗口晚出来半秒。
	/// 采集本来就是个记录员，不该挡在用户和界面之间。
	/// </summary>
	private static void StartUsageTracking(IServiceProvider services)
	{
		var tracker = services.GetRequiredService<IUsageTracker>();

		_ = Task.Run(async () =>
		{
			try
			{
				await tracker.StartAsync();
			}
			catch (Exception ex)
			{
				// 采集挂了不该让程序起不来：用户的日程才是主角。
				// 但要留下痕迹，否则"时间页一直是空的"会被当成界面 bug 查半天。
				CrashLogger.Write("使用时长采集启动失败", ex);
			}
		});
	}

	/// <summary>
	/// 启动时就把后端确保在跑。
	///
	/// 【为什么要加这一段】
	/// 原先后端只在"打开对话页/拆解页"时才被拉起来，因为那是唯一用到它的地方。
	/// 加上后台常驻之后这条就不成立了：开机自启是 <c>--background</c> 启动的，
	/// 窗口从头到尾不露面，也就没有任何机会打开那两个页面——
	/// 结果是"电脑开了一整天，AI 一次都没连上"。
	/// 马上要做的 AI 主动提醒，恰恰是要在没人碰界面的时刻说话的，缺了后端就只能干等着。
	///
	/// 【为什么放在 client 启动路径里，而不是写成开机自启】
	/// 还是那个原则：由客户端负责把它拉起来，不要让它永远常驻。
	/// 区别只在于把"要的时候"从"打开对话页"提前到"客户端一启动"。
	///
	/// 【为什么扔到后台线程】
	/// 它内部最多要等 20 秒。放在启动路径上就是"开个程序要等半天"，
	/// 而这期间界面上并不缺它（日程、时间页、干预全是本地的）。
	/// 与此同时窗口照常出来，用户在对话页发出的第一个请求
	/// 会自己再走一遍 BackendGuard —— 那时后端多半已经好了。
	///
	/// 【为什么失败了只写日志】
	/// 后端挂了不该让客户端起不来，用户的日程才是主角。
	/// 对话页那边的 EnsureAsync 还会再给一次机会，也会把"连不上"显示出来。
	/// </summary>
	private static void WarmUpBackend(IServiceProvider services)
	{
		_ = Task.Run(async () =>
		{
			try
			{
				await services.GetRequiredService<BackendGuard>().EnsureAsync();
			}
			catch (Exception ex)
			{
				CrashLogger.Write("后端预热失败", ex);
			}
		});
	}

	/// <summary>
	/// 启动干预引擎。
	///
	/// 【为什么在这里同步调用，而不是像采集那样扔到后台线程】
	/// 它启动时要做两件必须在 UI 线程上的事：注册通知通道（COM 注册），
	/// 以及把"现在在干嘛"这句话交给界面绑定。
	/// 这两件事加起来是几十毫秒，放在启动路径上用户察觉不到；
	/// 而扔到后台线程反而要处理"界面已经准备好、引擎还没注册好"的竞态。
	///
	/// 轮询本身还是走定时器、在后台跑，不会占住启动。
	/// </summary>
	private static void StartCompanionBackground(IServiceProvider services)
	{
		try
		{
			services.GetRequiredService<CompanionBackgroundService>().Start();
		}
		catch (Exception ex)
		{
			CrashLogger.Write("生活搭子后台闭环启动失败", ex);
		}
	}

	private static void StartCloudSync(IServiceProvider services)
	{
		try
		{
			services.GetRequiredService<CloudSyncService>().StartBackgroundLoop();
		}
		catch (Exception ex)
		{
			CrashLogger.Write("云端自动增量同步启动失败", ex);
		}
	}

	private static void StartIntervention(IServiceProvider services)
	{
		try
		{
			services.GetRequiredService<InterventionService>().Start();
		}
		catch (Exception ex)
		{
			// 提醒坏了不该影响日程本身，但原因必须留下：
			// 用户看到的是"一条提醒都没有"，排查第一句就是"它启动了吗"。
			CrashLogger.Write("干预引擎启动失败", ex);
		}
	}

	/// <summary>
	/// 开始"AI 主动开口"的定时检查。
	///
	/// 【为什么和干预引擎分开启动，而不是塞进它里面】
	/// 两者唯一的共同点是"都定时跑"。除此之外完全不同：
	/// 干预引擎是纯本地判断、永远出声条件明确；
	/// 这个要连后端、要等模型几十秒、还可能因为 AI 没配好整个不可用。
	/// 混在一起，任何一边的失败都会把另一边也拖垮。
	/// </summary>
	private static void StartProactive(IServiceProvider services)
	{
		try
		{
			services.GetRequiredService<ProactiveNudgeService>().Start();
		}
		catch (Exception ex)
		{
			// 它不说就不说，日程照样能用。但原因要留下，
			// 否则用户看到的是"AI 从来不主动找我"，而根本不知道该去哪儿查。
			CrashLogger.Write("AI 主动开口启动失败", ex);
		}
	}

	/// <summary>
	/// 开始忘停保护的定时检查。
	///
	/// 【为什么它必须在这里起来，而不是等某个页面打开】
	/// 忘停的典型现场就是"人已经离开电脑"——那时候没有任何页面会被打开。
	/// 只在页面上检查，等于这个功能只在最不需要它的时候工作。
	/// </summary>
	/// <summary>到点没动的定时检查（2026-12-14）。一分钟看一次；一天只弹一次通知。</summary>
	private static void StartMissedStart(IServiceProvider services)
	{
		try
		{
			services.GetRequiredService<MissedStartService>().Start();
		}
		catch (Exception ex)
		{
			// 这个功能坏了最多是"过点没提醒"，日程本身照常用；原因要留下。
			CrashLogger.Write("到点没动启动失败", ex);
		}
	}

	/// <summary>起身提醒的定时检查（开关关着时它什么都不做）。</summary>
	private static void StartStandup(IServiceProvider services)
	{
		try
		{
			services.GetRequiredService<StandupReminderService>().Start();
		}
		catch (Exception ex)
		{
			CrashLogger.Write("起身提醒启动失败", ex);
		}
	}

	private static void StartRunawayGuard(IServiceProvider services)
	{
		try
		{
			services.GetRequiredService<RunawayTimerGuard>().Start();
		}
		catch (Exception ex)
		{
			// 它没起来最坏的结果是"继续像以前一样记多"，日程本身不受影响。
			// 但原因必须留：这个功能的失效方式是安静的。
			CrashLogger.Write("忘停保护启动失败", ex);
		}
	}

	/// <summary>
	/// 启动到点提醒（2026-12-19）：只保留「有时间的条目、日程前 10 分钟」这一支。
	/// 同一条通知的「开始 / 推后 10 分钟 / 点正文」由 BeforeReminderService 自己处理。
	/// </summary>
	private static void StartBeforeReminder(IServiceProvider services)
	{
		try
		{
			services.GetRequiredService<BeforeReminderService>().Start();
		}
		catch (Exception ex)
		{
			// 提醒没起来只影响通知，日程本身照常用；但原因必须留下。
			CrashLogger.Write("到点提醒启动失败", ex);
		}
	}
#endif

	/// <summary>
	/// 启动时补算还没结算过的那些天。
	///
	/// 【为什么放在启动路径上，而不是做成定时任务】
	/// 定时任务要求程序一直开着，而它经常被关掉。
	/// 启动时补算天然就是"每天至少一次"，而且只在缺的时候才动。
	///
	/// 【为什么扔后台线程且不抛错】
	/// 日结要扫库，放在启动路径上会让窗口晚出来。
	/// 它失败了最多是趋势缺一天，不该挡着程序起来。
	/// </summary>
	private static void StartDailyRollup(IServiceProvider services)
	{
		_ = Task.Run(async () =>
		{
			try
			{
				await services.GetRequiredService<DailyRollupService>().RollupMissingAsync();
			}
			catch (Exception ex)
			{
				CrashLogger.Write("日结失败", ex);
			}
		});
	}

	/// <summary>
	/// 启动时做一次容量校准（容量校准一周最多一次，不需要定时器）。
	///
	/// 【为什么扔后台线程且不抛错】
	/// 要读最近 14 天完成记录，放启动路径上会拖慢窗口；失败了最多是本周容量没校准，
	/// 不该挡着程序起来。
	/// </summary>
	private static void StartCapacityCalibration(IServiceProvider services)
	{
		_ = Task.Run(async () =>
		{
			try
			{
				// 结论不写崩溃日志（那不是失败）；真出异常在下面记。
				_ = await services.GetRequiredService<CapacityCalibrationService>().RunIfDueAsync();
			}
			catch (Exception ex)
			{
				CrashLogger.Write("容量校准失败", ex);
			}
		});
	}

	/// <summary>
	/// 启动时收拾上一次会话留下的"还在走"的计时。
	///
	/// 【为什么正常退出已经结算了，还要这一层】
	/// 崩溃、任务管理器结束进程、断电——这些都走不到窗口的 Destroying，
	/// RunningSince 就留在上次的某个时刻。不收拾的话，那条记录会带着
	/// 关机那一整夜的时间出现在界面上（"已进行 600 分钟"）。
	///
	/// 【结算到什么时候】
	/// 他最后一次真的在电脑前的时刻（采集数据里最后一条 EndAt），而不是"现在"。
	/// 昨晚 23:00 关机、今早 9:00 打开 → 结算到 23:00。
	/// </summary>
	private static void SettleStaleTimers(IServiceProvider services)
	{
		var items = services.GetService<DayManager.Data.Modules.Schedule.ItemRepository>();
		var usage = services.GetService<DayManager.Data.Modules.Time.UsageRepository>();

		if (items is null)
		{
			return;
		}

		// 本次进程启动的时刻要在这里取（不能等到后台任务里取：
		// 那时已经过去几百毫秒，用它当"上一次会话"的分界会差一点点）。
		var processStart = DateTimeOffset.Now;

		_ = Task.Run(async () =>
		{
			try
			{
				var lastActivity = usage is null ? null : await usage.GetLastActivityAtAsync();

				var settled = await items.SettleStaleRunningAsync(processStart, lastActivity);

				if (settled > 0)
				{
					CrashLogger.Write(
						"启动清理遗留计时",
						new InvalidOperationException(
							$"收拾了 {settled} 条上次没正常结束的计时，结算到 {lastActivity:MM-dd HH:mm} 之前的最后活动时刻"));
				}
			}
			catch (Exception ex)
			{
				// 收拾不成最坏的结果是那条记录带着关机时间显示一晚。
				// 不影响程序启动，但原因要留：这个功能的失效是安静的。
				CrashLogger.Write("启动清理遗留计时失败", ex);
			}

			// 【F3】启动兜底清扫：在正常/崩溃遗留结算之后，再把任何孤儿计时收干净。
			// 它不看时间窗，专收两类残留：已删却还带 RunningSince 的任务、没有归属/归属已删/
			// 归属已停却还开着的计时段（存量库、备份恢复、强杀、或漏掉的写路径都可能留下）。
			// 幂等：没有残留时一行不改、不写日志；失败只记日志，不影响启动。
			// 单独 try/catch：它失败不能连带把上面"启动清理遗留计时失败"的日志口径带偏，
			// 而且即便上面的结算抛了异常，这一层仍然要跑。
			try
			{
				var swept = await items.SweepOrphanTimersAsync(DateTimeOffset.Now);

				if (swept > 0)
				{
					CrashLogger.Write(
						"启动清扫孤儿计时",
						new InvalidOperationException(
							$"清扫了 {swept} 处孤儿计时残留（已删任务残留的 RunningSince / 未正常收尾的计时段）"));
				}
			}
			catch (Exception ex)
			{
				// 清扫失败最坏的结果是孤儿计时多留一会儿（下一次启动还会再扫）；
				// 不影响程序启动，但原因要留：这个功能的失效是安静的。
				CrashLogger.Write("启动清扫孤儿计时失败", ex);
			}
		});
	}

	/// <summary>
	/// 一次性关掉旧的自由承诺账（2026-12-03 换形态为「委托」）。
	///
	/// 【为什么不用迁移做】这是数据清洗、不是结构变更；而且它必须能重复执行
	/// （第二次跑影响 0 行），还要能把自己做了几件事写进日志。
	/// 旧数据**保留行**、只标 Cancelled：不删是因为它们真实发生过，
	/// 删了就再没有"当时它答应过我什么"的痕迹。
	/// </summary>
	private static void CloseLegacyDelegations(IServiceProvider services)
	{
		var repo = services.GetService<DayManager.Data.Modules.Proactive.PromiseRepository>();
		if (repo is null)
		{
			return;
		}

		_ = Task.Run(async () =>
		{
			try
			{
				var closed = await repo.CloseLegacyAsync();

				if (closed > 0)
				{
					CrashLogger.Write(
						"关闭旧承诺账",
						new InvalidOperationException($"把 {closed} 条旧承诺标成 Cancelled（不再出现在界面上）"));
				}
			}
			catch (Exception ex)
			{
				// 失败最坏的结果是旧承诺还会出现在委托列表里——很扎眼，但不影响别的功能。
				CrashLogger.Write("关闭旧承诺账失败", ex);
			}
		});
	}

	/// <summary>
	/// 启动时顺手备份一次（一天只做一次）。
	///
	/// 【为什么放在启动路径上，而不是定时器里】
	/// 备份要在"库刚打开、还干净"的时候做，启动这一刻正好；
	/// 而挂一个"每天 0 点备份"的定时任务，只在程序正好跨过 0 点时有效——
	/// 大多数日子它在跑，恰好没跑的那天就是出事的那天。
	/// 用"今天备过没有"来决定，晚启动一天也不会漏。
	///
	/// 【为什么扔到后台线程】
	/// 备份要读整个库（几十 MB），放启动路径上就是"开个程序要等一下"。
	/// 而它是后台的保险，不该挡在用户和界面之间。
	/// </summary>
	private static void RunDailyBackup(IServiceProvider services)
	{
		var backup = services.GetService<DayManager.Data.Infrastructure.DatabaseBackupService>();
		if (backup is null)
		{
			return;
		}

		_ = Task.Run(() =>
		{
			try
			{
				backup.BackupIfNeeded(DateTimeOffset.Now);
			}
			catch (Exception ex)
			{
				// 备份失败不该影响任何功能，但必须留痕：
				// 这个功能的失效是完全安静的，用户会以为"有备份"。
				CrashLogger.Write("每日备份", ex);
			}
		});
	}

	/// <summary>
	/// 启动时确保数据表存在。
	///
	/// 【为什么放在这里自动执行，而不是手动敲命令】
	/// 你不用每次换设备都记得去执行迁移命令，程序一起来就保证表结构是最新的。
	/// Migrate 只会执行还没跑过的迁移，重复启动不会重建数据、不会丢东西。
	///
	/// 【这里用了同步调用，严格来说不够完美】
	/// 更好的做法是把初始化做成异步并显示加载动画，
	/// 但首次启动时表里没几条数据，通常在几十毫秒内就完成了，先保持简单。
	/// </summary>
	/// <summary>
	/// 启动时把日界从策略库读进 <see cref="DayClock"/>。
	///
	/// 【为什么是同步的、必须早于其它启动任务】
	/// 日结、主动开口、日程页都要问"今天是哪一天"。让它们跑在"日界还没读出来"之后，
	/// 就会出现头几秒用默认 0 点、之后才变成用户设的 4 点——
	/// 那几秒里补出来的清单/日结永远错一天，而错得很安静。
	/// 一次 SQLite 查询是毫秒级，放在启动路径上没有感知。
	/// </summary>
	private static void InitializeDayClock(IServiceProvider services)
	{
		try
		{
			var clock = services.GetRequiredService<DayClock>();
			var policy = services.GetRequiredService<PolicyRepository>();

			clock.Set(policy.GetDayStartHourAsync().GetAwaiter().GetResult());
		}
		catch (Exception ex)
		{
			// 读不出来就用默认 0 点（= 日历日）继续跑：日界是"让熬夜的人更顺手"的，
			// 它读失败不该让程序起不来。
			CrashLogger.Write("初始化日界", ex);
		}
	}

	private static void InitializeDatabase(IServiceProvider services)
	{
		// CreateScope 相当于划定一小段生命周期范围：
		// 这次操作要用的临时服务在这个范围结束后自动释放。
		using var scope = services.CreateScope();

		var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
		using var db = dbFactory.CreateDbContext();

		db.Database.Migrate();
	}
}
