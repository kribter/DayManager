using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.App.Services;
using DayManager.Data.Repositories;
using DayManager.App.Services.Data;

namespace DayManager.App.ViewModels;

/// <summary>
/// 大任务列表页的大脑。
///
/// 【这一页和日程页的分工】
/// 日程页回答"今天做什么"，这一页回答"那件大事做到哪了"。
/// 两者缺一不可：只看日程页，你会觉得日子是一串零散的条目，
/// 做完三条也不知道那件事到底推进了多少；
/// 而"进展"正是对抗"高估自己 → 完不成 → 挫败"这条链路的关键正反馈。
///
/// 【为什么项目自己没有"完成"按钮】
/// 需求 2.4 定的：大任务只是容器，进度由子任务自动汇总。
/// 两层都能打勾必然矛盾——底下八条只做了三条，上面却能标完成，
/// 那这个勾是假的，而假的正反馈比没有反馈更伤。
/// 项目只有一个出口：归档（它的子任务全都了结之后）。
/// </summary>
public partial class ProjectsViewModel : ObservableObject
{
    private readonly IProjectStore _projects;

    public ProjectsViewModel(IProjectStore projects)
    {
        _projects = projects;

        // 默认展开：收起时只看得见总数，用户会以为"搁下的"没做出来（11-23 00:50 原样发生过）。
        IsArchivedExpanded = true;

        // 和日程页同一个道理：AI 在对话里改了数据，这一页必须立刻跟着变。
        // 不能指望切 Tab 触发 OnAppearing——Shell 不保证。
        WeakReferenceMessenger.Default.Register<ItemsChangedMessage>(
            this,
            (_, _) => _ = LoadCommand.ExecuteAsync(null));

        // 换主题后重读：进度条、日期提示的颜色是在 ViewModel 里算的，不重算就还是旧值。
        WeakReferenceMessenger.Default.Register<ThemeChangedMessage>(
            this,
            (_, _) => _ = LoadCommand.ExecuteAsync(null));
    }

    public ObservableCollection<ProjectCardViewModel> Projects { get; } = new();

    /// <summary>
    /// 「做成过的」——子任务全做完才归档的那些。
    ///
    /// 【为什么归档的也要摆出来】
    /// 归档原先是"从界面上彻底消失"：列表只查进行中，收起来之后就再也找不到了。
    /// 而"我做成过哪些大事"恰恰是这个软件最该给人的正反馈之一——
    /// 它比完成率更能说明问题，因为一件大事的完成跨了好几天、好几屏。
    /// （更别扭的是 AI 那边一直看得见归档项目，只有用户自己看不见。）
    ///
    /// 【为什么分两堆，而不是一堆】
    /// Archived 一个状态值里混着两种情况："做完了收起来"和"不想做了收起来"。
    /// 它们对用户的意义完全相反，混在一起会让"做成过"这件事失真。
    /// 区分不需要新字段——看子任务是不是全做完就够了（ActiveCount 已排除放弃项）。
    /// </summary>
    public ObservableCollection<ProjectCardViewModel> ArchivedDone { get; } = new();

    /// <summary>「搁下的」——还有没做完的就收起来了。</summary>
    public ObservableCollection<ProjectCardViewModel> ArchivedShelved { get; } = new();

    /// <summary>
    /// 归档区要不要展开。
    ///
    /// 【为什么默认展开】
    /// 原来默认收起，理由是"别天天占屏幕"。但收起状态下只看得见一个总数，
    /// 用户根本不知道里头分了"做成过的"和"搁下的"——11-23 00:50 他截了张图问
    /// "看不到搁置的"，就是被这个收起挡住了。
    /// 归档区总共就几条，展开也就两百来像素，不值得为省这点空间把内容藏起来。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArchivedToggleText))]
    public partial bool IsArchivedExpanded { get; set; }

    public bool HasArchived => ArchivedDone.Count + ArchivedShelved.Count > 0;

    public bool HasArchivedDone => ArchivedDone.Count > 0;

    public bool HasArchivedShelved => ArchivedShelved.Count > 0;

    /// <summary>
    /// 归档区的小标题（做成过的 / 搁下的）要不要显示。
    ///
    /// 【为什么只在两类都有时显示】
    /// 只归档了一类时，列表里全是"做成过的"或全是"搁下的"，本身已经说明；
    /// 再挂一个分组小标题只是在说"这一堆是这一堆"。两类都有时才需要靠它区分。
    /// 行本身仍按两堆分别渲染（HasArchivedDone / HasArchivedShelved 不变）。
    /// </summary>
    public bool ShowArchivedGroupLabels => HasArchivedDone && HasArchivedShelved;

    /// <summary>
    /// 「已归档 · 6 个」——只报总数。
    ///
    /// 【为什么不再把分类写进标题】
    /// 标题以前把两类的件数也写在括号里、下面分组又写"做成过的 / 搁下的"，
    /// 同一件事说了两遍。现在标题只报总数；分类交给分组小标题，
    /// 而且只在两类都有时才显示（见 ShowArchivedGroupLabels）。
    /// </summary>
    public string ArchivedHeaderText
    {
        get
        {
            var total = ArchivedDone.Count + ArchivedShelved.Count;
            return total == 0 ? "已归档" : $"已归档 · {total} 个";
        }
    }

    /// <summary>展开/收起按钮上的字。后缀用小写 v，同日程页那条规矩：不用字体里可能缺的字形。</summary>
    public string ArchivedToggleText => IsArchivedExpanded ? "收起 v" : "展开 v";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; } = true;

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var summaries = await _projects.GetActiveWithProgressAsync();

            // 每个项目挂上子任务树，卡片里直接展开容器。
            var withItems = await _projects.GetAllWithItemsAsync();
            var itemsByProject = withItems.ToDictionary(x => x.Project.Id, x => x.Items);

            Projects.Clear();
            foreach (var s in summaries)
            {
                itemsByProject.TryGetValue(s.Id, out var items);
                Projects.Add(new ProjectCardViewModel(s, items));
            }

            // 归档的那批：给"我做成过什么"一个去处。
            var archived = await _projects.GetArchivedWithProgressAsync();

            ArchivedDone.Clear();
            ArchivedShelved.Clear();
            foreach (var s in archived)
            {
                var card = new ProjectCardViewModel(s);

                // 【判"做完了"为什么用 done == active】
                // ActiveCount 已经排除了放弃的子任务（见仓储里那段注释），
                // 所以"全做完"就是两者相等。active == 0 不算做成过——
                // 一条子任务都没拆就归档，那不叫完成，叫还没开始就不要了。
                if (s.ActiveCount > 0 && s.DoneCount == s.ActiveCount)
                {
                    ArchivedDone.Add(card);
                }
                else
                {
                    card.IsShelved = true;
                    ArchivedShelved.Add(card);
                }
            }

            // 【空提示要连归档一起判】
            // 只看进行中，会把"做完了三件大事、全都收起来"的那一天说成"还没有大任务"——
            // 那是最伤人的一句话（同日程页"全做完却说今天还没有安排"那个坑）。
            IsEmpty = Projects.Count == 0
                      && ArchivedDone.Count == 0
                      && ArchivedShelved.Count == 0;

            // 这几个是计算属性，集合变了不会自动通知。
            OnPropertyChanged(nameof(HasArchived));
            OnPropertyChanged(nameof(HasArchivedDone));
            OnPropertyChanged(nameof(HasArchivedShelved));
            OnPropertyChanged(nameof(ShowArchivedGroupLabels));
            OnPropertyChanged(nameof(ArchivedHeaderText));
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 点开一个大任务，看它下面的子任务。
    ///
    /// 【为什么用相对路由，而且不带斜杠】
    /// 详情页在 AppShell 里用 Routing.RegisterRoute 注册成普通页面，
    /// 相对路由会把它**压进当前 Tab 的导航栈**：顶部出现系统返回箭头，
    /// 底部 Tab 还在，点「日程」也能直接走。
    /// 试过把它写成 XAML 里的 ShellContent，那就只能用 /// 导航，
    /// 而 /// 的意思是"替换整个 Shell 内容"——Tab 栏和返回按钮一起没了，
    /// 进去就出不来。这个坑的代价是把自己锁在详情页里。
    /// </summary>
    [RelayCommand]
    private async Task OpenAsync(ProjectCardViewModel card)
    {
        try
        {
            await Shell.Current.GoToAsync($"ProjectDetailPage?projectId={card.Id}");
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>展开 / 收起归档区。</summary>
    [RelayCommand]
    private void ToggleArchived() => IsArchivedExpanded = !IsArchivedExpanded;

    /// <summary>
    /// 把归档的项目放回进行中。
    ///
    /// 【为什么这个按钮必须有】
    /// 归档原先是不可逆的：确认弹窗给了「再想想」，但点下去之后界面上没有任何地方能回来。
    /// 现在归档区看得见了，下一步一定有人想把它放回去接着做——
    /// 没有这个按钮，他能做的只有再新建一个同名项目，然后两套子任务并存，
    /// 进度也分成两个永远到不了 100% 的半截。
    /// </summary>
    [RelayCommand]
    private async Task UnarchiveAsync(ProjectCardViewModel card)
    {
        if (card is null)
        {
            return;
        }

        try
        {
            await _projects.UnarchiveAsync(card.Id);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 真删一个空项目。
    ///
    /// 【为什么归档有、删除也要有】
    /// 归档只是"收起来"，垃圾还会一直堆在那儿——真实库里就有 9 个建了没拆的空壳
    /// （`adsada`、三个同名「数据结构期末复习」），它们会把"做成过的"那 6 个真成就淹掉。
    /// 空项目删了不丢任何东西，而归档只能让它们换一个地方待着。
    ///
    /// 【为什么必须弹确认】
    /// 归档可逆、删除不可逆。这个区别得让用户当场看见，
    /// 而不是点完才发现"原来这个回不来"。
    /// </summary>
    [RelayCommand]
    private async Task DeleteArchivedAsync(ProjectCardViewModel card)
    {
        if (card is null)
        {
            return;
        }

        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        var ok = await page.DisplayAlertAsync(
            "删除",
            $"「{card.Name}」会被真的删掉，不是收起来。它下面没有任务，所以不会丢别的东西。",
            "删除",
            "算了");

        if (!ok)
        {
            return;
        }

        try
        {
            var deleted = await _projects.DeleteIfEmptyAsync(card.Id);

            if (!deleted)
            {
                // 【为什么不静默失败】
                // 界面判空是粗判（只看非容器子任务），库里可能还挂着阶段。
                // 这时候悄悄什么都不做，用户会以为删了，下次刷新它又在那儿——
                // 那比直接说"删不了"更让人怀疑软件坏了。
                await page.DisplayAlertAsync("没能删", "这个大任务下面还有任务或阶段，先清空再来删。", "好");
            }

            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 手动新建一个大任务。
    ///
    /// 【为什么要留这个入口】
    /// AI 不可用时（离线、key 过期、后端没起），至少还能自己开一个容器。
    /// 一个"只有 AI 会用"的功能，在 AI 挂掉的那一刻价值归零。
    /// 这里只问名字——截止日可以以后再补，一上来问两个问题会让人干脆不建。
    /// </summary>
    [RelayCommand]
    private async Task CreateAsync()
    {
        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        var name = await page.DisplayPromptAsync(
            "新建大任务", "这件事叫什么？", "创建", "取消",
            placeholder: "比如：数据结构期末复习");

        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        try
        {
            await _projects.CreateAsync(name.Trim(), null);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>这一页上项目的手动操作：重命名 / 改截止日 / 归档。</summary>
    [RelayCommand]
    private async Task ShowActionsAsync(ProjectCardViewModel card)
    {
        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        var action = await page.DisplayActionSheetAsync(
            card.Name, "取消", null, "重命名", "改目标日期", "归档（不再显示）");

        try
        {
            switch (action)
            {
                case "重命名":
                    var newName = await page.DisplayPromptAsync(
                        "重命名", "改成：", "好", "取消", initialValue: card.Name);

                    if (!string.IsNullOrWhiteSpace(newName))
                    {
                        await _projects.RenameAsync(card.Id, newName.Trim());
                        await LoadAsync();
                    }

                    break;

                case "改目标日期":
                    // 打开页面上那个日历面板（见 IsDatePanelVisible）。
                    // 这里不能用 await 等它选完——面板是常驻的，由另两个命令收尾。
                    ShowDatePicker(card);
                    break;

                case "归档（不再显示）":
                    // 归档是这一页上唯一"让它消失"的操作，多问一句。
                    // 措辞里写明"不再显示"而不是"删除"，因为它确实没删——
                    // 说成删除，用户会以为底下的任务也没了。
                    var ok = await page.DisplayAlertAsync(
                        "归档", $"「{card.Name}」不再显示在这个列表里。底下的任务都还在。", "归档", "再想想");

                    if (ok)
                    {
                        await _projects.ArchiveAsync(card.Id);
                        await LoadAsync();
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }
}
