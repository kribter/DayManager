using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Achievements;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// MainViewModel 的一部分（翻页与「回到今天」）。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class MainViewModel
{
    // ================= 翻页 =================

    [RelayCommand]
    private async Task PreviousDayAsync()
    {
        SelectedDate = SelectedDate.AddDays(-1);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task NextDayAsync()
    {
        SelectedDate = SelectedDate.AddDays(1);
        await LoadAsync();
    }

    /// <summary>一步回到今天。</summary>
    [RelayCommand]
    private async Task GoTodayAsync()
    {
        // 「今天」按日界算，不是日历日：日界 4 点时凌晨 1 点按这个键仍停在昨天。
        SelectedDate = _clock.Today.ToDateTime(TimeOnly.MinValue);
        await LoadAsync();
    }

    /// <summary>点最左边的形态按钮：展开 / 收起那一排选项。</summary>
    [RelayCommand]
    private void ToggleShapePicker()
    {
        IsShapePickerOpen = !IsShapePickerOpen;
    }

    /// <summary>
    /// 选一种形态。CommandParameter 传字符串而不是枚举，是因为 XAML 里写
    /// "Timed" 比写 x:Static 简单，也不会拼错类型全名；认不出来的值一律退回「今天」。
    /// </summary>
    [RelayCommand]
    private void PickShape(string shape)
    {
        NewItemShape = shape switch
        {
            nameof(AddShape.Timed) => AddShape.Timed,
            nameof(AddShape.Deadline) => AddShape.Deadline,
            nameof(AddShape.Daily) => AddShape.Daily,
            _ => AddShape.Day
        };
        IsShapePickerOpen = false;
    }

    /// <summary>选重复规则（每天 / 工作日 / 周末 / 每月）。</summary>
    [RelayCommand]
    private void PickRepeatRule(string rule)
    {
        NewRepeatRule = rule switch
        {
            nameof(RepeatRuleKind.Workday) => RepeatRuleKind.Workday,
            nameof(RepeatRuleKind.Weekend) => RepeatRuleKind.Weekend,
            nameof(RepeatRuleKind.Monthly) => RepeatRuleKind.Monthly,
            _ => RepeatRuleKind.Daily
        };
    }

    [RelayCommand]
    private async Task AddItemAsync()
    {
        // 用户可能在没输入的情况下点了按钮，这里静默忽略即可，
        // 弹窗骂人只会增加使用摩擦。
        if (string.IsNullOrWhiteSpace(NewTitle))
        {
            return;
        }

        try
        {
            var title = NewTitle.Trim();

            // 【四种形态各走一个专用创建入口，别靠时间字段反推】
            // 11-21 那次事故的根，就是 date 和 dueDate 落库后长得一模一样、
            // 下游只能猜。现在 Shape 由入口写死，界面这边只负责选入口。
            // 定点 / 定日仍挂在 SelectedDay 上：翻到哪天写的就记到哪天，
            // 否则翻页会变成"只能看、不能写"，而且当场显示正确、隔天消失，最难回溯。
            switch (NewItemShape)
            {
                case AddShape.Timed:
                    // 结束时间默认为开始 + 1 小时；用户改了就以改的为准。
                    await _itemRepository.AddToDayAsync(title, SelectedDay, NewTime, NewEndTime);
                    break;
                case AddShape.Deadline:
                    // 截止日跟当前翻到哪天无关：常驻带锚定真实今天，不随 SelectedDay 走。
                    await _itemRepository.AddDeadlineAsync(
                        title, DateOnly.FromDateTime(DeadlineDate));
                    break;
                case AddShape.Daily:
                    // 每次各算一次，按选的重复规则写 RRule（每天/工作日/周末/每月）。
                    await _itemRepository.AddToDayAsync(title, SelectedDay,
                        completionMode: CompletionMode.PerOccurrence,
                        rrule: BuildRrule(NewRepeatRule, MonthlyDay));
                    break;
                default:
                    await _itemRepository.AddToDayAsync(title, SelectedDay);
                    break;
            }

            // 清空输入框、形态退回默认、收起选择区，让用户可以直接接着输入下一条；
            // 形态必须重置，否则连着录第二条时会莫名其妙又变成一个截止日/每天。
            // 这种"添加后可以连续录入"的手感，决定了你会不会真的每天用它记录。
            NewTitle = string.Empty;
            NewItemShape = AddShape.Day;
            IsShapePickerOpen = false;

            // 【加完必须能看见（2026-12-05）】「今日待办」如果被折叠过，
            // 新加的那条就藏起来了——用户的结论会是"没加上"，然后加第二遍。
            // 折叠是个临时视图偏好，不该压过"我刚做的事要看得见"。
            if (!IsTodayExpanded)
            {
                IsTodayExpanded = true;
                Preferences.Default.Set(KeyTodayExpanded, true);
            }

            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>按选的重复规则生成 RRule 字符串（只做常见子集）。</summary>
    private static string BuildRrule(RepeatRuleKind kind, int monthDay) => kind switch
    {
        RepeatRuleKind.Daily => "FREQ=DAILY",
        RepeatRuleKind.Workday => "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR",
        RepeatRuleKind.Weekend => "FREQ=WEEKLY;BYDAY=SA,SU",
        RepeatRuleKind.Monthly => $"FREQ=MONTHLY;BYMONTHDAY={monthDay}",
        _ => "FREQ=DAILY"
    };

    /// <summary>
    /// 打勾 / 取消打勾。
    ///
    /// 【为什么这里只做完成和撤销，没有"进行中"】
    /// 打勾框的心智模型是二元的：做了 / 没做。
    /// "进行中"是一个需要额外决策的中间态，放在每次都要点的按钮上会让人犹豫，
    /// 所以它放在右侧的 ⋯ 菜单里。这是刻意区分常用操作和不常用操作。
    /// </summary>
    [RelayCommand]
    private async Task ToggleCompleteAsync(ItemViewModel item)
    {
        try
        {
            // 为什么这里不能用 SetStatusAsync：勾完成的那一刻要顺手把
            // 这段计时结算成 ActualMinutes，那是 AI 判断"你做事要花多久"的唯一依据。
            var wasFloating = FloatingItems.Contains(item);

            // 【跳过的条目也走整页重查（2026-12-05）】
            // 它同时还在 SkippedItems 里：只做"从 TodayItems 挪到 DoneItems"的话，
            // 同一个 ItemViewModel 会同时挂在「跳过的事」和「做完的事」两段，
            // 跳过段标题的计数也不变。重查一次两个查询口径一起变，最省心。
            var wasSkipped = SkippedItems.Contains(item);

            var updated = await _itemRepository.ToggleDoneAsync(item.Id);

            if (updated is null)
            {
                return;
            }

            // 【2026-12-23 接回计时】到点前勾完成：该条在走的 10 分钟轮收掉，不说到点
            // （设计稿 §3.1：别对着已经做完的事说「10 分钟到了」）。取消完成不需要收。
            if (updated.Status == ItemStatus.Done)
            {
                _focus?.CancelForItem(item.Id);
            }

            // Phase 1.5 · W1.3：0 分钟任务勾完成 + 刚才连续工作应用活跃 ≥10 分钟 → 5 秒轻补录 Toast
            if (updated.Status == ItemStatus.Done)
            {
                var curUsage = _usageSource?.Current;
                if (curUsage is not null
                    && DayManager.Core.Modules.Time.EntertainmentApps.Classify(curUsage.AppId, null) == AppKind.Work)
                {
                    var now = DateTimeOffset.Now;
                    var workMins = curUsage.MinutesSince(now);
                    var offer = DayManager.Core.Modules.Timer.RetroactiveFocusRules.Evaluate(
                        updated, workMins, now, now);
                    if (offer is not null)
                    {
                        ShowRetroactiveFocusToast(offer);
                    }
                }
            }

            // 【2026-12-20 第二刀 A：勾完成顺手推进目标】
            // 这条日程如果正是某个 Active 目标的「下一段」（NextStepItemId），勾完成就要把它
            // 记进「已走过」并清掉下一段。必须在下面任何分支之前做：
            // 后面的 wasFloating / wasSkipped / 取消完成 几条路会直接 return 或整页重查，
            // 放在重查之后的话，重查时目标还挂着旧下一段，月历/清单会短暂对不上。
            // 【P2-1：取消完成要把这次自动推进收回来】
            // 取消勾（updated.Status != Done）时调 OnItemUncompletedAsync：只回滚「最近一条已走过」
            // 恰好是这条日程自动推进出来的 step 的目标，把手动「做完了」写进去的已走过原样留着。
            if (updated.Status == ItemStatus.Done && _goals is not null)
            {
                var advanced = await _goals.OnItemCompletedAsync(item.Id);
                if (advanced.Count > 0)
                {
                    var goalName = advanced[0].After.Name;
                    ShowTimedToast(
                        DayManager.Core.Modules.Goals.GoalSplitRules.BuildNextStepCompletedToast(goalName),
                        "排下一段",
                        DayManager.Core.Modules.Goals.GoalSplitRules.NextStepToastSeconds,
                        async () =>
                        {
                            if (Shell.Current is not null)
                            {
                                await Shell.Current.GoToAsync("//Goals");
                            }
                        });
                }
            }
            else if (_goals is not null)
            {
                await _goals.OnItemUncompletedAsync(item.Id);
            }

            // 【2026-12-12 停用】勾完成不再弹「记成一条成就?」。
            // 用户用了一周之后的反馈：每天任务天天弹，这已经成了新的打断源。
            // 判定函数 AchievementSuggestion 留在 Core 备用（将来想开再接上），
            // 这里只把调用摘掉——**不新增开关**，少一个设置项。
            // 成就仍有三个入口：他报喜、他明确说「这个记一下」、展柜里手动加。

            if (wasFloating || wasSkipped || (!TodayItems.Contains(item) && !DoneItems.Contains(item)))
            {
                // 【常驻项提前完成，必须整页重查，不能就地改这一行】
                // 一勾完成，它就不再满足「还悬着」：常驻带该把它收起，
                // 而 GetDayListAsync 的 completedThatDay 分支会把它接进
                // 底部「今天做完的事」——从「一直悬着」搬到「做到了」，
                // 这次搬家是两个查询口径一起变的结果，就地 Update 做不到。
                // 取消完成同理，它会从清单回到常驻带。
                await LoadAsync();
                return;
            }

            item.Update(updated);

            if (item.IsDone)
            {
                // 【勾完成：搬到底部那一段，不重查】
                // 重查会把滚动位置扔回顶部，而"做完一条"是高频动作，
                // 连着点几条时它就一直跟你作对（这条教训写在 ToggleStartPauseAsync 上）。
                // 搬集合是就地操作：界面跟着动一下，位置也稳。
                // 放到最前面，是因为刚做完的那条最可能是他想看一眼的那条。
                TodayItems.Remove(item);
                DoneItems.Insert(0, item);
            }
            else
            {
                // 【取消完成：整页重查】
                // 它要回到主清单里按日期排好的位置，而那个排序在仓储层，
                // 在内存里猜一个插入点迟早会错位。取消完成是低频动作，
                // 重查一次换"位置一定对"，划算。
                await LoadAsync();
                return;
            }

            UpdateSummary();
            UpdateDayLoad();
            await RefreshWeekAsync();
            OnPropertyChanged(nameof(ShowDoneSection));
            OnPropertyChanged(nameof(ShowEmptyHint));
            // 做完一条就从 TodayItems 里拿走一条：折叠态摘要在 0 件时要消失、件数也要跟着减。
            OnPropertyChanged(nameof(ShowCollapsedTodaySummary));
            OnPropertyChanged(nameof(CollapsedTodaySummary));

            // 这条路径没有整页重查（为了保住滚动位置），所以月历视图下要手动补刷一次：
            // 否则刚勾完的条目在月历上还是「没做完」的旧样子。清单视图下这是 no-op。
            if (IsMonthView)
            {
                await LoadCalendarAsync();
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>右滑手势：今天先跳过（明天自动回来）。</summary>
    [RelayCommand]
    private async Task DelayToTomorrowAsync(ItemViewModel item)
    {
        try
        {
            if (item.Item.Status is ItemStatus.Done or ItemStatus.Abandoned)
            {
                return;
            }

            await _itemRepository.SetStatusAsync(item.Id, ItemStatus.Skipped, null);
            // 跳过 = 今天不做：该条在走的 10 分钟轮收掉，不说到点。
            _focus?.CancelForItem(item.Id);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 撤销跳过：把「今天跳过的事」里那一条改回待办。
    ///
    /// 【为什么从右滑进来，而不是一个按钮】用户原话："对于跳过的，再右滑一次撤销跳过就好了"。
    /// 跳过是右滑出去的，撤销就是右滑回来——对称、不用记第二个入口。
    /// （⋯ 菜单里的同名项仍留着，供大任务页那套共用菜单用。）
    /// </summary>
    [RelayCommand]
    private async Task UnskipAsync(ItemViewModel item)
    {
        try
        {
            // 只处理真的停在这一天跳过态的条目，别把别的状态顺手改成待办。
            if (!item.IsSkippedToday)
            {
                return;
            }

            await _itemRepository.SetStatusAsync(item.Id, ItemStatus.Pending, null);
            // 改回待办会把表停掉；该条若还挂着轮（例如别的入口改的状态），一并收掉。
            _focus?.CancelForItem(item.Id);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>铅笔：打开详情编辑弹窗。</summary>
    [RelayCommand]
    private async Task EditItemAsync(ItemViewModel item)
    {
        await Shell.Current.Navigation.PushModalAsync(
            new ItemEditPage(item.Item, _itemRepository, () => _ = LoadAsync()));
    }

    /// <summary>右下角加号：打开新建弹窗。</summary>
    [RelayCommand]
    private async Task OpenCreateAsync()
    {
        await Shell.Current.Navigation.PushModalAsync(
            new ItemEditPage(null, _itemRepository, () => _ = LoadAsync(), initialDay: SelectedDay));
    }

    /// <summary>
    /// 启动 / 暂停：一个按钮来回切。
    ///
    /// 【为什么这条要把二级菜单里的东西挪出来】
    /// "开始做"是这个软件最重要的一次点击——
    /// 整个产品要解决的其实就是"启动不了"这一件事。
    /// 把它埋在菜单里第二层，等于给最重要的一步加了两下操作。
    ///
    /// 【为什么按下之后就地更新这一行，而不是整页重载】
    /// 点完立刻看到"暂停"两个字和走起来的数字，人才相信刚才那一下生效了。
    /// 而且整页重建会把滚动位置扔回顶部——连着点几条时它就会一直跟你作对。
    /// </summary>
    [RelayCommand]
    private async Task ToggleStartPauseAsync(ItemViewModel item)
    {
        try
        {
            // 跳过 = 今天明确不做。要反悔请走「撤销跳过」，别从这一条暗渡陈仓。
            if (SkippedItems.Contains(item))
            {
                return;
            }

            var updated = await _itemRepository.ToggleStartPauseAsync(item.Id);

            if (updated is not null)
            {
                item.Update(updated);
                UpdateSummary();

                // 【2026-12-23 接回计时】手动点卡片暂停 = 这一轮收掉、不说到点（设计稿 §3.1）。
                // 只有真的停在"进行中 + 表停着"才收；启动/继续不动轮。
                if (updated.Status == ItemStatus.InProgress && updated.RunningSince is null)
                {
                    _focus?.CancelForItem(item.Id);
                }
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 右侧「更多」菜单：重命名 / 删除 / 改状态。
    ///
    /// 【为什么实现不在本类里】
    /// 大任务详情页的子任务要用同一套菜单，写在这就得整段复制。
    /// 现在两边共用 ItemActionService，加一个菜单项只改一处。
    /// 传 LoadAsync 进去是因为改完之后要按当前日期重查——
    /// 服务不知道这一页是按天组织的，刷新的方式只能由调用方给。
    /// </summary>
    [RelayCommand]
    private async Task ShowActionsAsync(ItemViewModel item)
    {
        await _actions.ShowMenuAsync(item, LoadAsync, EditItemAsync, ToggleStartPauseAsync, StartFocusAsync, ToggleCompleteAsync);
    }

}
