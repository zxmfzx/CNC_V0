Shader "CNC/DecalPbr"
{
    Properties
    {
        _BaseMap ("Decal Albedo + Alpha", 2D) = "white" {}
        _BaseColor ("Tint", Color) = (1,1,1,1)
        _BumpMap ("Decal Normal", 2D) = "bump" {}
        _BumpScale ("Normal Scale", Float) = 1.0
        _EdgeFeather ("Edge Feather (UV X)", Range(0.0,0.5)) = 0.18
        _Roughness ("Roughness", Range(0.05,1.0)) = 0.72
        _MetallicRemap ("Metallic Remap (Min,Max)", Vector) = (0.0,0.0,0,0)
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent-100"
        }

        HLSLINCLUDE
        #include "CncPbrCommon.hlsl"

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            half4 _BaseColor;
            float4 _MetallicRemap;
            half _BumpScale;
            half _EdgeFeather;
            half _Roughness;
        CBUFFER_END

        TEXTURE2D(_BaseMap);
        TEXTURE2D(_BumpMap);
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Offset -2, -2

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE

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
                VertexPositionInputs posInputs = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS, input.tangentOS);
                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                output.normalWS = normInputs.normalWS;
                output.tangentWS = float4(normInputs.tangentWS, input.tangentOS.w);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearClamp, input.uv) * _BaseColor;
                half edgeX = min(input.uv.x, 1.0h - input.uv.x);
                half feather = _EdgeFeather > 0.005h ? smoothstep(0.0h, _EdgeFeather, edgeX) : 1.0h;
                half alpha = tex.a * feather;

                half3 normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_CncLinearRepeat, input.uv), _BumpScale);
                float3 bitangentWS = cross(input.normalWS, input.tangentWS.xyz) * input.tangentWS.w;
                half3 normalWS = normalize(TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, input.normalWS)));

                InputData inputData = CncBuildInputData(input.positionWS, normalWS, TransformWorldToShadowCoord(input.positionWS));
                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = CncAdjustSaturation(tex.rgb, _CncReadabilityParams.x > 0.01 ? (half)_CncReadabilityParams.x : 1.0h);
                surfaceData.metallic = saturate((half)_MetallicRemap.y);
                surfaceData.smoothness = 1.0h - _Roughness;
                surfaceData.occlusion = 1.0h;
                surfaceData.alpha = alpha;

                half4 lit = UniversalFragmentPBR(inputData, surfaceData);
                lit.rgb *= CncSampleCloudShadow(input.positionWS);
                lit.rgb = CncApplyHeightDistanceFog(lit.rgb, input.positionWS);
                return half4(lit.rgb, alpha);
            }
            ENDHLSL
        }
    }
}
