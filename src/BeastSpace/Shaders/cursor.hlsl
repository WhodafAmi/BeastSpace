cbuffer Cursor : register(b0) { float4 Rect; };
Texture2D Shape : register(t0);
SamplerState Point : register(s0);
struct VsOut { float4 Position : SV_Position; float2 Uv : TEXCOORD0; };
VsOut VsMain(uint id : SV_VertexID)
{
    VsOut o;
    o.Uv = float2(id & 1, id >> 1);
    o.Position = float4(lerp(Rect.xy, Rect.zw, o.Uv), 0, 1);
    return o;
}
float4 PsMain(VsOut i) : SV_Target { return Shape.Sample(Point, i.Uv); }
