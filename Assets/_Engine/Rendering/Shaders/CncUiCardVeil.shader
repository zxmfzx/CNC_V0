Shader "CNC/UiCardVeil"
{
    Properties
    {
        _MainTex ("Frosted Veil Texture", 2D) = "white" {}
        _VeilColor ("Veil Color", Color) = (0.05, 0.06, 0.08, 0.62)
        _EdgeColor ("Edge Glow Color", Color) = (1.0, 0.89, 0.50, 0.75)
        _Progress ("Progress (0..1)", Range(0, 1)) = 0.0
        _Mode ("Mode (0=CW, 1=CCW, 2=TopDown, 3=BottomUp)", Float) = 0.0
    }
    SubShader
    {
        Tags
        {
            "Queue" = "Transparent"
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
            Name "UiCardVeil"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                half4 _VeilColor;
                half4 _EdgeColor;
                float _Progress;
                float _Mode;
            CBUFFER_END

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
            };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv = TRANSFORM_TEX(input.uv, _MainTex);
                return o;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float p = saturate(_Progress);
                if (p >= 0.999) discard;

                half4 texCol = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv);
                float mask = 0.0;
                float edge = 0.0;

                if (_Mode < 1.5)
                {
                    float2 d = input.uv - float2(0.5, 0.5);
                    float angCW = atan2(d.x, d.y) / 6.2831853;
                    if (angCW < 0.0) angCW += 1.0;

                    float fracVal = (_Mode < 0.5) ? angCW : (1.0 - angCW);
                    float aa = 0.0045;
                    mask = smoothstep(p - aa, p + aa, fracVal);
                    if (p > 0.005 && _EdgeColor.a > 0.01h)
                    {
                        edge = (1.0 - smoothstep(0.0, 0.014, abs(fracVal - p))) * step(0.005, p);
                    }
                }
                else if (_Mode < 2.5)
                {
                    float fracVal = 1.0 - input.uv.y;
                    mask = smoothstep(p - 0.01, p + 0.01, fracVal);
                    if (p > 0.005 && _EdgeColor.a > 0.01h)
                    {
                        edge = 1.0 - smoothstep(0.0, 0.025, abs(fracVal - p));
                    }
                }
                else
                {
                    float fracVal = input.uv.y;
                    mask = smoothstep(p - 0.01, p + 0.01, fracVal);
                    if (p > 0.005 && _EdgeColor.a > 0.01h)
                    {
                        edge = 1.0 - smoothstep(0.0, 0.025, abs(fracVal - p));
                    }
                }

                half4 veil = half4(_VeilColor.rgb * texCol.rgb, _VeilColor.a * texCol.a * (half)mask);
                half4 glow = half4(_EdgeColor.rgb, _EdgeColor.a * (half)edge);
                half outA = saturate(veil.a + glow.a * (1.0h - veil.a));
                if (outA < 0.002h) discard;
                half3 outRgb = (veil.rgb * veil.a * (1.0h - glow.a) + glow.rgb * glow.a) / max(0.001h, outA);
                return half4(outRgb, outA);
            }
            ENDHLSL
        }
    }
}
