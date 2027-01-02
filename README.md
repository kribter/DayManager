# DayManager

DayManager 是一个以 Windows 为主的个人日程与专注管理应用，使用 .NET 10 和 .NET MAUI 构建。它整合了本地任务规划、项目跟踪、专注与应用使用时长统计，以及能够读取和更新计划的 AI 助手。

桌面端是当前的主要形态；仓库同时声明了 Android 目标，目前能编译（移动端同步与界面在 `wip/m1-m2-20261218` 分支暂停，未合入）。

## 项目组成

| 项目 | 职责 |
| --- | --- |
| `src/DayManager.App` | MAUI 界面、ViewModel、桌面端生命周期、本地 API 客户端和 Windows 平台集成。**按功能模块分目录**：`Modules/<模块>/`（Schedule / Goals / Chat / Time / Timer / Memory / Settings / Plugins / Proactive / Profile / Achievements / Sync）、`UI/`（共用控件·消息·主题）、`Infrastructure/`（API 客户端·后端·日志·平台接口）；启动与外壳（`App.xaml*` / `AppShell.xaml*` / `MauiProgram.cs`）在工程根。项目声明了 `net10.0-android`，在 Windows 上同时构建 `net10.0-windows10.0.19041.0`。 |
| `src/DayManager.Api` | 本地/云端双模式 ASP.NET Core API、AI 对话与工具、主动开口、扩展宿主与 L2 Bridge、增量同步网关、文档文本、天气和 HTTP 接口。`Program*.cs` 是入口与端点；服务按模块在 `Modules/<模块>/`。 |
| `src/DayManager.Core` | 共享实体（`Entities/`）、枚举与不依赖界面的业务规则。规则按模块在 `Modules/<模块>/`；跨模块纯工具在 `Common/`（含 `AppPaths` / `CalendarPromptTable`）。 |
| `src/DayManager.Data` | EF Core SQLite 数据上下文（根）、迁移（`Migrations/`）、按模块的仓储（`Modules/<模块>/`）、扩展凭据与状态存储（`Modules/Plugins/`）、备份与导出（`Infrastructure/` / `Modules/Settings/`）。 |
| `tools/SmokeTest` | 控制台冒烟测试（2276 条断言）：Core 规则、Data 仓储（用临时库）以及源码守卫；按功能分文件（`Program.cs` 分节 + `Fix*.cs` + `Phase*.cs`），改完代码跑它做回归。 |
| `plugins/` / `themes/` / `docs/PLUGIN_SPEC.md` | 开放扩展规范与内置示例：L1 `plugins/bupt-yunyou/`、L2 `plugins/simple-timetable/`、L3 主题包 `themes/klein-pure/`。 |
| `deploy/` | 个人云服务器 Docker 一键部署套件（`Dockerfile`、`docker-compose.yml`、`.env.example`、`README.md`）。 |
| `tools/package.ps1` | 打一份不依赖 SDK 的发布 zip（自动附带 `plugins/` 与 `themes/`）；`tools/kill-locks.ps1` 在构建被文件锁挡住时清进程，`tools/readme.txt` 是给最终用户的安装使用说明。 |

## 启动与运行流程

1. 在 Windows 上运行 `start.bat`：脚本会先关掉旧实例，编译 API 和 Windows 客户端，然后启动应用。运行 `start.bat nobuild` 可跳过编译，直接启动上次的构建结果。
2. MAUI 客户端初始化服务，并通过 `BackendLauncher` / `BackendGuard` 启动本地 API。
3. API 配置 SQLite、应用 EF Core 数据库迁移，并响应客户端的本地 HTTP 请求。
4. AI 请求经由 API 转发，使模型服务凭据保留在服务端。Agent 工具处理器通过仓储读写数据，并为支持撤销的事项修改记录操作日志。

## 构建与验证

需要 .NET 10 SDK；Windows 客户端需要 `maui-windows` workload，Android 目标需要 `maui-android` workload 与 Android SDK。以下命令在仓库根目录执行。仅开发 Windows 时用 `-p:SkipAndroid=true`，无需安装 Android 工作负载。运行 `./tools/package.ps1` 可生成独立 Windows 压缩包。客户端与后端需一起更新，首次使用请在设置中填写自己的模型密钥。

```powershell
# Windows 客户端（构建后可用 start.bat nobuild 启动）
dotnet build src\DayManager.App\DayManager.App.csproj -f net10.0-windows10.0.19041.0 -p:SkipAndroid=true
# 本地 API
dotnet build src\DayManager.Api\DayManager.Api.csproj
# 冒烟测试（用临时数据库，不碰真实数据）
dotnet run --project tools/SmokeTest/DayManager.SmokeTest.csproj
# Android（M0 空壳；加 -t:Install 可构建并安装到已连接的设备后启动）
dotnet build src\DayManager.App\DayManager.App.csproj -f net10.0-android
```

## 按需求定位代码

- **启动与外壳**：`src/DayManager.App/App.xaml*`、`AppShell.xaml*`、`MauiProgram.cs`（工程根）。
- **界面 / 导航**：页面 + ViewModel + 模块服务都在 `src/DayManager.App/Modules/<模块>/`；共用控件、消息、主题、头像、页框在 `UI/`。模块 = `Schedule`（日程/月历/到点提醒/日程建议条）、`Goals`（目标 + 旧大任务）、`Chat`（对话/焦点条/声明式卡片）、`Time`（时间页）、`Timer`（计时/先做 10 分钟/忘停）、`Memory`（我页/记忆/摘要/蒸馏）、`Settings`（模型/强推理模型/云同步/导出）、`Plugins`（L1/L2 扩展、草稿审查、L3 主题包）、`Proactive`（后台巡检 `CompanionBackgroundService` / `WakeupPipeline`）、`Profile`（旧画像/日结/容量，已停用）、`Achievements`（做成的/足迹）、`Sync`（`CloudSyncService` 增量同步）。
- **平台集成**（Windows / Android）：`src/DayManager.App/Platforms/`（Windows 托盘 / 通知 / 窗口壳 / 采集器 / 平台 partial 留在这）。
- **客户端 HTTP 调用与后端生命周期**：`src/DayManager.App/Infrastructure/ApiClient*`、`BackendLauncher.cs` 和 `BackendGuard.cs`。
- **HTTP 路由与依赖注入**：`src/DayManager.Api/Program.cs` 和 `Program.Endpoints.*.cs`；DTO 在 `Models/`、配置在 `Options/`。
- **AI 对话流程与工具**：`src/DayManager.Api/Modules/Chat/`（`AgentService*`、`AgentPromptBuilder.cs`、`AiProxy.cs`、`DocumentTextService.cs`）；日程工具 `Modules/Schedule/ItemTools*`、`TitleTidyService.cs`；目标工具 `Modules/Goals/GoalTools.cs`。
- **业务规则**：`src/DayManager.Core/Modules/<模块>/`；共享领域模型 `Entities/` + `Enums.cs`，跨模块纯工具 `Common/`（`AppPaths` / `CalendarPromptTable` / `DayClock` / `DayBoundary` / `DurationText` / `CurrentUsageSnapshot`）。
- **数据持久化**：`src/DayManager.Data/AppDbContext.cs`、`Modules/<模块>/`（仓储 + 快照 + `Plugins/` 凭据与状态）、`Migrations/`；跨模块的撤销账本 `Common/ActionLogRepository.cs`；备份 `Infrastructure/DatabaseBackupService.cs`。
- **代码地图与交接记录**：`docx/代码/代码地图.md`、`docx/代码/2027-01-02-Phase1至Phase4-实现记录.md`、`docx/代码/2027-01-02-全阶段-代码交接文档.md`（本地记录，不入库）。
- 设计、交接与验收记录：`docx/` 下根目录的正式文档和 `docx/README.md`。

## 本地数据与配置

- 运行时 SQLite 数据库在 `%LOCALAPPDATA%\DayManager\daymanager.db`（Windows）；Android 用 `FileSystem.AppDataDirectory`。API 未配置 `Data:DbPath` 时也默认读同一位置。
- 备份在数据库同目录的 `backups/`，导出在 `exports/`；崩溃日志在仓库里跑开发版时写到 `logs/`（已被 Git 忽略），发布版写到 `%LOCALAPPDATA%\DayManager\logs`。
- 仓库根目录的 `data/` 是早期开发留下的旧库和备份，当前代码不再使用，仅作本地存档（已被 Git 忽略，不要提交）。
- API 的本地配置放在 `src/DayManager.Api/appsettings.Local.json`，可参考同目录的 `appsettings.Local.example.json`。该文件被 Git 忽略，可能包含凭据。
- `scratch/`、`logs/`、`publish/`、`.workbuddy/`、`.vs/` 等都是本地目录，不随仓库走；其中 `scratch/` 含历史草稿和数据备份，清理时不要误删。
- `docx/` 只有根目录的正式文档和 `docx/README.md` 入库；`docx/代码/`、`docx/设计与功能/`、`docx/软创赛/` 是本地协作记录，已被 `.gitignore` 忽略。

## 维护约定

- 数据库结构变更通过 `src/DayManager.Data/Migrations/` 中的 EF Core 迁移管理。
- 共享领域决策放在 `DayManager.Core`；界面展示与平台 API 调用放在 `DayManager.App`。
- 改动后至少跑一遍冒烟测试；清理生成文件或临时目录时，保留用户数据和本地配置。`.gitignore` 记录了本地专用目录与构建产物。
