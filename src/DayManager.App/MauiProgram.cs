using DayManager.Data;
using DayManager.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Achievements;
using DayManager.App.Modules.Chat;
using DayManager.App.Modules.Goals;
using DayManager.App.Modules.Memory;
using DayManager.App.Modules.Plugins;
using DayManager.App.Modules.Proactive;
using DayManager.App.Modules.Profile;
using DayManager.App.Modules.Schedule;
using DayManager.App.Modules.Settings;
using DayManager.App.Modules.Sync;
using DayManager.App.Modules.Time;
using DayManager.App.Modules.Timer;
using DayManager.App.UI;
using DayManager.App.UI.Controls;
using DayManager.Core.Common;
using DayManager.Data.Infrastructure;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Plugins;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Profile;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using DayManager.Data.Modules.Time;
using DayManager.Data.Modules.Timer;

#if WINDOWS
using DayManager.App.Platforms.Windows;
#endif

namespace DayManager.App;

public static partial class MauiProgram
{
	/// <summary>
	/// 程序的服务容器。
	///
	/// 【为什么需要它】
	/// 生命周期回调（窗口关闭）里拿不到依赖注入，只能从容器里手工取。
	/// 目前只有"退出时停掉使用时长采集"这一处用它，多一处都算设计走味。
	/// </summary>
	public static IServiceProvider Services { get; private set; } = null!;

	public static MauiApp CreateMauiApp()
	{
		// 越早挂上越好：初始化阶段崩掉的话（数据库迁移、资源字典加载），
		// 挂晚了那一批异常一个都记不到。
		CrashLogger.Init();

#if WINDOWS
		// 单实例：必须在起来任何东西之前判断。
		// 放晚了，第二个实例已经启动了自己的采集器和提醒引擎——
		// 那时候再退出，用户刚才那一下双击已经在他不知道的地方造成影响了。
		if (!SingleInstance.TryBecomeOwner())
		{
			// 已经在跑了：把它叫出来，然后这一份就到此为止。
			SingleInstance.FocusExisting();

			// 这里不能优雅地返回：调 CreateMauiApp 的那条链路还在等着一个 App 实例。
			// 进程到此终止，没有任何窗口、没有任何定时器被创建过。
			Environment.Exit(0);
		}
#endif

		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
			fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
		});

	// 对话里的文字要能拖选复制（ Ctrl+C ）。
	// 这是原生控件的开关（WinUI TextBlock / Android TextView），
	// 注册一次之后每个 Label 都走得通，页面里不用再做任何事。
	SelectableLabelMapper.Register();

	// ================= 数据库注册 =================

		// 数据库位置：Windows 统一放 %LOCALAPPDATA%\DayManager（和打包版同一个位置），
		// 开发版和打包版共用一份数据，不再分叉；Android 走 FileSystem.AppDataDirectory。
		// 仓库根 data\ 是早期开发留下的旧库，当前代码不再使用。
		var portableDir = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"DayManager");

		// 【2026-12-23 记忆轮】验收 / 排查用的隔离数据目录：设了 DAYMANAGER_DATA_DIR 就跑在副本库上（正常不设 = 用户真库）。
		// 为什么不能只靠 LOCALAPPDATA 环境变量：Windows 上 GetFolderPath(LocalApplicationData) 走系统已知文件夹，
		// 不认这个环境变量；而后的后端是用 appsettings 里的 %LOCALAPPDATA%\DayManager\daymanager.db 展开的——它认。
		// 两个各读各的会分叉（实测：主程序写真库、后端写副本）。所以这里显式接住覆盖，并把 LOCALAPPDATA 同步成它的上一级，
		// 让 App 与它拉起的后端子进程始终落在同一个副本库上。
		var dataDirOverride = Environment.GetEnvironmentVariable("DAYMANAGER_DATA_DIR");
		if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(dataDirOverride))
		{
			portableDir = dataDirOverride.Trim();
			var overrideParent = Path.GetDirectoryName(portableDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
			if (!string.IsNullOrEmpty(overrideParent))
			{
				Environment.SetEnvironmentVariable("LOCALAPPDATA", overrideParent);
			}
		}

		var dataDir = OperatingSystem.IsWindows()
			? portableDir
			: FileSystem.AppDataDirectory;

		// 目录不存在就先建出来，避免 SQLite 报「找不到路径」这种低级错误
		if (!Directory.Exists(dataDir))
		{
			Directory.CreateDirectory(dataDir);
		}

		var dbPath = Path.Combine(dataDir, "daymanager.db");

		// 读写不再互斥（见 SqliteBootstrap 的说明）。
		// 必须在任何连接打开之前做：采集器每 5 秒写一次库，
		// 时间页刷新要读一整天——默认模式下这两件事会互相挡。
		DayManager.Data.SqliteBootstrap.EnableWal(dbPath);

		// 【为什么注册的是"工厂"而不是直接注册 DbContext】
		// AppDbContext 内部会缓存它查过的数据，如果整个程序共用一个实例，
		// 缓存会越来越大，而且它不允许同时被两处代码使用（不是线程安全的），
		// 后台采集线程一起用时很容易报并发错误。
		// 用工厂的话，每次操作现造一个短命实例，用完就释放，是最稳妥的用法。
		builder.Services.AddDbContextFactory<AppDbContext>(options =>
			options.UseSqlite($"Data Source={dbPath}"));

		// 每天一份备份。整个软件的全部资产就是这一个 db 文件——
		// 没有服务器副本、没有同步、没有回收站，所以这条防护的成本效益最高。
		builder.Services.AddSingleton(_ => new DayManager.Data.Infrastructure.DatabaseBackupService(dbPath));

		// 导出成 CSV：把"我这一年的数据"变成能直接丢进 Excel 的东西。
		// 备份是给自己退回去用的，导出是给自己拿走的，两件事都要有。
		builder.Services.AddSingleton(sp => new DayManager.Data.Modules.Settings.DataExportService(
			sp.GetRequiredService<IDbContextFactory<AppDbContext>>(),
			dbPath));

		// ================= 业务服务注册 =================

		// 【生命周期的三种选择：Singleton / Scoped / Transient】
		//   Singleton：整个程序共用一个实例
		//   Scoped   ：一次"作用域"内共用一个（Web 里通常是一次请求）
		//   Transient：每次要都新建一个
		// 这里的选择依据是这个对象自己持不持有状态：
		//   ItemRepository 只拿着数据库工厂，不保存任何业务数据 → Singleton 没问题，省去反复创建
		//   MainViewModel 会保存一堆当前状态（今天列表、输入框内容）→ 用 Transient，
		//     这样每次打开页面都是干净的，不会带着上一次的旧数据
		builder.Services.AddSingleton<ItemRepository>();

		// 界面只认 IItemStore 这个窄接口（Services/Data/IItemStore.cs）：
		// 桌面版走本机库；等手机端/同步上来时，换一个 RemoteItemStore 就行，页面不用动。
		builder.Services.AddSingleton<DayManager.App.Modules.Schedule.IItemStore,
			DayManager.App.Modules.Schedule.LocalItemStore>();
		builder.Services.AddSingleton<DayManager.App.Modules.Goals.IProjectStore,
			DayManager.App.Modules.Goals.LocalProjectStore>();
		builder.Services.AddSingleton<ProjectRepository>();

		// 目标（2026-12-20 第二刀）：复用旧 projects 表 + 新列；GoalRepository 是目标页 / 月历 / AI 工具
		// 共用的唯一读写出口（里程碑 / 下一段 / 已走过 / 状态）。
		builder.Services.AddSingleton<GoalRepository>();

		// 对话记录：关掉程序也要留着（见 ChatMessage 的说明）。
		builder.Services.AddSingleton<ChatRepository>();

		// 设备使用时长（M7）：读写与统计都在共享代码里，两端以后一起用。
		builder.Services.AddSingleton<UsageRepository>();

		// 任务计时段：时间账的另一半分母。
		// 没开电脑也在做事的那些时间要靠它补，否则娱乐占比被系统性高估。
		builder.Services.AddSingleton<WorkSegmentRepository>();

		// 干预参数与"今天别再提了"（M9）。参数存库是因为它要能被 AI 动态校准，
		// 而且改完必须跨重启有效——只放内存的话，"今天别再提"过一夜又忘了。
		builder.Services.AddSingleton<PolicyRepository>();

		// 「今天从几点算起」的唯一出处（2026-12-05）。
		// 它只持有一个 0–6 的小整数 + 纯算术，但整个程序问"今天"都要经过它：
		// 日程页、完成率、重复封账、提醒判定、晚间总结的上限。
		// 以前各处自己写 DateOnly.FromDateTime(DateTime.Now)，于是
		// 0:10 完成的事在日程页算今天、在画像里算昨天——同一个动作两个归属。
		builder.Services.AddSingleton<DayClock>();
		builder.Services.AddSingleton<AppRuleRepository>();

		// 每日上下文：画像的日结层。以前只有后端写它（存晚间总结一句话），
		// 现在客户端也要读要写（日结 + 趋势），所以放进共享的仓储。
		builder.Services.AddSingleton<DailyContextRepository>();

		// 画像：从明细里装配样本，交给 Core 的纯函数算。
		// 后端用的是同一个类——时间页给用户看的数字和 AI 拿到的那份
		// 必须出自同一段装配，否则两边迟早各说各的。
		builder.Services.AddSingleton<ProfileRepository>();

		// AI 关于用户的记忆（语义条目）。「记忆」卡片读它。
		builder.Services.AddSingleton<MemoryRepository>();

		// 承诺账（AI 答应过的事）。时间页可看可删可纠正。
		builder.Services.AddSingleton<PromiseRepository>();
		builder.Services.AddSingleton<AchievementRepository>();
		builder.Services.AddSingleton<RuleRepository>();

		// 成就凭证：原图复制进本地目录，库里只存路径。
		builder.Services.AddSingleton(_ => new AchievementAttachmentService(dbPath));

		// 预留的窄数据访问接口与后端客户端接口（与 IItemStore / IProjectStore 对齐，便于后续多端同步与测试替身）。
		builder.Services.AddSingleton<IGoalStore, LocalGoalStore>();
		builder.Services.AddSingleton<IMemoryStore, LocalMemoryStore>();
		builder.Services.AddSingleton<IChatStore, LocalChatStore>();
		builder.Services.AddSingleton<ITimeStore, LocalTimeStore>();
		builder.Services.AddSingleton<IAiBackendClient>(sp => sp.GetRequiredService<ApiClient>());

#if WINDOWS
		// 采集器只有 Windows 一份实现（全靠 user32.dll）。
		// 【这里为什么用编译符号而不是像数据库路径那样运行时判断】
		// 因为 WindowsUsageTracker 这个类型在 Android 上根本不存在，
		// 运行时判断连编译都过不去。这是唯一必须用 #if 的场合。
		builder.Services.AddSingleton<WindowsUsageTracker>();

		// 上层只按接口取（App 启动 / 关窗收尾）。Android 上来时在这里换成
		// UsageStatsManager 那份实现，上层的代码一行都不用动。
		builder.Services.AddSingleton<IUsageTracker>(sp =>
			sp.GetRequiredService<WindowsUsageTracker>());

		// 采集器同时是"现在在用什么"的来源。注册成接口，
		// 是为了让干预服务（共享代码）不必知道 Windows 这个类。
		builder.Services.AddSingleton<ICurrentUsageSource>(sp =>
			sp.GetRequiredService<WindowsUsageTracker>());

		// 系统通知。
		builder.Services.AddSingleton<WindowsNotifier>();
		builder.Services.AddSingleton<IInterventionNotifier>(sp =>
			sp.GetRequiredService<WindowsNotifier>());

	// 主动开口的草稿箱：干预和专注到点共用它，
	// 两边才会是同一副语气、同一套降级。
	builder.Services.AddSingleton<ProactiveDraftService>();

	// 干预引擎。只在有采集器和通知的平台上注册——
	// 它的两个输入缺一个，功能就只能是个空转的定时器。
	builder.Services.AddSingleton<InterventionService>();

	// 忘停保护：连续计时超过 4 小时就问一句，没回应就替他停表。
	// 它只依赖仓储 + 通知，和干预引擎共享同一个通知出口。
	builder.Services.AddSingleton<RunawayTimerGuard>();

	// 起身提醒：连续坐太久提醒一句。**默认关**，设置页可开（定稿：健康提醒默认关）。
	builder.Services.AddSingleton<StandupReminderService>();

		// 到点没动：过了开始时间还没勾 → 一天一次统一处理（纯本地事实通知，不调 AI）。
		builder.Services.AddSingleton<MissedStartService>();

		// 【2026-12-19「朋友核心第一刀」】AI 主动开口（早晨/晚间/周回顾/低完成率/委托）先全停：
		// ProactiveNudgeService 不再注册、也不启动——注意不要只"不 Start"：
		// SettingsViewModel 的可选注入会解析它，构造时就会订阅通知按钮，
		// 和新的到点提醒抢同一条 "ai.before:" 通知（会重复处理「开始 / 推后」）。
		// 类、键、数据都保留；以后接回时把注册和 StartProactive 一起恢复即可。

		// 到点提醒（2026-12-19）：只保留「有时间的条目、日程前 10 分钟」这一支，
		// 短、固定、不调 AI。它自己注册通知通道（WindowsNotifier.Initialize 幂等）。
		builder.Services.AddSingleton<BeforeReminderService>();

		// 「先做 10 分钟」的计时器（启动辅助）。
		// 它到点要靠系统通知说话，所以跟干预引擎一样只在有通知实现的平台上注册；
		// 没有它的时候 MainViewModel 拿到的是 null，界面上那两块自然不出现。
		builder.Services.AddSingleton<FocusSessionService>();

		// 托盘（藏起来但继续跑）与开机自启。
		// 这两样也是纯平台能力，界面层对着接口说话。
		builder.Services.AddSingleton<IWindowShell, WindowsTray>();
		builder.Services.AddSingleton<IAutoStartService, WindowsAutoStart>();

		// 对话「+」的截图 / 剪贴板 OCR（2026-12-14）：Windows.Media.Ocr 是 Windows 专属能力。
		builder.Services.AddSingleton<IChatAttachmentService, WindowsChatAttachmentService>();
#endif

		// 任务的「更多」菜单：日程页和大任务详情页共用同一份实现，
		// 所以它是单例（自己不存任何状态，只拿着仓储）。
		builder.Services.AddSingleton<ItemActionService>();
		builder.Services.AddTransient<MainViewModel>();

		// 日结：把每天的客观情况固化成 daily_contexts 一行。
		// 它不依赖任何平台能力，所以放在跨平台这一段——
		// 将来 Android 上同一份代码直接就能跑。
		builder.Services.AddSingleton<DailyRollupService>();
		builder.Services.AddSingleton<CapacityCalibrationService>();

		// ================= 后端访问 =================

		// 服务器地址与令牌：进程内只有一份，任何地方改了都立刻生效。
		// 用工厂重载（而不是 AddSingleton<ServerSettings>()）是因为要先从
		// Preferences / 本地种子文件把值读出来，不能直接 new 一个空的。
		builder.Services.AddSingleton(_ => ServerSettings.Load());

		// AI 密钥：进程内一份。它从 Preferences（Windows 上是注册表）读出来，
		// 不落在程序目录里——这样打包发出去时不会带着我自己的那把钥匙。
		builder.Services.AddSingleton(_ => AiSettings.Load());

		// 【为什么这里手写 new HttpClient，而不像后端那样用 AddHttpClient】
		// AddHttpClient 属于 Microsoft.Extensions.Http，是 Web 那一套的组件，
		// MAUI 项目默认不带。这里只需要一个客户端实例，手写反而更清楚。
		//
		// 【UseProxy = false 是必须的，这里踩过真实的坑】
		// 默认情况下 HttpClient 会读取系统的代理设置。一旦机器上配了代理或开着 VPN，
		// 发往 127.0.0.1 的请求也会被送进代理。
		// 实测后果：往一个根本没监听的端口发请求，居然收到了 200，
		// 而且响应头里是 Server: Kestrel——代理把请求转给了真正的后端。
		// 表现就是"服务器地址明明写错了却连得上"，排查时会被带得完全跑偏。
		// 后端永远在本机或局域网，没有任何理由让它经过代理。
		//
		// 超时给 200 秒：AI 拆一整批任务本来就要跑一分多钟，
		// 给短了会把正常的慢请求掐断。探测接口不用这个值——
		// 它在 ApiClient 里单独设了 3 秒超时，见那里的说明。
		builder.Services.AddSingleton(new HttpClient(new HttpClientHandler
		{
			UseProxy = false
		})
		{
			Timeout = TimeSpan.FromSeconds(200)
		});

		builder.Services.AddSingleton<ApiClient>();

		// 客户端自己把后端拉起来。
		// 地址变化时（比如以后换成 Tailscale 的 100.x 地址）它会自动变成空壳不再启动，
		// 因为那时后端跑在另一台机器上，本机启动它没有意义。
		builder.Services.AddSingleton(provider =>
			BackendLauncher.Create(
				provider.GetRequiredService<ServerSettings>().BaseUrl,
				SeedFileReader.RepoRoot));

		// 说话之前先确保后端在，不在就自己拉起来。
		builder.Services.AddSingleton<BackendGuard>();

		// 每日第一次打开时整理一次昨天的对话（记忆蒸馏；2026-12-23 记忆轮）。
		// 由 AppShell 构造时 fire-and-forget 触发；一天只成功记一次，失败静默。
		builder.Services.AddSingleton<DailyMemoryService>();
		builder.Services.AddSingleton<CloudSyncService>();
		builder.Services.AddSingleton<ActionLogRepository>();

		// Phase 1.5 · W1：生活搭子后台闭环服务（PeriodicTimer 定时巡检记忆到期 / 勿扰补发 / 约定唤醒 / 周日足迹回顾）
		builder.Services.AddSingleton<CompanionBackgroundService>();

		// 界面深浅。跟随系统 / 强制浅色 / 强制深色，用户的选择存在策略表里。
		builder.Services.AddSingleton<ThemeService>();

		// 对话两边的头像：AI 一个、他自己一个。
		// 图片各复制一份存在本机应用数据目录，路径记在 Preferences 里。
		// 单例是因为它手里握着解码出来的那两张图——每个气泡各解一份太浪费。
		builder.Services.AddSingleton<AvatarService>();

		// 页面也要注册，因为 AppShell 是通过 DataTemplate 让 DI 容器来创建 MainPage 的。
		// 不注册的话，容器会尝试找无参构造函数 → MainPage 又需要一个 MainViewModel → 直接崩。
		// 这是用 Shell + DI 时最容易漏的一步。
		builder.Services.AddTransient<MainPage>();

		// 目标页（第二刀）：日常标签，转瞬态——每次打开按库里的最新目标重建。
		builder.Services.AddTransient<GoalsPage>();
		builder.Services.AddTransient<GoalsViewModel>();

		// 对话页是核心界面，默认落在它上面（决策 D12）。
		// 对话页和它的 ViewModel 都做单例：切换侧边栏时复用同一个实例，
		// 消息不会被清空重建（之前 Transient 每次切回来要重新加载，会闪一下）。
		builder.Services.AddSingleton<ChatPage>();
		builder.Services.AddSingleton<ChatViewModel>();

		// 大任务（M6）：列表页 + 详情页。
		// 用 Transient 是因为它们带着当前项目的状态，每次导航进来都该是干净的。
		builder.Services.AddTransient<ProjectsPage>();
		builder.Services.AddTransient<ProjectsViewModel>();
		builder.Services.AddTransient<ProjectDetailPage>();
		builder.Services.AddTransient<ProjectDetailViewModel>();

		// 时间页（M8）：使用统计。
		builder.Services.AddTransient<TimePage>();
		builder.Services.AddTransient<TimeViewModel>();

		// 「我」页：画像/变化/成就/记忆/规矩。2026-12-04 起有自己的 ViewModel
		// （以前复用 TimeViewModel，两个页面被迫一起编译、一起回归）。
		builder.Services.AddTransient<MePage>();
		builder.Services.AddTransient<MeViewModel>();

		// 扩展管理页（Phase 2 · P2-5）：本地扩展审查/启停/凭据与 L3 主题包切换
		builder.Services.AddSingleton<PluginCredentialStore>();
		builder.Services.AddSingleton<PluginStateStore>();
		builder.Services.AddTransient<PluginsViewModel>();
		builder.Services.AddTransient<PluginsPage>();

		// 设置页：不占 Tab 的普通页面（见 SettingsViewModel 的说明）。
		builder.Services.AddTransient<SettingsPage>();
		builder.Services.AddTransient<SettingsViewModel>();

#if DEBUG
		builder.Logging.AddDebug();
#endif


		var app = builder.Build();

		Services = app.Services;

		InitializeDatabase(app.Services);
		InitializeDayClock(app.Services);
		CloseLegacyDelegations(app.Services);
		RunDailyBackup(app.Services);
		SettleStaleTimers(app.Services);

#if WINDOWS
		// 2026-12-23 晚「时间轻做 + 计时接回」：恢复两路启动——
		//   StartUsageTracking（按应用记使用时长）→ 时间页；StartRunawayGuard（忘停保护 / 托盘计时提示）。
		// 仍停着（类、注册、数据都保留，不启动）：
		//   StartIntervention（InterventionService）
		//   StartProactive（ProactiveNudgeService —— 注册也已移除，见上）
		//   StartStandup / StartMissedStart / StartDailyRollup / StartCapacityCalibration
		// 仍保留：到点提醒（StartBeforeReminder）与后端预热。
		StartBeforeReminder(app.Services);
		StartUsageTracking(app.Services);
		StartRunawayGuard(app.Services);
		StartCompanionBackground(app.Services);
		StartCloudSync(app.Services);
		WarmUpBackend(app.Services);
#endif

		return app;
	}
}
