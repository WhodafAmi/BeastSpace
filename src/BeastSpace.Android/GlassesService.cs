using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media.Projection;
using Android.OS;
using BeastSpace.Platform;

namespace BeastSpace.Droid;

/// <summary>Держит очки и мост, пока приложение свёрнуто. Без уведомления Android закрыл бы их через минуту.</summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice | ForegroundService.TypeMediaProjection)]
public sealed class GlassesService : Service
{
    private const string Channel = "glasses", Questions = "questions", StopAction = "stop", ShowAction = "show";
    private const int NoteId = 1, AskId = 2;
    private Hub? _hub;

    public static void Start(Context c) => c.StartForegroundService(new Intent(c, typeof(GlassesService)));
    /// <summary>Показ экрана телефона: разрешение человека приходит как результат системного окна.</summary>
    public static void ShowPhone(Context c, int result, Intent data) => c.StartForegroundService(new Intent(c, typeof(GlassesService)).SetAction(ShowAction)!.PutExtra("result", result)!.PutExtra("data", data)!);

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        Channels(this);
        bool show = intent?.Action == ShowAction;
        if (OperatingSystem.IsAndroidVersionAtLeast(29)) StartForeground(NoteId, Note(), ForegroundService.TypeConnectedDevice | (show || _hub?.Scene is not null ? ForegroundService.TypeMediaProjection : 0));
        else StartForeground(NoteId, Note());
        if (intent?.Action == StopAction)
        {
            Hub.Current?.Activity?.FinishAndRemoveTask();
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        if (_hub is null)
        {
            _hub = Hub.Start(this);
            _hub.Changed += Update;
        }
        if (show && Data(intent!) is { } data)
        {
            var manager = (MediaProjectionManager)GetSystemService(MediaProjectionService)!;
            try { if (manager.GetMediaProjection(intent!.GetIntExtra("result", 0), data) is { } projection) _hub.ShowPhone(projection); }
            catch (Java.Lang.SecurityException e) { Log.Error("Экран телефона", e); }
        }
        return StartCommandResult.NotSticky;
    }

    private static Intent? Data(Intent i) => OperatingSystem.IsAndroidVersionAtLeast(33) ? (Intent?)i.GetParcelableExtra("data", Java.Lang.Class.FromType(typeof(Intent)))
#pragma warning disable CA1422
        : (Intent?)i.GetParcelableExtra("data");
#pragma warning restore CA1422

    private string _shown = "";
    private void Update()
    {
        if (Text() == _shown || _hub is null) return;
        ((NotificationManager)GetSystemService(NotificationService)!).Notify(NoteId, Note());
    }

    private string Text() => _hub is not { } h ? "Запускаюсь" : h.Host.Client is not null ? $"Очками пользуется {h.Host.ClientName}" : h.Scene is not null ? "Экран телефона в очках" : h.Glasses is not null ? "Очки подключены, жду компьютер" : "Жду очки";

    private Notification Note()
    {
        _shown = Text();
        return new Notification.Builder(this, Channel).SetSmallIcon(Resource.Drawable.note)!.SetContentTitle("BeastSpace")!.SetContentText(_shown)!.SetOngoing(true)!.SetContentIntent(Open(this))!
            .AddAction(new Notification.Action.Builder(null, "Остановить", PendingIntent.GetService(this, 1, new Intent(this, typeof(GlassesService)).SetAction(StopAction)!, PendingIntentFlags.Immutable)).Build())!.Build()!;
    }

    private static PendingIntent Open(Context c) => PendingIntent.GetActivity(c, 0, new Intent(c, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask), PendingIntentFlags.Immutable)!;

    /// <summary>Компьютер просит очки, а приложение свёрнуто.</summary>
    public static void Ask(Context c, string name)
    {
        Channels(c);
        ((NotificationManager)c.GetSystemService(NotificationService)!).Notify(AskId, new Notification.Builder(c, Questions).SetSmallIcon(Resource.Drawable.note)!
            .SetContentTitle($"{name} просит очки")!.SetContentText("Нажмите, чтобы сверить цифры и ответить")!.SetAutoCancel(true)!.SetContentIntent(Open(c))!.Build()!);
    }

    private static void Channels(Context c)
    {
        var manager = (NotificationManager)c.GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, "Очки подключены", NotificationImportance.Low));
        manager.CreateNotificationChannel(new NotificationChannel(Questions, "Просьбы компьютеров", NotificationImportance.High));
    }

    public override void OnDestroy()
    {
        if (_hub is { } h) { h.Changed -= Update; h.Stop(); }
        _hub = null;
        base.OnDestroy();
    }
}
