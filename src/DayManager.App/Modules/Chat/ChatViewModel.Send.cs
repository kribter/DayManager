using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.App.Infrastructure;
using DayManager.App.UI.Messages;
using DayManager.Core.Modules.Chat;

namespace DayManager.App.Modules.Chat;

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
        var image = _pendingImage;

        // 只有图片、没打字也能发（默认让它看图拆任务）。
        if (string.IsNullOrEmpty(text) && image is null)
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

        // Phase 1.5 · W1.4：粘贴多行群通知/待办清单（无图片）时，按 FragmentCaptureRules 弹可编辑批量确认卡；
        // 报错提问/普通聊天绝不硬弹卡，直接走正常对话。
        if (image is null && text.Contains('\n') && FragmentCaptureRules.ExtractDrafts(text).Count >= 2)
        {
            if (TryOpenFragmentConfirmCard(text))
            {
                InputText = string.Empty;
                return;
            }
        }

        // Phase 1.5 · W1.4：多模态截图碎片确认卡——先判断是否为群通知/课程/DDL 清单：
        // 若是日程通知 → 弹可编辑批量确认卡；若为报错截图/普通图且没打字 → 正常按多模态问答回复，不硬当拆任务。
        if (image is not null && (string.IsNullOrEmpty(text) || text.Contains("通知") || text.Contains("安排") || text.Contains("日程") || text.Contains("清单")))
        {
            var ready = await _guard.EnsureAsync();
            if (ready.Ok)
            {
                var (isNotice, drafts) = await _api.ExtractImageFragmentsAsync(image.Bytes, image.MimeType);
                if (isNotice && drafts.Count > 0)
                {
                    FragmentDrafts.Clear();
                    foreach (var d in drafts) FragmentDrafts.Add(d);
                    IsFragmentSheetOpen = true;
                    InputText = string.Empty;
                    RemovePendingImage();
                    return;
                }

                if (string.IsNullOrEmpty(text))
                {
                    text = "请帮我看看这张图片的内容并直接解答（如果不是日程或待办通知，无需拆任务）。";
                }
            }
        }

        // 没打字只发图：默认问"看看图、把里面要做的事拆成任务"；打了字就照他说的办。
        var prompt = string.IsNullOrEmpty(text) ? DefaultImagePrompt : text;

        // 气泡与历史里标一下"这条带图"；图本身只随这一轮请求发出去（不进库、不存历史）。
        var shown = image is null ? prompt : prompt + "\n［图片］";

        var bubble = ChatBubble.User(shown);
        Messages.Add(bubble);
        InputText = string.Empty;
        RemovePendingImage();

        // 先把它说出去、再补"落地"的那部分信息。
        // 有了 id 这一条才删得动，有了时间界面才标得出它是几点说的。
        var saved = await SaveAsync(ChatMessage.RoleUser, shown, null, null);
        if (saved is not null)
        {
            bubble.AttachRecord(saved);
        }

        await RunAsync(shown, image);
    }

    /// <summary>
    /// 输入区的「+」：选图片 / 文件 / 截图 / 粘贴图片（2026-12-14 走查 #15）。
    ///
    /// 【为什么收进一个「+」而不是继续摆一排按钮】
    /// 输入区本来就窄（编辑框 + 按钮）；这三件事都是"往这条消息里添内容"，
    /// 收进一个入口，平时只占一个「+」。
    ///
    /// 【截图 / 粘贴 直接传图给模型看】
    /// 不做本地 OCR：DeepSeek 的 deepseek-flash 支持图文输入，直接看图准得多
    /// （排版、表格、混排都认得，不用猜字）。图先挂在输入区（可移除），
    /// 点发送时和文字一起发；没打字只发图也行——默认让它"看看图、把要做的事拆成任务"。
    /// </summary>
    [RelayCommand]
    private async Task OpenAttachMenuAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var page = Application.Current is { Windows.Count: > 0 } app ? app.Windows[0].Page : null;

        if (page is null)
        {
            return;
        }

        var options = _attachments is null
            ? new[] { "读文件" }
            : new[] { "选图片 / 文件", "截图", "粘贴图片" };

        var choice = await page.DisplayActionSheetAsync("往这条消息里添加内容", "取消", null, options);

        switch (choice)
        {
            case "读文件":
            case "选图片 / 文件":
                await PickFileOrImageAsync();
                break;

            case "截图":
                await CaptureScreenshotImageAsync();
                break;

            case "粘贴图片":
                await PasteClipboardImageAsync();
                break;
        }
    }

    /// <summary>截图：调系统截图（框选），把截到的图挂到这条消息上。</summary>
    private async Task CaptureScreenshotImageAsync()
    {
        if (IsBusy || _attachments is null)
        {
            return;
        }

        try
        {
            StatusText = "等你框选截图……";

            var image = await _attachments.CaptureScreenshotAsync();

            if (image is null)
            {
                Messages.Add(ChatBubble.System("没等到截图。也可以先截好图，再点 + → 粘贴图片。"));
                return;
            }

            AttachImage(image, "截图");
        }
        catch (Exception ex)
        {
            Messages.Add(ChatBubble.System("截图失败：" + ex.Message));
        }
        finally
        {
            if (StatusText == "等你框选截图……")
            {
                StatusText = "还没说话";
            }
        }
    }

    /// <summary>
    /// 粘贴图片：读剪贴板里的图片，挂到这条消息上（文字直接 Ctrl+V 贴进输入框）。
    /// 也是 Ctrl+V 直接贴图时的落点（见 ChatPage.Windows.cs 的 OnPaste）。
    /// </summary>
    [RelayCommand]
    private async Task PasteClipboardImageAsync()
    {
        if (IsBusy || _attachments is null)
        {
            return;
        }

        try
        {
            var image = await _attachments.ReadClipboardImageAsync();

            if (image is null)
            {
                Messages.Add(ChatBubble.System("剪贴板里没有图片。文字内容可以直接在输入框里 Ctrl+V 粘贴。"));
                return;
            }

            AttachImage(image, "剪贴板");
        }
        catch (Exception ex)
        {
            Messages.Add(ChatBubble.System("粘贴图片失败：" + ex.Message));
        }
    }

    /// <summary>一条消息最多附一张图，图片字节上限（模型单图 32MiB；留出 base64 与请求体余量）。</summary>
    private const int MaxImageBytes = 12 * 1024 * 1024;

    /// <summary>只发了图、没打字时的默认提示词。</summary>
    private const string DefaultImagePrompt = "我发了一张图片，你帮我看看，把里面要做的事拆成任务";

    /// <summary>
    /// 把图片挂到这条消息上（发送时一起给 AI）。再截 / 再贴一次会替换掉上一张。
    ///
    /// 【为什么只留一张】"一条消息附一张图"覆盖了截图/粘贴的主要用法；
    /// 状态只有两个：有图（输入区上面一条"已附图片 [移除]"）/ 没图。
    /// </summary>
    private void AttachImage(ChatImageAttachment image, string source)
    {
        if (image.Bytes.Length == 0 || image.Bytes.Length > MaxImageBytes)
        {
            Messages.Add(ChatBubble.System("这张图太大了（或没读到内容），换一张小一点的试试。"));
            return;
        }

        _pendingImage = image;
        HasPendingImage = true;
        PendingImageText = $"已附 1 张图片（来自{source}）——发送时一起发给 AI；点「移除」可以不要。";
        StatusText = "还没说话";
    }

    /// <summary>移除待发图片。</summary>
    [RelayCommand]
    private void RemovePendingImage()
    {
        _pendingImage = null;
        HasPendingImage = false;
        PendingImageText = string.Empty;
    }

    /// <summary>发失败时把图留着、原话放回输入框，再点一次发送就带上它。</summary>
    private void RestoreAfterFailure(string userText, ChatImageAttachment? image)
    {
        if (image is null)
        {
            InputText = userText;
            return;
        }

        InputText = userText.Replace("\n［图片］", string.Empty);
        _pendingImage = image;
        HasPendingImage = true;
        PendingImageText = "上一条没发出去，图片还留着——再点一次发送会带上它。";
    }

    /// <summary>选的图片文件扩展名 → MIME（模型支持 JPEG / PNG / GIF / WebP）。</summary>
    private static readonly Dictionary<string, string> PickedImageMimes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif"
    };

    /// <summary>
    /// 选图片 / 文件：
    /// - 选到图片（png / jpg / jpeg / webp / gif）→ **直接当图片发给 AI 看**（选了就发，和读文件一样）；
    ///   以前选 PNG 会走"读文件"把二进制当文本读出来，AI 只看到 `?PNG` 乱码——所以这里先按扩展名分流。
    /// - 选到 pdf / docx / 纯文本 → 照旧解析出文字发过去。
    /// </summary>
    [RelayCommand]
    private async Task PickFileOrImageAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            var result = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "选一张图片，或 pdf / docx / 纯文本"
            });
            if (result is null)
            {
                return;
            }

            var extension = Path.GetExtension(result.FileName);

            // ---------- 图片：直接当图发 ----------
            if (PickedImageMimes.TryGetValue(extension, out var mime))
            {
                await using var imageStream = await result.OpenReadAsync();
                using var buffer = new MemoryStream();
                await imageStream.CopyToAsync(buffer);

                var bytes = buffer.ToArray();

                if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
                {
                    Messages.Add(ChatBubble.System("这张图片太大了（超过 12MB），换一张小一点的试试。"));
                    return;
                }

                await SendImageAsync(new ChatImageAttachment(bytes, mime));
                return;
            }

            // ---------- 文档：解析文字 ----------
            await using var stream = await result.OpenReadAsync();
            var text = await _api.ExtractTextAsync(stream, result.FileName);
            if (string.IsNullOrWhiteSpace(text))
            {
                Messages.Add(ChatBubble.System(
                    "这个文件没读出文字，可能不是 pdf / docx / 纯文本，也不是图片（png / jpg / webp / gif）。"));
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
            Messages.Add(ChatBubble.System("选文件失败：" + ex.Message));
        }
    }

    /// <summary>
    /// 把一张图连同默认提示词直接发出去（选图片文件时用；和「读文件」一样，选了就发，不用再点一次发送）。
    /// </summary>
    private async Task SendImageAsync(ChatImageAttachment image)
    {
        if (IsBusy)
        {
            return;
        }

        ClearSuggestions();

        var shown = DefaultImagePrompt + "\n［图片］";

        var bubble = ChatBubble.User(shown);
        Messages.Add(bubble);
        InputText = string.Empty;
        RemovePendingImage();

        var saved = await SaveAsync(ChatMessage.RoleUser, shown, null, null);
        if (saved is not null)
        {
            bubble.AttachRecord(saved);
        }

        await RunAsync(shown, image);
    }

    private async Task RunAsync(string userText, ChatImageAttachment? image = null)
    {
        IsBusy = true;

        // 【顶部不写「AI 正在想……」（2026-12-15 UI 瘦身）】
        // 等待中的转圈和那句话只在输入区上方那一行（ChatPage.xaml 第 2 行）显示；
        // 顶部状态条只表达连接状态，两处同时出现等于同一句话说两遍。
        // 连接状态由下面的 EnsureAsync 回调（"AI 服务正在启动……"）和 SetReadyStatus 负责。
        var healthOk = false;
        var serverHasKey = false;

        try
        {
            var health = await _guard.EnsureAsync(s => StatusText = s);

            if (!health.Ok)
            {
                IsServerReady = false;
                Messages.Add(ChatBubble.System(
                    $"连不上 AI 服务（{_guard.DisplayAddress}）：{health.ErrorMessage}"));
                StatusText = "连不上 AI 服务";
                return;
            }

            healthOk = true;
            serverHasKey = health.AiReady;

            // 【为什么不能只看 health.AiReady】
            // 那是"服务端配置文件里有没有 key"——密钥改成界面填之后，
            // 服务端那份是刻意留空的（否则打包发出去等于送钥匙）。
            // 真正的问题是"这次请求有没有钥匙可用"：服务端有，或
            // 设置里填的那把会随请求带上，都算就绪。真填错了，上游的
            // 401 会顺着这条链路显示出来，比在这里猜更准。
            if (!health.AiReady && !_ai.HasKey)
            {
                // 服务在、钥匙没有：和 CheckServerAsync 一样不算就绪（状态点不亮绿的）。
                IsServerReady = false;
                Messages.Add(ChatBubble.System(
                    "还没有 AI 密钥。到「设置 → AI 接入」里填上你自己的密钥（填完点「保存并试一下」就能验证）。"));
                StatusText = "AI 密钥没填";
                return;
            }

            // 服务在、钥匙也有：顶部立刻回到就绪（若刚把服务拉起来，顶掉"正在启动……"那句）。
            // 等回复期间顶部保持连接状态；「AI 正在想……」只在输入区上方那一行。
            SetReadyStatus(serverHasKey);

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
            var today = _clock.Today;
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
                    var one = await _api.AgentAsync(history, today, image?.Bytes, image?.MimeType ?? "image/png");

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
                // 顶部不再写「AI 没回上来」：轮次成败由气泡说，顶部只表达连接状态（finally 回到就绪）。
                Messages.Add(ChatBubble.System($"AI 没回上来：{lastError ?? "没收到回复"}"));
                RestoreAfterFailure(userText, image);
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

            // 【状态条不再报「改了 N 条 / 说完了」（2026-12-15 UI 瘦身）】
            // 改动明细和回执气泡已经把这件事说清楚了；顶部只表达连接状态，
            // 本轮就绪由 finally 里的 SetReadyStatus 恢复。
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
            // 只有"还没连上就出错"才会留下这句；已经连上之后的异常由 finally 恢复成就绪。
            StatusText = "出错了";
            RestoreAfterFailure(userText, image);
        }
        finally
        {
            IsBusy = false;

            // 每轮结束把顶部状态条恢复为就绪：一轮的成败（「AI 没回上来」「出错了」）
            // 气泡里已经说了；连不上 / 没填密钥的两条路已各自设好提示，不会被这里覆盖。
            if (healthOk && IsServerReady)
            {
                SetReadyStatus(serverHasKey);
            }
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
