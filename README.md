# DayManager

DayManager 是一个以 Windows 为主的个人日程与专注管理应用，使用 .NET 10 和 .NET MAUI 构建。它整合了本地任务规划、项目跟踪、专注与应用使用时长统计，以及能够读取和更新计划的 AI 助手。

桌面端是当前的主要形态；仓库同时声明了 Android 目标，但 Android 目前只到“能编译、能装、能看”的 M0 空壳阶段，移动布局、通知和连接都还没做。

## 项目组成

| 项目 | 职责 |
| --- | --- |
| `src/DayManager.App` | MAUI 界面、ViewModel、桌面端生命周期、本地 API 客户端和 Windows 平台集成。项目声明了 `net10.0-android`，在 Windows 上同时构建 `net10.0-windows10.0.19041.0`。 |
| `src/DayManager.Api` | 本地 ASP.NET Core API、AI 对话与工具、主动开口、文档文本、天气/联网搜索和 HTTP 接口。 |
| `src/DayManager.Core` | 共享实体、枚举，以及不依赖界面的计划、计时、干预、主动开口、用户画像和 AI 规则。 |
| `src/DayManager.Data` | EF Core SQLite 数据上下文、迁移、仓储、备份、导出和快照。 |
| `tools/SmokeTest` | 控制台冒烟测试（1400 余条断言）：Core 规则、Data 仓储（用临时库）以及源码守卫；改完代码跑它做回归。 |
| `tools/package.ps1` | 打一份不依赖 SDK 的发布 zip；`tools/kill-locks.ps1` 在构建被文件锁挡住时清进程，`tools/readme.txt` 是给最终用户的安装使用说明。 |

## 启动与运行流程

1. 在 Windows 上运行 `start.bat`：脚本会先关掉旧实例，编译 API 和 Windows 客户端，然后启动应用。运行 `start.bat nobuild` 可跳过编译，直接启动上次的构建结果。
2. MAUI 客户端初始化服务，并通过 `BackendLauncher` / `BackendGuard` 启动本地 API。
3. API 配置 SQLite、应用 EF Core 数据库迁移，并响应客户端的本地 HTTP 请求。
4. AI 请求经由 API 转发，使模型服务凭据保留在服务端。Agent 工具处理器通过仓储读写数据，并为支持撤销的事项修改记录操作日志。

## 构建与验证

需要 .NET 10 SDK；Windows 客户端需要 `maui-windows` workload，Android 目标需要 `maui-android` workload 与 Android SDK。以下命令在仓库根目录执行：

```powershell
# Windows 客户端（构建后可用 start.bat nobuild 启动）
dotnet build src\DayManager.App\DayManager.App.csproj -f net10.0-windows10.0.19041.0
# 本地 API
dotnet build src\DayManager.Api\DayManager.Api.csproj
# 冒烟测试（用临时数据库，不碰真实数据）
dotnet run --project tools/SmokeTest/DayManager.SmokeTest.csproj
# Android（M0 空壳；加 -t:Install 可构建并安装到已连接的设备后启动）
dotnet build src\DayManager.App\DayManager.App.csproj -f net10.0-android
```

## 按需求定位代码

- 界面与导航：`src/DayManager.App/` 下的页面（`*.xaml` 和对应代码）、`AppShell.xaml` 与 `ViewModels/`。
- 桌面或移动平台集成：`src/DayManager.App/Platforms/`。
- 客户端 HTTP 调用与后端生命周期：`src/DayManager.App/Services/ApiClient*`、`BackendLauncher.cs` 和 `BackendGuard.cs`。
- HTTP 路由与依赖注入：`src/DayManager.Api/Program.cs` 和 `Program.Endpoints.*.cs`。
- AI 对话流程与工具：`src/DayManager.Api/Services/AgentService*`、`AgentPromptBuilder.cs` 和 `ItemTools*`。
- 业务规则：按领域分组在 `src/DayManager.Core/`，包括 `Planning`、`Timing`、`Intervention`、`Proactive`、`Profile` 和 `Ai`。
- 数据持久化：`src/DayManager.Data/AppDbContext.cs`、`Repositories/` 和 `Migrations/`。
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
