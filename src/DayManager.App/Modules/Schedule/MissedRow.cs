using DayManager.Core.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 「到点没动」处理列表里的一行。
///
/// 【为什么是 record 而不是 ObservableObject】
/// 这一行只读：点任何一个选项都会把整行从列表里拿掉、真去改数据了。
/// 没有"勾选状态"要在原地变，不需要通知机制。
/// </summary>
/// <param name="Id">那条记录的 id。</param>
/// <param name="Title">标题。</param>
/// <param name="Meta">开始时间 · 预计 · 被推次数（· 第一步）——由 Core 的 MissedStart.Describe 拼。</param>
public sealed record MissedRow(Guid Id, string Title, string Meta);
