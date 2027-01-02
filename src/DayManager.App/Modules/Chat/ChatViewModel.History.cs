using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.App.Infrastructure;
using DayManager.App.UI.Messages;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Modules.Chat;

namespace DayManager.App.Modules.Chat;

/// <summary>
/// ChatViewModel 的一部分（历史与翻页）。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class ChatViewModel
{
    // ================= 历史 =================

    /// <summary>
    /// 打开对话页时把之前聊过的捞回来。
    ///
    /// 【为什么这一件事值得做】
    /// 对话是这个软件的主界面，而它原先只活在内存里：
    /// 关掉程序再打开，昨天说好的计划、AI 答应过的安排，一个字都不剩。
    /// 那不只是"看不到记录"——AI 每次都从零开始认识你，
    /// 于是它每天重新劝一遍同样的话，而"被重复劝"正是会让人不想打开这个软件的体验。
    /// 决策 D9（上下文跨天延续）能不能成立，全在这一次加载上。
    ///
    /// 【为什么失败要给提示而不是静默】
    /// 静默的后果是"我明明存了却看不到"，用户会以为功能没做。
    /// 存不进去这件事本身必须被看见。
    /// </summary>
    /// <summary>
    /// 换主题之后重新读一遍历史。
    ///
    /// 【为什么非得整页重读，不能只改颜色属性】
    /// 气泡的两个颜色都写在 ChatBubble 上，而气泡是数据行、
    /// 不是控件——没有一个"所有气泡都听着"的通知可以发。
    /// 重读一次库很便宜（最近 50 条），换来的是配色整齐。
    /// 历史还没加载过时不用管，等打开页面那一次自然会带上新配色。
    /// </summary>
    [RelayCommand]
    private async Task LoadHistoryAsync()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        try
        {
            var records = await _chat.GetRecentAsync(LoadLimit);

            foreach (var record in records)
            {
                Messages.Add(ChatBubble.FromRecord(record));
            }

            // 用总数判断，而不是"这一页满没满"：刚好满一页时后面可能还有，
            // 也可能正好没了，模棱两可的按钮最烦人。
            HasMore = await _chat.CountAsync() > ShownCount;

            // 激活顶部焦点条、冷启动示范短句与约定计数
            await RefreshColdStartVisibilityAsync();
            await RefreshFocusBarAsync();
            await LoadPromisesAsync();
        }
        catch (Exception ex)
        {
            Messages.Add(ChatBubble.System($"历史没读出来：{ex.Message}"));
        }
    }

    /// <summary>
    /// 再翻一页更早的消息，插到列表**顶部**。
    ///
    /// 【为什么整窗重取再按 id 去重】
    /// 见 ChatRepository.GetRecentAsync 的说明：期间新来的消息、删掉的一条，
    /// 都会让"跳过前 N 条"这种分页错一格。整窗取回来，只挑没显示过的，
    /// 顺序天然对、也不会重复。
    ///
    /// 【为什么要先打招呼再插】
    /// 往 ScrollView 顶部塞内容，视口会往回跳。页面收到开始消息先量好位置，
    /// 插完之后按新增高度补回去，用户看的那条还停在原处。
    /// </summary>
    [RelayCommand]
    private async Task LoadMoreHistoryAsync()
    {
        if (IsLoadingMore || !HasMore || !_loaded)
        {
            return;
        }

        IsLoadingMore = true;
        IsPrepending = true;

        try
        {
            WeakReferenceMessenger.Default.Send(new ChatHistoryPrependStarted());

            // 窗口 = 已经显示的条数 + 一整页。系统提示不在库里，ShownCount 不算它们。
            var window = await _chat.GetRecentAsync(ShownCount + LoadLimit);
            var shown = Messages.Where(x => x.Id != Guid.Empty).Select(x => x.Id).ToHashSet();
            var older = window.Where(x => !shown.Contains(x.Id)).ToList();

            // 从最旧的一条开始插：倒着插进 index 0，最终顺序才是从早到晚。
            for (var i = older.Count - 1; i >= 0; i--)
            {
                Messages.Insert(0, ChatBubble.FromRecord(older[i]));
            }

            // 同样用总数收口：库里还有没显示过的，按钮就继续在。
            HasMore = await _chat.CountAsync() > ShownCount;
        }
        catch (Exception ex)
        {
            Messages.Add(ChatBubble.System($"更早的消息没读出来：{ex.Message}"));
        }
        finally
        {
            IsPrepending = false;
            IsLoadingMore = false;
            // 插入期间每次 CollectionChanged 都被 IsPrepending 挡掉了，
            // 这里补一次全量重算，把新接上的那一段日期分界对齐。
            RefreshDayDividers();
            WeakReferenceMessenger.Default.Send(new ChatHistoryPrepended());
        }
    }

    /// <summary>
    /// 重算每条气泡上方要不要显示日期条。
    ///
    /// 【为什么每次集合变了都整段重算】
    /// 从顶部插一批旧消息之后，分界点会整段往后移：原来第一条顶着的"今天"，
    /// 现在可能变成中间某条，而真正该顶日期条的是新插进来的最旧一条。
    /// 只给新来的算会留下一条假的旧分界，整段重算最省心也最不容易错。
    ///
    /// 【系统提示不参与】
    /// 连不上后端、删除失败这类话不是对话内容，也没有时间；
    /// 让它顶一条日期条会把"哪天开始的对话"说错。
    /// </summary>
    private void RefreshDayDividers()
    {
        if (IsPrepending)
        {
            return;
        }

        var now = DateTime.Now;
        DateOnly? previousDay = null;

        foreach (var bubble in Messages)
        {
            if (bubble.IsSystem || bubble.CreatedAt is null)
            {
                bubble.SetDayDivider(false, string.Empty);
                continue;
            }

            var day = ChatTime.LocalDay(bubble.CreatedAt.Value);
            var local = bubble.CreatedAt.Value.ToLocalTime().DateTime;
            var needsDivider = previousDay != day;

            bubble.SetDayDivider(needsDivider,
                needsDivider ? ChatTime.DayDivider(local, now) : string.Empty);

            previousDay = day;
        }
    }

    /// <summary>
    /// 清空对话历史。
    ///
    /// 【为什么要多问一句】
    /// 这是这个界面上唯一的破坏性操作，而且一键就能抹掉几十条。
    /// 误点之后要能反悔——所以是软删，不是真删。
    ///
    /// 【为什么确认框写"从界面上清掉"而不是"收起来"】（2026-12-15 UI 瘦身）
    /// 界面上没有找回入口；写"收起来"会让人以为还能翻出来。
    /// 软删只是实现方式，对用户说的是看得见的结果。
    /// </summary>
    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        var ok = await page.DisplayAlertAsync(
            "清空对话", "之前的对话会从界面上清掉。", "清空", "再想想");

        if (!ok)
        {
            return;
        }

        try
        {
            await _chat.ClearAsync();
            Messages.Clear();
            // 清空之后没有"更早的"了，按钮要跟着消失，
            // 否则点一下只会白查一次库、什么也没翻出来。
            HasMore = false;
        }
        catch (Exception ex)
        {
            await page.DisplayAlertAsync("没清成", ex.Message, "好");
        }
    }

    /// <summary>
    /// 存一条消息。
    ///
    /// 【为什么存失败要在界面上说】
    /// 用户要的就是"留得住"。存不进去却什么都不说，
    /// 他会一直以为留住了，直到某天打开发现是空的。
    /// </summary>

    /// <summary>
    /// 删掉单独一条。
    ///
    /// 【为什么不弹"确定吗"】
    /// 清空全部那样一键抹几十条才需要再确认一次；
    /// 删一条的判断已经由"你点的就是这一条"承担了。
    /// 再问一遍是在暗示这一步有后果，而它其实没有：
    /// 删掉的是话，AI 做过的改动不受影响（要反悔数据，走「撤回」）。
    ///
    /// 【为什么 AI 说的也能删】
    /// 答非所问的那一次、夹在中间碍眼的那一句，留着只会让整段对话更难读。
    /// </summary>
    [RelayCommand]
    private async Task DeleteAsync(ChatBubble bubble)
    {
        // 还没落库的（Guid.Empty）本来就不在数据库里，从界面上拿掉就是全部。
        if (bubble.Id != Guid.Empty)
        {
            try
            {
                await _chat.DeleteAsync(bubble.Id);
            }
            catch (Exception ex)
            {
                Messages.Add(ChatBubble.System($"没删掉：{ex.Message}"));
                return;
            }
        }

        Messages.Remove(bubble);
    }

    private async Task<ChatMessage?> SaveAsync(string role, string text, Guid? batchId, string? outcomesJson)
    {
        try
        {
            return await _chat.AddAsync(role, text, batchId, outcomesJson);
        }
        catch (Exception ex)
        {
            Messages.Add(ChatBubble.System($"这条没存下来：{ex.Message}"));
            return null;
        }
    }

    private static string? SerializeOutcomes(IReadOnlyList<ActionOutcomeDto> outcomes) =>
        outcomes.Count == 0 ? null : JsonSerializer.Serialize(outcomes);

    private static Page? CurrentPage =>
        Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;

}
