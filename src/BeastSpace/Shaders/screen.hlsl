cbuffer Screen : register(b0)
{
    row_major float4x4 Transform;
    float4 Tone;   // яркость, контраст, насыщенность, гамма
    float4 Look;   // теплота, резкость, непрозрачность, затемнение
    float4 Size;   // ширина, высота текстуры, рамка фокуса, не используется
};
Texture2D Source : register(t0);
SamplerState Aniso : register(s0);

struct VsOut { float4 Position : SV_Position; float2 Uv : TEXCOORD0; };

VsOut VsMain(float3 position : POSITION, float2 uv : TEXCOORD0)
{
    VsOut o;
    o.Position = mul(float4(position, 1), Transform);
    o.Uv = uv;
    return o;
}

float4 PsMain(VsOut i) : SV_Target
{
    float2 grad = max(fwidth(i.Uv), 1e-6);
    float2 px = max(grad, 1 / Size.xy);
    float3 c = Source.Sample(Aniso, i.Uv).rgb;
    if (Look.y > 0)
    {
        float3 blur = Source.Sample(Aniso, i.Uv + float2(px.x, 0)).rgb + Source.Sample(Aniso, i.Uv - float2(px.x, 0)).rgb
                    + Source.Sample(Aniso, i.Uv + float2(0, px.y)).rgb + Source.Sample(Aniso, i.Uv - float2(0, px.y)).rgb;
        c = saturate(c + (c - blur * 0.25) * Look.y);
    }
    c = pow(saturate(c), 1 / Tone.w);
    c = saturate((c - 0.5) * Tone.y + 0.5) * Tone.x;
    c = lerp(dot(c, float3(0.2126, 0.7152, 0.0722)).xxx, c, Tone.z);
    c *= float3(1, 1 - 0.18 * Look.x, 1 - 0.55 * Look.x) * (1 - Look.w);
    float2 edge = min(i.Uv, 1 - i.Uv) / grad;
    float d = min(edge.x, edge.y);
    if (Size.z > 0 && d < Size.z) c = float3(0.15, 0.65, 1.0);
    float a = saturate(d) * Look.z;
    return float4(saturate(c) * a, a);
}
