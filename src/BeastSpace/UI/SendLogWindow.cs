using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BeastSpace.Platform;

namespace BeastSpace.UI;

/// <summary>Сопровождает отправку журнала: даёт открыть страницу другим способом и сообщает, дошла ли заявка.</summary>
public sealed class SendLogWindow : Window
{
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(10) };

    public SendLogWindow(LogSender sender, string opened)
    {
        Title = "Отправка логов";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Background = Ui.Back;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var status = Ui.Label($"Страница открыта ({opened}). Жду заявку…", 13);
        status.Margin = new Thickness(0, 10, 0, 10);
        void Try(Action action) { try { action(); } catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException) { status.Text = e.Message; Log.Warn($"Отправка журнала: {e.Message}"); } }
        var again = Ui.Button("Не открылась — другой способ", () => { }, true);
        again.Click += async (_, _) =>
        {
            again.IsEnabled = false;
            try { status.Text = $"Страница открыта ({await Task.Run(sender.Open)}). Жду заявку…"; }
            catch (InvalidOperationException e) { status.Text = e.Message; }
            finally { again.IsEnabled = true; }
        };
        Content = new Border
        {
            Padding = new Thickness(18),
            Child = new StackPanel
            {
                Children =
                {
                    Ui.Label("В браузере должна появиться страница GitHub с готовым отчётом. Войдите в аккаунт и нажмите Create.", 14),
                    status,
                    Ui.Wrap(again, Ui.Button("Скопировать ссылку", () => Try(() => { Clipboard.SetText(sender.Link); status.Text = "Ссылка скопирована: вставьте её в адресную строку браузера."; }))),
                    Ui.Wrap(Ui.Button("Показать файл отчёта", () => Try(() => Process.Start("explorer.exe", $"/select,\"{sender.SaveFile()}\"")?.Dispose())), Ui.Button("Закрыть", Close)),
                },
            },
        };
        int left = 30;
        _poll.Tick += async (_, _) =>
        {
            if (left-- <= 0) { _poll.Stop(); return; }
            if (!await sender.IsDeliveredAsync()) return;
            _poll.Stop();
            status.Text = "✓ Логи доставлены. Окно можно закрыть.";
            Log.Info("Заявка с журналом появилась на GitHub.");
        };
        Closed += (_, _) => _poll.Stop();
        _poll.Start();
    }
}
