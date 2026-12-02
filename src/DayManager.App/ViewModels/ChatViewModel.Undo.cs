using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.App.Drawables;
using DayManager.App.Services;
using DayManager.Core.Ai;
using DayManager.Core.Entities;
using DayManager.Core.Planning;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// ChatViewModel 的一部分（撤回）。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class ChatViewModel
{
    // ================= 撤回 =================

    /// <summary>
    /// 撤回某一批改动。
    ///
    /// 【为什么撤销在对话页里，而不是藏在设置里】
    /// 发现 AI 改错的那一刻，你就在这一屏上，
    /// 而且最不想做的事就是再跟它聊一轮说"你帮我撤回"。
    /// 所以每一条带改动的回复下面都有一个「撤回」，就地解决。
    /// </summary>
    [RelayCommand]
    private async Task UndoAsync(ChatBubble bubble)
    {
        if (bubble.BatchId is null || bubble.IsUndone)
        {
            return;
        }

        var result = await _api.UndoAsync(bubble.BatchId.Value);

        if (result.UndoneCount > 0)
        {
            bubble.MarkUndone();
            WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());

            // 记下来"这一批已经撤过"，否则重开之后按钮又变回可点，
            // 点下去什么都不会发生——能点但没反应比没有按钮更让人困惑。
            try
            {
                await _chat.MarkUndoneAsync(bubble.BatchId.Value);
            }
            catch (Exception ex)
            {
                Messages.Add(ChatBubble.System($"撤回了，但状态没记住：{ex.Message}"));
            }

            // 有冲突时语气要留余地：撤了一部分，剩下的没动。
            // 只说"撤回了"会让人以为全撤了，结果还有几条是改过的。
            StatusText = result.HasConflicts
                ? $"撤回了 {result.UndoneCount} 条，另有 {result.Conflicts.Count} 条没撤"
                : $"撤回了 {result.UndoneCount} 条改动";

            if (result.HasConflicts)
            {
                Messages.Add(ChatBubble.System(
                    "有一部分没撤回来：\n" + string.Join("\n", result.Conflicts)));
            }
        }
        else if (result.HasConflicts)
        {
            Messages.Add(ChatBubble.System(string.Join("\n", result.Conflicts)));
        }
        else
        {
            Messages.Add(ChatBubble.System(
                string.IsNullOrWhiteSpace(result.Message) ? "没撤成。" : result.Message));
        }
    }

    /// <summary>页面出现时先探一次后端，别等用户说完一整段才发现它没开。</summary>
    [RelayCommand]
    private async Task CheckServerAsync()
    {
        var health = await _guard.EnsureAsync(s => StatusText = s);
        IsServerReady = health.Ok && (health.AiReady || _ai.HasKey);

        StatusText = !health.Ok
            ? $"连不上后端：{health.ErrorMessage}"
            : !IsServerReady
                ? "后端起来了，AI 密钥还没填（时间页「AI 接入」）"
                : health.AiReady
                    ? "准备好了"
                    : "准备好了（用你填的密钥）";
    }
}
