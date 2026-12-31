namespace DayManager.App.UI;

/// <summary>
/// Windows 自带图标字体（Segoe MDL2 Assets / Segoe Fluent Icons）的字符码。
///
/// 【为什么用这套图标】
/// 它是 Windows 系统自带的图标字体，不额外打包、不占体积、矢量不糊。
/// 界面上的图标统一从这里取字符码，XAML 里用 FontImageSource 引用，
/// 不再用「✓」「▾」这种普通文字凑合（那些要么丑、要么在某些字体里显示成空白）。
/// </summary>
public static class AppIcons
{
    /// <summary>字体名。Win10 是 Segoe MDL2 Assets，Win11 是 Segoe Fluent Icons，都可用。</summary>
    public const string Font = "Segoe MDL2 Assets";

    public const string Check = "\uE73E";         // 勾选 ✓
    public const string ChevronDown = "\uE70D";   // 下三角（展开）
    public const string ChevronRight = "\uE76C";  // 右三角（收起）
    public const string Search = "\uE721";        // 搜索放大镜
    public const string More = "\uE712";          // 更多 ⋯
    public const string Play = "\uE768";          // 播放（启动）
    public const string Pause = "\uE769";         // 暂停
    public const string Star = "\uE734";          // 星标（重要）
    public const string Back = "\uE72B";          // 返回
    public const string Forward = "\uE72A";       // 前进
    public const string Delete = "\uE74D";        // 删除
}
