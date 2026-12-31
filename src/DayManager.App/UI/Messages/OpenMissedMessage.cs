using DayManager.App.Modules.Schedule;

namespace DayManager.App.UI.Messages;

/// <summary>
/// 「到点没动」的通知被点了「去处理」：请日程页把处理列表打开。
///
/// 【为什么用消息，而不是让通知服务直接打开界面】
/// 通知服务在后台线程、只认 Shell 和仓储，不认识 MainViewModel 的内部状态
/// （处理列表是它的属性）。发一条消息，让"正在显示清单的人"自己开列表——
/// 和 ItemsChangedMessage 一样：写的人不关心谁在听。
/// </summary>
public sealed record OpenMissedMessage;
