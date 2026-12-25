using System.Windows;
using System.Windows.Threading;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace;

public partial class App : Application
{
    private Mutex? _single;
    private Session? _session;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string[] args = Updater.FinishRestart(e.Args);
        Log.Info($"BeastSpace {typeof(App).Assembly.GetName().Version?.ToString(3)}, {Environment.OSVersion.VersionString}, администратор: {(VirtualDisplayDriver.IsAdministrator ? "да" : "нет")}, видеокарты: {string.Join(", ", Rendering.RenderEngine.AdapterNames())}.");
        if (args is ["--check", _, ..])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Diagnostics.CheckAsync(args));
            return;
        }
        if (args is ["--glasses", var report, .. var tryModes])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Diagnostics.GlassesAsync(report, tryModes));
            return;
        }
        if (args is ["--check-look", var lookFolder])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Diagnostics.CheckLookAsync(lookFolder));
            return;
        }
        if (args is ["--play-tone", var toneDevice, var toneMs])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await Diagnostics.PlayToneAsync(toneDevice, int.Parse(toneMs));
            Shutdown();
            return;
        }
        if (args is ["--check-audio", var audioReport])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Diagnostics.CheckAudioAsync(audioReport));
            return;
        }
        if (args is ["--check-link", var linkFolder])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await PictureCheck.LinkAsync(linkFolder));
            return;
        }
        if (args is ["--check-remote", var remoteCode, var remoteReport, var remotePattern])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await PictureCheck.RemoteAsync(remoteCode, remoteReport, remotePattern));
            return;
        }
        if (args is ["--check-space", var spaceFolder])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await SpaceCheck.RunAsync(spaceFolder));
            return;
        }
        if (args is ["--check-picture", var pictures])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await PictureCheck.RunAsync(pictures));
            return;
        }
        if (args is ["--check-render", var renderReport])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Diagnostics.CheckRenderAsync(renderReport));
            return;
        }
        if (args is ["--check-host", _, ..])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Diagnostics.CheckHostAsync(args));
            return;
        }
        if (args is ["--check-send", var where])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Diagnostics.CheckSendAsync(where));
            return;
        }
        if (args is ["--update", .. var next])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Diagnostics.UpdateAsync(next));
            return;
        }
        if (args is ["--shots", var folder])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = new MainWindow(new Session(AppConfig.CreateDefault()), shots: true) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Height = 1500 };
            window.Show();
            await window.SaveShotsAsync(folder);
            Shutdown();
            return;
        }
        _single = new Mutex(true, "BeastSpace.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("BeastSpace уже запущен.", "BeastSpace", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => { Log.Error("Сбой", a.ExceptionObject as Exception); _session?.Dispose(); };
        _session = new Session(ConfigStore.Load(Session.ConfigPath));
        if (_session.Config.Version < AppConfig.CurrentVersion && File.Exists(Session.ConfigPath)) File.Copy(Session.ConfigPath, Session.ConfigPath + ".before-0.4", true);
        if (_session.Config.Upgrade(_session.HostScreens) && File.Exists(Session.ConfigPath)) Log.Info("Экраны приведены к чёткому размеру и ровным рядам. Прежние настройки: config.json.before-0.4.");
        // Прошлый запуск мог оборваться, не вернув мониторы на места.
        if (!_session.Config.KeepVirtualMonitors) DesktopPlan.Restore();
        MainWindow = new MainWindow(_session);
        MainWindow.Show();
        if (args.Contains("--start")) ((MainWindow)MainWindow).StartWhenReady();
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Ошибка интерфейса", e.Exception);
        MessageBox.Show(e.Exception.Message, "BeastSpace", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _session?.Dispose();
        base.OnExit(e);
    }
}
