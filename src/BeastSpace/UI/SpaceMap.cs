using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BeastSpace.Core;

namespace BeastSpace.UI;

/// <summary>Карта пространства вокруг пользователя: экраны перетаскиваются мышью, рамка — текущий взгляд.</summary>
public sealed class SpaceMap : FrameworkElement
{
    private ScreenConfig? _dragged;
    private Point _grab;

    public IReadOnlyList<ScreenConfig> Screens { get; set; } = [];
    public ScreenConfig? Selected { get; set; }
    public (double Yaw, double Pitch)? Gaze { get; set; }
    public double FovHorizontal { get; set; } = 50;
    public event Action<ScreenConfig>? SelectionChanged;
    public SpaceSurface Surface { get; set; }
    public event Action<ScreenConfig>? Moved;
    /// <summary>Экран отпустили на новом месте.</summary>
    public event Action<ScreenConfig>? Dropped;

    public SpaceMap() { ClipToBounds = true; Focusable = true; }

    // Кольцо в 360° занимает всю ширину, если экраны стоят вокруг; иначе показываем переднюю половину крупнее.
    private double HalfYaw => Screens.Any(s => Math.Abs(s.Yaw) + s.AngularWidth / 2 > 95) ? 180 : 100;
    private double HalfHeight => Screens.Select(s => SpaceLayout.BoxOf(s, Surface)).Select(b => Math.Max(b.Top, -b.Bottom) + 4).Append(50).Max();
    private double Scale => _dragged is null ? _scale = Math.Min(ActualWidth / (HalfYaw * 2), ActualHeight / (HalfHeight * 2)) : _scale;
    private double _scale = 1;
    private bool _moved;
    private Point ToPoint(double yaw, double v) => new(ActualWidth / 2 + yaw * Scale, ActualHeight / 2 - v * Scale);

    private Rect RectOf(ScreenConfig s)
    {
        var b = SpaceLayout.BoxOf(s, Surface);
        double w = b.HalfU * 2 * Scale, h = (b.Up + b.Down) * Scale;
        var c = ToPoint(b.U, (b.Top + b.Bottom) / 2);
        return new Rect(c.X - w / 2, c.Y - h / 2, Math.Max(8, w), Math.Max(8, h));
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRoundedRectangle(Ui.Back, null, new Rect(RenderSize), 10, 10);
        var grid = new Pen(Ui.Line, 0.5);
        for (double y = -180; y <= 180; y += 30)
        {
            if (Math.Abs(y) > HalfYaw) continue;
            var p = ToPoint(y, 0);
            dc.DrawLine(grid, new Point(p.X, 0), new Point(p.X, ActualHeight));
            dc.DrawText(TextOf($"{y:0}°", 10, Ui.Muted), new Point(p.X + 3, ActualHeight - 16));
        }
        dc.DrawLine(grid, new Point(0, ActualHeight / 2), new Point(ActualWidth, ActualHeight / 2));

        for (int i = 0; i < Screens.Count; i++)
        {
            var s = Screens[i];
            var r = RectOf(s);
            bool selected = ReferenceEquals(s, Selected);
            dc.PushOpacity(s.Enabled ? 1 : 0.35);
            dc.DrawRoundedRectangle(selected ? new SolidColorBrush(Color.FromArgb(0x55, 0x2D, 0x9C, 0xFF)) : Ui.Card, new Pen(selected ? Ui.Accent : Ui.Muted, selected ? 2 : 1), r, 4, 4);
            var name = TextOf(s.Name, 12, Ui.Text, r.Width - 8);
            dc.DrawText(name, new Point(r.X + 6, r.Y + 4));
            if (r.Height > 40) dc.DrawText(TextOf(s.Source == ScreenSource.Window ? "окно" : s.Source == ScreenSource.Physical ? "физический" : $"{s.Width}×{s.Height}@{s.Hz}", 10, Ui.Muted, r.Width - 8), new Point(r.X + 6, r.Y + 20));
            dc.Pop();
        }
        var view = Gaze ?? (0, 0);
        double fw = FovHorizontal * Scale, fh = fw * 10 / 16;
        var g = ToPoint(Math.IEEERemainder(view.Yaw, 360), SpaceLayout.ToV(view.Pitch, Surface));
        dc.DrawRoundedRectangle(null, new Pen(Ui.Warn, 1.2) { DashStyle = DashStyles.Dash }, new Rect(g.X - fw / 2, g.Y - fh / 2, fw, fh), 3, 3);
    }

    private FormattedText TextOf(string text, double size, Brush brush, double maxWidth = 200) =>
        new(text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { MaxTextWidth = Math.Max(1, maxWidth), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        var hit = Screens.Reverse().FirstOrDefault(s => RectOf(s).Contains(p));
        if (hit is null) return;
        Selected = hit;
        _dragged = hit;
        var c = ToPoint(hit.Yaw, SpaceLayout.ToV(hit.Pitch, Surface));
        _grab = new Point(p.X - c.X, p.Y - c.Y);
        CaptureMouse();
        SelectionChanged?.Invoke(hit);
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragged is null) return;
        var p = e.GetPosition(this);
        double max = SpaceLayout.MaxPitch(Surface);
        _dragged.Yaw = Math.Round(Math.Clamp((p.X - _grab.X - ActualWidth / 2) / Scale, -180, 180), 1);
        _dragged.Pitch = Math.Round(Math.Clamp(SpaceLayout.ToPitch((ActualHeight / 2 - p.Y + _grab.Y) / Scale, Surface), -max, max), 1);
        // Экраны твёрдые: соседний отодвигает перетаскиваемый и притягивает его край. Alt отключает это.
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) SpaceLayout.Resolve(_dragged, Screens, Surface);
        _moved = true;
        Moved?.Invoke(_dragged);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { ReleaseMouseCapture(); }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_dragged is not { } s) return;
        _dragged = null;
        if (_moved) Dropped?.Invoke(s);
        _moved = false;
        InvalidateVisual();
    }
}
