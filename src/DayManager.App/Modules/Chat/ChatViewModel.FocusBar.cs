using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
}
