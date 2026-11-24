Shader "CNC/FallbackError"
{
    Properties
    {
        _ColorA ("Checker Color A", Color) = (1,0,0.85,1)
        _ColorB ("Checker Color B", Color) = (0.12,0.12,0.14,1)
        _CheckerScale ("Checker Scale", Float) = 4.0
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
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        CBUFFER_START(UnityPerMaterial)
            half4 _ColorA;
            half4 _ColorB;
            float _CheckerScale;
        CBUFFER_END
        ENDHLSL

        Pass
        {
            Name "UnlitFallback"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
            };

            Varyings Vert(Attributes i)
            {
                Varyings o;
                o.positionWS = TransformObjectToWorld(i.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.uv = i.uv;
                return o;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                float2 cell = floor((i.uv + i.positionWS.xz * 0.15) * _CheckerScale);
                half checker = fmod(abs(cell.x + cell.y), 2.0) < 0.5 ? 0.0h : 1.0h;
                return lerp(_ColorA, _ColorB, checker);
            }
            ENDHLSL
        }
    }
}
