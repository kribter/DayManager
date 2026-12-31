using System.Globalization;
using DayManager.Core.Common;

namespace DayManager.SmokeTest;

/// <summary>
/// 2026-12-22 第一单（修稳）· lead 自己的包：
///   P1-C2 通知「开始」刷新跨线程 → MainThread 发消息
///   P2-5g 点通知正文按 id 取（改期/跳过也能打开）
///   N-2   跨日界的「前 10 分钟」窗口连明天清单一起扫
///   P2-5d 深色侧栏配色不再被硬编码浅色覆盖
/// </summary>
internal static class Fix20261222Lead
{
    public static void Run(Action<string, bool, string?> check)
    {
        var src = FindSrc();
        void C(string name, bool ok, string? detail = null) => check(name, ok, detail);
        string Read(string rel) => src is null ? "" : File.ReadAllText(Path.Combine(src, rel));
        var br = Read(Path.Combine("DayManager.App", "Modules", "Schedule", "BeforeReminderService.cs"));

        // ---------- P1-C2 ----------
        var sendAt = br.IndexOf("WeakReferenceMessenger.Default.Send(new ItemsChangedMessage())", StringComparison.Ordinal);
        var beginAt = br.IndexOf("MainThread.BeginInvokeOnMainThread(", StringComparison.Ordinal);
        var startCaseAt = br.IndexOf("case NoticeAction.Start:", StringComparison.Ordinal);
        var delayCaseAt = br.IndexOf("case NoticeAction.Delay:", StringComparison.Ordinal);
        var sendInMain = beginAt >= 0 && sendAt > beginAt && sendAt < delayCaseAt
            && br.Substring(beginAt, sendAt - beginAt).Contains("() =>", StringComparison.Ordinal);
        C("P1-C2 通知「开始」的 ItemsChangedMessage 发送放在 MainThread.BeginInvokeOnMainThread 回调里",
            startCaseAt >= 0 && sendInMain && br.Contains("MainThread.BeginInvokeOnMainThread(", StringComparison.Ordinal)
            && !br.Contains("                    WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());", StringComparison.Ordinal));

        // ---------- P2-5g ----------
        var openAt = br.IndexOf("private async Task OpenItemAsync", StringComparison.Ordinal);
        var openBlock = openAt >= 0 ? br.Substring(openAt, Math.Min(1600, br.Length - openAt)) : "(missing)";
        C("P2-5g 点通知正文按 id 取条目（GetByIdAsync），不再只查今天清单",
            openAt >= 0 && openBlock.Contains("await _items.GetByIdAsync(itemId)", StringComparison.Ordinal)
            && !openBlock.Contains("GetDayListAsync(_clock.Today", StringComparison.Ordinal));

        // ---------- N-2 ----------
        C("N-2 CheckCore 同时查今天 + 明天清单（按 Id 去重），跨日界的 10 分钟窗口不漏",
            br.Contains("GetDayListAsync(today.AddDays(1), _clock.StartHour)", StringComparison.Ordinal)
            && br.Contains("var seen = new HashSet<Guid>(items.Select(x => x.Id))", StringComparison.Ordinal)
            && br.Contains("items.Concat(nextDayItems.Where(x => seen.Add(x.Id)))", StringComparison.Ordinal));

        // ---------- P2-5d ----------
        var shell = Read(Path.Combine("DayManager.App", "AppShell.xaml.cs"));
        C("P2-5d 侧栏选中/未选中色走主题（AppColors.IsDark 两套值），SetNav 不再写死浅色",
            shell.Contains("AppColors.IsDark", StringComparison.Ordinal)
            && shell.Contains("NavActiveBackground", StringComparison.Ordinal)
            && shell.Contains("NavActiveText", StringComparison.Ordinal)
            && shell.Contains("NavIdleText", StringComparison.Ordinal)
            && shell.Contains("\"#1B2A3A\"", StringComparison.Ordinal)
            && shell.Contains("\"#9DB8DE\"", StringComparison.Ordinal)
            && shell.Contains("\"#A2A2A2\"", StringComparison.Ordinal)
            && shell.Contains("border.BackgroundColor = active ? NavActiveBackground : Colors.Transparent;", StringComparison.Ordinal)
            && shell.Contains("label.TextColor = active ? NavActiveText : NavIdleText;", StringComparison.Ordinal)
            && shell.Contains("NavSettingsIcon.TextColor = title == \"设置\" ? NavActiveText : NavIdleText;", StringComparison.Ordinal));

        // 深色对比度：未选中 #A2A2A2 on #141414；选中 #9DB8DE on #1B2A3A；都要 ≥ 4.5。
        var idleContrast = Contrast("#A2A2A2", "#141414");
        var activeContrast = Contrast("#9DB8DE", "#1B2A3A");
        C("P2-5d 深色侧栏对比度：未选中 ≥4.5、选中 ≥4.5",
            idleContrast >= 4.5 && activeContrast >= 4.5,
            $"idle={idleContrast:F2} active={activeContrast:F2}");
    }

    private static string? FindSrc()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var src = Path.Combine(dir.FullName, "src");
                if (Directory.Exists(Path.Combine(src, "DayManager.App")))
                {
                    return src;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    /// <summary>WCAG 对比度（sRGB 相对亮度）。</summary>
    private static double Contrast(string fgHex, string bgHex)
    {
        var a = Luminance(fgHex);
        var b = Luminance(bgHex);
        var hi = Math.Max(a, b);
        var lo = Math.Min(a, b);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double Luminance(string hex)
    {
        var h = hex.TrimStart('#');
        var r = int.Parse(h.Substring(0, 2), NumberStyles.HexNumber) / 255.0;
        var g = int.Parse(h.Substring(2, 2), NumberStyles.HexNumber) / 255.0;
        var b = int.Parse(h.Substring(4, 2), NumberStyles.HexNumber) / 255.0;

        static double Lin(double c) => c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

        return 0.2126 * Lin(r) + 0.7152 * Lin(g) + 0.0722 * Lin(b);
    }
}
