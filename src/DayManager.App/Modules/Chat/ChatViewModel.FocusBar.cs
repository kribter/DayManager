using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Chat;

/// <summary>
/// ChatViewModel 的一部分（WP3：顶部极简焦点条 + 历史搜索 + Day 1 冷启动示范短句 + 多模态碎片确认卡）。
/// </summary>
public partial class ChatViewModel
{
    // ================= 顶部焦点条（平时高度为 0，最多 2 张，超出折叠 +N） =================

    public ObservableCollection<FocusCardItem> FocusCards { get; } = new();

    [ObservableProperty]
    public partial bool HasFocusBar { get; set; }

    [ObservableProperty]
    public partial string FocusOverflowText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasFocusOverflow { get; set; }

    /// <summary>按 Core 优先级规则刷新焦点条（平时 0 张高度为 0，最多 2 张）。</summary>
    public void UpdateFocusBar(IEnumerable<FocusCardItem> rawCards, DateTimeOffset? now = null)
    {
        var layout = FocusBarRules.BuildLayout(rawCards, now ?? DateTimeOffset.Now, _clock.StartHour);
        FocusCards.Clear();
        foreach (var card in layout.VisibleCards)
        {
            FocusCards.Add(card);
        }

        HasFocusBar = layout.IsVisible;
        HasFocusOverflow = layout.HasOverflow;
        FocusOverflowText = layout.OverflowText;
    }

    /// <summary>从本地运行中/暂停任务自动汇总断点接力卡并刷新顶部焦点条。</summary>
    public async Task RefreshFocusBarAsync()
    {
        var raw = new List<FocusCardItem>();
        try
        {
            if (_items is not null)
            {
                var dayItems = await _items.GetDayListAsync(_clock.Today, _clock.StartHour);
                var pausedOrActive = dayItems.FirstOrDefault(i => i.RunningSince is not null || i.Status == DayManager.Core.Enums.ItemStatus.InProgress);
                if (pausedOrActive is not null)
                {
                    raw.Add(new FocusCardItem(
                        Id: $"resume:{pausedOrActive.Id}",
                        Kind: pausedOrActive.RunningSince is not null ? FocusCardKind.RunningTimer : FocusCardKind.BreakpointRelay,
                        Title: pausedOrActive.Title,
                        Subtitle: pausedOrActive.RunningSince is not null ? "正在计时中" : "暂停在这里，要不要接着做 10 分钟？",
                        PrimaryActionText: pausedOrActive.RunningSince is not null ? "打开日程" : "继续",
                        SecondaryActionText: "先收起",
                        RelatedItemId: pausedOrActive.Id,
                        StoppedAt: pausedOrActive.RunningSince is null ? pausedOrActive.UpdatedAt : null));
                }
            }
        }
        catch
        {
            // 焦点条刷新失败不影响主对话
        }

        UpdateFocusBar(raw);
    }

    [RelayCommand]
    private async Task ExecuteFocusPrimaryAsync(FocusCardItem? card)
    {
        if (card is null) return;
        if (card.Id.StartsWith("resume:", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(card.Id["resume:".Length..], out var itemId)
            && _items is not null)
        {
            await _items.EnsureCountingAsync(itemId);
            WeakReferenceMessenger.Default.Send(new DayManager.App.UI.Messages.ItemsChangedMessage());
            AppShell.OpenSchedule();
        }
        else if (card.Kind == FocusCardKind.AlertOrProposal)
        {
            if (Shell.Current is AppShell shell)
            {
                await shell.GoToAsync("//PluginsPage");
            }
        }

        FocusCards.Remove(card);
        HasFocusBar = FocusCards.Count > 0;
    }

    [RelayCommand]
    private void ExecuteFocusSecondary(FocusCardItem? card)
    {
        if (card is null) return;
        FocusCards.Remove(card);
        HasFocusBar = FocusCards.Count > 0;
    }

    [RelayCommand]
    private async Task TriggerCardActionAsync(DayManager.Core.Modules.Plugins.DeclarativeCardAction? action)
    {
        if (action is null) return;
        var kind = (action.ActionType ?? "send_prompt").Trim().ToLowerInvariant();
        if (kind == "send_prompt" && !string.IsNullOrWhiteSpace(action.Payload))
        {
            InputText = action.Payload;
            await SendAsync();
        }
        else if (kind == "open_subpage" && string.Equals(action.Payload, "plugins", StringComparison.OrdinalIgnoreCase))
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync("//PluginsPage");
            }
        }
        else if (kind == "open_url" && !string.IsNullOrWhiteSpace(action.Payload)
                 && Uri.TryCreate(action.Payload, UriKind.Absolute, out var uri)
                 && uri.Scheme == Uri.UriSchemeHttps)
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            if (page is not null && await page.DisplayAlertAsync("打开外部链接？", uri.ToString(), "打开", "取消"))
            {
                await Launcher.Default.OpenAsync(uri);
            }
        }
    }

    // ================= Day 1 冷启动示范短句（发完第一句永久消失） =================

    public IReadOnlyList<string> ColdStartPrompts { get; } = new[]
    {
        "记住我周三上午满课",
        "每天早上 8:30 提醒我看今日日程",
        "帮我把这周的作业排到下午"
    };

    [ObservableProperty]
    public partial bool ShowColdStart { get; set; }

    public async Task RefreshColdStartVisibilityAsync()
    {
        if (HasMessages)
        {
            ShowColdStart = false;
            return;
        }

        if (_policy is not null)
        {
            var done = await _policy.GetBoolAsync(PolicyKeys.ChatColdStartDone, false);
            ShowColdStart = !done;
            return;
        }

        ShowColdStart = !HasMessages;
    }

    [RelayCommand]
    private async Task PickColdStartAsync(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        ShowColdStart = false;
        if (_policy is not null)
        {
            await _policy.SetAsync(PolicyKeys.ChatColdStartDone, "true", PolicySource.System, "冷启动示范短句已完成");
        }

        InputText = prompt;
        await SendAsync();
    }

    // ================= 顶部「搜索聊天记录」 =================

    [RelayCommand]
    private async Task SearchHistoryAsync()
    {
        var page = Application.Current?.Windows.FirstOrDefault()?.Page;
        if (page is null) return;

        var keyword = await page.DisplayPromptAsync("搜索聊天记录", "输入关键词翻旧账", accept: "搜索", cancel: "取消");
        if (string.IsNullOrWhiteSpace(keyword)) return;

        var hits = await _chat.SearchAsync(keyword.Trim(), limit: 15);
        if (hits.Count == 0)
        {
            await page.DisplayAlertAsync("搜索结果", $"没有找到包含「{keyword.Trim()}」的对话记录。", "好");
            return;
        }

        var summary = string.Join("\n\n", hits.Select(h =>
            $"[{h.CreatedAt.LocalDateTime:MM-dd HH:mm}] {(h.Role == DayManager.Core.Entities.ChatMessage.RoleUser ? "你" : "搭子")}：{h.Text}"));
        await page.DisplayAlertAsync($"找到 {hits.Count} 条记录", summary, "关闭");
    }

    // ================= 碎片批量确认卡（可勾选 / 微调 / 单条切转为约定） =================

    public ObservableCollection<FragmentDraftItem> FragmentDrafts { get; } = new();

    [ObservableProperty]
    public partial bool IsFragmentSheetOpen { get; set; }

    public bool TryOpenFragmentConfirmCard(string rawText)
    {
        var drafts = FragmentCaptureRules.ExtractDrafts(rawText);
        if (drafts.Count == 0) return false;

        FragmentDrafts.Clear();
        foreach (var d in drafts)
        {
            FragmentDrafts.Add(d);
        }

        IsFragmentSheetOpen = true;
        return true;
    }

    [RelayCommand]
    private void CloseFragmentSheet()
    {
        IsFragmentSheetOpen = false;
        FragmentDrafts.Clear();
    }

    /// <summary>Phase 1.5 · W1.4：一键将批量确认卡中已勾选草稿落库（日程 / 转为约定），带统一 BatchId 支持整批撤回。</summary>
    [RelayCommand]
    private async Task ConfirmFragmentDraftsAsync()
    {
        var chosen = FragmentDrafts.Where(d => d.Selected && !string.IsNullOrWhiteSpace(d.Title)).ToList();
        IsFragmentSheetOpen = false;
        if (chosen.Count == 0)
        {
            FragmentDrafts.Clear();
            return;
        }

        var batchId = Guid.NewGuid();
        var logEntries = new List<DayManager.Data.Common.ActionLogRepository.ActionEntry>();
        var createdTitles = new List<string>();
        var today = _clock.Today;

        foreach (var draft in chosen)
        {
            var title = draft.Title.Trim();
            DateOnly? parsedDay = DateOnly.TryParse(draft.DateText?.Trim(), out var dVal) ? dVal : null;
            TimeSpan? parsedTime = TimeSpan.TryParse(draft.TimeText?.Trim(), out var tVal) ? tVal : null;
            var targetDay = parsedDay ?? today;

            if (draft.ConvertToPromise)
            {
                DateTimeOffset dueAt = DateTimeOffset.Now.AddHours(2);
                if (parsedDay is not null)
                {
                    var localDt = parsedDay.Value.ToDateTime(TimeOnly.FromTimeSpan(parsedTime ?? new TimeSpan(9, 0, 0)));
                    dueAt = new DateTimeOffset(localDt, TimeZoneInfo.Local.GetUtcOffset(localDt));
                }

                var p = await _promises.AddStructuredPromiseAsync(
                    content: title,
                    triggerRule: string.IsNullOrWhiteSpace(draft.DateText) ? "到期前提醒" : $"{draft.DateText} {draft.TimeText}".Trim(),
                    actionRule: $"提醒你：{title}",
                    boundaryRule: "勿扰期间顺延",
                    urgency: PromiseUrgency.Weak,
                    dueAt: dueAt);
                createdTitles.Add($"[约定] {p.Content}");
                logEntries.Add(new DayManager.Data.Common.ActionLogRepository.ActionEntry(
                    ActionType.Create, p.Id, null, System.Text.Json.JsonSerializer.Serialize(new { p.Content }), "promises"));
            }
            else if (_items is not null)
            {
                var created = await _items.AddToDayAsync(title, targetDay, parsedTime);
                createdTitles.Add(created.Title);
                logEntries.Add(new DayManager.Data.Common.ActionLogRepository.ActionEntry(
                    ActionType.Create, created.Id, null, System.Text.Json.JsonSerializer.Serialize(new { created.Title }), "items"));
            }
        }

        if (_actionLogs is not null && logEntries.Count > 0)
        {
            await _actionLogs.LogBatchAsync(
                ActionActor.Ai,
                logEntries,
                $"批量确认写入 {logEntries.Count} 条碎片安排",
                batchId: batchId);
        }

        FragmentDrafts.Clear();
        WeakReferenceMessenger.Default.Send(new DayManager.App.UI.Messages.ItemsChangedMessage());

        var summary = $"已帮你写入 {createdTitles.Count} 条：{string.Join("、", createdTitles)}。";
        var saved = await SaveAsync(DayManager.Core.Entities.ChatMessage.RoleAssistant, summary, batchId, null);
        var bubble = saved is not null
            ? ChatBubble.FromRecord(saved)
            : ChatBubble.System(summary);
        Messages.Add(bubble);
    }
}
