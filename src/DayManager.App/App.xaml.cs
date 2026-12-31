using Microsoft.Extensions.DependencyInjection;

// 【2026-12-15 手机端 M0】ThemeService 在 #if 外也要用（CreateWindow 里应用深浅色），
// 所以它的命名空间不能只在 #if WINDOWS 里引入。Platforms.Windows 仍只在 Windows 编。
#if WINDOWS
using DayManager.App.Services;
#endif
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Time;
using DayManager.App.UI;
using DayManager.Data.Modules.Schedule;

#if WINDOWS
using DayManager.App.Platforms.Windows;
#endif

namespace DayManager.App;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		// 界面深浅要在建窗口内容**之前**应用上：
		// 实测放在 MauiProgram.CreateMauiApp 里会被 WinUI 建窗口时按系统主题盖掉，
		// 而放在这里（窗口已建、还没显示）是真正生效的时机，
		// 且赶在第一帧排版之前，选了深色的人不会看见一帧白屏。
		if (MauiProgram.Services is { } services)
		{
			services.GetService<ThemeService>()?.ApplyFromStore();
		}

		var window = new Window(new AppShell());
#if WINDOWS
        var display = DeviceDisplay.Current.MainDisplayInfo;
        var screenWidth = display.Width / display.Density;
        var screenHeight = display.Height / display.Density;
        var height = Math.Min(760, Math.Min(screenHeight - 86, (screenWidth - 60) / 1.6));
        window.Width = Math.Max(860, Math.Round(height * 1.6));
        window.Height = Math.Max(600, Math.Round(height));
        window.MinimumWidth = 860;
        window.MinimumHeight = 600;
        window.X = Math.Max(0, (screenWidth - window.Width) / 2);
        window.Y = Math.Max(0, (screenHeight - window.Height - 44) / 2);
#endif

#if WINDOWS
		// 托盘：窗口可以不见，采集和提醒不能停。
		//
		// 【为什么在这里挂，而不是界面某页里】
		// 它是"整个程序的去留"，不是某一页的功能；
		// 而且要在窗口出现之前就准备好——开机自启时窗口从头到尾都不该露面。
		// 第二个参数就是告诉它：这次是我自己起来的，别出来。
		MauiProgram.Services.GetService<IWindowShell>()?.Attach(window, WindowsAutoStart.IsLaunchedInBackground());

		// 标题栏染色：那条横条是系统画的，深色下会留一条白边。
		// 放在这里而不是在界面里，是因为它是整个窗口的事，不该由某个页面负责。
		WindowsTitleBar.Attach(window);

		// 关窗时把使用时长采集停掉。
		//
		// 【为什么不写也能用】
		// 采集每 5 秒就把结束时间推到此刻，所以就算被强杀，误差也只有 5 秒。
		// 这里做的是"礼貌收尾"：让最后一段有个干净的结束时间，
		// 也让退出路径上不留一个还在跑的定时器。
		window.Destroying += async (_, _) =>
		{
			// 【为什么这里必须同步等它做完】
			// Destroying 是 async void 事件：返回之后框架就继续拆窗口了，
			// 进程可能在我们两次 await 之间就结束——写库那一步根本没执行。
			// 用 Task.Run 把写库放到线程池上再阻塞等它，既避免"界面线程等自己"的死锁，
			// 又保证函数返回时数据真的已经落盘。这一步只有几毫秒。
			try
			{
				var items = MauiProgram.Services.GetService<DayManager.Data.Modules.Schedule.ItemRepository>();
				if (items is not null)
				{
					Task.Run(() => items.SettleRunningAsync(DateTimeOffset.Now))
						.GetAwaiter()
						.GetResult();
				}
			}
			catch
			{
				// 关窗路径上不能再抛：抛出去就是"关不掉"。
				// 没结算成的话，下次启动的 SettleStaleRunningAsync 还会兜一次。
			}

			try
			{
				var tracker = MauiProgram.Services.GetService<IUsageTracker>();
				if (tracker is not null)
				{
					await tracker.StopAsync();
				}
			}
			catch
			{
				// 关窗路径上不能再抛异常：抛出去就是"关不掉"，
				// 而这件事对用户的价值远小于他要关掉程序的意愿。
			}
		};
#endif

		return window;
	}
}
