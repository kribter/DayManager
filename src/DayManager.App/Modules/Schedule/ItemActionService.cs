using DayManager.Core.Enums;
using DayManager.App.Modules.Timer;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 一条任务的"更多"菜单：重命名、删除、改状态。
///
/// 【为什么这些逻辑不住在 MainViewModel 里了】
/// 大任务详情页也要对子任务用同一套菜单。
/// 把这一百行复制一份是最快的做法，但代价是：
/// 将来加一个"移到另一天"要改两处，改漏一处就变成"在日程页能做、在详情页做不了"——
/// 用户只会觉得软件莫名其妙，不会想到是两个菜单不同步。
/// 所以抽出来，两页共用同一个实现。
///
/// 【为什么它要一个 onChanged 回调，而不是自己刷新页面】
/// 它不知道调用方是怎么显示数据的：日程页要按当前日期重查，
/// 详情页要按项目重查。刷新动作只能由调用方给，
/// 硬写一种会让另一个页面刷错。
/// </summary>
public class ItemActionService
{
    private readonly ItemRepository _items;

    /// <summary>
    /// 「先做 10 分钟」的轮：完成 / 跳过 / 放弃 / 删除 / 改回待办时把该条的轮收掉。
    /// 可空：没有计时能力的平台（或只构造来测菜单的场合）安静降级。
    /// </summary>
    private readonly FocusSessionService? _focus;

    public ItemActionService(ItemRepository items, FocusSessionService? focus = null)
    {
        _items = items;
        _focus = focus;
    }

    /// <summary>
    /// 弹出菜单并执行选中的动作。
    /// </summary>
    /// <param name="item">被操作的那一行。</param>
    /// <param name="onChanged">动作确实改了数据时调用它刷新界面；没改就不调（比如点了取消）。</param>
    public async Task ShowMenuAsync(ItemViewModel item, Func<Task>? onChanged = null,
        Func<ItemViewModel, Task>? edit = null, Func<ItemViewModel, Task>? toggleTimer = null,
        Func<ItemViewModel, Task>? focus = null, Func<ItemViewModel, Task>? complete = null)
    {
        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        var choices = BuildChoices(item);
        if (edit is not null)
        {
            choices.Remove("重命名");
            choices.Insert(0, "编辑");
        }
        if (toggleTimer is not null)
        {
            choices.Remove(MenuStartCounting);
            if (item.CanStartPause) choices.Insert(Math.Min(1, choices.Count), item.IsCounting ? "暂停计时" : "开始计时");
        }
        if (focus is not null && item.CanFocus) choices.Insert(Math.Min(2, choices.Count), "先做 10 分钟");
        var action = await page.DisplayActionSheetAsync(item.Title, "取消", null, choices.ToArray());
        if (action == "编辑" && edit is not null) { await edit(item); return; }
        if (action is ("开始计时" or "暂停计时") && toggleTimer is not null) { await toggleTimer(item); return; }
        if (action == "先做 10 分钟" && focus is not null) { await focus(item); return; }
        if (action is ("标记完成" or "改回待办") && complete is not null) { await complete(item); return; }

        if (action is null || action == "取消")
        {
            return;
        }

        var changed = false;

        try
        {
            switch (action)
            {
                case MenuStartCounting:
                    // 【2026-12-23 接回计时】菜单项从"只标进行中"改名「开始计时」：现在真的开表。
                    // 统一走 EnsureCounting（待办→开始计时；暂停中→继续；已了结/跳过返回 null 不复活）。
                    changed = await StartCountingAsync(item);
                    break;

                case "标记完成":
                    await SetStatusAsync(item, ItemStatus.Done);
                    changed = true;
                    break;

                case "改回待办":
                    await SetStatusAsync(item, ItemStatus.Pending);
                    changed = true;
                    break;

                case MenuSkip:
                    changed = await SkipAsync(page, item);
                    break;

                case MenuUnskip:
                    await SetStatusAsync(item, ItemStatus.Pending);
                    changed = true;
                    break;

                case MenuAbandon:
                    changed = await AbandonAsync(page, item);
                    break;

                case "还是要做（改回待办）":
                    await SetStatusAsync(item, ItemStatus.Pending);
                    changed = true;
                    break;

                case MenuStep:
                    changed = await EditStepAsync(page, item);
                    break;

                case "重命名":
                    changed = await RenameAsync(page, item);
                    break;

                case MenuMakeDaily:
                    changed = await MakeDailyAsync(page, item);
                    break;

                case MenuMakeOnce:
                    await _items.SetDailyAsync(item.Id, daily: false);
                    changed = true;
                    break;

                case MenuMakeDeadline:
                    changed = await MakeDeadlineAsync(page, item);
                    break;

                case MenuStar:
                    await _items.SetPriorityAsync(item.Id, Priority.High);
                    changed = true;
                    break;

                case MenuUnstar:
                    await _items.SetPriorityAsync(item.Id, Priority.Normal);
                    changed = true;
                    break;

                case "删除":
                    changed = await DeleteAsync(item);
                    break;
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
            return;
        }

        if (changed && onChanged is not null)
        {
            await onChanged();
        }
    }

    // 菜单项的文字做成常量：switch 里要按同一个字符串判断，
    // 两边各写一次字面量的话，改文案时忘了改另一处就会静默失效——
    // 点了没反应，还不报错，是最难查的一类 bug。
    private const string MenuSkip = "今天先跳过（明天再来）";
    private const string MenuUnskip = "撤销跳过（改回待办）";
    private const string MenuAbandon = "放弃不做了";
    private const string MenuStartCounting = "开始计时";
    private const string MenuStep = "改第一步";
    private const string MenuMakeDaily = "改成每天";
    private const string MenuMakeOnce = "改成只做一次";
    private const string MenuMakeDeadline = "改成期限（只剩截止日）";
    private const string MenuStar = "标为重要";
    private const string MenuUnstar = "取消重要";

    /// <summary>
    /// 菜单项按当前状态动态生成：已经完成的条目不该再显示"标记完成"。
    /// </summary>
    private static List<string> BuildChoices(ItemViewModel item)
    {
        var choices = new List<string>();

        // 容器（按子项算完成）没有自己的完成状态：进度由叶子汇总，
        // 勾它等于把「做到一半」伪装成「做完了」。所以不提供「标记进行中 / 完成 / 改回待办」。
        var isContainer = item.IsContainer;

        // 【2026-12-23 接回计时】「开始计时」只给待办：
        //   - 进行中（在走 / 暂停）本来就在进行中，继续走卡片或 10′；
        //   - 跳过（不论是不是今天）不复活：今天跳过要反悔走「撤销跳过」；
        //   - 完成 / 放弃已了结，不再给"开始"（EnsureCounting 对它们也返回 null）。
        if (!isContainer && item.Item.Status == ItemStatus.Pending)
        {
            choices.Add(MenuStartCounting);
        }

        if (!isContainer && item.Item.Status != ItemStatus.Done)
        {
            choices.Add("标记完成");
        }
        else if (!isContainer)
        {
            choices.Add("改回待办");
        }

        //
        // 【为什么"跳过"和"放弃"都要在，而且措辞要自带后果】
        // 两者在界面上都是"今天不做它"，后果完全相反：
        //   跳过 = 明天照常回来（我今天有事，不是不做）
        //   放弃 = 永远不再出现（我承认不做了）
        // 混成一个选项的后果是：用户以为只是今天不做，结果那条任务彻底消失了；
        // 或者以为放弃了，结果它天天回来烦他。
        //
        if (item.Item.Status == ItemStatus.Skipped)
        {
            // 【跳过之后要能撤销（2026-12-05 补）】
            // 以前跳过是单向的：误触了只能等第二天自动回来，或者点卡片偷偷开始计时。
            // 现在跳过段不给启动，就必须给一个明确的"反悔"入口。
            choices.Add(MenuUnskip);
            choices.Add(MenuAbandon);
        }
        else if (item.Item.Status != ItemStatus.Done && item.Item.Status != ItemStatus.Abandoned)
        {
            choices.Add(MenuSkip);
            choices.Add(MenuAbandon);
        }
        else if (item.Item.Status == ItemStatus.Abandoned)
        {
            choices.Add("还是要做（改回待办）");
        }

        // 已经了结的事不需要再教人怎么开头
        if (item.Item.Status != ItemStatus.Done && item.Item.Status != ItemStatus.Abandoned)
        {
            choices.Add(MenuStep);
        }

        // 优先级：只一个可选的「重要」星标，不做三档。
        choices.Add(item.IsImportant ? MenuUnstar : MenuStar);

        // 【形态也能改，不只新建时能选】
        // 原来"每天"只在新建的形态按钮里有，建完就锁死：
        // 一件本该每天做的事被按天摊成一串一次性待办之后，没有任何办法收回来。
        // 容器（按子项算完成）不给这一项——它的完成方式不是"一次/每天"这一回事。
        if (item.Item.CompletionMode == CompletionMode.PerOccurrence)
        {
            choices.Add(MenuMakeOnce);
        }
        else if (item.Item.CompletionMode == CompletionMode.Once)
        {
            choices.Add(MenuMakeDaily);
        }

        // 改成期限：已经是"只剩截止日"就不用再改了。
        if (item.Item.Shape != ItemShape.DeadlineOnly)
        {
            choices.Add(MenuMakeDeadline);
        }

        choices.Add("重命名");
        choices.Add("删除");

        return choices;
    }

    /// <summary>
    /// 改成每天：先问一句，并说清会顺手清掉几条旧账。
    ///
    /// 【为什么"清旧账"必须写在确认框里】
    /// 它删的是别的东西——同名的、更早的、没做完的那些记录。
    /// 不告诉他一声就动手，等于背着他删了数据；
    /// 而删的这几条偏偏是他自己都忘了还挂着的残渣。
    /// </summary>
    private async Task<bool> MakeDailyAsync(Page page, ItemViewModel item)
    {
        var leftovers = await _items.CountDailyLeftoversAsync(item.Title);

        var message = leftovers > 0
            ? $"「{item.Title}」以后每天都会出现，漏了不滚欠账。\n\n"
              + $"之前还有 {leftovers} 条更早没做完的同名记录，会一起清掉（已经做完的保留）。"
            : $"「{item.Title}」以后每天都会出现，漏了不滚欠账。";

        var ok = await page.DisplayAlertAsync("改成每天", message, "改成每天", "算了");

        if (!ok)
        {
            return false;
        }

        await _items.SetDailyAsync(item.Id, daily: true);
        return true;
    }

    /// <summary>改成期限：只剩截止日，不再属于某一天（待办 → 常驻带）。</summary>
    private async Task<bool> MakeDeadlineAsync(Page page, ItemViewModel item)
    {
        var value = await page.DisplayPromptAsync(
            "改成期限", "只剩截止日，哪天前做完？（yyyy-MM-dd）",
            initialValue: DateTime.Today.AddDays(7).ToString("yyyy-MM-dd"));

        if (value is null || !DateOnly.TryParse(value.Trim(), out var deadline))
        {
            return false;
        }

        var updated = await _items.SetDeadlineAsync(item.Id, deadline);
        if (updated is null)
        {
            return false;
        }

        item.Update(updated);
        return true;
    }

    private async Task SetStatusAsync(ItemViewModel item, ItemStatus status)
    {
        var updated = await _items.SetStatusAsync(item.Id, status);
        if (updated is not null)
        {
            item.Update(updated);

            // 【2026-12-23 接回计时】完成 / 改回待办等都会停表或了结：
            // 该条还挂着 10 分钟的轮就收掉，不能等它到点对着一件已经结束的事说「到点了」。
            _focus?.CancelForItem(item.Id);
        }
    }

    /// <summary>
    /// 「开始计时」：走仓储的统一入口 <see cref="ItemRepository.EnsureCountingAsync"/>。
    /// 待办 → 进行中 + 开表；暂停中 → 继续；已在计时原样返回；已了结 / 跳过返回 null（不复活）。
    /// 返回 false = 没改（条目已了结 / 跳过或找不到）→ 调用方不触发 onChanged。
    /// </summary>
    private async Task<bool> StartCountingAsync(ItemViewModel item)
    {
        var updated = await _items.EnsureCountingAsync(item.Id);
        if (updated is null)
        {
            return false;
        }

        item.Update(updated);
        return true;
    }

    /// <summary>
    /// 跳过：今天不做，明天照常回来。
    ///
    /// 【为什么要追问一句原因】
    /// 可留空——强制填写的话，"只是不想动"这个真实原因就写不进来，
    /// 而它恰恰是后面最需要被看见的那个。
    /// </summary>
    private async Task<bool> SkipAsync(Page page, ItemViewModel item)
    {
        var reason = await page.DisplayPromptAsync(
            "今天先跳过", "为什么不做了？（可以留空）", "跳过", "取消",
            placeholder: "生病 / 有事 / 被别的事占了");

        // DisplayPromptAsync 点取消返回 null，必须判掉：
        // 否则"取消"会被当成"留空的确认"，任务照样被跳过。
        if (reason is null)
        {
            return false;
        }

        await _items.SetStatusAsync(item.Id, ItemStatus.Skipped, reason);
        // 跳过 = 今天不做：在走的那一轮收掉，不说到点。
        _focus?.CancelForItem(item.Id);
        return true;
    }

    private async Task<bool> AbandonAsync(Page page, ItemViewModel item)
    {
        // 放弃是五态里影响最远的（它永不出现），所以多问一句。
        // 措辞不带指责：写的是"不做了"，不是"放弃吧"。
        var giveUp = await page.DisplayAlertAsync(
            "放弃", $"「{item.Title}」标记为不做了，之后不会再出现在清单里。", "不做了", "再想想");

        if (!giveUp)
        {
            return false;
        }

        await _items.SetStatusAsync(item.Id, ItemStatus.Abandoned, null);
        // 放弃 = 永远不再出现：在走的那一轮收掉，不说到点。
        _focus?.CancelForItem(item.Id);
        return true;
    }

    /// <summary>
    /// 改「最小启动步骤」：两分钟能做完的第一步。
    ///
    /// 【为什么允许留空】
    /// 留空 = 不要这一步。AI 拆解时给每条都填了，但填得不好的情况也有
    /// （它给的"第一步"其实还是整件事），那时用户要能把它去掉，
    /// 而不是被迫天天看一句没用的话。
    ///
    /// 【为什么"取消"和"留空"必须分开处理】
    /// 取消是"我没想好"，空串是"我不要了"——
    /// 合成一种的话，想删掉这句话的人就永远删不掉。
    /// </summary>
    private async Task<bool> EditStepAsync(Page page, ItemViewModel item)
    {
        var value = await page.DisplayPromptAsync(
            "最小启动步骤",
            "两分钟能做完的第一步。留空就是不要了。",
            initialValue: item.Item.MinimalStep ?? string.Empty);

        // 点取消返回 null，留空返回空串。
        if (value is null)
        {
            return false;
        }

        var updated = await _items.SetMinimalStepAsync(item.Id, value);
        if (updated is null)
        {
            return false;
        }

        item.Update(updated);
        return true;
    }

    private async Task<bool> RenameAsync(Page page, ItemViewModel item)
    {
        var newName = await page.DisplayPromptAsync("重命名", "改成：", initialValue: item.Title);

        if (string.IsNullOrWhiteSpace(newName))
        {
            return false;
        }

        await _items.RenameAsync(item.Id, newName);
        return true;
    }

    /// <summary>
    /// 删除是唯一不可逆的选项，所以多问一句。
    /// 而且问的是"确定删掉「标题」"，带上具体内容，
    /// 比干巴巴的"确定删除吗"更能防止误操作。
    /// </summary>
    /// <summary>删除（公开，供卡片上的垃圾桶按钮用；菜单也走这里）。</summary>
    public async Task<bool> DeleteAsync(ItemViewModel item, Func<Task>? onChanged = null)
    {
        var page = CurrentPage;
        if (page is null)
        {
            return false;
        }

        var confirmed = await page.DisplayAlertAsync(
            "删除", $"确定删掉「{item.Title}」？", "删除", "取消");

        if (!confirmed)
        {
            return false;
        }

        await _items.SoftDeleteAsync(item.Id);

        // 删除同样要收轮：否则倒计时还会走到 0:00 对着一条已经删掉的事弹通知。
        _focus?.CancelForItem(item.Id);

        if (onChanged is not null)
        {
            await onChanged();
        }

        return true;
    }

    private static Page? CurrentPage =>
        Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;

    private static async Task ReportErrorAsync(Exception ex)
    {
        var page = CurrentPage;
        if (page is not null)
        {
            await page.DisplayAlertAsync("出错了", ex.Message, "好");
        }
    }
}
