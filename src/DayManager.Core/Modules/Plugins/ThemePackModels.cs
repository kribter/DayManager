using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DayManager.Core.Modules.Plugins;

/// <summary>L3 外观主题包（theme.json）视觉 Token 契约。</summary>
public sealed class ThemeTokens
{
    [JsonPropertyName("page_bg")]
    public string? PageBg { get; set; }

    [JsonPropertyName("card_bg")]
    public string? CardBg { get; set; }

    [JsonPropertyName("divider")]
    public string? Divider { get; set; }

    [JsonPropertyName("primary")]
    public string? Primary { get; set; }

    [JsonPropertyName("secondary_accent")]
    public string? SecondaryAccent { get; set; }

    [JsonPropertyName("ddl_warning")]
    public string? DdlWarning { get; set; }

    [JsonPropertyName("text_primary")]
    public string? TextPrimary { get; set; }

    [JsonPropertyName("text_muted")]
    public string? TextMuted { get; set; }

    [JsonPropertyName("corner_radius")]
    public double? CornerRadius { get; set; }

    [JsonPropertyName("font_scale")]
    public double? FontScale { get; set; }

    [JsonPropertyName("chat_bg")]
    public string? ChatBg { get; set; }
}

/// <summary>L3 主题包清单（themes/&lt;theme-id&gt;/theme.json）。</summary>
public sealed class ThemePackManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("author")]
    public string? Author { get; set; }

    [JsonPropertyName("tokens")]
    public ThemeTokens? Tokens { get; set; }
}

public sealed record ThemePackValidationResult(
    bool Valid,
    ThemePackManifest? Pack,
    List<string> Errors);

/// <summary>
/// L3 主题包校验器（Phase 2 · P2-4）：
/// 1) 畸形 JSON / 非法色号自动降级回默认主题，绝不闪退；
/// 2) 守住 L4 禁区：禁止透明化/隐藏文字或按钮，强制正文与背景对比度 ≥ 3.0。
/// </summary>
public static class ThemePackValidator
{
    private static readonly Regex Hex6Regex = new(@"^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);
    public const double MinContrastRatio = 3.0;

    public static ThemePackValidationResult ValidateJson(string json)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            errors.Add("theme.json 为空。");
            return new ThemePackValidationResult(false, null, errors);
        }

        ThemePackManifest? pack;
        try
        {
            pack = JsonSerializer.Deserialize<ThemePackManifest>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch (JsonException ex)
        {
            errors.Add($"theme.json 格式非法：{ex.Message}");
            return new ThemePackValidationResult(false, null, errors);
        }

        if (pack is null || string.IsNullOrWhiteSpace(pack.Id) || string.IsNullOrWhiteSpace(pack.Name) || pack.Tokens is null)
        {
            errors.Add("theme.json 缺少 id / name / tokens。");
            return new ThemePackValidationResult(false, null, errors);
        }

        var t = pack.Tokens;
        ValidateColor("page_bg", t.PageBg, errors);
        ValidateColor("card_bg", t.CardBg, errors);
        ValidateColor("divider", t.Divider, errors);
        ValidateColor("primary", t.Primary, errors);
        ValidateColor("secondary_accent", t.SecondaryAccent, errors);
        ValidateColor("ddl_warning", t.DdlWarning, errors);
        ValidateColor("text_primary", t.TextPrimary, errors);
        ValidateColor("text_muted", t.TextMuted, errors);
        ValidateColor("chat_bg", t.ChatBg, errors);

        if (t.CornerRadius is < 0 or > 32)
        {
            errors.Add("corner_radius 超出安全范围（0–32）。");
        }

        if (t.FontScale is < 0.8 or > 1.5)
        {
            errors.Add("font_scale 超出安全范围（0.8–1.5）。");
        }

        // L4 禁区保护：检查正文与底色/卡片底色的最低对比度，防止恶意主题把文字/确认按钮藏起来
        if (errors.Count == 0 && !string.IsNullOrWhiteSpace(t.TextPrimary))
        {
            var bg = t.CardBg ?? t.PageBg ?? "#FFFFFF";
            var ratio = ComputeContrastRatio(t.TextPrimary, bg);
            if (ratio < MinContrastRatio)
            {
                errors.Add($"L4 对比度保护拦截：text_primary({t.TextPrimary}) 与底色({bg}) 对比度仅 {ratio:F2}（需 ≥ {MinContrastRatio:F1}）。");
            }
        }

        return new ThemePackValidationResult(errors.Count == 0, errors.Count == 0 ? pack : null, errors);
    }

    private static void ValidateColor(string name, string? hex, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        // 严格只接受不透明 6 位 #RRGGBB（禁止 8 位 #00xxxxxx 透明隐藏元素）
        if (!Hex6Regex.IsMatch(hex.Trim()))
        {
            errors.Add($"色值 {name}「{hex}」不合法（仅允许不透明 6 位 #RRGGBB）。");
        }
    }

    public static double ComputeContrastRatio(string hexA, string hexB)
    {
        var l1 = RelativeLuminance(hexA);
        var l2 = RelativeLuminance(hexB);
        var light = Math.Max(l1, l2);
        var dark = Math.Min(l1, l2);
        return (light + 0.05) / (dark + 0.05);
    }

    private static double RelativeLuminance(string hex)
    {
        var clean = hex.Trim().TrimStart('#');
        var r = int.Parse(clean[..2], NumberStyles.HexNumber) / 255.0;
        var g = int.Parse(clean.Substring(2, 2), NumberStyles.HexNumber) / 255.0;
        var b = int.Parse(clean.Substring(4, 2), NumberStyles.HexNumber) / 255.0;

        static double Linear(double c) => c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }
}
