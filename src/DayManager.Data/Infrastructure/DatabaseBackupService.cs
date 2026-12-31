using Microsoft.Data.Sqlite;

namespace DayManager.Data.Infrastructure;

/// <summary>
/// 每天把数据库复制一份（保留最近 7 份）。
///
/// 【为什么这件事必须有，而且优先级不低】
/// 整个软件的全部资产就是一个 daymanager.db：几百小时的时间账、
/// 所有日程和承诺、AI 记下的关于你的每一条事实。它没有服务器端副本，
/// 没有同步，没有回收站——删掉、磁盘坏一次、迁移写坏一次，就真的没了。
/// 这种"一份数据、零冗余"的结构，防护成本最低的做法就是每天留一份快照。
///
/// 【为什么用 SQLite 的备份接口，而不是 File.Copy】
/// 库开着 WAL，正在跑的采集器每 5 秒写一次。直接拷主文件会拷到一个
/// "写了一半"的状态（新数据还在 -wal 里没合并），恢复出来可能是空库或坏库——
/// 而备份最怕的正是"看起来有文件、其实不能用"。
/// BackupDatabase 是 SQLite 自己的在线备份：它在页级拿一致快照，
/// 写的人可以继续写，导出来的是一份能直接打开的完整库。
///
/// 【为什么保留 7 份而不是无限留】
/// 无限留的结果是目录越来越大、每次挑哪份恢复要翻半天，最后没人敢删也懒得看。
/// 7 份足够覆盖"这周改坏了什么"这件事；更久远的价值应该靠导出成文本，
/// 而不是靠堆二进制副本。
/// </summary>
public sealed class DatabaseBackupService
{
    /// <summary>留几份。</summary>
    public const int KeepCount = 7;

    /// <summary>备份文件名前缀。挑旧文件时靠它认，避免误删目录里别的东西。</summary>
    private const string FilePrefix = "daymanager-";

    private readonly string _dbPath;

    public DatabaseBackupService(string dbPath)
    {
        _dbPath = dbPath;
    }

    /// <summary>备份目录。和数据库放在一起：备份跟着数据走，换机器时一起搬。</summary>
    public string BackupDirectory =>
        Path.Combine(Path.GetDirectoryName(_dbPath) ?? ".", "backups");

    /// <summary>
    /// 今天还没备份过就备份一份。
    /// </summary>
    /// <returns>这次新建的备份文件路径；今天已经备份过（或库还不存在）时返回 null。</returns>
    public string? BackupIfNeeded(DateTimeOffset now)
    {
        if (!File.Exists(_dbPath))
        {
            return null;
        }

        Directory.CreateDirectory(BackupDirectory);

        // 一天一份，用日期当文件名：既能一眼看出是哪天的，重复调用也不会多出文件。
        var target = Path.Combine(BackupDirectory, $"{FilePrefix}{now:yyyyMMdd}.db");

        if (File.Exists(target))
        {
            return null;
        }

        BackupTo(target);
        PruneOld();

        return target;
    }

    /// <summary>立刻备份一份到指定路径（用户点「现在备份」时用，不受"一天一份"限制）。</summary>
    public void BackupNow(string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? ".");
        BackupTo(targetPath);
    }

    private void BackupTo(string target)
    {
        // 先删旧的同名文件：BackupDatabase 要求目标库是空的，覆盖会报错。
        if (File.Exists(target))
        {
            File.Delete(target);
        }

        using var source = new SqliteConnection($"Data Source={_dbPath}");
        source.Open();

        using var dest = new SqliteConnection($"Data Source={target}");
        dest.Open();

        source.BackupDatabase(dest);
    }

    /// <summary>只留最近的 <see cref="KeepCount"/> 份。</summary>
    private void PruneOld()
    {
        var files = Directory.GetFiles(BackupDirectory, $"{FilePrefix}*.db")
            .OrderByDescending(x => x, StringComparer.Ordinal)
            .ToList();

        foreach (var stale in files.Skip(KeepCount))
        {
            try
            {
                File.Delete(stale);
            }
            catch
            {
                // 删不掉（被占用、权限不足）不影响本次备份已经成功这件事：
                // 大不了下次再多删一次。
            }
        }
    }
}
