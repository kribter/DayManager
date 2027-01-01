// 2026-12-22 修稳单 · FeatureTrim 包的行为 / 源码断言。
//
// 覆盖（plan §2.4）：
//   A. 删语气三档：AiTone 只剩人设清洗；FriendPrompt 新签名 + 无【语气】+ 没人设仍有默认风格段；
//      SettingsPage / SettingsViewModel / AgentPromptBuilder / ProactiveService / PolicyKeys 都不再碰 ai.tone。
//   B. 删联网搜索密钥 + 死代码：三个文件已删；请求模型 / 客户端 / 设置 / Api 注册 / appsettings 都没有搜索密钥。
//   C. 删「AI 对你的理解」；记忆卡标题「记忆」、常显「＋ 添一条」、空态 / 弹框文案、AddMemoryAsync 保存口径；
//      真 MemoryRepository 临时库：Add → GetRecent 最前 → Update → Delete → GetAllAsync（recall 源）可查到。
//
// 只引用 Api + Data + Core（和 SmokeTest 其它文件一样），不引用 App；App 侧用源码断言。
// 不碰真库：行为测试只建 Path.GetTempPath() 下的临时 SQLite 文件。

using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Proactive;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Settings;
using DayManager.Data.Common;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Settings;

namespace DayManager.SmokeTest;

internal static class Fix20261222FeatureTrim
{
    public static void Run(Action<string, bool, string?> check)
    {
        var src = FindSrcRoot();
        string Read(string rel) => src is null
            ? string.Empty
            : File.ReadAllText(Path.Combine(src, rel)).Replace("\r\n", "\n");
        string SrcPath(string rel) => src is null ? rel : Path.Combine(src, rel);

        // Action<string,bool,string?> 的第三个参数没有默认值（默认参数只对方法直接调用生效），
        // 这里包一层，方便每条断言只写 (名字, 结果)。
        void Check(string name, bool ok, string? detail = null) => check(name, ok, detail);

        // ==================== A. 删语气三档 ====================
        {
            // A1. AiTone 只剩人设清洗（反射查公开/非公开成员，防止只改注释不改代码）。
            var toneGone = new[]
            {
                "Reserved", "Warm", "Direct", "Default", "Parse", "Description",
                "StyleLines", "FeedbackLines", "DisplayName"
            };
            var toneStillThere = toneGone.Where(n => typeof(AiTone).GetMember(
                n,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance).Length > 0).ToList();
            Check("FT-01 AiTone 三档成员全删（Reserved/Warm/Direct/Default/Parse/Description/StyleLines/FeedbackLines/DisplayName）",
                toneStillThere.Count == 0, string.Join(",", toneStillThere));

            Check("FT-02 AiTone 只留人设清洗：MaxPersonaLength + NormalizePersona",
                typeof(AiTone).GetField("MaxPersonaLength", BindingFlags.Public | BindingFlags.Static) is not null
                && typeof(AiTone).GetMethod("NormalizePersona", BindingFlags.Public | BindingFlags.Static) is not null
                && AiTone.MaxPersonaLength == 500
                && AiTone.NormalizePersona(null) == string.Empty
                && AiTone.NormalizePersona("   \n\t ") == string.Empty
                && !AiTone.NormalizePersona("甲\r\n乙")!.Contains('\r')
                && AiTone.NormalizePersona(new string('字', AiTone.MaxPersonaLength + 200))!.Length == AiTone.MaxPersonaLength);

            var toneSrc = Read(Path.Combine("DayManager.Core", "Modules", "Settings", "AiTone.cs"));
            Check("FT-03 AiTone.cs 不再有旧语气常量/说明串（ai.tone / StyleLines / FeedbackLines）",
                !toneSrc.Contains("ai.tone") && !toneSrc.Contains("StyleLines") && !toneSrc.Contains("FeedbackLines")
                && !toneSrc.Contains("Reserved") && !toneSrc.Contains("Warm") && !toneSrc.Contains("Direct"));

            // A2. PolicyKeys 删了 AiTone / AiUnderstanding，但人设键还在。
            Check("FT-04 PolicyKeys 不再有 AiTone / AiUnderstanding；AiPersona 仍是 ai.persona",
                typeof(PolicyKeys).GetField("AiTone") is null
                && typeof(PolicyKeys).GetField("AiUnderstanding") is null
                && typeof(PolicyKeys).GetField("AiPersona") is not null
                && PolicyKeys.AiPersona == "ai.persona");

            var policySrc = Read(Path.Combine("DayManager.Data", "Modules", "Settings", "PolicyRepository.cs"));
            Check("FT-05 PolicyRepository 源码无 AiTone / AiUnderstanding（旧行留库不读）",
                !policySrc.Contains("AiTone") && !policySrc.Contains("AiUnderstanding")
                && !policySrc.Contains("\"ai.tone\"") && !policySrc.Contains("\"ai.understanding\"")
                && policySrc.Contains("public const string AiPersona = \"ai.persona\";")
                && policySrc.Contains("AiHighImpactAllowed"));

            // A3. FriendPrompt 签名：2026-12-22 删 tone/understanding 两参后 4 参；2026-12-23 记忆轮加了可选摘要第 5 参（旧 4 参调用照旧可用）。
            var build = typeof(FriendPrompt).GetMethod("Build", BindingFlags.Public | BindingFlags.Static);
            var ps = build?.GetParameters() ?? Array.Empty<ParameterInfo>();
            Check("FT-06 FriendPrompt.Build 签名 = (persona, day, now, dayStartHour, memorySummary = null)：前 4 参不变，第 5 参可选记忆摘要",
                build is not null && ps.Length == 5
                && ps[0].ParameterType == typeof(string) && ps[0].Name == "persona"
                && ps[1].ParameterType == typeof(DateOnly) && ps[1].Name == "day"
                && ps[2].ParameterType == typeof(DateTimeOffset) && ps[2].Name == "now"
                && ps[3].ParameterType == typeof(int) && ps[3].Name == "dayStartHour"
                && ps[4].ParameterType == typeof(string) && ps[4].Name == "memorySummary" && ps[4].IsOptional,
                string.Join(", ", ps.Select(p => $"{p.ParameterType.Name} {p.Name}")));

            var day = new DateOnly(2026, 12, 22);
            var now = new DateTimeOffset(2026, 12, 22, 21, 30, 0, TimeSpan.FromHours(8));
            var plain = FriendPrompt.Build(null, day, now, 4);                 // 没人设（旧调用会少两个参数）
            var blankPersona = FriendPrompt.Build("   \n ", day, now, 4);      // 空白人设 = 没人设
            var persona = "像个一起熬夜的朋友；别叫我加油。答完事再说一句做完了哪件。";
            var full = FriendPrompt.Build(persona, day, now, 4);
            var otherDay = FriendPrompt.Build(null, new DateOnly(2026, 12, 20), now, 4);
            var schema = FriendPrompt.BuildToolSchema();

            Check("FT-07 没人设仍有默认风格段；空白人设同样落到默认段",
                plain.Contains("他没写人设：按默认风格来")
                && blankPersona.Contains("他没写人设：按默认风格来")
                && plain.Contains("【人设】"));

            Check("FT-08 有人设照旧：人设原文进提示词，不再出现「没写人设」默认段",
                full.Contains(persona) && full.Contains("用户写的人设开始") && full.Contains("用户写的人设结束")
                && !full.Contains("他没写人设：按默认风格来"));

            Check("FT-09 薄提示词无【语气】、无手写印象段；人设 / 底线 / 现在 / 输出格式仍在",
                !plain.Contains("【语气】") && !full.Contains("【语气】")
                && !plain.Contains("【他对你的理解") && !full.Contains("【他对你的理解")
                && !plain.Contains("他对你的理解") && !full.Contains("他对你的理解")
                && plain.Contains("【底线") && plain.Contains("【现在】") && plain.Contains("【输出格式】")
                && plain.Contains("尊重停止") && plain.Contains("聊天是聊天"));

            Check("FT-10 没人设 / 500 字人设都不超过 100 行；【现在】跟随 day / now / dayStartHour（不读系统钟）",
                plain.Split('\n').Length <= 100 && full.Split('\n').Length <= 100
                && plain.Contains("【现在】2026-12-22") && plain.Contains("现在 21:30") && plain.Contains("日界 4 点")
                && otherDay.Contains("【现在】2026-12-20") && !otherDay.Contains("现在 21:30")
                && FriendPrompt.Build(null, day, now, 5).Contains("日界 5 点"));

            Check("FT-11 BuildToolSchema（注册表生成）：核心工具 ≥18 个（含 update_memory 与 recall_memory）",
                schema.Contains("- recall_memory：") && schema.Contains("- query_items：")
                && schema.Contains("- query_goals：") && schema.Contains("- create_goal：")
                && schema.Contains("- update_memory：") && schema.Contains("- save_memory：")
                && schema.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)) >= 18,
                schema.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)).ToString());

            var friendSrc = Read(Path.Combine("DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));
            Check("FT-12 FriendPrompt 源码：新签名无 tone/understanding 参数，无【语气】/【他对你的理解】注入，仍保留默认风格段",
                friendSrc.Contains("Build(\n        string? persona,\n        DateOnly day,\n        DateTimeOffset now,\n        int dayStartHour,\n        string? memorySummary = null)")
                && !friendSrc.Contains("string tone") && !friendSrc.Contains("string? understanding")
                && !friendSrc.Contains("【语气】") && !friendSrc.Contains("【他对你的理解")
                && friendSrc.Contains("他没写人设：按默认风格来")
                && friendSrc.Contains("AiTone.NormalizePersona(persona)"));

            // A4. AgentPromptBuilder：读人设 + 日界 + 记忆摘要；schema 走注入的注册表。
            var pbSrc = Read(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentPromptBuilder.cs"));
            Check("FT-13 AgentPromptBuilder 不再读语气/手写印象；调 FriendPrompt.Build(..., summary)；schema 走 ToolRegistry.BuildSchema",
                pbSrc.Contains("GetRawAsync(PolicyKeys.AiPersona, ct)")
                && pbSrc.Contains("FriendPrompt.Build(persona, day, now, dayStartHour, summary)")
                && pbSrc.Contains("PolicyKeys.AiMemorySummary")
                && pbSrc.Contains("_tools.BuildSchema()")
                && !pbSrc.Contains("FriendPrompt.BuildToolSchema()")
                && !pbSrc.Contains("AiTone") && !pbSrc.Contains("PolicyKeys.AiTone")
                && !pbSrc.Contains("AiUnderstanding") && !pbSrc.Contains("PolicyKeys.AiUnderstanding")
                && !pbSrc.Contains("ai.tone") && !pbSrc.Contains("ai.understanding"));

            // A5. ProactiveService（已收起，但必须编译且不碰旧语气/理解）。
            var proactiveFiles = src is null
                ? Array.Empty<string>()
                : Directory.GetFiles(Path.Combine(src, "DayManager.Api", "Modules", "Proactive"), "ProactiveService*.cs");
            var proactiveJoined = string.Join("\n", proactiveFiles.Select(File.ReadAllText));
            var proactiveHelpers = Read(Path.Combine("DayManager.Api", "Modules", "Proactive", "ProactiveService.Helpers.cs"));
            Check("FT-14 ProactiveService*.cs 不再碰 AiTone / ai.tone / AiUnderstanding；人设与底线段保留",
                proactiveJoined.Length > 0
                && !proactiveJoined.Contains("AiTone") && !proactiveJoined.Contains("PolicyKeys.AiTone")
                && !proactiveJoined.Contains("ai.tone") && !proactiveJoined.Contains("StyleLines")
                && !proactiveJoined.Contains("FeedbackLines")
                && !proactiveJoined.Contains("AiUnderstanding") && !proactiveJoined.Contains("ai.understanding")
                && proactiveHelpers.Contains("PolicyKeys.AiPersona")
                && proactiveHelpers.Contains("【他给你的设定")
                && proactiveHelpers.Contains("不许挖苦"));

            // A6. 设置页 / ViewModel：三选与旧读写全删，人设与头像保留。
            var settingsXaml = Read(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml"));
            var settingsVm = Read(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.cs"));
            var settingsProfile = Read(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Profile.cs"));
            var settingsCs = Read(Path.Combine("DayManager.App", "Modules", "Settings", "SettingsPage.xaml.cs"));

            Check("FT-15 SettingsPage.xaml 无语气三选 / ToneHint / IsTone* / RadioButton；保留人设 Editor、字数、头像、即时生效",
                !settingsXaml.Contains("IsToneReserved") && !settingsXaml.Contains("IsToneWarm")
                && !settingsXaml.Contains("IsToneDirect") && !settingsXaml.Contains("ToneHint")
                && !settingsXaml.Contains("GroupName=\"AiTone\"") && !settingsXaml.Contains("RadioButton")
                && settingsXaml.Contains("Text=\"{Binding AiPersona}\"")
                && settingsXaml.Contains("MaxLength=\"500\"")
                && settingsXaml.Contains("PersonaCountText")
                && settingsXaml.Contains("OnPersonaUnfocused")
                && settingsXaml.Contains("改完下一句就生效。")
                && settingsXaml.Contains("PickAiAvatarCommand") && settingsXaml.Contains("ClearAiAvatarCommand")
                && settingsXaml.Contains("PickMyAvatarCommand") && settingsXaml.Contains("ClearMyAvatarCommand")
                && settingsXaml.Contains("Text=\"AI 怎么说话、长什么样\""));

            Check("FT-16 SettingsViewModel 不再有 IsTone* / ToneHint / ToneText / OnTonePicked / ai.tone 读写；人设保存保留",
                !settingsVm.Contains("IsTone") && !settingsVm.Contains("ToneHint") && !settingsVm.Contains("ToneText")
                && !settingsVm.Contains("CurrentTone") && !settingsVm.Contains("OnTonePicked")
                && !settingsVm.Contains("SelectToneOnly") && !settingsVm.Contains("_suppressToneApply")
                && !settingsVm.Contains("PolicyKeys.AiTone") && !settingsVm.Contains("AiTone.Parse")
                && !settingsVm.Contains("AiTone.Warm") && !settingsVm.Contains("AiTone.Direct")
                && !settingsVm.Contains("AiTone.Reserved") && !settingsVm.Contains("ai.tone")
                && settingsVm.Contains("AiPersona") && settingsVm.Contains("PersonaCountText")
                && settingsVm.Contains("SavePersonaAsync") && settingsVm.Contains("PolicyKeys.AiPersona")
                && settingsVm.Contains("AiTone.NormalizePersona") && settingsVm.Contains("AiTone.MaxPersonaLength"));

            Check("FT-17 SettingsPage.xaml.cs 删 OnUnderstandingUnfocused；人设失焦保存仍在",
                !settingsCs.Contains("OnUnderstandingUnfocused") && !settingsCs.Contains("SaveUnderstanding")
                && settingsCs.Contains("OnPersonaUnfocused") && settingsCs.Contains("SavePersonaCommand"));

            // ==================== C（源码部分）. 删「AI 对你的理解」 ====================
            Check("FT-18 设置页无「AI 对你的理解」卡 / 旧文案 / 绑定 / 失焦处理",
                !settingsXaml.Contains("AI 对你的理解") && !settingsXaml.Contains("它对你的印象")
                && !settingsXaml.Contains("AiUnderstanding") && !settingsXaml.Contains("OnUnderstandingUnfocused")
                && !settingsVm.Contains("AiUnderstanding") && !settingsVm.Contains("SaveUnderstanding")
                && !settingsVm.Contains("QueueUnderstandingSave")
                && !settingsProfile.Contains("AiUnderstanding") && !settingsProfile.Contains("QueueUnderstandingSave")
                && !settingsProfile.Contains("SaveUnderstanding") && !settingsProfile.Contains("_understandingSaveCts")
                && !settingsProfile.Contains("OnAiUnderstandingChanged"));

            Check("FT-19 SettingsViewModel.Profile.cs 头像代码保留（两边换图 / 恢复默认 / HasCustom*）",
                settingsProfile.Contains("PickAiAvatarAsync") && settingsProfile.Contains("ClearAiAvatar")
                && settingsProfile.Contains("PickMyAvatarAsync") && settingsProfile.Contains("ClearMyAvatar")
                && settingsProfile.Contains("HasCustomAiAvatar") && settingsProfile.Contains("HasCustomMyAvatar")
                && settingsProfile.Contains("AiAvatar") && settingsProfile.Contains("MyAvatar"));
        }

        // ==================== B. 删联网搜索密钥 + 死代码 ====================
        {
            Check("FT-20 搜索死代码三个文件已删（WebSearchService / SearchOptions / SearchResults）",
                src is not null
            && !File.Exists(SrcPath(Path.Combine("DayManager.Api", "Modules", "Chat", "WebSearchService.cs")))
            && !File.Exists(SrcPath(Path.Combine("DayManager.Api", "Options", "SearchOptions.cs")))
            && !File.Exists(SrcPath(Path.Combine("DayManager.Core", "Modules", "Chat", "SearchResults.cs"))));

            var apiProgram = Read(Path.Combine("DayManager.Api", "Program.cs"));
            Check("FT-21 Api Program.cs 不再注册 WebSearchService / SearchOptions；AI 配置与提示词构建仍注册",
                !apiProgram.Contains("WebSearchService") && !apiProgram.Contains("SearchOptions")
                && !apiProgram.Contains("SearchResults") && !apiProgram.Contains("SearchApiKey")
                && apiProgram.Contains("Configure<AiOptions>")
                && apiProgram.Contains("AddSingleton<AgentPromptBuilder>")
                && apiProgram.Contains("AddSingleton<AiProxy>"));

            var appJson = Read(Path.Combine("DayManager.Api", "appsettings.json"));
            var exampleJson = Read(Path.Combine("DayManager.Api", "appsettings.Local.example.json"));
            var appJsonOk = appJson.Length > 0 && exampleJson.Length > 0;
            var appHasNoSearch = false;
            var appHasAi = false;
            var exampleHasNoSearch = false;
            var exampleHasAi = false;
            if (appJsonOk)
            {
                try
                {
                    using var d1 = JsonDocument.Parse(appJson);
                    appHasNoSearch = !d1.RootElement.TryGetProperty("Search", out _);
                    appHasAi = d1.RootElement.TryGetProperty("Ai", out _);
                    using var d2 = JsonDocument.Parse(exampleJson);
                    exampleHasNoSearch = !d2.RootElement.TryGetProperty("Search", out _);
                    exampleHasAi = d2.RootElement.TryGetProperty("Ai", out _);
                }
                catch (JsonException)
                {
                    // 解析失败 → 下面断言直接失败。
                }
            }
            Check("FT-22 appsettings.json / appsettings.Local.example.json 是合法 JSON、无 Search 段、保留 Ai / Auth 段",
                appJsonOk && appHasNoSearch && appHasAi && exampleHasNoSearch && exampleHasAi
                && !appJson.Contains("\"Search\"") && !exampleJson.Contains("\"Search\"")
                && appJson.Contains("\"Auth\"") && exampleJson.Contains("\"Auth\"")
                && !appJson.Contains("SearchApiKey") && !exampleJson.Contains("SearchApiKey"));

            var chatReq = Read(Path.Combine("DayManager.Api", "Models", "ChatRequest.cs"));
            var chatReqJson = string.Empty;
            try
            {
                chatReqJson = JsonSerializer.Serialize(
                    new DayManager.Api.Models.ChatRequest
                    {
                        Ai = new DayManager.Api.Models.AiOverride { ApiKey = "sk-test", Model = "deepseek-flash" }
                    },
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            }
            catch (Exception ex)
            {
                chatReqJson = "serialize-failed: " + ex.Message;
            }
            Check("FT-23 ChatRequest / AiOverride 无 SearchApiKey；请求 JSON 不含 searchApiKey，仍带 apiKey/baseUrl/model",
                typeof(DayManager.Api.Models.AiOverride).GetProperty("SearchApiKey") is null
                && !chatReq.Contains("SearchApiKey") && !chatReq.Contains("searchApiKey")
                && chatReqJson.Contains("\"apiKey\"") && chatReqJson.Contains("\"model\"")
                && !chatReqJson.Contains("searchApiKey")
                && typeof(DayManager.Api.Models.AiOverride).GetProperty("ApiKey") is not null
                && typeof(DayManager.Api.Models.AiOverride).GetProperty("BaseUrl") is not null
                && typeof(DayManager.Api.Models.AiOverride).GetProperty("Model") is not null);

            var aiSettings = Read(Path.Combine("DayManager.App", "Modules", "Settings", "AiSettings.cs"));
            Check("FT-24 AiSettings 无 SearchApiKey / HasSearchKey / ai.searchKey；聊天密钥 / 地址 / 模型读写保留",
                !aiSettings.Contains("SearchApiKey") && !aiSettings.Contains("HasSearchKey")
                && !aiSettings.Contains("KeySearchKey") && !aiSettings.Contains("ai.searchKey")
                && aiSettings.Contains("ai.apiKey") && aiSettings.Contains("ai.baseUrl") && aiSettings.Contains("ai.model")
                && aiSettings.Contains("HasKey") && aiSettings.Contains("DefaultBaseUrl") && aiSettings.Contains("DefaultModel")
                && aiSettings.Contains("public static AiSettings Load()") && aiSettings.Contains("public void Save()"));

            var apiClient = Read(Path.Combine("DayManager.App", "Infrastructure", "ApiClient.cs"));
            Check("FT-25 ApiClient 请求 payload 不再放 searchApiKey；apiKey / baseUrl / model 仍在",
                !apiClient.Contains("SearchApiKey") && !apiClient.Contains("searchApiKey") && !apiClient.Contains("SearchKey")
                && apiClient.Contains("apiKey = _ai.ApiKey")
                && apiClient.Contains("baseUrl = string.IsNullOrWhiteSpace(_ai.BaseUrl)")
                && apiClient.Contains("model = string.IsNullOrWhiteSpace(_ai.Model)"));

            // 全仓 grep 断言（只扫 src，排除 bin/obj；.cs / .xaml / .json）。
            var allSrcText = new List<(string Path, string Text)>();
            if (src is not null)
            {
                foreach (var file in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    if (ext is not (".cs" or ".xaml" or ".json")) continue;
                    var rel = Path.GetRelativePath(src, file);
                    if (rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                        || rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    allSrcText.Add((rel, File.ReadAllText(file)));
                }
            }

            var forbiddenSearch = new[]
            {
                "SearchApiKey", "searchApiKey", "ai.searchKey", "WebSearchService", "SearchOptions",
                "SearchKeyInput", "HasSearchKey", "KeySearchKey", "DayManager.Core.Ai.SearchResults",
                "SearchResults.Format", "SearchResults.FormatDeepseek", "SearchResults.FormatBocha"
            };
            var hits = new List<string>();
            foreach (var (path, text) in allSrcText)
            {
                foreach (var token in forbiddenSearch)
                {
                    if (text.Contains(token, StringComparison.Ordinal))
                    {
                        hits.Add($"{path}:{token}");
                    }
                }
            }
            // 说明：MainViewModel.SearchResults 是清单页内的条目筛选（与联网搜索无关），不在此列。
            // appsettings.Local.json 是用户本机文件（不动、可能还留着 Search 段），跳过。
            hits = hits.Where(h => !h.EndsWith("appsettings.Local.json:", StringComparison.Ordinal)).ToList();
            Check("FT-26 全仓 src grep：SearchApiKey / ai.searchKey / WebSearchService / SearchOptions / 搜索 SearchResults 零残留",
                src is not null && allSrcText.Count > 0 && hits.Count == 0,
                hits.Count == 0 ? null : string.Join("; ", hits.Take(8)));

            Check("FT-27 三个删除文件不在任何 .csproj / 源文件里被引用（除注释说明）",
                src is not null
                && !allSrcText.Any(x => x.Text.Contains("WebSearchService.cs") || x.Text.Contains("SearchOptions.cs")
                    || x.Text.Contains("SearchResults.cs")));
        }

        // ==================== C. 记忆卡：标题「记忆」+ 常显「＋ 添一条」 ====================
        {
            var meXaml = Read(Path.Combine("DayManager.App", "Modules", "Memory", "MePage.xaml"));
            var meCommands = Read(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Commands.cs"));
            var meLoad = Read(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.Load.cs"));
            var meVm = Read(Path.Combine("DayManager.App", "Modules", "Memory", "MeViewModel.cs"));

            Check("FT-28 MePage 记忆卡：标题「记忆」、说明保留、旧标题「它记的你」已删",
                meXaml.Contains("Text=\"记忆\"")
                && meXaml.Contains("记错了就改，不想留就删。")
                && !meXaml.Contains("它记的你") && !meXaml.Contains("Text=\"AI 记忆\"")
                && !meXaml.Contains("Text=\"现在提炼\"") && !meXaml.Contains("DistillNowCommand")
                && meXaml.Contains("Text=\"我设过的规矩\""));

            Check("FT-29 空态文案 = 「还没有记忆。跟它说一句『记住…』，或者自己添一条。」",
                meXaml.Contains("Text=\"还没有记忆。跟它说一句『记住…』，或者自己添一条。\"")
                && !meXaml.Contains("它才会记下来"));

            var addAt = meXaml.IndexOf("Text=\"＋ 添一条\"", StringComparison.Ordinal);
            var addEnd = addAt < 0 ? -1 : meXaml.IndexOf("/>", addAt, StringComparison.Ordinal);
            var addTag = addAt < 0 || addEnd < 0 ? string.Empty : meXaml.Substring(addAt, addEnd - addAt);
            Check("FT-30 「＋ 添一条」按钮存在、绑定 AddMemoryCommand、无 IsVisible（空态也显示）",
                addAt >= 0 && addTag.Contains("Path=AddMemoryCommand") && !addTag.Contains("IsVisible")
                && meXaml.IndexOf("Text=\"＋ 添一条\"", StringComparison.Ordinal) == meXaml.LastIndexOf("Text=\"＋ 添一条\"", StringComparison.Ordinal)
                && meXaml.Contains("AncestorType={x:Type vm:MeViewModel}")
                && meXaml.Contains("IsVisible=\"{Binding HasNoMemories}\"")
                && meXaml.Contains("IsVisible=\"{Binding HasMemories}\""));

            Check("FT-31 记忆「改」「删」入口保持原样；2026-12-23 起三块各自折叠（MemoryGroups / ToggleText / HasMore / ToggleMemoryGroupCommand）+ 顶部只读摘要",
                meXaml.Contains("Path=EditMemoryCommand") && meXaml.Contains("Path=DeleteMemoryCommand")
                && meXaml.Contains("BindableLayout.ItemsSource=\"{Binding MemoryGroups}\"")
                && meXaml.Contains("x:DataType=\"vm:MemoryGroup\"")
                && meXaml.Contains("Text=\"{Binding ToggleText}\"")
                && meXaml.Contains("IsVisible=\"{Binding HasMore}\"")
                && meXaml.Contains("Path=ToggleMemoryGroupCommand")
                && meXaml.Contains("ToolTipProperties.Text=\"{Binding Reason}\"")
                && !meXaml.Contains("VisibleMemories") && !meXaml.Contains("ToggleMemoriesCommand")
                && meXaml.Contains("它现在眼里的你") && meXaml.Contains("Text=\"{Binding SummaryText}\"")
                && meXaml.Contains("IsVisible=\"{Binding HasSummary}\""));

            Check("FT-32 MeViewModel.Commands 有 AddMemoryAsync + [RelayCommand]（生成 AddMemoryCommand）；prompt 标题/提示/按钮/200 字",
                meCommands.Contains("[RelayCommand]")
                && meCommands.Contains("private async Task AddMemoryAsync()")
                && meCommands.Contains("\"添一条记忆\"")
                && meCommands.Contains("\"记一句关于你的事实。比如：我是夜猫子，晚上效率高。\"")
                && meCommands.Contains("accept: \"保存\"") && meCommands.Contains("cancel: \"取消\"")
                && meCommands.Contains("maxLength: MemoryMaxLength")
                && meCommands.Contains("private const int MemoryMaxLength = 200;")
                && meCommands.Contains("placeholder: \"…\""));

            Check("FT-33 AddMemoryAsync 口径：先选主体（记在哪一块）/ 取消不存 / Trim / 空不存 / AddAsync(..., subject) / 刷新列表 + 摘要",
                meCommands.Contains("if (raw is null)")
                && meCommands.Contains("var content = raw.Trim();")
                && meCommands.Contains("if (content.Length == 0)")
                && meCommands.Contains("记在哪一块？")
                && meCommands.Contains("await _memories.AddAsync(content, \"你自己写的\", subject: subject.Value);")
                && meCommands.Contains("await LoadMemoriesAsync();")
                && meCommands.Contains("RefreshMemorySummaryAsync")
                && !meCommands.Contains("_actionLogs") && !meCommands.Contains("ActionLogRepository")
                && !meCommands.Contains("LogBatchAsync") && !meCommands.Contains("LogAsync"));

            Check("FT-34 改记忆也加了 200 字上限；删 / 改 / 折叠原有行为不变",
                meCommands.Contains("initialValue: memory.Content, maxLength: MemoryMaxLength")
                && meCommands.Contains("await _memories.UpdateAsync(memory.Id, newContent, memory.Reason")
                && meCommands.Contains("await _memories.DeleteAsync(memory.Id);")
                && meCommands.Contains("AddMemoryExclusionAsync")
                && meCommands.Contains("删掉这条记忆？") && meCommands.Contains("\"只删这条\"") && meCommands.Contains("\"以后别再记这类\"")
                && meCommands.Contains("private async Task EditMemoryAsync(AiMemory memory)")
                && meCommands.Contains("private async Task DeleteMemoryAsync(AiMemory memory)"));

            Check("FT-35 加载侧：GetAllAsync（展开全部能看到 72 条）→ 最新在前；每块折叠默认 5 条；摘要读缓存 + 后台刷新；HasMemories 随加载更新",
                meLoad.Contains("await _memories.GetAllAsync();")
                && !meLoad.Contains("await _memories.GetRecentAsync(50)")
                && meLoad.Contains("HasMemories = Memories.Count > 0;")
                && meLoad.Contains("HasNoMemories = !HasMemories;")
                && meLoad.Contains("RebuildMemoryGroups();")
                && meLoad.Contains("private const int CollapsedCount = 5;")
                && meLoad.Contains("LoadSummaryFromCacheAsync()")
                && meLoad.Contains("RefreshMemorySummaryAsync()"));

            Check("FT-36 MeViewModel 旧词清理（注释已改叫记忆）；不新加 ActionLog / AI 工具 / 新字段",
                !meVm.Contains("它记的你") && !meLoad.Contains("它记的你")
                && !meCommands.Contains("它记的你")
                && !meCommands.Contains("RelatedItemId") && !meCommands.Contains("new AiMemory"));

            // ---------- 真 MemoryRepository 临时库：Add → GetRecent 最前 → Update → Delete；GetAllAsync 是 recall_memory 源 ----------
            var dbFile = Path.Combine(Path.GetTempPath(), $"dm-smoke-featuretrim-{Guid.NewGuid():N}.db");
            try
            {
                var factory = new global::TestFactory(dbFile);
                using (var db = factory.CreateDbContext())
                {
                    db.Database.EnsureCreated();
                }

                var repo = new MemoryRepository(factory);
                var earlier = repo.AddAsync("我早上效率高", "你自己写的").GetAwaiter().GetResult();
                Thread.Sleep(25);
                var added = repo.AddAsync("我是夜猫子，晚上效率高", "你自己写的").GetAwaiter().GetResult();

                var recent = repo.GetRecentAsync(50).GetAwaiter().GetResult();
                Check("FT-37 真临时库：AddAsync(content, \"你自己写的\") 后 GetRecentAsync 最前就是刚添的那条，reason 原样",
                    recent.Count == 2 && recent[0].Id == added.Id
                    && recent[0].Content == "我是夜猫子，晚上效率高" && recent[0].Reason == "你自己写的"
                    && recent[1].Id == earlier.Id,
                    $"count={recent.Count}; first={(recent.Count > 0 ? recent[0].Content : "(空)")}");

                Check("FT-38 真临时库：recall_memory 的数据源 GetAllAsync 能查到刚添的记忆（软删过滤后仍在）",
                    repo.GetAllAsync().GetAwaiter().GetResult().Any(m => m.Id == added.Id && m.Content == "我是夜猫子，晚上效率高"));

                // 折叠默认只显示前 5 条：再添 5 条，最新仍在 GetRecent 的前 5 里（MeViewModel 的 VisibleMemories 取 Memories[0..5)）。
                for (var i = 1; i <= 5; i++)
                {
                    Thread.Sleep(15);
                    repo.AddAsync($"后来添的第 {i} 条", "你自己写的").GetAwaiter().GetResult();
                }
                var top = repo.GetRecentAsync(50).GetAwaiter().GetResult();
                Check("FT-39 真临时库：共 7 条时 GetRecentAsync(50) 最新在前；前 5 条（折叠可见）含最新一条，不含最早那条",
                    top.Count == 7 && top[0].Content == "后来添的第 5 条"
                    && top.Take(5).Any(m => m.Content == "后来添的第 5 条")
                    && top.Take(5).All(m => m.Id != earlier.Id)
                    && top[6].Id == earlier.Id,
                    $"count={top.Count}; first={top[0].Content}");

                var updated = repo.UpdateAsync(added.Id, "我是夜猫子，晚上效率更高", "你自己写的").GetAwaiter().GetResult();
                var afterUpdate = repo.GetAllAsync().GetAwaiter().GetResult().FirstOrDefault(m => m.Id == added.Id);
                Check("FT-40 真临时库：UpdateAsync 改内容、保留 reason；GetRecent 也反映新内容",
                    updated && afterUpdate is not null && afterUpdate.Content == "我是夜猫子，晚上效率更高"
                    && afterUpdate.Reason == "你自己写的"
                    && repo.GetRecentAsync(50).GetAwaiter().GetResult().Any(m => m.Id == added.Id && m.Content == "我是夜猫子，晚上效率更高"));

                var deleted = repo.DeleteAsync(added.Id).GetAwaiter().GetResult();
                var afterDelete = repo.GetAllAsync().GetAwaiter().GetResult();
                Check("FT-41 真临时库：DeleteAsync 软删后 GetAllAsync / GetRecentAsync 都查不到；其它记忆不受影响",
                    deleted && afterDelete.All(m => m.Id != added.Id)
                    && repo.GetRecentAsync(50).GetAwaiter().GetResult().All(m => m.Id != added.Id)
                    && afterDelete.Count == 6 && afterDelete.Any(m => m.Id == earlier.Id));
            }
            catch (Exception ex)
            {
                Check("FT-37..41 真 MemoryRepository 临时库行为", false,
                    $"{ex.GetType().Name}: {ex.Message} | db={dbFile} | {ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}");
            }
            finally
            {
                try { File.Delete(dbFile); } catch { }
            }
        }
    }

    /// <summary>从当前目录 / 程序目录往上找带 src/DayManager.App 的仓库根（与 Program.cs 的 FindSrcRoot 同口径）。</summary>
    private static string? FindSrcRoot()
    {
        var starts = new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        foreach (var start in starts)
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
}
