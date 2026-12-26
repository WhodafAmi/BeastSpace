namespace BeastSpace.Core;

public enum PatternKind
{
    /// <summary>Только подсказка: экраны спрятаны, сквозь линзы видно комнату.</summary>
    Blank,
    /// <summary>Вертикальная линия посередине: ей целятся в отметку.</summary>
    Center,
    /// <summary>Линии поля зрения: яркая — та, с которой сейчас совмещают предмет.</summary>
    LeftLine, RightLine,
    /// <summary>Горизонтальная линия поперёк картинки.</summary>
    Level,
    /// <summary>Линия, стоящая в комнате: она не должна сдвигаться относительно настоящего края.</summary>
    Anchor,
    /// <summary>Красный знак для левого глаза, зелёный для правого.</summary>
    Eyes,
    /// <summary>Метка на заданном расстоянии для проверки глубины.</summary>
    Depth,
}

/// <summary>Полоска узора. Center и Half — в долях половины картинки очков, от −1 до 1; для узла Anchor — в тангенсах угла.</summary>
/// <param name="Eye">−1 — оба глаза, 0 — левый, 1 — правый.</param>
public readonly record struct PatternBar(float X, float Y, float HalfWidth, float HalfHeight, uint Rgb, int Eye = -1);

/// <summary>
/// Узор мастера калибровки. Рисуется в точках самой картинки, минуя поле зрения и масштаб: иначе измерение зависело бы от того, что измеряют.
/// </summary>
/// <param name="Distance">Для Anchor и Depth — на каком расстоянии стоит метка, м.</param>
public sealed record CalibrationPattern(PatternKind Kind, double Distance = 2, double? PreviewIpd = null, bool? PreviewSwap = null)
{
    /// <summary>Где стоят линии поля зрения. У самого края картинка в линзах мутнеет, ближе к центру растёт ошибка угла.</summary>
    public const float Line = 0.6f;
    private const uint Bright = 0x4DF07A, Dim = 0x1C4A2A, Red = 0xFF4040, Green = 0x40E060, White = 0xE0E0E0;

    /// <summary>Привязан к голове, а не к комнате.</summary>
    public bool HeadLocked => Kind != PatternKind.Anchor;

    /// <param name="tanX">Тангенс половины поля зрения по ширине.</param>
    /// <param name="aspect">Ширина картинки одного глаза к высоте.</param>
    public IReadOnlyList<PatternBar> Bars(float tanX, float aspect, double ipdMm)
    {
        // Четыре пикселя: тоньше линию не видно на светлом фоне, толще — теряется точность. Чётное число ложится ровно посередине.
        const float thin = 2f / 960;
        float level = thin * aspect;
        switch (Kind)
        {
            // Разрыв посередине, чтобы сам предмет не был закрыт линией.
            case PatternKind.Center: return Vertical(0, Bright);
            case PatternKind.LeftLine: return [.. Vertical(-Line, Bright), .. Vertical(Line, Dim)];
            case PatternKind.RightLine: return [.. Vertical(-Line, Dim), .. Vertical(Line, Bright)];
            case PatternKind.Level: return [new(-0.49f, 0, 0.43f, level, Bright), new(0.49f, 0, 0.43f, level, Bright)];
            case PatternKind.Anchor: return [new(0, 0, 0.0012f, 0.22f, Bright), new(-0.12f, 0, 0.0012f, 0.08f, Dim), new(0.12f, 0, 0.0012f, 0.08f, Dim)];
            case PatternKind.Eyes: return [new(-0.35f, 0, 0.09f, 0.09f * aspect, Red, 0), new(0.35f, 0, 0.09f, 0.09f * aspect, Green, 1), new(0, 0, 0.03f, level, White), new(0, 0, thin, 0.03f * aspect, White)];
            case PatternKind.Depth:
                float shift = (float)((PreviewIpd ?? ipdMm) / 2000 / Math.Max(0.3, Distance)) / tanX;
                return [new(shift, -0.25f, 0.006f, 0.25f, Bright, 0), new(-shift, -0.25f, 0.006f, 0.25f, Bright, 1)];
            default: return [];
        }

        static PatternBar[] Vertical(float x, uint color) => [new(x, 0.42f, thin, 0.36f, color), new(x, -0.42f, thin, 0.36f, color)];
    }
}
