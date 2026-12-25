cbuffer Screen : register(b0)
{
    row_major float4x4 Transform;
    float4 Tone;   // яркость, контраст, насыщенность, гамма
    float4 Look;   // теплота, не используется, непрозрачность, затемнение
    float4 Size;   // ширина, высота текстуры, толщина рамки, 1 — есть уменьшенные копии
    float4 Frame;  // цвет рамки
    float4 Kernel; // веса фильтра, см. TextFilter; w — 1: убирать цветную кайму букв
    float4 Part;   // участок картинки для этого глаза: масштаб и начало
};
Texture2D Source : register(t0);
SamplerState Smooth : register(s0);

struct VsOut { float4 Position : SV_Position; float2 Uv : TEXCOORD0; };

VsOut VsMain(float3 position : POSITION, float2 uv : TEXCOORD0)
{
    VsOut o;
    o.Position = mul(float4(position, 1), Transform);
    o.Uv = uv;
    return o;
}

// Монитор сводится к пикселям очков широким фильтром: 6×6 проб через полпикселя вдоль настоящих осей пикселя.
// Соседние пробы всегда перекрываются, поэтому вклад точки не зависит от того, как она легла на сетку: ни лесенки, ни мерцания.
float3 Resample(float2 uv, float2 dx, float2 dy)
{
    // У 3D-картинки рядом лежит кадр другого глаза: через шов фильтр заглядывать не должен.
    float2 rim = min(0.5 / Size.xy, Part.xy * 0.5), lo = Part.zw + rim, hi = Part.zw + Part.xy - rim;
    static const float at[6] = { -1.25, -0.75, -0.25, 0.25, 0.75, 1.25 };
    float w[6] = { Kernel.z, Kernel.y, Kernel.x, Kernel.x, Kernel.y, Kernel.z };
    float rx = max(length(dx * Size.xy), 1e-4), ry = max(length(dy * Size.xy), 1e-4);
    // Экран показан крупнее своих точек: фильтр растёт до размера точки, иначе она видна квадратом.
    dx *= max(1, 1 / rx);
    dy *= max(1, 1 / ry);
    // Больше двух точек на пиксель: между пробами остались бы пропуски, берём уменьшенную копию.
    float lod = Size.w > 0 ? max(0, log2(max(rx, ry) * 0.5)) : 0;
    float3 sum = 0;
    [unroll] for (int y = 0; y < 6; y++)
    {
        float3 row = 0;
        [unroll] for (int x = 0; x < 6; x++) row += Source.SampleLevel(Smooth, clamp(uv + dx * at[x] + dy * at[y], lo, hi), lod).rgb * w[x];
        sum += row * w[y];
    }
    return sum;
}

// ClearType рисует буквы субпикселями обычного монитора: слева красная кайма, справа голубая. В очках субпиксели лежат иначе,
// и кайма видна. Её признак — соседние цвета взаимно гасятся; у настоящего цвета (ссылка, картинка) они в одну сторону,
// его не трогаем. Яркость, а с ней и чёткость букв, остаётся прежней.
float3 CleanFringe(float3 c, float2 uv, float2 dx)
{
    static const float3 luma = float3(0.2126, 0.7152, 0.0722);
    static const float w[7] = { 0.06, 0.12, 0.20, 0.24, 0.20, 0.12, 0.06 };
    float step_ = max(1, length(dx * Size.xy)) / Size.x, spread = 0;
    float3 mean = 0;
    [unroll] for (int k = 0; k < 7; k++)
    {
        float3 s = Source.SampleLevel(Smooth, uv + float2((k - 3) * step_, 0), 0).rgb;
        s -= dot(s, luma);
        mean += s * w[k];
        spread += length(s) * w[k];
    }
    float real = smoothstep(0.6, 0.95, length(mean) / max(spread, 1e-4));
    return lerp(dot(c, luma) + mean, c, real);
}

float4 PsMain(VsOut i) : SV_Target
{
    float2 dx = ddx(i.Uv), dy = ddy(i.Uv), grad = max(abs(dx) + abs(dy), 1e-6);
    float2 at = i.Uv * Part.xy + Part.zw;
    float3 c = Resample(at, dx * Part.xy, dy * Part.xy);
    if (Kernel.w > 0) c = CleanFringe(c, at, dx * Part.xy);
    c = pow(saturate(c), 1 / Tone.w);
    c = saturate((c - 0.5) * Tone.y + 0.5) * Tone.x;
    c = lerp(dot(c, float3(0.2126, 0.7152, 0.0722)).xxx, c, Tone.z);
    c *= float3(1, 1 - 0.18 * Look.x, 1 - 0.55 * Look.x) * (1 - Look.w);
    float2 edge = min(i.Uv, 1 - i.Uv) / grad;
    float d = min(edge.x, edge.y);
    if (Size.z > 0 && d < Size.z) c = Frame.rgb;
    float a = saturate(d) * Look.z;
    return float4(saturate(c) * a, a);
}
