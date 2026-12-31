using CommunityToolkit.Mvvm.ComponentModel;

namespace DayManager.App.Modules.Settings;

/// <summary>
/// 一排 chip 里的一个选项（文字 + 值 + 是否选中）。
///
/// 【为什么需要这个小类型，而不是继续在 XAML 里手写一排 Button + DataTrigger】
/// 设置页有个新需求：选项是**动态生成**的——晚间总结能选到几点，取决于日界
/// （日界 0 点只能到 23:59，4 点能到 03:59）。手写按钮写不全，
/// 而每个值配一个 `IsXxx` 属性（再加一个 DataTrigger）在七个日界档位下会变成
/// 二十多个属性。用一个"文字 + 值 + 选中"的小对象，XAML 只写一份模板。
///
/// 【为什么 IsPicked 要通知】切换档位时只改这一个标记，但不通知的话
/// 界面不会重画高亮，用户会以为"点了没生效"。
/// </summary>
public partial class ChipChoice : ObservableObject
{
    public ChipChoice(string text, string value)
    {
        Text = text;
        Value = value;
    }

    /// <summary>按钮上写的字（"0 点" / "23:59"）。</summary>
    public string Text { get; }

    /// <summary>命令参数（和 Text 分开：显示要人话，传值要能解析）。</summary>
    public string Value { get; }

    /// <summary>是不是当前选中的那个（界面据此上色）。</summary>
    [ObservableProperty]
    public partial bool IsPicked { get; set; }
}
