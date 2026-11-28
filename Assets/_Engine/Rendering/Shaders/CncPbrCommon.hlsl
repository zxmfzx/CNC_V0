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

// 提供二维平滑值噪声函数供抗平铺采样与战争迷雾边缘羽化共用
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

// 采样统一的世界空间流动噪声扰动迷雾三态遮罩：x=实时可见, y=已探索, z=极细柔和视野边界线, w=飘动薄云密度
inline half4 CncSampleFogVisibility(float3 worldPos)
{
    if (_CncFogOfWarParams.x <= 0.5)
    {
        return half4(1.0h, 1.0h, 0.0h, 0.0h);
    }

    // 世界空间低频流动云雾噪声扰动 UV（约 ±5.5m），彻底打散呆板的正圆“探照灯光圈”
    float tFlow = _Time.y * 0.14;
    float2 nUvA = worldPos.xz * 0.036 + float2(tFlow, -tFlow * 0.72);
    float2 nUvB = worldPos.xz * 0.088 + float2(-tFlow * 0.65, tFlow * 0.85) + float2(11.3, 4.7);
    float warpX = (CncAntiTileNoise(nUvA) - 0.5) * 2.0 + (CncAntiTileNoise(nUvB) - 0.5) * 0.85;
    float warpZ = (CncAntiTileNoise(nUvA + float2(19.7, 7.3)) - 0.5) * 2.0 + (CncAntiTileNoise(nUvB + float2(5.1, 13.9)) - 0.5) * 0.85;
    float2 warpedXZ = worldPos.xz + float2(warpX, warpZ) * 4.2;

    float2 fowUv = saturate((warpedXZ - _CncFogOfWarWorldRect.xy) * _CncFogOfWarWorldRect.zw);
    half2 fowSample = SAMPLE_TEXTURE2D(_CncFogOfWarTex, sampler_CncLinearClamp, fowUv).rg;
    half vis = fowSample.r;
    half expMask = max(vis, fowSample.g);

    // 叠入柔和飘动薄云层，用于迷雾内轻度大气层次与边界细微有机呼吸感
    half cloudVeil = (half)(CncAntiTileNoise(worldPos.xz * 0.022 + float2(tFlow * 0.45, tFlow * 0.30)) * 0.65
                          + CncAntiTileNoise(worldPos.xz * 0.062 + float2(-tFlow * 0.35, tFlow * 0.50)) * 0.35);
    half edgeJitter = (cloudVeil - 0.5h) * 0.14h;
    half softVis = smoothstep(0.06h, 0.94h, saturate(vis + edgeJitter * vis * (1.0h - vis) * 4.0h));
    half softExp = smoothstep(0.06h, 0.94h, saturate(expMask + edgeJitter * expMask * (1.0h - expMask) * 4.0h));

    // 在实时视野交界中线（softVis ≈ 0.50）生成一条极细、锐利克制的淡青/浅白战术边界线（不再形成宽晕边）
    half distFromLine = (softVis - 0.50h) / 0.028h;
    half contour = exp(-distFromLine * distFromLine) * smoothstep(0.18h, 0.36h, softVis) * (1.0h - smoothstep(0.64h, 0.82h, softVis));
    contour *= lerp(0.78h, 1.05h, cloudVeil);

    return half4(softVis, softExp, contour, cloudVeil);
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
        half4 fow = CncSampleFogVisibility(worldPos);
        half softVis = fow.x;
        half softExp = fow.y;
        half contour = fow.z;
        half cloudVeil = fow.w;

        half luma = CncLuminance(color);
        half shroudBright = _CncFogOfWarParams.y > 0.01 ? (half)_CncFogOfWarParams.y : 0.58h;
        half exploredBright = _CncFogOfWarParams.z > 0.01 ? (half)_CncFogOfWarParams.z : 0.80h;
        half exploredSat = _CncFogOfWarParams.w > 0.01 ? (half)_CncFogOfWarParams.w : 0.58h;

        // 1) 已探索区：保持 80% 明亮通透，通过适度降饱和 + 晴空冷蓝微调区分实时视野
        half cloudBreath = lerp(0.96h, 1.04h, cloudVeil);
        half3 exploredDesat = lerp(half3(luma, luma, luma), color, exploredSat);
        half3 exploredCol = exploredDesat * half3(0.90h, 0.96h, 1.07h) * exploredBright * cloudBreath;

        // 2) 未探索区：保持 58% 高可见度不发黑，适度保留 44% 原地貌色相以便迷雾下依然清晰分辨沙地与灰白护岸
        half3 shroudDesat = lerp(half3(luma, luma, luma), color, 0.44h);
        half3 mistTint = half3(0.20h, 0.30h, 0.42h) * lerp(0.92h, 1.10h, cloudVeil);
        half3 shroudCol = lerp(shroudDesat * half3(0.86h, 0.94h, 1.06h) * shroudBright, mistTint, 0.22h);

        half3 fogged = lerp(shroudCol, exploredCol, softExp);
        color = lerp(fogged, color, softVis);

        // 3) 在实时视野交界叠加一条精致克制的细淡青白边界线（冷色干净，不把暖沙泛黄晕亮）
        half3 lineTint = lerp(color, half3(0.74h, 0.92h, 0.99h), 0.58h) + half3(0.05h, 0.09h, 0.12h);
        color = lerp(color, lineTint, contour * 0.42h);
    }

    return color;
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
