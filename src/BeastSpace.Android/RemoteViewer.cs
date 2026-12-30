using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Opengl;
using Android.Views;
using Java.Nio;
using BeastSpace.Bridge;
using BeastSpace.Core;
using BeastSpace.Platform;

using Activity = Android.App.Activity;

namespace BeastSpace.Droid;

/// <summary>Кадры с компьютера: распаковывает их видеоблок телефона, а перед показом каждый доворачивается под свежую позу головы.</summary>
public sealed class RemoteViewer : IBridgeViewer, IGlassesScene
{
    private readonly BridgeVideo _format;
    private readonly PoseTracker _tracker;
    private readonly Action<int> _shown;
    private readonly double _hz;
    private readonly GlassesOutput _output;
    private readonly BlockingCollection<BridgePacket> _queue = new(16);
    private readonly ConcurrentDictionary<int, FrameMeta> _metas = new();
    private readonly float[] _place = new float[16];
    private GlProgram? _program, _panel, _sky;
    private bool _noSky;
    // Для журнала: по нему видно, ровно ли идут кадры в очки, без отладки по кабелю.
    private double _longest, _busiest;
    private long _reportedStalls;
    private readonly ConcurrentQueue<AtlasLayout> _layouts = new();
    private AtlasLayout? _layout;
    private readonly List<(AtlasScreen Screen, int Mesh)> _panels = [];
    private SurfaceTexture? _texture;
    private Surface? _surface;
    private int _textureId, _waiting, _frames;
    private volatile bool _stop;
    private FrameMeta _meta;
    private bool _has;
    private long _decoded, _decodedAt, _statsAt = Stopwatch.GetTimestamp(), _drawnAt, _stalls;
    private float _turn;
    /// <summary>Сколько кадров проходит от взятия позы до очков — по замеру SurfaceFlinger на Galaxy S21.</summary>
    private const double QueuedFrames = 3;
    private readonly ConcurrentDictionary<int, long> _queued = new();
    private long _decodeTicks, _decodeCount;
    private long _reportedAt;
    private volatile ViewerStats? _stats;

    private volatile bool _hidden;
    public bool Hidden { get => _hidden; set => _hidden = value; }
    public ViewerStats? Stats => _stats;
    public long Stalls => Interlocked.Read(ref _stalls);
    public event Action<Exception>? Failed;

    public RemoteViewer(Context app, Activity? activity, Display display, BridgeVideo format, PoseTracker tracker, Action<int> shown)
    {
        (_format, _tracker, _shown, _hz) = (format, tracker, shown, GlassesOutput.BestMode(display).RefreshRate);
        _output = new GlassesOutput(app, activity, display, this, Fail);
    }

    private void Fail(Exception e) { if (!_stop) { _stop = true; Failed?.Invoke(e); } }

    public void Push(BridgePacket packet)
    {
        try { if (!_stop && _queue.TryAdd(packet, 1000)) return; }
        catch (InvalidOperationException) { }
        packet.Dispose();
    }

    public void Layout(byte[] json)
    {
        try { if (JsonSerializer.Deserialize<AtlasLayout>(json) is { Screens: not null } layout) _layouts.Enqueue(layout); }
        catch (JsonException e) { Log.Warn($"Мост: расстановка экранов не разобрана: {e.Message}"); }
    }

    // ───────────── Распаковка ─────────────

    private void Decode(Surface surface)
    {
        MediaCodec? codec = null;
        try
        {
            codec = MediaCodec.CreateDecoderByType(MediaFormat.MimetypeVideoAvc)!;
            // Без низкой задержки часть телефонов придерживает кадры, ожидая B-кадров, которых в потоке нет. А декодеры, где её нет, отвергают саму просьбу.
            bool quick = OperatingSystem.IsAndroidVersionAtLeast(30) && codec.CodecInfo.GetCapabilitiesForType(MediaFormat.MimetypeVideoAvc) is { } able && able.IsFeatureSupported("low-latency");
            var f = MediaFormat.CreateVideoFormat(MediaFormat.MimetypeVideoAvc, _format.Width, _format.Height)!;
            f.SetInteger(MediaFormat.KeyMaxInputSize, 4 << 20);
            f.SetInteger(MediaFormat.KeyPriority, 0);
            // Декодер на полной частоте отдаёт кадр раньше; под темп потока он бы экономил.
            f.SetInteger(MediaFormat.KeyOperatingRate, short.MaxValue);
            // Свои имена той же просьбы у видеоблоков Samsung и Qualcomm: незнакомые декодер пропускает.
            f.SetInteger("vendor.rtc-ext-dec-low-latency.enable", 1);
            f.SetInteger("vendor.qti-ext-dec-low-latency.enable", 1);
            f.SetInteger(MediaFormat.KeyColorStandard, (int)ColorStandard.Bt709);
            f.SetInteger(MediaFormat.KeyColorRange, (int)ColorRange.Limited);
            f.SetInteger(MediaFormat.KeyColorTransfer, (int)ColorTransfer.SdrVideo);
            if (quick && OperatingSystem.IsAndroidVersionAtLeast(30)) f.SetInteger(MediaFormat.KeyLowLatency, 1);
            try { codec.Configure(f, surface, null, MediaCodecConfigFlags.None); }
            catch (Java.Lang.IllegalStateException e)
            {
                // Всё, кроме размера, — пожелания: лучше показать без них, чем не показать ничего.
                Log.Warn($"Мост: {codec.Name} не принял настройки ({e.Message}), пробую без них.");
                codec.Release();
                quick = false;
                codec = MediaCodec.CreateDecoderByType(MediaFormat.MimetypeVideoAvc)!;
                codec.Configure(MediaFormat.CreateVideoFormat(MediaFormat.MimetypeVideoAvc, _format.Width, _format.Height)!, surface, null, MediaCodecConfigFlags.None);
            }
            codec.Start();
            Log.Info($"Мост: распаковка {codec.Name}, {_format.Width}×{_format.Height}@{_format.Hz}{(quick ? ", низкая задержка" : "")}.");
            var ready = codec;
            var output = new Thread(() => Drain(ready)) { IsBackground = true, Name = "Мост: распаковка" };
            output.Start();
            int head = Marshal.SizeOf<FrameMeta>();
            foreach (var packet in _queue.GetConsumingEnumerable())
                using (packet)
                {
                    if (_stop) continue;
                    var meta = packet.Read<FrameMeta>();
                    int index;
                    while ((index = codec.DequeueInputBuffer(100_000)) < 0) if (_stop) break;
                    if (_stop) continue;
                    var buffer = codec.GetInputBuffer(index)!;
                    int length = packet.Length - head;
                    if (length > buffer.Capacity()) throw new InvalidOperationException($"Кадр {length} байт не помещается в декодер.");
                    Marshal.Copy(packet.Buffer, head, buffer.GetDirectBufferAddress(), length);
                    _metas[meta.Tag] = meta;
                    _queued[meta.Tag] = Stopwatch.GetTimestamp();
                    codec.QueueInputBuffer(index, 0, length, meta.Tag, MediaCodecBufferFlags.None);
                }
            output.Join(2000);
        }
        catch (Exception e) { if (!_stop) { Log.Error("Мост: распаковка", e); Fail(new InvalidOperationException($"Видеодекодер телефона не справился: {e.Message}", e)); } }
        finally
        {
            while (_queue.TryTake(out var left)) left.Dispose();
            try { codec?.Stop(); } catch (Java.Lang.IllegalStateException) { }
            codec?.Release();
        }
    }

    private void Drain(MediaCodec codec)
    {
        Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.Display);
        var info = new MediaCodec.BufferInfo();
        try
        {
            while (!_stop)
            {
                int index = codec.DequeueOutputBuffer(info, 100_000);
                if (index < 0) continue;
                codec.ReleaseOutputBuffer(index, true);
                if (_queued.TryRemove((int)info.PresentationTimeUs, out long since)) { Interlocked.Add(ref _decodeTicks, Stopwatch.GetTimestamp() - since); Interlocked.Increment(ref _decodeCount); }
                Interlocked.Increment(ref _decoded);
                _shown((int)info.PresentationTimeUs);
            }
        }
        catch (Java.Lang.IllegalStateException e) { if (!_stop) { Log.Error("Мост: распаковка", e); Fail(new InvalidOperationException($"Видеодекодер телефона не справился: {e.Message}", e)); } }
    }

    // ───────────── Показ ─────────────

    void IGlassesScene.Created()
    {
        _program = new GlProgram(GlProgram.FullScreen, Reproject);
        _panel = new GlProgram(PanelVertex, PanelFragment);
        _textureId = GlProgram.ExternalTexture();
        _texture = new SurfaceTexture(_textureId);
        _texture.SetDefaultBufferSize(_format.Width, _format.Height);
        _texture.FrameAvailable += (_, _) => Interlocked.Increment(ref _waiting);
        _surface = new Surface(_texture);
        var surface = _surface;
        new Thread(() => Decode(surface)) { IsBackground = true, Name = "Мост: подача", Priority = System.Threading.ThreadPriority.AboveNormal }.Start();
    }

    void IGlassesScene.Draw(int width, int height)
    {
        long began = Stopwatch.GetTimestamp();
        // Декодер мог успеть больше одного кадра: показываем последний.
        while (Volatile.Read(ref _waiting) > 0)
        {
            Interlocked.Decrement(ref _waiting);
            _texture!.UpdateTexImage();
            int tag = (int)(_texture.Timestamp / 1000);
            if (!_metas.TryRemove(tag, out var meta)) continue;
            (_meta, _has) = (meta, true);
            foreach (int old in _metas.Keys) if (old < tag - 30) _metas.TryRemove(old, out _);
        }
        // Пока кадров нет, окно синее: так видно, что оно на месте, а не пропало.
        GLES30.GlClearColor(0, 0, _has || _hidden ? 0 : 0.35f, 1);
        GLES30.GlClear(GLES30.GlColorBufferBit);
        if (_has && !_hidden)
        {
            _texture!.GetTransformMatrix(_place);
            // Поза берётся в последний момент: сеть и кодек не влияют на то, как экраны держатся на месте.
            // Нарисованное появится в очках только через несколько кадров: голову берём там, где она будет тогда.
            var ahead = _meta;
            ahead.PredictionSeconds += (float)(QueuedFrames / _hz);
            var head = _tracker.TryPredict(ahead, out var raw) ? Reprojection.Head(_meta, raw) : _meta.Head;
            if (_meta.Flags.HasFlag(FrameFlags.Atlas))
            {
                _turn = 0;
                DrawAtlas(head, width, height);
                Count(began);
                return;
            }
            var delta = Reprojection.Delta(_meta, head);
            _turn = 2 * MathF.Acos(Math.Clamp(MathF.Abs(delta.W), 0, 1)) * 180 / MathF.PI;
            int eyes = _meta.Flags.HasFlag(FrameFlags.Stereo) ? 2 : 1;
            _program!.Use();
            GLES30.GlActiveTexture(GLES30.GlTexture0);
            GLES30.GlBindTexture(GLES11Ext.GlTextureExternalOes, _textureId);
            _program.Set("Source", 0);
            _program.Set("Delta", Matrix4x4.CreateFromQuaternion(delta));
            _program.Set("Place", _place);
            _program.Set("View", _meta.TanX, _meta.TanY, _meta.OffsetX, _meta.OffsetY);
            _program.Set("Size", _format.Width, _format.Height, 0, 0);
            for (int eye = 0; eye < eyes; eye++)
            {
                GLES30.GlViewport(eye * width / eyes, 0, width / eyes, height);
                _program.Set("Frame", _meta.MarginX, _meta.MarginY, eye, eyes);
                GLES30.GlDrawArrays(GLES30.GlTriangles, 0, 3);
            }
        }
        Count(began);
    }

    /// <summary>Экраны из общего кадра ставятся в пространство здесь, по свежей позе головы.</summary>
    private void DrawAtlas(Quaternion head, int width, int height)
    {
        while (_layouts.TryPeek(out var next) && next.FromTag <= _meta.Tag)
        {
            _layouts.TryDequeue(out _);
            Build(next);
        }
        if (_layout is not { } layout) return;
        int eyes = _meta.Flags.HasFlag(FrameFlags.Stereo) ? 2 : 1, eyeWidth = width / eyes;
        var projection = ScreenGeometry.ProjectionFromTangents(_meta.TanX, _meta.TanY, _meta.OffsetX, _meta.OffsetY);
        // Плоский экран во всю картинку: в пространстве его держат сами очки.
        if (layout.Flat) (eyes, eyeWidth) = (1, width);
        for (int eye = 0; eye < eyes; eye++)
        {
            GLES30.GlViewport(eye * eyeWidth, 0, eyeWidth, height);
            if (!layout.Flat && layout.Background is not (SpaceBackground.None or SpaceBackground.Photo) && Sky() is { } sky)
            {
                sky.Use();
                sky.Set("Head", Matrix4x4.CreateFromQuaternion(head));
                sky.Set("View", _meta.TanX, _meta.TanY, _meta.OffsetX, _meta.OffsetY);
                sky.Set("Look", (float)layout.Background, (float)layout.BackgroundBrightness / 100, 0, 2 * _meta.TanX / eyeWidth);
                GLES30.GlDrawArrays(GLES30.GlTriangles, 0, 3);
            }
            int side = eyes == 2 && layout.SwapEyes ? 1 - eye : eye;
            float offset = eyes == 2 ? (side == 0 ? -0.5f : 0.5f) * (float)layout.IpdMm / 1000 : 0;
            var world = ScreenGeometry.View(head, offset, layout.NeckModel) * projection;
            var locked = ScreenGeometry.View(Quaternion.Identity, offset) * projection;
            _panel!.Use();
            _panel.Set("Place", _place);
            _panel.Set("Size", _format.Width, _format.Height, 0, 0);
            _panel.Set("Source", 0);
            GLES30.GlActiveTexture(GLES30.GlTexture0);
            GLES30.GlBindTexture(GLES11Ext.GlTextureExternalOes, _textureId);
            GLES30.GlEnable(GLES30.GlBlend);
            GLES30.GlBlendFunc(GLES30.GlOne, GLES30.GlOneMinusSrcAlpha);
            GLES30.GlEnableVertexAttribArray(0);
            GLES30.GlEnableVertexAttribArray(1);
            foreach (var (item, mesh) in _panels)
            {
                var screen = item.Screen;
                var part = StereoContent.Part(screen.Content, side, screen.SwapEyes);
                float fit = (float)(screen.Aspect * height / width);
                _panel.Set("Transform", layout.Flat
                    ? Matrix4x4.CreateScale(2 / (float)screen.WidthMeters * Math.Min(1, fit), 2 / (float)screen.HeightMeters * Math.Min(1, 1 / fit), 0)
                    : ScreenGeometry.World(screen, layout.Surface) * (screen.HeadLocked ? locked : world));
                _panel.Set("Part", part.X * item.ScaleX, part.Y * item.ScaleY, item.X + part.Z * item.ScaleX, item.Y + part.W * item.ScaleY);
                GLES30.GlBindBuffer(GLES30.GlArrayBuffer, mesh);
                GLES30.GlVertexAttribPointer(0, 3, GLES30.GlFloat, false, 20, 0);
                GLES30.GlVertexAttribPointer(1, 2, GLES30.GlFloat, false, 20, 12);
                GLES30.GlDrawArrays(GLES30.GlTriangleStrip, 0, (ScreenGeometry.Columns + 1) * 2);
            }
            GLES30.GlBindBuffer(GLES30.GlArrayBuffer, 0);
            GLES30.GlDisableVertexAttribArray(0);
            GLES30.GlDisableVertexAttribArray(1);
            GLES30.GlDisable(GLES30.GlBlend);
        }
    }

    private void Build(AtlasLayout layout)
    {
        foreach (var (_, old) in _panels) GLES30.GlDeleteBuffers(1, [old], 0);
        _panels.Clear();
        // Дальние экраны рисуются первыми, ближние перекрывают их.
        foreach (var item in layout.Screens.OrderByDescending(s => s.Screen.Distance))
        {
            if (layout.Flat) item.Screen.Curvature = 0;
            var data = ScreenGeometry.BuildMesh(item.Screen).SelectMany(v => new[] { v.Position.X, v.Position.Y, v.Position.Z, v.Uv.X, v.Uv.Y }).ToArray();
            var id = new int[1];
            GLES30.GlGenBuffers(1, id, 0);
            GLES30.GlBindBuffer(GLES30.GlArrayBuffer, id[0]);
            GLES30.GlBufferData(GLES30.GlArrayBuffer, data.Length * 4, FloatBuffer.Wrap(data), GLES30.GlStaticDraw);
            _panels.Add((item, id[0]));
        }
        _layout = layout;
        Log.Info(layout.Flat ? "Мост: экран держат очки, показываю тот, где мышь." : $"Мост: экраны расставляет телефон, их {_panels.Count}.");
    }

    private GlProgram? Sky()
    {
        if (_sky is not null || _noSky) return _sky;
        try { _sky = new GlProgram(GlProgram.FullScreen, SkyShader.Source); }
        catch (InvalidOperationException e) { _noSky = true; Log.Error("Фон", e); }
        return _sky;
    }

    private void Count(long began)
    {
        long now = Stopwatch.GetTimestamp();
        _busiest = Math.Max(_busiest, Stopwatch.GetElapsedTime(began, now).TotalMilliseconds);
        if (_drawnAt != 0) _longest = Math.Max(_longest, Stopwatch.GetElapsedTime(_drawnAt, now).TotalMilliseconds);
        if (_drawnAt != 0 && Stopwatch.GetElapsedTime(_drawnAt, now).TotalSeconds > 1.6 / _hz) Interlocked.Increment(ref _stalls);
        _drawnAt = now;
        _frames++;
        double elapsed = Stopwatch.GetElapsedTime(_statsAt, now).TotalSeconds;
        if (elapsed < 0.5) return;
        long decoded = Interlocked.Read(ref _decoded);
        _stats = new ViewerStats(_frames / elapsed, (decoded - _decodedAt) / elapsed, _turn, decoded);
        (_frames, _decodedAt, _statsAt) = (0, decoded, now);
        if (Stopwatch.GetElapsedTime(_reportedAt, now).TotalSeconds < 10) return;
        _reportedAt = now;
        Log.Info($"Мост: в очках рисую {_stats.Fps:F0}/с, с компьютера распаковано {_stats.DecodedFps:F0}/с (всего {decoded}), кадр {(_has ? "есть" : "не получен")}, распаковка {Interlocked.Exchange(ref _decodeTicks, 0) * 1000.0 / Stopwatch.Frequency / Math.Max(1, Interlocked.Exchange(ref _decodeCount, 0)):F0} мс{(_hidden ? ", скрыт" : "")}; пропусков {Stalls - _reportedStalls}, самый долгий кадр {_longest:F0} мс, отрисовка до {_busiest:F0} мс.");
        (_reportedStalls, _longest, _busiest) = (Stalls, 0, 0);
    }

    public void Dispose()
    {
        _stop = true;
        _queue.CompleteAdding();
        _output.Dispose();
    }

    private const string PanelVertex = """
        #version 300 es
        layout(location = 0) in vec3 Position;
        layout(location = 1) in vec2 Texture;
        uniform mat4 Transform;
        out vec2 Uv;
        void main() { gl_Position = Transform * vec4(Position, 1.0); Uv = Texture; }
        """;

    /// <summary>Бикубическая выборка пятью пробами внутри своего участка общего кадра и ровный край панели.</summary>
    private const string PanelFragment = """
        #version 300 es
        #extension GL_OES_EGL_image_external_essl3 : require
        precision highp float;
        uniform highp samplerExternalOES Source;
        uniform mat4 Place;
        uniform vec4 Part, Size;
        in vec2 Uv;
        out vec4 Color;

        vec3 Fetch(vec2 uv)
        {
            vec2 rim = 0.5 / Size.xy;
            uv = clamp(uv, Part.zw + rim, Part.zw + Part.xy - rim);
            return texture(Source, (Place * vec4(uv.x, 1.0 - uv.y, 0.0, 1.0)).xy).rgb;
        }

        void main()
        {
            vec2 p = (Uv * Part.xy + Part.zw) * Size.xy, c = floor(p - 0.5) + 0.5, f = p - c;
            vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f)), w1 = 1.0 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2.0 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);
            vec2 w12 = w1 + w2, t0 = (c - 1.0) / Size.xy, t12 = (c + w2 / w12) / Size.xy, t3 = (c + 2.0) / Size.xy;
            float a = w12.x * w0.y, b = w0.x * w12.y, m = w12.x * w12.y, d = w3.x * w12.y, e = w12.x * w3.y;
            vec3 r = Fetch(vec2(t12.x, t0.y)) * a + Fetch(vec2(t0.x, t12.y)) * b + Fetch(t12) * m
                   + Fetch(vec2(t3.x, t12.y)) * d + Fetch(vec2(t12.x, t3.y)) * e;
            vec2 edge = min(Uv, 1.0 - Uv) / max(fwidth(Uv), vec2(1e-6));
            float alpha = clamp(min(edge.x, edge.y), 0.0, 1.0);
            Color = vec4(clamp(r / (a + b + m + d + e), 0.0, 1.0) * alpha, alpha);
        }
        """;

    /// <summary>То же, что reproject.hlsl на компьютере: доворот луча и бикубическая выборка.</summary>
    private const string Reproject = """
        #version 300 es
        #extension GL_OES_EGL_image_external_essl3 : require
        precision highp float;
        uniform highp samplerExternalOES Source;
        uniform mat4 Delta, Place;
        uniform vec4 View, Frame, Size;
        in vec2 Ndc;
        out vec4 Color;

        vec3 Fetch(vec2 uv, vec2 lo, vec2 hi)
        {
            uv = clamp(uv, lo, hi);
            return texture(Source, (Place * vec4(uv.x, 1.0 - uv.y, 0.0, 1.0)).xy).rgb;
        }

        // Пять выборок вместо девяти: углы почти ничего не дают, а видеоядро телефона успевает раньше.
        vec3 Bicubic(vec2 uv, vec2 lo, vec2 hi)
        {
            vec2 p = uv * Size.xy, c = floor(p - 0.5) + 0.5, f = p - c;
            vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f)), w1 = 1.0 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2.0 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);
            vec2 w12 = w1 + w2, t0 = (c - 1.0) / Size.xy, t12 = (c + w2 / w12) / Size.xy, t3 = (c + 2.0) / Size.xy;
            float a = w12.x * w0.y, b = w0.x * w12.y, m = w12.x * w12.y, d = w3.x * w12.y, e = w12.x * w3.y;
            vec3 r = Fetch(vec2(t12.x, t0.y), lo, hi) * a + Fetch(vec2(t0.x, t12.y), lo, hi) * b + Fetch(t12, lo, hi) * m
                   + Fetch(vec2(t3.x, t12.y), lo, hi) * d + Fetch(vec2(t12.x, t3.y), lo, hi) * e;
            return clamp(r / (a + b + m + d + e), 0.0, 1.0);
        }

        void main()
        {
            Color = vec4(0.0, 0.0, 0.0, 1.0);
            vec3 ray = (Delta * vec4(Ndc * View.xy - View.zw, -1.0, 0.0)).xyz;
            if (ray.z > -1e-4) return;
            vec2 at = (ray.xy / -ray.z + View.zw) / (View.xy * Frame.xy);
            if (abs(at.x) > 1.0 || abs(at.y) > 1.0) return;
            vec2 uv = vec2(0.5 + 0.5 * at.x, 0.5 - 0.5 * at.y), rim = 0.5 / Size.xy;
            uv.x = (uv.x + Frame.z) / Frame.w;
            Color.rgb = Bicubic(uv, vec2(Frame.z / Frame.w, 0.0) + rim, vec2((Frame.z + 1.0) / Frame.w, 1.0) - rim);
        }
        """;
}
