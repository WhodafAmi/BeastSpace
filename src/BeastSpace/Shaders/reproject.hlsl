cbuffer Reproject : register(b0)
{
    row_major float4x4 Delta; // из новой камеры в камеру кадра
    float4 View;              // тангенсы половин поля зрения, сдвиг оптической оси
    float4 Frame;             // запас по краям x и y, номер глаза, число глаз
    float4 Size;              // ширина и высота кадра в пикселях
};
Texture2D Source : register(t0);
SamplerState Linear : register(s0);

struct VsOut { float4 Position : SV_Position; float2 Ndc : TEXCOORD0; };

VsOut VsMain(uint id : SV_VertexID)
{
    VsOut o;
    // Обход по часовой стрелке: иначе треугольник отбрасывается как повёрнутый изнанкой.
    o.Ndc = float2(id == 2 ? 3 : -1, id == 1 ? 3 : -1);
    o.Position = float4(o.Ndc, 0, 1);
    return o;
}

float3 Fetch(float2 uv, float2 lo, float2 hi) { return Source.SampleLevel(Linear, clamp(uv, lo, hi), 0).rgb; }

// Бикубическая выборка: при доворе текст не замыливается, как при билинейной.
float3 Bicubic(float2 uv, float2 lo, float2 hi)
{
    float2 p = uv * Size.xy, c = floor(p - 0.5) + 0.5, f = p - c;
    float2 w0 = f * (-0.5 + f * (1 - 0.5 * f)), w1 = 1 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2, t0 = (c - 1) / Size.xy, t12 = (c + w2 / w12) / Size.xy, t3 = (c + 2) / Size.xy;
    float3 r = Fetch(float2(t0.x, t0.y), lo, hi) * w0.x * w0.y + Fetch(float2(t12.x, t0.y), lo, hi) * w12.x * w0.y + Fetch(float2(t3.x, t0.y), lo, hi) * w3.x * w0.y
             + Fetch(float2(t0.x, t12.y), lo, hi) * w0.x * w12.y + Fetch(t12, lo, hi) * w12.x * w12.y + Fetch(float2(t3.x, t12.y), lo, hi) * w3.x * w12.y
             + Fetch(float2(t0.x, t3.y), lo, hi) * w0.x * w3.y + Fetch(float2(t12.x, t3.y), lo, hi) * w12.x * w3.y + Fetch(float2(t3.x, t3.y), lo, hi) * w3.x * w3.y;
    return saturate(r);
}

float4 PsMain(VsOut i) : SV_Target
{
    float3 ray = mul(float4(i.Ndc * View.xy - View.zw, -1, 0), Delta).xyz;
    if (ray.z > -1e-4) return float4(0, 0, 0, 1);
    float2 ndc = (ray.xy / -ray.z + View.zw) / (View.xy * Frame.xy);
    if (any(abs(ndc) > 1)) return float4(0, 0, 0, 1);
    float2 uv = float2(0.5 + 0.5 * ndc.x, 0.5 - 0.5 * ndc.y);
    uv.x = (uv.x + Frame.z) / Frame.w;
    float2 half_ = 0.5 / Size.xy;
    return float4(Bicubic(uv, float2(Frame.z / Frame.w, 0) + half_, float2((Frame.z + 1) / Frame.w, 1) - half_), 1);
}
