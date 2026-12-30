using System.Diagnostics;
using System.Numerics;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Hardware.Display;
using Android.Media.Projection;
using Android.OS;
using Android.Opengl;
using Android.Views;
using BeastSpace.Core;
using BeastSpace.Platform;
using Java.Nio;

using Activity = Android.App.Activity;

namespace BeastSpace.Droid;

/// <summary>Экран телефона в пространстве: система пишет его в текстуру, а мы ставим её перед глазами как монитор.</summary>
public sealed class PhoneScene : IGlassesScene, IDisposable
{
    private readonly Context _app;
    private readonly MediaProjection _projection;
    private readonly Func<GlassesLink?> _glasses;
    private readonly Func<PhoneScreenConfig> _config;
    private readonly GlassesOutput _output;
    private readonly Callback _callback;
    private readonly ViewController _view = new();
    private readonly PoseKeeper _keeper = new();
    private readonly float[] _place = new float[16];
    private GlProgram? _panel, _sky;
    private bool _noSky;
    private SurfaceTexture? _texture;
    private Surface? _surface;
    private VirtualDisplay? _mirror;
    private int _textureId, _waiting, _width, _height, _meshBuffer, _recenter = 1;
    private string _meshOf = "";
    private long _last = Stopwatch.GetTimestamp();
    private volatile bool _stop;

    public event Action<string>? Ended;
    public void Recenter() => Interlocked.Exchange(ref _recenter, 1);

    public PhoneScene(Context app, Activity? activity, Display display, MediaProjection projection, Func<GlassesLink?> glasses, Func<PhoneScreenConfig> config)
    {
        (_app, _projection, _glasses, _config) = (app, projection, glasses, config);
        // С Android 14 система требует сообщать об окончании записи.
        projection.RegisterCallback(_callback = new Callback(this), new Handler(Looper.MainLooper!));
        _output = new GlassesOutput(app, activity, display, this, e => End(e.Message));
    }

    private void End(string reason) { if (!_stop) Ended?.Invoke(reason); }

    private sealed class Callback(PhoneScene owner) : MediaProjection.Callback { public override void OnStop() => owner.End("Показ экрана остановлен системой."); }

    /// <summary>Размер экрана телефона в нынешнем положении: при повороте он меняется.</summary>
    private (int Width, int Height, int Dpi) PhoneSize()
    {
        var m = new Android.Util.DisplayMetrics();
#pragma warning disable CA1422 // замены с тем же смыслом для контекста без окна нет
        ((DisplayManager)_app.GetSystemService(Context.DisplayService)!).GetDisplay(Display.DefaultDisplay)!.GetRealMetrics(m);
#pragma warning restore CA1422
        return (m.WidthPixels, m.HeightPixels, (int)m.DensityDpi);
    }

    void IGlassesScene.Created()
    {
        _panel = new GlProgram(PanelVertex, PanelFragment);
        _textureId = GlProgram.ExternalTexture();
        (_width, _height, int dpi) = PhoneSize();
        NewSurface();
        _mirror = _projection.CreateVirtualDisplay("BeastSpace", _width, _height, dpi, (DisplayFlags)16, _surface, null, null)
            ?? throw new InvalidOperationException("Система не дала показать экран телефона.");
        var id = new int[1];
        GLES30.GlGenBuffers(1, id, 0);
        _meshBuffer = id[0];
        Log.Info($"Экран телефона в очках: {_width}×{_height}.");
    }

    private void NewSurface()
    {
        _texture = new SurfaceTexture(_textureId);
        _texture.SetDefaultBufferSize(_width, _height);
        Volatile.Write(ref _waiting, 0);
        _texture.FrameAvailable += (_, _) => Interlocked.Increment(ref _waiting);
        _surface = new Surface(_texture);
    }

    void IGlassesScene.Draw(int width, int height)
    {
        var c = _config();
        var (w, h, dpi) = PhoneSize();
        if ((w, h) != (_width, _height))
        {
            (_width, _height) = (w, h);
            // Размер прежней поверхности система запомнила: в неё экран телефона лёг бы сжатым.
            var (texture, surface) = (_texture!, _surface!);
            NewSurface();
            _mirror!.Resize(w, h, dpi);
            _mirror.Surface = _surface;
            surface.Release();
            texture.Release();
        }
        while (Volatile.Read(ref _waiting) > 0) { Interlocked.Decrement(ref _waiting); _texture!.UpdateTexImage(); }
        _texture!.GetTransformMatrix(_place);

        long now = Stopwatch.GetTimestamp();
        float dt = Math.Clamp((float)Stopwatch.GetElapsedTime(_last, now).TotalSeconds, 0.0005f, 0.1f);
        _last = now;
        var pose = _keeper.Take(_glasses()?.Pose ?? default, _view, true);
        var raw = pose.Valid ? HeadFusion.Predict(pose.Orientation, pose.AngularVelocity, HeadFusion.Lead(pose.AngularVelocity.Length(), Math.Clamp((float)Stopwatch.GetElapsedTime(pose.Ticks, now).TotalSeconds + (float)c.PredictionMs / 1000, 0, 0.08f))) : pose.Orientation;
        _view.Mode = c.Follow;
        if (Interlocked.Exchange(ref _recenter, 0) == 1) _view.Recenter(raw, true);
        var head = _view.Update(raw, pose.AngularVelocity.Length(), dt);
        // Закрепляют очки: здесь картинка стоит перед глазами, иначе поворот учёлся бы дважды.
        if (Hub.Current?.Config.GlassesAnchor == true) head = Quaternion.Identity;

        int eyes = width >= height * 3 ? 2 : 1, eyeWidth = width / eyes;
        float tanX = ScreenGeometry.TanHalfHorizontal(c.Fov), tanY = tanX * height / eyeWidth;
        var projection = ScreenGeometry.ProjectionFromTangents(tanX, tanY, 0, 0);
        var screen = c.ToScreen(_width, _height);
        BuildMesh(screen);
        GLES30.GlDisable(GLES30.GlBlend);
        GLES30.GlViewport(0, 0, width, height);
        GLES30.GlClearColor(0, 0, 0, 1);
        GLES30.GlClear(GLES30.GlColorBufferBit);
        for (int eye = 0; eye < eyes; eye++)
        {
            GLES30.GlViewport(eye * eyeWidth, 0, eyeWidth, height);
            if (c.Background is not (SpaceBackground.None or SpaceBackground.Photo) && Sky() is { } sky)
            {
                sky.Use();
                sky.Set("Head", Matrix4x4.CreateFromQuaternion(head));
                sky.Set("View", tanX, tanY, 0, 0);
                sky.Set("Look", (float)c.Background, 0.5f, 0, 2 * tanX / eyeWidth);
                GLES30.GlDrawArrays(GLES30.GlTriangles, 0, 3);
            }
            float side = eyes == 2 ? (eye == 0 ? -0.5f : 0.5f) * (float)c.IpdMm / 1000 : 0;
            _panel!.Use();
            _panel.Set("Transform", ScreenGeometry.World(screen, SpaceSurface.Sphere) * ScreenGeometry.View(head, side, neck: true) * projection);
            _panel.Set("Place", _place);
            _panel.Set("Part", StereoContent.Part(screen.Content, eye, false));
            _panel.Set("Size", _width, _height, 0, 0);
            _panel.Set("Source", 0);
            GLES30.GlActiveTexture(GLES30.GlTexture0);
            GLES30.GlBindTexture(GLES11Ext.GlTextureExternalOes, _textureId);
            GLES30.GlEnable(GLES30.GlBlend);
            GLES30.GlBlendFunc(GLES30.GlOne, GLES30.GlOneMinusSrcAlpha);
            GLES30.GlBindBuffer(GLES30.GlArrayBuffer, _meshBuffer);
            GLES30.GlEnableVertexAttribArray(0);
            GLES30.GlEnableVertexAttribArray(1);
            GLES30.GlVertexAttribPointer(0, 3, GLES30.GlFloat, false, 20, 0);
            GLES30.GlVertexAttribPointer(1, 2, GLES30.GlFloat, false, 20, 12);
            GLES30.GlDrawArrays(GLES30.GlTriangleStrip, 0, (ScreenGeometry.Columns + 1) * 2);
            GLES30.GlDisableVertexAttribArray(0);
            GLES30.GlDisableVertexAttribArray(1);
            GLES30.GlDisable(GLES30.GlBlend);
        }
    }

    /// <summary>Фон — украшение: если видеоядро его не приняло, экран телефона остаётся в очках без него.</summary>
    private GlProgram? Sky()
    {
        if (_sky is not null || _noSky) return _sky;
        try { _sky = new GlProgram(GlProgram.FullScreen, SkyShader.Source); }
        catch (InvalidOperationException e) { _noSky = true; Log.Error("Фон", e); }
        return _sky;
    }

    private void BuildMesh(ScreenConfig s)
    {
        string key = $"{s.Width}|{s.Height}|{s.Distance}|{s.DiagonalInches}|{s.Curvature}|{s.Content}";
        if (key == _meshOf) return;
        _meshOf = key;
        var data = ScreenGeometry.BuildMesh(s).SelectMany(v => new[] { v.Position.X, v.Position.Y, v.Position.Z, v.Uv.X, v.Uv.Y }).ToArray();
        GLES30.GlBindBuffer(GLES30.GlArrayBuffer, _meshBuffer);
        GLES30.GlBufferData(GLES30.GlArrayBuffer, data.Length * 4, FloatBuffer.Wrap(data), GLES30.GlDynamicDraw);
    }

    public void Dispose()
    {
        if (_stop) return;
        _stop = true;
        _output.Dispose();
        _projection.UnregisterCallback(_callback);
        _mirror?.Release();
        _projection.Stop();
        _surface?.Release();
    }

    private const string PanelVertex = """
        #version 300 es
        layout(location = 0) in vec3 Position;
        layout(location = 1) in vec2 Texture;
        uniform mat4 Transform;
        out vec2 Uv;
        void main() { gl_Position = Transform * vec4(Position, 1.0); Uv = Texture; }
        """;

    /// <summary>Девять проб на пиксель очков: экран телефона плотнее их, и без этого мелкий текст рябит.</summary>
    private const string PanelFragment = """
        #version 300 es
        #extension GL_OES_EGL_image_external_essl3 : require
        precision highp float;
        uniform highp samplerExternalOES Source;
        uniform mat4 Place;
        uniform vec4 Part, Size;
        in vec2 Uv;
        out vec4 Color;
        void main()
        {
            vec2 dx = dFdx(Uv), dy = dFdy(Uv), rim = 0.5 / Size.xy, lo = Part.zw + rim, hi = Part.zw + Part.xy - rim;
            vec3 sum = vec3(0.0);
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                vec2 uv = clamp((Uv + (dx * float(x) + dy * float(y)) * 0.42) * Part.xy + Part.zw, lo, hi);
                sum += texture(Source, (Place * vec4(uv.x, 1.0 - uv.y, 0.0, 1.0)).xy).rgb * (x == 0 ? 2.0 : 1.0) * (y == 0 ? 2.0 : 1.0);
            }
            vec2 edge = min(Uv, 1.0 - Uv) / max(abs(dx) + abs(dy), vec2(1e-6));
            float a = clamp(min(edge.x, edge.y), 0.0, 1.0);
            Color = vec4(sum / 16.0 * a, a);
        }
        """;
}

/// <summary>Фоны общие с компьютером: шейдер один, для телефона его язык переводится на лету.</summary>
public static class SkyShader
{
    public static string Source { get; } = Convert(Read());

    private static string Read()
    {
        using var reader = new StreamReader(typeof(SkyShader).Assembly.GetManifestResourceStream("sky.hlsl")!);
        return reader.ReadToEnd();
    }

    private static string Convert(string hlsl)
    {
        string s = hlsl.Replace("\r", "");
        s = s[s.IndexOf("static const float Pi", StringComparison.Ordinal)..];
        // Вершинная часть и фон-картинка у телефона не нужны.
        s = s.Remove(s.IndexOf("struct VsOut", StringComparison.Ordinal), s.IndexOf("float Hash(", StringComparison.Ordinal) - s.IndexOf("struct VsOut", StringComparison.Ordinal));
        int picture = s.IndexOf("float3 Picture(", StringComparison.Ordinal);
        s = s[..picture] + """
            void main()
            {
                float3 d = normalize((Head * vec4(Ndc * View.xy - View.zw, -1.0, 0.0)).xyz);
                float px = Look.w;
                float3 c = Look.x < 1.5 ? Space(d, px) : Look.x < 2.5 ? Sunset(d, px) : Look.x < 3.5 ? Mountains(d, px) : GridRoom(d, px);
                Color = vec4(clamp(c * Look.y + (Hash(float3(gl_FragCoord.xy, 1.0)) - 0.5) / 200.0, 0.0, 1.0), 1.0);
            }
            """;
        s = s.Replace("smoothstep(", "Ease(").Replace("static const", "const").Replace("[loop] ", "");
        // В GLSL целые сами дробными не становятся.
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<![\w.\[])(\d+)(?![\w.\]])", "$1.0");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"for \(int i = 0\.0; i < 8\.0; i\+\+\)", "for (int i = 0; i < 8; i++)").Replace("float3(i & 1.0, (i >> 1.0) & 1.0, i >> 2.0)", "float3(float(i & 1), float((i >> 1) & 1), float(i >> 2))");
        return """
            #version 300 es
            precision highp float;
            #define float2 vec2
            #define float3 vec3
            #define float4 vec4
            #define lerp mix
            #define frac fract
            #define atan2 atan
            #define saturate(x) clamp(x, 0.0, 1.0)
            float Ease(float a, float b, float x) { float t = clamp((x - a) / (b - a), 0.0, 1.0); return t * t * (3.0 - 2.0 * t); }
            vec2 Ease(float a, float b, vec2 x) { return vec2(Ease(a, b, x.x), Ease(a, b, x.y)); }
            uniform mat4 Head;
            uniform vec4 View, Look;
            in vec2 Ndc;
            out vec4 Color;

            """ + s;
    }
}
