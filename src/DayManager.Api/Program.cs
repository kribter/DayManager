using System.Text.Json;
using DayManager.Api;
using DayManager.Api.Models;
using DayManager.Api.Options;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Goals;
using DayManager.Api.Modules.Memory;
using DayManager.Api.Modules.Plugins;
using DayManager.Api.Modules.Proactive;
using DayManager.Api.Modules.Profile;
using DayManager.Api.Modules.Schedule;
using DayManager.Api.Modules.Sync;
using DayManager.Core.Common;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Common;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Profile;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using DayManager.Data.Modules.Time;
using DayManager.Data.Modules.Timer;

// ==================================================================
// DayManager 后端
//
// 它现在做四件事（各在哪，见文件末尾的「文件地图」）：
//   1) 配置与依赖注入：数据库路径、AI 配置、各仓储与服务的注册
//   2) 认证中间件：没配 token 一律 503，其余请求必须带对 token
//   3) 启动自检：跑迁移、补当天「每天」实例、离线补缺失日结
//   4) 挂端点：健康检查 / AI / 日程 / 撤销 / 记忆 + 文档解析，按主题分组
//
// 【为什么 AI 请求不能让客户端直接发给供应商】
// 调用 AI 需要 API key。MAUI 打出来的安装包是可以被反编译的，
// 任何硬编码（甚至加密后硬编码）在客户端里的字符串，本质上等同于公开——
// 因为解密逻辑本身也在包里。key 泄露的后果不是"被限额"，
// 而是别人拿着你的额度刷，账单记在你头上。
// 所以唯一正确的做法是：key 只存在于服务端，客户端只跟自己的服务端说话。
//
// 【为什么不干脆用现成的"AI 中转服务"，而要自己写这个后端】
// 除了 key 安全，还有两个需求本来就需要一个中心节点：
//   1. 文档里定了"AI 的写操作要能撤销"（ai_action_log），
//      必须有个地方集中记录发生了什么；
//   2. 手机和电脑要同步，也需要一个中心节点。
// 三个需求指向同一个服务，那就只维护一个，而不是三个各搞一套。
//
// 【同步为什么还没做】
// 同步的正确性依赖真实数据的多轮验证（冲突、离线、时钟偏差），
// 不是"把接口写出来"就完事。字段（Version / UpdatedAt / DeletedAt / DeviceId）
// 早就预留了，等真的要上手机端再动，免得现在写一版谁也用不上的协议。
// ==================================================================

var builder = WebApplication.CreateBuilder(args);

// appsettings.Local.json 放本机专属配置（token、AI key）。
// 它已经在 .gitignore 里被忽略，永远不会进仓库。
//
// 【optional 必须是 true】
// 新克隆仓库的人没有这个文件，如果写成必选，程序直接起不来。
// reloadOnChange 让改配置不用重启——调 AI 提示词的时候这一点非常省时间。
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// 强类型配置：把配置的一节绑定成 C# 对象。
//
// 【为什么不直接到处写 Configuration["Ai:ApiKey"]】
// 字符串键名拼错了编译器不会报错，只会在运行时拿到 null，
// 然后带着一个空的 key 去请求上游，得到一句看不懂的 401。
// 绑定成对象之后，属性名写错是编译错误，而且有智能提示。
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<AiOptions>(builder.Configuration.GetSection(AiOptions.SectionName));

// 【为什么用 AddHttpClient 而不是自己 new HttpClient】
// 直接 new HttpClient 有两个经典陷阱：
//   1. 每次 new 一个都会占用一条连接，频繁创建会耗尽端口；
//   2. 做成单例虽然解决了第一个问题，但它不感知 DNS 变化，
//      服务器换了 IP 之后会永远连不上，必须重启进程。
// IHttpClientFactory 内部统一管理连接生命周期，两个问题一起解决。
builder.Services.AddHttpClient();

// ------------------------------------------------------------------
// 数据库
//
// 【为什么后端要直接连数据库】
// M4 之前，后端只代理 AI，真正写数据的是客户端。
// 这在"AI 只能拆任务"时够用，但放到"AI 要能管理所有内容"就不行了：
//   - AI 主动提醒（早晨计划、晚间总结）发生在客户端没打开的时候，
//     那一刻没有客户端可以替它写数据；
//   - 手机端也要用同一套能力，不能每台设备各写一遍执行逻辑。
// 所以后端从"AI 代理"升级成"AI + 数据接口"，客户端退化为显示层。
//
// 【为什么和客户端用同一个库文件】
// 现在两者都跑在这台机器上。共用一个库，AI 写完客户端立刻能看到，
// 不需要再走一遍同步。等手机端接入（走 Tailscale）时，
// 这里换成服务端自己的库 + 同步，接口不变。
// ------------------------------------------------------------------
var dbPath = ResolveDbPath(builder.Configuration);

// 目录不存在就先建出来。
// 便携版的库放在 %LOCALAPPDATA%\DayManager 下，第一次跑的时候那个目录还没有，
// 不建的话 SQLite 直接报「找不到路径」，而界面上只会看到一句"连不上"。
var dbDirectory = Path.GetDirectoryName(dbPath);
if (!string.IsNullOrEmpty(dbDirectory) && !Directory.Exists(dbDirectory))
{
    Directory.CreateDirectory(dbDirectory);
}

builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);

builder.Services.AddDbContextFactory<DayManager.Data.AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

// Repository 内部通过工厂现造 DbContext，自己没有可变状态，做成单例最省。
builder.Services.AddSingleton<DayManager.Data.Modules.Schedule.ItemRepository>();
builder.Services.AddSingleton<DayManager.Data.Common.ActionLogRepository>();
builder.Services.AddSingleton<DayManager.Data.Modules.Time.UsageRepository>();

// 任务计时段。时间账的另一半分母——它在 UsageRepository 里并进统计。
builder.Services.AddSingleton<DayManager.Data.Modules.Timer.WorkSegmentRepository>();
builder.Services.AddSingleton<DayManager.Data.Modules.Chat.ChatRepository>();

// AI 关于用户的记忆（语义条目）。画像存数字、记忆存话。
builder.Services.AddSingleton<DayManager.Data.Modules.Memory.MemoryRepository>();
builder.Services.AddSingleton<MemoryService>();
builder.Services.AddSingleton<MemorySummaryService>();
builder.Services.AddSingleton<DayManager.Api.Modules.Schedule.TitleTidyService>();

// 工具注册表（2026-12-23 记忆轮，插件接口预留 §3.1）：核心工具 + 以后的插件工具同一张表；
// AgentService 的 schema / 已知工具清单 / AgentPromptBuilder 都读它这一份。
builder.Services.AddSingleton(_ => DayManager.Core.Modules.Chat.ToolRegistry.CreateCore());

// Phase 2 · P2-1 / P2-2：开放扩展热加载宿主、独立加密凭据区、状态仓储与 0-token 预检钩子
builder.Services.AddSingleton<DayManager.Data.Modules.Plugins.PluginCredentialStore>();
builder.Services.AddSingleton<DayManager.Data.Modules.Plugins.PluginStateStore>();
builder.Services.AddSingleton<PluginHostService>();
builder.Services.AddSingleton<L2BridgeDispatcher>();
builder.Services.AddSingleton<PluginDraftService>();
builder.Services.AddSingleton<PluginPrecheckHook>();
builder.Services.AddSingleton<DayManager.Core.Modules.Proactive.IWakeupPrecheckHook>(
    sp => sp.GetRequiredService<PluginPrecheckHook>());

// AI 的承诺账：说"我记着"就落一条，到期兑现、过期交代。
builder.Services.AddSingleton<DayManager.Data.Modules.Proactive.PromiseRepository>();
builder.Services.AddSingleton<DayManager.Data.Modules.Achievements.AchievementRepository>();
builder.Services.AddSingleton<DayManager.Data.Modules.Proactive.RuleRepository>();

// 自定义人设（以及其它设置项）存在这张表里（设置页改，后端读）。
builder.Services.AddSingleton<DayManager.Data.Modules.Settings.PolicyRepository>();
builder.Services.AddSingleton<DayManager.Data.Modules.Settings.UserAccountRepository>();
builder.Services.AddSingleton<DayManager.Core.Modules.Settings.AuthRateLimiter>();
builder.Services.AddSingleton<SyncGatewayService>();

// AI 主动开口：它要自己读今天排了什么、做了多少、娱乐多久、昨天聊过什么。
builder.Services.AddSingleton<ProactiveService>();
builder.Services.AddSingleton<DayManager.Api.Modules.Proactive.WakeupPipeline>();
builder.Services.AddSingleton<DayManager.Api.Modules.Proactive.SundayReviewService>();
builder.Services.AddHostedService<DayManager.Api.Modules.Proactive.CloudProactiveHostedService>();

// 画像：主动开口和对话页都要读它，所以注册成单例让两边共用一次计算结果。
// 数据装配在共享层（时间页也用同一份），这里只注册。
builder.Services.AddSingleton<DayManager.Data.Modules.Profile.ProfileRepository>();
builder.Services.AddSingleton<ProfileService>();

// AI 建任务时要能把它挂到项目下（否则大任务页永远是空的）。
builder.Services.AddSingleton<DayManager.Data.Modules.Goals.ProjectRepository>();
builder.Services.AddSingleton<ItemTools>();

// 第二刀：目标（复用 projects 表 + 里程碑 / 下一段 / 已走过）。GoalTools 是 AI 的目标工具执行器，
// 和 ItemTools 共用一个撤销批次（见 AgentService 的混排分支）。
builder.Services.AddSingleton<DayManager.Data.Modules.Goals.GoalRepository>();
builder.Services.AddSingleton<GoalTools>();

// 【这一行是 11-23 00:05 补的，漏了它整条对话链路都是 500】
// 提示词构建 11-22 深夜从 AgentService 拆成了独立类（AgentService 1109→667 行），
// 但这里忘了注册。后果很隐蔽：
//   AgentService 的构造函数要 AgentPromptBuilder，容器解析不出来就抛异常，
//   /api/ai/agent 直接 500、响应体还是空的（连报错都看不到）；
//   而 /api/ai/chat 不走 AgentService，照样 401/200——于是看起来像"AI 连不上"，
//   实际上 AI 一次都没被调用到，请求在 DI 那一步就炸了。
// 统一工具执行器接口注册（便于后续插件工具按 IToolHandler 接入）。
builder.Services.AddSingleton<IToolHandler>(sp => sp.GetRequiredService<ItemTools>());
builder.Services.AddSingleton<IToolHandler>(sp => sp.GetRequiredService<GoalTools>());

// 教训：拆出新类之后，除了改调用方，还要检查它是不是被注入的。
// 冒烟测不到这一层（它不启动 ASP.NET、不跑容器），只有真发一次请求才炸得出来。
builder.Services.AddSingleton<AgentPromptBuilder>();

builder.Services.AddSingleton<AgentService>();

// 【为什么是 Singleton】
// AiProxy 自己不保存任何请求状态，它每次都从 IOptionsMonitor 现读配置。
// 没有状态的东西做成单例最省，也避免了不必要的反复创建。
builder.Services.AddSingleton<AiProxy>();

// 2026-12-22 修稳单 §3：联网搜索已收起，三个死代码文件已删，
// 这里不再注册；ChatRequest 也不再带搜索密钥。

// 天气：走 Open-Meteo（免费、不要 key），返回结构化数据，不是网页。只读。
builder.Services.AddSingleton<WeatherService>();

var app = builder.Build();

// 启动时把表结构升到最新。
//
// 【为什么后端也要迁移，不能只靠客户端】
// 后端现在自己读写数据库了。如果它先于客户端启动，而库还是旧结构，
// 读 action_logs 会直接抛"没有这个表"——而那时客户端还没起来，没人替它升。
// Migrate 只执行没跑过的迁移，重复启动不会动数据。
using (var scope = app.Services.CreateScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<DayManager.Data.AppDbContext>>();
    await using var db = await dbFactory.CreateDbContextAsync();
    await db.Database.MigrateAsync();
}

// 把「每天」的记录补到今天。
//
// 【为什么后端也要做一遍，客户端不是已经做了吗】
// 两边的触发时机不一样：客户端是"有人打开它"时才补，
// 而后端可能先启动、也可能整夜开着没人碰。
// AI 主动开口、对话里的【今天的清单】读的是同一份数据——
// 这里补一次，才能保证"谁先启动，看到的都一样"。
// 它是幂等的（昨天那条已经有后继就跳过），重复执行不会多出一条。
using (var scope = app.Services.CreateScope())
{
    var items = scope.ServiceProvider.GetRequiredService<DayManager.Data.Modules.Schedule.ItemRepository>();
    var policy = scope.ServiceProvider.GetRequiredService<DayManager.Data.Modules.Settings.PolicyRepository>();
    var dayStartHour = await policy.GetDayStartHourAsync();

    // 日界读设置：补「每天」的那一天必须和客户端算出来的是同一天，
    // 否则后端起得早时会多补一条、或者补到错的那天去。
    var created = await items.EnsureDailyInstancesAsync(
        DayManager.Core.Common.DayBoundary.Resolve(DateTimeOffset.Now, dayStartHour));

    if (created > 0)
    {
        app.Logger.LogInformation("每天任务补出 {Count} 条", created);
    }
}

// ------------------------------------------------------------------
// 极简认证：固定 token
//
// 【为什么不用 JWT / 账号体系】
// 这是给一个人用的程序，不存在"另一个用户要登录"这件事。
// 需要防的只有一种情况：同一个网络里的别人扫到端口就能读你的日程。
// 一个固定 token 足够挡住它。上 JWT 意味着要处理签发、刷新、过期、吊销——
// 为了一个不存在的问题付出真实的复杂度。
//
// 【fail-closed 原则（这一段里最重要的一条）】
// 没配 token 时，所有需要认证的请求一律拒绝，而不是放行。
// 默认放行是最危险的默认值：你会以为它受保护，实际上谁都能进。
// 宁可让人在启动时看到一句"请先配置 Auth:Token"，
// 也不要让日程数据在无人察觉的情况下裸奔。
// ------------------------------------------------------------------
// 反向代理（Caddy / Nginx）透传真实客户端 IP，确保 AuthRateLimiter 按真实 IP 限流而非封禁反代
app.UseForwardedHeaders(new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                     | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
});

app.Use(async (context, next) =>
{
    // 健康检查与注册/登录放行
    if (context.Request.Path.StartsWithSegments("/api/health")
        || context.Request.Path.StartsWithSegments("/api/auth/register")
        || context.Request.Path.StartsWithSegments("/api/auth/login"))
    {
        await next();
        return;
    }

    // WP6 多用户模式：优先校验 Authorization: Bearer <userToken>，按 UserId 严格隔离
    var bearer = ProgramEndpointsAuth.ExtractBearer(context);
    if (!string.IsNullOrWhiteSpace(bearer))
    {
        var accounts = context.RequestServices.GetRequiredService<DayManager.Data.Modules.Settings.UserAccountRepository>();
        var user = await accounts.ValidateTokenAsync(bearer, context.RequestAborted);
        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("用户 token 无效或已过期", context.RequestAborted);
            return;
        }

        using (DayManager.Core.Common.UserContext.BeginScope(user.Id))
        {
            await next();
        }
        return;
    }

    // 公网模式（DAYMANAGER_PUBLIC_MODE=true）强制要求 Bearer Token，拒绝未认证请求返回 401
    var publicMode = string.Equals(Environment.GetEnvironmentVariable("DAYMANAGER_PUBLIC_MODE"), "true", StringComparison.OrdinalIgnoreCase);
    if (publicMode)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsync("公网模式需要有效的 Authorization: Bearer <token>", context.RequestAborted);
        return;
    }

    // 本地单机模式：沿用本机共享密钥 X-DM-Token（免反复登录）
    var authOptions = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value;

    if (string.IsNullOrWhiteSpace(authOptions.Token))
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsync("服务端未配置 Auth:Token，拒绝处理请求。", context.RequestAborted);
        return;
    }

    if (!context.Request.Headers.TryGetValue(AuthOptions.HeaderName, out var provided)
        || provided.Count != 1
        || !string.Equals(provided[0], authOptions.Token, StringComparison.Ordinal))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsync("token 无效", context.RequestAborted);
        return;
    }

    await next();
});

// ------------------------------------------------------------------
// 端点
// ------------------------------------------------------------------

// 【为什么这里必须注入 IOptionsMonitor 而不是 IOptions】
// IOptions<T> 的 .Value 会被缓存，读到的永远是"第一次访问时"的值，
// 配置文件后来改了它也不更新。而 AiProxy 用的是 IOptionsMonitor（会热更新），
// 于是就出现了"AI 明明能用了，健康检查却说没配"这种自相矛盾的状态。
// 教训：只要配置支持热更新，读取的每一处都必须用 IOptionsMonitor，不能有例外。
// 端点按主题分组，各自一个文件（Program.Endpoints.*.cs）：
// 「改哪一块就开哪个文件」，这里只留组合顺序。
app.MapHealthEndpoints();
app.MapAuthEndpoints();
app.MapAiEndpoints();
app.MapItemEndpoints();
app.MapUndoEndpoints();
app.MapMemoryEndpoints();
app.MapCompanionEndpoints();
app.MapPluginEndpoints();
app.MapSyncEndpoints();

// Phase 2：启动时热扫描一次 plugins/ 目录，使已启用扩展对 Agent 立即可见
using (var pluginScope = app.Services.CreateScope())
{
    var pluginHost = pluginScope.ServiceProvider.GetRequiredService<PluginHostService>();
    await pluginHost.ReloadAsync();
}

app.Run();

// ------------------------------------------------------------------
// 本地函数
// ------------------------------------------------------------------

// 【为什么默认路径要"往上找仓库根"，而不是写死】
// 后端既可能从项目目录跑（dotnet run），也可能从编译输出目录跑，
// 两种情况下的相对路径含义不同。写死一个就有一半情况是错的。
// 往上找 slnx 是本机开发期最可靠的锚点。
static string ResolveDbPath(IConfiguration configuration)
{
    var configured = configuration["Data:DbPath"];
    if (!string.IsNullOrWhiteSpace(configured))
    {
        // 允许写 %LOCALAPPDATA% 这类占位符。
        // 为什么：打包给别人时不知道对方的用户名，
        // 库的位置只能写成"系统给我定的那个目录"，到这里再展开成真实路径。
        return Environment.ExpandEnvironmentVariables(configured);
    }

    // 没配 Data:DbPath 时，和 App 客户端读同一个默认位置（%LOCALAPPDATA%\DayManager），
    // 不再回退到仓库根 data\——否则 App 读 C 盘、Api 读 F 盘，数据分叉。
    var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    return Path.Combine(localAppData, "DayManager", "daymanager.db");
}

// ==================================================================
// 文件地图（2026-12-02 拆分）
//
// 本文件           —— 建 app、配服务、挂中间件、启动自检、调下面几个 Map*
// Program.Endpoints.Health.cs    —— /api/health
// Program.Endpoints.Ai.cs        —— /api/ai/chat、/api/ai/agent、/api/ai/proactive
// Program.Endpoints.Items.cs     —— /api/items*（给未来的手机端预留；App 目前直接读库）
// Program.Endpoints.Undo.cs      —— /api/undo*（AI 批次撤销）
// Program.Endpoints.Memory.cs    —— /api/memories*、/api/documents/extract-text
// Program.Helpers.cs             —— 请求文本 → 枚举这类翻译函数
//
// 以前十七个端点全堆在本文件里，改一个接口要在一堆别的接口中间找。
// ==================================================================
