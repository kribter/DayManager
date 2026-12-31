using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Enums;
using DayManager.App.Modules.Goals;
using DayManager.Core.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

public partial class MainViewModel
{
    /// <summary>
    /// 把「每天」的记录补到今天。
    ///
    /// 【为什么放在取清单之前，而不是做成一个后台任务】
    /// 少一个后台任务，就少一类"它没跑起来"的故障——
    /// 这个判断在 Item.SkippedAt 的注释里已经立过一次（跳过靠查询判断，不靠改状态）。
    /// 这里是同一个理由：谁要读清单，谁负责先补齐，顺序天然正确。
    ///
    /// 【失败为什么不弹窗】
    /// 补不出来只影响"今天看不到那条每天的事"，而今天的清单本来就在库里。
    /// 为它弹一个错误框，是把小问题放大成"软件坏了"。
    /// 不记 _dailyEnsuredFor，下次加载再试一次就够了。
    /// </summary>
    private async Task EnsureDailyInstancesAsync()
    {
        var today = _clock.Today;

        if (_dailyEnsuredFor == today)
        {
            return;
        }

        try
        {
            await _itemRepository.EnsureDailyInstancesAsync(today);
            _dailyEnsuredFor = today;
        }
        catch
        {
            // 见上面的说明：静默，下次重试。
        }
    }

    // ================= 命令 =================

    /// <summary>
    /// [RelayCommand] 会自动生成一个叫 LoadCommand 的属性（去掉方法名结尾的 Async）。
    /// XAML 里就写 Command="{Binding LoadCommand}"。
    /// 手写这个命令本来需要定义 ICommand 字段、写 CanExecute、还要处理同步异步，二三十行起步。
    /// </summary>
    [RelayCommand]
    private async Task LoadAsync()
    {
        //
        // 【忙的时候为什么不排队，而是记一下"待会儿再来一遍"】
        // 直接 return 会丢掉这次请求：用户连点了两下翻页，
        // 第二次很可能是在第一次加载还没结束时发生的，
        // 被丢掉之后界面显示的就是上一个日期的内容——日期变了、清单没变，
        // 用户会以为数据错了。
        // 记一个标记，等手头这轮跑完再补一次，最后一次的结果总能落到界面上。
        //
        if (IsBusy)
        {
            _reloadPending = true;
            return;
        }

        IsBusy = true;
        try
        {
            do
            {
                _reloadPending = false;
                await LoadForSelectedDayAsync();
            }
            while (_reloadPending);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>按当前选中的那一天读数据。</summary>
    private async Task LoadForSelectedDayAsync()
    {
        try
        {
            // 先补「每天」的实例，再读清单。
            // 顺序反了的话，跨天的第一次加载仍然看不到今天那条每天的事——
            // 要等下一次刷新才出现，用户会以为它又丢了。
            await EnsureDailyInstancesAsync();

            // 【为什么进行中的排最前】进行中的是"现在正在做"的那一件，
            // 最该待在眼睛落下的地方；埋在一堆待办里，扫一眼会以为没在做了。
            var items = (await _itemRepository.GetDayListAsync(SelectedDay))
                .OrderByDescending(i => i.Status == ItemStatus.InProgress)
                .ToList();

            TodayItems.Clear();
            DoneItems.Clear();
            foreach (var item in items)
            {
                // 做完的分到底部那一段，主清单只留还没了结的。
                // 按 Status 判而不是按 IsDone：两者现在一致，但 Status 是数据本身，
                // 少一层"VM 属性有没有同步"的依赖。
                //
                // 带上 SelectedDay：「逾期 N 天」以正在看的那天为基准，
                // 翻回 11-20 看那天到期的任务，不该写「逾期 5 天」。
                var vm = new ItemViewModel(item, listDay: SelectedDay);

                if (item.Status == ItemStatus.Done)
                {
                    DoneItems.Add(vm);
                }
                else
                {
                    TodayItems.Add(vm);
                }
            }

            // 今天跳过的（只对"今天"有意义：昨天跳过的那堆不算今天的事了）
            var skipped = SelectedDay == _clock.Today
                ? await _itemRepository.GetSkippedOnAsync(SelectedDay)
                : new List<Core.Entities.Item>();

            SkippedItems.Clear();
            foreach (var item in skipped)
            {
                SkippedItems.Add(new ItemViewModel(item, listDay: SelectedDay, isSkippedToday: true));
            }

            // 常驻带锚定「真实今天」，不跟 SelectedDay 走：它表达的是
            // 「从现在到截止日这一整段」，跟用户翻到哪一天无关。
            // 翻页时 ShowFloatingBand 会因为 IsViewingToday 变假而收起这一带。
            var today = _clock.Today;
            var floating = await _itemRepository.GetFloatingDeadlinesAsync(today, _clock.StartHour);

            FloatingItems.Clear();
            foreach (var item in floating)
            {
                FloatingItems.Add(new ItemViewModel(item, isFloating: true));
            }

            // 「以后」栏的大任务分组：活动大任务 + 还没排日期的叶子。
            var projectLeaves = await _projects.GetAllWithItemsAsync();
            ProjectGroups.Clear();
            foreach (var (project, projItems) in projectLeaves)
            {
                if (project.Status != ProjectStatus.Active)
                {
                    continue;
                }

                // 容器保留（进度由叶子算），叶子只留未了结的；整棵树交给分组去组装。
                var activeItems = projItems
                    .Where(i => ItemAxes.IsContainer(i)
                                || i.Status is not (ItemStatus.Done or ItemStatus.Abandoned))
                    .ToList();

                if (activeItems.Count > 0)
                {
                    ProjectGroups.Add(new ProjectGroupViewModel(project.Name, activeItems));
                }
            }

            // 到点没动：过了开始时间还挂着的事（只对"今天"有意义）。
            UpdateMissedStart(items);

            UpdateSummary();
            await RefreshWeekAsync();
            // FloatingItems / DoneItems 都是 ObservableCollection，
            // CollectionChanged 不会自动通知下面这几个计算属性，改完内容得手动喊一声：
            // 不喊的后果分别是——翻回今天常驻带不出现、底部"做完的事"不出现、
            // 以及"今天还没有安排"在该出现/该消失的时候没有动。
            OnPropertyChanged(nameof(ShowFloatingBand));
            OnPropertyChanged(nameof(ShowDoneSection));
            OnPropertyChanged(nameof(ShowSkippedSection));
            OnPropertyChanged(nameof(SkippedSectionTitle));
            OnPropertyChanged(nameof(ShowEmptyHint));
            OnPropertyChanged(nameof(ShowCollapsedTodaySummary));
            OnPropertyChanged(nameof(CollapsedTodaySummary));

            // 月历视图：清单数据这一轮改完之后跟着刷月历。
            // 放在末尾是为了让月历看到写后的数据（例如目标的「下一段」刚被清掉）；
            // 月历自己的异常在 LoadCalendarAsync 里单独兜住，不影响清单。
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
}
