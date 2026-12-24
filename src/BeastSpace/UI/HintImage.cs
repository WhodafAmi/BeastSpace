using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BeastSpace.Rendering;

namespace BeastSpace.UI;

/// <summary>Рисует подсказку для показа в очках: первая строка крупнее.</summary>
public static class HintImage
{
    public static FrameImage Draw(string text)
    {
        var panel = new StackPanel { Margin = new Thickness(30, 16, 30, 18) };
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
            panel.Children.Add(new TextBlock { Text = lines[i], FontFamily = new FontFamily("Segoe UI"), FontSize = i == 0 ? 34 : 24, FontWeight = i == 0 ? FontWeights.SemiBold : FontWeights.Normal, Foreground = i == 0 ? Ui.Text : Ui.Muted, HorizontalAlignment = HorizontalAlignment.Center });
        var card = new Border { Background = Ui.Card, BorderBrush = Ui.Accent, BorderThickness = new Thickness(2), Child = panel };
        card.Measure(new Size(1700, 400));
        card.Arrange(new Rect(card.DesiredSize));
        int w = Math.Max(8, (int)Math.Ceiling(card.ActualWidth)), h = Math.Max(8, (int)Math.Ceiling(card.ActualHeight));
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(card);
        var pixels = new byte[w * h * 4];
        bitmap.CopyPixels(pixels, w * 4, 0);
        return new FrameImage(w, h, pixels);
    }
}
