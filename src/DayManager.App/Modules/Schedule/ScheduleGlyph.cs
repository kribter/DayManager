namespace DayManager.App.Modules.Schedule;

public enum ScheduleMark { Completion, Previous, Next, More, Edit }

// 绘图层与按钮共用同一个布局格。按钮处理键盘、鼠标和读屏，图形按实际尺寸居中。
public sealed class ScheduleGlyph : GraphicsView, IDrawable
{
    public static readonly BindableProperty DoneProperty = BindableProperty.Create(
        nameof(Done), typeof(bool), typeof(ScheduleGlyph), false,
        propertyChanged: Redraw);

    public static readonly BindableProperty InkProperty = BindableProperty.Create(
        nameof(Ink), typeof(Color), typeof(ScheduleGlyph), Colors.SlateGray,
        propertyChanged: Redraw);

    public bool Done
    {
        get => (bool)GetValue(DoneProperty);
        set => SetValue(DoneProperty, value);
    }

    public Color Ink
    {
        get => (Color)GetValue(InkProperty);
        set => SetValue(InkProperty, value);
    }

    public ScheduleMark Mark { get; set; }

    public ScheduleGlyph()
    {
        InputTransparent = true;
        Drawable = this;
        this.SetAppThemeColor(InkProperty, Color.FromArgb("#607598"), Color.FromArgb("#ADBFDE"));
    }

    private static void Redraw(BindableObject view, object oldValue, object newValue) =>
        ((ScheduleGlyph)view).Invalidate();

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        canvas.SaveState();
        canvas.Translate(dirtyRect.Center.X, dirtyRect.Center.Y);
        canvas.StrokeColor = Ink;
        canvas.FillColor = Ink;
        canvas.StrokeSize = 1.6f;
        canvas.StrokeLineCap = LineCap.Round;
        canvas.StrokeLineJoin = LineJoin.Round;
        switch (Mark)
        {
            case ScheduleMark.Completion when Done:
                canvas.FillColor = Color.FromArgb("#12836E");
                canvas.FillCircle(0, 0, 9);
                canvas.StrokeColor = Colors.White;
                canvas.DrawLine(-4, 0, -1, 3);
                canvas.DrawLine(-1, 3, 4, -3);
                break;
            case ScheduleMark.Completion:
                canvas.DrawCircle(0, 0, 8.4f);
                break;
            case ScheduleMark.Previous:
            case ScheduleMark.Next:
                var x = Mark == ScheduleMark.Next ? 2.5f : -2.5f;
                canvas.DrawLine(-x, -5, x, 0);
                canvas.DrawLine(x, 0, -x, 5);
                break;
            case ScheduleMark.More:
                for (var i = -1; i <= 1; i++) canvas.FillCircle(i * 5, 0, 1.25f);
                break;
            case ScheduleMark.Edit:
                canvas.StrokeSize = 1.25f;
                var pencil = new PathF();
                pencil.MoveTo(-6, 6);
                pencil.LineTo(-5, 2);
                pencil.LineTo(3, -6);
                pencil.LineTo(6, -3);
                pencil.LineTo(-2, 5);
                pencil.Close();
                canvas.DrawPath(pencil);
                canvas.DrawLine(1, -4, 4, -1);
                break;
        }
        canvas.RestoreState();
    }
}
