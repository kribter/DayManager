using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.App.Services;
using DayManager.Core.Ai;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Intervention;
using DayManager.Core.Planning;
using DayManager.Core.Profile;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// TimeViewModel 的一部分（环图分段（工作 / 娱乐 / 其他的拆法））。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class TimeViewModel
{
    /// <summary>
    /// 把应用按分类汇总成环图分段。
    /// 工作 = 任务计时 + 标记为工作的应用；娱乐 = 娱乐应用；其余算"其他"。
    /// </summary>
    private static IReadOnlyList<DonutSegment> BuildDonutSegments(
        UsageRange range, IReadOnlyDictionary<string, AppKind> rules)
    {
        var workApps = 0;
        var entertainmentApps = 0;
        foreach (var app in range.Apps)
        {
            switch (ResolveKind(app, rules))
            {
                case AppKind.Work:
                    workApps += app.Seconds;
                    break;
                case AppKind.Entertainment:
                    entertainmentApps += app.Seconds;
                    break;
            }
        }

        // 三段严格拆 AccountedSeconds（"有记录的总时间"），加起来正好等于总计。
        //
        // 【工作为什么要取 max(任务计时, 工作应用时长)】
        // 以前只算任务计时（按下"开始"到"停"），于是出现一种很刺眼的结果：
        // 明明四个工作应用挂了 80 分钟，"工作"那段却只有不到 1 分钟，
        // 剩下 80 分钟全掉进"其他"——用户看到的是一大块说不清来历的灰。
        // 但也不能直接相加：边开着编辑器边计时，同一分钟会被算两遍。
        // 两段取大的那个，既不重复计，也不会把干活的时间藏进"其他"。
        var work = Math.Max(range.WorkSeconds, workApps);
        var entertainment = Math.Max(range.EntertainmentSeconds, entertainmentApps);

        // 【2026-12-05：两套口径取 max 之后可能超过总计】
        // work 和 entertainment 各来自"任务计时 / 应用标记"两套口径，各自取 max 之后
        // 两者之和有可能大于 AccountedSeconds（重叠部分被两边各算了一次），
        // 于是 other 被截成 0，三段加起来不再等于总计——图上看就是"怎么多出来一块"。
        // 这里让娱乐段不超过"扣掉工作之后剩下的"，保证 work + entertainment <= 总计。
        entertainment = Math.Min(entertainment, Math.Max(0, range.AccountedSeconds - work));

        var other = Math.Max(0, range.AccountedSeconds - work - entertainment);

        var list = new List<DonutSegment>();
        if (work > 0)
        {
            list.Add(new DonutSegment(Color.FromArgb("#3F6FB5"), work, "工作", FormatDuration(work)));
        }

        if (entertainment > 0)
        {
            list.Add(new DonutSegment(Color.FromArgb("#E3A857"), entertainment, "娱乐", FormatDuration(entertainment)));
        }

        if (other > 0)
        {
            list.Add(new DonutSegment(Color.FromArgb("#C9D2DC"), other, "其他", FormatDuration(other)));
        }

        return list;
    }
}
