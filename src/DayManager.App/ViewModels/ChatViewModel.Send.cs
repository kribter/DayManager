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
/// ChatViewModel 的一部分（说话（发一条、失败重试、候选））。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class ChatViewModel
{
    // ================= 说话 =================

    /// <summary>
    /// 把当前输入框的内容发出去。有未回答的问题时，答案会一起带过去。
    ///
    /// 【为什么"再拆一次"不单独做一个按钮】
    /// 界面上每多一个按钮就多一个决策点。用户已经知道这个按钮是"发消息"，
    /// 换文字比加按钮便宜，也不存在"两个都能点，点哪个"的困惑。
    /// </summary>
    [RelayCommand]
    private async Task SendAsync()
    {
        var text = InputText.Trim();

        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (IsBusy)
        {
            return;
        }

        // 上一轮的猜测在这一轮发出之后就过期了：
        // 它们猜的是"看到上一条回复的你"，留着会被误点第二次。
        ClearSuggestions();

        var bubble = ChatBubble.User(text);
        Messages.Add(bubble);
        InputText = string.Empty;

        // 先把它说出去、再补"落地"的那部分信息。
        // 有了 id 这一条才删得动，有了时间界面才标得出它是几点说的。
        var saved = await SaveAsync(ChatMessage.RoleUser, text, null, null);
        if (saved is not null)
        {
            bubble.AttachRecord(saved);
        }

        await RunAsync(text);
    }

    /// <summary>读文件：选一个 pdf/docx/纯文本，解析后当成资料发给 AI 拆任务。</summary>
    [RelayCommand]
    private async Task ReadFileAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            var result = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "选一个文件（pdf / docx / 纯文本）"
            });
            if (result is null)
            {
                return;
            }

            await using var stream = await result.OpenReadAsync();
            var text = await _api.ExtractTextAsync(stream, result.FileName);
            if (string.IsNullOrWhiteSpace(text))
            {
                Messages.Add(ChatBubble.System("这个文件没读出文字，可能不是 pdf / docx / 纯文本。"));
                return;
            }

            ClearSuggestions();
            var prompt = "我读了一个文件，你帮我看看，把里面要做的拆成任务：\n\n" + text;
            var bubble = ChatBubble.User(prompt);
            Messages.Add(bubble);

            var saved = await SaveAsync(ChatMessage.RoleUser, prompt, null, null);
            if (saved is not null)
            {
                bubble.AttachRecord(saved);
            }

            await RunAsync(prompt);
        }
        catch (Exception ex)
        {
            Messages.Add(ChatBubble.System("读文件失败：" + ex.Message));
        }
    }

    private async Task RunAsync(string userText)
    {
        IsBusy = true;
        StatusText = "AI 正在想……";

        try
        {
            var health = await _guard.EnsureAsync(s => StatusText = s);

            if (!health.Ok)
            {
                IsServerReady = false;
                Messages.Add(ChatBubble.System(
                    $"连不上后端（{_guard.DisplayAddress}）：{health.ErrorMessage}"));
                StatusText = "连不上后端";
                return;
            }

            IsServerReady = true;

            // 【为什么不能只看 health.AiReady】
            // 那是"服务端配置文件里有没有 key"——密钥改成界面填之后，
            // 服务端那份是刻意留空的（否则打包发出去等于送钥匙）。
            // 真正的问题是"这次请求有没有钥匙可用"：服务端有，或
            // 时间页填的那把会随请求带上，都算就绪。真填错了，上游的
            // 401 会顺着这条链路显示出来，比在这里猜更准。
            if (!health.AiReady && !_ai.HasKey)
            {
                Messages.Add(ChatBubble.System(
                    "还没有 AI 密钥。到时间页的「AI 接入」里填上你自己的密钥（填完点「保存并试一下」就能验证）。"));
                StatusText = "AI 密钥没填";
                return;
            }

            // 历史要带上：不延续上下文就了解不到实时情况（决策 D9）。
            // 只带最近若干条，超出部分截断。
            // 【为什么每条要带 CreatedAt】
            // 后端要用它把「这条是几点说的 / 距现在隔了多久 / 是不是跨了一夜」
            // 由代码算好、写成看得见的字再喂给模型。只给一个「现在 HH:mm」让它自己推，
            // 实测会把昨晚深夜和今早当成连续一场，上午还接着说晚安。
            var history = Messages
                .Where(x => !x.IsSystem)
                .TakeLast(HistoryLimit)
                .Select(x => x.IsUser
                    ? ChatMessageDto.User(x.Text, x.CreatedAt)
                    : ChatMessageDto.Assistant(x.Text, x.CreatedAt))
                .ToList();

            // 用户这句已经在 history 的最后一条里了，
            // 但显式再补一次更保险——万一上面 TakeLast 因为并发错过了它。
            if (history.Count == 0 || history[^1].Content != userText)
            {
                history.Add(ChatMessageDto.User(userText, DateTimeOffset.Now));
            }

            // 【为什么只对「向后端要这一句话」重发】
            // 连不上后端、没填密钥是更早的提前返回，重发没有意义；
            // 而一旦成功拿到结果（turn.Ok）就立刻停，绝不重发——
            // 那一轮可能已经改了数据，再问一遍会把动作做两次。
            // 每轮之间隔 1 秒，最多再问两遍，总共等 2 秒。
            var today = DateOnly.FromDateTime(DateTime.Now);
            AgentTurn? okTurn = null;
            string? lastError = null;

            for (var attempt = 0; attempt <= MaxRetries; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(RetryDelay);
                }

                try
                {
                    var one = await _api.AgentAsync(history, today);

                    if (one.Ok)
                    {
                        okTurn = one;
                        break;
                    }

                    lastError = one.Error;
                }
                catch (Exception ex)
                {
                    // 连不上、超时也算这一轮没回上来，跟 ok=false 一样处理。
                    // 中间几次失败不弹气泡、不写库——这一轮对话只有一条你说的话。
                    lastError = ex.Message;
                }
            }

            if (okTurn is null)
            {
                // 沿用原来那句文案，气泡里不多解释；原话放回输入框，
                // 直接点发送就能再来一次，不用复制粘贴重打一遍。
                Messages.Add(ChatBubble.System($"AI 没回上来：{lastError ?? "没收到回复"}"));
                StatusText = "AI 没回上来";
                InputText = userText;
                return;
            }

            var turn = okTurn;
            var bubble = ChatBubble.Ai(turn);
            Messages.Add(bubble);

            // 改动明细和批次号一起存：批次号是"永久可撤"的钥匙（D4），
            // 重开之后那个「撤回」按钮还得能点。
            var saved = await SaveAsync(
                ChatMessage.RoleAssistant,
                turn.Reply,
                turn.BatchId,
                SerializeOutcomes(turn.Outcomes));

            // 存完就能把 id 和时间填回去，这一条从此可以单独删除、也标得出时刻。
            if (saved is not null)
            {
                bubble.AttachRecord(saved);
            }

            StatusText = turn.Changed
                ? $"改了 {turn.Outcomes.Count} 条"
                : "说完了";

            ShowSuggestions(turn.Suggestions);

            // 动了数据就要让日程页立刻看到。
            // 不能指望切 Tab 时自动刷新——Shell 切 Tab 不保证触发 OnAppearing。
            if (turn.Changed)
            {
                WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());
            }
        }
        catch (Exception ex)
        {
            Messages.Add(ChatBubble.System($"出错了：{ex.Message}"));
            StatusText = "出错了";
            InputText = userText;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 点一下候选回复就直接发出去。
    ///
    /// 【为什么不再让他按一次发送】
    /// 若只是把这句话填进输入框，中间就隔着"再确认一次要不要发"——
    /// 而他点这个按钮的时候就已经确认了。多一次点击，就多一个可以放弃的路口。
    /// </summary>
    [RelayCommand]
    private async Task PickSuggestionAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (IsBusy)
        {
            return;
        }

        InputText = text;
        await SendAsync();
    }

    /// <summary>
    /// 装上这一轮的候选回复。
    ///
    /// 【为什么限长限条不在这里各写一遍】
    /// 收拾的具体做法放在 Core 的 SuggestionCleaner 里，两边共用：
    /// 后端已经兜过一层，但历史记录、换模型都可能绕过去，
    /// 而这一排 chip 失控的表现是"把输入框顶没了"——代价太大，值得两端都拦。
    /// 两边文案不一致比不做更糟：后端截断到 24 字、前端截断到 15 字，
    /// 排出来的 chip 和冒烟测试对不上，改的时候也不知道该改哪一处。
    /// </summary>
    private void ShowSuggestions(IEnumerable<string>? items)
    {
        Suggestions.Clear();

        var cleaned = SuggestionCleaner.Clean(items);

        if (cleaned is not null)
        {
            foreach (var text in cleaned)
            {
                Suggestions.Add(text);
            }
        }

        OnPropertyChanged(nameof(HasSuggestions));
    }

    private void ClearSuggestions()
    {
        Suggestions.Clear();
        OnPropertyChanged(nameof(HasSuggestions));
    }

}
