using System.Numerics;

namespace BeastSpace.Core;

/// <summary>Как в картинке экрана лежат кадры для левого и правого глаза.</summary>
public enum ScreenContent
{
    Flat,
    /// <summary>Рядом, каждый сжат вдвое по ширине: так устроено большинство 3D-фильмов и роликов.</summary>
    SideBySide,
    /// <summary>Друг над другом, каждый сжат вдвое по высоте.</summary>
    OverUnder,
    /// <summary>Рядом без сжатия: картинка вдвое шире обычной, например игра в окне 3840×1080.</summary>
    WideSideBySide,
}

/// <summary>Какую часть экрана показывать каждому глазу.</summary>
public static class StereoContent
{
    /// <summary>Масштаб (x, y) и начало (z, w) участка в долях картинки. В 2D оба глаза видят левый кадр.</summary>
    /// <param name="eye">0 — левый, 1 — правый.</param>
    public static Vector4 Part(ScreenContent content, int eye, bool swap)
    {
        float second = (eye == 1) != swap ? 0.5f : 0;
        return content switch
        {
            ScreenContent.SideBySide or ScreenContent.WideSideBySide => new(0.5f, 1, second, 0),
            ScreenContent.OverUnder => new(1, 0.5f, 0, second),
            _ => new(1, 1, 0, 0),
        };
    }

    /// <summary>Точка взгляда на экране → точка исходной картинки: на 3D-экране курсор живёт в кадре левого глаза.</summary>
    public static Vector2 ToSource(ScreenConfig s, Vector2 uv)
    {
        var p = Part(s.Content, 0, s.SwapEyes);
        return new(uv.X * p.X + p.Z, uv.Y * p.Y + p.W);
    }

    public static ScreenContent Next(ScreenContent content) => (ScreenContent)(((int)content + 1) % 4);

    public static string Name(ScreenContent content) => content switch
    {
        ScreenContent.SideBySide => "3D: кадры рядом (SBS)",
        ScreenContent.OverUnder => "3D: кадры друг над другом (OU)",
        ScreenContent.WideSideBySide => "3D: рядом без сжатия (Full SBS)",
        _ => "Обычная картинка",
    };
}

/// <summary>Что видно вокруг экранов. В Beast чёрный цвет прозрачен, поэтому «нет» — это комната за линзами.</summary>
public enum SpaceBackground { None, Stars, Sunset, Mountains, Grid, Photo }
