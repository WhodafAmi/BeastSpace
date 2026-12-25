using System.Buffers.Binary;
using System.Numerics;
using System.Xml.Linq;
using BeastSpace.Core;
using Xunit;

namespace BeastSpace.Tests;

public class ProtocolTests
{
    [Fact]
    public void Rejected_video_mode_falls_back_to_working_one_keeping_refresh_rate_first()
    {
        Assert.Equal(new byte[] { 0x33, 0x34, 0x31 }, VitureProtocol.VideoModeFallbacks(0x36));
        Assert.DoesNotContain((byte)0x33, VitureProtocol.VideoModeFallbacks(0x33));
        Assert.Equal(0x37, VitureProtocol.VideoModeFallbacks(0x3A).First());
    }

    [Fact]
    public void Commands_match_frames_captured_from_real_glasses()
    {
        // Эталон из открытых захватов: включение потока «поза, 120 Гц» и чтение яркости.
        Assert.Equal("1000010302000300" + "0102", Convert.ToHexString(VitureProtocol.Build(VitureProtocol.ImuControl, 1, 2))[..20]);
        Assert.Equal("1000223100000000", Convert.ToHexString(VitureProtocol.Build(VitureProtocol.GetBrightness))[..16]);
        Assert.Equal(64, VitureProtocol.Build(VitureProtocol.GetBrightness).Length);
    }

    [Fact]
    public void Reply_is_parsed_and_corruption_rejected()
    {
        var report = new byte[64];
        Convert.FromHexString("10002251020003000003").CopyTo(report, 0);
        Assert.True(VitureProtocol.TryParse(report, out var f));
        Assert.Equal(VitureProtocol.GetBrightness + VitureProtocol.ReplyOffset, f.MessageId);
        Assert.Equal(0, f.Status);
        Assert.Equal(3, f.Value);
        report[9] = 7;
        Assert.False(VitureProtocol.TryParse(report, out _));
        report[4] = 60;
        Assert.False(VitureProtocol.TryParse(report, out _));
        Assert.False(VitureProtocol.TryParse(new byte[64], out _));
    }

    [Fact]
    public void Firmware_text_is_read()
    {
        byte[] text = [0, .. "20.0.01.027_20260825"u8];
        Assert.True(VitureProtocol.TryParse(VitureProtocol.Build(0x5003, text), out var f));
        Assert.Equal("20.0.01.027_20260825", VitureProtocol.ReadText(f));
    }

    [Fact]
    public void Imu_sample_is_converted_to_head_axes()
    {
        // Очки надеты ровно: у датчика Y смотрит вниз, поэтому покой — это −1 g по Y.
        Assert.True(VitureProtocol.TryParse(VitureProtocol.Build(VitureProtocol.ReportImuRaw, ImuPayload(1000, 500, 100, new(0.1f, 0.2f, 0.3f), new(0, -1, 0))), out var f));
        Assert.True(VitureProtocol.TryParseImu(f, out var s));
        Assert.Equal(new Vector3(0.1f, -0.2f, -0.3f), s.Gyro);
        Assert.Equal(1f, s.Accel.Y);
        Assert.Equal(1000 * 1_000_000L + (500 - 100) * 1000L, s.TimestampNs);
        Assert.Equal(30f, s.TemperatureC, 3);
    }

    [Fact]
    public void Non_finite_imu_is_dropped()
    {
        VitureProtocol.TryParse(VitureProtocol.Build(VitureProtocol.ReportImuRaw, ImuPayload(1, 0, 0, new(float.NaN, 0, 0), new(0, -1, 0))), out var f);
        Assert.False(VitureProtocol.TryParseImu(f, out _));
    }

    private static byte[] ImuPayload(uint ms, uint us, int age, Vector3 g, Vector3 a)
    {
        var p = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(p, us);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), ms);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(8), 150);
        float[] v = [g.X, g.Y, g.Z, a.X, a.Y, a.Z];
        for (int i = 0; i < 6; i++) BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(10 + i * 4), v[i]);
        p[46] = (byte)age; p[47] = (byte)(age >> 8);
        return p;
    }
}

public class FusionTests
{
    private const float Dt = 1f / 500;
    private static float Deg(float rad) => rad * 180 / MathF.PI;

    /// <summary>Моделирует идеальный датчик: истинная поза интегрируется, показания считаются из неё.</summary>
    private static Quaternion Run(HeadFusion fusion, Quaternion truth, Func<float, Vector3> rate, float seconds, Vector3 bias, ref long ns)
    {
        for (int i = 0; i < seconds / Dt; i++)
        {
            var w = rate(i * Dt);
            truth = Quaternion.Normalize(truth * HeadFusion.FromRotationVector(w * Dt));
            ns += (long)(Dt * 1e9);
            fusion.Update(new ImuSample(ns, w + bias, Vector3.Transform(Vector3.UnitY, Quaternion.Conjugate(truth)), 30), Dt);
        }
        return truth;
    }

    [Fact]
    public void Ninety_degree_turn_left_gives_ninety_degrees_of_yaw()
    {
        var f = new HeadFusion();
        long ns = 0;
        var q = Run(f, Quaternion.Identity, _ => Vector3.Zero, 1.5f, Vector3.Zero, ref ns);
        Run(f, q, _ => new Vector3(0, MathF.PI / 2, 0), 1, Vector3.Zero, ref ns);
        var (yaw, pitch) = ViewController.YawPitch(f.Orientation);
        Assert.Equal(90, Deg(yaw), 0.5f);
        Assert.Equal(0, Deg(pitch), 0.5f);
    }

    [Fact]
    public void Tilt_is_found_from_gravity()
    {
        var f = new HeadFusion();
        long ns = 0;
        Run(f, Quaternion.CreateFromYawPitchRoll(0, 0.4f, 0), _ => Vector3.Zero, 0.2f, Vector3.Zero, ref ns);
        Assert.Equal(0.4f, ViewController.YawPitch(f.Orientation).Pitch, 0.01f);
    }

    [Fact]
    public void Wrong_tilt_converges_to_truth()
    {
        var f = new HeadFusion();
        long ns = 0;
        Run(f, Quaternion.Identity, _ => Vector3.Zero, 0.1f, Vector3.Zero, ref ns);
        // Акселерометр говорит о другом наклоне, чем накоплено: фильтр обязан прийти к нему, а не разойтись.
        Run(f, Quaternion.CreateFromYawPitchRoll(0, 0.3f, 0.1f), _ => Vector3.Zero, 12, Vector3.Zero, ref ns);
        Assert.Equal(0.3f, ViewController.YawPitch(f.Orientation).Pitch, 0.01f);
    }

    [Fact]
    public void Head_shake_does_not_drag_the_horizon()
    {
        var f = new HeadFusion();
        long ns = 0;
        Run(f, Quaternion.Identity, _ => Vector3.Zero, 0.5f, Vector3.Zero, ref ns);
        // Поворот со скоростью 1 рад/с, а акселерометр из-за рывка показывает «низ» с ошибкой 8°.
        var q = Quaternion.Identity;
        for (int i = 0; i < 1000; i++)
        {
            q = Quaternion.Normalize(q * HeadFusion.FromRotationVector(new Vector3(0, 1, 0) * Dt));
            ns += (long)(Dt * 1e9);
            var wrong = Quaternion.Normalize(q * Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.14f));
            f.Update(new ImuSample(ns, new Vector3(0, 1, 0), Vector3.Transform(Vector3.UnitY, Quaternion.Conjugate(wrong)), 30), Dt);
        }
        Assert.True(MathF.Abs(Deg(ViewController.YawPitch(f.Orientation).Pitch)) < 0.3f);
    }

    [Theory]
    [InlineData(0.02f)]
    [InlineData(0.1f)]
    [InlineData(1.5f)]
    public void Full_smoothing_never_lets_screens_trail_the_head(float speed)
    {
        var smoother = new PoseSmoother();
        for (int i = 0; i < 2000; i++)
        {
            var head = Quaternion.CreateFromYawPitchRoll(speed * Dt * i, 0, 0);
            var shown = smoother.Update(head, 1, speed, Dt);
            float lag = MathF.Abs(ViewController.YawPitch(head).Yaw - ViewController.YawPitch(shown).Yaw);
            Assert.True(Deg(lag) <= PoseSmoother.MaxLagDeg + 0.03f, $"{Deg(lag)}");
        }
    }

    [Fact]
    public void Neck_model_moves_the_eyes_only_when_the_head_turns()
    {
        Assert.Equal(ScreenGeometry.View(Quaternion.Identity, 0.03f), ScreenGeometry.View(Quaternion.Identity, 0.03f, true));
        var head = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0, 0);
        // Повернувшись влево, глаза оказываются в девяти сантиметрах слева от оси шеи.
        var eye = new Vector3(-0.09f, 0, 0.09f);
        var seen = Vector3.Transform(eye, ScreenGeometry.View(head, 0, true));
        Assert.True(seen.Length() < 1e-5f, $"{seen}");
    }

    [Fact]
    public void Gyro_bias_is_learned_and_yaw_does_not_drift()
    {
        var f = new HeadFusion();
        var bias = new Vector3(-0.0042f, 0.0062f, -0.0099f);
        long ns = 0;
        var q = Run(f, Quaternion.Identity, _ => Vector3.Zero, 5, bias, ref ns);
        Assert.True(f.BiasReady);
        Assert.True((f.GyroBias - bias).Length() < 1e-4f);
        float before = ViewController.YawPitch(f.Orientation).Yaw;
        Run(f, q, _ => Vector3.Zero, 60, bias, ref ns);
        Assert.True(MathF.Abs(Deg(ViewController.YawPitch(f.Orientation).Yaw - before)) < 0.1f);
    }

    [Fact]
    public void Slow_head_turn_is_not_mistaken_for_bias()
    {
        var f = new HeadFusion();
        long ns = 0;
        var q = Run(f, Quaternion.Identity, _ => Vector3.Zero, 1.5f, Vector3.Zero, ref ns);
        Run(f, q, _ => new Vector3(0, 0.05f, 0), 5, Vector3.Zero, ref ns);
        Assert.Equal(0.25f, ViewController.YawPitch(f.Orientation).Yaw, 0.005f);
    }

    [Fact]
    public void Recenter_puts_current_direction_ahead()
    {
        var v = new ViewController { Smoothing = 0 };
        var head = Quaternion.CreateFromYawPitchRoll(1.2f, -0.3f, 0);
        v.Recenter(head, true);
        var (yaw, pitch) = ViewController.YawPitch(v.Update(head, 0, 0.01f));
        Assert.Equal(0, yaw, 0.001f);
        Assert.Equal(0, pitch, 0.001f);
    }

    [Fact]
    public void Smooth_follow_waits_for_threshold_then_catches_up()
    {
        var v = new ViewController { Mode = FollowMode.SmoothFollow, FollowThresholdDeg = 18, Smoothing = 0 };
        var small = Quaternion.CreateFromYawPitchRoll(0.2f, 0, 0);
        for (int i = 0; i < 500; i++) v.Update(small, 0, 0.01f);
        Assert.Equal(0.2f, ViewController.YawPitch(v.Update(small, 0, 0.01f)).Yaw, 0.001f);
        var big = Quaternion.CreateFromYawPitchRoll(1f, 0, 0);
        for (int i = 0; i < 500; i++) v.Update(big, 0, 0.01f);
        Assert.True(MathF.Abs(ViewController.YawPitch(v.Update(big, 0, 0.01f)).Yaw) < 0.02f);
    }
}

public class GeometryTests
{
    private static Vector2 Project(ScreenConfig s, Quaternion head, Vector3 local, float eye = 0)
    {
        var m = ScreenGeometry.World(s) * ScreenGeometry.View(head, eye) * ScreenGeometry.Projection(58, 100, 1920, 1200);
        var p = Vector4.Transform(local, m);
        Assert.True(p.W > 0);
        return new(p.X / p.W, p.Y / p.W);
    }

    [Fact]
    public void Beast_diagonal_gives_measured_horizontal_field() =>
        Assert.Equal(50, Math.Atan(ScreenGeometry.TanHalfHorizontal(58)) * 360 / Math.PI, 1.0);

    [Theory]
    [InlineData(20, 0, 1, 0)]
    [InlineData(-20, 0, -1, 0)]
    [InlineData(0, 12, 0, 1)]
    public void Positive_yaw_is_right_and_positive_pitch_is_up(double yaw, double pitch, int signX, int signY)
    {
        var p = Project(new ScreenConfig { Yaw = yaw, Pitch = pitch }, Quaternion.Identity, Vector3.Zero);
        Assert.Equal(signX, MathF.Abs(p.X) < 1e-4f ? 0 : MathF.Sign(p.X));
        Assert.Equal(signY, MathF.Abs(p.Y) < 1e-4f ? 0 : MathF.Sign(p.Y));
    }

    [Fact]
    public void Turning_head_left_moves_screen_right() =>
        Assert.True(Project(new ScreenConfig(), Quaternion.CreateFromYawPitchRoll(0.2f, 0, 0), Vector3.Zero).X > 0.1f);

    [Fact]
    public void Left_eye_sees_near_screen_shifted_right() =>
        Assert.True(Project(new ScreenConfig(), Quaternion.Identity, Vector3.Zero, -0.0325f).X > Project(new ScreenConfig(), Quaternion.Identity, Vector3.Zero, 0.0325f).X);

    [Fact]
    public void Texture_is_not_mirrored()
    {
        var mesh = ScreenGeometry.BuildMesh(new ScreenConfig());
        Assert.Equal(new Vector2(0, 0), mesh[0].Uv);
        Assert.True(mesh[0].Position.X < 0 && mesh[0].Position.Y > 0);
        Assert.Equal(new Vector2(1, 1), mesh[^1].Uv);
        Assert.True(mesh[^1].Position.X > 0 && mesh[^1].Position.Y < 0);
    }

    [Fact]
    public void Fully_curved_screen_is_equidistant()
    {
        var s = new ScreenConfig { Curvature = 100, Width = 5120, Height = 1440, DiagonalInches = 120, Distance = 1.5 };
        foreach (var v in ScreenGeometry.BuildMesh(s))
        {
            var p = Vector3.Transform(v.Position with { Y = 0 }, ScreenGeometry.World(s));
            Assert.Equal(1.5f, p.Length(), 0.001f);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(100)]
    public void Gaze_hit_matches_rendered_position(double curvature)
    {
        var s = new ScreenConfig { Yaw = 30, Pitch = 10, Curvature = curvature, Distance = 1.7, DiagonalInches = 70 };
        var mesh = ScreenGeometry.BuildMesh(s);
        int column = ScreenGeometry.Columns / 4;
        var top = mesh[column * 2];
        var target = Vector3.Transform(top.Position with { Y = top.Position.Y * 0.5f }, ScreenGeometry.World(s));
        var d = Vector3.Normalize(target);
        var head = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(-d.X, -d.Z), MathF.Asin(d.Y), 0);
        var uv = ScreenGeometry.HitTest(s, head);
        Assert.NotNull(uv);
        Assert.Equal(top.Uv.X, uv.Value.X, 0.005f);
        Assert.Equal(0.25f, uv.Value.Y, 0.005f);
        Assert.Null(ScreenGeometry.HitTest(s, Quaternion.CreateFromYawPitchRoll(MathF.PI - 0.5f, 0, 0)));
    }
}

public class ConfigTests
{
    [Fact]
    public void Every_layout_is_valid_and_its_flat_screens_do_not_overlap()
    {
        foreach (var (id, _) in Layouts.All)
        {
            var list = Layouts.Build(id, 60);
            Assert.InRange(list.Count, 1, VddSettings.MaxMonitors);
            LayoutTests.AssertApart(list, SpaceSurface.Cylinder, id);
        }
    }

    [Fact]
    public void Config_survives_round_trip()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "config.json");
        try
        {
            var c = AppConfig.CreateDefault();
            c.Active.Screens[1].Yaw = -37.5;
            c.Active.Screens[1].Source = ScreenSource.Window;
            c.Glasses.GyroBias = [0.01f, -0.02f, 0.03f];
            ConfigStore.Save(path, c);
            var r = ConfigStore.Load(path);
            Assert.Equal(-37.5, r.Active.Screens[1].Yaw);
            Assert.Equal(ScreenSource.Window, r.Active.Screens[1].Source);
            Assert.Equal(c.Glasses.GyroBias, r.Glasses.GyroBias);
            Assert.Equal(c.Hotkeys.Count, r.Hotkeys.Count);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void Broken_file_is_kept_aside_and_defaults_load()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ не json");
            Assert.Equal(3, ConfigStore.Load(path).Active.Screens.Count);
            Assert.True(File.Exists(path + ".broken"));
        }
        finally { File.Delete(path); File.Delete(path + ".broken"); }
    }

    [Fact]
    public void Out_of_range_values_are_repaired()
    {
        var c = new AppConfig { ActiveWorkspace = "нет такого", Workspaces = [new Workspace { Name = "А", FovDiagonal = 900, Screens = [new ScreenConfig { Width = 3, Height = 99999, Hz = 0, Distance = 0 }] }, new Workspace { Name = "А" }] };
        c.Glasses.GyroBias = [9];
        c.Normalize();
        Assert.Equal("А", c.Active.Name);
        Assert.Equal("А 2", c.Workspaces[1].Name);
        var s = c.Active.Screens[0];
        Assert.Equal((640, 7680, 24), (s.Width, s.Height, s.Hz));
        Assert.Equal(120, c.Active.FovDiagonal);
        Assert.Equal(3, c.Glasses.GyroBias.Length);
        Assert.Equal(21, c.Hotkeys.Count);
    }

    [Fact]
    public void Driver_settings_contain_requested_modes()
    {
        var screens = new List<ScreenConfig> { new() { Width = 5120, Height = 1440, Hz = 144 }, new() { Width = 1080, Height = 1920, Hz = 75 } };
        var x = XDocument.Parse(VddSettings.Build(screens, "AMD & Radeon"));
        Assert.Equal("1", x.Descendants("count").Single().Value);
        Assert.Equal("AMD & Radeon", x.Descendants("friendlyname").Single().Value);
        var modes = x.Descendants("resolution").Select(r => (r.Element("width")!.Value, r.Element("height")!.Value, r.Element("refresh_rate")!.Value)).ToList();
        Assert.Contains(("5120", "1440", "144"), modes);
        Assert.Contains(("1080", "1920", "75"), modes);
        Assert.True(modes.Count <= VddSettings.MaxModes);
    }
}

public class BridgeTests
{
    [Theory]
    [InlineData("192.168.1.20/ABCD-EFGH-JKMN-PQRS", "192.168.1.20", 47800)]
    [InlineData("  192.168.1.20:5000/abcd efgh jkmn pqrs ", "192.168.1.20", 5000)]
    [InlineData("laptop/ABCDEFGHJKMNPQRS", "laptop", 47800)]
    public void CodeParses(string text, string host, int port) => Assert.Equal(new BridgeCode(host, port, "ABCDEFGHJKMNPQRS"), BridgeCode.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.20")]
    [InlineData("192.168.1/ABCD-EFGH-JKMN-PQRS")]
    [InlineData("192.168.1.20/ABCD-EFGH-JKMN")]
    [InlineData("192.168.1.20:99999/ABCD-EFGH-JKMN-PQRS")]
    [InlineData("192.168.1.20/ABCD-EFGH-JKMN-PQR!")]
    public void BadCodeRejected(string text) => Assert.Null(BridgeCode.Parse(text));

    [Fact]
    public void CodeRoundTripsAndSecretsDiffer()
    {
        var a = new BridgeCode("10.0.0.5", 47801, BridgeCode.NewSecret());
        Assert.Equal(a, BridgeCode.Parse(a.ToString()));
        Assert.NotEqual(a.Secret, BridgeCode.NewSecret());
    }

    [Fact]
    public void ProofDependsOnSecretRoleAndCertificate()
    {
        byte[] one = [1], two = [2];
        var p = BridgeCode.Proof("A", "client", one);
        Assert.NotEqual(p, BridgeCode.Proof("B", "client", one));
        Assert.NotEqual(p, BridgeCode.Proof("A", "host", one));
        Assert.NotEqual(p, BridgeCode.Proof("A", "client", two));
    }

    [Theory]
    [InlineData(1920, 1200, false)]
    [InlineData(3840, 1200, true)]
    public void FrameHasMarginAndFitsCodec(int w, int h, bool stereo)
    {
        var (fw, fh) = Reprojection.FrameSize(w, h, stereo);
        Assert.True(fw > w && fh > h && fw <= 4096 && fh <= 2304);
        Assert.Equal(0, fw % 16 + fh % 16);
    }

    [Theory]
    [InlineData(1920, 1080, 120)]
    [InlineData(1920, 1200, 120)]
    [InlineData(1920, 1200, 60)]
    public void DenseFrameStaysWithinCommonDecoders(int w, int h, int hz)
    {
        double detail = Reprojection.FitDetail(w, h, hz, false, Reprojection.FineDetail);
        var (fw, fh) = Reprojection.FrameSize(w, h, false, detail);
        Assert.InRange(detail, 1.1, Reprojection.FineDetail);
        Assert.Equal(0, fw % 16 + fh % 16);
        Assert.True((long)(fw / 16) * (fh / 16) * hz <= 2_073_600);
        Assert.Equal(1, Reprojection.FitDetail(w * 2, h, hz, true, Reprojection.FineDetail));
    }

    [Fact]
    public void StateFromAnOlderHostIsStillReadable()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize<BridgeState>("""{"ProductId":1,"ImuRate":1,"ImuRunning":true,"Temperature":1,"BiasReady":true,"Bias":[0,0,0],"Width":1,"Height":1,"Hz":1,"Generation":1,"Fps":1,"Error":""}""")!;
        Assert.Equal((0L, ""), (s.Stalls, s.Audio));
    }

    /// <summary>Довёрнутый кадр обязан совпасть с тем, что нарисовал бы компьютер сразу в новой позе.</summary>
    [Theory]
    [InlineData(FrameFlags.None)]
    [InlineData(FrameFlags.LockRoll)]
    public void ReprojectionMatchesDirectRendering(FrameFlags flags)
    {
        var reference = Quaternion.CreateFromYawPitchRoll(0.7f, 0.1f, 0);
        var f = new FrameMeta { Flags = flags, Reference = reference, TanX = 0.47f, TanY = 0.294f, OffsetX = 0.02f, OffsetY = -0.01f, MarginX = 1.15f, MarginY = 1.147f };
        f.Head = Reprojection.Head(f, reference * Quaternion.CreateFromYawPitchRoll(0.10f, -0.05f, 0.03f));
        var now = Reprojection.Head(f, reference * Quaternion.CreateFromYawPitchRoll(0.14f, -0.02f, 0.06f));
        var delta = Reprojection.Delta(f, now);
        var point = Vector3.Transform(new Vector3(0.1f, -0.05f, -2), now);
        Vector2 Project(Quaternion head, float mx, float my)
        {
            var c = Vector4.Transform(new Vector4(point, 1), ScreenGeometry.View(head, 0) * ScreenGeometry.ProjectionFromTangents(f.TanX * mx, f.TanY * my, f.OffsetX, f.OffsetY));
            return new(c.X / c.W, c.Y / c.W);
        }
        var source = Reprojection.Source(f, delta, Project(now, 1, 1))!.Value;
        var expected = Project(f.Head, f.MarginX, f.MarginY);
        Assert.Equal(expected.X, source.X, 1e-4f);
        Assert.Equal(expected.Y, source.Y, 1e-4f);
        Assert.True((expected - Project(now, f.MarginX, f.MarginY)).Length() > 0.02f);
    }

    [Fact]
    public void HeadLockedFrameIsNotTurned()
    {
        var f = new FrameMeta { Flags = FrameFlags.HeadLocked, Head = Quaternion.Identity, Reference = Quaternion.Identity };
        Assert.Equal(Quaternion.Identity, Reprojection.Delta(f, Reprojection.Head(f, Quaternion.CreateFromYawPitchRoll(1, 0, 0))));
    }

    [Fact]
    public void UnknownGlassesCommandsAreBlocked()
    {
        Assert.True(VitureProtocol.IsKnownRequest(VitureProtocol.SetBrightness));
        Assert.True(VitureProtocol.IsKnownRequest(VitureProtocol.ImuControl));
        Assert.False(VitureProtocol.IsKnownRequest(0x0F01));
        Assert.False(VitureProtocol.IsKnownRequest(0xFFFF));
    }
}

public class UpdateTests
{
    private static (byte[] Certificate, Func<string, string, string> Manifest) Signer()
    {
        var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Test", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        byte[] cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)).RawData;
        return (cert, (version, hash) =>
        {
            byte[] s = key.SignData(System.Text.Encoding.ASCII.GetBytes($"BeastSpace|{version}|{hash}"), System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            return $$"""{"version":"{{version}}","sha256":"{{hash}}","signature":"{{Convert.ToBase64String(s)}}"}""";
        });
    }

    [Fact]
    public void Only_a_signed_manifest_is_accepted()
    {
        var (cert, sign) = Signer();
        string hash = new('A', 64), json = sign("1.2.3", hash);
        Assert.Equal("1.2.3", UpdateManifest.Parse(json, cert)?.Version);
        Assert.Null(UpdateManifest.Parse(json, Signer().Certificate));
        Assert.Null(UpdateManifest.Parse(json.Replace("1.2.3", "1.2.4"), cert));
        Assert.Null(UpdateManifest.Parse(json.Replace(hash, new string('B', 64)), cert));
        Assert.Null(UpdateManifest.Parse("{}", cert));
        Assert.Null(UpdateManifest.Parse("<html>", cert));
        Assert.Null(UpdateManifest.Parse(sign("../../x", hash), cert));
    }

    [Theory]
    [InlineData("0.3.1", true)]
    [InlineData("0.3.0", false)]
    [InlineData("0.2.9", false)]
    [InlineData("0.10.0", true)]
    public void Older_or_same_version_is_not_an_update(string version, bool newer) =>
        Assert.Equal(newer, new UpdateManifest(version, "", "").IsNewerThan(new Version(0, 3, 0, 0)));
}

public class LogReportTests
{
    [Fact]
    public void Private_data_is_removed_and_useful_data_stays()
    {
        string text = LogReport.Clean(@"C:\Users\Иван Петров\Desktop\x.cs код 192.168.1.20/ABCD-EFGH-JKMN-PQRS и ABCDEFGH01234567 a.b@mail.com 8.8.8.8 192.168.1.20 на DESKTOP-7 вошёл ivan, Windows 10.0.19045.0, 35CA:1201", "ivan", "DESKTOP-7");
        foreach (string s in new[] { "Петров", "ABCD", "0123", "mail", "8.8.8.8", "DESKTOP-7", "ivan" }) Assert.DoesNotContain(s, text);
        foreach (string s in new[] { "192.168.1.20", "10.0.19045.0", "35CA:1201", @"\Desktop\x.cs" }) Assert.Contains(s, text);
    }

    [Fact]
    public void Long_log_keeps_its_end_and_fits()
    {
        var random = new Random(1);
        string log = string.Join('\n', Enumerable.Range(0, 5000).Select(i => $"строка {i} {random.NextInt64():X}"));
        string packed = LogReport.Pack("шапка", log, 5000);
        Assert.InRange(packed.Length, 4000, 5000);
        string text = LogReport.Unpack(packed);
        Assert.StartsWith("шапка\n", text);
        Assert.EndsWith(log[^40..], text);
        Assert.Equal("шапка\nкоротко", LogReport.Unpack(LogReport.Pack("шапка", "коротко", 5000)));
    }
}
