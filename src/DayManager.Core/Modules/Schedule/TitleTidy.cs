using System;

namespace DayManager.Core.Modules.Schedule;

/// <summary>一条待整理的旧记录（标题超长）。</summary>
public sealed record TitleTidyItem(Guid Id, string Title, string? Notes);

/// <summary>AI 给出的一条「短标题 + 备注」建议。</summary>
public sealed record TitleTidyProposal(Guid Id, string Title, string? Notes);

/// <summary>
/// 「标题存量清理」的规则：哪些算太长、AI 给回来的建议哪些能收。
///
/// 【为什么要有这个类】
/// 12-12 真机走查里看到一条 32 字的标题占了整整三行——20 字规则只管住了新生成的，
/// 存量没人处理。修法是让 AI 批量拆成「短标题 + 备注」，但**必须逐条确认**，
/// 而且不能让它把信息截断丢了。
///
/// 所以"收不收"由代码说了算（不是模型说了算）：
/// - id 必须是这次发过去的那批；
/// - 新标题非空、≤ 20 字；
/// - 标题必须真的变了（没变就不必改）；
/// - **备注必须跟着变**——只把标题截短、细节没搬进备注 = 丢信息，拒收。
///
/// 纯函数，冒烟可以直接喂几组模型输出验证。
/// </summary>
public static class TitleTidy
{
    /// <summary>标题上限：和提示词里的「≤ 20 字」同一条规则。</summary>
    public const int MaxTitleLength = 20;

    /// <summary>一次最多扫多少条（再多一轮模型看不过来，也容易超 token）。</summary>
    public const int MaxBatch = 20;

    /// <summary>这条标题是不是超过上限了。</summary>
    public static bool IsTooLong(string? title) => (title?.Trim().Length ?? 0) > MaxTitleLength;

    /// <summary>
    /// 从模型返回的建议里挑出能用的。不合格的直接丢（宁可不改，也不能改丢信息）。
    /// </summary>
    public static List<TitleTidyProposal> Accept(
        IReadOnlyList<TitleTidyItem> originals,
        IEnumerable<TitleTidyProposal> proposals)
    {
        var byId = originals.ToDictionary(x => x.Id);
        var seen = new HashSet<Guid>();
        var result = new List<TitleTidyProposal>();

        foreach (var p in proposals)
        {
            // 不是这次发过去的 id、或同一个 id 给了两条 → 丢。
            if (!byId.TryGetValue(p.Id, out var original) || !seen.Add(p.Id))
            {
                continue;
            }

            var title = (p.Title ?? string.Empty).Trim();
            if (title.Length == 0 || title.Length > MaxTitleLength)
            {
                continue;
            }

            var oldTitle = original.Title.Trim();
            if (string.Equals(title, oldTitle, StringComparison.Ordinal))
            {
                continue;
            }

            // 新备注：没给就沿用原来的；给了就用新的（空白按没有算）。
            var notes = string.IsNullOrWhiteSpace(p.Notes) ? null : p.Notes.Trim();
            if (notes is null)
            {
                // 没有备注 = 细节没地方放。只截短标题是丢信息，不收。
                continue;
            }

            var oldNotes = string.IsNullOrWhiteSpace(original.Notes) ? null : original.Notes.Trim();
            if (string.Equals(notes, oldNotes, StringComparison.Ordinal))
            {
                continue;
            }

            // 【防"只把原标题删几个字、信息没了"】新标题 + 新备注合起来，
            // 不能比原来还短太多——至少得把原标题的大部分内容留住。
            // 允许一点的压缩（把"做一个"改成"做"），所以留 60% 的余量。
            var oldLen = NormalizeLength(oldTitle) + NormalizeLength(oldNotes);
            var newLen = NormalizeLength(title) + NormalizeLength(notes);
            if (oldLen > 0 && newLen < oldLen * 0.6)
            {
                continue;
            }

            result.Add(new TitleTidyProposal(original.Id, title, notes));
        }

        return result;
    }

    private static int NormalizeLength(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? 0
            : System.Text.RegularExpressions.Regex.Replace(text, @"\s+", string.Empty).Length;
}
