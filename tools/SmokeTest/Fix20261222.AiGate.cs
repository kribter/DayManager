// 2026-12-22 修稳单 · AiGate 包行为 / 纯函数测试（P1-B / P1-D1 / P1-D2 / P1-D3 / P2-4 / P2-5b / 未知 op 文案）。
//
// 由 lead 在 Program.cs 里调用：Fix20261222AiGate.Run(Check)。
// 不依赖真模型：用 ScriptedAi（假 HttpMessageHandler）接住 AiProxy，用临时 SQLite 库真跑 AgentService.ChatAsync。
// 也有一组 HighImpactConfirmGate 纯函数断言（不碰库、不碰网络）。
//
// 注意：这个文件同时被 scratch/fix-aigate/Probe 独立探针工程引用（同一份源码），
// 这样即使 SmokeTest/Program.cs 暂时被别的包改到编不过，本包也能先独立验证。

using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Options;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ApiChat = DayManager.Api.Models.ChatMessage;
using EntityChat = DayManager.Core.Entities.ChatMessage;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Goals;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Common;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.SmokeTest;

internal static class Fix20261222AiGate
{
    public static void Run(Action<string, bool, string?> check)
    {
        RunPure(check);
        RunSource(check);
        RunBehaviorAsync(check).GetAwaiter().GetResult();
    }

    // ==================================================================
    // 一、HighImpactConfirmGate 纯函数
    // ==================================================================

    private static void RunPure(Action<string, bool, string?> check)
    {
        void Check(string name, bool ok, string? detail = null) => check(name, ok, detail);

        // ---------- P1-D3：UserConfirmed 收紧无问号问句 / 宽判同意 ----------
        var newFalse = new[]
        {
            "你确定要删掉这条", "先确认一下删哪条", "我确认一下要删哪条", "你确定要删掉吗",
            "你确定删掉这条", "你确认删除这条", "先确认删除哪条"
        };
        var newFalseLeak = newFalse.Where(HighImpactConfirmGate.UserConfirmed).ToList();
        Check("P1-D3 无问号口语问句不再判同意（「你确定要删掉这条」「先确认一下删哪条」「我确认一下要删哪条」）",
            newFalseLeak.Count == 0, string.Join(" | ", newFalseLeak));

        var newTrue = new[]
        {
            "确认删除", "好的，删掉", "同意删除", "没问题，删吧", "可以删", "好，删掉", "确定删除",
            "确认移除", "删掉吧", "删了吧", "那就删", "嗯，确认删除", "行，删了吧", "确认，删掉",
            "我确定删除", "确定删掉这条", "确认删除这条"
        };
        var newTrueMiss = newTrue.Where(t => !HighImpactConfirmGate.UserConfirmed(t)).ToList();
        Check("P1-D3 短同意 / 固定同意短语仍判 true（确认删除 / 好的，删掉 / 同意删除 / 没问题，删吧 / 可以删…）",
            newTrueMiss.Count == 0, string.Join(" | ", newTrueMiss));

        // 旧 17 句否定 / 问句 / 只是提要求 + 旧 14 句短同意（P1-2 的既有用例，不能回归）。
        var oldFalse = new[]
        {
            "确定要删吗？", "删掉？", "可以删吗？", "你确定要删掉这条吗", "我没同意删除", "我还没确认要删",
            "不要删", "别删了", "算了", "先不删", "取消", "不同意", "帮我删掉这条", "确认一下是哪一条？",
            "再想想", "", "   ", "确认一下是哪一条", "不用了", "留着吧", "暂不", "先不删", "不要删了"
        };
        var oldFalseLeak = oldFalse.Where(HighImpactConfirmGate.UserConfirmed).ToList();
        Check("P1-D3 旧 17 句否定 / 问句 / 提要求仍判 false（不回归）",
            oldFalseLeak.Count == 0, string.Join(" | ", oldFalseLeak));

        var oldTrue = new[]
        {
            "确认", "确定", "删吧", "好", "好的", "可以", "嗯嗯", "确认删除", "同意删除", "那就删吧", "OK",
            "好的，删吧", "没问题", "没问题，删吧", "删了吧", "删掉吧", "删", "删掉", "删除", "我确认", "我同意", "准了"
        };
        var oldTrueMiss = oldTrue.Where(t => !HighImpactConfirmGate.UserConfirmed(t)).ToList();
        Check("P1-D3 旧 14 句短同意仍判 true（不回归）",
            oldTrueMiss.Count == 0, string.Join(" | ", oldTrueMiss));

        // IsQuestion 补的口语问法。
        var oralQuestions = new[] { "你确定要删掉这条", "先确认一下删哪条", "我确认一下要删哪条", "是不是要删掉它", "要删哪一条" };
        var oralMiss = oralQuestions.Where(t => !HighImpactConfirmGate.IsQuestion(t)).ToList();
        Check("P1-D3 IsQuestion 补口语问法（是不是 / 先确认 / 确认一下 / 确定要 / 要删哪 / 删哪）",
            oralMiss.Count == 0, string.Join(" | ", oralMiss));
        Check("P1-D3 明确同意句不被 IsQuestion 误伤（确认删除 / 好的，删掉 / 同意删除）",
            !HighImpactConfirmGate.IsQuestion("确认删除") && !HighImpactConfirmGate.IsQuestion("好的，删掉")
            && !HighImpactConfirmGate.IsQuestion("同意删除"));

        // ---------- P1-D1：上一轮删除问句收紧（陈述 / 已删句不算） ----------
        var askTrue = new[]
        {
            "确定要删掉「买猫粮」这条吗？", "确定要删掉买猫粮吗？", "要删掉「买猫粮」吗？",
            "要不要删掉「买猫粮」？", "要不要把「买猫粮」删掉？", "我可以删掉「买猫粮」吗？",
            "要我帮你删掉「买猫粮」吗？", "帮我删掉「买猫粮」吗？", "删除「买猫粮」这条记录吗？",
            "是否删除「买猫粮」？", "确认要删掉「买猫粮」吗？", "「买猫粮」删掉吗？", "删不删「买猫粮」？",
            "你确定要删掉「买猫粮」这条吗？"
        };
        var askTrueMiss = askTrue.Where(t => !AskedText(t)).ToList();
        Check("P1-D1 收紧后的删除确认问句 → WasAskedInPreviousTurn true（确定要删…吗 / 要不要把…删掉 / 我可以删…吗 / 删掉吗…）",
            askTrueMiss.Count == 0, string.Join(" | ", askTrueMiss));

        var askFalse = new[]
        {
            "我帮你删了，还要继续吗？", "已经删掉了", "已经删掉了，还要继续吗？", "好的，已经删掉了。",
            "删掉了，还要继续吗？", "我帮你删掉了，还要继续吗？", "已经删了，还要继续吗？",
            "我帮你删了。还要继续吗？", "已经删掉了？", "已经删了吗？", "删掉了吗？", "删了吗？",
            "要我帮你记下来吗？", "确定要删掉「买猫粮」", "好的，我这就去删。", "已经删了它，还要继续吗？"
        };
        var askFalseLeak = askFalse.Where(AskedText).ToList();
        Check("P1-D1 陈述句 / 已删句不算问过（「我帮你删了，还要继续吗？」「已经删掉了」「删掉了吗？」…）",
            askFalseLeak.Count == 0, string.Join(" | ", askFalseLeak));

        // 旧 4 例（P1-2）：问句 true、陈述 false、别的问句 false、无 assistant false。
        var askH = Hist(("user", "把买猫粮删了"), ("assistant", "确定要删掉「买猫粮」这条吗？"), ("user", "确认"));
        var noAskStmt = Hist(("user", "把买猫粮删了"), ("assistant", "好的，已经删掉了。"), ("user", "确认"));
        var noAskOtherQ = Hist(("user", "记一下"), ("assistant", "要我帮你记下来吗？"), ("user", "好"));
        var noAskEmpty = Hist(("user", "确认"));
        Check("P1-D1 旧 4 例仍对：问句 true / 陈述 false / 别的问句 false / 无 assistant false / null false",
            HighImpactConfirmGate.WasAskedInPreviousTurn(askH)
            && !HighImpactConfirmGate.WasAskedInPreviousTurn(noAskStmt)
            && !HighImpactConfirmGate.WasAskedInPreviousTurn(noAskOtherQ)
            && !HighImpactConfirmGate.WasAskedInPreviousTurn(noAskEmpty)
            && !HighImpactConfirmGate.WasAskedInPreviousTurn(null));

        // GetPreviousDeleteQuestion 取到的是上一轮 assistant 的问句全文。
        var prevQ = HighImpactConfirmGate.GetPreviousDeleteQuestion(askH);
        Check("P1-D1 GetPreviousDeleteQuestion 取到上一轮问句全文；陈述 / 无 assistant → null",
            prevQ == "确定要删掉「买猫粮」这条吗？"
            && HighImpactConfirmGate.GetPreviousDeleteQuestion(noAskStmt) is null
            && HighImpactConfirmGate.GetPreviousDeleteQuestion(noAskEmpty) is null
            && HighImpactConfirmGate.GetPreviousDeleteQuestion(null) is null);

        // ---------- P1-D1：按目标名绑定 ----------
        var bindCases = new (string? Question, string? Target, bool Expected)[]
        {
            ("确定要删掉「买猫粮」吗？", "买猫粮", true),
            ("确定要删掉「买猫粮」吗？", "交报告", false),
            ("确定要删掉「给妈妈买猫粮」吗？", "给妈妈买猫粮", true),
            ("确定要删掉「给妈妈买」吗？", "给妈妈买猫粮", true),          // 名字前 4 字片段
            ("确定要删掉「买猫粮」吗？", "买猫粮（周末）", true),          // 第一个标点前的片段
            ("确定要删掉「买猫粮（周末）」吗？", "买猫粮（周末）", true),
            ("确定要删掉「买」吗？", "买猫粮", false),                    // 单字不命中长名字
            ("确定要删掉「买」吗？", "买", true),                          // 单字只认带引号的全名
            ("确定要删掉「买猫粮」吗？", "买", false),
            ("确定要删掉「买猫粮」吗？", "", false),
            ("确定要删掉「买猫粮」吗？", null, false),
            ("", "买猫粮", false),
            (null, "买猫粮", false)
        };
        var bindBad = bindCases.Where(c => HighImpactConfirmGate.MentionsTarget(c.Question, c.Target) != c.Expected)
            .Select(c => $"{c.Question}/{c.Target}≠{c.Expected}").ToList();
        Check("P1-D1 MentionsTarget：全名 / 前 4 字片段 / 第一个标点前片段命中；别的目标 / 单字 / 空 → false",
            bindBad.Count == 0, string.Join(" | ", bindBad));

        // 记忆内容用前 6 字片段（prefixLength=6）：只提 5 个字不算，6 个字起算。
        var memName = "我每天早上七点起床去跑步";
        Check("P1-D1 MentionsTarget：记忆内容按前 6 字片段核对（5 字不算，6 字起算）",
            HighImpactConfirmGate.MentionsTarget("确定要删掉关于「我每天早上七点起床」的记忆吗？", memName, 6)
            && HighImpactConfirmGate.MentionsTarget("确定要删掉关于「我每天早上」的记忆吗？", memName, 6) == false
            && HighImpactConfirmGate.MentionsTarget("确定要删掉关于「我每天早上」的记忆吗？", memName) == true);

        // WasAskedFor：问 A 的历史，对 A true、对 B false。
        Check("P1-D1 WasAskedFor：上一轮点名了谁，就只对谁 true",
            HighImpactConfirmGate.WasAskedFor(askH, "买猫粮")
            && !HighImpactConfirmGate.WasAskedFor(askH, "交报告")
            && !HighImpactConfirmGate.WasAskedFor(noAskStmt, "买猫粮")
            && !HighImpactConfirmGate.WasAskedFor(askH, null));
    }

    private static bool AskedText(string assistantText) =>
        HighImpactConfirmGate.WasAskedInPreviousTurn(Hist(("user", "把买猫粮删了"), ("assistant", assistantText), ("user", "确认")));

    // ==================================================================
    // 二、源码断言（Agent 侧 P2-5b / 未知 op 文案）
    // ==================================================================

    private static void RunSource(Action<string, bool, string?> check)
    {
        void Check(string name, bool ok, string? detail = null) => check(name, ok, detail);

        var src = FindSrcRoot();
        if (src is null)
        {
            Check("AiGate 源码断言：找到 src 根目录", false, "FindSrcRoot() 返回 null");
            return;
        }

        var agentSrc = string.Join(Environment.NewLine,
            Directory.GetFiles(Path.Combine(src, "DayManager.Api", "Modules", "Chat"), "AgentService*.cs")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(File.ReadAllText));

        Check("P2-5b Agent 侧：batchId 只取实际返回的 batch（writeBatch / goalBatch），不拿 sharedBatch 顶上",
            agentSrc.Contains("batchId = writeBatch;")
            && !agentSrc.Contains("batchId = writeBatch ?? batchId")
            && !agentSrc.Contains("batchId = writeBatch ?? sharedBatch")
            && agentSrc.Contains("batchId = goalBatch ?? batchId;"));

        var autoPos = agentSrc.IndexOf("LogNextStepAutoCompletedAsync(", StringComparison.Ordinal);
        var autoTail = autoPos < 0 ? string.Empty : agentSrc.Substring(autoPos, Math.Min(260, agentSrc.Length - autoPos));
        Check("P2-5b Agent 侧：自动推进目标只传已实际存在的 batchId（不再拿 sharedBatch 当候选复活幽灵批）",
            autoPos > 0 && autoTail.Contains("ct, batchId);") && !autoTail.Contains("batchId ?? sharedBatch"));

        // 未知 op：用户短句进 Detail，工具清单进 ModelDetail。
        var unknownPos = agentSrc.IndexOf("不认识这个操作「{op}」，这次没有执行。", StringComparison.Ordinal);
        var unknownTail = unknownPos < 0 ? string.Empty : agentSrc.Substring(unknownPos, Math.Min(700, agentSrc.Length - unknownPos));
        Check("P1-F Agent 侧：未知 op 的 Detail 只有用户短句，工具清单（注册表 KnownOpsForError）进 ModelDetail",
            unknownPos > 0
            && unknownTail.Contains("$\"不认识这个操作「{op}」。可用的工具只有：{_registry.KnownOpsForError()}。\""));
    }

    private static string? FindSrcRoot()
    {
        foreach (var root in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(root);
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

    // ==================================================================
    // 三、AgentService 行为（假模型 + 临时 SQLite 库，真跑 ChatAsync）
    // ==================================================================

    private static async Task RunBehaviorAsync(Action<string, bool, string?> check)
    {
        void Check(string name, bool ok, string? detail = null) => check(name, ok, detail);

        var today = new DateOnly(2026, 12, 22);

        // ---------- P1-B：读后说「我帮你查了」不再多一轮；没读照删 ----------
        {
            await using var h = await Harness.CreateAsync();
            h.Ai.Reply("我看看。", new { op = "query_items", date = "2026-12-22" });
            h.Ai.Reply("我帮你查了，今天两件事。");
            var r = await SendAsync(h, U("今天有什么事？"));
            Check("P1-B 假模型行为：先 query → 最终答「我帮你查了，今天两件事。」→ 不再多一轮（2 次调用）、回复保留",
                h.Ai.Calls == 2 && r.Reply == "我帮你查了，今天两件事。" && r.Outcomes.Count == 0,
                $"calls={h.Ai.Calls} reply=「{r.Reply}」outcomes={r.Outcomes.Count}");
        }

        {
            await using var h = await Harness.CreateAsync();
            h.Ai.Reply("我帮你查了，今天两件事。");
            h.Ai.Reply("抱歉，我还没查，要我看一下今天的清单吗？");
            var r = await SendAsync(h, U("今天有什么事？"));
            Check("P1-B 反向：没读却说「我帮你查了」→ 仍触发补发重说（2 次调用），不保留原话",
                h.Ai.Calls == 2 && r.Reply.Contains("还没查") && !r.Reply.Contains("我帮你查了"),
                $"calls={h.Ai.Calls} reply=「{r.Reply}」");
        }

        {
            await using var h = await Harness.CreateAsync();
            h.Ai.Reply("我帮你查了，今天两件事。");
            h.Ai.Reply("我帮你查了，今天两件事。");
            var r = await SendAsync(h, U("今天有什么事？"));
            Check("P1-B 反向：没读、被叫回后仍说「我帮你查了」→ 最终守卫删句，回复不含该说法",
                h.Ai.Calls == 2 && !r.Reply.Contains("我帮你查了") && r.Outcomes.Count == 0,
                $"calls={h.Ai.Calls} reply=「{r.Reply}」");
        }

        // ---------- P1-D1：上一轮删除问句必须绑目标名（真 AgentService + 假模型） ----------
        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            var b = await h.Items.AddAsync("交报告");
            h.Ai.Reply("好的。",
                new { op = "delete_item", id = a.Id, confirmed = true },
                new { op = "delete_item", id = b.Id, confirmed = true });
            var r = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("确认删除"));
            var oa = r.Outcomes.FirstOrDefault(o => o.Op == "delete_item" && o.Id == a.Id);
            var ob = r.Outcomes.FirstOrDefault(o => o.Op == "delete_item" && o.Id == b.Id);
            Check("P1-D1 问 A 本轮发 A+B → 只放 A（已删）；B 拒 NotAsked 且还在",
                oa is { Ok: true } && ob is { Ok: false } && ob.ModelDetail == HighImpactConfirmGate.NotAskedDetail
                && await h.Items.GetByIdAsync(a.Id) is null && await h.Items.GetByIdAsync(b.Id) is not null,
                $"A={oa?.Ok} B={ob?.Ok}/{ob?.ModelDetail?.Length} reply=「{r.Reply}」");
        }

        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            var b = await h.Items.AddAsync("交报告");
            h.Ai.Reply("好的。", new { op = "delete_item", id = b.Id, confirmed = true });
            var r = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("确认删除"));
            var ob = r.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D1 问 A 本轮发 B → 拒（NotAsked），B 还在；A 不受影响",
                ob is { Ok: false, Id: var id } && id == b.Id && ob.ModelDetail == HighImpactConfirmGate.NotAskedDetail
                && await h.Items.GetByIdAsync(a.Id) is not null && await h.Items.GetByIdAsync(b.Id) is not null,
                $"outcomes={r.Outcomes.Count} ok={ob?.Ok} detail=「{ob?.Detail}」");
        }

        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            h.Ai.Reply("好的，已经删掉了。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("确认删除"));
            var oa = r.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D1 纯文字问句（无 pending）+ 下一轮确认 + 问句点名 A → 放行，A 已删",
                oa is { Ok: true } && await h.Items.GetByIdAsync(a.Id) is null,
                $"ok={oa?.Ok} reply=「{r.Reply}」");
        }

        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            h.Ai.Reply("好的。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉吗？"), U("确认删除"));
            var oa = r.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D1 上一轮问句没提目标名 → 拒（NotAsked），A 还在（安全侧）",
                oa is { Ok: false } && oa.ModelDetail == HighImpactConfirmGate.NotAskedDetail
                && await h.Items.GetByIdAsync(a.Id) is not null,
                $"ok={oa?.Ok} reply=「{r.Reply}」");
        }

        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            var b = await h.Items.AddAsync("交报告");
            h.Ai.Reply("好的。",
                new { op = "delete_item", id = a.Id, confirmed = true },
                new { op = "delete_item", id = b.Id, confirmed = true });
            var r = await SendAsync(h, U("把买猫粮和交报告删了"), A("确定要删掉「买猫粮」和「交报告」吗？"), U("确认删除"));
            var okCount = r.Outcomes.Count(o => o.Op == "delete_item" && o.Ok);
            Check("P1-D1 问句同时点名 A 和 B → 两个都放行（不是「只允许一个删除动作」的粗暴收紧）",
                okCount == 2 && await h.Items.GetByIdAsync(a.Id) is null && await h.Items.GetByIdAsync(b.Id) is null,
                $"ok={okCount} outcomes={r.Outcomes.Count}");
        }

        // 目标名解析：delete_goal → 目标名。
        {
            await using var h = await Harness.CreateAsync();
            var g1 = await h.Goals.CreateAsync("综述", null, null);
            var g2 = await h.Goals.CreateAsync("实验", null, null);
            h.Ai.Reply("好的。",
                new { op = "delete_goal", id = g1.Id, confirmed = true },
                new { op = "delete_goal", id = g2.Id, confirmed = true });
            var r = await SendAsync(h, U("把综述删了"), A("确定要删掉「综述」吗？"), U("确认删除"));
            var o1 = r.Outcomes.FirstOrDefault(o => o.Op == "delete_goal" && o.Id == g1.Id);
            var o2 = r.Outcomes.FirstOrDefault(o => o.Op == "delete_goal" && o.Id == g2.Id);
            Check("P1-D1 目标：问「综述」本轮发 综述+实验 → 只放综述（已删），实验拒 NotAsked 且还在",
                o1 is { Ok: true } && o2 is { Ok: false } && o2.ModelDetail == HighImpactConfirmGate.NotAskedDetail
                && await h.Goals.GetByIdAsync(g1.Id) is null && await h.Goals.GetByIdAsync(g2.Id) is not null,
                $"综述={o1?.Ok} 实验={o2?.Ok} reply=「{r.Reply}」");
        }

        // 目标名解析：delete_memory → 记忆内容。
        {
            await using var h = await Harness.CreateAsync();
            var m1 = await h.Memories.AddAsync("不吃香菜", "用户原话：我不吃香菜");
            var m2 = await h.Memories.AddAsync("喜欢下雨天", "用户原话：我喜欢下雨天");
            h.Ai.Reply("好的。",
                new { op = "delete_memory", id = m1.Id, confirmed = true },
                new { op = "delete_memory", id = m2.Id, confirmed = true });
            var r = await SendAsync(h, U("把不吃香菜那条删了"), A("确定要删掉「不吃香菜」这条记忆吗？"), U("确认删除"));
            var o1 = r.Outcomes.FirstOrDefault(o => o.Op == "delete_memory" && o.Id == m1.Id);
            var o2 = r.Outcomes.FirstOrDefault(o => o.Op == "delete_memory" && o.Id == m2.Id);
            var left = await h.Memories.GetAllAsync();
            Check("P1-D1 记忆：问「不吃香菜」本轮发两条 → 只放点名的（已删），另一条拒 NotAsked 且还在",
                o1 is { Ok: true } && o2 is { Ok: false } && o2.ModelDetail == HighImpactConfirmGate.NotAskedDetail
                && left.All(m => m.Id != m1.Id) && left.Any(m => m.Id == m2.Id),
                $"不吃香菜={o1?.Ok} 下雨天={o2?.Ok} reply=「{r.Reply}」");
        }

        // ---------- P1-D2：pending 只对紧邻下一条 user 有效、一次性 ----------
        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");

            // T1：模型发 delete A（没带 confirmed）→ AskFirst，记 pending。
            h.Ai.Reply("确定要删掉「买猫粮」吗？", new { op = "delete_item", id = a.Id });
            var r1 = await SendAsync(h, U("把买猫粮删了"));
            var o1 = r1.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D2 T1 问删 A（AskFirst）→ 拒、记 pending、A 还在",
                o1 is { Ok: false } && o1.ModelDetail == HighImpactConfirmGate.AskFirstDetail
                && await h.Items.GetByIdAsync(a.Id) is not null,
                $"ok={o1?.Ok} reply=「{r1.Reply}」");

            // T2：无关一句（actions=[] 也要进闸门把 pending 清掉）。
            h.Ai.Reply("今天晴天，挺暖的。");
            var r2 = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("今天天气怎么样"));
            Check("P1-D2 T2 无关轮（actions=[]）→ 正常回复；进闸门即清 pending",
                r2.Reply == "今天晴天，挺暖的。" && r2.Outcomes.Count == 0,
                $"reply=「{r2.Reply}」");

            // T3：用户说「好」+ delete A confirmed=true → 旧 pending 已失效 → NotAsked。
            h.Ai.Reply("好的。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r3 = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("今天天气怎么样"), A("今天晴天，挺暖的。"), U("好"));
            var o3 = r3.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D2 T1 问 A → T2 无关 → T3「好」+ delete A confirmed → 拒（NotAsked），A 还在",
                o3 is { Ok: false } && o3.ModelDetail == HighImpactConfirmGate.NotAskedDetail
                && await h.Items.GetByIdAsync(a.Id) is not null,
                $"ok={o3?.Ok} modelDetail={(o3?.ModelDetail == HighImpactConfirmGate.NotAskedDetail ? "NotAsked" : o3?.ModelDetail)}");
        }

        {
            // T1 问 A（AskFirst 记 pending）→ T2「确认删除」+ confirmed=true → 放行（G10→G11 流程）。
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            h.Ai.Reply("确定要删掉「买猫粮」吗？", new { op = "delete_item", id = a.Id });
            var r1 = await SendAsync(h, U("把买猫粮删了"));
            h.Ai.Reply("好的，已经删掉了。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r2 = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("确认删除"));
            var o2 = r2.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D2 T1 问 A → T2「确认删除」+ confirmed=true → 放行（G10→G11 两轮流程仍通），A 已删",
                r1.Outcomes.SingleOrDefault() is { Ok: false } && o2 is { Ok: true }
                && await h.Items.GetByIdAsync(a.Id) is null,
                $"T1ok={r1.Outcomes.FirstOrDefault()?.Ok} T2ok={o2?.Ok} reply=「{r2.Reply}」");

            // T3：同一 id 再删要重新一轮（成功用掉 pending；上一轮 assistant 也不是问句了）。
            h.Ai.Reply("好的。", new { op = "delete_item", id = a.Id, confirmed = true });
            h.Ai.Reply("好的。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r3 = await SendAsync(h,
                U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("确认删除"), A("好的，已经删掉了。"), U("确认删除"));
            var o3 = r3.Outcomes.FirstOrDefault(o => o.Op == "delete_item");
            var gated = r3.Outcomes.Any(o => o.Op == "delete_item" && !o.Ok && o.ModelDetail == HighImpactConfirmGate.NotAskedDetail);
            Check("P1-D2 成功后同一 id 再删要重新一轮：T3 无 pending、上一轮已不是问句 → NotAsked（不是成功）",
                gated && o3 is { Ok: false } && !r3.Outcomes.Any(o => o.Op == "delete_item" && o.Ok),
                $"calls={h.Ai.Calls} outcomes=[{string.Join(",", r3.Outcomes.Select(o => $"{o.Op}:{o.Ok}"))}]");
        }

        // TTL 10 分钟仍在：把 pending 时刻改到 11 分钟前 → 过期不算；9 分钟前 → 仍算。
        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            // 上一轮 assistant 的回复不是「删除确认问句」（没有问句标记），这样 T2 只能靠 pending 快照过门；
            // 否则即使 pending 过期，上一轮问句点名了 A 也会放行（那是另一条合法路径，测不到 TTL）。
            h.Ai.Reply("删掉的话，我先问过你。", new { op = "delete_item", id = a.Id });
            await SendAsync(h, U("把买猫粮删了"));
            var field = typeof(AgentService).GetField("_highImpactAsked", BindingFlags.Instance | BindingFlags.NonPublic);
            var pending = field?.GetValue(h.Agent) as ConcurrentDictionary<Guid, DateTimeOffset>;
            if (pending is not null)
            {
                pending[a.Id] = DateTimeOffset.UtcNow.AddMinutes(-11);
            }

            h.Ai.Reply("好的。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r2 = await SendAsync(h, U("把买猫粮删了"), A("删掉的话，我先问过你。"), U("确认删除"));
            var o2 = r2.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D2 TTL 10 分钟仍在：pending 是 11 分钟前记的 → 过期不算（NotAsked），A 还在",
                pending is not null && o2 is { Ok: false } && o2.ModelDetail == HighImpactConfirmGate.NotAskedDetail
                && await h.Items.GetByIdAsync(a.Id) is not null,
                $"field={(pending is not null)} ok={o2?.Ok}");

            // 9 分钟前：仍有效 → 放行。
            var b = await h.Items.AddAsync("交报告");
            h.Ai.Reply("删掉的话，我先问过你。", new { op = "delete_item", id = b.Id });
            await SendAsync(h, U("把交报告删了"));
            if (pending is not null)
            {
                pending[b.Id] = DateTimeOffset.UtcNow.AddMinutes(-9);
            }

            h.Ai.Reply("好的，已经删掉了。", new { op = "delete_item", id = b.Id, confirmed = true });
            var r3 = await SendAsync(h, U("把交报告删了"), A("删掉的话，我先问过你。"), U("确认删除"));
            var o3 = r3.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D2 TTL 内（9 分钟前记的 pending）→ 仍放行，交报告已删",
                o3 is { Ok: true } && await h.Items.GetByIdAsync(b.Id) is null,
                $"ok={o3?.Ok} reply=「{r3.Reply}」");
        }

        // 用户否定：不恢复快照，也不给下一轮记 pending；T3 说「确认删除」也不能凭 T1 的旧 pending 删。
        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            h.Ai.Reply("确定要删掉「买猫粮」吗？", new { op = "delete_item", id = a.Id });
            var r1 = await SendAsync(h, U("把买猫粮删了"));

            h.Ai.Reply("好的，不删。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r2 = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("不要删"));
            var o2 = r2.Outcomes.SingleOrDefault(o => o.Op == "delete_item");

            h.Ai.Reply("好的。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r3 = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("不要删"), A("好的，不删。"), U("确认删除"));
            var o3 = r3.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D2 用户否定（「不要删」）→ NotAgreed、不记 pending；下一轮再说「确认删除」仍是 NotAsked，A 还在",
                r1.Outcomes.SingleOrDefault() is { Ok: false }
                && o2 is { Ok: false } && o2.ModelDetail == HighImpactConfirmGate.NotAgreedDetail
                && o3 is { Ok: false } && o3.ModelDetail == HighImpactConfirmGate.NotAskedDetail
                && await h.Items.GetByIdAsync(a.Id) is not null,
                $"T2={o2?.ModelDetail?.Length} T3={(o3?.ModelDetail == HighImpactConfirmGate.NotAskedDetail ? "NotAsked" : "other")}");
        }

        // NotAgreed 分支本轮新记的 pending 留给下一条 user 消息：T2 问句式回应 → T3「确认删除」→ 放行。
        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            h.Ai.Reply("确定要删掉「买猫粮」吗？", new { op = "delete_item", id = a.Id });
            var r1 = await SendAsync(h, U("把买猫粮删了"));

            h.Ai.Reply("还没删，回一句「确认删除」就行。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r2 = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("可以删吗？"));
            var o2 = r2.Outcomes.SingleOrDefault(o => o.Op == "delete_item");

            h.Ai.Reply("好的，已经删掉了。", new { op = "delete_item", id = a.Id, confirmed = true });
            var r3 = await SendAsync(h,
                U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("可以删吗？"), A("还没删，回一句「确认删除」就行。"), U("确认删除"));
            var o3 = r3.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P1-D2 NotAgreed 分支本轮新记的 pending 留给紧邻下一条：T2 问句式回应 → T3「确认删除」→ 放行",
                r1.Outcomes.SingleOrDefault() is { Ok: false }
                && o2 is { Ok: false } && o2.ModelDetail == HighImpactConfirmGate.NotAgreedDetail
                && o3 is { Ok: true } && await h.Items.GetByIdAsync(a.Id) is null,
                $"T2ok={o2?.Ok} T3ok={o3?.Ok} reply=「{r3.Reply}」");
        }

        // ---------- P2-4：成功兜底 + undo_last 成功覆盖 ----------
        {
            // G11 场景：delete_goal 成功、模型 reply 为空（空 reply 先重说一次仍空）→ 不再是「没组织好」。
            await using var h = await Harness.CreateAsync();
            var g = await h.Goals.CreateAsync("综述", null, null);
            var del = new { op = "delete_goal", id = g.Id, confirmed = true };
            h.Ai.Reply("", del);
            h.Ai.Reply("", del);
            var r = await SendAsync(h, U("把综述删了"), A("确定要删掉「综述」吗？"), U("确认删除"));
            var og = r.Outcomes.SingleOrDefault(o => o.Op == "delete_goal");
            Check("P2-4 G11：delete_goal 成功 + 空 reply → 非空、以「已办好：」开头、含成功 Detail，不含「没组织好」",
                h.Ai.Calls == 2 && og is { Ok: true } && r.Reply.StartsWith("已办好：", StringComparison.Ordinal)
                && r.Reply.Contains("已删除目标「综述」")
                && !r.Reply.Contains("没组织好") && !r.Reply.Contains("你说的是这个意思吗"),
                $"calls={h.Ai.Calls} reply=「{r.Reply}」");
        }

        {
            // 成功 outcome 多条：最多拼 3 条（4 条 save_memory 成功 → 只列前 3 条）。
            await using var h = await Harness.CreateAsync();
            h.Ai.Reply("",
                new { op = "save_memory", content = "我喜欢猫", source = "用户原话：我喜欢猫" },
                new { op = "save_memory", content = "我不吃香菜", source = "用户原话：我不吃香菜" },
                new { op = "save_memory", content = "我早上跑步", source = "用户原话：我早上跑步" },
                new { op = "save_memory", content = "我怕冷", source = "用户原话：我怕冷" });
            h.Ai.Reply("",
                new { op = "save_memory", content = "我喜欢猫", source = "用户原话：我喜欢猫" },
                new { op = "save_memory", content = "我不吃香菜", source = "用户原话：我不吃香菜" },
                new { op = "save_memory", content = "我早上跑步", source = "用户原话：我早上跑步" },
                new { op = "save_memory", content = "我怕冷", source = "用户原话：我怕冷" });
            var r = await SendAsync(h, U("记住：我喜欢猫、我不吃香菜、我早上跑步、我怕冷"));
            var okCount = r.Outcomes.Count(o => o.Op == "save_memory" && o.Ok);
            var listed = r.Reply.Split("已记下").Length - 1;
            Check("P2-4 成功兜底多条：4 条成功 outcome 最多拼 3 条（「已办好：…；…；…。」），第 4 条不列",
                okCount == 4 && r.Reply.StartsWith("已办好：", StringComparison.Ordinal) && listed == 3
                && !r.Reply.Contains("我怕冷") && !r.Reply.Contains("没组织好"),
                $"ok={okCount} listed={listed} reply=「{r.Reply}」");
        }

        {
            // G12 场景：改标题成功一批 → 撤销；模型回复说反话（「我这边没删，谈不上恢复」）→ 被成功事实句覆盖；
            // 同轮再加一条 save_memory 成功 → 拼上。
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            h.Ai.Reply("好，改好了。", new { op = "update_item", id = a.Id, title = "买猫粮（周末）" });
            var r1 = await SendAsync(h, U("把买猫粮改名叫买猫粮周末"));
            var renamed = (await h.Items.GetByIdAsync(a.Id))?.Title;
            Check("P2-4 前置：update_item 改动成功并产生可撤销批次",
                r1.Outcomes.Any(o => o.Op == "update_item" && o.Ok) && r1.BatchId is not null && renamed == "买猫粮（周末）",
                $"batch={r1.BatchId is not null} title=「{renamed}」");

            h.Ai.Reply("好，撤销了喵。综述那条还在，我这边没删，所以也谈不上恢复。",
                new { op = "undo_last" },
                new { op = "save_memory", content = "我喜欢下雨天", source = "用户原话：我喜欢下雨天" });
            var r2 = await SendAsync(h,
                U("把买猫粮改名叫买猫粮周末"), A("好，改好了。"), U("撤销刚才的，再记一条：我喜欢下雨天"));
            var undo = r2.Outcomes.FirstOrDefault(o => o.Op == "undo_last");
            var restored = (await h.Items.GetByIdAsync(a.Id))?.Title;
            Check("P2-4 G12：undo_last 成功 → 回复覆盖为成功事实句（含「已撤销上一批 AI 改动」+ 同轮「已记下」），不含「我这边没删 / 谈不上恢复 / 没组织好」",
                undo is { Ok: true } && restored == "买猫粮"
                && r2.Reply.Contains("已撤销上一批 AI 改动") && r2.Reply.Contains("修改 1 条")
                && r2.Reply.Contains("已记下")
                && !r2.Reply.Contains("我这边没删") && !r2.Reply.Contains("谈不上恢复") && !r2.Reply.Contains("没组织好")
                && !r2.Reply.Contains("已经删掉了"),
                $"undoOk={undo?.Ok} title=「{restored}」reply=「{r2.Reply}」");
        }

        {
            // 真失败轮：undo_last 没东西可撤 → 仍走原失败兜底，不能说成成功。
            await using var h = await Harness.CreateAsync();
            h.Ai.Reply("", new { op = "undo_last" });
            h.Ai.Reply("", new { op = "undo_last" });
            var r = await SendAsync(h, U("撤销刚才的"));
            var undo = r.Outcomes.SingleOrDefault(o => o.Op == "undo_last");
            Check("P2-4 反向：undo_last 失败（没有可撤销的）→ 原失败兜底「没办成：…」，不出现「已撤销 / 已办好」",
                undo is { Ok: false } && r.Reply.StartsWith("没办成：", StringComparison.Ordinal)
                && r.Reply.Contains("没有可撤销的 AI 改动")
                && !r.Reply.Contains("已撤销") && !r.Reply.Contains("已办好") && !r.Reply.Contains("没组织好"),
                $"ok={undo?.Ok} reply=「{r.Reply}」");
        }

        {
            // 真失败轮：删除被门拒（NotAsked）+ 空 reply → 走「还没删——先确认一下」失败兜底，而不是成功兜底。
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            var b = await h.Items.AddAsync("交报告");
            h.Ai.Reply("", new { op = "delete_item", id = b.Id, confirmed = true });
            h.Ai.Reply("", new { op = "delete_item", id = b.Id, confirmed = true });
            var r = await SendAsync(h, U("把买猫粮删了"), A("确定要删掉「买猫粮」吗？"), U("确认删除"));
            var ob = r.Outcomes.SingleOrDefault(o => o.Op == "delete_item");
            Check("P2-4 反向：删除被拒（NotAsked）+ 空 reply → 走原失败兜底「还没删——先确认一下」，不出现「已办好 / 没组织好」，B 还在",
                ob is { Ok: false } && r.Reply == "还没删——先确认一下：真的要删掉吗？"
                && !r.Reply.Contains("已办好") && !r.Reply.Contains("没组织好")
                && await h.Items.GetByIdAsync(b.Id) is not null,
                $"reply=「{r.Reply}」");
        }

        // ---------- P2-5b：混批全失败 → BatchId=null、无空批；混批成功 → 共用一个真实批次 ----------
        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            var g = await h.Goals.CreateAsync("综述", null, null);
            h.Ai.Reply("好的。",
                new { op = "update_item", id = a.Id, title = "" },
                new { op = "update_goal", id = g.Id, title = "" });
            var r = await SendAsync(h, U("帮我改一下"));
            var batches = await h.Logs.GetUndoableBatchesAsync(10);
            Check("P2-5b item+goal 混批全失败 → BatchId=null、GetUndoableBatches 无空批、两条都 fail",
                r.BatchId is null && r.Outcomes.Count == 2 && r.Outcomes.All(o => !o.Ok) && batches.Count == 0,
                $"batch={(r.BatchId is null ? "null" : r.BatchId.ToString())} outcomes=[{string.Join(",", r.Outcomes.Select(o => $"{o.Op}:{o.Ok}"))}] batches={batches.Count}");
        }

        {
            await using var h = await Harness.CreateAsync();
            var a = await h.Items.AddAsync("买猫粮");
            var g = await h.Goals.CreateAsync("综述", null, null);
            h.Ai.Reply("好，都改好了。",
                new { op = "update_item", id = a.Id, title = "买猫粮（周末）" },
                new { op = "update_goal", id = g.Id, why = "想更专注" });
            var r = await SendAsync(h, U("把买猫粮改个名，再给综述补一句为什么"));
            var batches = await h.Logs.GetUndoableBatchesAsync(10);
            var itemOk = r.Outcomes.Any(o => o.Op == "update_item" && o.Ok);
            var goalOk = r.Outcomes.Any(o => o.Op == "update_goal" && o.Ok);
            Check("P2-5b item+goal 混批成功 → BatchId 非空且等于库里的真实批次（共用一个批次）",
                itemOk && goalOk && r.BatchId is not null && batches.Count == 1 && batches[0].BatchId == r.BatchId,
                $"batch={(r.BatchId is null ? "null" : r.BatchId.ToString())} batches={batches.Count}");

            // 再撤销：item 与 goal 一起还原；undo 成功事实句覆盖模型反话。
            h.Ai.Reply("我这边没删，谈不上恢复。", new { op = "undo_last" });
            var r2 = await SendAsync(h,
                U("把买猫粮改个名，再给综述补一句为什么"), A("好，都改好了。"), U("撤销刚才的"));
            var undo = r2.Outcomes.FirstOrDefault(o => o.Op == "undo_last");
            var titleAfter = (await h.Items.GetByIdAsync(a.Id))?.Title;
            var whyAfter = (await h.Goals.GetByIdAsync(g.Id))?.Why;
            Check("P2-5b 混批撤销：undo_last 成功 → 日程标题与目标 why 都还原；回复不含「我这边没删 / 谈不上恢复」",
                undo is { Ok: true } && titleAfter == "买猫粮" && string.IsNullOrEmpty(whyAfter)
                && r2.Reply.Contains("已撤销上一批 AI 改动")
                && !r2.Reply.Contains("我这边没删") && !r2.Reply.Contains("谈不上恢复"),
                $"undoOk={undo?.Ok} title=「{titleAfter}」why=「{whyAfter}」reply=「{r2.Reply}」");
        }

        // ---------- P1-F Agent 侧：未知 op 文案拆 Detail / ModelDetail ----------
        {
            await using var h = await Harness.CreateAsync();
            h.Ai.Reply("好的。", new { op = "add_rule", ruleKind = "tone" });
            var r = await SendAsync(h, U("帮我定个每天早睡的规矩"));
            var o = r.Outcomes.SingleOrDefault();
            var internalNames = new[]
            {
                "query_items", "recall_memory", "query_goals", "create_item", "update_item", "set_status",
                "undo_last", "save_memory", "update_memory", "delete_memory", "delete_item", "create_goal", "update_goal",
                "set_goal_milestones", "set_goal_next_step", "schedule_next_step", "complete_next_step", "delete_goal"
            };
            var leak = internalNames.Where(n => o is not null && o.Detail.Contains(n, StringComparison.Ordinal)).ToList();
            Check("P1-F Agent 侧：未知 op「add_rule」→ Detail 是用户短句、不含任何工具名；ModelDetail 含完整工具清单",
                o is { Ok: false } && o.Detail == "不认识这个操作「add_rule」，这次没有执行。"
                && leak.Count == 0
                && o.ModelDetail is not null
                && internalNames.All(n => o.ModelDetail.Contains(n, StringComparison.Ordinal)),
                $"detail=「{o?.Detail}」leak=[{string.Join(",", leak)}] modelDetailLen={o?.ModelDetail?.Length}");
        }

        // ---------- 2026-12-23 真机回归：空 reply 重说时，不能把第一轮的读工具动作丢掉 ----------
        // 真机现场（00:10）：用户问「现在还有什么事情要做」→ 第 1 轮 actions=[query_items,query_items] 但 reply 空
        // → 空 reply 重说时模型只补了 reply、actions=[] → 旧代码用重说版整个替换 parsed，查询动作丢了、
        // 没查就答；它按旧上下文编出「19:30 继续看操作系统…还挂着」（库里根本没这条，两条其实 00:07 已勾）。
        // 修法：重说没给动作时，把第一轮已发过的 actions 并回来 → 照常读→回喂→按真实数据答。
        {
            await using var h = await Harness.CreateAsync();
            var pending = await h.Items.AddAsync("还挂着的",
                startAt: new DateTimeOffset(2026, 12, 22, 21, 0, 0, TimeSpan.FromHours(8)));
            var done = await h.Items.AddAsync("已经做完的",
                startAt: new DateTimeOffset(2026, 12, 22, 11, 20, 0, TimeSpan.FromHours(8)));
            await h.Items.SetStatusAsync(done.Id, ItemStatus.Done);

            // 第 1 轮：reply 空 + 两个 query_items（真机就是这一形状）
            h.Ai.Reply("", new { op = "query_items", date = "2026-12-22" }, new { op = "query_items", date = "2026-12-23" });
            // 第 2 次（空 reply 的补话）：只补 reply、actions=[]（真机这样丢了查询）→ 合并后系统去查
            h.Ai.Reply("还挂着一条「还挂着的」。");
            // 第 3 次（读回喂后的最终答）
            h.Ai.Reply("还挂着一条「还挂着的」，已经做完的不用管了。");
            var r = await SendAsync(h, U("帮我看一下现在还有什么事情要做？"));
            Check("2026-12-23 回归：空 reply 重说丢了 query_items → 把第一轮读动作并回、真查后再答（3 次模型调用）",
                h.Ai.Calls == 3 && r.Reply.Contains("还挂着的")
                && !r.Reply.Contains("19:30") && !r.Reply.Contains("继续看操作系统"),
                $"calls={h.Ai.Calls} reply=「{r.Reply}」");
        }

        // 对照：重说自己给了动作 → 以重说为准（不把旧动作叠上去），仍读后回喂再答。
        {
            await using var h2 = await Harness.CreateAsync();
            await h2.Items.AddAsync("x");
            h2.Ai.Reply("", new { op = "query_items", date = "2026-12-22" });
            h2.Ai.Reply("今天的清单我看看。", new { op = "query_items", date = "2026-12-22" });
            h2.Ai.Reply("看完了，没有别的要做的。");
            var r2 = await SendAsync(h2, U("现在还有什么要做？"));
            Check("2026-12-23 回归：重说自己给了动作 → 用重说的动作（不叠旧动作；仍读后回喂再答）",
                h2.Ai.Calls == 3 && r2.Reply.Contains("看完了"),
                $"calls={h2.Ai.Calls} reply=「{r2.Reply}」");
        }
    }

    // ==================================================================
    // 假模型 / 临时库 / 小工具
    // ==================================================================

    private static ApiChat U(string content) => new() { Role = "user", Content = content };
    private static ApiChat A(string content) => new() { Role = "assistant", Content = content };

    private static List<EntityChat> Hist(params (string Role, string Text)[] items) =>
        items.Select(x => new EntityChat { Role = x.Role, Text = x.Text }).ToList();

    private static async Task<AgentResult> SendAsync(Harness h, params ApiChat[] history) =>
        await h.Agent.ChatAsync(history, new DateOnly(2026, 12, 22), null, null, CancellationToken.None);

    /// <summary>脚本化假模型：按顺序吐出预设的 JSON（reply/actions）；脚本用完返回无害的提示句。</summary>
    private sealed class ScriptedAi : HttpMessageHandler
    {
        private const string Fallback = "{\"reply\":\"（脚本已用完）\",\"actions\":[]}";
        private readonly Queue<string> _replies = new();
        public int Calls { get; private set; }

        public void Reply(string reply, params object[] actions) =>
            _replies.Enqueue(JsonSerializer.Serialize(new { reply, actions }));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            _ = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var content = _replies.Count > 0 ? _replies.Dequeue() : Fallback;
            var body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubAiOptions : IOptionsMonitor<AiOptions>
    {
        public AiOptions CurrentValue { get; } = new()
        {
            Provider = "stub",
            BaseUrl = "http://stub.local/v1",
            ChatPath = "/chat/completions",
            Model = "deepseek-flash",
            ApiKey = "test-key",
            TimeoutSeconds = 10
        };

        public AiOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<AiOptions, string?> listener) => null;
    }

    /// <summary>一套临时库 + 假模型 + 真 AgentService（真实 AiProxy → 假 HttpMessageHandler，不出网）。</summary>
    private sealed class Harness : IAsyncDisposable
    {
        public required string DbFile { get; init; }
        public required ScriptedAi Ai { get; init; }
        public required ItemRepository Items { get; init; }
        public required GoalRepository Goals { get; init; }
        public required PolicyRepository Policy { get; init; }
        public required MemoryRepository Memories { get; init; }
        public required ActionLogRepository Logs { get; init; }
        public required AgentService Agent { get; init; }

        public static async Task<Harness> CreateAsync(bool highImpact = true)
        {
            // 默认放系统临时目录（SmokeTest 里与其它用例一致）；
            // 独立探针在受限 shell 下可把 DM_AIGATE_TMP 指到工作区内的 scratch/fix-aigate/tmp。
            var tempRoot = Environment.GetEnvironmentVariable("DM_AIGATE_TMP");
            if (string.IsNullOrWhiteSpace(tempRoot))
            {
                tempRoot = Path.GetTempPath();
            }
            else
            {
                Directory.CreateDirectory(tempRoot);
            }

            var dbFile = Path.Combine(tempRoot, $"dm-aigate-{Guid.NewGuid():N}.db");
            var factory = new TestFactory(dbFile);
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.EnsureCreatedAsync();
            }

            var items = new ItemRepository(factory);
            var goals = new GoalRepository(factory, items);
            var policy = new PolicyRepository(factory);
            var memories = new MemoryRepository(factory);
            var logs = new ActionLogRepository(factory);
            var tools = new ItemTools(factory, items, logs, policy);
            var goalTools = new GoalTools(goals, items, logs);
            var ai = new ScriptedAi();
            var proxy = new AiProxy(new StubHttpClientFactory(ai), new StubAiOptions(), NullLogger<AiProxy>.Instance);
            var agent = new AgentService(
                proxy, tools, goalTools, items, goals, policy, memories, logs,
                new AgentPromptBuilder(policy), NullLogger<AgentService>.Instance);

            if (highImpact)
            {
                await policy.SetAsync(PolicyKeys.AiHighImpactAllowed, "true", PolicySource.User);
            }

            return new Harness
            {
                DbFile = dbFile,
                Ai = ai,
                Items = items,
                Goals = goals,
                Policy = policy,
                Memories = memories,
                Logs = logs,
                Agent = agent
            };
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                File.Delete(DbFile);
            }
            catch
            {
                // 临时库删不掉不影响断言。
            }

            return ValueTask.CompletedTask;
        }
    }
}
