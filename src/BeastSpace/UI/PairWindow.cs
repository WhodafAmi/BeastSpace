using System.Windows;
using System.Windows.Controls;
using BeastSpace.Bridge;

namespace BeastSpace.UI;

/// <summary>Первое подключение: на обоих компьютерах одинаковые цифры, решает человек за тем, где очки.</summary>
public sealed class PairWindow : Window
{
    private readonly TaskCompletionSource<bool> _answer = new();

    private PairWindow(Window owner, string text, string digits, params UIElement[] buttons)
    {
        Title = "BeastSpace — подключение";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Background = Ui.Back;
        Topmost = true;
        // Окно со свёрнутым владельцем не показывается, а вопрос пропустить нельзя.
        if (owner.IsVisible) { if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal; Owner = owner; }
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        var number = Ui.Label(digits, 38, true, Ui.Accent);
        number.HorizontalAlignment = HorizontalAlignment.Center;
        number.Margin = new Thickness(0, 14, 0, 14);
        Content = new Border { Padding = new Thickness(20), Child = new StackPanel { Children = { Ui.Label(text, 14), number, Ui.Wrap(buttons) } } };
        Closed += (_, _) => _answer.TrySetResult(false);
    }

    /// <summary>Вопрос на компьютере с очками.</summary>
    public static async Task<bool> AskAsync(Window owner, PairRequest request, CancellationToken cancel)
    {
        PairWindow? window = null;
        var no = Ui.Button("Нет", () => window!.Close());
        no.IsCancel = true;
        window = new PairWindow(owner,
            request.Offer ? $"Компьютер «{request.Name}» ({request.Address}) отдаёт сюда свои очки: в них будут видны мониторы этого компьютера.\n\nНа нём сейчас должны быть те же цифры:"
                : $"Компьютер «{request.Name}» ({request.Address}) хочет показывать свои мониторы в очках, подключённых сюда.\n\nНа нём сейчас должны быть те же цифры:",
            request.Digits, Ui.Button("Разрешить", () => { window!._answer.TrySetResult(true); window.Close(); }, true), no);
        using var _ = cancel.Register(() => window.Dispatcher.BeginInvoke(window.Close));
        window.Show();
        window.Activate();
        System.Media.SystemSounds.Exclamation.Play();
        return await window._answer.Task;
    }

    /// <summary>Подсказка на компьютере, который просит очки. Закрытие окна отменяет просьбу.</summary>
    public static Window ShowWaiting(Window owner, string name, string digits, Action cancel)
    {
        PairWindow? window = null;
        window = new PairWindow(owner, $"Подойдите к компьютеру «{name}»: там появился вопрос. Если цифры совпадают, нажмите «Разрешить». Это нужно один раз.", digits, Ui.Button("Отмена", () => window!.Close()));
        window.Closed += (_, _) => cancel();
        window.Show();
        return window;
    }
}
