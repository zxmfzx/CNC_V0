Shader "CNC/PropInstancedPbr"
{
    Properties
    {
        _BaseMap ("Albedo (sRGB)", 2D) = "white" {}
        _BaseColor ("Tint", Color) = (1,1,1,1)
        _BumpMap ("Normal Map", 2D) = "bump" {}
        _BumpScale ("Normal Scale", Float) = 1.0
        _OrmMap ("ORM (R=AO, G=Roughness, B=Metallic)", 2D) = "white" {}
        _RoughnessRemap ("Roughness Remap", Vector) = (0.35,0.92,0,0)
        _MetallicRemap ("Metallic Remap", Vector) = (0.0,0.12,0,0)
        _EmissiveColor ("Emissive", Color) = (0,0,0,0)
        _AlphaCutoff ("Alpha Cutoff", Range(0,1)) = 0.36
        _Cull ("Cull Mode (0=Off, 2=Back)", Float) = 2
        _WindParams ("Wind (Amplitude, Frequency, HeightStart, Unused)", Vector) = (0.06,1.6,0.6,0)
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry"
        }

        HLSLINCLUDE
        #include "CncPbrCommon.hlsl"

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            half4 _BaseColor;
            float4 _RoughnessRemap;
            float4 _MetallicRemap;
            half4 _EmissiveColor;
            float4 _WindParams;
            half _BumpScale;
            half _AlphaCutoff;
            float _Cull;
        CBUFFER_END

        TEXTURE2D(_BaseMap);
        TEXTURE2D(_BumpMap);
        TEXTURE2D(_OrmMap);

        inline float3 CncApplyPropWind(float3 posOS)
        {
            float amp = _WindParams.x;
            if (amp <= 1e-4) return posOS;
            float windWeight = saturate((posOS.y - _WindParams.z) * 0.35);
            float3 worldOrigin = float3(UNITY_MATRIX_M[0].w, UNITY_MATRIX_M[1].w, UNITY_MATRIX_M[2].w);
            float phase = _Time.y * _WindParams.y + worldOrigin.x * 0.23 + worldOrigin.z * 0.29;
            posOS.x += sin(phase) * amp * windWeight;
            posOS.z += cos(phase * 0.83) * (amp * 0.55) * windWeight;
            return posOS;
        }
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_local _ _ALPHATEST_ON

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float4 tangentWS  : TEXCOORD2;
                float2 uv         : TEXCOORD3;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 posOS = CncApplyPropWind(input.positionOS.xyz);
                VertexPositionInputs posInputs = GetVertexPositionInputs(posOS);
                VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS, input.tangentOS);

                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                output.normalWS = normInputs.normalWS;
                output.tangentWS = float4(normInputs.tangentWS, input.tangentOS.w);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            half4 Frag(Varyings input, FRONT_FACE_TYPE facing : FRONT_FACE_SEMANTIC) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                half4 baseSample = SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv);
                #ifdef _ALPHATEST_ON
                    clip(baseSample.a - _AlphaCutoff);
                #endif

                half3 albedo = baseSample.rgb * _BaseColor.rgb;
                half propSat = _CncReadabilityParams.y > 0.01 ? (half)_CncReadabilityParams.y : 1.0h;
                albedo = CncAdjustSaturation(albedo, propSat);

                half3 orm = SAMPLE_TEXTURE2D(_OrmMap, sampler_CncLinearRepeat, input.uv).rgb;
                half roughness = lerp((half)_RoughnessRemap.x, (half)_RoughnessRemap.y, orm.g);
                half3 normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_CncLinearRepeat, input.uv), _BumpScale);

                float3 nWS = IS_FRONT_VFACE(facing, input.normalWS, -input.normalWS);
                float3 bitangentWS = cross(nWS, input.tangentWS.xyz) * input.tangentWS.w;
                half3 normalWS = normalize(TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, nWS)));

                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                InputData inputData = CncBuildInputData(input.positionWS, normalWS, shadowCoord);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.metallic = saturate(lerp((half)_MetallicRemap.x, (half)_MetallicRemap.y, orm.b));
                surfaceData.smoothness = saturate(1.0h - roughness);
                surfaceData.occlusion = orm.r;
                surfaceData.emission = _EmissiveColor.rgb;
                surfaceData.alpha = 1.0h;

                half4 lit = UniversalFragmentPBR(inputData, surfaceData);
                lit.rgb *= CncSampleCloudShadow(input.positionWS);
                lit.rgb = CncApplyHeightDistanceFog(lit.rgb, input.positionWS);
                return half4(lit.rgb, 1.0h);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            Cull [_Cull]
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex ShadowVert
            #pragma fragment ShadowFrag
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ _ALPHATEST_ON
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
            };

            Varyings ShadowVert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posOS = CncApplyPropWind(input.positionOS.xyz);
                float3 posWS = TransformObjectToWorld(posOS);
                float3 normWS = TransformObjectToWorldNormal(input.normalOS);
                o.positionCS = TransformWorldToHClip(ApplyShadowBias(posWS, normWS, _LightDirection));
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            half4 ShadowFrag(Varyings input) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv).a - _AlphaCutoff);
                #endif
                return 0;
            }
            ENDHLSL
        }
    }
}
