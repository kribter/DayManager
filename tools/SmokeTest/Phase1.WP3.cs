using System.Text.Json;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Data;
using DayManager.Data.Common;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Schedule;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 1 · WP3（长对话 4 层上下文、历史搜索、多模态碎片确认卡、部分冲突跳过整批撤回与极简焦点条）验收测试。
/// </summary>
internal static class Phase1WP3
{
    public static void Run(Action<string, bool, string?> check)
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-wp3-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext())
            {
                db.Database.Migrate();
            }

            // 1. 连续对话 30 轮以上触发滚动摘要，切分严守 tool_call 与 tool_result 成对不断裂
            var turns = new List<ContextTurnMessage>();
            var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.FromHours(8));
            for (var i = 0; i < 32; i++)
            {
                turns.Add(new ContextTurnMessage("user", $"第 {i + 1} 轮问题", t0.AddMinutes(i * 2)));
                if (i == 21)
                {
                    // 在目标切分点附近制造一对 tool_call + tool_result
                    turns.Add(new ContextTurnMessage("assistant", "调用查询", t0.AddMinutes(i * 2 + 1), HasToolCall: true));
                    turns.Add(new ContextTurnMessage("tool", "查询结果", t0.AddMinutes(i * 2 + 1), IsToolResult: true));
                    turns.Add(new ContextTurnMessage("assistant", $"第 {i + 1} 轮回答", t0.AddMinutes(i * 2 + 1)));
                }
                else
                {
                    turns.Add(new ContextTurnMessage("assistant", $"第 {i + 1} 轮回答", t0.AddMinutes(i * 2 + 1)));
                }
            }

            var split = ChatContextRules.SplitForRollingSummary(turns);
            check("WP3 连续 30+ 轮触发滚动摘要，滑动窗口稳定且首条不是孤立 tool_result / assistant",
                split.NeedsRollingSummary
                && split.ToCompress.Count > 0
                && !split.RecentWindow[0].IsToolResult
                && !split.ToCompress[^1].HasToolCall
                && split.RecentWindow.Count <= 26,
                $"compress={split.ToCompress.Count}, recent={split.RecentWindow.Count}, firstRole={split.RecentWindow[0].Role}");

            var fallbackSummary = ChatContextRules.BuildLocalFallbackSummary(null, split.ToCompress);
            check("WP3 滚动摘要严格 ≤200 字",
                fallbackSummary.Length > 0 && fallbackSummary.Length <= ChatContextRules.RollingSummaryMaxChars,
                $"len={fallbackSummary.Length}");

            // 2. 历史对话永久存库 + 关键词/日期搜索（ChatRepository.SearchAsync）
            var chatRepo = new ChatRepository(factory);
            chatRepo.AddAsync(ChatMessage.RoleUser, "下周三下午去开题答辩", attachmentSummary: "答辩PPT截图").GetAwaiter().GetResult();
            chatRepo.AddAsync(ChatMessage.RoleAssistant, "好的，已帮你记下开题答辩。").GetAwaiter().GetResult();
            var searchHits = chatRepo.SearchAsync("开题答辩").GetAwaiter().GetResult();
            var attachHits = chatRepo.SearchAsync("PPT截图").GetAwaiter().GetResult();
            check("WP3 历史搜索按关键词与附件摘要均可检出",
                searchHits.Count == 2 && attachHits.Count == 1,
                $"hits={searchHits.Count}, attachHits={attachHits.Count}");

            // 3. 多模态/碎片意图区分：报错截图提问不弹确认卡；群通知提取批量确认卡
            var errDrafts = FragmentCaptureRules.ExtractDrafts("这段代码报错 NullReferenceException，怎么修？");
            check("WP3 报错截图/普通技术提问不硬弹确认卡",
                errDrafts.Count == 0, $"got {errDrafts.Count}");

            var noticeDrafts = FragmentCaptureRules.ExtractDrafts(
                "群通知：\n1. 1月5日 23:59 前提交计网实验报告\n2. 明天 15:00 组会开会\n3. 每天早上 08:30 提醒我看作业");
            check("WP3 群通知提取出多条可编辑确认卡草稿且支持识别转为约定",
                noticeDrafts.Count >= 3 && noticeDrafts.Any(d => d.ConvertToPromise),
                $"count={noticeDrafts.Count}");

            // 4. 整批撤回（部分条目被用户手动改过 → 跳过冲突条、撤回其余项并轻提示）
            var itemRepo = new ItemRepository(factory);
            var logRepo = new ActionLogRepository(factory);
            var item1 = itemRepo.AddToDayAsync("AI 建的任务 A", new DateOnly(2027, 1, 2)).GetAwaiter().GetResult();
            var item2 = itemRepo.AddToDayAsync("AI 建的任务 B", new DateOnly(2027, 1, 2)).GetAwaiter().GetResult();

            var snap1 = JsonSerializer.Serialize(ItemSnapshot.From(item1));
            var snap2 = JsonSerializer.Serialize(ItemSnapshot.From(item2));
            var batchId = logRepo.LogBatchAsync(
                ActionActor.Ai,
                new[]
                {
                    new ActionLogRepository.ActionEntry(ActionType.Create, item1.Id, null, snap1, "items"),
                    new ActionLogRepository.ActionEntry(ActionType.Create, item2.Id, null, snap2, "items")
                },
                "批量写入 2 条碎片").GetAwaiter().GetResult();

            // 用户手动修改了任务 A，任务 B 未改
            itemRepo.RenameAsync(item1.Id, "用户改过的任务 A").GetAwaiter().GetResult();

            var undoRes = logRepo.UndoBatchSkipConflictsAsync(batchId).GetAwaiter().GetResult();
            var item1After = itemRepo.GetByIdAsync(item1.Id).GetAwaiter().GetResult();
            var item2After = itemRepo.GetByIdAsync(item2.Id).GetAwaiter().GetResult();
            check("WP3 整批撤回遇到部分手动修改：跳过冲突条 A、撤回未冲突条 B 并给出轻提示",
                undoRes.UndoneCount == 1
                && undoRes.Conflicts.Count == 1
                && item1After is not null && item1After.Title == "用户改过的任务 A"
                && item2After is null
                && undoRes.Message.Contains("跳过 1 条"),
                $"res={undoRes.Message}");

            // 5. 焦点条按优先级最多显示 2 张（正在计时 > 异常/提案 > 断点接力），断点接力过次日 04:00 自动收走
            var now = new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.FromHours(8));
            var cards = new[]
            {
                new FocusCardItem("relay-old", FocusCardKind.BreakpointRelay, "两天前停下的任务", "25分钟", "10′ 继续", "挪到晚上",
                    StoppedAt: new DateTimeOffset(2026, 12, 31, 22, 0, 0, TimeSpan.FromHours(8))),
                new FocusCardItem("relay-ok", FocusCardKind.BreakpointRelay, "昨晚停下的任务", "30分钟", "10′ 继续", "挪到晚上",
                    StoppedAt: new DateTimeOffset(2027, 1, 1, 22, 0, 0, TimeSpan.FromHours(8))),
                new FocusCardItem("alert-1", FocusCardKind.AlertOrProposal, "扩展登录过期", "云邮", "去重连", "忽略"),
                new FocusCardItem("timer-1", FocusCardKind.RunningTimer, "写开题报告", "进行中 15′", "暂停", "完成")
            };

            var layout = FocusBarRules.BuildLayout(cards, now, dayStartHour: 4);
            check("WP3 焦点条按优先级展示前 2 张（计时 > 异常 > 断点接力）并折叠超出 +1，过期断点自动收走",
                layout.IsVisible
                && layout.VisibleCards.Count == 2
                && layout.VisibleCards[0].Kind == FocusCardKind.RunningTimer
                && layout.VisibleCards[1].Kind == FocusCardKind.AlertOrProposal
                && layout.OverflowCount == 1,
                $"vis={layout.VisibleCards.Count}, overflow={layout.OverflowCount}");

            // 断点接力卡过了次日 04:00 日界自动消失
            var expiredCheck = FocusBarRules.IsBreakpointRelayExpired(
                stoppedAt: new DateTimeOffset(2027, 1, 1, 22, 0, 0, TimeSpan.FromHours(8)),
                now: new DateTimeOffset(2027, 1, 3, 4, 5, 0, TimeSpan.FromHours(8)),
                dayStartHour: 4);
            var stillValidCheck = FocusBarRules.IsBreakpointRelayExpired(
                stoppedAt: new DateTimeOffset(2027, 1, 1, 22, 0, 0, TimeSpan.FromHours(8)),
                now: new DateTimeOffset(2027, 1, 3, 3, 55, 0, TimeSpan.FromHours(8)),
                dayStartHour: 4);
            check("WP3 断点接力卡在次日 04:00 日界前保留、过 04:00 自动收走",
                !stillValidCheck && expiredCheck, null);
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }
    }
}
