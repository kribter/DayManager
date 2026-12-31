namespace DayManager.App.Modules.Achievements;

/// <summary>
/// 成就凭证的本地存放。
///
/// 【为什么原图要复制到本地，而不是只存用户选的那个路径】
/// 他选的可能是"下载/临时文件"里的图、U 盘里的图、甚至聊天软件缓存里的图——
/// 那些地方会被清理、会拔掉、会过期。展柜的意义是"三年后还能翻出来看"，
/// 所以必须把原图复制进自己的目录，存下来的路径才是稳定的。
///
/// 【为什么不进数据库】
/// 库要每天备份、要能导出成文本。图片塞进 SQLite 会让备份从几 MB 涨到几十 MB，
/// 而备份的价值在于"多留几份"，不是"什么都装"。
/// </summary>
public sealed class AchievementAttachmentService
{
    /// <summary>单张凭证的大小上限（10 MB）。超过就拒收并说清原因。</summary>
    public const long MaxBytes = 10 * 1024 * 1024;

    private readonly string _dbPath;

    public AchievementAttachmentService(string dbPath)
    {
        _dbPath = dbPath;
    }

    /// <summary>凭证目录：和数据库放一起（换机器时一起搬）。</summary>
    public string Directory =>
        Path.Combine(Path.GetDirectoryName(_dbPath) ?? ".", "achievements");

    /// <summary>
    /// 让用户挑一张图，复制进来，返回新路径。取消 / 太大 / 读取失败时返回 null。
    /// </summary>
    public async Task<string?> PickAndStoreAsync(Guid achievementId)
    {
        var picked = await FilePicker.Default.PickAsync(new PickOptions
        {
            PickerTitle = "选一张凭证（证书截图、成绩单…）",
            FileTypes = FilePickerFileType.Images
        });

        if (picked is null)
        {
            return null;
        }

        await using var source = await picked.OpenReadAsync();

        if (source.CanSeek && source.Length > MaxBytes)
        {
            return null;
        }

        System.IO.Directory.CreateDirectory(Directory);

        var ext = Path.GetExtension(picked.FileName);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".png";
        }

        var target = Path.Combine(Directory, $"{achievementId:N}{ext}");

        // 同名先删：换凭证时不该留下两张、也不该因为覆盖失败而写入半个文件。
        if (File.Exists(target))
        {
            File.Delete(target);
        }

        await using (var dest = File.Create(target))
        {
            await source.CopyToAsync(dest);
        }

        // 复制完再看一次大小：有些文件流不支持 Seek，只能落盘后判断。
        if (new FileInfo(target).Length > MaxBytes)
        {
            try { File.Delete(target); } catch { }
            return null;
        }

        return target;
    }

    /// <summary>用系统默认程序打开凭证。</summary>
    public Task OpenAsync(string path) =>
        Launcher.Default.OpenAsync(new OpenFileRequest(Path.GetFileName(path), new ReadOnlyFile(path)));

    /// <summary>删掉本地凭证文件（删成就时顺手清）。文件不在也无所谓。</summary>
    public void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 删不掉就留着：一个孤儿图片比"删成就时抛异常"好得多。
        }
    }
}
