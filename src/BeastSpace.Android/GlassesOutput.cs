using Android.App;
using Android.Content;
using Android.Opengl;
using IEGLConfigChooser = Android.Opengl.GLSurfaceView.IEGLConfigChooser;
using Android.OS;
using Android.Runtime;
using Android.Views;
using BeastSpace.Platform;
using Javax.Microedition.Khronos.Opengles;
using EGLConfig = Javax.Microedition.Khronos.Egl.EGLConfig;

namespace BeastSpace.Droid;

/// <summary>То, что рисуется в очках. Все методы вызываются из потока GL.</summary>
public interface IGlassesScene
{
    void Created();
    void Draw(int width, int height);
}

/// <summary>
/// Окно на дисплее очков. С разрешением «поверх других приложений» живёт само по себе, и телефоном можно пользоваться;
/// без него держится за открытое приложение.
/// </summary>
public sealed class GlassesOutput : IDisposable
{
    private static readonly Handler Ui = new(Looper.MainLooper!);
    private readonly Action<Exception> _failed;
    private Presentation? _presentation;
    private (IWindowManager Manager, View View)? _overlay;
    private bool _disposed;
    private GlassesView? _view;
    private readonly Func<bool> _wantFront;
    /// <summary>Картинка пишется сразу в тот буфер, который сейчас на дисплее.</summary>
    public bool Front => _view?.Front ?? false;

    public GlassesOutput(Context app, Activity? activity, Display display, IGlassesScene scene, Action<Exception> failed, Func<bool>? wantFront = null)
    {
        _failed = failed;
        _wantFront = wantFront ?? (() => false);
        Ui.Post(() =>
        {
            if (_disposed) return;
            try { Open(app, activity, display, scene); }
            catch (Exception e) { Log.Error("Окно в очках", e); failed(e); }
        });
    }

    public static bool CanOverlay(Context c) => Android.Provider.Settings.CanDrawOverlays(c);

    /// <summary>Самая большая картинка, а среди таких — самая частая.</summary>
    public static Display.Mode BestMode(Display d) => d.GetSupportedModes()!.OrderByDescending(m => (long)m.PhysicalWidth * m.PhysicalHeight).ThenByDescending(m => m.RefreshRate).First();

    private void Open(Context app, Activity? activity, Display display, IGlassesScene scene)
    {
        // Без проверки система закрыла бы приложение целиком: ошибка случается в её собственном потоке.
        if (((ActivityManager)app.GetSystemService(Context.ActivityService)!).DeviceConfigurationInfo is { ReqGlEsVersion: < 0x30000 }) throw new InvalidOperationException("Видеоядро этого телефона не умеет OpenGL ES 3.0.");
        var mode = BestMode(display);
        void Prepare(WindowManagerLayoutParams p)
        {
            p.Flags |= WindowManagerFlags.KeepScreenOn | WindowManagerFlags.Fullscreen | WindowManagerFlags.LayoutInScreen | WindowManagerFlags.LayoutNoLimits | WindowManagerFlags.HardwareAccelerated | WindowManagerFlags.NotFocusable | WindowManagerFlags.NotTouchable;
            p.PreferredDisplayModeId = mode.ModeId;
        }
        if (CanOverlay(app))
        {
            var own = app.CreateDisplayContext(display)!;
            if (OperatingSystem.IsAndroidVersionAtLeast(30)) own = own.CreateWindowContext((int)WindowManagerTypes.ApplicationOverlay, null);
            var manager = own.GetSystemService(Context.WindowService).JavaCast<IWindowManager>()!;
            var p = new WindowManagerLayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent, WindowManagerTypes.ApplicationOverlay, 0, Android.Graphics.Format.Opaque);
            Prepare(p);
            var view = _view = new GlassesView(own, scene, Fail, mode.RefreshRate, _wantFront);
            manager.AddView(view, p);
            Report(view);
            _overlay = (manager, view);
        }
        else
        {
            if (activity is null || activity.IsFinishing) throw new InvalidOperationException("Откройте BeastSpace на телефоне или разрешите показ поверх других приложений.");
            _presentation = new Presentation(activity, display, Resource.Style.Glasses);
            Prepare(_presentation.Window!.Attributes!);
            _presentation.Window.Attributes = _presentation.Window.Attributes;
            var view = _view = new GlassesView(_presentation.Context, scene, Fail, mode.RefreshRate, _wantFront);
            _presentation.SetContentView(view);
            Report(view);
            _presentation.DismissEvent += (_, _) => { if (!_disposed) Fail(new InvalidOperationException("Окно в очках закрылось.")); };
            _presentation.Show();
        }
        Log.Info($"Окно в очках на дисплее {display.DisplayId} «{display.Name}»: {mode.PhysicalWidth}×{mode.PhysicalHeight}, {mode.RefreshRate:F0} Гц{(_overlay is null ? ", пока открыто приложение" : "")}.");
    }

    /// <summary>По этой строке видно, показывает ли система окно, когда в очках вместо него экран телефона.</summary>
    private void Report(View view) => Ui.PostDelayed(() =>
    {
        if (!_disposed) Log.Info($"Окно в очках через 3 с: прикреплено {(view.IsAttachedToWindow ? "да" : "нет")}, видимо {(view.WindowVisibility == ViewStates.Visible && view.IsShown ? "да" : "нет")}, {view.Width}×{view.Height}, дисплей {view.Display?.DisplayId}.");
    }, 3000);

    private void Fail(Exception e) { if (!_disposed) _failed(e); }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Ui.Post(() =>
        {
            // Дисплей мог исчезнуть раньше окна.
            try { _presentation?.Dismiss(); if (_overlay is { } o) o.Manager.RemoveViewImmediate(o.View); }
            catch (Java.Lang.IllegalArgumentException) { }
        });
    }
}

internal sealed class GlassesView : GLSurfaceView, GLSurfaceView.IRenderer, Choreographer.IFrameCallback
{
    private readonly IGlassesScene _scene;
    private readonly Action<Exception> _failed;
    private int _width, _height;
    private bool _created, _broken;
    private readonly long _period;
    private long _due;
    private bool _running;
    private readonly Func<bool> _wantFront;
    private bool? _asFront;
    private volatile bool _front;
    public bool Front => _front;

    public GlassesView(Context context, IGlassesScene scene, Action<Exception> failed, float hz, Func<bool> wantFront) : base(context)
    {
        (_scene, _failed, _period) = (scene, failed, (long)(1e9 / Math.Max(30, hz)));
        _wantFront = wantFront;
        SetEGLContextClientVersion(3);
        SetEGLConfigChooser(new Chooser());
        PreserveEGLContextOnPause = true;
        SetRenderer(this);
        RenderMode = Rendermode.WhenDirty;
    }

    // Рисуем по кадру на такт дисплея. Непрерывная отрисовка копила очередь из нескольких кадров,
    // и поза головы успевала устареть, пока кадр ждал показа.
    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        _running = true;
        Choreographer.Instance!.PostFrameCallback(this);
    }

    protected override void OnDetachedFromWindow()
    {
        _running = false;
        Choreographer.Instance!.RemoveFrameCallback(this);
        base.OnDetachedFromWindow();
    }

    public void DoFrame(long frameTimeNanos)
    {
        if (!_running) return;
        Choreographer.Instance!.PostFrameCallback(this);
        // Экран самого телефона может обновляться чаще очков.
        if (frameTimeNanos + 4_000_000 < _due) return;
        _due = Math.Max(_due + _period, frameTimeNanos + _period / 2);
        RequestRender();
    }

    public void OnSurfaceCreated(IGL10? gl, EGLConfig? config) => Guard(() =>
    {
        if (_created) throw new InvalidOperationException("Система пересоздала окно.");
        _created = true;
        Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.UrgentDisplay);
        _scene.Created();
        GlProgram.Check("подготовка");
    });

    public void OnSurfaceChanged(IGL10? gl, int width, int height)
    {
        (_width, _height, _asFront) = (width, height, null);
        // Не ждать своей очереди: системе достаётся самый свежий кадр, старые отбрасываются.
        EGL14.EglSwapInterval(EGL14.EglGetCurrentDisplay(), 0);
    }

    /// <summary>
    /// Обычный кадр ждёт очереди и проходит конвейер вывода — на Galaxy S21 это около 60 мс. В общем буфере видеоядро пишет
    /// прямо туда, откуда читает дисплей; цена — возможный разрыв картинки при быстром повороте головы.
    /// </summary>
    private void Apply(bool front)
    {
        const int RenderBuffer = 0x3086, BackBuffer = 0x3084, SingleBuffer = 0x3085, AutoRefresh = 0x314C;
        _asFront = front;
        var display = EGL14.EglGetCurrentDisplay();
        var surface = EGL14.EglGetCurrentSurface(EGL14.EglDraw);
        bool done = EGL14.EglSurfaceAttrib(display, surface, RenderBuffer, front ? SingleBuffer : BackBuffer);
        if (done) EGL14.EglSurfaceAttrib(display, surface, AutoRefresh, front ? 1 : 0);
        // Отказ не ошибка: остаёмся на обычном выводе.
        int error = done ? 0 : EGL14.EglGetError();
        _front = front && done;
        Log.Info($"Очки: {(_front ? "минимальная задержка, рисую прямо в выводимый буфер" : front ? $"минимальная задержка недоступна (0x{error:X}), обычный вывод" : "обычный вывод")}.");
    }

    public void OnDrawFrame(IGL10? gl) => Guard(() =>
    {
        bool front = _wantFront();
        if (front != _asFront) Apply(front);
        _scene.Draw(_width, _height);
    });

    private sealed class Chooser : Java.Lang.Object, IEGLConfigChooser
    {
        public Javax.Microedition.Khronos.Egl.EGLConfig? ChooseConfig(Javax.Microedition.Khronos.Egl.IEGL10? egl, Javax.Microedition.Khronos.Egl.EGLDisplay? display)
        {
            const int Red = 0x3024, Green = 0x3023, Blue = 0x3022, SurfaceType = 0x3033, Renderable = 0x3040, None = 0x3038, Window = 4, Es3 = 0x40, Mutable = 0x1000;
            var found = new Javax.Microedition.Khronos.Egl.EGLConfig[1];
            var count = new int[1];
            // Сначала с правом переключаться на общий буфер; не у всех видеоядер оно есть.
            foreach (int type in new[] { Window | Mutable, Window })
                if (egl!.EglChooseConfig(display, [Red, 8, Green, 8, Blue, 8, Renderable, Es3, SurfaceType, type, None], found, 1, count) && count[0] > 0) return found[0];
            throw new InvalidOperationException("Нет подходящего режима OpenGL ES 3.");
        }
    }

    private void Guard(Action action)
    {
        if (_broken) return;
        try { action(); }
        catch (Exception e) { _broken = true; Log.Error("Рисование в очках", e); _failed(e); }
    }
}
