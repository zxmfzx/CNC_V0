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
                float chopFade = saturate(1.0 - (logicalWaterDist - 42.0) / 168.0);
                float2 wp = input.positionWS.xz;
                float2 wpWarp = wp + float2(CncWaterNoise(wp * 0.017 + 3.1) - 0.5, CncWaterNoise(wp * 0.019 + 7.7) - 0.5) * 9.5;
                float nMacro = CncWaterNoise(CncRotateUV(wpWarp * 0.021, 0.43h) + float2(t * 0.038, -t * 0.027));
                float nSwell = CncWaterNoise(CncRotateUV(wpWarp * 0.068, -0.71h) + float2(-t * 0.095, t * 0.072));
                float n1 = CncWaterNoise(wp * (sc * 0.85) + float2(t * 0.38, -t * 0.30));
                float n2 = CncWaterNoise(wp * (sc * 2.40) + float2(-t * 0.72, t * 0.56));
                float n3 = CncWaterNoise(wp * (sc * 5.80) + float2(t * 1.05, t * 0.78));

                float2 wUvA = wp * 0.043 + float2(t * 0.034, -t * 0.024);
                float2 wUvB = CncRotateUV(wp * 0.137, 0.62h) + float2(-t * 0.056, t * 0.044);
                half3 bumpA = CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_BumpMap, sampler_CncLinearRepeat), wUvA, (half)(0.62 * lerp(0.55, 1.0, chopFade)), 0.94h, 0.50h);
                half3 bumpB = CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_DetailBumpMap, sampler_CncLinearRepeat), wUvB, (half)(0.48 * lerp(0.45, 1.0, chopFade)), 0.73h, 0.46h);
                bumpB.xy = (half2)CncRotateUV(bumpB.xy, -0.62h);

                float nx = (nSwell - 0.5) * 0.18 + (n1 - 0.5) * 0.14 + (float)(bumpA.x + bumpB.x) * 0.24
                         + ((n2 - 0.5) * 0.11 + (n3 - 0.5) * 0.07) * chopFade;
                float nz = (nMacro - 0.5) * 0.16 + (n1 - 0.5) * 0.12 + (float)(bumpA.y + bumpB.y) * 0.24
                         + ((n2 - 0.5) * 0.13 + (n3 - 0.5) * 0.07) * chopFade;
                half3 normalWS = normalize(half3(-nx, 1.0h, -nz));

                half3 viewDirWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                half fresnel = pow(1.0h - saturate(dot(normalWS, viewDirWS)), 4.2h);

                float absorption = 1.0 - exp(-waterDepth / max(0.2, _WaveParams.w));
                half3 waterTint = lerp(_ShallowColor.rgb, _DeepColor.rgb, (half)absorption);
                // Macro deep-sea current bands + directional wave-crest sky tint so all basins show crisp ripples away from sun glare.
                half swellShade = lerp(0.85h, 1.16h, (half)(nMacro * 0.58 + nSwell * 0.42));
                half chopShade = lerp(1.0h, lerp(0.82h, 1.20h, (half)(n1 * 0.40 + n2 * 0.38 + n3 * 0.22)), (half)chopFade);
                waterTint *= swellShade * chopShade;
                half waveSlope = saturate((half)(-nx * 0.65 + nz * 0.55) * 2.6h + 0.5h);
                half crestLight = smoothstep(0.46h, 0.84h, waveSlope) * (half)lerp(0.50, 1.0, chopFade);
                waterTint += _ShallowColor.rgb * crestLight * 0.42h;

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

                Light mainLight = GetMainLight(TransformWorldToShadowCoord(input.positionWS));
                half shadowTint = lerp(0.56h, 1.0h, (half)mainLight.shadowAttenuation);
                half waveDiffuse = saturate(dot(normalWS, mainLight.direction) * 0.45h + 0.65h);
                half3 col = baseCol * (mainLight.color * 0.44h + 0.56h) * shadowTint * lerp(0.86h, 1.12h, waveDiffuse);

                // Wave-crest turquoise subsurface scattering when swells catch sunlight
                half sssDir = saturate(dot(-viewDirWS, normalize(mainLight.direction + normalWS * 0.65h)));
                half waveSss = pow(sssDir, 2.8h) * crestLight * (half)mainLight.shadowAttenuation;
                col += half3(0.08h, 0.46h, 0.48h) * mainLight.color * waveSss * 0.46h;

                // True environment sky cubemap reflection blended by physical water Fresnel
                half3 reflDir = reflect(-viewDirWS, normalWS);
                reflDir.y = abs(reflDir.y) * 0.85h + 0.08h;
                half3 envRefl = SAMPLE_TEXTURECUBE_LOD(_CncEnvCubemap, sampler_CncEnvCubemap, reflDir, 3.0).rgb * 0.68h;
                col = lerp(col, envRefl, saturate(fresnel * 0.28h + 0.02h));

                // Dual-lobe solar specular: pinprick capillary glints without macro-swell chalk blobs
                half specDetailWeight = (half)lerp(0.35, 1.0, chopFade);
                half specNx = (half)((n1 - 0.5) * 0.14) + (bumpA.x + bumpB.x) * 0.26h + (half)((n2 - 0.5) * 0.16 + (n3 - 0.5) * 0.11) * specDetailWeight;
                half specNz = (half)((n1 - 0.5) * 0.11) + (bumpA.y + bumpB.y) * 0.26h + (half)((n2 - 0.5) * 0.14 - (n3 - 0.5) * 0.13) * specDetailWeight;
                half3 specNormal = normalize(half3(-specNx * 1.45h, 1.0h, -specNz * 1.45h));
                half3 halfDir = normalize(mainLight.direction + viewDirWS);
                half ndoth = saturate(dot(specNormal, halfDir));
                half glintBreak = smoothstep(0.28h, 0.78h, (half)(n2 * 0.55 + n3 * 0.45));
                half glintDot = pow(smoothstep(0.89h, 0.985h, ndoth), 3.2h);
                half sunGlint = glintDot * lerp(0.15h, 1.0h, glintBreak) * 0.52h * specDetailWeight;
                half sunSheen = pow(ndoth, 18.0h) * 0.04h;
                half3 specContrib = min(half3(0.45h, 0.45h, 0.45h), mainLight.color * (sunGlint + sunSheen));
                col += specContrib * (half)mainLight.shadowAttenuation;

                // Crisp coastal contact line + lacy surf waves broken naturally so sheltered bays avoid mechanical white rims.
                float shoreNoise = CncWaterNoise(wp * 0.48 + float2(t * 0.16, -t * 0.14)) * 0.55
                                 + CncWaterNoise(wp * 1.55 + float2(-t * 0.32, t * 0.26)) * 0.30
                                 + CncWaterNoise(wp * 4.20 + float2(t * 0.45, -t * 0.40)) * 0.15;
                float edgeDepth = waterDepth + (shoreNoise - 0.5) * 0.48;

                half lacyMask = (half)smoothstep(0.28, 0.78, shoreNoise);
                half foamBreak = (half)lerp(0.42, 1.0, smoothstep(0.32, 0.78, nSwell * 0.52 + shoreNoise * 0.48));
                // Smooth shoreline contact rim (0..0.52m) broken by organic noise
                half shoreEdge = (half)saturate(1.0 - smoothstep(0.0, 0.52, edgeDepth)) * lerp(0.42h, 0.96h, lacyMask);
                // Delicate ripple foam across shallow fords vs deeper breaking ocean surf
                half wavePhaseA = (half)(sin(waterDepth * 4.8 - t * 1.9 + shoreNoise * 3.6) * 0.5 + 0.5);
                half wavePhaseB = (half)(sin(waterDepth * 8.4 - t * 2.7 - shoreNoise * 2.8) * 0.5 + 0.5);
                half oceanSurfDepthMask = (half)(smoothstep(0.55, 1.10, waterDepth) * (1.0 - smoothstep(1.05, 1.85, waterDepth)));
                half surfCrests = (pow(wavePhaseA, 3.0h) * 0.76h + pow(wavePhaseB, 3.8h) * 0.50h) * oceanSurfDepthMask;
                half fordRipple = (half)(smoothstep(0.16, 0.34, waterDepth) * (1.0 - smoothstep(0.32, 0.62, waterDepth)))
                                * pow(wavePhaseB, 4.2h) * lacyMask * 0.10h;

                half foam = saturate(((shoreEdge * 0.92h + surfCrests * lacyMask) * foamBreak + fordRipple) * (half)_OpticalParams.z);
                col = lerp(col, _FoamColor.rgb * (0.86h + 0.14h * mainLight.shadowAttenuation), foam);

                col *= CncSampleCloudShadow(input.positionWS);
                col = CncApplyHeightDistanceFog(col, input.positionWS);
                half alpha = saturate((half)(waterDepth / 0.26) + shoreEdge * 0.75h + 0.24h);
                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
}
