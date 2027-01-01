
using DayManager.App.Modules.Time;
using DayManager.App.UI;

namespace DayManager.App.Modules.Memory;

/// <summary>
/// 「我」页：做成的（成就）+ 我是什么样（画像 / 变化）+ 记忆 + 我设过的规矩。
///
/// 【为什么现在有自己的 ViewModel】以前复用 TimeViewModel，理由是"加载逻辑已经在那儿了"。
/// 结果是两个页面互相拖：时间页的类里躺着这一页的查询，「我」页反过来依赖时间页的字段。
/// 2026-12-04 把页面彻底分开之后，跟着拆了 `MeViewModel`——纯搬家，行为不变。
/// </summary>
public partial class MePage : ContentPage
{
    public MePage(MeViewModel viewModel)
    {
        InitializeComponent();

        BindingContext = viewModel;

        // 和其余五页一样：Shell 固定侧边栏会让页面按整窗宽排版，右侧被切掉。
        UI.ShellPageFrame.Fit(this);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        // 回到这一页时重读：成就可能是对话里刚记的，记忆可能是昨晚刚蒸馏的。
        if (BindingContext is MeViewModel vm)
        {
            await vm.LoadMePageCommand.ExecuteAsync(null);
        }
    }
    private void ShowTime(object? sender, EventArgs e) => AppShell.OpenTime();
}
