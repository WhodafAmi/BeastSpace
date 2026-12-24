using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace BeastSpace.UI;

/// <summary>Строки настроек: подпись, регулятор, точное значение.</summary>
public static class Ui
{
    public static readonly Brush Accent = Frozen(0x2D, 0x9C, 0xFF), Muted = Frozen(0x9A, 0xA4, 0xB2), Card = Frozen(0x23, 0x27, 0x2F),
        Back = Frozen(0x16, 0x19, 0x1F), Line = Frozen(0x3A, 0x41, 0x4D), Text = Frozen(0xEE, 0xF1, 0xF5), Warn = Frozen(0xFF, 0xB0, 0x3A);

    private static SolidColorBrush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    public static TextBlock Label(string text, double size = 13, bool bold = false, Brush? color = null) =>
        new() { Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = color ?? Text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

    public static Border Section(string title, params UIElement[] rows)
    {
        var panel = new StackPanel();
        var head = Label(title, 15, true);
        head.Margin = new Thickness(0, 0, 0, 10);
        panel.Children.Add(head);
        foreach (var r in rows) panel.Children.Add(r);
        return new Border { Background = Card, CornerRadius = new CornerRadius(10), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 12), Child = panel };
    }

    public static Grid Row(string label, UIElement control)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3), MinHeight = 32 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(Label(label, color: Muted));
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        return g;
    }

    public static Button Button(string text, Action click, bool accent = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6), MinHeight = 34 };
        if (accent) { b.Background = Accent; b.Foreground = Brushes.White; b.FontWeight = FontWeights.SemiBold; }
        b.Click += (_, _) => click();
        return b;
    }

    public static CheckBox Check(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 4, 0, 4) };
        c.Checked += (_, _) => set(true);
        c.Unchecked += (_, _) => set(false);
        return c;
    }

    public static ComboBox Combo<T>(IEnumerable<(T Value, string Title)> items, T selected, Action<T> set)
    {
        var list = items.ToList();
        var c = new ComboBox { ItemsSource = list.Select(i => i.Title).ToList(), MinHeight = 32, SelectedIndex = list.FindIndex(i => EqualityComparer<T>.Default.Equals(i.Value, selected)) };
        c.SelectionChanged += (_, _) => { if (c.SelectedIndex >= 0) set(list[c.SelectedIndex].Value); };
        return c;
    }

    public static WrapPanel Wrap(params UIElement[] items)
    {
        var w = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
        foreach (var i in items) w.Children.Add(i);
        return w;
    }

    public static TextBox Input(string text, Action<string> commit)
    {
        var t = new TextBox { Text = text, MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        t.LostFocus += (_, _) => commit(t.Text);
        t.KeyDown += (_, e) => { if (e.Key == Key.Enter) commit(t.Text); };
        return t;
    }
}

/// <summary>Ползунок с полем точного ввода.</summary>
public sealed class NumberRow : Grid
{
    private readonly Slider _slider;
    private readonly TextBox _box;
    private readonly string _format;
    private bool _updating;

    public NumberRow(string label, double min, double max, double step, double value, string unit, Action<double> set)
    {
        _format = step >= 1 ? "0" : step >= 0.1 ? "0.#" : "0.##";
        Margin = new Thickness(0, 3, 0, 3);
        foreach (double w in new[] { 190.0, -1, 74, 34 }) ColumnDefinitions.Add(new ColumnDefinition { Width = w < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w) });
        _slider = new Slider { Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), IsMoveToPointEnabled = true };
        _box = new TextBox { MinHeight = 30, MinWidth = 0, Padding = new Thickness(6, 4, 6, 4), VerticalContentAlignment = VerticalAlignment.Center };
        Children.Add(Ui.Label(label, color: Ui.Muted));
        var u = Ui.Label(unit, 12, color: Ui.Muted);
        u.Margin = new Thickness(6, 0, 0, 0);
        UIElement[] cells = [_slider, _box, u];
        for (int i = 0; i < cells.Length; i++) { SetColumn(cells[i], i + 1); Children.Add(cells[i]); }
        Show(value);
        _slider.ValueChanged += (_, e) =>
        {
            if (_updating) return;
            double v = Math.Round(Math.Round(e.NewValue / step) * step, 3);
            Show(v);
            set(v);
        };
        void Commit()
        {
            if (double.TryParse(_box.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v))
            {
                v = Math.Clamp(v, min, max);
                if (Math.Abs(v - _slider.Value) > 1e-6) { Show(v); set(v); return; }
            }
            Show(_slider.Value);
        }
        _box.LostFocus += (_, _) => Commit();
        _box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
    }

    public void Show(double value)
    {
        _updating = true;
        _slider.Value = value;
        _box.Text = value.ToString(_format, CultureInfo.InvariantCulture);
        _updating = false;
    }
}
