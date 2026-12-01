using Microsoft.Maui.Graphics;

namespace DayManager.App.Drawables;

/// <summary>
/// 时间分配环图。
///
/// 【为什么不用现成图表库】
/// 为一张环图引第三方依赖不值得；这里只要画环形扇区 + 中心文字，
/// 用 GraphicsView 的 IDrawable 直接画，配色和环宽都能和原型完全对齐。
///
/// 【为什么不用 canvas.DrawArc】
/// WinUI 上实测 DrawArc 画不出来（弧被吞掉），而"环形扇区"本质是一个
/// 内外两圈点围成的多边形——自己算点、FillPath 填充，不依赖任何弧线 API，
/// 在任何平台都稳定。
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
        var outer = MathF.Min(dirtyRect.Width, dirtyRect.Height) / 2f - 2f;
        var inner = MathF.Max(0, outer - 14f);

        float total = 0;
        foreach (var s in Segments)
        {
            total += s.Value;
        }

        if (total <= 0)
        {
            total = 1;
        }

        var startDeg = -90f;
        foreach (var seg in Segments)
        {
            var sweep = 360f * (seg.Value / total);
            DrawRingSegment(canvas, cx, cy, outer, inner, startDeg, sweep, seg.Color);
            startDeg += sweep;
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

    /// <summary>用多边形近似一个环形扇区：外圈点顺时针走一遍，再沿内圈逆着走回来。</summary>
    private static void DrawRingSegment(
        ICanvas canvas, float cx, float cy, float outer, float inner, float startDeg, float sweepDeg, Color color)
    {
        if (sweepDeg <= 0.01f)
        {
            return;
        }

        const int steps = 48;
        var path = new PathF();

        for (var i = 0; i <= steps; i++)
        {
            var a = (startDeg + sweepDeg * i / steps) * MathF.PI / 180f;
            var x = cx + outer * MathF.Cos(a);
            var y = cy + outer * MathF.Sin(a);
            if (i == 0)
            {
                path.MoveTo(x, y);
            }
            else
            {
                path.LineTo(x, y);
            }
        }

        for (var i = steps; i >= 0; i--)
        {
            var a = (startDeg + sweepDeg * i / steps) * MathF.PI / 180f;
            path.LineTo(cx + inner * MathF.Cos(a), cy + inner * MathF.Sin(a));
        }

        path.Close();
        canvas.FillColor = color;
        canvas.FillPath(path);
    }
}
