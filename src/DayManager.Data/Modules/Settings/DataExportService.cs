using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DayManager.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Data.Modules.Settings;

/// <summary>一次导出的结果。</summary>
/// <param name="Directory">导出目录。</param>
/// <param name="Files">写了几个文件。</param>
/// <param name="Rows">一共多少行数据（不含表头）。</param>
public sealed record ExportResult(string Directory, int Files, int Rows);

/// <summary>
/// 把库里的东西导成 CSV，放进一个按时间命名的目录。
///
/// 【为什么要有导出，明明已经有备份了】
/// 备份回答的是"哪天坏了能退回去"，导出回答的是"我这一年到底怎么过的"。
/// 前者是二进制快照，只有程序自己能读；后者要能直接丢进 Excel / Python。
/// 数据全是自己产生的，就该能自己拿走——这是这类软件该有的底线。
///
/// 【为什么是 CSV 而不是 JSON】
/// 说"外部分析"，真正的动作几乎都是扔进表格里排序、透视、画图。
/// JSON 要多写一步转换才能到那一步，而这一步就是很多人放弃的地方。
/// 一个表一个文件，列名就是字段名，打开就能用。
///
/// 【为什么带 BOM】
/// 不带 BOM 的 UTF-8 CSV 在中文 Windows 的 Excel 里会按 GBK 解释，
/// 中文全变乱码——这个坑几乎所有"导出 CSV"的功能都踩过。
/// BOM 让 Excel 认出编码，代价是别的工具要跳过前三个字节（标准做法都支持）。
/// </summary>
public sealed class DataExportService
{
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly string _dbPath;

    public DataExportService(IDbContextFactory<AppDbContext> factory, string dbPath)
    {
        _factory = factory;
        _dbPath = dbPath;
    }

    /// <summary>导出根目录。和备份放在一起（数据旁边），换机器时一起搬走。</summary>
    public string BaseDirectory =>
        Path.Combine(Path.GetDirectoryName(_dbPath) ?? ".", "exports");

    /// <summary>导出一次。目录名带时间戳，不会覆盖上一次。</summary>
    public async Task<ExportResult> ExportAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var dir = Path.Combine(BaseDirectory, $"export-{now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(dir);

        await using var db = await _factory.CreateDbContextAsync(ct);

        var files = 0;
        var rows = 0;

        // ---- 日程 ----
        var items = await db.Items.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync(ct);
        rows += await WriteAsync(dir, "items.csv", new[]
        {
            "id", "title", "kind", "shape", "status", "completionMode", "verdictMode",
            "startAt", "endAt", "dueAt", "isAllDay", "startedAt", "completedAt",
            "abandonedAt", "skippedAt", "skipReason", "skipCount",
            "estimateMinutes", "actualMinutes", "autoStoppedAt",
            "minimalStep", "notes", "tags", "priority", "rrule",
            "projectId", "parentTaskId", "createdAt", "updatedAt", "deletedAt"
        }, items.Select(x => new[]
        {
            S(x.Id), x.Title, S(x.Kind), S(x.Shape), S(x.Status), S(x.CompletionMode), S(x.VerdictMode),
            Time(x.StartAt), Time(x.EndAt), Time(x.DueAt), S(x.IsAllDay), Time(x.StartedAt), Time(x.CompletedAt),
            Time(x.AbandonedAt), Time(x.SkippedAt), x.SkipReason, S(x.SkipCount),
            S(x.EstimateMinutes), S(x.ActualMinutes), Time(x.AutoStoppedAt),
            x.MinimalStep, x.Notes, x.Tags, S(x.Priority), x.RRule,
            S(x.ProjectId), S(x.ParentTaskId), Time(x.CreatedAt), Time(x.UpdatedAt), Time(x.DeletedAt)
        }));
        files++;

        // ---- 项目 ----
        var projects = await db.Projects.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync(ct);
        rows += await WriteAsync(dir, "projects.csv", new[]
        {
            "id", "name", "description", "color", "targetDate", "status",
            "createdAt", "updatedAt", "deletedAt"
        }, projects.Select(x => new[]
        {
            S(x.Id), x.Name, x.Description, x.Color, Time(x.TargetDate), S(x.Status),
            Time(x.CreatedAt), Time(x.UpdatedAt), Time(x.DeletedAt)
        }));
        files++;

        // ---- 承诺 ----
        var promises = await db.Promises.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync(ct);
        rows += await WriteAsync(dir, "promises.csv", new[]
        {
            "id", "content", "dueAt", "status", "source", "relatedItemId",
            "createdAt", "updatedAt", "deletedAt"
        }, promises.Select(x => new[]
        {
            S(x.Id), x.Content, Time(x.DueAt), S(x.Status), x.Source, S(x.RelatedItemId),
            Time(x.CreatedAt), Time(x.UpdatedAt), Time(x.DeletedAt)
        }));
        files++;

        // ---- AI 记下的事实 ----
        var memories = await db.AiMemories.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync(ct);
        rows += await WriteAsync(dir, "memories.csv", new[]
        {
            "id", "content", "reason", "relatedItemId",
            "createdAt", "updatedAt", "deletedAt"
        }, memories.Select(x => new[]
        {
            S(x.Id), x.Content, x.Reason, S(x.RelatedItemId),
            Time(x.CreatedAt), Time(x.UpdatedAt), Time(x.DeletedAt)
        }));
        files++;

        // ---- 计时段（最有用的一张：几点到几点在做什么） ----
        var segments = await db.WorkSegments.AsNoTracking().OrderBy(x => x.StartAt).ToListAsync(ct);
        rows += await WriteAsync(dir, "work_segments.csv", new[]
        {
            "itemId", "startAt", "endAt", "minutes", "createdAt", "deletedAt"
        }, segments.Select(x => new[]
        {
            S(x.ItemId), Time(x.StartAt), Time(x.EndAt),
            S(x.EndAt is { } end ? (int)Math.Round((end - x.StartAt).TotalMinutes) : (int?)null),
            Time(x.CreatedAt), Time(x.DeletedAt)
        }));
        files++;

        // ---- 设备使用（时间账的原料） ----
        var usage = await db.UsageSessions.AsNoTracking().OrderBy(x => x.StartAt).ToListAsync(ct);
        rows += await WriteAsync(dir, "usage_sessions.csv", new[]
        {
            "appId", "appName", "windowTitle", "platform", "isEntertainment",
            "startAt", "endAt", "durationSeconds", "createdAt"
        }, usage.Select(x => new[]
        {
            x.AppId, x.AppName, x.WindowTitle, S(x.Platform), S(x.IsEntertainment),
            Time(x.StartAt), Time(x.EndAt), S(x.DurationSeconds), Time(x.CreatedAt)
        }));
        files++;

        // ---- WP6：足迹 + 完整可读 Markdown + JSON + ZIP 一键备份包 ----
        var achievements = await db.Achievements.AsNoTracking()
            .Where(x => x.DeletedAt == null)
            .OrderByDescending(x => x.AchievedAt)
            .ToListAsync(ct);

        var jsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var bundle = new
        {
            exportedAt = now.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            items = items.Select(x => new { x.Id, x.Title, status = x.Status.ToString(), period = x.TimePeriod.ToString(), startAt = Time(x.StartAt), dueAt = Time(x.DueAt), x.EstimateMinutes, x.ActualMinutes, x.Notes }),
            goals = projects.Select(x => new { x.Id, x.Name, x.Description, status = x.Status.ToString(), targetDate = Time(x.TargetDate), x.GoalMilestonesJson, x.GoalNextStepJson }),
            memories = memories.Select(x => new { x.Id, x.Content, category = x.Category.ToString(), lifecycle = x.Lifecycle.ToString(), x.Reason, createdAt = Time(x.CreatedAt) }),
            promises = promises.Select(x => new { x.Id, x.Content, x.TriggerRule, x.ActionRule, x.BoundaryRule, urgency = x.Urgency.ToString(), x.IsSilenced, dueAt = Time(x.DueAt) }),
            footprints = achievements.Select(x => new { x.Id, x.Title, source = x.Source.ToString(), category = x.Category.ToString(), x.Topic, x.Note, achievedAt = Time(x.AchievedAt) })
        };
        var jsonPath = Path.Combine(dir, "daymanager-backup.json");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(bundle, jsonOpts), new UTF8Encoding(false), ct);
        files++;

        var md = new StringBuilder();
        md.AppendLine($"# DayManager 数据可读备份（{now.ToLocalTime():yyyy-MM-dd HH:mm}）");
        md.AppendLine();
        md.AppendLine($"## 日程（{items.Count} 条）");
        foreach (var it in items)
            md.AppendLine($"- [{it.Status}] {it.Title}（开始：{Time(it.StartAt)} / 截止：{Time(it.DueAt)}）");
        md.AppendLine();
        md.AppendLine($"## 目标（{projects.Count} 条）");
        foreach (var p in projects)
            md.AppendLine($"- [{p.Status}] {p.Name}：{p.Description}");
        md.AppendLine();
        md.AppendLine($"## 记忆（{memories.Count} 条）");
        foreach (var m in memories)
            md.AppendLine($"- [{m.CategoryLabel}/{m.LifecycleLabel}] {m.Content}（{m.CreatedText}）");
        md.AppendLine();
        md.AppendLine($"## 约定（{promises.Count} 条）");
        foreach (var pr in promises)
            md.AppendLine($"- [{pr.StateLabel}] {pr.Content}（触发：{pr.TriggerRule} / 动作：{pr.ActionRule}）");
        md.AppendLine();
        md.AppendLine($"## 足迹（{achievements.Count} 条）");
        foreach (var a in achievements)
            md.AppendLine($"- [{a.AchievedAt.LocalDateTime:yyyy-MM-dd}]{(a.IsAiGenerated ? " [AI]" : "")} {a.Title} {a.Note}");

        var mdPath = Path.Combine(dir, "daymanager-readable.md");
        await File.WriteAllTextAsync(mdPath, md.ToString(), new UTF8Encoding(false), ct);
        files++;

        // 打包为完整 ZIP 压缩包（放在导出目录同级或内部，避免打包自身循环引用）
        var zipTemp = Path.Combine(BaseDirectory, $"export-{now:yyyyMMdd-HHmmss}.zip");
        if (File.Exists(zipTemp)) File.Delete(zipTemp);
        ZipFile.CreateFromDirectory(dir, zipTemp, CompressionLevel.Optimal, includeBaseDirectory: false);
        var zipTarget = Path.Combine(dir, "daymanager-backup.zip");
        File.Move(zipTemp, zipTarget, overwrite: true);
        files++;

        return new ExportResult(dir, files, rows + achievements.Count);
    }

    /// <summary>时间一律转本地时区再写：导出来给人看的东西，"差 8 小时"没有任何解释余地。</summary>
    private static string Time(DateTimeOffset? value) =>
        value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty;

    private static string S<T>(T value) => value switch
    {
        null => string.Empty,
        bool b => b ? "1" : "0",
        DateTimeOffset d => Time(d),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static async Task<int> WriteAsync(
        string dir,
        string fileName,
        IReadOnlyList<string> header,
        // 有些列本来就是可空的（备注、窗口标题），所以元素是 string? 而不是 string。
        IEnumerable<string?[]> rows)
    {
        var path = Path.Combine(dir, fileName);
        var count = 0;

        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        await writer.WriteLineAsync(string.Join(',', header.Select(Escape)));

        foreach (var row in rows)
        {
            await writer.WriteLineAsync(string.Join(',', row.Select(Escape)));
            count++;
        }

        return count;
    }

    /// <summary>
    /// CSV 转义。
    ///
    /// 【为什么非做不可】用户写的标题、备注里一定有逗号、引号和换行。
    /// 不转义的话，一行数据会被拆成两列，整张表的列全部错位——
    /// 而这不会报错，只会让人分析出错误的结论。
    /// </summary>
    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var needsQuote = value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0;
        if (!needsQuote)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
