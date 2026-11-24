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

            half4 Frag(Varyings input) : SV_Target
            {
                float2 screenUV = input.screenPos.xy / max(1e-5, input.screenPos.w);
                float rawDepth = SampleSceneDepth(screenUV);
                float sceneEyeDepth = LinearEyeDepth(rawDepth, _ZBufferParams);
                float waterEyeDepth = LinearEyeDepth(input.positionCS.z, _ZBufferParams);
                float waterDepth = max(0.0, sceneEyeDepth - waterEyeDepth);

                float t = _Time.y * _WaveParams.z;
                float sc = _WaveParams.y * 2.2;
                float nx = cos(input.positionWS.x * sc + t) * 0.08 + sin((input.positionWS.x + input.positionWS.z) * sc * 0.7 - t * 1.1) * 0.06;
                float nz = sin(input.positionWS.z * sc - t * 0.9) * 0.08 + cos((input.positionWS.x - input.positionWS.z) * sc * 0.6 + t * 0.8) * 0.06;
                half3 normalWS = normalize(half3(-nx, 1.0h, -nz));

                half3 viewDirWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                half fresnel = pow(1.0h - saturate(dot(normalWS, viewDirWS)), 4.0h);

                float absorption = 1.0 - exp(-waterDepth / max(0.2, _WaveParams.w));
                half3 waterTint = lerp(_ShallowColor.rgb, _DeepColor.rgb, (half)absorption);

                float2 refractUV = saturate(screenUV + normalWS.xz * _OpticalParams.x * saturate(waterDepth * 0.5));
                half3 underWater = (half3)SampleSceneColor(refractUV);

                // Subtle procedural caustics in shallow water.
                half causticWave = saturate(sin(input.positionWS.x * 1.4 + t * 1.3) * sin(input.positionWS.z * 1.4 - t * 1.1) * 0.5h + 0.5h);
                half causticMask = (1.0h - (half)absorption) * (half)_OpticalParams.y;
                underWater += _ShallowColor.rgb * causticWave * causticMask * 0.35h;

                half3 baseCol = lerp(underWater, waterTint, saturate((half)absorption * 0.88h + 0.12h));

                Light mainLight = GetMainLight(TransformWorldToShadowCoord(input.positionWS));
                half3 halfVec = normalize(mainLight.direction + viewDirWS);
                half spec = pow(saturate(dot(normalWS, halfVec)), 96.0h) * (half)_OpticalParams.w;
                half3 skyRefl = SampleSH(reflect(-viewDirWS, normalWS));

                half3 col = lerp(baseCol, skyRefl, fresnel * 0.65h) + mainLight.color * spec * mainLight.shadowAttenuation;

                // Shoreline foam band.
                half foamWave = sin(waterDepth * 6.0 - t * 2.5) * 0.5h + 0.5h;
                half foam = saturate((1.0h - saturate((half)waterDepth / 0.85h)) * (0.55h + 0.45h * foamWave)) * (half)_OpticalParams.z;
                col = lerp(col, _FoamColor.rgb, saturate(foam));

                col *= CncSampleCloudShadow(input.positionWS);
                col = CncApplyHeightDistanceFog(col, input.positionWS);
                half alpha = saturate((half)(waterDepth / 0.35) + 0.25h);
                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
}
