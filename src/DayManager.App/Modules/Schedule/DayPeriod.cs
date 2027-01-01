namespace DayManager.App.Modules.Schedule;

// A human-readable line in the existing Notes field also travels through
// chat tools, recurring instances, snapshots and exports without a fake start time.
internal static class DayPeriod
{
    public static readonly string[] Choices = ["当天即可", "上午", "中午", "下午", "傍晚", "晚上", "课后", "具体时间"];
    private const string Prefix = "时段：";

    public static string? Read(string? notes)
    {
        if (notes?.StartsWith(Prefix, StringComparison.Ordinal) != true) return null;
        var value = notes.Split('\n', 2)[0][Prefix.Length..].Trim();
        var index = Array.IndexOf(Choices, value);
        return index > 0 && index < Choices.Length - 1 ? value : null;
    }

    public static string WithoutPeriod(string? notes) =>
        Read(notes) is null ? notes ?? "" : notes!.Split('\n', 2).ElementAtOrDefault(1) ?? "";

    public static string Write(string? notes, int index) =>
        index > 0 && index < Choices.Length - 1
            ? $"{Prefix}{Choices[index]}\n{notes}".TrimEnd() : notes ?? "";
}
