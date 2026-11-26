Shader "CNC/WorldHealthBarInstanced"
{
    Properties
    {
        _FillRatio ("Fill Ratio", Range(0, 1)) = 1.0
        _BarColor ("Bar Color", Color) = (0.2, 0.9, 0.35, 1.0)
        _BgColor ("Bg Color", Color) = (0.04, 0.05, 0.07, 0.85)
        _BorderColor ("Border Color", Color) = (0.0, 0.0, 0.0, 0.92)
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest ("ZTest", Float) = 8
        _ZOffsetFactor ("Z Offset Factor", Float) = 0
        _ZOffsetUnits ("Z Offset Units", Float) = 0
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
        ZTest [_ZTest]
        Offset [_ZOffsetFactor], [_ZOffsetUnits]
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
                float rawFill = UNITY_ACCESS_INSTANCED_PROP(Props, _FillRatio);
                half4 barCol = UNITY_ACCESS_INSTANCED_PROP(Props, _BarColor);
                half4 bgCol = UNITY_ACCESS_INSTANCED_PROP(Props, _BgColor);
                half4 borderCol = UNITY_ACCESS_INSTANCED_PROP(Props, _BorderColor);

                // _FillRatio < -1.5 renders a soft radial Contact AO ground shadow beneath buildings & vehicles (ZTest LEqual)
                if (rawFill < -1.5)
                {
                    float2 centered = (input.uv - 0.5) * 2.0;
                    float distSq = dot(centered, centered);
                    clip(0.995 - distSq);
                    float falloff = saturate(1.0 - distSq);
                    float alpha = saturate(falloff * falloff * (float)barCol.a);
                    clip(alpha - 0.015);
                    return half4(barCol.rgb, (half)alpha);
                }

                // Negative _FillRatio (-1.5 .. -0.5) renders a crisp anti-aliased ground selection ring
                if (rawFill < -0.5)
                {
                    float2 centered = (input.uv - 0.5) * 2.0;
                    float dist = length(centered);
                    float outerRim = smoothstep(1.0, 0.95, dist);
                    float ringMask = smoothstep(0.76, 0.81, dist) * smoothstep(0.95, 0.90, dist);
                    float darkHalo = smoothstep(0.70, 0.77, dist) * outerRim * (1.0 - ringMask);
                    half4 col = barCol * (half)ringMask + borderCol * (half)(darkHalo * 0.72);
                    col.a = saturate((half)(ringMask * barCol.a + darkHalo * borderCol.a * 0.65));
                    clip(col.a - 0.02h);
                    return col;
                }

                float fill = saturate(rawFill);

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
