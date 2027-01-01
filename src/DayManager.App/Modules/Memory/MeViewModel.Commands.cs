using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.Core.Modules.Memory;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Memory;

/// <summary>
/// MeViewModel 的一部分（命令：添/改/删记忆、凭证、改日期、删成就、停用/删规矩）。
///
/// 【为什么弹框都先取 CurrentPage】这些命令可能从没有窗口的状态被调用（启动恢复、
/// 测试）。拿不到页面就直接放弃，比在弹框里空引用崩掉好——这一步本来就没有数据要写。
/// </summary>
public partial class MeViewModel
{
    /// <summary>
    /// 记忆卡的上限：一条记忆是一句关于自己的事实，200 字足够；
    /// 添和改共用同一个上限，别让一条记忆无限长。
    /// </summary>
    private const int MemoryMaxLength = 200;

    /// <summary>
    /// 自己添一条记忆（2026-12-22 修稳单 §4：独立的手写印象块并进记忆后，
    /// 记忆成了唯一记「关于你」的地方，用户可以直接写一条）。
    ///
    /// 【口径】
    /// - 2026-12-23 记忆轮：先 ActionSheet 问「记在哪一块」（三个主体选项由 GroupTitle 拼出，
    ///   分别是「你」「你们」「它」那三块；加「取消」），再弹「添一条记忆」；按钮 保存 / 取消；最长 200 字。
    ///   选项文案用 MemorySubjectText.GroupTitle 拼，和卡片里三块小标题同一个出处。
    /// - 提示语按选中的块给一句例子（「你」那块沿用原来的句子；「你们 / 它」换成对应的例子，
    ///   否则选了「它自己的事」还让人"记一句关于你的事实"会很别扭）。
    /// - 取消 → 不保存；Trim 后为空 → 不保存。
    /// - 落库走 _memories.AddAsync(content, "你自己写的", subject: 选的主体)：不新加字段、界面不标来源；
    ///   不写 ActionLog、不新增 AI 工具；recall_memory 的 GetAllAsync 数据源自然能搜到。
    /// - 保存后重新 LoadMemoriesAsync()（GetAllAsync）：最新在最上面，所选那块折叠时也看得见；
    ///   然后后台刷新摘要（不 await：不让一次模型调用锁住「＋ 添一条」按钮）。
    /// </summary>
    [RelayCommand]
    private async Task AddMemoryAsync()
    {
        // 拿不到页面就没法弹框，直接放弃（和改 / 删同一套做法）。
        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        // 先问记在哪一块。下面三个选项用 GroupTitle 拼，保证和卡片里三块小标题逐字一致。
        var youOption = $"{MemorySubject.You.GroupTitle()}（关于你）";
        var weOption = MemorySubject.We.GroupTitle();
        var aiOption = $"{MemorySubject.Ai.GroupTitle()}（关于它自己）";

        var picked = await page.DisplayActionSheetAsync(
            "记在哪一块？", "取消", null, youOption, weOption, aiOption);

        // 取消 / 点了空白处 / 认不出的返回：都不保存。
        MemorySubject? subject = picked == youOption ? MemorySubject.You
            : picked == weOption ? MemorySubject.We
            : picked == aiOption ? MemorySubject.Ai
            : null;
        if (subject is null)
        {
            return;
        }

        var hint = subject.Value switch
        {
            MemorySubject.We => "记一件你们之间的事。比如：我们约好周五晚上一起看电影。",
            MemorySubject.Ai => "记一件它自己的小事。比如：它喜欢下雨天。",
            _ => "记一句关于你的事实。比如：我是夜猫子，晚上效率高。"
        };

        var raw = await page.DisplayPromptAsync(
            "添一条记忆",
            hint,
            accept: "保存",
            cancel: "取消",
            placeholder: "…",
            maxLength: MemoryMaxLength);

        // 点取消返回 null；空或纯空白也不落库。
        if (raw is null)
        {
            return;
        }

        var content = raw.Trim();
        if (content.Length == 0)
        {
            return;
        }

        await _memories.AddAsync(content, "你自己写的", subject: subject.Value);
        await LoadMemoriesAsync();
        _ = RefreshMemorySummaryAsync();
    }

    /// <summary>
    /// 删一条记忆（用户纠正：这条记错了或不想留）。
    ///
    /// 【为什么删之前要问一句、还问两种删法】以前「删」和「别记」都是一点即删、没有确认，
    /// 和成就/规矩的删除不一致；而「别记」会多做一件什么事，只有 tooltip 能解释。
    /// 2026-12-15 UI 瘦身后行上只留内容 + 日期 + 改 / 删：点「删」先确认，再二选一——
    /// 「只删这条」只是这次删掉，明天蒸馏可能又记一条差不多的；
    /// 「以后别再记这类」把内容写进排除清单，以后蒸馏时别再记回来。
    /// </summary>
    [RelayCommand]
    private async Task DeleteMemoryAsync(AiMemory memory)
    {
        if (memory is null)
        {
            return;
        }

        // 删除必须经过确认：拿不到页面就没法问，直接放弃（不退回成一点即删）。
        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        var action = await page.DisplayActionSheetAsync(
            "删掉这条记忆？", "取消", null, "只删这条", "以后别再记这类");

        if (action is null || action == "取消")
        {
            return;
        }

        switch (action)
        {
            case "只删这条":
                await _memories.DeleteAsync(memory.Id);
                RemoveMemoryFromList(memory);
                _ = RefreshMemorySummaryAsync();
                break;

            case "以后别再记这类":
                await DismissMemoryAsync(memory);
                _ = RefreshMemorySummaryAsync();
                break;
        }
    }

    /// <summary>
    /// 「以后别再记这类」：删掉这条，并且以后蒸馏时别再记回来。
    ///
    /// 【为什么和「只删这条」分开】删只是这次删掉，明天蒸馏可能又记一条差不多的；
    /// 「以后别再记这类」把内容写进排除清单（PolicyKeys.MemoryExclusions），
    /// 蒸馏提示词里会带上、代码里也会再过滤一遍。
    /// 没有额外的撤销入口——真想重新记，删掉排除项要靠数据库；先不做管理界面（用得少）。
    /// 现在它是删除确认里的第二项，不再是行上的独立按钮（「别记」已并入「删」）。
    /// </summary>
    private async Task DismissMemoryAsync(AiMemory memory)
    {
        // 先记排除、再删；顺序反了的话中间失败会变成"删了但明天又记回来"。
        await _policy.AddMemoryExclusionAsync(memory.Content);
        await _memories.DeleteAsync(memory.Id);
        RemoveMemoryFromList(memory);
    }

    /// <summary>从列表里拿掉一条并重算折叠显示（两种删法都走这里）。</summary>
    private void RemoveMemoryFromList(AiMemory memory)
    {
        Memories.Remove(memory);
        HasMemories = Memories.Count > 0;
        HasNoMemories = !HasMemories;
        RebuildMemoryGroups();
    }

    /// <summary>改一条记忆（用户纠正：这条记得不对，改成对的）。</summary>
    [RelayCommand]
    private async Task EditMemoryAsync(AiMemory memory)
    {
        if (memory is null)
        {
            return;
        }

        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        // DisplayPromptAsync 点取消返回 null；空或没变化也不落库。
        var newContent = await page.DisplayPromptAsync(
            "改记忆", "这条改成什么样？", initialValue: memory.Content, maxLength: MemoryMaxLength);
        if (newContent is null)
        {
            return;
        }

        newContent = newContent.Trim();
        if (newContent.Length == 0 || newContent == memory.Content)
        {
            return;
        }

        // 只改内容（reason 沿用）：不传 subject → 保持原来的主体不变；标记 UserEdited=true 防每日整理改写。
        await _memories.UpdateAsync(memory.Id, newContent, memory.Reason, userEdited: true);
        await LoadMemoriesAsync();
        _ = RefreshMemorySummaryAsync();
    }

    /// <summary>WP1：待确认记忆点击「继续有效」——恢复常驻并清零否掉计数。</summary>
    [RelayCommand]
    private async Task ConfirmMemoryValidAsync(AiMemory memory)
    {
        if (memory is null)
        {
            return;
        }

        await _memories.ConfirmValidAsync(memory.Id);
        await LoadMemoriesAsync();
        _ = RefreshMemorySummaryAsync();
    }

    /// <summary>WP1：待确认记忆直接点击「删掉」——软删写墓碑并静默关联约定。</summary>
    [RelayCommand]
    private async Task QuickDeleteNeedsConfirmAsync(AiMemory memory)
    {
        if (memory is null)
        {
            return;
        }

        await _memories.DeleteAsync(memory.Id);
        RemoveMemoryFromList(memory);
        _ = RefreshMemorySummaryAsync();
    }

    // ==================== 成就 / 足迹（WP5） ====================

    /// <summary>WP5：用户手动「＋ 记一笔」足迹（无 AI 角标）。</summary>
    [RelayCommand]
    private async Task AddFootprintAsync()
    {
        var page = CurrentPage;
        if (page is null) return;

        var title = await page.DisplayPromptAsync(
            "记一笔足迹",
            "做成的事或值得记住的生活时刻（如：投出论文 / 去海边看日落）",
            accept: "记下",
            cancel: "取消",
            maxLength: 100);

        if (string.IsNullOrWhiteSpace(title)) return;

        await _achievements.AddAsync(title.Trim(), topic: "自记", source: AchievementSource.User);
        await LoadAchievementsAsync();
    }

    /// <summary>给某条成就挂凭证（选图 → 复制到本地 → 存路径）。</summary>
    [RelayCommand]
    private async Task AttachAchievementReceiptAsync(Achievement achievement)
    {
        if (achievement is null)
        {
            return;
        }

        try
        {
            var path = await _attachments.PickAndStoreAsync(achievement.Id);

            if (path is null)
            {
                return;
            }

            await _achievements.SetAttachmentAsync(achievement.Id, path);
            await LoadAchievementsAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("给成就挂凭证", ex);
        }
    }

    /// <summary>打开凭证（系统默认看图程序）。</summary>
    [RelayCommand]
    private async Task OpenAchievementReceiptAsync(Achievement achievement)
    {
        if (string.IsNullOrWhiteSpace(achievement?.AttachmentPath))
        {
            return;
        }

        try
        {
            await _attachments.OpenAsync(achievement.AttachmentPath!);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("打开成就凭证", ex);
        }
    }

    /// <summary>
    /// 「改日期」：报喜常是上个月的事，记的时候默认今天，之后要能改回来。
    ///
    /// 【为什么用一句话输入而不是日期选择器】这一版只有一个字段要改，
    /// 为它开一个选择器浮层不值得；输入框里给足格式提示，填错会明确说没听懂。
    /// </summary>
    [RelayCommand]
    private async Task EditAchievementDateAsync(Achievement achievement)
    {
        var page = CurrentPage;
        if (achievement is null || page is null)
        {
            return;
        }

        var raw = await page.DisplayPromptAsync(
            "这件事发生在哪天",
            "格式：2026-11-20。改完展柜会按新时间重新排。",
            accept: "改",
            cancel: "算了",
            initialValue: achievement.AchievedAt.LocalDateTime.ToString("yyyy-MM-dd"),
            maxLength: 10);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (!DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", out var day))
        {
            await page.DisplayAlertAsync("没听懂", "要写成 2026-11-20 这种样子。", "好");
            return;
        }

        var local = day.ToDateTime(new TimeOnly(12, 0));
        var at = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));

        await _achievements.UpdateAsync(
            achievement.Id, achievement.Title, achievement.Rank, achievement.Topic, achievement.Note, at);

        await LoadAchievementsAsync();
    }

    /// <summary>删一条成就。设计定稿：硬删 + 二次确认，不做回收站。</summary>
    [RelayCommand]
    private async Task DeleteAchievementAsync(Achievement achievement)
    {
        if (achievement is null)
        {
            return;
        }

        if (CurrentPage is { } page)
        {
            var ok = await page.DisplayAlertAsync(
                "删掉这条成就？",
                $"「{achievement.Title}」会直接消失，没有回收站。",
                "删掉", "算了");

            if (!ok)
            {
                return;
            }
        }

        _attachments.TryDelete(achievement.AttachmentPath);
        await _achievements.DeleteAsync(achievement.Id);
        await LoadAchievementsAsync();
    }

    // ==================== 规矩 ====================

    /// <summary>停用 / 恢复一条规矩（停用不是删除：他可能只是这周先不管）。</summary>
    [RelayCommand]
    private async Task ToggleRuleAsync(UserRule rule)
    {
        if (rule is null)
        {
            return;
        }

        var next = rule.Status == RuleStatus.Active ? RuleStatus.Disabled : RuleStatus.Active;
        await _ruleRepository.SetStatusAsync(rule.Id, next);
        await LoadRulesAsync();
    }

    /// <summary>删掉一条规矩（二次确认，硬删）。</summary>
    [RelayCommand]
    private async Task DeleteRuleAsync(UserRule rule)
    {
        if (rule is null)
        {
            return;
        }

        if (CurrentPage is { } page)
        {
            var ok = await page.DisplayAlertAsync(
                "删掉这条规矩？", $"「{rule.Summary}」之后不再拦任何东西。", "删掉", "算了");

            if (!ok)
            {
                return;
            }
        }

        await _ruleRepository.DeleteAsync(rule.Id);
        await LoadRulesAsync();
    }
}
