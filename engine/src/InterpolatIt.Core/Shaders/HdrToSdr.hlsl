// A frame captured from a display in HDR (scRGB: linear light, BT.709 primaries, 1.0 = 80 nits) back to the window's
// own sRGB picture. Scale = 80 / SDR white level: the window's white becomes 1.0. Brighter values (an HDR video's
// highlights) and colours outside sRGB are clipped, as an SDR display shows them.
Texture2D<float4> Source : register(t0);

cbuffer Settings : register(b0)
{
    float Scale;
    float3 Padding;
};

float4 main(float4 position : SV_Position) : SV_Target
{
    float3 linearLight = saturate(Source.Load(int3(position.xy, 0)).rgb * Scale);
    float3 low = linearLight * 12.92;
    float3 high = 1.055 * pow(linearLight, 1.0 / 2.4) - 0.055;
    return float4(linearLight <= 0.0031308 ? low : high, 1.0);
}
