using Microsoft.Maui.Graphics;

namespace DayManager.App.Drawables;

/// <summary>
/// 时间分配环图。
///
/// 【为什么不用现成图表库】
/// 为一张环图引第三方依赖不值得；这里只要画几段圆弧 + 中心文字，
/// 用 GraphicsView 的 IDrawable 直接画，配色和环宽都能和原型完全对齐。
///
/// 数据先走示例（工作/学习/娱乐/其他）；接真实分类时改 Segments 即可。
/// </summary>
public class DonutChartDrawable : IDrawable
{
    public IReadOnlyList<(Color Color, float Value)> Segments { get; set; } = new[]
    {
        (Color.FromArgb("#3F6FB5"), 40f),
        (Color.FromArgb("#7BA7D9"), 25f),
        (Color.FromArgb("#E3A857"), 20f),
        (Color.FromArgb("#C9D2DC"), 15f),
    };

    public string CenterText { get; set; } = "2:58";

    public string CenterSubText { get; set; } = "总计";

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        var cx = dirtyRect.Center.X;
        var cy = dirtyRect.Center.Y;
        var radius = MathF.Min(dirtyRect.Width, dirtyRect.Height) / 2f - 10f;
        const float thickness = 14f;

        float total = 0;
        foreach (var s in Segments)
        {
            total += s.Value;
        }

        if (total <= 0)
        {
            total = 1;
        }

        var startAngle = -90f;
        foreach (var seg in Segments)
        {
            var sweep = 360f * (seg.Value / total);
            canvas.StrokeColor = seg.Color;
            canvas.StrokeSize = thickness;
            canvas.DrawArc(cx - radius, cy - radius, radius * 2, radius * 2, startAngle, startAngle + sweep, false, false);
            startAngle += sweep;
        }

        canvas.FontColor = Color.FromArgb("#212121");
        canvas.FontSize = 20;
        canvas.Font = Microsoft.Maui.Graphics.Font.DefaultBold;
        canvas.DrawString(CenterText, cx - 45, cy - 16, 90, 22, HorizontalAlignment.Center, VerticalAlignment.Center);

        canvas.FontSize = 10;
        canvas.Font = Microsoft.Maui.Graphics.Font.Default;
        canvas.FontColor = Color.FromArgb("#8A8A8A");
        canvas.DrawString(CenterSubText, cx - 45, cy + 4, 90, 14, HorizontalAlignment.Center, VerticalAlignment.Center);
    }
}
