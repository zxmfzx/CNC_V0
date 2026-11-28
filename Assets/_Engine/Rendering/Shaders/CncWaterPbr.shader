Shader "CNC/WaterPbr"
{
    Properties
    {
        _ShallowColor ("Shallow Color", Color) = (0.15,0.48,0.56,1)
        _DeepColor ("Deep Color", Color) = (0.03,0.14,0.26,1)
        _FoamColor ("Foam Color", Color) = (0.88,0.94,0.98,1)
        _WaveParams ("Wave (Height, Scale, Speed, AbsorptionDepth)", Vector) = (0.10,0.24,0.70,6.5)
        _OpticalParams ("Optical (Refraction, Caustics, FoamIntensity, Smoothness)", Vector) = (0.08,0.40,1.05,0.92)
        _BumpMap ("Water Normal A", 2D) = "bump" {}
        _DetailBumpMap ("Water Normal B", 2D) = "bump" {}
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent"
        }

        HLSLINCLUDE
        #include "CncPbrCommon.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"

        CBUFFER_START(UnityPerMaterial)
            half4 _ShallowColor;
            half4 _DeepColor;
            half4 _FoamColor;
            float4 _WaveParams;
            float4 _OpticalParams;
        CBUFFER_END

        TEXTURE2D(_BumpMap);
        TEXTURE2D(_DetailBumpMap);
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float4 screenPos  : TEXCOORD1;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float waveT = _Time.y * _WaveParams.z;
                float waveA = sin(dot(posWS.xz, float2(0.16, 0.11)) + waveT * 0.95);
                float waveB = sin(dot(posWS.xz, float2(-0.09, 0.19)) - waveT * 0.78);
                posWS.y += (waveA * 0.58 + waveB * 0.42) * _WaveParams.x;

                output.positionWS = posWS;
                output.positionCS = TransformWorldToHClip(posWS);
                output.screenPos = ComputeScreenPos(output.positionCS);
                return output;
            }

            inline float CncWaterHash(float2 p)
            {
                p = frac(p * float2(123.34, 456.21));
                p += dot(p, p + 45.32);
                return frac(p.x * p.y);
            }

            inline float CncWaterNoise(float2 p)
            {
                float2 i = floor(p);
                float2 f = frac(p);
                f = f * f * (3.0 - 2.0 * f);
                float a = CncWaterHash(i);
                float b = CncWaterHash(i + float2(1.0, 0.0));
                float c = CncWaterHash(i + float2(0.0, 1.0));
                float d = CncWaterHash(i + float2(1.0, 1.0));
                return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float2 screenUV = input.screenPos.xy / max(1e-5, input.screenPos.w);
                float rawDepth = SampleSceneDepth(screenUV);
                #if defined(UNITY_REVERSED_Z)
                    float orthoScene01 = 1.0 - rawDepth;
                    float orthoWater01 = 1.0 - input.positionCS.z;
                #else
                    float orthoScene01 = rawDepth;
                    float orthoWater01 = input.positionCS.z;
                #endif
                float sceneEyeDepth = unity_OrthoParams.w > 0.5
                    ? lerp(_ProjectionParams.y, _ProjectionParams.z, orthoScene01)
                    : LinearEyeDepth(rawDepth, _ZBufferParams);
                float waterEyeDepth = unity_OrthoParams.w > 0.5
                    ? lerp(_ProjectionParams.y, _ProjectionParams.z, orthoWater01)
                    : LinearEyeDepth(input.positionCS.z, _ZBufferParams);
                float eyeDepthDiff = max(0.0, sceneEyeDepth - waterEyeDepth);
                // 通过深度图还原水底世界坐标并提取真实世界垂直水深，彻底消除斜视角与陡墙上的欠采样 1px 白线伪影
                float3 scenePosWS = ComputeWorldSpacePosition(screenUV, rawDepth, UNITY_MATRIX_I_VP);
                bool validDepthHit =
                #if defined(UNITY_REVERSED_Z)
                    rawDepth > 0.0001;
                #else
                    rawDepth < 0.9999;
                #endif
                float verticalDepth = validDepthHit ? max(0.0, input.positionWS.y - scenePosWS.y) : eyeDepthDiff;
                float waterDepth = min(eyeDepthDiff, verticalDepth);

                float t = _Time.y * _WaveParams.z;
                float sc = _WaveParams.y * 2.4;

                // Use FOV-compensated logical altitude so 20-deg telephoto keeps crisp ripples matching 42-deg 3D view.
                float actualFocusDist = max(1.0, distance(_WorldSpaceCameraPos.xyz, _CncCameraFocusPos.xyz));
                float logicalFocusAlt = _CncCameraFocusPos.w > 1.0 ? _CncCameraFocusPos.w : waterEyeDepth * 0.72;
                float logicalWaterDist = unity_OrthoParams.w > 0.5
                    ? logicalFocusAlt
                    : waterEyeDepth * (logicalFocusAlt / actualFocusDist);
                float highAltT = saturate((logicalWaterDist - 62.0) / 135.0);
                float chopFade = lerp(1.0, 0.42, highAltT);
                float2 wp = input.positionWS.xz;
                float2 wpWarp = wp + float2(CncWaterNoise(wp * 0.022 + 3.1) - 0.5, CncWaterNoise(wp * 0.024 + 7.7) - 0.5) * 7.5;
                float nMacro = CncWaterNoise(CncRotateUV(wpWarp * 0.026, 0.43h) + float2(t * 0.105, -t * 0.080)) * 0.55
                             + CncWaterNoise(CncRotateUV(wpWarp * 0.036, -1.12h) + float2(-t * 0.078, -t * 0.064)) * 0.45;
                float nSwell = CncWaterNoise(CncRotateUV(wpWarp * 0.068, -0.71h) + float2(-t * 0.175, t * 0.135));
                float nWaveTrain = sin(dot(wpWarp, float2(0.15, 0.11)) - t * 1.45 + (nMacro - 0.5) * 3.0) * 0.5 + 0.5;
                // 连续平滑双层微浪 + 交叉短波涌动（完全平滑导数，带来灵动港湾微浪棱面而绝不产生白色折线刮痕）
                float n1 = CncWaterNoise(CncRotateUV(wp * (sc * 0.85), 0.35h) + float2(t * 0.40, -t * 0.30));
                float n2 = CncWaterNoise(CncRotateUV(wp * (sc * 1.75), -0.68h) + float2(-t * 0.54, t * 0.42));
                float n3 = CncWaterNoise(wp * (sc * 3.15) + float2(t * 0.70, t * 0.52));
                float chopSinA = sin(dot(wp, float2(0.82, 0.56)) + t * 1.85 + n1 * 2.6) * 0.5 + 0.5;
                float chopSinB = sin(dot(wp, float2(-0.54, 0.94)) - t * 1.55 + n2 * 2.4) * 0.5 + 0.5;

                float2 wUvA = wp * 0.068 + float2(t * 0.042, -t * 0.030);
                float2 wUvB = CncRotateUV(wp * 0.155, 0.62h) + float2(-t * 0.056, t * 0.044);
                half3 bumpA = CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_BumpMap, sampler_CncLinearRepeat), wUvA, (half)lerp(1.24, 0.95, highAltT), 0.94h, 0.50h);
                half3 bumpB = CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_DetailBumpMap, sampler_CncLinearRepeat), wUvB, (half)lerp(0.84, 0.44, highAltT), 0.73h, 0.46h);
                bumpB.xy = (half2)CncRotateUV(bumpB.xy, -0.62h);

                float macroGain = lerp(0.72, 1.20, highAltT);
                float localNx = (n1 - 0.5) * 0.24 + (chopSinA - 0.5) * 0.14 * chopFade + (float)(bumpA.x + bumpB.x) * 0.46
                              + ((n2 - 0.5) * 0.16 + (n3 - 0.5) * 0.05) * chopFade;
                float localNz = (n1 - 0.5) * 0.22 + (chopSinB - 0.5) * 0.14 * chopFade + (float)(bumpA.y + bumpB.y) * 0.46
                              + ((n2 - 0.5) * 0.16 + (n3 - 0.5) * 0.05) * chopFade;
                float nx = ((nSwell - 0.5) * 0.09 + (nWaveTrain - 0.5) * 0.075) * macroGain + localNx;
                float nz = ((nMacro - 0.5) * 0.085 + (nWaveTrain - 0.5) * 0.065) * macroGain + localNz;
                half3 normalWS = normalize(half3(-nx, 1.0h, -nz));

                half3 viewDirWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                half ndotv = saturate(dot(normalWS, viewDirWS));
                half fresnel = 0.04h + 0.96h * pow(1.0h - ndotv, 3.4h);

                // 三段海港深度色彩：近岸浅滩清澈碧青，入海迅速沉降为沉稳饱满的深海藏青蓝
                float absorption = 1.0 - exp(-waterDepth / max(0.35, _WaveParams.w * 0.55));
                half3 waterTint = lerp(_ShallowColor.rgb, _DeepColor.rgb, (half)absorption);
                half macroMotion = lerp(0.90h, 1.10h, (half)(nMacro * 0.45 + nSwell * 0.33 + nWaveTrain * 0.22));
                half chopShade = lerp(1.0h, lerp(0.87h, 1.13h, (half)(n1 * 0.38 + n2 * 0.26 + chopSinA * 0.20 + chopSinB * 0.16)), (half)chopFade);
                waterTint *= lerp(lerp(0.94h, 1.06h, (half)(nMacro * 0.55 + nSwell * 0.45)), macroMotion, (half)highAltT) * chopShade;
                half waveSlope = saturate((half)(-localNx * 0.72 + localNz * 0.58) * 2.4h + 0.5h);
                half crestLight = smoothstep(0.48h, 0.88h, waveSlope) * (half)lerp(0.55, 0.95, chopFade);
                waterTint += _ShallowColor.rgb * crestLight * 0.17h;

                // 近岸 2.4m 浅水折射，透出清晰水下护岸石基
                float shallowMask = 1.0 - smoothstep(0.05, 2.45, waterDepth);
                float2 refractUV = saturate(screenUV + normalWS.xz * _OpticalParams.x * saturate(waterDepth * 0.35) * shallowMask);
                half3 underWater = (half3)SampleSceneColor(refractUV);

                float2 cUv1 = float2(wp.x * 0.68 - wp.y * 0.46, wp.x * 0.46 + wp.y * 0.68);
                float2 cUv2 = float2(wp.x * 0.52 + wp.y * 0.73, -wp.x * 0.73 + wp.y * 0.52);
                float c1 = 1.0 - abs(CncWaterNoise(cUv1 + float2(t * 0.24, -t * 0.19)) * 2.0 - 1.0);
                float c2 = 1.0 - abs(CncWaterNoise(cUv2 + float2(-t * 0.21, t * 0.27)) * 2.0 - 1.0);
                half causticWave = (half)pow(saturate(c1 * c2 * 1.30), 2.2);
                half causticMask = (half)shallowMask * (half)_OpticalParams.y;
                underWater += _ShallowColor.rgb * causticWave * causticMask * 0.18h;

                half waterOpacity = saturate(1.0h - (half)shallowMask * 0.48h);
                half3 baseCol = lerp(underWater, waterTint, waterOpacity);

                // 使用 URP 三参数主光采样并加入阴影视锥 UV 边界守卫
                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light mainLight = GetMainLight(shadowCoord, input.positionWS, half4(1.0h, 1.0h, 1.0h, 1.0h));
                bool shadowInBounds = !BEYOND_SHADOW_FAR(shadowCoord) &&
                    shadowCoord.x > 0.004 && shadowCoord.x < 0.996 &&
                    shadowCoord.y > 0.004 && shadowCoord.y < 0.996;
                half safeShadow = shadowInBounds ? (half)mainLight.shadowAttenuation : 1.0h;

                half4 fowVisSample = CncSampleFogVisibility(input.positionWS);
                half fowSpecGate = lerp(0.28h, 1.0h, fowVisSample.x);

                half shoreWallAo = lerp(0.74h, 1.0h, (half)smoothstep(0.15, 2.4, waterDepth));
                half shadowTint = lerp(0.50h, 1.0h, safeShadow);
                half waveDiffuse = saturate(dot(normalWS, mainLight.direction) * 0.60h + 0.48h);
                half3 col = baseCol * (mainLight.color * 0.52h + 0.45h) * shadowTint * shoreWallAo * lerp(0.72h, 1.28h, waveDiffuse);

                // 迎光微浪波峰清透青蓝透光
                half sssDir = saturate(dot(-viewDirWS, normalize(mainLight.direction + normalWS * 0.60h)));
                half waveSss = pow(sssDir, 2.5h) * crestLight * safeShadow;
                col += half3(0.07h, 0.30h, 0.42h) * mainLight.color * waveSss * 0.26h;

                // 清脆的晴空微浪天光倒影，波谷沉稳深蓝、迎光波面微泛清透天光
                half3 reflDir = reflect(-viewDirWS, normalWS);
                reflDir.y = abs(reflDir.y) * 0.88h + 0.06h;
                half3 envRefl = SAMPLE_TEXTURECUBE_LOD(_CncEnvCubemap, sampler_CncEnvCubemap, reflDir, 1.55).rgb * 0.82h;
                half reflWeight = saturate(lerp(0.09h, 0.40h, fresnel)) * lerp(0.58h, 1.0h, safeShadow) * shoreWallAo * lerp(0.50h, 1.0h, fowVisSample.x);
                col = lerp(col, envRefl, reflWeight);

                // 精准对齐 42° 太阳 + 48° 俯视角的碎金针尖闪点（独立点状星闪，无长条划痕）
                half specDetailWeight = (half)lerp(0.62, 1.0, chopFade);
                half specNx = (bumpA.x + bumpB.x) * 0.56h + (half)((n2 - 0.5) * 0.22 + (chopSinA - 0.5) * 0.14) * specDetailWeight;
                half specNz = (bumpA.y + bumpB.y) * 0.56h + (half)((n2 - 0.5) * 0.22 + (chopSinB - 0.5) * 0.14) * specDetailWeight;
                half3 specNormal = normalize(half3(-specNx * 1.48h, 1.0h, -specNz * 1.48h));
                half3 halfDir = normalize(mainLight.direction + viewDirWS);
                half ndoth = saturate(dot(specNormal, halfDir));
                // 独立双高频圆点相乘，确保闪点呈干净细碎的针尖星芒
                float spA = CncWaterNoise(wp * 1.35 + float2(t * 0.65, -t * 0.50));
                float spB = CncWaterNoise(CncRotateUV(wp * 2.05, 0.78h) + float2(-t * 0.58, t * 0.72));
                half sparkleMask = pow(smoothstep(0.36h, 0.74h, (half)(spA * spB)), 1.9h);
                half glintDot = pow(smoothstep(0.78h, 0.955h, ndoth), 2.3h);
                half sunGlint = glintDot * sparkleMask * 1.45h * specDetailWeight;
                half sunSheen = pow(ndoth, 18.0h) * 0.11h;
                half3 specContrib = min(half3(0.86h, 0.85h, 0.80h), mainLight.color * (sunGlint + sunSheen));
                col += specContrib * safeShadow * fowSpecGate;

                // 白沫严格限定在护岸/桥墩交界窄带（Shore-Only Intersection Foam），开阔海面保持干净清澈
                float shoreNoise = CncWaterNoise(wp * 0.55 + float2(t * 0.20, -t * 0.16)) * 0.50
                                 + CncWaterNoise(wp * 1.60 + float2(-t * 0.32, t * 0.25)) * 0.32
                                 + CncWaterNoise(wp * 3.60 + float2(t * 0.42, -t * 0.34)) * 0.18;
                float contactDepth = waterDepth + (shoreNoise - 0.5) * 0.65;
                float edgeDepth = waterDepth + (shoreNoise - 0.5) * 1.25;

                half contactRim = (half)(1.0 - smoothstep(0.0, 1.15, contactDepth)) * lerp(0.55h, 1.0h, (half)shoreNoise);
                half lacyMask = (half)smoothstep(0.38, 0.78, shoreNoise);
                half foamBreak = (half)lerp(0.38, 1.0, smoothstep(0.34, 0.78, nSwell * 0.45 + shoreNoise * 0.55));
                half shoreEdge = (half)saturate(1.0 - smoothstep(0.0, 2.25, edgeDepth)) * lerp(0.18h, 0.82h, lacyMask) * foamBreak;

                // 紧贴岸边的外圈微拍岸细浪线
                half wavePhaseA = (half)(sin(waterDepth * 3.4 - t * 2.0 + shoreNoise * 3.8) * 0.5 + 0.5);
                half oceanSurfDepthMask = (half)(smoothstep(0.95, 1.75, waterDepth) * (1.0 - smoothstep(1.95, 3.0, waterDepth)));
                half surfCrests = pow(wavePhaseA, 4.8h) * oceanSurfDepthMask * lacyMask * foamBreak * 0.28h;

                half foam = saturate((max(contactRim * 0.86h, shoreEdge) + surfCrests) * (half)_OpticalParams.z);
                col = lerp(col, _FoamColor.rgb * (0.88h + 0.12h * safeShadow), foam);

                col *= CncSampleCloudShadow(input.positionWS);
                col = CncApplyHeightDistanceFog(col, input.positionWS);
                half alpha = saturate((half)(waterDepth / 0.14) + max(contactRim, shoreEdge) * 0.90h + 0.42h);
                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
}
