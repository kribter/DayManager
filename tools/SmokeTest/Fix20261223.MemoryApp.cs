// 2026-12-23 第 2 轮「记忆」App 侧验收（源码 / 绑定级；真机由 lead 统一走查）：
// ① 插件页占位 + 侧栏「我 → 插件 → 设置」；② 我页：只读摘要 + 三块 + 各自折叠 + 添时选主体 + 改保主体 + 摘要刷新；
// ③ 每日首次蒸馏触发（成功才记日期）；④ ApiClient 的 summary / distill 口径。

using System.Text.RegularExpressions;
using DayManager.Core.Modules.Memory;
using DayManager.Data.Common;
using DayManager.Data.Modules.Settings;

namespace DayManager.SmokeTest;

internal static class Fix20261223MemoryApp
{
    public static void Run(Action<string, bool, string?> report)
    {
        void C(string name, bool ok, string? detail = null) => report(name, ok, detail);

        string? src = null;
        foreach (var root in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(root);
            while (dir is not null)
            {
                var s = Path.Combine(dir.FullName, "src");
                if (Directory.Exists(Path.Combine(s, "DayManager.App"))) { src = s; break; }
                dir = dir.Parent;
            }
            if (src is not null) break;
        }

        if (src is null)
        {
            C("A-01 找到 src 目录（App 源码断言）", false, "找不到 src");
            return;
        }

        string T(string rel) => File.ReadAllText(Path.Combine(src, rel));
        bool Exists(string rel) => File.Exists(Path.Combine(src, rel));

        var shell = T(Path.Combine("DayManager.App", "AppShell.xaml"));
        var shellCs = T(Path.Combine("DayManager.App", "AppShell.xaml.cs"));
        var program = T(Path.Combine("DayManager.App", "MauiProgram.cs"));
        var plugins = T(Path.Combine("DayManager.App", "Modules", "Plugins", "PluginsPage.xaml"));
        var meXaml = T(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml"));
        var meVm = T(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.cs"));
        var meMem = T(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Memory.cs"));
        var meLoad = T(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Load.cs"));
        var meCmd = T(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"));
        var apiInternal = T(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.Internal.cs"));
        var daily = T(Path.Combine("DayManager.App", "Modules", "Memory", "DailyMemoryService.cs"));

        // ---------- ① 插件页占位 ----------
        C("A-01 侧栏「插件」入口：NavPlugins / OnNavPlugins / NavPluginsText；排在「我」后、设置前",
            shell.Contains("x:Name=\"NavPlugins\"") && shell.Contains("Tapped=\"OnNavPlugins\"")
            && shell.Contains("x:Name=\"NavPluginsText\" Text=\"插件\"")
            && shell.IndexOf("x:Name=\"NavMe\"", StringComparison.Ordinal) < shell.IndexOf("x:Name=\"NavPlugins\"", StringComparison.Ordinal)
            && shell.IndexOf("x:Name=\"NavPlugins\"", StringComparison.Ordinal) < shell.IndexOf("x:Name=\"NavSettings\"", StringComparison.Ordinal));

        C("A-02 FlyoutItem「插件」Route=PluginsPage，排在 MeItem 后、SettingsItem 前；默认可见（占位页不是隐藏页）",
            shell.Contains("<FlyoutItem x:Name=\"PluginsItem\" Title=\"插件\" Route=\"PluginsPage\">")
            && shell.IndexOf("x:Name=\"MeItem\"", StringComparison.Ordinal) < shell.IndexOf("x:Name=\"PluginsItem\"", StringComparison.Ordinal)
            && shell.IndexOf("x:Name=\"PluginsItem\"", StringComparison.Ordinal) < shell.IndexOf("x:Name=\"SettingsItem\"", StringComparison.Ordinal)
            && !Regex.IsMatch(shell, @"<FlyoutItem x:Name=""PluginsItem""[^>]*IsVisible=""False"""));

        C("A-03 AppShell 切换与高亮：OnNavPlugins → CurrentItem = PluginsItem；SetNav 走同一套（深浅色跟主题，不写死）",
            shellCs.Contains("void OnNavPlugins") && shellCs.Contains("CurrentItem = PluginsItem;")
            && shellCs.Contains("SetNav(NavPlugins, NavPluginsText, title == \"插件\");")
            && !shellCs.Contains("NavPluginsText.TextColor = Color.FromArgb"));

        C("A-04 插件页占位内容：标题「插件」+「给它的手和眼睛。」+ 空态两句；没有任何按钮 / 装插件字样",
            Exists(Path.Combine("DayManager.App", "Modules", "Plugins", "PluginsPage.xaml")) && Exists(Path.Combine("DayManager.App", "Modules", "Plugins", "PluginsPage.xaml.cs"))
            && plugins.Contains("Title=\"插件\"") && plugins.Contains("Text=\"插件\"")
            && plugins.Contains("给它的手和眼睛。")
            && plugins.Contains("还没有插件。")
            && plugins.Contains("以后这里会放每个插件：它能做什么、要什么权限、开没开。")
            && !plugins.Contains("<Button") && !plugins.Contains("装插件"));

        C("A-05 DI：PluginsPage 已注册；DailyMemoryService 已注册；插件页/入口不影响其它主标签仍在（对话 / 日程 / 目标 / 时间 / 我）+ 设置齿轮",
            program.Contains("AddTransient<PluginsPage>()") && program.Contains("AddSingleton<DailyMemoryService>()")
            && shell.Contains("x:Name=\"ScheduleItem\"") && shell.Contains("x:Name=\"GoalsItem\"")
            && shell.Contains("x:Name=\"ChatItem\"") && shell.Contains("x:Name=\"MeItem\"")
            && shell.Contains("x:Name=\"TimeItem\"")
            && shell.Contains("OnNavSettings"));

        // ---------- ② 我页：只读摘要 + 三块 ----------
        C("A-10 我页顶部只读摘要：小标题「它现在眼里的你」+ SummaryText + HasSummary（没有摘要整块隐藏）；只读（不是输入框）",
            meXaml.Contains("它现在眼里的你") && meXaml.Contains("Text=\"{Binding SummaryText}\"")
            && meXaml.Contains("IsVisible=\"{Binding HasSummary}\"")
            && !Regex.IsMatch(meXaml, @"<(Entry|Editor)[^>]*SummaryText")
            && meXaml.Contains("Text=\"{Binding SummaryText}\"") && Regex.Matches(meXaml, "Binding SummaryText").Count == 1);

        C("A-11 三块：MemoryGroups（只含有内容的块）+ GroupTitle 标题 + 每块 Items；旧整卡 VisibleMemories / ToggleMemories 已删",
            meXaml.Contains("BindableLayout.ItemsSource=\"{Binding MemoryGroups}\"")
            && meXaml.Contains("x:DataType=\"vm:MemoryGroup\"") && meXaml.Contains("Text=\"{Binding Title}\"")
            && meXaml.Contains("BindableLayout.ItemsSource=\"{Binding Items}\"")
            && meXaml.Contains("Text=\"{Binding Content}\"")
            && meXaml.Contains("Path=EditMemoryCommand") && meXaml.Contains("Path=DeleteMemoryCommand")
            && !meXaml.Contains("VisibleMemories") && !meXaml.Contains("ToggleMemoriesCommand")
            && !meXaml.Contains("MemoriesToggleText") && !meXaml.Contains("HasMoreMemories"));

        C("A-12 每块各自折叠：ToggleText / HasMore / ToggleMemoryGroupCommand；默认 5 条、展开全部（N）",
            meXaml.Contains("Text=\"{Binding ToggleText}\"") && meXaml.Contains("IsVisible=\"{Binding HasMore}\"")
            && meXaml.Contains("Path=ToggleMemoryGroupCommand")
            && meMem.Contains("MemorySubjectText.DisplayOrder") && meMem.Contains("GroupTitle()")
            && meMem.Contains("展开全部（") && meMem.Contains("收起")
            && meLoad.Contains("private const int CollapsedCount = 5;")
            && meMem.Contains("_collapsedCount"));

        C("A-13 我页逻辑：显示顺序 你 → 你们 → 它；空块不显示；展开状态按主体记住",
            meMem.Contains("MemorySubjectText.DisplayOrder")
            && meMem.Contains("if (items.Count == 0)") && meMem.Contains("continue;")
            && meMem.Contains("_expandedMemorySubjects") && meMem.Contains("MemoryGroup"));

        // ---------- ③ 添 / 改 / 删 + 主体 + 摘要刷新 ----------
        C("A-20 ＋ 添一条：先 ActionSheet 选主体（记在哪一块？三项由 GroupTitle 拼）→ 再 prompt；保存带 subject",
            meCmd.Contains("记在哪一块？") && meCmd.Contains("GroupTitle()}（关于你）")
            && meCmd.Contains("（关于它自己）") && meCmd.Contains("MemorySubject.You") && meCmd.Contains("MemorySubject.We")
            && meCmd.Contains("MemorySubject.Ai") && meCmd.Contains("await _memories.AddAsync(content, \"你自己写的\", subject: subject.Value);"));

        C("A-21 添加口径：取消不存 / Trim / 空不存；仍是「你自己写的」+ 不写 ActionLog（手动操作不在撤销范围）",
            meCmd.Contains("if (raw is null)") && meCmd.Contains("var content = raw.Trim();")
            && meCmd.Contains("if (content.Length == 0)") && meCmd.Contains("AddAsync(content, \"你自己写的\", subject: subject.Value)")
            && !meCmd.Contains("ActionLogRepository") && !meCmd.Contains("LogBatchAsync"));

        C("A-22 改：只改内容不传 subject（保主体）；删：沿用二选一；改记忆弹框仍 200 字上限",
            meCmd.Contains("UpdateAsync(memory.Id, newContent, memory.Reason)")
            && !Regex.IsMatch(meCmd, @"UpdateAsync\(memory\.Id,\s*newContent,\s*memory\.Reason,\s*subject")
            && meCmd.Contains("删掉这条记忆？") && meCmd.Contains("\"只删这条\"") && meCmd.Contains("\"以后别再记这类\"")
            && meCmd.Contains("AddMemoryExclusionAsync")
            && meCmd.Contains("initialValue: memory.Content, maxLength: MemoryMaxLength"));

        C("A-23 添 / 改 / 删后都刷新摘要（至少 3 处 RefreshMemorySummaryAsync）+ 列表用 GetAllAsync（72 条展开全看到）",
            Regex.Matches(meCmd, "RefreshMemorySummaryAsync\\(\\)").Count >= 3
            && meLoad.Contains("await _memories.GetAllAsync();") && !meLoad.Contains("await _memories.GetRecentAsync(50)")
            && meLoad.Contains("LoadSummaryFromCacheAsync()") && meLoad.Contains("RebuildMemoryGroups();")
            && meVm.Contains("private readonly ApiClient _api;"));

        C("A-24 摘要缓存与刷新：先读 policy 缓存再后台调 API；防旧盖新（版本号）；API 失败保留当前摘要",
            meMem.Contains("GetRawAsync(PolicyKeys.AiMemorySummary)") && meMem.Contains("RefreshMemorySummaryAsync")
            && meMem.Contains("_summaryRefreshVersion") && meMem.Contains("SummaryText") && meMem.Contains("HasSummary")
            && meLoad.Contains("LoadSummaryFromCacheAsync()"));

        C("A-25 旧折叠成员已从 MeViewModel* 清掉（VisibleMemories / ToggleMemories / MemoriesToggleText / HasMoreMemories）",
            !meVm.Contains("VisibleMemories") && !meLoad.Contains("VisibleMemories") && !meMem.Contains("VisibleMemories")
            && !meVm.Contains("ToggleMemoriesCommand") && !meMem.Contains("ToggleMemoriesCommand"));

        // ---------- ④ ApiClient：summary / distill ----------
        C("A-30 ApiClient.RefreshMemorySummaryAsync：POST /api/memories/summary（带 ai）；2xx 且响应有 summary 字符串（含 \"\"）才返回，否则 null",
            apiInternal.Contains("RefreshMemorySummaryAsync") && apiInternal.Contains("/api/memories/summary")
            && apiInternal.Contains("ai = AiPayload()") && apiInternal.Contains("TryGetProperty(\"summary\"")
            && apiInternal.Contains("node.ValueKind == JsonValueKind.String"));

        C("A-31 ApiClient.DistillMemoriesAsync：2xx 且 body 的 ok 不是 false 才 true（200 {ok:true} / 502 {ok:false} 对应上）",
            apiInternal.Contains("DistillMemoriesAsync") && apiInternal.Contains("/api/memories/distill")
            && apiInternal.Contains("\"ok\"") && apiInternal.Contains("JsonValueKind.False"));

        // ---------- ⑤ 每日首次蒸馏 ----------
        C("A-40 DailyMemoryService：进程一次（Interlocked）；按日界今天；读/写 ai.memory.last_distill_day；2xx 才写今天（PolicySource.System）",
            daily.Contains("TryDistillOnFirstOpenAsync") && daily.Contains("Interlocked.Exchange")
            && daily.Contains("AiMemoryLastDistillDay") && daily.Contains("_clock.Today")
            && daily.Contains("DistillMemoriesAsync(1)") && daily.Contains("PolicySource.System")
            && daily.Contains("EnsureAsync()") && daily.Contains("catch (Exception"));

        C("A-41 挂在 Shell 构造（一个进程一次、fire-and-forget、不阻塞界面）；MauiProgram 注册 DailyMemoryService",
            shellCs.Contains("TryDistillOnFirstOpenAsync()") && shellCs.Contains("GetService<DailyMemoryService>()")
            && program.Contains("AddSingleton<DailyMemoryService>()"));

        // ---------- ⑥ 没有顺手做不该做的 ----------
        C("A-50 没顺手恢复旧功能：做成的 / 我是什么样 / 我设过的规矩 三卡仍 IsVisible=False；大任务仍隐藏；时间页本轮已按设计稿恢复可见（TimeItem 不再隐藏）",
            Regex.Matches(meXaml, "IsVisible=\"False\"").Count >= 3
            && meXaml.Contains("Text=\"做成的\"") && meXaml.Contains("Text=\"我设过的规矩\"")
            && !Regex.IsMatch(shell, @"<FlyoutItem x:Name=""TimeItem""[^>]*IsVisible=""False""")
            && Regex.IsMatch(shell, @"<FlyoutItem x:Name=""ProjectsItem""[^>]*IsVisible=""False""")
            && !meXaml.Contains("它记的你"));
    }
}
