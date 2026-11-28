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

                // _FillRatio encoding for grounded indicators (zero extra DrawCalls):
                //  -5.0 (< -4.5): Air unit ground-projected dashed ring + center crosshair
                //  -4.0 (< -3.5): Structure Relic/RA3 L-shaped corner brackets + faint perimeter
                //  -3.0 (< -2.5): Vehicle/Naval thin ring + forward facing chevron (Relic CoH/DoW style)
                //  -2.0 (< -1.5): Soft radial Contact AO ground shadow beneath buildings & vehicles
                //  -1.0 (< -0.5): Infantry minimalist thin ring (Relic AoE4 style)
                if (rawFill < -4.5)
                {
                    float2 p = (input.uv - 0.5) * 2.0;
                    float dist = length(p);
                    float aa = max(0.014, fwidth(dist) * 1.25);
                    float angle = atan2(p.y, p.x);
                    float dashWave = frac((angle / 6.2831853 + 0.5) * 16.0);
                    float dashMask = smoothstep(0.12, 0.22, dashWave) * (1.0 - smoothstep(0.68, 0.78, dashWave));
                    float ring = smoothstep(0.80 - aa, 0.80 + aa, dist) * (1.0 - smoothstep(0.865 - aa, 0.865 + aa, dist)) * dashMask;
                    float halo = smoothstep(0.75 - aa, 0.79, dist) * (1.0 - smoothstep(0.88, 0.92 + aa, dist)) * dashMask * (1.0 - ring);
                    float centerDot = 1.0 - smoothstep(0.075 - aa, 0.075 + aa, dist);
                    float mainMask = saturate(ring + centerDot * 0.78);
                    half4 col = barCol * (half)mainMask + borderCol * (half)(halo * 0.65);
                    col.a = saturate((half)(mainMask * barCol.a + halo * borderCol.a * 0.55));
                    clip(col.a - 0.02h);
                    return col;
                }

                if (rawFill < -3.5)
                {
                    // Structure corner brackets hugging footprint aspect ratio
                    float2 p = abs(input.uv - 0.5) * 2.0;
                    float edge = max(p.x, p.y);
                    float cornerArm = min(p.x, p.y);
                    float aa = max(0.010, fwidth(edge) * 1.25);

                    float outerFrame = smoothstep(0.915 - aa, 0.915 + aa, edge) * (1.0 - smoothstep(0.965 - aa, 0.965 + aa, edge));
                    float isCorner = smoothstep(0.56 - aa, 0.56 + aa, cornerArm);
                    float bracket = outerFrame * isCorner;
                    float faintPerimeter = smoothstep(0.932 - aa, 0.932 + aa, edge) * (1.0 - smoothstep(0.952 - aa, 0.952 + aa, edge)) * (1.0 - isCorner) * 0.28;
                    float halo = smoothstep(0.885 - aa, 0.912, edge) * (1.0 - smoothstep(0.968, 0.995 + aa, edge)) * isCorner * (1.0 - bracket);

                    float mainMask = saturate(bracket + faintPerimeter);
                    half4 col = barCol * (half)mainMask + borderCol * (half)(halo * 0.72);
                    col.a = saturate((half)(mainMask * barCol.a + halo * borderCol.a * 0.62));
                    clip(col.a - 0.02h);
                    return col;
                }

                if (rawFill < -2.5)
                {
                    // Relic-style thin vehicle/naval ring + crisp forward facing chevron (+Y in quad UV -> +Z world forward)
                    float2 p = (input.uv - 0.5) * 2.0;
                    float dist = length(p);
                    float aa = max(0.012, fwidth(dist) * 1.25);

                    float ring = smoothstep(0.755 - aa, 0.755 + aa, dist) * (1.0 - smoothstep(0.810 - aa, 0.810 + aa, dist));
                    float ringHalo = smoothstep(0.715 - aa, 0.750, dist) * (1.0 - smoothstep(0.815, 0.855 + aa, dist)) * (1.0 - ring);

                    // Forward facing triangle/chevron pointing to (0, +0.975) outside the ring
                    float cy = p.y - 0.815;
                    float triHalfWidth = saturate((0.155 - cy) * 0.92);
                    float inTri = smoothstep(-aa, aa, cy) * (1.0 - smoothstep(0.155 - aa, 0.155 + aa, cy))
                                * (1.0 - smoothstep(triHalfWidth - aa, triHalfWidth + aa, abs(p.x)));
                    float haloHalfWidth = saturate((0.185 - (cy + 0.015)) * 0.96);
                    float triHalo = smoothstep(-0.025 - aa, -0.005, cy) * (1.0 - smoothstep(0.175 - aa, 0.195 + aa, cy))
                                  * (1.0 - smoothstep(haloHalfWidth - aa, haloHalfWidth + aa, abs(p.x))) * (1.0 - inTri);

                    float mainMask = saturate(ring + inTri);
                    float haloMask = saturate(ringHalo + triHalo) * (1.0 - mainMask);
                    // Brighten chevron slightly toward warm white for instant nose-direction legibility
                    half3 mainRgb = lerp(barCol.rgb, min(half3(1.0h, 1.0h, 1.0h), barCol.rgb * 1.22h + half3(0.12h, 0.12h, 0.12h)), (half)(inTri * 0.65));
                    half4 col = half4(mainRgb, barCol.a) * (half)mainMask + borderCol * (half)(haloMask * 0.72);
                    col.a = saturate((half)(mainMask * barCol.a + haloMask * borderCol.a * 0.62));
                    clip(col.a - 0.02h);
                    return col;
                }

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

                if (rawFill < -0.5)
                {
                    // Infantry minimalist thin crisp ring + soft dark contrast halo (Relic AoE4 style)
                    float2 centered = (input.uv - 0.5) * 2.0;
                    float dist = length(centered);
                    float aa = max(0.014, fwidth(dist) * 1.25);
                    float ringMask = smoothstep(0.815 - aa, 0.815 + aa, dist) * (1.0 - smoothstep(0.875 - aa, 0.875 + aa, dist));
                    float darkHalo = smoothstep(0.770 - aa, 0.810, dist) * (1.0 - smoothstep(0.880, 0.925 + aa, dist)) * (1.0 - ringMask);
                    half4 col = barCol * (half)ringMask + borderCol * (half)(darkHalo * 0.72);
                    col.a = saturate((half)(ringMask * barCol.a + darkHalo * borderCol.a * 0.62));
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
