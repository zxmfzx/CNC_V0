Shader "CNC/WaterRippleInstanced"
{
    Properties
    {
        _Color ("Color", Color) = (0.86, 0.95, 1.0, 0.72)
        _RippleParams ("Ripple Params (Mode, Phase, Thickness, Seed)", Vector) = (0, 0, 0.08, 0)
    }
    SubShader
    {
        Tags
        {
            "Queue" = "Transparent+5"
            "RenderType" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }
        Cull Off
        ZWrite Off
        ZTest LEqual
        Offset -1, -2
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            Name "WaterRippleInstanced"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            UNITY_INSTANCING_BUFFER_START(Props)
                UNITY_DEFINE_INSTANCED_PROP(half4, _Color)
                UNITY_DEFINE_INSTANCED_PROP(float4, _RippleParams)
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
                half4 col = UNITY_ACCESS_INSTANCED_PROP(Props, _Color);
                float4 rp = UNITY_ACCESS_INSTANCED_PROP(Props, _RippleParams);

                float mode = rp.x;
                float phase = saturate(rp.y);
                float thickness = max(0.025, rp.z);
                float seed = rp.w;

                float2 p = (input.uv - 0.5) * 2.0;
                float radial = length(p);
                float angleNoise = sin(atan2(p.y, p.x) * 7.0 + seed * 6.283 + phase * 3.0) * 0.5 + 0.5;
                float breakup = lerp(0.76, 1.08, angleNoise);

                float mask = 0.0;

                if (mode < 0.5)
                {
                    // Stationary floating unit concentric ripples
                    float r1 = frac(phase);
                    float r2 = frac(phase + 0.5);
                    float band1 = exp(-pow((radial - lerp(0.26, 0.92, r1)) / (thickness * 1.15), 2.0)) * (1.0 - r1) * smoothstep(0.18, 0.34, radial);
                    float band2 = exp(-pow((radial - lerp(0.26, 0.92, r2)) / (thickness * 1.15), 2.0)) * (1.0 - r2) * smoothstep(0.18, 0.34, radial);
                    mask = saturate((band1 + band2) * breakup) * smoothstep(1.0, 0.82, radial);
                }
                else if (mode < 1.5)
                {
                    // Directional Kelvin V-wake + bow crest + stern prop wash (+Y UV = +Z bow)
                    float aft = 0.72 - p.y;
                    float validAft = smoothstep(-0.08, 0.08, aft) * smoothstep(1.72, 0.85, aft);
                    float armHalfWidth = 0.09 + max(0.0, aft) * 0.44;
                    float distToArm = abs(abs(p.x) - armHalfWidth);
                    float outerArm = exp(-pow(distToArm / (thickness * (1.0 + max(0.0, aft) * 0.75)), 2.0));
                    float rippleWave = 0.65 + 0.35 * sin(aft * 22.0 - _Time.y * 6.5 + seed * 4.0);
                    float bowWave = exp(-pow(length(float2(p.x * 1.35, (p.y - 0.64) * 2.4)) / (thickness * 2.8), 2.0));
                    float sternWash = exp(-pow(p.x / 0.14, 2.0)) * smoothstep(0.45, -0.05, p.y) * smoothstep(-0.95, -0.20, p.y) * (0.55 + 0.45 * sin(p.y * 28.0 + _Time.y * 10.0));
                    float edgeFade = smoothstep(1.0, 0.84, max(abs(p.x), abs(p.y)));
                    mask = saturate((outerArm * rippleWave * validAft + bowWave * 0.85 + sternWash * 0.55) * lerp(0.82, 1.08, angleNoise) * edgeFade);
                }
                else
                {
                    // Expanding impact / wreck splash shock rings + central froth
                    float easeOut = 1.0 - pow(1.0 - phase, 2.2);
                    float radiusPrimary = lerp(0.10, 0.88, easeOut);
                    float radiusSecondary = lerp(0.05, 0.60, easeOut);
                    float ring1 = exp(-pow((radial - radiusPrimary) / (thickness * lerp(0.95, 1.65, phase)), 2.0));
                    float ring2 = exp(-pow((radial - radiusSecondary) / (thickness * 1.1), 2.0)) * 0.68;
                    float coreFroth = exp(-radial * radial * 14.0) * pow(1.0 - phase, 1.8) * 0.90;
                    float lifeFade = pow(1.0 - phase, 1.35) * smoothstep(1.0, 0.80, radial);
                    mask = saturate((ring1 + ring2 * breakup + coreFroth) * lifeFade);
                }

                float alpha = saturate(mask * (float)col.a);
                clip(alpha - 0.015);
                return half4(col.rgb, (half)alpha);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
