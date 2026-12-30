// DXGI duplicates HDR desktops as linear scRGB (80 nits = 1).
// Preserve diffuse colors, compress highlights above a soft knee, then
// transfer to sRGB before D3D11's BT.709 RGB -> NV12 video processing.
Texture2D<float4> desktop : register(t0);
RWTexture2D<unorm float4> outputColor : register(u0);

[numthreads(8, 8, 1)]
void main(uint3 tid : SV_DispatchThreadID)
{
    uint width, height;
    desktop.GetDimensions(width, height);
    if (tid.x >= width || tid.y >= height) return;
    float3 rgb = max(desktop[tid.xy].rgb, 0.0);
    float peak = max(max(rgb.r, rgb.g), rgb.b);
    if (peak > 0.8)
    {
        float excess = peak - 0.8;
        rgb *= (0.8 + 0.2 * excess / (0.2 + excess)) / peak;
    }
    float3 srgb = lerp(12.92 * rgb, 1.055 * pow(rgb, 1.0 / 2.4) - 0.055, step(0.0031308, rgb));
    outputColor[tid.xy] = float4(srgb, 1.0);
}
