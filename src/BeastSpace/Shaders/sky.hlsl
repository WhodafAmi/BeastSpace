cbuffer Sky : register(b0)
{
    row_major float4x4 Head; // из камеры в пространство
    float4 View;             // тангенсы половин кадра, сдвиг оптической оси
    float4 Look;             // вид, яркость, уменьшение картинки, угол одного пикселя
};
Texture2D Photo : register(t0);
SamplerState Around : register(s0);

static const float Pi = 3.14159265;

struct VsOut { float4 Position : SV_Position; float2 Ndc : TEXCOORD0; };

VsOut VsMain(uint id : SV_VertexID)
{
    VsOut o;
    o.Ndc = float2(id == 2 ? 3 : -1, id == 1 ? 3 : -1);
    o.Position = float4(o.Ndc, 0, 1);
    return o;
}

float Hash(float3 p)
{
    p = frac(p * 0.1031);
    p += dot(p, p.zyx + 31.32);
    return frac((p.x + p.y) * p.z);
}

float Noise(float3 p)
{
    float3 c = floor(p), f = p - c;
    f = f * f * (3 - 2 * f);
    float4 a = float4(Hash(c), Hash(c + float3(1, 0, 0)), Hash(c + float3(0, 1, 0)), Hash(c + float3(1, 1, 0)));
    float4 b = float4(Hash(c + float3(0, 0, 1)), Hash(c + float3(1, 0, 1)), Hash(c + float3(0, 1, 1)), Hash(c + float3(1, 1, 1)));
    float4 m = lerp(a, b, f.z);
    float2 n = lerp(m.xz, m.yw, f.x);
    return lerp(n.x, n.y, f.y);
}

// Звёзды разбросаны по кубикам вокруг сферы. Берём только те, что у самой сферы: тогда хватает восьми соседних кубиков.
float3 Stars(float3 d, float px, float amount)
{
    static const float K = 26;
    float3 p = d * K, first = floor(p - 0.5), sum = float3(0, 0, 0);
    [loop] for (int i = 0; i < 8; i++)
    {
        float3 cell = first + float3(i & 1, (i >> 1) & 1, i >> 2);
        float3 r = float3(Hash(cell), Hash(cell + 17.3), Hash(cell + 41.7)), at = cell + r;
        float away = length(at), pick = Hash(cell + 73.9);
        if (abs(away - K) > 0.45 || pick > amount) continue;
        float t = length(d - at / away) / (px * 1.05), bright = pick / amount;
        sum += exp(-t * t) * (0.25 + 1.1 * pow(bright, 5)) * lerp(float3(1, 0.82, 0.66), float3(0.72, 0.84, 1), r.x);
    }
    return sum;
}

float3 Space(float3 d, float px)
{
    // Наклонная полоса Млечного Пути.
    float band = dot(d, normalize(float3(0.35, 0.72, 0.6))), cloud = Noise(d * 4) * 0.55 + Noise(d * 9 + 5) * 0.3 + Noise(d * 21 + 9) * 0.15;
    float milky = exp(-band * band * 14) * smoothstep(0.28, 0.8, cloud);
    return float3(0.008, 0.011, 0.022) + milky * float3(0.13, 0.13, 0.18) + milky * milky * float3(0.10, 0.05, 0.08) + Stars(d, px, 0.55 + 0.4 * milky);
}

float3 EveningSky(float3 d)
{
    static const float3 sun = normalize(float3(-0.62, 0.055, -0.78));
    float e = saturate(d.y), near = dot(d, sun) * 0.5 + 0.5;
    float3 low = lerp(float3(0.42, 0.20, 0.30), float3(1.0, 0.52, 0.22), pow(near, 5));
    float3 c = lerp(low, float3(0.32, 0.20, 0.36), smoothstep(0, 0.22, e));
    c = lerp(c, float3(0.045, 0.06, 0.16), smoothstep(0.15, 0.75, e));
    c += pow(near, 220) * float3(0.8, 0.45, 0.16) + pow(near, 24) * float3(0.22, 0.10, 0.03);
    return c;
}

float3 Sunset(float3 d, float px)
{
    static const float3 sun = normalize(float3(-0.62, 0.055, -0.78));
    float3 up = float3(d.x, abs(d.y), d.z);
    float3 c = EveningSky(up);
    c = lerp(c, float3(1.6, 1.4, 1.0), smoothstep(0.027 + px, 0.027 - px, length(up - sun)));
    c += Stars(up, px, 0.25) * smoothstep(0.35, 0.8, up.y) * 0.7;
    // Вода: отражение темнее и рассыпано рябью, которая мельчает к горизонту.
    if (d.y < 0)
    {
        float away = 1 / max(-d.y, 0.004), ripple = Noise(float3(d.x * away * 1.3, d.z * away * 1.3, 3)) - 0.5, calm = saturate(-d.y * 9);
        float3 bent = normalize(float3(d.x, -d.y + ripple * 0.12 * calm, d.z));
        c = EveningSky(float3(bent.x, abs(bent.y), bent.z)) * lerp(0.75, 0.32, saturate(-d.y * 2.2));
    }
    return lerp(c, float3(0.55, 0.30, 0.24), 0.35 * exp(-abs(d.y) * 60));
}

// Острые вершины: сложенные «домики» разной ширины.
float Peaks(float a)
{
    float s = 0;
    s += (1 - abs(sin(a * 3.5 + 0.6))) * 0.42;
    s += (1 - abs(sin(a * 6.5 + 1.9))) * 0.30;
    s += (1 - abs(sin(a * 14.5 + 0.3))) * 0.14;
    s += (1 - abs(sin(a * 31.5 + 2.4))) * 0.07;
    s += (1 - abs(sin(a * 70.5 + 1.1))) * 0.03;
    return s;
}

float Ridge(float a, float3 k, float3 shift) { return sin(a * k.x + shift.x) * 0.5 + sin(a * k.y + shift.y) * 0.28 + sin(a * k.z + shift.z) * 0.13 + abs(sin(a * k.y * 1.0 + shift.z)) * 0.3; }

float3 Mountains(float3 d, float px)
{
    float a = atan2(d.x, -d.z), e = asin(clamp(d.y, -1, 1));
    float3 c = lerp(float3(0.62, 0.66, 0.74), float3(0.13, 0.24, 0.45), smoothstep(-0.02, 0.75, e));
    c = lerp(c, float3(0.86, 0.74, 0.66), 0.55 * exp(-abs(e) * 7));
    float cloud = Noise(float3(d.x * 3, d.y * 14, d.z * 3)) * 0.6 + Noise(float3(d.x * 7, d.y * 30, d.z * 7)) * 0.4;
    c = lerp(c, float3(0.93, 0.88, 0.86), smoothstep(0.55, 0.9, cloud) * 0.45 * smoothstep(0.02, 0.2, e) * smoothstep(0.9, 0.3, e));
    // Горы от дальних к ближним: дальние светлее из-за дымки. Частоты целые, поэтому хребты сходятся за спиной без шва.
    float h1 = 0.055 + 0.16 * Peaks(a), h2 = 0.045 + 0.045 * Ridge(a, float3(4, 11, 29), float3(2.2, 0.3, 4.1)), h3 = -0.045 + 0.040 * Ridge(a, float3(3, 9, 23), float3(5.0, 3.1, 1.3));
    float edge = px * 0.75;
    // Снег лежит выше одной и той же высоты, а в ложбинах спускается ниже.
    float3 on = float3(d.x * 40, e * 55, d.z * 40);
    float rough = Noise(on) * 0.6 + Noise(on * 2.7) * 0.4;
    float3 snow = lerp(float3(0.36, 0.43, 0.56), float3(0.80, 0.83, 0.90), smoothstep(0.40, 0.60, rough + (e - 0.105) * 9));
    snow = lerp(float3(0.52, 0.58, 0.68), snow, smoothstep(0.0, 0.10, e));
    c = lerp(snow, c, smoothstep(h1 - edge, h1 + edge, e));
    c = lerp(lerp(float3(0.36, 0.44, 0.52), float3(0.22, 0.31, 0.40), saturate((h2 - e) * 9)), c, smoothstep(h2 - edge, h2 + edge, e));
    float trees = h3 + 0.005 * Noise(float3(d.x * 150, 2, d.z * 150)) + 0.004 * Noise(float3(d.x * 420, 5, d.z * 420));
    c = lerp(lerp(float3(0.10, 0.17, 0.18), float3(0.035, 0.06, 0.06), saturate((h3 - e) * 4)), c, smoothstep(trees - edge, trees + edge, e));
    return c;
}

float3 GridRoom(float3 d, float px)
{
    float3 c = lerp(float3(0.045, 0.05, 0.075), float3(0.012, 0.014, 0.024), smoothstep(0, 0.6, abs(d.y)));
    c += float3(0.07, 0.16, 0.26) * exp(-abs(d.y) * 26);
    if (d.y < -0.004)
    {
        float2 at = d.xz / -d.y * 1.2;
        // Насколько клетка сжата перспективой: от этого зависит толщина линии в клетках.
        float far = length(at), wide = px * (1.44 + far * far) / 1.2;
        float2 near = abs(frac(at - 0.5) - 0.5);
        float rim = max(0.012, wide);
        float2 on = smoothstep(rim + wide, rim - wide * 0.2, near) * saturate(0.03 / rim);
        c += float3(0.10, 0.42, 0.72) * max(on.x, on.y) * exp(-far * 0.16) * 0.8;
    }
    return c;
}

float3 Picture(float3 d)
{
    float2 uv = float2(atan2(d.x, -d.z) / (2 * Pi) + 0.5, acos(clamp(d.y, -1, 1)) / Pi);
    return Photo.SampleLevel(Around, uv, Look.z).rgb;
}

float4 PsMain(VsOut i) : SV_Target
{
    float3 d = normalize(mul(float4(i.Ndc * View.xy - View.zw, -1, 0), Head).xyz);
    float px = Look.w;
    float3 c = Look.x < 1.5 ? Space(d, px) : Look.x < 2.5 ? Sunset(d, px) : Look.x < 3.5 ? Mountains(d, px) : Look.x < 4.5 ? GridRoom(d, px) : Picture(d);
    // Без шума плавные переходы в 8 битах идут ступеньками.
    return float4(saturate(c * Look.y + (Hash(float3(i.Position.xy, 1)) - 0.5) / 200), 1);
}
