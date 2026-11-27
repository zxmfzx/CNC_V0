#ifndef CNC_PBR_COMMON_INCLUDED
#define CNC_PBR_COMMON_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

// Shared sampler states keep multi-layer terrain shaders well under the 16-sampler DX11/Vulkan limit.
SAMPLER(sampler_CncLinearRepeat);
SAMPLER(sampler_CncLinearClamp);

// Global StyleDirector parameters (kept outside UnityPerMaterial to preserve 100% SRP Batcher compatibility).
float4 _CncReadabilityParams;   // x: terrainSatMul, y: propSatMul, z: unitSatMul, w: houseColorSatMul
float4 _CncReadabilityExtra;    // x: terrainLumaMin, y: terrainLumaMax, z: contactAoStrength, w: unitRimHighlight
float4 _CncFogParams;           // x: fogStart, y: fogEnd, z: heightFalloff, w: enabled
float4 _CncFogColor;            // rgb: fog color
float4 _CncCloudShadowParams;   // x: invScale, y: strength, z: velX, w: velZ
TEXTURE2D(_CncCloudShadowMap);
TEXTURECUBE(_CncEnvCubemap);
SAMPLER(sampler_CncEnvCubemap);
float4 _CncFogOfWarWorldRect;   // x: minX, y: minZ, z: invWidth, w: invHeight
float4 _CncFogOfWarParams;      // x: enabled (0/1), y: shroudBrightness, z: exploredBrightness, w: unused
float4 _CncCameraFocusPos;      // xyz: ground focus point, w: camera-to-focus distance (telephoto fog stability)
// 全局水位参数（x: 水面标高, y: 是否启用水体），供硬表面护岸与桥墩计算水线潮痕
float4 _CncWaterParams;
TEXTURE2D(_CncFogOfWarTex);

inline half CncLuminance(half3 color)
{
    return dot(color, half3(0.2126h, 0.7152h, 0.0722h));
}

inline half3 CncAdjustSaturation(half3 color, half satMul)
{
    half luma = CncLuminance(color);
    return max(half3(0.0h, 0.0h, 0.0h), lerp(half3(luma, luma, luma), color, satMul));
}

inline half3 CncClampLuminance(half3 color, half minLuma, half maxLuma)
{
    half luma = CncLuminance(color);
    if (luma <= 1e-4h)
    {
        return half3(minLuma, minLuma, minLuma);
    }
    half target = clamp(luma, minLuma, maxLuma);
    return color * (target / luma);
}

inline half CncSampleCloudShadow(float3 worldPos)
{
    half strength = (half)_CncCloudShadowParams.y;
    if (strength <= 0.001h)
    {
        return 1.0h;
    }

    float2 uv = worldPos.xz * _CncCloudShadowParams.x + _Time.y * _CncCloudShadowParams.zw;
    half cloud = SAMPLE_TEXTURE2D(_CncCloudShadowMap, sampler_CncLinearRepeat, uv).r;
    return lerp(1.0h, cloud, strength);
}

inline half3 CncApplyHeightDistanceFog(half3 color, float3 worldPos)
{
    if (_CncFogParams.w > 0.5)
    {
        float dist = _CncCameraFocusPos.w > 1.0
            ? distance(_CncCameraFocusPos.xyz, worldPos)
            : distance(_WorldSpaceCameraPos.xyz, worldPos);
        float distFactor = saturate((dist - _CncFogParams.x) / max(1.0, _CncFogParams.y - _CncFogParams.x));
        float heightAtten = exp(-max(0.0, worldPos.y) * max(0.0, _CncFogParams.z));
        half fogFactor = (half)saturate(distFactor * lerp(0.35, 1.0, heightAtten));
        color = lerp(color, (half3)_CncFogColor.rgb, fogFactor);
    }

    if (_CncFogOfWarParams.x > 0.5)
    {
        float2 fowUv = saturate((worldPos.xz - _CncFogOfWarWorldRect.xy) * _CncFogOfWarWorldRect.zw);
        half vis = SAMPLE_TEXTURE2D(_CncFogOfWarTex, sampler_CncLinearClamp, fowUv).r;
        half luma = CncLuminance(color);
        half3 desat = lerp(half3(luma, luma, luma), color, (half)_CncFogOfWarParams.z);
        half3 tacticalFogCol = desat * half3(0.86h, 0.95h, 1.10h) * (half)_CncFogOfWarParams.y;
        color = lerp(tacticalFogCol, color, smoothstep(0.02h, 0.98h, vis));
    }

    return color;
}

inline float CncAntiTileNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float4 off = frac(sin(float4(
        dot(i, float2(127.1, 311.7)),
        dot(i + float2(1.0, 0.0), float2(127.1, 311.7)),
        dot(i + float2(0.0, 1.0), float2(127.1, 311.7)),
        dot(i + float2(1.0, 1.0), float2(127.1, 311.7)))) * 43758.5453);
    return lerp(lerp(off.x, off.y, u.x), lerp(off.z, off.w, u.x), u.y);
}

inline float2 CncRotateUV(float2 uv, half angleRad)
{
    half s, c;
    sincos(angleRad, s, c);
    return float2(uv.x * c - uv.y * s, uv.x * s + uv.y * c);
}

inline half4 CncSampleAntiTiling(TEXTURE2D_PARAM(tex, samp), float2 uv, half rotRad, half blend)
{
    half4 baseSample = SAMPLE_TEXTURE2D(tex, samp, uv);
    if (blend <= 0.001h)
    {
        return baseSample;
    }

    half mask = (half)smoothstep(0.24, 0.76, CncAntiTileNoise(uv * 0.21)) * saturate(blend * 2.1h);
    float2 rotUv = CncRotateUV(uv * 0.73 + float2(0.37, 0.61), rotRad);
    half4 rotSample = SAMPLE_TEXTURE2D(tex, samp, rotUv);
    return lerp(baseSample, rotSample, mask);
}

inline half3 CncSampleAntiTilingNormal(TEXTURE2D_PARAM(tex, samp), float2 uv, half normalScale, half rotRad, half blend)
{
    half3 baseN = UnpackNormalScale(SAMPLE_TEXTURE2D(tex, samp, uv), normalScale);
    if (blend <= 0.001h)
    {
        return baseN;
    }

    half mask = (half)smoothstep(0.24, 0.76, CncAntiTileNoise(uv * 0.21)) * saturate(blend * 2.1h);
    float2 rotUv = CncRotateUV(uv * 0.73 + float2(0.37, 0.61), rotRad);
    half3 rotN = UnpackNormalScale(SAMPLE_TEXTURE2D(tex, samp, rotUv), normalScale);
    rotN.xy = (half2)CncRotateUV(rotN.xy, -rotRad);
    return normalize(lerp(baseN, rotN, mask));
}

inline half4 CncHeightBlend4(half4 weights, half4 heights, half sharpness)
{
    half s = max(0.02h, sharpness);
    half4 h = weights + heights * weights;
    half maxH = max(max(h.r, h.g), max(h.b, h.a)) - s;
    half4 blended = max(h - maxH, 0.0h);
    half sum = blended.r + blended.g + blended.b + blended.a + 1e-4h;
    return blended / sum;
}

inline InputData CncBuildInputData(float3 worldPos, half3 worldNormal, float4 shadowCoord)
{
    InputData inputData = (InputData)0;
    inputData.positionWS = worldPos;
    inputData.normalWS = NormalizeNormalPerPixel(worldNormal);
    inputData.viewDirectionWS = GetWorldSpaceNormalizeViewDir(worldPos);
    inputData.shadowCoord = shadowCoord;
    inputData.fogCoord = 0;
    inputData.vertexLighting = half3(0.0h, 0.0h, 0.0h);
    inputData.bakedGI = SampleSH(inputData.normalWS);
    inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(TransformWorldToHClip(worldPos));
    inputData.shadowMask = half4(1.0h, 1.0h, 1.0h, 1.0h);
    return inputData;
}

#endif
