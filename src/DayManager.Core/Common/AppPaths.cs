namespace DayManager.Core.Common;

/// <summary>
/// 全仓统一的运行目录解析与目录复制工具（Core 零依赖纯 IO 辅助）：
/// 1) 优先尊重隔离环境变量 DAYMANAGER_DATA_DIR；
/// 2) 其次从 BaseDirectory 向上探测仓库根目录或同名子目录；
/// 3) 最后回退到 %LOCALAPPDATA%\DayManager\&lt;folderName&gt;。
/// </summary>
public static class AppPaths
{
    public const string DataDirEnvVar = "DAYMANAGER_DATA_DIR";

    public static string ResolveRoot(string folderName)
    {
        var cleanFolder = (folderName ?? string.Empty).Trim();
        var envDir = Environment.GetEnvironmentVariable(DataDirEnvVar);
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.Combine(envDir.Trim(), cleanFolder);
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, cleanFolder);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            if (File.Exists(Path.Combine(dir.FullName, "DayManager.slnx")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayManager",
            cleanFolder);
    }

    public static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }
    }
}
