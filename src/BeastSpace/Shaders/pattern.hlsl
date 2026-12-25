cbuffer Pattern : register(b0)
{
    row_major float4x4 Transform;
    float4 Bar;   // середина и половины размеров
    float4 Color;
};

float4 VsMain(uint id : SV_VertexID) : SV_Position
{
    float2 corner = float2(id & 1 ? 1 : -1, id >> 1 ? 1 : -1);
    return mul(float4(Bar.xy + corner * Bar.zw, 0, 1), Transform);
}

float4 PsMain() : SV_Target { return Color; }
