Shader "CNC/WaterPbr"
{
    Properties
    {
        _ShallowColor ("Shallow Color", Color) = (0.15,0.48,0.56,1)
        _DeepColor ("Deep Color", Color) = (0.03,0.14,0.26,1)
        _FoamColor ("Foam Color", Color) = (0.88,0.94,0.98,1)
        _WaveParams ("Wave (Height, Scale, Speed, AbsorptionDepth)", Vector) = (0.10,0.24,0.70,6.5)
        _OpticalParams ("Optical (Refraction, Caustics, FoamIntensity, Smoothness)", Vector) = (0.08,0.40,1.05,0.92)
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
                float wave = sin(posWS.x * _WaveParams.y + waveT) * cos(posWS.z * _WaveParams.y * 0.8 - waveT * 0.7);
                posWS.y += wave * _WaveParams.x;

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
                float nMacro = CncWaterNoise(wp * 0.024 + float2(t * 0.045, -t * 0.032));
                float nSwell = CncWaterNoise(wp * 0.092 + float2(-t * 0.12, t * 0.085));
                float n1 = CncWaterNoise(wp * (sc * 0.85) + float2(t * 0.38, -t * 0.30));
                float n2 = CncWaterNoise(wp * (sc * 2.40) + float2(-t * 0.72, t * 0.56));
                float n3 = CncWaterNoise(wp * (sc * 5.80) + float2(t * 1.05, t * 0.78));
                float nx = cos(wp.x * sc + t) * 0.055 + (nSwell - 0.5) * 0.15 + (n1 - 0.5) * 0.15
                         + ((n2 - 0.5) * 0.12 + (n3 - 0.5) * 0.08) * chopFade;
                float nz = sin(wp.y * sc - t * 0.9) * 0.055 + (nMacro - 0.5) * 0.13 + (n1 - 0.5) * 0.11
                         + ((n2 - 0.5) * 0.14 + (n3 - 0.5) * 0.08) * chopFade;
                half3 normalWS = normalize(half3(-nx, 1.0h, -nz));

                half3 viewDirWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                half fresnel = pow(1.0h - saturate(dot(normalWS, viewDirWS)), 4.2h);

                float absorption = 1.0 - exp(-waterDepth / max(0.2, _WaveParams.w));
                half3 waterTint = lerp(_ShallowColor.rgb, _DeepColor.rgb, (half)absorption);
                // Macro deep-sea current bands + directional wave-crest sky tint so all basins show crisp ripples away from sun glare.
                half swellShade = lerp(0.78h, 1.24h, (half)(nMacro * 0.54 + nSwell * 0.46));
                half chopShade = lerp(1.0h, lerp(0.88h, 1.14h, (half)(n2 * 0.55 + n3 * 0.45)), (half)chopFade);
                waterTint *= swellShade * chopShade;
                half waveSlope = saturate((half)(-nx * 0.65 + nz * 0.55) * 2.6h + 0.5h);
                half crestLight = smoothstep(0.48h, 0.86h, waveSlope) * (half)lerp(0.45, 1.0, chopFade);
                waterTint += _ShallowColor.rgb * crestLight * 0.24h;

                float2 refractUV = saturate(screenUV + normalWS.xz * _OpticalParams.x * saturate(waterDepth * 0.5));
                half3 underWater = (half3)SampleSceneColor(refractUV);

                half causticWave = saturate(sin(wp.x * 1.4 + t * 1.3) * sin(wp.y * 1.4 - t * 1.1) * 0.5h + 0.5h);
                half causticMask = (1.0h - (half)absorption) * (half)_OpticalParams.y;
                underWater += _ShallowColor.rgb * causticWave * causticMask * 0.24h;

                half3 baseCol = lerp(underWater, waterTint, saturate((half)absorption * 0.92h + 0.10h));

                Light mainLight = GetMainLight(TransformWorldToShadowCoord(input.positionWS));
                half shadowTint = lerp(0.58h, 1.0h, (half)mainLight.shadowAttenuation);
                half waveDiffuse = saturate(dot(normalWS, mainLight.direction) * 0.45h + 0.65h);
                half3 col = baseCol * (mainLight.color * 0.42h + 0.58h) * shadowTint * lerp(0.88h, 1.10h, waveDiffuse);

                // Crisp coastal contact line + lacy surf waves broken naturally so sheltered bays avoid mechanical white rims.
                float shoreNoise = CncWaterNoise(wp * 0.48 + float2(t * 0.16, -t * 0.14)) * 0.55
                                 + CncWaterNoise(wp * 1.55 + float2(-t * 0.32, t * 0.26)) * 0.30
                                 + CncWaterNoise(wp * 4.20 + float2(t * 0.45, -t * 0.40)) * 0.15;
                float edgeDepth = waterDepth + (shoreNoise - 0.5) * 0.48;

                half lacyMask = (half)smoothstep(0.28, 0.78, shoreNoise);
                half foamBreak = (half)lerp(0.18, 0.95, smoothstep(0.36, 0.78, nSwell * 0.58 + shoreNoise * 0.42));
                // Smooth shoreline contact rim (0..0.38m) broken by organic noise to mask 2m terrain shoreline steps
                half shoreEdge = (half)saturate(1.0 - smoothstep(0.0, 0.38, edgeDepth)) * lerp(0.28h, 0.90h, lacyMask);
                // Delicate ripple foam across shallow fords vs deeper breaking ocean surf (0.65..2.95m)
                half wavePhaseA = (half)(sin(waterDepth * 4.8 - t * 1.9 + shoreNoise * 3.6) * 0.5 + 0.5);
                half wavePhaseB = (half)(sin(waterDepth * 8.4 - t * 2.7 - shoreNoise * 2.8) * 0.5 + 0.5);
                half oceanSurfDepthMask = (half)(smoothstep(0.65, 1.25, waterDepth) * (1.0 - smoothstep(1.05, 2.95, waterDepth)));
                half surfCrests = (pow(wavePhaseA, 3.0h) * 0.76h + pow(wavePhaseB, 3.8h) * 0.50h) * oceanSurfDepthMask;
                half fordRipple = (half)(smoothstep(0.16, 0.34, waterDepth) * (1.0 - smoothstep(0.32, 0.62, waterDepth)))
                                * pow(wavePhaseB, 4.2h) * lacyMask * 0.10h;

                half foam = saturate(((shoreEdge * 0.72h + surfCrests * lacyMask) * foamBreak + fordRipple) * (half)_OpticalParams.z);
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
