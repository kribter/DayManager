# DayManager · Phase 1 后端交付与前端对接文档

> **适用对象**：前端 / UI 开发者（含 `DayManager.App` XAML + ViewModel 改版及后续跨端接入）  
> **代码基线**：`main` 分支（Phase 1 · WP1–WP6 后端与最小 UI 挂点全部就绪）  
> **验证状态**：`DayManager.Api` / `DayManager.App (Windows & Android)` 全绿，`tools/SmokeTest` 通过 **2215 项 / 失败 0 项**

---

## 0. 架构速览与对接方式

DayManager 采用 **「共享 Core 纯规则 + 本机 Data 仓储 + 本地/远程 HTTP API」** 三层结构：

1. **`DayManager.Core`（纯逻辑，零副作用）**：所有枚举、实体模型、纯业务规则函数都在这里，前端 ViewModel 可直接引用调用（如 `ScheduleAdvisor`、`FocusBarRules`、`FragmentCaptureRules`、`RetroactiveFocusRules`、`MemoryLifecycleRules`、`WakeupRules`、`GoalSplitRules`、`FootprintRules`）。
2. **`DayManager.Data`（SQLite + EF Core 仓储）**：Windows/Android 桌面端默认直连本机 SQLite（通过 `IItemStore`、`MemoryRepository`、`PromiseRepository`、`ChatRepository`、`AchievementRepository`、`PolicyRepository`、`ActionLogRepository`、`DataExportService`）。启动时自动执行迁移，本轮新增 **5 个 EF Core 迁移**，无需手动建表。
3. **`DayManager.Api`（HTTP REST API）**：负责 AI 对话/工具调用（22 个核心工具）、记忆提炼与摘要、文档文本提取、统一主动触发流水线（`WakeupPipeline`）、周日回顾（`SundayReviewService`）、多用户鉴权以及面向远程/移动端的 REST 端点。

> **鉴权头说明（WP6 双模式）**：
> - **本机单机模式（默认）**：请求头带 `X-DM-Token: <Auth:Token>`，免登录直用。
> - **多用户隔离模式**：请求头带 `Authorization: Bearer <token>`（由 `/api/auth/register` 或 `/api/auth/login` 返回），服务端自动按 `UserId` 隔离所有业务表数据。
> - `/api/health`、`/api/auth/register`、`/api/auth/login` 免鉴权。

---

## 1. WP1 · 记忆系统升级（三分类 + 四档生命周期 + 待确认）

### 1.1 数据模型与枚举（`DayManager.Core`）
- `MemoryCategory`：`Preference`（偏好）、`Rule`（规矩）、`Recent`（近况）
- `MemoryLifecycle`：`Permanent`（常驻）、`Phase`（阶段）、`ShortTerm`（短期）、`NeedsConfirm`（待确认）
- `AiMemory` 新增字段：
  - `Category` (`MemoryCategory`)、`Lifecycle` (`MemoryLifecycle`)
  - `ExpiresAt` (`DateTimeOffset?`)、`LastMentionedAt` (`DateTimeOffset?`)
  - `RejectCount` (`int`)、`UserEdited` (`bool`)
  - 前端直接可用的只读展示属性：`CategoryLabel`、`LifecycleLabel`、`IsNeedsConfirm`

### 1.2 HTTP API（`Program.Endpoints.Memory.cs`）
| 方法与路径 | 请求体 / 参数 | 说明与返回 |
|---|---|---|
| `GET /api/memories` | — | 获取全部未删记忆（按创建时间倒序） |
| `PUT /api/memories/{id}` | `{ content, reason, category?, lifecycle?, expiresAt?, clearExpiresAt? }` | 用户手动编辑记忆，**后端自动标 `userEdited = true`**（防后台蒸馏覆盖） |
| `DELETE /api/memories/{id}` | — | 软删记忆，**同时自动将引用该记忆的约定设为 `IsSilenced = true`** |
| `POST /api/memories/{id}/confirm` | — | 待确认记忆点击「继续有效」→ 恢复常规状态并清零 `RejectCount` |
| `POST /api/memories/{id}/reject` | — | 在建议/提醒中点「记错了」→ `RejectCount + 1`，连否 2 次自动转 `NeedsConfirm`，返回 `{ ok, downgraded }` |
| `POST /api/memories/maintenance` | — | 触发一次到期巡检（短期过期删除 / 阶段过期转待确认），返回 `{ ok, deleted, movedToNeedsConfirm }` |
| `POST /api/memories/summary` | `{ force?, ai? }` | 获取/刷新「它现在眼里的你」只读摘要（自动排除 `NeedsConfirm`） |
| `POST /api/memories/distill` | `{ days?, ai? }` | 触发最近 N 天对话记忆提炼 |

### 1.3 直连仓储（`MemoryRepository`）与现有 UI 挂点
- 仓储核心方法：`AddAsync`、`UpdateAsync(..., userEdited: true)`、`ConfirmValidAsync`、`RecordRejectionAsync`、`EarlyCloseShortTermAsync`、`RunLifecycleMaintenanceAsync`、`DeleteAsync`。
- 现有最小 UI 参考：[MePage.xaml](../src/DayManager.App/Modules/Memory/MePage.xaml)、[MeViewModel.Memory.cs](../src/DayManager.App/Modules/Memory/MeViewModel.Memory.cs)、[ChatBubble.cs](../src/DayManager.App/Modules/Chat/ChatBubble.cs)（气泡下极淡 `[已记 N 条记忆 · 撤回]`）。

---

## 2. WP2 · 「约定」与 `WakeupPipeline` 主动触发引擎

### 2.1 数据模型与枚举（`DayManager.Core`）
- `PromiseUrgency`：`Weak`（弱时效，受勿扰/每日熔断管束）、`Strong`（强时效，穿透勿扰，模型超时 >30s 或断网时自动走本地模板兜底）
- `Promise` 新增字段：
  - 3 行自然语言规则：`TriggerRule`（什么时候）、`ActionRule`（做什么）、`BoundaryRule`（什么情况别打扰）
  - 调度与安全：`Urgency`、`IsRecurring`、`ScheduleExpr`、`MemoryRefId`、`IsSilenced`、`ConsecutiveIgnored`、`ConsecutiveErrors`、`LastTriggeredAt`
- `ChatMessage` 新增字段：`WhyRefJson`（主动消息的触发依据 JSON，供前端 `[依据]` 按钮展开）、`AttachmentSummary`（附件摘要）。

### 2.2 策略键（`PolicyKeys`）
- `PromisesPausedAll`（总暂停开关）
- `DndUntil`（勿扰截止时间 ISO-8601）
- `WakeupDailyLimit`（后台主动调用每日上限，默认 30）
- `WakeupDailyCountPrefix`（按日计数键前缀）
- `WorkHoursStart` / `WorkHoursEnd`（工作时间段，供日程建议与主动招呼判定）

### 2.3 HTTP API（`Program.Endpoints.Companion.cs`）
| 方法与路径 | 请求体 / 参数 | 说明与返回 |
|---|---|---|
| `GET /api/promises` | — | 返回 `{ pausedAll, dndUntil, dailyCount, dailyLimit, active, silenced }` |
| `POST /api/promises/{id}/silence` | `{ silenced: bool }` | 单条约定静默/恢复（恢复时清零连续忽略/报错计数） |
| `POST /api/promises/pause-all` | `{ paused: bool }` | 切换全局约定总暂停开关 |
| `POST /api/proactive/dnd` | `{ preset: "1h"\|"today"\|"tomorrow"\|"off" }` 或 `{ until: ISO8601 }` | 设置/关闭勿扰模式 |
| `POST /api/proactive/wakeup` | `WakeupCandidate[]` | 执行 5 阶段 `WakeupPipeline`（合并缓冲 → 闸门/熔断/勿扰排队 → 薄上下文决策/强提醒兜底 → 写气泡与留痕） |

- **AI 工具（自动生效，无需前端手调）**：`query_promises`、`create_promise`、`update_promise` 已注册至 `ToolRegistry`，对话中直接可建/查/改约定。
- **现有最小 UI 参考**：[ChatPage.xaml](../src/DayManager.App/Modules/Chat/ChatPage.xaml)、[ChatViewModel.Promises.cs](../src/DayManager.App/Modules/Chat/ChatViewModel.Promises.cs)（顶栏 `[约定 · N]`、`[勿扰]` 及气泡 `[依据]`）。

---

## 3. WP3 · 长对话上下文、历史搜索、多模态碎片与焦点条

### 3.1 后端自动生效能力
- **4 层上下文滑动窗口**（`AgentService.Context.cs` + `ChatContextRules`）：超过 40 条消息自动按安全切分点（不拆散 `tool_call`/`tool_result` 与 `user`/`assistant` 对）压缩成 ≤200 字滚动摘要，保留最近 10 轮原文。前端正常发 `/api/ai/agent` 即可，无额外改动成本。
- **AI 历史搜索工具**：`search_chat_history` 已注册，AI 查旧事会自动调用。

### 3.2 HTTP API & 直连仓储
| 方法与路径 | 请求体 / 参数 | 说明与返回 |
|---|---|---|
| `GET /api/chat/search` | `?q=关键词&from=yyyy-MM-dd&to=yyyy-MM-dd&limit=30` | 按关键词/日期/附件摘要搜索对话历史，返回 `{ count, items }` |
| `POST /api/undo/{batchId}` | `?skipConflicts=true`（或 `?force=true`） | `skipConflicts=true` 走 WP3 策略：跳过用户手动改过的冲突项，撤回其余项并返回轻提示 |

### 3.3 前端可直接调用的 Core 纯规则
- `FocusBarRules.Build(candidates, now)`：平时高度为 0；最多展示 2 张卡片 + `+N`；优先级 `RunningTimer > AlertOrProposal > BreakpointRelay`；断点接力过次日 04:00 自动收走。
- `FragmentCaptureRules.Analyze(text, hasImage)`：识别报错截图/技术提问（**不弹确认卡**）vs 群通知/待办清单（提取可编辑草稿，支持单条转「约定」）。
- 现有最小 UI 参考：[ChatViewModel.FocusBar.cs](../src/DayManager.App/Modules/Chat/ChatViewModel.FocusBar.cs)。

---

## 4. WP4 · 日程粗排、逾期/重复流转、5 类建议与零摩擦计时

### 4.1 数据模型与枚举（`DayManager.Core`）
- `TimePeriod`：`None`（未定时段）、`Morning`（上午 08–12）、`Afternoon`（下午 13–18）、`Evening`（晚上 18–23）
- `Item` 新增字段：`TimePeriod` 及只读展示 `PeriodLabel`。

### 4.2 Core 纯规则（前端日程页直接调用）
- `ScheduleAdvisor.Evaluate(dayItems, activeMemories, workStart, workEnd, now)`：产出最多 5 类安静建议（`TimeConflict` 时间冲突、`Overloaded` 排太满 ≥1.25×、`MemoryMismatch` 违背有效记忆且自动排除 `NeedsConfirm`、`TooLate` 晚于工作结束 >30m、`LateNightRelief` 深夜减负）。
- `ScheduleAdvisor.PickTopSuggestion(...)`：严格返回同屏最多 **1 条**最高优建议。
- `ScheduleAdvisor.PartitionTodayAndOverdue(items, viewingDay)`：切分今日事项与逾期未完成事项。
- `RetroactiveFocusRules.TryPropose(item, recentContinuousWorkMinutes)`：0 分钟任务勾完成且近期连续工作 ≥10 分钟时，产出 5 秒补录轻 Toast 提案。

### 4.3 仓储 & Store 接口（`IItemStore` / `ItemRepository`）
- `ItemRepository.UpdateRecurrenceScopeAsync(id, applyToFuture, newTitle?, newTime?, newPeriod?)`：修改重复事项实例时二选一（仅本次 vs 以后全部）。
- `IItemStore.AddRetroactiveMinutesAsync(id, minutes)`：补录任务实际用时。
- **零摩擦计时**：`MainViewModel.Focus.cs::EndFocusAsync` 已移除进度追问弹窗，暂停即刻结束。
- 现有最小 UI 参考：[MainPage.xaml](../src/DayManager.App/Modules/Schedule/MainPage.xaml)、[MainViewModel.Advisor.cs](../src/DayManager.App/Modules/Schedule/MainViewModel.Advisor.cs)。

---

## 5. WP5 · 目标动态拆解与「足迹」周日自动写入

### 5.1 数据模型与枚举（`DayManager.Core`）
- `AchievementSource`：`User`（手动记）、`Ai`（周日回顾自动写）
- `AchievementCategory`：`DoneThing`（做成的事）、`LifeMoment`（非例行生活时刻）
- `Achievement` 新增字段：`Source`、`Category`、`BatchId`，及只读展示属性 `IsAiGenerated`、`AiBadgeText`（`"AI"`）、`MonthGroupKey`（`"yyyy-MM"`）。

### 5.2 Core 纯规则
- `GoalSplitRules`：小事拆 2–4 条日程；跨多天大事提议升为「目标」并给出 3–5 个里程碑。
- `FootprintRules.SelectWeeklyFootprints(weekCompletedItems, weekUserMessages)`：双维度收录（做成的事 + 非例行生活时刻），自动排除高频琐事，两者皆空时不硬凑数。

### 5.3 HTTP API & 仓储
| 方法与路径 | 请求体 / 参数 | 说明与返回 |
|---|---|---|
| `GET /api/achievements` | — | 获取最近 100 条足迹/成就，返回 `{ count, items }` |
| `POST /api/achievements` | `{ title, category?, topic?, note?, achievedAt? }` | 手动记一笔足迹（`Source = User`） |
| `POST /api/proactive/sunday-review` | — | 触发本周周日回顾：自动批量写入带 `AI` 角标与统一 `BatchId` 的足迹，并生成带 `[撤回]` 按钮的总结气泡 |

- **整批撤回**：`ActionLogRepository` 已支持 `TargetType == "achievements"` 的整批撤回（走 `POST /api/undo/{batchId}` 或本地 `ActionLogRepository.UndoBatchAsync`）。
- 现有最小 UI 参考：[MePage.xaml](../src/DayManager.App/Modules/Memory/MePage.xaml)（足迹卡片）、[MainViewModel.Paging.cs](../src/DayManager.App/Modules/Schedule/MainViewModel.Paging.cs)（目标下一段完成 5 秒轻提示）。

---

## 6. WP6 · 多用户账号基础与一键可读导出

### 6.1 HTTP API（`Program.Endpoints.Auth.cs`）
| 方法与路径 | 请求体 | 返回示例 |
|---|---|---|
| `POST /api/auth/register` | `{ username, password, displayName? }` | `{ ok: true, userId, username, displayName, token }` |
| `POST /api/auth/login` | `{ username, password }` | `{ ok: true, userId, username, displayName, token }` |
| `POST /api/auth/logout` | Header 带 `Authorization: Bearer <token>` | `{ ok: true }` |
| `GET /api/auth/me` | Header 带 Bearer 或 `X-DM-Token` | `{ authenticated: true, mode: "local_default"\|"multi_user", userId }` |

### 6.2 一键可读导出（`DataExportService`）
调用 `DataExportService.ExportAsync(targetDir)` 会同时生成：
- 原有 6 张业务表 CSV（UTF-8 with BOM，Excel 直接打开不乱码）
- `daymanager-backup.json`（结构化全量备份，中文不转义）
- `daymanager-readable.md`（人类可读的日程/记忆/约定/足迹 Markdown 总结）
- `daymanager-backup.zip`（上述文件一键打包）

---

## 7. 前端改版与合并时的注意事项

### 7.1 新增 EF Core 迁移（启动自动执行，勿删改）
1. `20270101054712_AddMemoryLifecycleAndPromiseRef`
2. `20270101055310_AddPromiseRulesAndChatWhyRef`
3. `20270101060513_AddItemTimePeriod`
4. `20270101061039_AddAchievementFootprintFields`
5. `20270101062200_AddMultiUserAccountAndUserId`

### 7.2 桌面端 UI 尚未接通的 4 处交互联动（建议随新版 UI 一并接上）
后端能力与 UI 挂点方法均已写好，新版 UI 可直接按需接线：
1. **后台轮询唤醒**：桌面端定时轮询 `POST /api/proactive/wakeup`（或直接注入 `WakeupPipeline`）与周日晚触发 `POST /api/proactive/sunday-review`，收到回复后弹系统通知并刷新对话列表。
2. **日程页建议刷新**：在 `MainViewModel.Load` 加载当日清单后调用 `ScheduleAdvisor.PickTopSuggestion(...)` 驱动顶栏建议带；点击建议带上的「记错了」调用 `MemoryRepository.RecordRejectionAsync(memoryId)`（或 `POST /api/memories/{id}/reject`）。
3. **0 分钟完成补录时长**：勾选完成 0 分钟任务时，查 `UsageRepository` 近期连续工作时长并调用 `RetroactiveFocusRules.TryPropose`，命中则弹底部 5 秒 Toast，点确认调 `IItemStore.AddRetroactiveMinutesAsync`。
4. **粘贴/传图多模态碎片确认卡**：对话输入框粘贴长文本/群通知后调用 `FragmentCaptureRules.Analyze`，若返回可编辑草稿则展示批量确认卡，确认后批量写库并带 `BatchId` 支持一键撤回。

### 7.3 工程规程红线
- **同目录分部类**：`<ClassName>.<Part>.cs` 必须与主类文件在同一个目录（`Platforms/Windows/ChatPage.Windows.cs` 为唯一例外）。
- **双端编译**：改动 `DayManager.App` 后需同时验证 `net10.0-windows10.0.19041.0` 与 `net10.0-android` 两个 TFM 均 0 错误。
- **冒烟回归**：合入前运行 `dotnet run --project tools\SmokeTest`，确保通过数不回退（当前基线 **2215 通过 / 0 失败**）。
