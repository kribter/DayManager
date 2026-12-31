using DayManager.Api.Models;
using DayManager.Core.Common;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;

namespace DayManager.Api.Modules.Goals;

public sealed partial class GoalTools
{
    private static bool TryParseGoalStatus(string? text, out ProjectStatus status)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "active":
            case "进行中":
                status = ProjectStatus.Active;
                return true;

            case "paused":
            case "archived":
            case "先放下":
            case "搁置":
                status = ProjectStatus.Archived;
                return true;

            case "achieved":
            case "done":
            case "completed":
            case "已达成":
                status = ProjectStatus.Achieved;
                return true;

            default:
                status = ProjectStatus.Active;
                return false;
        }
    }

    /// <summary>query_goals 的 status 过滤：active / paused / achieved / all（all → 返回 true 且 wanted=null）。</summary>
    private static bool TryParseQueryStatus(string text, out ProjectStatus? wanted)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "all":
            case "全部":
                wanted = null;
                return true;

            case "active":
            case "进行中":
                wanted = ProjectStatus.Active;
                return true;

            case "paused":
            case "archived":
            case "先放下":
                wanted = ProjectStatus.Archived;
                return true;

            case "achieved":
            case "done":
            case "已达成":
                wanted = ProjectStatus.Achieved;
                return true;

            default:
                wanted = null;
                return false;
        }
    }

    private static bool Matches(Goal goal, string keyword)
    {
        static bool Has(string? text, string k) =>
            !string.IsNullOrEmpty(text) && text.Contains(k, StringComparison.OrdinalIgnoreCase);

        if (Has(goal.Name, keyword) || Has(goal.Why, keyword))
        {
            return true;
        }

        if (goal.Milestones.Any(m => Has(m.Title, keyword)))
        {
            return true;
        }

        if (goal.Walked.Any(w => Has(w.Title, keyword)))
        {
            return true;
        }

        if (goal.NextStep is { } next && (Has(next.Title, keyword) || Has(next.Notes, keyword)))
        {
            return true;
        }

        return false;
    }

    // ---- 日期 / 时刻：统一走 Core.Common.SpokenDateTime ----

    private static DateOnly? ParseDate(string? text) => SpokenDateTime.ParseDate(text);

    private static TimeSpan? ParseTime(string? text) => SpokenDateTime.ParseTime(text);

    // ---- 结果拼装 ----

    private static ActionOutcome Ok(string op, Guid id, string title, string detail) => new()
    {
        Op = op, Ok = true, Id = id, Title = title, Detail = detail
    };

    /// <summary>
    /// 失败结果：Detail = 给用户看的短句；modelDetail = 给模型的原文（必填，P1-F）。
    /// 模型侧读 ModelDetail ?? Detail，所以每条失败都必须把工具名 / 参数格式 / 重试指引放进 modelDetail，
    /// 不能只写用户话，也不能把内部话留在 Detail 里。
    /// </summary>
    private static ActionOutcome Fail(string op, string userText, string modelDetail)
    {
        if (string.IsNullOrWhiteSpace(userText) || string.IsNullOrWhiteSpace(modelDetail))
        {
            throw new ArgumentException("GoalTools.Fail 必须同时带用户可读短句和模型原文（P1-F）");
        }

        return new ActionOutcome
        {
            Op = op, Ok = false, Detail = userText, ModelDetail = modelDetail
        };
    }

    /// <summary>
    /// 工具名 → 撤销日志里的动作类型。
    /// create_goal → Create（撤销 = 软删）；delete_goal → SoftDelete（撤销 = 清墓碑）；
    /// 其余（update_goal / set_* / schedule / complete）→ Update（写回 before 快照）。
    /// </summary>
    private static ActionType ToActionType(string? op) => op?.Trim().ToLowerInvariant() switch
    {
        "create_goal" => ActionType.Create,
        "delete_goal" => ActionType.SoftDelete,
        _ => ActionType.Update
    };
}
