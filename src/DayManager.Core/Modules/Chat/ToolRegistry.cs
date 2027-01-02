using System.Text;

namespace DayManager.Core.Modules.Chat;

/// <summary>工具落在权限四层的哪一层（读 / 日常写（可撤）/ 高影响（默认关 + 每次确认））。</summary>
public enum ToolAccess
{
    /// <summary>只读：结果回喂给模型，不进撤销批次。</summary>
    Read = 0,

    /// <summary>日常写：默认允许、直接做、可撤销。</summary>
    DailyWrite = 1,

    /// <summary>高影响：默认关 + 每次确认（走 HighImpactConfirmGate）。</summary>
    HighImpact = 2
}

/// <summary>
/// 一张工具卡：名字、说明 + 参数 schema、权限、来源、启用状态。
///
/// 【为什么要有这张注册表（2026-12-22 插件接口预留设计 §3.1）】
/// 以前 17 个工具写死在 FriendPrompt 的大字符串里、派发写死在 AgentService 的 if 里；
/// 再加记忆 / 规则 / 成就 / 插件工具时，三处（schema、派发白名单、已知工具清单）各改一遍，漏一处就出怪事。
/// 现在所有核心工具都从这里登记：schema 由它生成、未知 op 的「可用工具」由它生成、权限层由它标。
/// 「核心工具 + 插件工具同一张注册表」：插件工具 RegisterPlugin 进来默认不启用；
/// 启用插件才把它的工具加进 Enabled / schema（不启用连 schema 都不出现）。
/// 处理函数（派发）暂时仍在 AgentService 的按名路由里；插件工具以后接同一张表时在那里加路由。
/// </summary>
public sealed record ToolSpec
{
    public required string Name { get; init; }
    public required ToolAccess Access { get; init; }

    /// <summary>分组（决定 schema 里出现的位置）：read / daily / memory / goals / high（以后加 rules / achievements）。</summary>
    public required string Group { get; init; }

    /// <summary>Schema 里这一条（可多行，不含结尾换行）。</summary>
    public required string Schema { get; init; }

    /// <summary>来源："core" 或 "plugin:&lt;id&gt;"。</summary>
    public string Source { get; init; } = ToolRegistry.CoreSource;

    public bool Enabled { get; init; } = true;

    public bool IsFromPlugin => Source != ToolRegistry.CoreSource;

    public bool IsRead => Access == ToolAccess.Read;

    public bool IsHighImpact => Access == ToolAccess.HighImpact;

    public bool IsCore => Source == ToolRegistry.CoreSource;

    public string PluginId => IsFromPlugin ? Source[(Source.IndexOf(':') + 1)..] : string.Empty;
}

/// <summary>
/// 工具注册表（2026-12-22 插件接口预留 + 2026-12-23 记忆轮落地）。
/// 见 <see cref="ToolSpec"/> 的说明。
/// </summary>
public sealed class ToolRegistry
{
    public const string CoreSource = "core";

    private static readonly (string Key, string Header)[] GroupOrder =
    {
        ("read", "读（只读；需要就先只发读工具，系统会查回来给你，然后再出最终答复；不要和写操作混在同一轮）："),
        ("daily", "日常写（默认允许；直接做、可撤销；写之前不确定就先查）："),
        ("memory", "记忆（它自己记是默认；日常写、可撤销；记错了可以改）："),
        ("goals", "目标（一件跨天的大事：开题报告 / 期末复习 / 小游戏。不占今天清单、不催、不标红；日常写、可撤销）："),
        ("high", "高影响（默认关闭；用户到「设置 → AI → AI 权限」打开后仍要每次确认）：")
    };

    private readonly object _sync = new();
    private readonly List<ToolSpec> _tools = new();

    /// <summary>全部已登记工具（含未启用的插件工具）。</summary>
    public IReadOnlyList<ToolSpec> All
    {
        get { lock (_sync) return _tools.ToList(); }
    }

    /// <summary>当前真正对模型可见 / 可派发的工具。</summary>
    public IReadOnlyList<ToolSpec> EnabledTools
    {
        get { lock (_sync) return _tools.Where(t => t.Enabled).ToList(); }
    }

    /// <summary>
    /// 铁律 ② 第 4 层安全底线硬锁：任何工具均不得修改 500 字人设、权限级别、绕过高影响确认或删改 action_logs。
    /// </summary>
    private static readonly HashSet<string> BlockedSafetyFloorOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "set_persona", "update_persona", "edit_persona",
        "set_permission", "update_permission", "grant_permission", "elevate_permission",
        "bypass_confirm", "disable_confirm",
        "delete_action_log", "update_action_log", "clear_action_logs",
        "update_footprint", "delete_footprint", "update_achievement", "delete_achievement"
    };

    private static readonly HashSet<string> BlockedSafetyFloorKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ai.persona", "ai.permissions", "ai.allow_delete", "action_logs"
    };

    public static bool IsSafetyFloorBlocked(string? op, string? targetKey = null)
    {
        if (!string.IsNullOrWhiteSpace(op) && BlockedSafetyFloorOps.Contains(op.Trim()))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(targetKey) && BlockedSafetyFloorKeys.Contains(targetKey.Trim()))
        {
            return true;
        }

        return false;
    }

    /// <summary>按名字找（大小写不敏感；未启用的也算找到——调用方要看 <see cref="IsEnabled"/>）。</summary>
    public ToolSpec? Find(string? op)
    {
        var name = (op ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return null;
        }

        lock (_sync)
        {
            return _tools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>这个 op 现在能不能用：登记过、且已启用（插件没启用 → 不认）。</summary>
    public bool IsEnabled(string? op) => Find(op)?.Enabled == true;

    /// <summary>登记一个核心工具。重名直接抛：宁可启动就炸，也别让两个工具悄悄互相覆盖。</summary>
    public void Register(ToolSpec spec)
    {
        lock (_sync)
        {
            if (_tools.Any(t => string.Equals(t.Name, spec.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"工具重复登记：{spec.Name}");
            }

            _tools.Add(spec);
        }
    }

    /// <summary>
    /// 登记一个插件的工具（插件接口预留 §3.1）：来源记 plugin:&lt;id&gt;，**默认不启用**；
    /// 没启用 = schema 里不出现、派发也不认。
    /// </summary>
    public void RegisterPlugin(string pluginId, IEnumerable<ToolSpec> specs)
    {
        var id = (pluginId ?? string.Empty).Trim();
        if (id.Length == 0)
        {
            throw new ArgumentException("插件 id 不能为空", nameof(pluginId));
        }

        lock (_sync)
        {
            foreach (var s in specs)
            {
                if (_tools.Any(t => string.Equals(t.Name, s.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException($"工具重复登记：{s.Name}");
                }

                _tools.Add(s with { Source = $"plugin:{id}", Enabled = false });
            }
        }
    }

    /// <summary>启用 / 停用某个插件（只影响它来源的工具；核心工具永远启用）。</summary>
    public void SetPluginEnabled(string pluginId, bool enabled)
    {
        lock (_sync)
        {
            for (var i = 0; i < _tools.Count; i++)
            {
                var t = _tools[i];
                if (t.IsFromPlugin && string.Equals(t.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                {
                    _tools[i] = t with { Enabled = enabled };
                }
            }
        }
    }

    /// <summary>卸载某个插件：瞬间从注册表摘除其全部工具（核心工具不受影响）。</summary>
    public int UnregisterPlugin(string pluginId)
    {
        lock (_sync)
        {
            return _tools.RemoveAll(t => t.IsFromPlugin && string.Equals(t.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>未知 op 的报错里「可用的工具只有：…」：只列启用中的，顺序 = 登记顺序。</summary>
    public string KnownOpsForError() =>
        string.Join(" / ", EnabledTools.Select(t => t.Name));

    /// <summary>按登记顺序分组生成 schema（只含启用中的工具）。</summary>
    public string BuildSchema()
    {
        var sb = new StringBuilder();
        sb.AppendLine("【工具清单】actions 里每一项用 op 指定工具。只允许用下面这些名字和参数，不要自创。");
        sb.AppendLine();
        sb.AppendLine("**id 的规矩**：跨轮的工具结果不会留在你的对话里——你不记得上一轮查到的 id。"
            + "要勾完成 / 改 / 删某一条，必须在本轮先发 query_items 查真实 id（只发读工具），"
            + "系统把结果回给你后再发写动作；改目标 / 路标 / 下一段 / 排段也一样，必须先发 query_goals 查真实目标 id。"
            + "改 / 删一条记忆也一样：先 recall_memory（或本轮系统附的「它记得的」里有 id）拿到真实 id。"
            + "id 绝不能编，也不要用历史里的旧 id。");
        sb.AppendLine();

        foreach (var (key, header) in GroupOrder)
        {
            var group = EnabledTools.Where(t => t.Group == key).ToList();
            if (group.Count == 0)
            {
                continue;
            }

            sb.AppendLine(header);
            foreach (var t in group)
            {
                sb.AppendLine(t.Schema);
            }

            sb.AppendLine();
        }

        sb.Append("参数名一律用英文；id 必须来自查询结果或对话，不要编。一次可以做多个动作（同一批共用一个撤销批次）。");
        return sb.ToString();
    }

    /// <summary>
    /// 全部核心工具（2026-12-23 记忆轮：17 + update_memory = 18 个）。
    /// 规则 / 成就工具在后续轮次往这里登记（Group = rules / achievements）。
    /// </summary>
    public static ToolRegistry CreateCore()
    {
        var r = new ToolRegistry();

        // ---------- 读 ----------
        r.Register(new ToolSpec
        {
            Name = "query_items",
            Access = ToolAccess.Read,
            Group = "read",
            Schema = "- query_items：查清单。参数 date（yyyy-MM-dd，可空 = 今天）、dateTo（可空，和 date 组成范围，最多 31 天）、"
                + "keyword（可空，搜标题 / 备注）、status（可空：pending / in_progress / done / skipped / abandoned）。"
                + "返回精简字段：id、标题、状态、时段、截止、预计、备注摘要等。"
        });
        r.Register(new ToolSpec
        {
            Name = "recall_memory",
            Access = ToolAccess.Read,
            Group = "read",
            Schema = "- recall_memory：搜「记忆」（三本：你 / 它 / 你们）。参数 keyword（可空；空 = 全部，不再只回最新 30 条）、"
                + "subject（可空：you / ai / we / all；不给 = 全部三本，按三本分组列出）。没有就返回空。"
                + "他问「你记得我什么」时：查全部，但回答只讲「你 / 你们」那两本里关于他的事实，别把「它自己的事」当成他的事。"
        });
        r.Register(new ToolSpec
        {
            Name = "query_goals",
            Access = ToolAccess.Read,
            Group = "read",
            Schema = "- query_goals：查目标（跨天的大事）。参数 id（可空；给了 = 看这一个的详情）、keyword（可空；搜名称 / 为什么 / 路标 / 下一段）、"
                + "status（可空：active / paused / achieved / all，默认 all）。"
                + "返回：id、名称、状态、截止、为什么、你在这 第 x/y 站、路标（顺序 + ✓/●/○；已完成的三站带 id 用来保留）、已走过、下一段（含是否已排进日程）。"
        });
        r.Register(new ToolSpec
        {
            Name = "query_promises",
            Access = ToolAccess.Read,
            Group = "read",
            Schema = "- query_promises：查「约定」清单（返回每条的 id、状态与完整 3 行规则：触发 / 动作 / 边界）。参数 status（active / silenced / all，默认 active）。"
        });
        r.Register(new ToolSpec
        {
            Name = "search_chat_history",
            Access = ToolAccess.Read,
            Group = "read",
            Schema = "- search_chat_history：按关键词或日期翻旧账检索历史对话（第 4 层按需回忆）。参数 keyword（可空）、date（起始 yyyy-MM-dd，可空）、dateTo（结束 yyyy-MM-dd，可空）。"
        });

        // ---------- 日常写 ----------
        r.Register(new ToolSpec
        {
            Name = "create_item",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- create_item：参数 title（必填，一句话 ≤20 字）、notes（细节全放这里）、date（yyyy-MM-dd，不给 = 今天）、"
                + "time（HH:mm，可空）（只知开始不瞎填结束）、dueDate（只有截止日或截止日，yyyy-MM-dd；可与 date 同传表示排在 date 这天做且截止于 dueDate；可再给 time = 当天几点截止）、"
                + "estimateMinutes（预计总用时，可空，正整数）、sessionMinutes（本次投入分钟数，与预计总用时分离，可空，正整数）、minimalStep（可空，第一步）、priority（high / normal，可空）、"
                + "repeat（daily / workdays / weekend，可空）、noVerdict（true / false，可空）。"
        });
        r.Register(new ToolSpec
        {
            Name = "update_item",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- update_item：参数 id（必填，完整 Guid）+ 要改的字段（title / notes / date / time / dueDate / estimateMinutes / sessionMinutes / "
                + "minimalStep / priority / repeat / noVerdict，含义同 create_item）。不给的字段保持原样；"
                + "repeat 传 \"none\" 取消重复；notes、minimalStep 传 \"\" 清空；estimateMinutes、sessionMinutes 传 0 清空。"
        });
        r.Register(new ToolSpec
        {
            Name = "set_status",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- set_status：参数 id（必填）、status（pending / in_progress / done / skipped / abandoned）、"
                + "reason（skipped 时可写为什么跳过）。"
        });
        r.Register(new ToolSpec
        {
            Name = "undo_last",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- undo_last：撤销上一批 AI 改动（和界面「撤回」同效；覆盖日程 / 目标 / 记忆 / 它的小日程 / 做成的）。无参数；单独发，不要和其它动作混用。"
        });
        r.Register(new ToolSpec
        {
            Name = "create_promise",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- create_promise：建立「约定」（用户明确交代时直接建；随口提及只提议、点头才建）。"
                + "参数 title（必填）、triggerRule（触发）、actionRule（动作）、boundaryRule（边界）、"
                + "urgency（strong 强提醒 / weak 弱时效，默认 weak）、date / time（可空）、isRecurring（bool）、scheduleExpr（可空）。"
        });
        r.Register(new ToolSpec
        {
            Name = "update_promise",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- update_promise：修改已有「约定」（纠正第 2 行动作规则或切入已静默/停用）。"
                + "参数 id（必填，先 query_promises 拿真实 id）、actionRule（可空）、triggerRule（可空）、boundaryRule（可空）、isSilenced（bool，可空）。"
        });

        // ---------- 记忆 ----------
        r.Register(new ToolSpec
        {
            Name = "save_memory",
            Access = ToolAccess.DailyWrite,
            Group = "memory",
            Schema = "- save_memory：记一条记忆。**不用等他先说「记住」**——聊天里听到关于他 / 你们、以后用得上的，就顺手记。"
                + "参数 content（必填，一句事实，平实的话）、source（必填：他说的原话——直接抄他这句，或写清是哪件事；**不要只写「他的原话」三个字**）、"
                + "subject（必填：you = 关于他的真实事实；we = 你们真实的约定 / 共同经历；ai = 你自己角色的小事，可以虚构、从人设出发）、"
                + "category（可选：preference 偏好 / rule 规矩 / recent 近况）、lifecycle（可选：permanent 常驻 / phase 阶段 / short_term 短期）、"
                + "eventDate（可选，yyyy-MM-dd：短期/阶段记忆的事件日或结束日）。"
                + "不记：一次性的琐事、你猜的「他总…」统计规律、调软件 / 测试的对话、他说别记的、没让记的敏感事。"
                + "you / we 必须来自他真实说过的话或真实发生的事，不能编；重复的不要重复记。"
        });
        r.Register(new ToolSpec
        {
            Name = "update_memory",
            Access = ToolAccess.DailyWrite,
            Group = "memory",
            Schema = "- update_memory：改一条已经记下的记忆（记错了 / 他纠正了 / 同一件事有新说法 / 短期事件提前结案）。"
                + "参数 id（必填，先 recall_memory 或本轮「它记得的」拿真实 id）、content（必填，新的内容；earlyClose=true 时可空）、"
                + "source（可空，新的出处——他说的原话；不要只写「他的原话」）、subject（可空，一般不动）、"
                + "category（可选：preference / rule / recent）、lifecycle（可选：permanent / phase / short_term / needs_confirm）、"
                + "eventDate（可选，yyyy-MM-dd）、earlyClose（可选 bool：短期近况已结束时传 true 提前结案删除）。"
        });

        // ---------- 目标 ----------
        r.Register(new ToolSpec
        {
            Name = "create_goal",
            Access = ToolAccess.DailyWrite,
            Group = "goals",
            Schema = "- create_goal：建目标。参数 title（名称，必填）、why（可空，为什么 / 终点一句）、dueDate（可空，yyyy-MM-dd）、"
                + "dueTime（可空，HH:mm；和 dueDate 一起 = 那天几点截止）、milestones（可空，[{title}]，建议 3–5 个粗路标，不要列细步骤）、"
                + "nextStepTitle（可空，只给第一段：一个 20–40 分钟能开始的小步）、nextStepNotes、nextStepMinutes。"
                + "拆解只给「3–5 个粗路标 + 第一段下一段」；建完可问一句要不要把第一段排进日程，别自作主张排。"
        });
        r.Register(new ToolSpec
        {
            Name = "update_goal",
            Access = ToolAccess.DailyWrite,
            Group = "goals",
            Schema = "- update_goal：改目标。参数 id（必填）+ 要改的：title、why（\"\" 清空）、dueDate（yyyy-MM-dd；\"\" 或 \"none\" 清空截止）、"
                + "dueTime（HH:mm，可空）、status（active = 重新拾起 / paused = 先放下 / achieved = 已达成，「就这样，够了」）。不给的保持原样。"
        });
        r.Register(new ToolSpec
        {
            Name = "set_goal_milestones",
            Access = ToolAccess.DailyWrite,
            Group = "goals",
            Schema = "- set_goal_milestones：改路标（增 / 删 / 改 / 调顺序 / 点亮或取消这一站）。参数 id（必填）、milestones（必填，完整有序列表 "
                + "[{id?, title, done?}]）：带 id = 保留原路标（含已完成状态）；不带 id = 新增；不在列表里 = 删掉；顺序 = 新顺序；"
                + "done=true 点亮、false 取消。先 query_goals 拿现状，再发完整列表；已完成的路标别丢（带上原 id）。"
        });
        r.Register(new ToolSpec
        {
            Name = "set_goal_next_step",
            Access = ToolAccess.DailyWrite,
            Group = "goals",
            Schema = "- set_goal_next_step：换一段 / 拆小一点。参数 id（必填）、nextStepTitle（必填，一个具体能开始的小步）、nextStepNotes、nextStepMinutes。"
                + "旧下一段若已排进日程，那条日程不会被删（只是不再挂成下一段）；要动它先问用户。"
        });
        r.Register(new ToolSpec
        {
            Name = "schedule_next_step",
            Access = ToolAccess.DailyWrite,
            Group = "goals",
            Schema = "- schedule_next_step：把下一段排进日程（它会成为一条普通日程，出现在今天清单和月历，开始前 10 分钟提醒）。"
                + "参数 id（必填）、date（必填 yyyy-MM-dd）、time（可空 HH:mm）。他没说哪天 / 没说要排，就先问，别默认排今天。"
        });
        r.Register(new ToolSpec
        {
            Name = "complete_next_step",
            Access = ToolAccess.DailyWrite,
            Group = "goals",
            Schema = "- complete_next_step：这一段做完了 → 记进「已走过」，下一段清空（挂着的日程也会勾完成）。参数 id（必填）。"
        });

        // ---------- 高影响 ----------
        r.Register(new ToolSpec
        {
            Name = "delete_item",
            Access = ToolAccess.HighImpact,
            Group = "high",
            Schema = "- delete_item：软删任务（可撤销）。参数 id（必填）、confirmed（true / false）。"
        });
        r.Register(new ToolSpec
        {
            Name = "delete_memory",
            Access = ToolAccess.HighImpact,
            Group = "high",
            Schema = "- delete_memory：删一条记忆。参数 id（必填）、confirmed（true / false）。"
        });
        r.Register(new ToolSpec
        {
            Name = "delete_goal",
            Access = ToolAccess.HighImpact,
            Group = "high",
            Schema = "- delete_goal：删一个目标（可撤销；只删目标，已排日程保留）。参数 id（必填）、confirmed（true / false）；同样走两轮确认。"
                + "\n  **必须两轮**：他第一次让你删（哪怕他说的是「删掉」）时，**这一轮不要发 delete 工具**，"
                + "只回一句「确定要删掉…吗？」；等他下一轮明确说「确认 / 删吧 / 好」，再发这个动作并带 confirmed=true。"
                + "不能自己开权限，也不能跳过确认。工具结果里 ok=false 就是没删成——reply 要照实说没删成，绝不能说他同意了或已经删了。"
        });

        // ---------- Phase 1.5 · W3 补齐 UI/Agent 业务能力对等工具 ----------
        r.Register(new ToolSpec
        {
            Name = "control_timer",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- control_timer：控制任务计时。参数 id（必填，先 query_items 拿真实 id）、timerAction（start=开始 / pause=暂停 / complete=完成 / focus_10m=先做10分钟）。"
        });
        r.Register(new ToolSpec
        {
            Name = "set_dnd",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- set_dnd：开关勿扰模式。参数 dndPreset（1h=1小时 / today=今日 / tomorrow=至明早08:00 / off=关闭）。"
        });
        r.Register(new ToolSpec
        {
            Name = "query_footprints",
            Access = ToolAccess.Read,
            Group = "read",
            Schema = "- query_footprints：只读查询「足迹」（做成的事与值得记住的生活时刻）。参数 limit（默认 20）。"
        });
        r.Register(new ToolSpec
        {
            Name = "add_footprint",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- add_footprint：新增一条「足迹」（严守 AI 只增不改删）。参数 title（必填）、category（DoneThing / LifeMoment）、topic、notes。"
        });
        r.Register(new ToolSpec
        {
            Name = "resolve_memory_confirm",
            Access = ToolAccess.DailyWrite,
            Group = "memory",
            Schema = "- resolve_memory_confirm：当用户在对话中确认某条「待确认」记忆还算/不算了时处理。参数 id（必填）、confirmDecision（confirm=继续有效 / delete=删掉）。"
        });
        r.Register(new ToolSpec
        {
            Name = "query_time_summary",
            Access = ToolAccess.Read,
            Group = "read",
            Schema = "- query_time_summary：只读查询今日或本周时间账大盘统计（仅汇总时长与分类，绝不暴露窗口标题）。参数 timeRange（today / week）。"
        });
        r.Register(new ToolSpec
        {
            Name = "query_plugins",
            Access = ToolAccess.Read,
            Group = "read",
            Schema = "- query_plugins：只读查询已安装扩展列表、启停状态与权限摘要（安装/启用/改权限为高影响操作，严禁静默自装）。"
        });
        r.Register(new ToolSpec
        {
            Name = "generate_plugin_draft",
            Access = ToolAccess.DailyWrite,
            Group = "daily",
            Schema = "- generate_plugin_draft：当用户明确想自制/写一个扩展或主题时，调用强推理模型生成草稿并自动校验试跑，放进「待你审查」队列（绝不自动启用）。参数 content（必填，用户的一句话需求）。"
        });

        return r;
    }
}
