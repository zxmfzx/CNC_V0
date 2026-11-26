Shader "CNC/WorldHealthBarInstanced"
{
    Properties
    {
        _FillRatio ("Fill Ratio", Range(0, 1)) = 1.0
        _BarColor ("Bar Color", Color) = (0.2, 0.9, 0.35, 1.0)
        _BgColor ("Bg Color", Color) = (0.04, 0.05, 0.07, 0.85)
        _BorderColor ("Border Color", Color) = (0.0, 0.0, 0.0, 0.92)
    }
    SubShader
    {
        Tags
        {
            "Queue" = "Transparent+50"
            "RenderType" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }
        Cull Off
        ZWrite Off
        ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            Name "WorldHealthBar"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            UNITY_INSTANCING_BUFFER_START(Props)
                UNITY_DEFINE_INSTANCED_PROP(float, _FillRatio)
                UNITY_DEFINE_INSTANCED_PROP(half4, _BarColor)
                UNITY_DEFINE_INSTANCED_PROP(half4, _BgColor)
                UNITY_DEFINE_INSTANCED_PROP(half4, _BorderColor)
            UNITY_INSTANCING_BUFFER_END(Props)

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, o);
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv = input.uv;
                return o;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                float fill = saturate(UNITY_ACCESS_INSTANCED_PROP(Props, _FillRatio));
                half4 barCol = UNITY_ACCESS_INSTANCED_PROP(Props, _BarColor);
                half4 bgCol = UNITY_ACCESS_INSTANCED_PROP(Props, _BgColor);
                half4 borderCol = UNITY_ACCESS_INSTANCED_PROP(Props, _BorderColor);

                // Crisp 1-pixel border around quad UV edges
                if (input.uv.x < 0.03 || input.uv.x > 0.97 || input.uv.y < 0.14 || input.uv.y > 0.86)
                {
                    return borderCol;
                }

                float innerU = saturate((input.uv.x - 0.03) / 0.94);
                return innerU <= fill ? barCol : bgCol;
            }
            ENDHLSL
        }
    }
}
