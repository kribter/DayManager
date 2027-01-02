using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.App.Infrastructure;
using DayManager.App.UI.Messages;
using DayManager.Data.Common;

namespace DayManager.App.Modules.Chat;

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

        // 【2026-12-22 P2-3】判成功以「真的撤了且没有冲突」为准（仓库 UndoResult.Success 的口径；
        // App 侧 DTO UndoOutcome 上叫 Ok = UndoneCount > 0 && !HasConflicts）。
        // 有冲突时仓库一条都没落库、UndoneCount 已经是 0；旧代码只看 UndoneCount>0，会把没撤的批次
        // 标成「已撤」并写进 Chat 记录——重启后 DB 没撤、界面却记住已撤，按钮再也点不了。
        if (result.Ok)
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

            // 走到这里一定是整批撤成功、没有冲突（有冲突时仓库不落库，Ok 为 false，走下面的 else if）。
            StatusText = $"撤回了 {result.UndoneCount} 条改动";
        }
        else if (result.HasConflicts)
        {
            // WP3：遇到部分冲突时自动尝试跳过冲突条、撤回其余无冲突项；若无任何可撤项则照实列出冲突。
            var partial = await _api.UndoAsync(bubble.BatchId.Value, force: false, skipConflicts: true);
            if (partial.UndoneCount >= 1)
            {
                WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());
                Messages.Add(ChatBubble.System(partial.Message));
            }
            else
            {
                Messages.Add(ChatBubble.System(string.Join("\n", result.Conflicts)));
            }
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

        if (!health.Ok)
        {
            IsServerReady = false;
            StatusText = $"连不上 AI 服务：{health.ErrorMessage}";
            return;
        }

        if (!health.AiReady && !_ai.HasKey)
        {
            // 服务在、钥匙没有：不算就绪（状态点不亮绿的），和 RunAsync 的判断一致。
            IsServerReady = false;
            StatusText = "AI 服务起来了，AI 密钥还没填（设置 → AI 接入）";
            return;
        }

        SetReadyStatus(health.AiReady);
    }

    /// <summary>
    /// 把顶部状态条置成"就绪"：连得上、也有钥匙可用。
    ///
    /// 【为什么抽出来】2026-12-15 UI 瘦身：顶部状态条只表达连接状态——
    /// 不再写「AI 正在想……」（那是输入区上方那一行的事），也不再写「改了 N 条 / 说完了」；
    /// 页面探活（CheckServerAsync）和每一轮对话结束都回到这里。
    /// </summary>
    /// <param name="serverHasKey">
    /// 服务端自己有没有配密钥；没有时用的是用户在「设置 → AI 接入」填的那把。
    /// </param>
    private void SetReadyStatus(bool serverHasKey)
    {
        IsServerReady = true;
        StatusText = serverHasKey ? "准备好了" : "准备好了（用你填的密钥）";
    }
}
