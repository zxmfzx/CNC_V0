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
                float waterDepth = max(0.0, sceneEyeDepth - waterEyeDepth);

                float t = _Time.y * _WaveParams.z;
                float sc = _WaveParams.y * 2.4;

                // Use FOV-compensated logical altitude so 26-deg telephoto keeps crisp ripples matching 42-deg 3D view.
                float actualFocusDist = max(1.0, distance(_WorldSpaceCameraPos.xyz, _CncCameraFocusPos.xyz));
                float logicalFocusAlt = _CncCameraFocusPos.w > 1.0 ? _CncCameraFocusPos.w : waterEyeDepth * 0.72;
                float logicalWaterDist = unity_OrthoParams.w > 0.5
                    ? logicalFocusAlt
                    : waterEyeDepth * (logicalFocusAlt / actualFocusDist);
                // 将近景与高空双尺度过渡延展至 62m..195m，确保大人口 195m 视角下海面仍有生动大涌浪流动
                float highAltT = saturate((logicalWaterDist - 62.0) / 135.0);
                float chopFade = lerp(1.0, 0.36, highAltT);
                float2 wp = input.positionWS.xz;
                float2 wpWarp = wp + float2(CncWaterNoise(wp * 0.017 + 3.1) - 0.5, CncWaterNoise(wp * 0.019 + 7.7) - 0.5) * 9.5;
                // 宏观定向流动海浪带（波长 20-42m），支撑 195m 大团战视角下的清晰动态海流
                float nMacro = CncWaterNoise(CncRotateUV(wpWarp * 0.022, 0.43h) + float2(t * 0.105, -t * 0.080));
                float nSwell = CncWaterNoise(CncRotateUV(wpWarp * 0.062, -0.71h) + float2(-t * 0.175, t * 0.135));
                float nWaveTrain = sin(dot(wpWarp, float2(0.13, 0.10)) - t * 1.40 + (nMacro - 0.5) * 3.4) * 0.5 + 0.5;
                float n1 = CncWaterNoise(wp * (sc * 0.82) + float2(t * 0.44, -t * 0.34));
                float n2 = CncWaterNoise(wp * (sc * 2.15) + float2(-t * 0.78, t * 0.60));
                float n3 = CncWaterNoise(wp * (sc * 4.65) + float2(t * 1.02, t * 0.75));
                float nCap = CncWaterNoise(CncRotateUV(wp * (sc * 7.4), 0.52h) + float2(-t * 1.18, t * 0.92));

                float2 wUvA = wp * 0.055 + float2(t * 0.044, -t * 0.032);
                float2 wUvB = CncRotateUV(wp * 0.155, 0.62h) + float2(-t * 0.068, t * 0.050);
                // 微提近景短波法线锐度，同时在高空将权重平滑交接给宏观涌浪
                half3 bumpA = CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_BumpMap, sampler_CncLinearRepeat), wUvA, (half)lerp(0.98, 0.76, highAltT), 0.94h, 0.50h);
                half3 bumpB = CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_DetailBumpMap, sampler_CncLinearRepeat), wUvB, (half)lerp(0.78, 0.32, highAltT), 0.73h, 0.46h);
                bumpB.xy = (half2)CncRotateUV(bumpB.xy, -0.62h);

                float macroGain = lerp(1.0, 1.72, highAltT);
                float nx = ((nSwell - 0.5) * 0.27 + (nWaveTrain - 0.5) * 0.16) * macroGain + (n1 - 0.5) * 0.22 + (float)(bumpA.x + bumpB.x) * 0.34
                         + ((n2 - 0.5) * 0.16 + (n3 - 0.5) * 0.09 + (nCap - 0.5) * 0.04) * chopFade;
                float nz = ((nMacro - 0.5) * 0.25 + (nWaveTrain - 0.5) * 0.14) * macroGain + (n1 - 0.5) * 0.20 + (float)(bumpA.y + bumpB.y) * 0.34
                         + ((n2 - 0.5) * 0.18 + (n3 - 0.5) * 0.09 - (nCap - 0.5) * 0.04) * chopFade;
                half3 normalWS = normalize(half3(-nx, 1.0h, -nz));

                half3 viewDirWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                half ndotv = saturate(dot(normalWS, viewDirWS));
                half fresnel = 0.04h + 0.96h * pow(1.0h - ndotv, 3.2h);

                float absorption = 1.0 - exp(-waterDepth / max(0.2, _WaveParams.w));
                half3 waterTint = lerp(_ShallowColor.rgb, _DeepColor.rgb, (half)absorption);
                // 拉高波峰亮青与波谷深藏青的反差，并在高空强化宏观流动涌浪明暗带
                half macroMotion = lerp(0.76h, 1.24h, (half)(nMacro * 0.42 + nSwell * 0.33 + nWaveTrain * 0.25));
                half chopShade = lerp(1.0h, lerp(0.78h, 1.22h, (half)(n1 * 0.42 + n2 * 0.36 + n3 * 0.16 + nCap * 0.06)), (half)chopFade);
                waterTint *= lerp(lerp(0.84h, 1.16h, (half)(nMacro * 0.55 + nSwell * 0.45)), macroMotion, (half)highAltT) * chopShade;
                half waveSlope = saturate((half)(-nx * 0.72 + nz * 0.55) * 2.8h + 0.5h);
                half crestLight = smoothstep(0.40h, 0.82h, waveSlope) * (half)lerp(0.68, 1.0, chopFade);
                waterTint += (_ShallowColor.rgb * 1.18h + half3(0.05h, 0.10h, 0.12h)) * crestLight * 0.26h;

                float shallowMask = 1.0 - smoothstep(0.25, 2.35, waterDepth);
                float2 refractUV = saturate(screenUV + normalWS.xz * _OpticalParams.x * saturate(waterDepth * 0.5) * shallowMask);
                half3 underWater = (half3)SampleSceneColor(refractUV);

                float2 cUv1 = float2(wp.x * 0.68 - wp.y * 0.46, wp.x * 0.46 + wp.y * 0.68);
                float2 cUv2 = float2(wp.x * 0.52 + wp.y * 0.73, -wp.x * 0.73 + wp.y * 0.52);
                float c1 = 1.0 - abs(CncWaterNoise(cUv1 + float2(t * 0.24, -t * 0.19)) * 2.0 - 1.0);
                float c2 = 1.0 - abs(CncWaterNoise(cUv2 + float2(-t * 0.21, t * 0.27)) * 2.0 - 1.0);
                half causticWave = (half)pow(saturate(c1 * c2 * 1.35), 2.2);
                half causticMask = (half)shallowMask * (half)_OpticalParams.y;
                underWater += _ShallowColor.rgb * causticWave * causticMask * 0.26h;

                half waterOpacity = saturate(1.0h - (half)shallowMask * 0.76h);
                half3 baseCol = lerp(underWater, waterTint, waterOpacity);

                // 使用 URP 三参数主光采样并加入阴影视锥 UV 边界守卫，彻底杜绝拖拽视角时阴影边框拉丝灰线
                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light mainLight = GetMainLight(shadowCoord, input.positionWS, half4(1.0h, 1.0h, 1.0h, 1.0h));
                bool shadowInBounds = !BEYOND_SHADOW_FAR(shadowCoord) &&
                    shadowCoord.x > 0.004 && shadowCoord.x < 0.996 &&
                    shadowCoord.y > 0.004 && shadowCoord.y < 0.996;
                half safeShadow = shadowInBounds ? (half)mainLight.shadowAttenuation : 1.0h;

                // 加深护岸墙脚与桥墩邻近水面的接触倒影暗带，增强石墙入水厚重感
                half shoreWallAo = lerp(0.62h, 1.0h, (half)smoothstep(0.18, 3.8, waterDepth));
                half shadowTint = lerp(0.36h, 1.0h, safeShadow);
                half waveDiffuse = saturate(dot(normalWS, mainLight.direction) * 0.55h + 0.54h);
                half3 col = baseCol * (mainLight.color * 0.50h + 0.50h) * shadowTint * shoreWallAo * lerp(0.78h, 1.22h, waveDiffuse);

                // 在涌浪迎光面叠加克制的深海青蓝次表面透光，避免刺眼荧光感
                half sssDir = saturate(dot(-viewDirWS, normalize(mainLight.direction + normalWS * 0.65h)));
                half waveSss = pow(sssDir, 2.6h) * crestLight * safeShadow;
                col += half3(0.07h, 0.30h, 0.38h) * mainLight.color * waveSss * 0.22h;

                // 适度混入 128 级天空云带倒影，避免把深海洗白同时保留通透明暗层次
                half3 reflDir = reflect(-viewDirWS, normalWS);
                reflDir.y = abs(reflDir.y) * 0.88h + 0.06h;
                half3 envRefl = SAMPLE_TEXTURECUBE_LOD(_CncEnvCubemap, sampler_CncEnvCubemap, reflDir, 1.10).rgb * 0.80h;
                half reflWeight = saturate(lerp(0.08h, 0.42h, fresnel)) * lerp(0.50h, 1.0h, safeShadow) * shoreWallAo;
                col = lerp(col, envRefl, reflWeight);

                // 克制但有颗粒感的波峰银光，配合双尺度波浪让近景与高空皆有生动波光
                half specDetailWeight = (half)lerp(0.55, 1.0, chopFade);
                half specNx = (half)((n1 - 0.5) * 0.16 + (nWaveTrain - 0.5) * 0.10 * highAltT) + (bumpA.x + bumpB.x) * 0.28h + (half)((n2 - 0.5) * 0.15 + (n3 - 0.5) * 0.09 + (nCap - 0.5) * 0.04) * specDetailWeight;
                half specNz = (half)((n1 - 0.5) * 0.14 + (nWaveTrain - 0.5) * 0.08 * highAltT) + (bumpA.y + bumpB.y) * 0.28h + (half)((n2 - 0.5) * 0.14 - (n3 - 0.5) * 0.10 + (nCap - 0.5) * 0.04) * specDetailWeight;
                half3 specNormal = normalize(half3(-specNx * 1.48h, 1.0h, -specNz * 1.48h));
                half3 halfDir = normalize(mainLight.direction + viewDirWS);
                half ndoth = saturate(dot(specNormal, halfDir));
                half glintBreak = smoothstep(0.28h, 0.78h, (half)(n2 * 0.50 + n3 * 0.34 + nCap * 0.16));
                half glintDot = pow(smoothstep(0.88h, 0.990h, ndoth), 3.0h);
                half sunGlint = glintDot * lerp(0.18h, 1.0h, glintBreak) * 0.44h * specDetailWeight;
                half sunSheen = pow(ndoth, 16.0h) * 0.06h;
                half3 specContrib = min(half3(0.46h, 0.44h, 0.40h), mainLight.color * (sunGlint + sunSheen));
                col += specContrib * safeShadow;

                // 收窄并打散护岸贴壁白沫为自然拍岸碎浪点，消除平滑等宽双白线描边感
                float shoreNoise = CncWaterNoise(wp * 0.65 + float2(t * 0.22, -t * 0.18)) * 0.45
                                 + CncWaterNoise(wp * 2.20 + float2(-t * 0.42, t * 0.34)) * 0.35
                                 + CncWaterNoise(wp * 5.80 + float2(t * 0.58, -t * 0.50)) * 0.20;
                float edgeDepth = waterDepth + (shoreNoise - 0.5) * 0.55;

                half lacyMask = (half)smoothstep(0.42, 0.82, shoreNoise);
                half foamBreak = (half)lerp(0.20, 1.0, smoothstep(0.40, 0.82, nSwell * 0.45 + shoreNoise * 0.55));
                // 仅保留紧凑断续的 0..0.38m 拍岸碎沫，让石墙入水潮痕与暗影自然显露
                half shoreEdge = (half)saturate(1.0 - smoothstep(0.0, 0.38, edgeDepth)) * lerp(0.18h, 0.92h, lacyMask);
                // 区分浅滩涉水细微波纹泡沫与外海稍深处的破碎涌浪白头
                half wavePhaseA = (half)(sin(waterDepth * 4.8 - t * 1.9 + shoreNoise * 3.6) * 0.5 + 0.5);
                half wavePhaseB = (half)(sin(waterDepth * 8.4 - t * 2.7 - shoreNoise * 2.8) * 0.5 + 0.5);
                half oceanSurfDepthMask = (half)(smoothstep(0.55, 1.10, waterDepth) * (1.0 - smoothstep(1.05, 1.85, waterDepth)));
                half surfCrests = (pow(wavePhaseA, 3.6h) * 0.42h + pow(wavePhaseB, 4.2h) * 0.28h) * oceanSurfDepthMask;
                half fordRipple = (half)(smoothstep(0.16, 0.34, waterDepth) * (1.0 - smoothstep(0.32, 0.62, waterDepth)))
                                * pow(wavePhaseB, 4.2h) * lacyMask * 0.10h;

                half foam = saturate(((shoreEdge * 0.92h + surfCrests * lacyMask) * foamBreak + fordRipple) * (half)_OpticalParams.z);
                // 使用带边界守卫的安全阴影系数调制泡沫亮度，防止远景泡沫带出现阴影视锥边框线
                col = lerp(col, _FoamColor.rgb * (0.86h + 0.14h * safeShadow), foam);

                col *= CncSampleCloudShadow(input.positionWS);
                col = CncApplyHeightDistanceFog(col, input.positionWS);
                half alpha = saturate((half)(waterDepth / 0.26) + shoreEdge * 0.75h + 0.24h);
                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
}
