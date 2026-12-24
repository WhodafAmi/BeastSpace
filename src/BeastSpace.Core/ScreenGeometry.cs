using System.Numerics;
using System.Runtime.InteropServices;

namespace BeastSpace.Core;

[StructLayout(LayoutKind.Sequential)]
public readonly record struct ScreenVertex(Vector3 Position, Vector2 Uv);

/// <summary>Геометрия экранов и камеры. Правая система: X вправо, Y вверх, взгляд вдоль −Z, единицы — метры.</summary>
public static class ScreenGeometry
{
    public const int Columns = 64;
    /// <summary>Пикселей по ширине на один глаз.</summary>
    public const int PanelWidth = 1920;

    /// <summary>Полоса треугольников панели в её собственных координатах, центр в нуле, лицом к +Z.</summary>
    public static ScreenVertex[] BuildMesh(ScreenConfig s)
    {
        var v = new ScreenVertex[(Columns + 1) * 2];
        for (int i = 0; i <= Columns; i++)
        {
            float u = i / (float)Columns;
            v[i * 2] = new(PointOn(s, u - 0.5f, 0.5f), new Vector2(u, 0));
            v[i * 2 + 1] = new(PointOn(s, u - 0.5f, -0.5f), new Vector2(u, 1));
        }
        return v;
    }

    /// <summary>Точка панели в её координатах; x и y — доли ширины и высоты от −0,5 до 0,5.</summary>
    public static Vector3 PointOn(ScreenConfig s, float x, float y)
    {
        float w = (float)s.WidthMeters, arc = x * w, curve = (float)Math.Clamp(s.Curvature / 100, 0, 1);
        if (curve <= 0.001f) return new Vector3(arc, y * (float)s.HeightMeters, 0);
        float r = MathF.Max((float)s.Distance / curve, w / (2 * MathF.PI));
        return new Vector3(r * MathF.Sin(arc / r), y * (float)s.HeightMeters, r * (1 - MathF.Cos(arc / r)));
    }

    public static Matrix4x4 World(ScreenConfig s, SpaceSurface surface = SpaceSurface.Cylinder)
    {
        var tilt = Matrix4x4.CreateFromYawPitchRoll(-Rad(s.TiltY), Rad(s.TiltX), -Rad(s.Roll));
        if (surface == SpaceSurface.Sphere) return tilt * Matrix4x4.CreateTranslation(0, 0, -(float)s.Distance) * Matrix4x4.CreateFromYawPitchRoll(-Rad(s.Yaw), Rad(s.Pitch), 0);
        // Ровная стена: панель поднимается, но остаётся вертикальной, поэтому ряды не сходятся клином.
        float up = (float)s.Distance * MathF.Tan(Rad(Math.Clamp(s.Pitch, -80, 80)));
        return tilt * Matrix4x4.CreateTranslation(0, up, -(float)s.Distance) * Matrix4x4.CreateRotationY(-Rad(s.Yaw));
    }

    /// <summary>От оси поворота шеи до глаз: выше на 7,5 см и впереди на 9 см.</summary>
    public static readonly Vector3 NeckToEyes = new(0, 0.075f, -0.09f);

    /// <summary>
    /// Вид для глаза, смещённого по горизонтали на eyeOffset метров. С моделью шеи глаза при повороте головы ещё и
    /// смещаются, как настоящие, — без этого ближние экраны чуть ехали бы вслед за головой.
    /// </summary>
    public static Matrix4x4 View(Quaternion head, float eyeOffset, bool neck = false)
    {
        var turn = Matrix4x4.CreateFromQuaternion(Quaternion.Conjugate(head));
        if (neck) turn = Matrix4x4.CreateTranslation(NeckToEyes) * turn * Matrix4x4.CreateTranslation(-NeckToEyes);
        return turn * Matrix4x4.CreateTranslation(-eyeOffset, 0, 0);
    }

    /// <summary>Горизонтальный тангенс половины поля зрения из паспортной диагонали панели 16:10.</summary>
    public static float TanHalfHorizontal(double fovDiagonal) =>
        (float)(Math.Tan(fovDiagonal * Math.PI / 360) * 16 / Math.Sqrt(16 * 16 + 10 * 10));

    public static Matrix4x4 Projection(double fovDiagonal, double zoomPercent, float eyeWidth, float eyeHeight, double offsetXDeg = 0, double offsetYDeg = 0)
    {
        float tx = TanHalfHorizontal(fovDiagonal) / (float)(zoomPercent / 100);
        return ProjectionFromTangents(tx, tx * eyeHeight / eyeWidth, MathF.Tan(Rad(offsetXDeg)), MathF.Tan(Rad(offsetYDeg)));
    }

    /// <summary>Проекция по тангенсам половин поля зрения и сдвигу оптической оси.</summary>
    public static Matrix4x4 ProjectionFromTangents(float tx, float ty, float ox, float oy)
    {
        const float near = 0.05f, far = 100f;
        return Matrix4x4.CreatePerspectiveOffCenter((-tx - ox) * near, (tx - ox) * near, (-ty - oy) * near, (ty - oy) * near, near, far);
    }

    /// <summary>Пересечение взгляда с экраном: координаты 0..1 или null.</summary>
    public static Vector2? HitTest(ScreenConfig s, Quaternion head, SpaceSurface surface = SpaceSurface.Cylinder)
    {
        Matrix4x4.Invert(World(s, surface), out var inv);
        var origin = Vector3.Transform(Vector3.Zero, inv);
        var dir = Vector3.TransformNormal(Vector3.Transform(-Vector3.UnitZ, head), inv);
        float w = (float)s.WidthMeters, h = (float)s.HeightMeters;
        float curve = (float)Math.Clamp(s.Curvature / 100, 0, 1);
        float t, arc;
        if (curve > 0.001f)
        {
            float r = MathF.Max((float)s.Distance / curve, w / (2 * MathF.PI));
            // Цилиндр x² + (z − r)² = r², ось вертикальна.
            float ox = origin.X, oz = origin.Z - r;
            float a = dir.X * dir.X + dir.Z * dir.Z, b = ox * dir.X + oz * dir.Z, c = ox * ox + oz * oz - r * r;
            float d = b * b - a * c;
            if (a < 1e-9f || d < 0) return null;
            t = (-b + MathF.Sqrt(d)) / a;
            var p = origin + dir * t;
            arc = MathF.Atan2(p.X, r - p.Z) * r;
        }
        else
        {
            if (MathF.Abs(dir.Z) < 1e-6f) return null;
            t = -origin.Z / dir.Z;
            arc = origin.X + dir.X * t;
        }
        if (t <= 0) return null;
        float y = origin.Y + dir.Y * t;
        var uv = new Vector2(arc / w + 0.5f, 0.5f - y / h);
        return uv.X is >= 0 and <= 1 && uv.Y is >= 0 and <= 1 ? uv : null;
    }

    private static float Rad(double deg) => (float)(deg * Math.PI / 180);
}

/// <summary>Веса фильтра, которым монитор сводится к пикселям очков: шесть проб на ось через полпикселя, симметрично от центра.</summary>
public static class TextFilter
{
    /// <summary>Веса проб на 0,25, 0,75 и 1,25 пикселя от центра; сумма всех шести равна 1.</summary>
    /// <param name="sharpness">0 — мягко, 25 — обычно, дальше отрицательные края подчёркивают контуры.</param>
    public static System.Numerics.Vector4 Weights(double sharpness)
    {
        double s = Math.Clamp(sharpness, 0, 150), soft = Math.Max(0, 1 - s / 25), b = soft / 3, c = s <= 25 ? 0.5 - soft / 6 : 0.5 + (s - 25) / 125 * 0.9;
        double w0 = Cubic(0.25, b, c), w1 = Cubic(0.75, b, c), w2 = Cubic(1.25, b, c), sum = 2 * (w0 + w1 + w2);
        return new((float)(w0 / sum), (float)(w1 / sum), (float)(w2 / sum), 0);
    }

    /// <summary>Кубическое ядро Митчелла — Нетравали.</summary>
    private static double Cubic(double x, double b, double c) => x < 1
        ? ((12 - 9 * b - 6 * c) * x * x * x + (-18 + 12 * b + 6 * c) * x * x + 6 - 2 * b) / 6
        : x < 2 ? ((-b - 6 * c) * x * x * x + (6 * b + 30 * c) * x * x + (-12 * b - 48 * c) * x + 8 * b + 24 * c) / 6 : 0;
}
