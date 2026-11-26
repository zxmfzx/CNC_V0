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

                // 3-octave dark Baltic/North-Sea wind chop + macro ocean swell currents for rich naval water readability.
                float2 wp = input.positionWS.xz;
                float nMacro = CncWaterNoise(wp * 0.028 + float2(t * 0.05, -t * 0.035));
                float nSwell = CncWaterNoise(wp * 0.115 + float2(-t * 0.14, t * 0.10));
                float n1 = CncWaterNoise(wp * (sc * 0.90) + float2(t * 0.42, -t * 0.34));
                float n2 = CncWaterNoise(wp * (sc * 2.65) + float2(-t * 0.78, t * 0.62));
                float n3 = CncWaterNoise(wp * (sc * 6.80) + float2(t * 1.15, t * 0.85));
                float nx = cos(wp.x * sc + t) * 0.06 + (nSwell - 0.5) * 0.14 + (n1 - 0.5) * 0.17 + (n2 - 0.5) * 0.14 + (n3 - 0.5) * 0.11;
                float nz = sin(wp.y * sc - t * 0.9) * 0.06 + (nMacro - 0.5) * 0.12 + (n2 - 0.5) * 0.17 - (n1 - 0.5) * 0.12 + (n3 - 0.5) * 0.10;
                half3 normalWS = normalize(half3(-nx, 1.0h, -nz));

                half3 viewDirWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                half fresnel = pow(1.0h - saturate(dot(normalWS, viewDirWS)), 4.2h);

                float absorption = 1.0 - exp(-waterDepth / max(0.2, _WaveParams.w));
                half3 waterTint = lerp(_ShallowColor.rgb, _DeepColor.rgb, (half)absorption);
                // Macro deep-sea current bands + wind-ripple contrast so wide ocean views never look flat
                half swellShade = lerp(0.80h, 1.22h, (half)(nMacro * 0.52 + nSwell * 0.48));
                waterTint *= swellShade * lerp(0.84h, 1.18h, (half)(n2 * 0.55 + n3 * 0.45));

                float2 refractUV = saturate(screenUV + normalWS.xz * _OpticalParams.x * saturate(waterDepth * 0.5));
                half3 underWater = (half3)SampleSceneColor(refractUV);

                half causticWave = saturate(sin(wp.x * 1.4 + t * 1.3) * sin(wp.y * 1.4 - t * 1.1) * 0.5h + 0.5h);
                half causticMask = (1.0h - (half)absorption) * (half)_OpticalParams.y;
                underWater += _ShallowColor.rgb * causticWave * causticMask * 0.24h;

                half3 baseCol = lerp(underWater, waterTint, saturate((half)absorption * 0.92h + 0.10h));

                Light mainLight = GetMainLight(TransformWorldToShadowCoord(input.positionWS));
                half3 halfVec = normalize(mainLight.direction + viewDirWS);
                half specBroad = pow(saturate(dot(normalWS, halfVec)), 52.0h) * (half)_OpticalParams.w * 0.50h;
                half specGlint = pow(saturate(dot(normalWS, halfVec)), 260.0h) * (half)_OpticalParams.w * 1.65h;
                half3 skyRefl = SampleSH(reflect(-viewDirWS, normalWS)) * 0.56h;

                half3 col = lerp(baseCol, skyRefl, fresnel * 0.36h)
                          + mainLight.color * (specBroad + specGlint) * mainLight.shadowAttenuation;

                // Crisp coastal contact line + lacy surf waves that stay transparent & calm over shallow river fords.
                float shoreNoise = CncWaterNoise(wp * 0.48 + float2(t * 0.16, -t * 0.14)) * 0.55
                                 + CncWaterNoise(wp * 1.55 + float2(-t * 0.32, t * 0.26)) * 0.30
                                 + CncWaterNoise(wp * 4.20 + float2(t * 0.45, -t * 0.40)) * 0.15;
                float edgeDepth = waterDepth + (shoreNoise - 0.5) * 0.36;

                half lacyMask = (half)smoothstep(0.28, 0.78, shoreNoise);
                // Narrow shoreline contact rim (0..0.24m) broken by organic noise so 0.28m river fords never turn into solid white walls
                half shoreEdge = (half)saturate(1.0 - smoothstep(0.0, 0.24, edgeDepth)) * lerp(0.32h, 0.92h, lacyMask);
                // Delicate ripple foam across shallow fords (0.20..0.55m) vs full breaking ocean surf (0.55..2.8m)
                half wavePhaseA = (half)(sin(waterDepth * 4.8 - t * 1.9 + shoreNoise * 3.6) * 0.5 + 0.5);
                half wavePhaseB = (half)(sin(waterDepth * 8.4 - t * 2.7 - shoreNoise * 2.8) * 0.5 + 0.5);
                half oceanSurfDepthMask = (half)(smoothstep(0.36, 0.92, waterDepth) * (1.0 - smoothstep(0.55, 2.85, waterDepth)));
                half surfCrests = (pow(wavePhaseA, 3.0h) * 0.76h + pow(wavePhaseB, 3.8h) * 0.50h) * oceanSurfDepthMask;
                half fordRipple = (half)(smoothstep(0.16, 0.34, waterDepth) * (1.0 - smoothstep(0.32, 0.62, waterDepth)))
                                * pow(wavePhaseB, 4.2h) * lacyMask * 0.34h;

                half foam = saturate((shoreEdge * 0.86h + surfCrests * lacyMask + fordRipple) * (half)_OpticalParams.z);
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
