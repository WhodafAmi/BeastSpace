using BeastSpace.Platform;
using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BeastSpace.Core;
using BeastSpace.Rendering;

namespace BeastSpace.Bridge;

internal sealed class MotionTrace
{
    private readonly record struct Row(long Time, FrameMeta Frame, HeadPose Raw, HeadPose Smooth, Quaternion Final, FrameImage? Shot);
    private readonly List<Row> _rows = new(1600);
    private int _shots, _width, _hz;
    public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool NeedImage => !Done.Task.IsCompleted && _shots < 3 && _rows.Count > 0 &&
        Stopwatch.GetElapsedTime(_rows[0].Time).TotalSeconds >= 2 + 3 * _shots;

    public void Add(long time, FrameMeta frame, HeadPose raw, HeadPose smooth, Quaternion final, FrameImage? shot, int width, int hz)
    {
        if (Done.Task.IsCompleted) return;
        _width = width;
        _hz = hz;
        if (shot != null) _shots++;
        _rows.Add(new(time, frame, raw, smooth, final, shot));
        if (Stopwatch.GetElapsedTime(_rows[0].Time, time).TotalSeconds >= 10 || _rows.Count >= 4000) Done.TrySetResult();
    }

    private static double Degrees(Quaternion from, Quaternion to)
    {
        var q = Quaternion.Conjugate(from) * to;
        return 2 * Math.Atan2(new Vector3(q.X, q.Y, q.Z).Length(), Math.Abs(q.W)) * 180 / Math.PI;
    }

    private static string Q(Quaternion q) => FormattableString.Invariant($"{q.X:R},{q.Y:R},{q.Z:R},{q.W:R}");

    public byte[] Archive()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            var csv = new StringBuilder("ms,dtMs,tag,repeat,imuValid,imuAgeMs,gyroDegSec,rawStepDeg,smoothStepDeg,renderStepDeg,finalStepDeg,correctionDeg,centerStepPx,smoothing,predictMs,flags,rawX,rawY,rawZ,rawW,smoothX,smoothY,smoothZ,smoothW,renderX,renderY,renderZ,renderW,finalX,finalY,finalZ,finalW,image\n");
            var moves = new List<double>();
            int repeats = 0, late = 0, invalid = 0;
            for (int i = 0; i < _rows.Count; i++)
            {
                var r = _rows[i];
                var prev = _rows[Math.Max(i - 1, 0)];
                var f = r.Frame;
                double ms = Stopwatch.GetElapsedTime(_rows[0].Time, r.Time).TotalMilliseconds;
                double dt = Stopwatch.GetElapsedTime(prev.Time, r.Time).TotalMilliseconds;
                double age = r.Raw.Valid ? Stopwatch.GetElapsedTime(r.Raw.Ticks, r.Time).TotalMilliseconds : -1;
                bool repeat = i > 0 && prev.Frame.Tag == f.Tag;
                if (repeat) repeats++;
                if (!r.Raw.Valid) invalid++;
                double step = Degrees(prev.Final, r.Final);
                var ray = Vector3.Transform(-Vector3.UnitZ, Quaternion.Conjugate(r.Final) * prev.Final);
                double eyeWidth = _width / (f.Flags.HasFlag(FrameFlags.Stereo) ? 2d : 1d);
                double px = eyeWidth / (2 * f.TanX) * Math.Sqrt(ray.X * ray.X + ray.Y * ray.Y) / Math.Max(0.001, -ray.Z);
                if (i > 0 && r.Shot == null && prev.Shot == null)
                {
                    if (dt > 1600d / _hz) late++;
                    if (r.Raw.Valid && prev.Raw.Valid && r.Raw.AngularVelocity.Length() < 0.01f) moves.Add(px);
                }
                string image = "";
                if (r.Shot is { } shot)
                {
                    image = $"frame-{i:D4}.jpg";
                    var enc = new JpegBitmapEncoder { QualityLevel = 92 };
                    enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(shot.Width, shot.Height, 96, 96, PixelFormats.Bgr32, null, shot.Pixels, shot.Width * 4)));
                    using var jpg = new MemoryStream();
                    enc.Save(jpg);
                    using var output = zip.CreateEntry(image, CompressionLevel.NoCompression).Open();
                    output.Write(jpg.GetBuffer(), 0, (int)jpg.Length);
                }
                csv.AppendLine(FormattableString.Invariant($"{ms:F3},{dt:F3},{f.Tag},{(repeat?1:0)},{(r.Raw.Valid?1:0)},{age:F3},{r.Raw.AngularVelocity.Length()*180/Math.PI:F5},{Degrees(prev.Raw.Orientation,r.Raw.Orientation):F6},{Degrees(prev.Smooth.Orientation,r.Smooth.Orientation):F6},{Degrees(prev.Frame.Head,f.Head):F6},{step:F6},{Degrees(f.Head,r.Final):F6},{px:F4},{f.Smoothing:F3},{f.PredictionSeconds*1000:F1},{(int)f.Flags},{Q(r.Raw.Orientation)},{Q(r.Smooth.Orientation)},{Q(f.Head)},{Q(r.Final)},{image}"));
            }
            moves.Sort();
            string p95 = moves.Count == 0 ? "нет данных" : $"{moves[(int)((moves.Count-1)*0.95)]:F3} пикс.";
            using (var writer = new StreamWriter(zip.CreateEntry("frames.csv").Open())) writer.Write(csv);
            using var info = new StreamWriter(zip.CreateEntry("summary.txt").Open(), Encoding.UTF8);
            info.WriteLine($"Показ {_hz} Гц. Кадров {_rows.Count}, повторов исходного кадра {repeats}, без IMU {invalid}, интервалов длиннее 1,6 периода {late}.");
            info.WriteLine($"При скорости ниже 0,57°/с ({moves.Count} пар) 95-й процентиль расчётного смещения центра за кадр: {p95}.");
            info.WriteLine("Смещение рассчитано по повороту камеры, не по содержимому. Повтор кадра возможен на неподвижном рабочем столе. Снимки и следующий такт исключены из статистики. Время измерено после Present, до оптики.");
        }
        return buffer.Length < 15 * 1024 * 1024 ? buffer.ToArray() : [];
    }
}
