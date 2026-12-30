using System.Diagnostics;
using System.Numerics;
using BeastSpace.Core;
using BeastSpace.Platform;

namespace BeastSpace.Bridge;

/// <summary>Дисплей очков у хозяина. Native — его описание в этой системе.</summary>
public sealed record HostDisplay(int Width, int Height, int Hz, object? Native = null);

public sealed record ViewerStats(double Fps, double DecodedFps, double TurnDeg, long Decoded);

/// <summary>Показывает в очках кадры другого компьютера, доворачивая их под свежую позу головы.</summary>
public interface IBridgeViewer : IDisposable
{
    bool Hidden { get; set; }
    ViewerStats? Stats { get; }
    /// <summary>Сколько раз показ пропустил обновление дисплея.</summary>
    long Stalls { get; }
    event Action<Exception>? Failed;
    /// <summary>Забирает пакет себе. Кадр: FrameMeta, затем данные H.264.</summary>
    void Push(BridgePacket packet);
    /// <summary>Расстановка экранов общего кадра, см. <see cref="AtlasLayout"/>.</summary>
    void Layout(byte[] json) { }
    Task<byte[]> CaptureTraceAsync() => Task.FromResult(Array.Empty<byte>());
}

/// <summary>Звук другого компьютера: порции по 10 мс, см. <see cref="AudioMix"/>.</summary>
public interface IHostAudio : IDisposable
{
    string Name { get; }
    void Play(short[] samples, int count);
}

/// <summary>Ровный такт для отправки позы.</summary>
public interface ITicker : IDisposable { void Wait(); }

/// <summary>Всё, что хозяину очков нужно от системы: Windows и Android делают это по-разному.</summary>
public interface IHostPlatform
{
    /// <summary>Умеет сам расставить экраны общего кадра.</summary>
    bool Atlas => false;
    /// <summary>Картинку в пространстве держат сами очки: их закрепление не трогаем, шлите один плоский экран.</summary>
    bool NativeAnchor => false;
    /// <summary>Разрешает входящие соединения своей сети; вызывается до открытия порта.</summary>
    void AllowIncoming();
    /// <summary>Что помешает подключиться сюда; пусто — помех не видно.</summary>
    (bool Blocked, string Problem) CheckIncoming();
    /// <summary>Адрес этого устройства в домашней сети.</summary>
    string LocalAddress();
    /// <summary>Почему до компьютера не достучаться, словами для человека.</summary>
    string Explain(IReadOnlyList<string> addresses, Exception e);
    /// <summary>Дисплей очков; вызывается раз в секунду из фонового потока, пока есть клиент.</summary>
    HostDisplay? FindDisplay();
    IBridgeViewer OpenViewer(HostDisplay display, BridgeVideo format, PoseTracker tracker, Action<int> shown);
    /// <summary>null — играть сейчас некуда.</summary>
    IHostAudio? OpenAudio();
    ITicker CreateTicker(double hz);
    /// <summary>Не давать системе уснуть, пока очками пользуются. Вызывается из одного и того же потока.</summary>
    void KeepAwake(bool on);
}

/// <summary>Сглаженная поза очков: одна и та же для рисующего компьютера и для доворота, иначе доворот вернул бы убранное дрожание.</summary>
public sealed class PoseTracker(Func<GlassesLink?> glasses)
{
    private readonly PoseSmoother _smoother = new();
    private readonly Lock _gate = new();
    private long _last;
    private Quaternion _pose = Quaternion.Identity;
    private Vector3 _speed;
    public float Smoothing { get; set; } = 0.3f;
    private const float SpeedSeconds = 0.012f;

    public HeadPose Update() => Update(out _);

    private HeadPose Update(out HeadPose sample)
    {
        var pose = sample = glasses()?.Pose ?? default;
        lock (_gate)
        {
            if (!pose.Valid) { _smoother.Reset(); _last = 0; return default; }
            if (pose.Ticks != _last)
            {
                float dt = _last == 0 ? 0.002f : Math.Clamp((float)Stopwatch.GetElapsedTime(_last, pose.Ticks).TotalSeconds, 0.0002f, 0.1f);
                _pose = _smoother.Update(pose.Orientation, Smoothing, pose.AngularVelocity.Length(), dt);
                _last = pose.Ticks;
                // Прогноз тянется на десятки миллисекунд вперёд, и шум одного отсчёта гироскопа дрожал бы экранами.
                _speed = Vector3.Lerp(_speed, pose.AngularVelocity, 1 - MathF.Exp(-dt / SpeedSeconds));
            }
            return pose with { Orientation = _pose, AngularVelocity = _speed };
        }
    }

    public bool TryPredict(in FrameMeta meta, out Quaternion pose) => TryPredict(meta, out pose, out _, out _);

    public bool TryPredict(in FrameMeta meta, out Quaternion pose, out HeadPose sample, out HeadPose smooth)
    {
        Smoothing = meta.Smoothing;
        var p = smooth = Update(out sample);
        pose = p.Valid ? HeadFusion.Predict(p.Orientation, p.AngularVelocity, HeadFusion.Lead(p.AngularVelocity.Length(), Math.Clamp((float)Stopwatch.GetElapsedTime(p.Ticks).TotalSeconds + meta.PredictionSeconds, 0, 0.08f))) : default;
        return p.Valid;
    }
}
