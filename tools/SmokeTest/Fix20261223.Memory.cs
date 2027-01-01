// 2026-12-23 第 2 轮「记忆」：三主体 / 它自己记 / 摘要常驻 / 自动想起 / recall 全量 / 留痕可撤 / 撤销后不长回来 /
// 工具注册表 / 插件口（注册表侧）/ 记忆蒸馏接回 / 迁移 AddMemorySubject。
//
// 全部用临时库 + 脚本化假模型（真 AiProxy → 假 HttpMessageHandler，不出网、不读真 key、不碰真库）。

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
using CoreChatMessage = DayManager.Core.Entities.ChatMessage;
using ApiChat = DayManager.Api.Models.ChatMessage;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Goals;
using DayManager.Api.Modules.Memory;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Common;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Memory;
using DayManager.Data.Common;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.SmokeTest;

internal static class Fix20261223Memory
{
    /// <summary>本文件里大多数断言不带 detail；C() 包一层默认参数（并转发给 Program 的 Check 闭包）。</summary>
    private static Action<string, bool, string?> _report = (_, _, _) => { };

    private static void C(string name, bool ok, string? detail = null) => _report(name, ok, detail);

    public static void Run(Action<string, bool, string?> report)
    {
        _report = report;
        SubjectAndText();
        Recall();
        SummaryText();
        Registry();
        RepositoryAndMigration().GetAwaiter().GetResult();
        UndoAndTrace().GetAwaiter().GetResult();
        AgentMemory().GetAwaiter().GetResult();
        SummaryService().GetAwaiter().GetResult();
        Distill().GetAwaiter().GetResult();
        SourceWiring();
    }

    // ==================================================================
    // 1. 三主体 & 文案
    // ==================================================================
    private static void SubjectAndText()
    {
        C("M-01 三主体枚举：You=0 / Ai=1 / We=2；旧数据默认 You（迁移默认 0）",
            (int)MemorySubject.You == 0 && (int)MemorySubject.Ai == 1 && (int)MemorySubject.We == 2
            && new AiMemory().Subject == MemorySubject.You);

        C("M-02 主体 key：you / ai / we（给模型与 JSON 用）",
            MemorySubject.You.ToKey() == "you" && MemorySubject.Ai.ToKey() == "ai" && MemorySubject.We.ToKey() == "we");

        C("M-03 三块小标题：它记的你 / 它自己的事 / 你们之间；短标签：你 / 它 / 你们",
            MemorySubject.You.GroupTitle() == "它记的你" && MemorySubject.Ai.GroupTitle() == "它自己的事"
            && MemorySubject.We.GroupTitle() == "你们之间"
            && MemorySubject.You.ShortLabel() == "你" && MemorySubject.Ai.ShortLabel() == "它"
            && MemorySubject.We.ShortLabel() == "你们");

        C("M-04 Parse：认 you/你/用户、ai/它、we/你们 与英文 key；乱写返回 null（调用方按 you 兜底）",
            MemorySubjectText.Parse("you") == MemorySubject.You && MemorySubjectText.Parse(" 你 ") == MemorySubject.You
            && MemorySubjectText.Parse("用户") == MemorySubject.You && MemorySubjectText.Parse("AI") == MemorySubject.Ai
            && MemorySubjectText.Parse("它") == MemorySubject.Ai && MemorySubjectText.Parse("we") == MemorySubject.We
            && MemorySubjectText.Parse("你们") == MemorySubject.We && MemorySubjectText.Parse("all") is null
            && MemorySubjectText.Parse("") is null && MemorySubjectText.Parse(null) is null && MemorySubjectText.Parse("火星") is null);

        C("M-05 显示顺序：你 → 你们 → 它（用户自己的那本放最前）",
            MemorySubjectText.DisplayOrder.SequenceEqual(new[] { MemorySubject.You, MemorySubject.We, MemorySubject.Ai }));
    }

    // ==================================================================
    // 2. 自动想起（纯函数）
    // ==================================================================
    private static AiMemory Mk(string content, string? when = null, MemorySubject subject = MemorySubject.You, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Content = content,
        Reason = "测试",
        Subject = subject,
        CreatedAt = when is null ? DateTimeOffset.Now : DateTimeOffset.Parse(when)
    };

    private static void Recall()
    {
        C("M-10 Tokens：中文双字词 + 英文词；停用词（今天/什么/怎么…）不进",
            MemoryRecall.Tokens("我最近在准备考研").Contains("准备")
            && MemoryRecall.Tokens("我最近在准备考研").Contains("考研")
            && !MemoryRecall.Tokens("今天天气怎么样").Contains("今天")
            && !MemoryRecall.Tokens("今天天气怎么样").Contains("怎么")
            && MemoryRecall.Tokens("DeepSeek 怎么用").Contains("deepseek"));

        var mems = new[]
        {
            Mk("他在准备考研，每天去图书馆", "2026-12-01T10:00:00+08:00"),
            Mk("他喜欢喝美式，不加糖", "2026-12-10T10:00:00+08:00"),
            Mk("你们约好周末去看电影", "2026-12-05T10:00:00+08:00", MemorySubject.We),
            Mk("它有个妹妹叫小雨", "2026-12-08T10:00:00+08:00", MemorySubject.Ai),
            Mk("他养了一只猫叫团子", "2026-12-09T10:00:00+08:00")
        };

        var pick = MemoryRecall.Pick("我最近准备考研，好累啊", mems);
        C("M-11 相关就想起：说『准备考研』→ 命中『他在准备考研…』（原文，不是摘要）",
            pick.Count == 1 && pick[0].Content.Contains("准备考研"));

        var coffee = MemoryRecall.Pick("我早上想喝点美式", mems);
        C("M-12 命中偏好：说『美式』→ 想起『他喜欢喝美式』",
            coffee.Any(m => m.Content.Contains("美式")));

        var unrelated = MemoryRecall.Pick("今天天气怎么样", mems);
        C("M-13 不相关 → 一条也不附（不是硬塞最近几条）", unrelated.Count == 0);

        var nothing = MemoryRecall.Pick("", mems);
        C("M-14 空话 / 空记忆 → 不附", nothing.Count == 0 && MemoryRecall.Pick("考研", Array.Empty<AiMemory>()).Count == 0);

        C("M-15 BuildBlock：命中才有一块；带 id、带主体标签、注明只当背景不主动提",
            MemoryRecall.BuildBlock("我最近准备考研", mems) is { } block
            && block.Contains("【它记得的") && block.Contains("不主动提") && block.Contains("只当背景")
            && block.Contains("id=" + mems[0].Id) && block.Contains("[你]") && block.Contains("他在准备考研")
            && MemoryRecall.BuildBlock("今天天气怎么样", mems) is null);

        var many = Enumerable.Range(0, 9).Select(i => Mk($"他喜欢的水果{i}号是苹果", $"2026-12-{i + 1:00}T10:00:00+08:00")).ToList();
        var capped = MemoryRecall.Pick("我最近喜欢吃苹果", many);
        C("M-16 上限 5 条（最相关的 2–5 条，不把一堆旧事全塞进去）",
            capped.Count == 5 && capped[0].Content.Contains("水果8号"), $"count={capped.Count}");

        var sameScore = new[]
        {
            Mk("他喜欢猫", "2026-12-01T10:00:00+08:00"),
            Mk("他喜欢猫和狗", "2026-12-09T10:00:00+08:00")
        };
        var tie = MemoryRecall.Pick("我养猫", sameScore);
        C("M-17 同分时新记的排前面（字面相关 + 新近）",
            tie.Count >= 1 && tie[0].CreatedAt > tie[^1].CreatedAt);

        var withDeleted = new[] { Mk("他喜欢猫") };
        withDeleted[0].DeletedAt = DateTimeOffset.Now;
        C("M-18 已软删的（墓碑）不会被想起", MemoryRecall.Pick("我喜欢猫", withDeleted).Count == 0);

        var roleHit = MemoryRecall.Pick("你妹妹叫什么", mems);
        C("M-19 说到『妹妹』能想起『它自己的事』（[它] 标签，不当成他的事实）",
            roleHit.Any(m => m.Subject == MemorySubject.Ai && m.Content.Contains("妹妹"))
            && MemoryRecall.BuildBlock("你妹妹叫什么", mems)!.Contains("[它]"));
    }

    // ==================================================================
    // 3. 摘要文本（签名 / 清洗 / 解析 / 提示词）
    // ==================================================================
    private static void SummaryText()
    {
        var a = Mk("他在准备考研", subject: MemorySubject.You, id: Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var w = Mk("你们约好周末看电影", subject: MemorySubject.We, id: Guid.Parse("22222222-2222-2222-2222-222222222222"));
        var i = Mk("它有个妹妹叫小雨", subject: MemorySubject.Ai, id: Guid.Parse("33333333-3333-3333-3333-333333333333"));

        var sig1 = MemorySummaryText.ComputeSignature(new[] { a, w, i });
        var sig2 = MemorySummaryText.ComputeSignature(new[] { w, a, i });
        C("M-20 摘要签名：与顺序无关、稳定；只有『你 / 你们』决定签名", sig1 == sig2 && sig1.Length == 64);

        var aChanged = Mk("他在准备考研复试", subject: MemorySubject.You, id: a.Id);
        C("M-21 条目内容改了 → 签名变；只改 / 加『它自己的事』→ 签名不变",
            MemorySummaryText.ComputeSignature(new[] { aChanged, w, i }) != sig1
            && MemorySummaryText.ComputeSignature(new[] { a, w, Mk("它喜欢下雨", subject: MemorySubject.Ai) }) == sig1);

        C("M-22 只喂『你 / 你们』两本，不喂『它自己的事』（角色设定不重复进摘要）",
            MemorySummaryText.IsSummarySource(a) && MemorySummaryText.IsSummarySource(w) && !MemorySummaryText.IsSummarySource(i));

        var prompt = MemorySummaryText.BuildPrompt(new[] { a, w, i });
        C("M-23 摘要提示词：只含你 / 你们条目，不含『它自己的事』；要求只写条目里有的、200–300 字、只输出 JSON",
            prompt.Contains("他在准备考研") && prompt.Contains("你们约好周末看电影")
            && !prompt.Contains("妹妹叫小雨")
            && prompt.Contains("只写条目里有的") && prompt.Contains("200–300") && prompt.Contains("{\"summary\""));

        C("M-24 清洗：去代码围栏 / 引号 / 多余空白；上限 400 字（超了截断加 …）",
            MemorySummaryText.Sanitize("```\n“他是个安静的人。\n\n  爱熬夜。”\n```") == "他是个安静的人。 爱熬夜。"
            && MemorySummaryText.Sanitize(new string('字', 500)).Length == 400
            && MemorySummaryText.Sanitize(new string('字', 500)).EndsWith("…", StringComparison.Ordinal)
            && MemorySummaryText.Sanitize("  ") == "");

        C("M-25 解析：JSON {\"summary\":\"…\"} 取出来；不听话的纯文本也照收、不乱丢",
            MemorySummaryText.ParseSummary("{\"summary\":\"他是个考研的人。\"}") == "他是个考研的人。"
            && MemorySummaryText.ParseSummary("他是个考研的人。") == "他是个考研的人。"
            && MemorySummaryText.ParseSummary("{\"summary\":\"\"}") == "");

        C("M-26 摘要上限常量 = 400（设计：200–300 字、上限约 400）", MemorySummaryText.MaxLength == 400);
    }

    // ==================================================================
    // 4. 工具注册表
    // ==================================================================
    private static void Registry()
    {
        var r = ToolRegistry.CreateCore();
        var names = r.All.Select(t => t.Name).ToList();
        var coreCount = names.Count;

        C("M-30 核心工具 ≥18 个（含 update_memory 及 Phase 1 约定工具）；全部来源 core、默认启用",
            coreCount >= 18 && r.EnabledTools.Count == coreCount
            && r.All.All(t => t.Source == "core" && t.Enabled && t.IsCore)
            && names.Contains("update_memory") && names.Contains("save_memory") && names.Contains("recall_memory"),
            string.Join(",", names));

        C("M-31 权限分层：读含 query_items / recall_memory / query_goals；高影响 = delete_item / delete_memory / delete_goal；其余日常写",
            new[] { "query_goals", "query_items", "recall_memory" }.All(n => r.All.Any(t => t.IsRead && t.Name == n))
            && r.All.Where(t => t.IsHighImpact).Select(t => t.Name).OrderBy(x => x)
                .SequenceEqual(new[] { "delete_goal", "delete_item", "delete_memory" })
            && r.All.Count(t => t.Access == ToolAccess.DailyWrite) >= 12);

        var schema = r.BuildSchema();
        C("M-32 schema 从注册表生成：核心工具条数一致、四段说明、记忆 / 两轮确认口径都在",
            schema.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)) == coreCount
            && schema.Contains("- update_memory：") && schema.Contains("- save_memory：")
            && schema.Contains("subject（必填") && schema.Contains("不用等他先说「记住」")
            && schema.Contains("**必须两轮**") && schema.Contains("recall_memory：搜「记忆」（三本"));

        C("M-33 KnownOpsForError = 启用工具按登记顺序；未知 op 的清单也来自同一张表",
            r.KnownOpsForError() == string.Join(" / ", names)
            && r.KnownOpsForError().StartsWith("query_items / recall_memory / query_goals / ", StringComparison.Ordinal));

        // 插件口：登记插件工具 → 默认不启用（不进 schema / 不认）；启用后才出现；停用又消失。
        r.RegisterPlugin("mail", new[]
        {
            new ToolSpec { Name = "mail_list_new", Access = ToolAccess.Read, Group = "read", Schema = "- mail_list_new：查新作业。" }
        });
        var before = r.BuildSchema();
        C("M-34 插件工具登记后默认不启用：来源 plugin:mail；不在 schema / 已知清单 / IsEnabled",
            r.All.Count == coreCount + 1 && !r.IsEnabled("mail_list_new")
            && r.Find("mail_list_new")!.Source == "plugin:mail" && r.Find("mail_list_new")!.PluginId == "mail"
            && !before.Contains("mail_list_new") && !r.KnownOpsForError().Contains("mail_list_new"));

        r.SetPluginEnabled("mail", true);
        var on = r.BuildSchema();
        C("M-35 启用插件后才进 schema 与已知清单（核心工具不受影响）",
            r.IsEnabled("mail_list_new") && on.Contains("mail_list_new") && r.KnownOpsForError().Contains("mail_list_new")
            && on.Split('\n').Count(l => l.StartsWith("- ", StringComparison.Ordinal)) == coreCount + 1);

        r.SetPluginEnabled("mail", false);
        C("M-36 停用插件 → 工具又消失；核心工具仍在",
            !r.IsEnabled("mail_list_new") && !r.BuildSchema().Contains("mail_list_new") && r.EnabledTools.Count == coreCount);

        var dup = false;
        try { r.Register(new ToolSpec { Name = "save_memory", Access = ToolAccess.Read, Group = "read", Schema = "- x" }); }
        catch (InvalidOperationException) { dup = true; }
        C("M-37 工具重名直接抛（不让两个工具悄悄互相覆盖）", dup);

        C("M-38 FriendPrompt.BuildToolSchema() 默认 = 核心注册表 schema；AgentPromptBuilder 走注入的注册表",
            FriendPrompt.BuildToolSchema() == ToolRegistry.CreateCore().BuildSchema()
            && typeof(AgentPromptBuilder).GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(ToolRegistry))));
    }

    // ==================================================================
    // 5. 仓储 + 迁移
    // ==================================================================
    private static async Task RepositoryAndMigration()
    {
        // ----- 迁移：全新库从零 Migrate 后 memories 有 Subject 列、默认 0（旧行 = 你）-----
        var migDb = Path.Combine(Path.GetTempPath(), $"dm-smoke-mem-mig-{Guid.NewGuid():N}.db");
        try
        {
            var mf = new global::TestFactory(migDb);
            await using (var db = mf.CreateDbContext())
            {
                await db.Database.MigrateAsync();
            }

            string? dflt = null;
            var hasCol = false;
            await using (var db = mf.CreateDbContext())
            {
                var conn = db.Database.GetDbConnection();
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT dflt_value FROM pragma_table_info('memories') WHERE name='Subject'";
                dflt = cmd.ExecuteScalar()?.ToString();
                hasCol = dflt is not null;

                // 模拟一条「旧数据」：不带 Subject 列插进去 → 读出来应是 You(0)。
                await using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO memories (Id, Content, Reason, CreatedAt, UpdatedAt, Version, DeviceId) "
                    + "VALUES ($id, $c, $r, 1766000000000, 1766000000000, 1, 'old-device')";
                var p = ins.CreateParameter();
                p.ParameterName = "$id"; p.Value = Guid.NewGuid().ToString().ToUpperInvariant();
                ins.Parameters.Add(p);
                var p2 = ins.CreateParameter(); p2.ParameterName = "$c"; p2.Value = "旧数据：他爱喝热水"; ins.Parameters.Add(p2);
                var p3 = ins.CreateParameter(); p3.ParameterName = "$r"; p3.Value = "用户原话：我爱喝热水"; ins.Parameters.Add(p3);
                await ins.ExecuteNonQueryAsync();
            }

            var mrepo = new MemoryRepository(mf);
            var oldRow = (await mrepo.GetAllAsync()).SingleOrDefault(x => x.Content == "旧数据：他爱喝热水");
            C("M-40 迁移 AddMemorySubject：全新库跑迁移后 memories.Subject 存在、默认 0；旧式插入的行走 You",
                hasCol && dflt == "0" && oldRow is not null && oldRow.Subject == MemorySubject.You,
                $"col={hasCol} default={dflt} subject={oldRow?.Subject}");
        }
        finally
        {
            try { File.Delete(migDb); } catch { }
        }

        // ----- 仓储 -----
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-smoke-mem-repo-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new global::TestFactory(dbFile);
            await using (var db = factory.CreateDbContext()) { await db.Database.EnsureCreatedAsync(); }
            var repo = new MemoryRepository(factory);

            var you = await repo.AddAsync("他喜欢猫", "用户原话：我喜欢猫");
            var ai = await repo.AddAsync("它有个妹妹叫小雨", "从人设长出来的", subject: MemorySubject.Ai);
            var we = await repo.AddAsync("你们约好周末看电影", "用户原话：周末一起看电影", subject: MemorySubject.We);

            C("M-41 AddAsync(subject)：三主体各自落库；不给 subject 默认 You",
                you.Subject == MemorySubject.You && ai.Subject == MemorySubject.Ai && we.Subject == MemorySubject.We);

            var all = await repo.GetAllAsync();
            C("M-42 GetAllAsync 仍返回全部三本（按时间倒序），界面自己分组",
                all.Count == 3 && all.Select(x => x.Subject).OrderBy(x => x).SequenceEqual(new[] { MemorySubject.You, MemorySubject.Ai, MemorySubject.We }));

            await repo.UpdateAsync(you.Id, "他喜欢猫和狗", "用户原话：我也喜欢狗", ct: default);
            var kept = await repo.GetByIdAsync(you.Id);
            C("M-43 UpdateAsync 不传 subject → 主体保持不动；传了就改",
                kept!.Content == "他喜欢猫和狗" && kept.Subject == MemorySubject.You
                && (await repo.UpdateAsync(you.Id, kept.Content, kept.Reason, MemorySubject.We)) && (await repo.GetByIdAsync(you.Id))!.Subject == MemorySubject.We);

            await repo.DeleteAsync(ai.Id);
            C("M-44 软删后 GetAllAsync 不见；GetAllIncludingDeletedAsync 能看到墓碑；GetByIdAsync(includeDeleted) 能取到",
                (await repo.GetAllAsync()).All(x => x.Id != ai.Id)
                && (await repo.GetAllIncludingDeletedAsync()).Any(x => x.Id == ai.Id && x.DeletedAt != null)
                && (await repo.GetByIdAsync(ai.Id)) is null
                && (await repo.GetByIdAsync(ai.Id, includeDeleted: true)) is not null);
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }
    }

    // ==================================================================
    // 6. 留痕 + 撤销（ActionLogRepository 的 memories 分支）
    // ==================================================================
    private static async Task UndoAndTrace()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-smoke-mem-undo-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new global::TestFactory(dbFile);
            await using (var db = factory.CreateDbContext()) { await db.Database.EnsureCreatedAsync(); }

            var mem = new MemoryRepository(factory);
            var logs = new ActionLogRepository(factory);
            var items = new ItemRepository(factory);
            var opts = new JsonSerializerOptions();

            static string Snap(MemorySnapshot s) => JsonSerializer.Serialize(s);

            // --- 新建 → 撤销 = 软删（留墓碑） ---
            var m1 = await mem.AddAsync("他喜欢下雨天", "用户原话：我喜欢下雨天", subject: MemorySubject.You);
            var b1 = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Create, m1.Id, null, Snap(MemorySnapshot.From(m1)), "memories")
            }, "记了一条记忆：他喜欢下雨天");
            var undo1 = await logs.UndoBatchAsync(b1);
            var alive1 = await mem.GetAllAsync();
            var tomb1 = (await mem.GetAllIncludingDeletedAsync()).Single(x => x.Id == m1.Id);
            C("M-50 记忆新建进账（memories/Create，BeforeJson=null）→ 撤销 = 软删、留墓碑、日志打 UndoneAt",
                undo1.Success && undo1.UndoneCount == 1 && alive1.Count == 0 && tomb1.DeletedAt != null
                && (await logs.UndoBatchAsync(b1)).Message.Contains("已经撤过了"));

            // --- 改 → 撤销 = 还原（含主体、出处） ---
            var m2 = await mem.AddAsync("他喜欢猫", "用户原话：我喜欢猫", subject: MemorySubject.You);
            var before2 = MemorySnapshot.From(m2);
            await mem.UpdateAsync(m2.Id, "他喜欢猫和狗", "用户原话：我还喜欢狗", MemorySubject.We);
            var after2 = MemorySnapshot.From((await mem.GetByIdAsync(m2.Id))!);
            var b2 = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Update, m2.Id, Snap(before2), Snap(after2), "memories")
            }, "改了一条记忆：他喜欢猫和狗");
            var undo2 = await logs.UndoBatchAsync(b2);
            var restored2 = await mem.GetByIdAsync(m2.Id);
            C("M-51 记忆修改进账（Before/After 全量快照）→ 撤销 = 内容 / 出处 / 主体一起还原",
                undo2.Success && restored2!.Content == "他喜欢猫" && restored2.Reason == "用户原话：我喜欢猫"
                && restored2.Subject == MemorySubject.You);

            // --- 删 → 撤销 = 清墓碑救回来 ---
            var m3 = await mem.AddAsync("你们约好周末看电影", "用户原话：周末一起看电影", subject: MemorySubject.We);
            var before3 = MemorySnapshot.From(m3);
            await mem.DeleteAsync(m3.Id);
            var after3 = before3 with { IsDeleted = true };
            var b3 = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.SoftDelete, m3.Id, Snap(before3), Snap(after3), "memories")
            }, "删了一条记忆：你们约好周末看电影");
            var undo3 = await logs.UndoBatchAsync(b3);
            var alive3 = await mem.GetByIdAsync(m3.Id);
            C("M-52 记忆删除进账（SoftDelete，After.IsDeleted=true）→ 撤销 = 清墓碑救回来（主体还在）",
                undo3.Success && alive3 is not null && alive3.Subject == MemorySubject.We && alive3.DeletedAt == null);

            // --- 冲突：记完日志之后又被改过 → 不硬覆盖 ---
            var m4 = await mem.AddAsync("他怕冷", "用户原话：我怕冷");
            var before4 = MemorySnapshot.From(m4);
            await mem.UpdateAsync(m4.Id, "他怕冷，冬天要穿两件", "用户原话：我怕冷");
            var after4 = MemorySnapshot.From((await mem.GetByIdAsync(m4.Id))!);
            var b4 = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Update, m4.Id, Snap(before4), Snap(after4), "memories")
            }, "改了一条记忆：他怕冷");
            await mem.UpdateAsync(m4.Id, "他怕冷（后来自己又改了一次）", "用户原话：我不怕冷了");
            var conflict4 = await logs.UndoBatchAsync(b4);
            var now4 = await mem.GetByIdAsync(m4.Id);
            C("M-53 记忆撤销冲突：这之后又被改过 → 0 条落库、报哪条冲突、不覆盖后来的改动、日志不算已撤",
                !conflict4.Success && conflict4.UndoneCount == 0 && conflict4.HasConflicts
                && conflict4.Conflicts.Any(c => c.Contains("记忆") && c.Contains("又被改过"))
                && now4!.Content == "他怕冷（后来自己又改了一次）"
                && (await logs.GetUndoableBatchesAsync(50)).Any(x => x.BatchId == b4));

            var force4 = await logs.UndoBatchAsync(b4, force: true);
            C("M-54 记忆撤销冲突后 force → 按快照还原（内容回改前）",
                force4.Success && (await mem.GetByIdAsync(m4.Id))!.Content == "他怕冷");

            // --- 同批：日程 + 记忆共用批次 → 一次全撤 ---
            var it5 = await items.AddAsync("买猫粮");
            var beforeIt5 = ItemSnapshot.From(it5);
            var doneIt5 = (await items.SetStatusAsync(it5.Id, ItemStatus.Done))!;
            var m5 = await mem.AddAsync("他喜欢吃猫粮味的东西", "用户原话：我喜欢猫粮");
            var shared = Guid.NewGuid();
            await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.StatusChange, it5.Id,
                    JsonSerializer.Serialize(beforeIt5), JsonSerializer.Serialize(ItemSnapshot.From(doneIt5)))
            }, "改状态 1 条", batchId: shared);
            await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Create, m5.Id, null, Snap(MemorySnapshot.From(m5)), "memories")
            }, "记了一条记忆：他喜欢吃猫粮味的东西", batchId: shared);

            var undo5 = await logs.UndoBatchAsync(shared);
            C("M-55 同批（日程 + 记忆）共用一个 BatchId → 撤一次：日程回待办、记忆进墓碑",
                undo5.Success && undo5.UndoneCount == 2
                && (await items.GetByIdAsync(it5.Id))!.Status == ItemStatus.Pending
                && (await mem.GetAllAsync()).All(x => x.Id != m5.Id)
                && (await mem.GetByIdAsync(m5.Id, includeDeleted: true))!.DeletedAt != null);

            // --- 快照往返 ---
            var snap = new MemorySnapshot { Content = "a", Reason = "b", Subject = MemorySubject.Ai, IsDeleted = true };
            var round = JsonSerializer.Deserialize<MemorySnapshot>(JsonSerializer.Serialize(snap, opts), opts)!;
            var e = new AiMemory();
            round.ApplyTo(e);
            C("M-56 MemorySnapshot 往返：Content / Reason / Subject / IsDeleted 都还原（墓碑时刻另算）",
                e.Content == "a" && e.Reason == "b" && e.Subject == MemorySubject.Ai && e.DeletedAt != null);
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }
    }

    // ==================================================================
    // 7. AgentService 假模型行为
    // ==================================================================
    private static async Task AgentMemory()
    {
        // --- 自己记：不用先说「记住」；subject / 出处 / 留痕 / 可撤 ---
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("记下了。", new { op = "save_memory", content = "他喜欢猫", source = "我喜欢猫", subject = "you" });
            var r = await SendAsync(h, U("我喜欢猫"));
            var all = await h.Memories.GetAllAsync();
            var batchRows = await h.Logs.GetUndoableBatchesAsync(10);
            C("M-60 它自己记：用户没先说『记住』也记下；subject=you、出处『用户原话：…』；写 memories 日志、有批次可撤",
                r.Outcomes.SingleOrDefault() is { Ok: true, Op: "save_memory" }
                && all.Count == 1 && all[0].Content == "他喜欢猫" && all[0].Subject == MemorySubject.You
                && all[0].Reason == "用户原话：我喜欢猫"
                && r.BatchId is not null && batchRows.Any(x => x.BatchId == r.BatchId) && batchRows.Count == 1,
                $"reply=「{r.Reply}」reason=「{all.FirstOrDefault()?.Reason}」batch={r.BatchId is not null}");
        }

        // --- 三主体：ai（可虚构、出处原样）/ we / 缺省 you ---
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("好，都记下了。",
                new { op = "save_memory", content = "它有个妹妹叫小雨", source = "从人设长出来的", subject = "ai" },
                new { op = "save_memory", content = "你们约好周末看电影", source = "上周说好的", subject = "we" },
                new { op = "save_memory", content = "他怕冷", source = "我怕冷" });
            var r = await SendAsync(h, U("记一下：你有个妹妹叫小雨，我们周末看电影，我怕冷"));
            var all = await h.Memories.GetAllAsync();
            var ai = all.SingleOrDefault(x => x.Content == "它有个妹妹叫小雨");
            var we = all.SingleOrDefault(x => x.Content == "你们约好周末看电影");
            var you = all.SingleOrDefault(x => x.Content == "他怕冷");
            C("M-61 三主体落对：ai / we / 缺省 you；ai 的出处原样（不硬加『用户原话』）；同一轮三条共一个撤销批次",
                ai is { Subject: MemorySubject.Ai } && ai.Reason == "从人设长出来的"
                && we is { Subject: MemorySubject.We } && we.Reason == "用户原话：上周说好的"
                && you is { Subject: MemorySubject.You } && you.Reason == "用户原话：我怕冷"
                && r.Outcomes.Count == 3 && r.Outcomes.All(o => o.Ok) && r.BatchId is not null
                && (await h.Logs.GetUndoableBatchesAsync(10)).Count == 1
                && (await h.Logs.GetUndoableBatchesAsync(10))[0].BatchId == r.BatchId,
                string.Join(" | ", all.Select(x => $"{x.Subject}:{x.Content}:{x.Reason}")));
        }

        // --- 重复不重复记、不产生新批 ---
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("记下了。", new { op = "save_memory", content = "他喜欢猫", source = "我喜欢猫" });
            await SendAsync(h, U("我喜欢猫"));
            h.Ai.Reply("这个记过啦。", new { op = "save_memory", content = "他喜欢猫", source = "我喜欢猫" });
            var r2 = await SendAsync(h, U("我喜欢猫"), A("记下了。"), U("我喜欢猫"));
            C("M-62 同一内容不重复记、也不产生新批次（BatchId=null、日志仍 1 条）",
                r2.Outcomes.SingleOrDefault() is { Ok: true } && r2.Outcomes[0].Detail.Contains("之前已经记过")
                && (await h.Memories.GetAllAsync()).Count == 1
                && (await h.Logs.GetUndoableBatchesAsync(10)).Count == 1 && r2.BatchId is null);
        }

        // --- 排除表（「这条别记」）---
        {
            await using var h = await MemHarness.CreateAsync();
            await h.Policy.AddMemoryExclusionAsync("香菜");
            h.Ai.Reply("好。", new { op = "save_memory", content = "他讨厌香菜", source = "我讨厌香菜" });
            var r = await SendAsync(h, U("我讨厌香菜"));
            C("M-63 用户说过『别记』的内容：模型要记也拒（不进库、不写日志）",
                r.Outcomes.SingleOrDefault() is { Ok: false } && (await h.Memories.GetAllAsync()).Count == 0
                && (await h.Logs.GetUndoableBatchesAsync(10)).Count == 0);
        }

        // --- update_memory：改内容 / 改主体 / 保出处；留痕；撤销还原 ---
        // --- 模型只写泛称「他的原话」当出处（2026-12-23 真模型 E2E 实测）：不算出处，用用户这轮原话兜底 ---
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("记下了。", new { op = "save_memory", content = "他很怕冷", source = "他的原话" });
            var r = await SendAsync(h, U("记住：我怕冷"));
            var m = (await h.Memories.GetAllAsync()).SingleOrDefault();
            C("M-63b 模型只写泛称『他的原话』当出处 → 剥掉泛称、用用户这轮原话兜底（不把「他的原话」当出处存进去）",
                r.Outcomes.SingleOrDefault() is { Ok: true } && m is not null
                && m.Reason == "用户原话：记住：我怕冷" && r.Outcomes[0].Detail.Contains("出处：记住：我怕冷"),
                $"reason=「{m?.Reason}」detail=「{r.Outcomes.FirstOrDefault()?.Detail}」");
        }
        {
            await using var h = await MemHarness.CreateAsync();
            var m = await h.Memories.AddAsync("他喜欢猫", "用户原话：我喜欢猫", subject: MemorySubject.You);
            h.Ai.Reply("改好了。", new { op = "update_memory", id = m.Id, content = "他喜欢猫和狗", source = "我也喜欢狗" });
            var r = await SendAsync(h, U("不对，我喜欢猫和狗"));
            var after = await h.Memories.GetByIdAsync(m.Id);
            var undo = r.BatchId is null ? null : await h.Logs.UndoBatchAsync(r.BatchId.Value);
            var restored = await h.Memories.GetByIdAsync(m.Id);
            C("M-64 update_memory：改内容 + 更新出处、主体不变；写 Update 日志；撤销还原成改前",
                r.Outcomes.SingleOrDefault() is { Ok: true, Op: "update_memory" }
                && after!.Content == "他喜欢猫和狗" && after.Reason == "用户原话：我也喜欢狗" && after.Subject == MemorySubject.You
                && undo is { Success: true } && restored!.Content == "他喜欢猫" && restored.Reason == "用户原话：我喜欢猫");
        }
        {
            await using var h = await MemHarness.CreateAsync();
            var m = await h.Memories.AddAsync("他喜欢猫", "用户原话：我喜欢猫");
            h.Ai.Reply("好，挪到它自己那本。", new { op = "update_memory", id = m.Id, content = "它喜欢下雨天", subject = "ai" });
            await SendAsync(h, U("那条改成关于你的吧：你喜欢下雨天"));
            var after = await h.Memories.GetByIdAsync(m.Id);
            C("M-65 update_memory 可改主体（you → ai）；没给 source 就沿用原出处",
                after!.Content == "它喜欢下雨天" && after.Subject == MemorySubject.Ai && after.Reason == "用户原话：我喜欢猫");
        }
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("没找到。", new { op = "update_memory", id = Guid.NewGuid(), content = "x" });
            var r = await SendAsync(h, U("改一下那条"));
            C("M-66 update_memory 找不到 id → 失败、不写日志、不产生批次",
                r.Outcomes.SingleOrDefault() is { Ok: false } && r.BatchId is null
                && (await h.Logs.GetUndoableBatchesAsync(10)).Count == 0);
        }

        // --- delete_memory：仍走两轮确认；删成功写 SoftDelete 日志、可撤 ---
        {
            await using var h = await MemHarness.CreateAsync(highImpact: true);
            var m = await h.Memories.AddAsync("他喜欢猫", "用户原话：我喜欢猫");
            h.Ai.Reply("好的。", new { op = "delete_memory", id = m.Id, confirmed = true });
            var r1 = await SendAsync(h, U("把「他喜欢猫」那条记忆删掉"));
            var stillThere = await h.Memories.GetByIdAsync(m.Id);
            h.Ai.Reply("删了。", new { op = "delete_memory", id = m.Id, confirmed = true });
            var r2 = await SendAsync(h, U("把「他喜欢猫」那条记忆删掉"), A("好的。"), U("确认删除"));
            var gone = await h.Memories.GetAllAsync();
            var tomb = await h.Memories.GetByIdAsync(m.Id, includeDeleted: true);
            var undo = r2.BatchId is null ? null : await h.Logs.UndoBatchAsync(r2.BatchId.Value);
            var back = await h.Memories.GetByIdAsync(m.Id);
            C("M-67 delete_memory：第一轮不删（高影响门），确认后才删；删写 SoftDelete 日志（带改前快照）；撤销清墓碑救回",
                r1.Outcomes.SingleOrDefault() is { Ok: false } && stillThere is not null
                && r2.Outcomes.SingleOrDefault() is { Ok: true, Op: "delete_memory" }
                && gone.All(x => x.Id != m.Id) && tomb!.DeletedAt != null
                && undo is { Success: true } && back is not null && back.DeletedAt == null && back.Content == "他喜欢猫");
        }

        // --- undo_last：撤销上一批；回复用事实句；撤完不长回来；用户再说「记住…」才重新记 ---
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("记下了。", new { op = "save_memory", content = "他喜欢猫", source = "我喜欢猫" });
            var r1 = await SendAsync(h, U("我喜欢猫"));
            var firstId = (await h.Memories.GetAllAsync()).Single().Id;

            h.Ai.Reply("好，撤销了。", new { op = "undo_last" });
            var r2 = await SendAsync(h, U("我喜欢猫"), A("记下了。"), U("撤销刚才的"));
            C("M-68 undo_last 撤掉刚记下的记忆：alive=0、墓碑在；回复是成功事实句（含『记了一条记忆』）",
                r1.BatchId is not null && r2.Outcomes.SingleOrDefault() is { Ok: true, Op: "undo_last" }
                && (await h.Memories.GetAllAsync()).Count == 0
                && (await h.Memories.GetAllIncludingDeletedAsync()).Single().DeletedAt != null
                && r2.Reply.Contains("已撤销上一批 AI 改动") && r2.Reply.Contains("记了一条记忆"));

            h.Ai.Reply("记下了。", new { op = "save_memory", content = "他喜欢猫", source = "我喜欢猫" });
            var r3 = await SendAsync(h, U("我又想起我喜欢猫"), A("好，撤销了。"), U("撤销刚才的"), A("已撤销。"), U("我又想起我喜欢猫"));
            C("M-69 撤了不长回来：它自己又顺手记同一条 → 被拒（alive 仍 0）；不是硬说成功",
                r3.Outcomes.SingleOrDefault() is { Ok: false }
                && (await h.Memories.GetAllAsync()).Count == 0 && r3.BatchId is null
                && r3.Reply.Contains("不会自己又记回来"),
                $"ok={r3.Outcomes.FirstOrDefault()?.Ok} reply=「{r3.Reply}」");

            h.Ai.Reply("记下了。", new { op = "save_memory", content = "他喜欢猫", source = "我喜欢猫" });
            var r4 = await SendAsync(h, U("记住：我喜欢猫"));
            var alive4 = await h.Memories.GetAllAsync();
            C("M-70 用户明确再说一遍『记住…』→ 算新的，可以重新记（新 id，旧墓碑还在）",
                r4.Outcomes.SingleOrDefault() is { Ok: true } && alive4.Count == 1 && alive4[0].Id != firstId
                && (await h.Memories.GetAllIncludingDeletedAsync()).Count(x => x.DeletedAt != null) == 1);
        }

        // --- 同轮：新建日程 + 记记忆 → 共用一个撤销批次；撤一次一起回原样 ---
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("好，都办了。",
                new { op = "create_item", title = "买猫粮" },
                new { op = "save_memory", content = "他喜欢吃猫粮味的东西", source = "我喜欢猫粮" });
            var r = await SendAsync(h, U("记一下我喜欢猫粮，再帮我加一条买猫粮"));
            var batches = await h.Logs.GetUndoableBatchesAsync(10);
            var undo = r.BatchId is null ? null : await h.Logs.UndoBatchAsync(r.BatchId.Value);
            C("M-71 同一轮『建日程 + 记记忆』共用一个 BatchId（库里只 1 批、2 条日志）；撤一次：日程软删 + 记忆进墓碑",
                r.BatchId is not null && batches.Count == 1 && batches[0].BatchId == r.BatchId && batches[0].EntryCount == 2
                && r.Outcomes.Count == 2 && r.Outcomes.All(o => o.Ok)
                && undo is { Success: true, UndoneCount: 2 }
                && (await h.Memories.GetAllAsync()).Count == 0
                && (await h.Logs.GetUndoableBatchesAsync(10)).Count == 0,
                $"batches={batches.Count} entries={(batches.Count > 0 ? batches[0].EntryCount : -1)} batch={r.BatchId is not null}");
        }

        // --- 自动想起：相关才附、不相关不附；块里有原文 + id + 主体标签 ---
        {
            await using var h = await MemHarness.CreateAsync();
            await h.Memories.AddAsync("他在准备考研，每天去图书馆", "用户原话：我在准备考研");
            await h.Memories.AddAsync("它有个妹妹叫小雨", "从人设长出来的", subject: MemorySubject.Ai);
            h.Ai.Reply("辛苦啦，考研要紧，也别熬太晚。");
            var r = await SendAsync(h, U("我最近准备考研好累"));
            var body = Flat(h.Ai.Bodies.Last());
            C("M-72 自动想起（相关）：上下文带上原文 2–5 条、id、[你] 标签；不主动提；最终正常答",
                body.Contains("【它记得的") && body.Contains("他在准备考研，每天去图书馆")
                && body.Contains("[你]") && body.Contains("id=") && body.Contains("不主动提")
                && !body.Contains("妹妹叫小雨")
                && r.Reply.Contains("辛苦啦"));
        }
        {
            await using var h = await MemHarness.CreateAsync();
            await h.Memories.AddAsync("他在准备考研，每天去图书馆", "用户原话：我在准备考研");
            h.Ai.Reply("还行，今天挺暖和的。");
            await SendAsync(h, U("今天天气怎么样"));
            var body = Flat(h.Ai.Bodies.Last());
            C("M-73 自动想起（不相关）：不附「它记得的」那块背景（不硬塞旧事）",
                !body.Contains("【它记得的") && !body.Contains("他在准备考研"));
        }

        // --- 摘要常驻 prompt：AgentPromptBuilder 读 policy 里的摘要；没有就不写那段 ---
        {
            await using var h = await MemHarness.CreateAsync();
            var pb = new AgentPromptBuilder(h.Policy, ToolRegistry.CreateCore());
            var day = new DateOnly(2026, 12, 23);
            var now = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.FromHours(8));
            var none = await pb.Build(day, now, CancellationToken.None);
            await h.Policy.SetAsync(PolicyKeys.AiMemorySummary, "他是个正在准备考研的人，爱喝美式；你们约好周末看电影。", PolicySource.Ai);
            var withSummary = await pb.Build(day, now, CancellationToken.None);
            h.Ai.Reply("嗯，我记得。");
            await SendAsync(h, U("你记得我什么"));
            var body = Flat(h.Ai.Bodies.Last());
            C("M-74 摘要常驻 system prompt：有摘要才出现「你眼里的他」块；对话请求里带上；没有摘要时没这段",
                !none.Contains("【你眼里的他") && withSummary.Contains("【你眼里的他") && withSummary.Contains("准备考研的人")
                && body.Contains("你眼里的他") && body.Contains("准备考研的人"));
        }

        // --- 未知 op：清单来自注册表（含 update_memory），用户 Detail 不带工具名 ---
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("好的。", new { op = "add_rule", ruleKind = "tone" });
            var r = await SendAsync(h, U("帮我定个规矩"));
            var o = r.Outcomes.SingleOrDefault();
            C("M-75 未知 op：Detail 只有用户短句；ModelDetail 的『可用工具』来自注册表（含 update_memory / recall_memory / save_memory）",
                o is { Ok: false } && o.Detail == "不认识这个操作「add_rule」，这次没有执行。"
                && o.ModelDetail is not null && o.ModelDetail.Contains("update_memory") && o.ModelDetail.Contains("save_memory")
                && o.ModelDetail.Contains("recall_memory") && !o.Detail.Contains("save_memory"));
        }

        // --- 对话请求里的工具 schema 来自注册表（含新工具 + 新记忆口径）---
        {
            await using var h = await MemHarness.CreateAsync();
            h.Ai.Reply("好。");
            await SendAsync(h, U("在吗"));
            var body = Flat(h.Ai.Bodies.Last());
            C("M-76 发出去的 schema 含 update_memory 与新记忆口径（三主体 / 不用先说记住 / recall 全量）",
                body.Contains("update_memory") && body.Contains("subject（必填") && body.Contains("不用等他先说")
                && body.Contains("三本") && body.Contains("不再只回最新 30 条"));
        }
    }

    // ==================================================================
    // 8. MemorySummaryService（真 AiProxy → 假 handler）
    // ==================================================================
    private static async Task SummaryService()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-smoke-mem-sum-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new global::TestFactory(dbFile);
            await using (var db = factory.CreateDbContext()) { await db.Database.EnsureCreatedAsync(); }

            var policy = new PolicyRepository(factory);
            var mem = new MemoryRepository(factory);
            var ai = new ScriptedAi();
            var proxy = MakeProxy(ai);
            var svc = new MemorySummaryService(proxy, mem, policy, NullLogger<MemorySummaryService>.Instance);

            var you = await mem.AddAsync("他在准备考研", "用户原话：我在准备考研");
            var we = await mem.AddAsync("你们约好周末看电影", "用户原话：周末一起看电影", subject: MemorySubject.We);
            var role = await mem.AddAsync("它有个妹妹叫小雨", "从人设长出来的", subject: MemorySubject.Ai);

            ai.ReplyRaw("{\"summary\":\"他是个正在准备考研的人；你们约好周末一起看电影。\"}");
            var s1 = await svc.EnsureFreshAsync();
            var stored1 = await policy.GetRawAsync(PolicyKeys.AiMemorySummary);
            var sig1 = await policy.GetRawAsync(PolicyKeys.AiMemorySummarySignature);
            var promptBody = Flat(ai.Bodies.Last());
            C("M-80 首次取摘要：调模型生成、存 policy（摘要 + 签名）；提示词只喂你 / 你们，不喂它自己的事",
                ai.Calls == 1 && s1.Contains("准备考研的人") && stored1 == s1
                && sig1 == MemorySummaryText.ComputeSignature(await mem.GetAllAsync())
                && promptBody.Contains("他在准备考研") && promptBody.Contains("你们约好周末看电影") && !promptBody.Contains("妹妹叫小雨"));

            var s2 = await svc.EnsureFreshAsync();
            C("M-81 条目没变 → 再取不调模型，直接返回已存摘要（签名一致）", ai.Calls == 1 && s2 == s1);

            ai.ReplyRaw("{\"summary\":\"他还在准备考研，最近又加了一条：他喜欢猫。\"}");
            await mem.AddAsync("他喜欢猫", "用户原话：我喜欢猫");
            var s3 = await svc.EnsureFreshAsync();
            C("M-82 条目变了（新记一条）→ 签名对不上 → 自动重算，存新摘要与新签名",
                ai.Calls == 2 && s3.Contains("他喜欢猫")
                && await policy.GetRawAsync(PolicyKeys.AiMemorySummary) == s3
                && await policy.GetRawAsync(PolicyKeys.AiMemorySummarySignature) == MemorySummaryText.ComputeSignature(await mem.GetAllAsync()));

            ai.ReplyRaw("{\"summary\":\"他喜欢猫，也在准备考研。\"}");
            var s4 = await svc.EnsureFreshAsync(force: true);
            C("M-83 force=true → 不管签名都重算", ai.Calls == 3 && s4.Contains("也在准备考研") && s4 != s3);

            // 失败：保留旧摘要（不抛、不清空）。
            ai.FailStatus = 400;
            await mem.AddAsync("他怕冷", "用户原话：我怕冷");
            var s5 = await svc.EnsureFreshAsync();
            C("M-84 调模型失败：保留旧摘要、不抛、不清空（下次再试）——签名仍未更新",
                s5 == s4 && await policy.GetRawAsync(PolicyKeys.AiMemorySummary) == s4
                && await policy.GetRawAsync(PolicyKeys.AiMemorySummarySignature) != MemorySummaryText.ComputeSignature(await mem.GetAllAsync()));

            // 恢复：下次成功即刷新。
            ai.FailStatus = 0;
            ai.ReplyRaw("{\"summary\":\"他怕冷，喜欢猫，也在准备考研。\"}");
            var s6 = await svc.EnsureFreshAsync();
            C("M-85 失败后再取：补算成功 → 摘要更新、签名更新", s6.Contains("他怕冷")
                && await policy.GetRawAsync(PolicyKeys.AiMemorySummary) == s6
                && await policy.GetRawAsync(PolicyKeys.AiMemorySummarySignature) == MemorySummaryText.ComputeSignature(await mem.GetAllAsync()));

            // 撤销 / 删光「你 / 你们」→ 摘要跟着变（重算；没有可写的条目就清空）。
            await mem.DeleteAsync(you.Id);
            await mem.DeleteAsync(we.Id);
            var beforeCalls = ai.Calls;
            ai.ReplyRaw("{\"summary\":\"他喜欢猫，怕冷。\"}");
            var s7 = await svc.EnsureFreshAsync();
            C("M-86 删掉 / 撤销条目后签名变 → 摘要跟着重算（不再提被删的那条）",
                ai.Calls == beforeCalls + 1 && s7.Contains("喜欢猫") && !s7.Contains("考研"));

            await mem.DeleteAsync((await mem.GetAllAsync()).Single(x => x.Content == "他喜欢猫").Id);
            await mem.DeleteAsync((await mem.GetAllAsync()).Single(x => x.Content == "他怕冷").Id);
            var callsBeforeEmpty = ai.Calls;
            var s8 = await svc.EnsureFreshAsync();
            C("M-87 你 / 你们条目全删光（只剩它自己的事）→ 摘要是空、不调模型、清掉旧摘要",
                s8 == "" && ai.Calls == callsBeforeEmpty
                && (await policy.GetRawAsync(PolicyKeys.AiMemorySummary)) == "");

            C("M-88 摘要 / 签名进的是 policy 表（不是新表）：AiMemorySummary / AiMemorySummarySignature 键在库",
                (await policy.GetRawAsync(PolicyKeys.AiMemorySummarySignature)) != null
                && PolicyKeys.AiMemorySummary == "ai.memory.summary"
                && PolicyKeys.AiMemorySummarySignature == "ai.memory.summary.sig");
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }
    }

    // ==================================================================
    // 9. 记忆整理（蒸馏）接回
    // ==================================================================
    private static async Task Distill()
    {
        var hour = 4;
        var today = DayBoundary.Resolve(DateTimeOffset.Now, hour);
        var yesterday = today.AddDays(-1);

        async Task<(global::TestFactory Factory, MemoryService Svc, MemoryRepository Mem, PolicyRepository Policy, ChatRepository Chat, ScriptedAi Ai, string DbFile)> SetupAsync()
        {
            var file = Path.Combine(Path.GetTempPath(), $"dm-smoke-mem-distill-{Guid.NewGuid():N}.db");
            var f = new global::TestFactory(file);
            await using (var db = f.CreateDbContext()) { await db.Database.EnsureCreatedAsync(); }
            var policy = new PolicyRepository(f);
            await policy.SetDayStartHourAsync(hour);
            var mem = new MemoryRepository(f);
            var chat = new ChatRepository(f);
            var ai = new ScriptedAi();
            var svc = new MemoryService(MakeProxy(ai), mem, chat, policy, NullLogger<MemoryService>.Instance);
            return (f, svc, mem, policy, chat, ai, file);
        }

        async Task AddChatAsync(global::TestFactory f, string role, string text, DateTimeOffset at)
        {
            await using var db = f.CreateDbContext();
            db.ChatMessages.Add(new CoreChatMessage { Role = role, Text = text, CreatedAt = at, UpdatedAt = at, Version = 1 });
            await db.SaveChangesAsync();
        }

        // --- 正常提炼：subject 落库；提示词三主体；旧数据不动 ---
        {
            var (f, svc, mem, policy, chat, ai, file) = await SetupAsync();
            try
            {
                var yAt = new DateTimeOffset(yesterday.ToDateTime(new TimeOnly(20, 0)), TimeSpan.FromHours(8));
                await AddChatAsync(f, "user", "我最近在准备考研，特别喜欢喝美式。", yAt);
                await AddChatAsync(f, "assistant", "加油，别熬太晚。", yAt.AddMinutes(1));
                ai.ReplyRaw("{\"memories\":["
                    + "{\"content\":\"他在准备考研\",\"reason\":\"他说的\",\"subject\":\"you\"},"
                    + "{\"content\":\"他喜欢喝美式\",\"reason\":\"他说的\",\"subject\":\"you\"},"
                    + "{\"content\":\"它有个妹妹叫小雨\",\"reason\":\"从人设长出来的\",\"subject\":\"ai\"},"
                    + "{\"content\":\"你们约好周末一起看电影\",\"reason\":\"约定\",\"subject\":\"we\"}]}");
                var res = await svc.DistillAsync(yesterday);
                var all = await mem.GetAllAsync();
                var body = Flat(ai.Bodies.Last());
                C("M-90 蒸馏接回：从昨天对话提炼出 4 条（Ok=true, Added=4）；subject 落对（you / ai / we）；提示词带三主体与『不记统计规律』",
                    res.Ok && res.Added == 4 && all.Count == 4
                    && all.Count(x => x.Subject == MemorySubject.You) == 2
                    && all.Single(x => x.Content == "它有个妹妹叫小雨").Subject == MemorySubject.Ai
                    && all.Single(x => x.Content == "你们约好周末一起看电影").Subject == MemorySubject.We
                    && body.Contains("三本") && body.Contains("subject") && body.Contains("不记统计规律") && body.Contains("必填"),
                    $"ok={res.Ok} added={res.Added} all={all.Count}");
            }
            finally { try { File.Delete(file); } catch { } }
        }

        // --- 日界：昨天凌晨 1:30 的话（属前天）不算昨天；昨天没对话 → 成功、0 条、不调模型 ---
        {
            var (f, svc, mem, policy, chat, ai, file) = await SetupAsync();
            try
            {
                var earlyAt = new DateTimeOffset(yesterday.ToDateTime(new TimeOnly(1, 30)), TimeSpan.FromHours(8));
                await AddChatAsync(f, "user", "凌晨一点半说的话", earlyAt);
                var res = await svc.DistillAsync(yesterday);
                var callsAfterYesterday = ai.Calls;
                var resPrev = await svc.DistillAsync(yesterday.AddDays(-1));
                C("M-91 蒸馏按日界算『昨天』：昨天 01:30 的话归前天（不进昨天那份 → 不调模型）；前天那份才看得到它",
                    res.Ok && res.Added == 0 && callsAfterYesterday == 0 && resPrev.Ok && resPrev.Added == 0 && ai.Calls == 1,
                    $"ok={res.Ok} added={res.Added} callsAfterY={callsAfterYesterday} prevOk={resPrev.Ok} calls={ai.Calls}");
            }
            finally { try { File.Delete(file); } catch { } }
        }

        // --- 不长回来：墓碑原文 / 排除表 → 模型再提也跳过 ---
        {
            var (f, svc, mem, policy, chat, ai, file) = await SetupAsync();
            try
            {
                var yAt = new DateTimeOffset(yesterday.ToDateTime(new TimeOnly(21, 0)), TimeSpan.FromHours(8));
                await AddChatAsync(f, "user", "我喜欢喝美式，我讨厌香菜。", yAt);
                var old = await mem.AddAsync("他喜欢喝美式", "用户原话：我喜欢喝美式");
                await mem.DeleteAsync(old.Id);
                await policy.AddMemoryExclusionAsync("香菜");
                ai.ReplyRaw("{\"memories\":["
                    + "{\"content\":\"他喜欢喝美式\",\"reason\":\"他说的\",\"subject\":\"you\"},"
                    + "{\"content\":\"他讨厌香菜\",\"reason\":\"他说的\",\"subject\":\"you\"},"
                    + "{\"content\":\"他最近在改喝拿铁\",\"reason\":\"他说的\",\"subject\":\"you\"}]}");
                var res = await svc.DistillAsync(yesterday);
                var all = await mem.GetAllAsync();
                C("M-92 撤了 / 删了不长回来 + 别记：被删原文与排除内容都被跳过，只落新的一条",
                    res.Ok && res.Added == 1 && all.Count == 1 && all[0].Content == "他最近在改喝拿铁"
                    && (await mem.GetAllIncludingDeletedAsync()).Count(x => x.DeletedAt != null) == 1,
                    string.Join(" | ", all.Select(x => x.Content)));
            }
            finally { try { File.Delete(file); } catch { } }
        }

        // --- replacesId：新说法顶掉旧条（不新增一条） ---
        {
            var (f, svc, mem, policy, chat, ai, file) = await SetupAsync();
            try
            {
                var yAt = new DateTimeOffset(yesterday.ToDateTime(new TimeOnly(21, 0)), TimeSpan.FromHours(8));
                await AddChatAsync(f, "user", "我考研改成考公了。", yAt);
                var old = await mem.AddAsync("他在准备考研", "用户原话：我在准备考研");
                ai.ReplyRaw("{\"memories\":[{\"content\":\"他在准备考公\",\"reason\":\"他说的\",\"subject\":\"you\",\"replacesId\":\"" + old.Id + "\"}]}");
                var res = await svc.DistillAsync(yesterday);
                var all = await mem.GetAllAsync();
                C("M-93 蒸馏 replacesId：同一件事的新说法顶掉旧条（条数不增，旧条内容被换掉）",
                    res.Ok && res.Added == 1 && all.Count == 1 && all[0].Id == old.Id && all[0].Content == "他在准备考公");
            }
            finally { try { File.Delete(file); } catch { } }
        }

        // --- AI 失败：Ok=false（App 今天不记已整理、下次再试）---
        {
            var (f, svc, mem, policy, chat, ai, file) = await SetupAsync();
            try
            {
                var yAt = new DateTimeOffset(yesterday.ToDateTime(new TimeOnly(21, 0)), TimeSpan.FromHours(8));
                await AddChatAsync(f, "user", "说点什么", yAt);
                ai.FailStatus = 400;
                var res = await svc.DistillAsync(yesterday);
                C("M-94 蒸馏调模型失败 → Ok=false、Added=0（不是假装成功）", !res.Ok && res.Added == 0);
            }
            finally { try { File.Delete(file); } catch { } }
        }
    }

    // ==================================================================
    // 10. 源码 / 接线断言
    // ==================================================================
    private static void SourceWiring()
    {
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
            C("M-99 找到 src 目录（源码断言）", false, "找不到 src");
            return;
        }

        var api = Path.Combine(src, "DayManager.Api");
        var agent = string.Join(Environment.NewLine,
            Directory.GetFiles(Path.Combine(api, "Modules", "Chat"), "AgentService*.cs")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(File.ReadAllText));
        var agentHelpers = File.ReadAllText(Path.Combine(api, "Modules", "Chat", "AgentService.Helpers.cs"));
        var prompt = File.ReadAllText(Path.Combine(src, "DayManager.Core", "Modules", "Chat", "FriendPrompt.cs"));
        var pb = File.ReadAllText(Path.Combine(api, "Modules", "Chat", "AgentPromptBuilder.cs"));
        var program = File.ReadAllText(Path.Combine(api, "Program.cs"));
        var endpoints = File.ReadAllText(Path.Combine(api, "Program.Endpoints.Memory.cs"));
        var memSvc = File.ReadAllText(Path.Combine(api, "Modules", "Memory", "MemoryService.cs"));

        C("M-95 提示词：不再写『用户明确说记住才记』；改为自己记 + 三主体 + 摘要块 + 自动想起说明",
            !prompt.Contains("用户明确说「记住…」时才记")
            && prompt.Contains("不用等他先说「记住…」")
            && prompt.Contains("【你眼里的他") && prompt.Contains("它自己的事")
            && prompt.Contains("它记得的（可能相关）"));

        C("M-96 AgentService 接线：用注入的注册表（schema / 未知 op 清单）；摘要先 EnsureFresh；自动想起 MemoryRecall；记忆走统一批次",
            agent.Contains("_promptBuilder.BuildToolSchema()")
            && agent.Contains("_registry.KnownOpsForError()")
            && agent.Contains("_summary.EnsureFreshAsync")
            && agent.Contains("MemoryRecall.BuildBlock")
            && agent.Contains("IsSaveMemory(a) || IsUpdateMemory(a) || IsDeleteMemory(a)")
            && agent.Contains("batchId = memBatch ?? batchId"));

        C("M-97 记忆写入留痕：Save / Update / Delete 都 LogBatchAsync（TargetType=memories）；墓碑 / 排除 / 明确说记住 才重记",
            agentHelpers.Contains("LogBatchAsync(") && agentHelpers.Contains("\"memories\"")
            && agentHelpers.Contains("MemorySnapshot.From(created)") && agentHelpers.Contains("MemorySnapshot.From(target)")
            && agentHelpers.Contains("GetAllIncludingDeletedAsync") && agentHelpers.Contains("ExplicitlyAskedToRemember")
            && agentHelpers.Contains("MemorySubjectText.Parse(a.Subject)"));

        C("M-98 接线：DI 注册 ToolRegistry + MemorySummaryService；端点有 /api/memories/summary；蒸馏失败非 2xx；PromptBuilder 读摘要、用注入注册表",
            program.Contains("AddSingleton<MemorySummaryService>") && program.Contains("ToolRegistry.CreateCore()")
            && endpoints.Contains("/api/memories/summary") && endpoints.Contains("Status502BadGateway")
            && memSvc.Contains("MemoryDistillResult") && memSvc.Contains("GetAllIncludingDeletedAsync")
            && pb.Contains("PolicyKeys.AiMemorySummary") && pb.Contains("_tools.BuildSchema()"));

        C("M-99 FriendPrompt 的 Build 多了可选记忆摘要参数（旧 4 参调用照旧可用）；BuildToolSchema 走注册表",
            typeof(FriendPrompt).GetMethod("Build")!.GetParameters().Length == 5
            && FriendPrompt.Build(null, new DateOnly(2026, 12, 23), DateTimeOffset.Now, 4) is { Length: > 0 } s4
            && !s4.Contains("【你眼里的他")
            && FriendPrompt.Build(null, new DateOnly(2026, 12, 23), DateTimeOffset.Now, 4, "摘要正文")!.Contains("摘要正文"));
    }

    // ==================================================================
    // 假模型 / 临时库 / 小工具
    // ==================================================================
    private static ApiChat U(string content) => new() { Role = "user", Content = content };
    private static ApiChat A(string content) => new() { Role = "assistant", Content = content };

    private static async Task<AgentResult> SendAsync(MemHarness h, params ApiChat[] history) =>
        await h.Agent.ChatAsync(history, new DateOnly(2026, 12, 23), null, null, CancellationToken.None);

    private static AiProxy MakeProxy(ScriptedAi ai) =>
        new(new StubHttpClientFactory(ai), new StubAiOptions(), NullLogger<AiProxy>.Instance);

    /// <summary>
    /// 请求体是 JSON（默认编码会把中文转成 \uXXXX）——把里面所有字符串值解出来拼成一段，方便按中文断言。
    /// 不是 JSON 就原样返回。
    /// </summary>
    private static string Flat(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var sb = new StringBuilder();

            void Walk(JsonElement e)
            {
                switch (e.ValueKind)
                {
                    case JsonValueKind.Object:
                        foreach (var p in e.EnumerateObject()) Walk(p.Value);
                        break;
                    case JsonValueKind.Array:
                        foreach (var x in e.EnumerateArray()) Walk(x);
                        break;
                    case JsonValueKind.String:
                        var s = e.GetString();
                        if (!string.IsNullOrEmpty(s)) sb.AppendLine(s);
                        break;
                }
            }

            Walk(doc.RootElement);
            return sb.ToString();
        }
        catch (JsonException)
        {
            return body;
        }
    }

    private sealed class ScriptedAi : HttpMessageHandler
    {
        private const string Fallback = "{\"reply\":\"（脚本已用完）\",\"actions\":[]}";
        private readonly Queue<string> _replies = new();
        public int Calls { get; private set; }
        public List<string> Bodies { get; } = new();
        public int FailStatus { get; set; }

        public void Reply(string reply, params object[] actions) =>
            _replies.Enqueue(JsonSerializer.Serialize(new { reply, actions }));

        public void ReplyRaw(string content) => _replies.Enqueue(content);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);

            if (FailStatus != 0)
            {
                return new HttpResponseMessage((HttpStatusCode)FailStatus)
                {
                    Content = new StringContent("{\"error\":\"stub fail\"}", Encoding.UTF8, "application/json")
                };
            }

            var content = _replies.Count > 0 ? _replies.Dequeue() : Fallback;
            var responseBody = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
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

    private sealed class MemHarness : IAsyncDisposable
    {
        public required string DbFile { get; init; }
        public required ScriptedAi Ai { get; init; }
        public required ItemRepository Items { get; init; }
        public required PolicyRepository Policy { get; init; }
        public required MemoryRepository Memories { get; init; }
        public required ActionLogRepository Logs { get; init; }
        public required AgentService Agent { get; init; }

        public static async Task<MemHarness> CreateAsync(bool highImpact = true)
        {
            var dbFile = Path.Combine(Path.GetTempPath(), $"dm-smem-{Guid.NewGuid():N}.db");
            var factory = new global::TestFactory(dbFile);
            await using (var db = factory.CreateDbContext()) { await db.Database.EnsureCreatedAsync(); }

            var items = new ItemRepository(factory);
            var goals = new GoalRepository(factory, items);
            var policy = new PolicyRepository(factory);
            var memories = new MemoryRepository(factory);
            var logs = new ActionLogRepository(factory);
            var tools = new ItemTools(factory, items, logs, policy);
            var goalTools = new GoalTools(goals, items, logs);
            var ai = new ScriptedAi();
            var proxy = MakeProxy(ai);
            var registry = ToolRegistry.CreateCore();
            var agent = new AgentService(
                proxy, tools, goalTools, items, goals, policy, memories, logs,
                new AgentPromptBuilder(policy, registry), NullLogger<AgentService>.Instance, registry, summary: null);

            if (highImpact)
            {
                await policy.SetAsync(PolicyKeys.AiHighImpactAllowed, "true", PolicySource.User);
            }

            return new MemHarness
            {
                DbFile = dbFile,
                Ai = ai,
                Items = items,
                Policy = policy,
                Memories = memories,
                Logs = logs,
                Agent = agent
            };
        }

        public ValueTask DisposeAsync()
        {
            try { File.Delete(DbFile); } catch { }
            return ValueTask.CompletedTask;
        }
    }
}
