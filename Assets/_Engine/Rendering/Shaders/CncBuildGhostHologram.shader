Shader "CNC/BuildGhostHologram"
{
    Properties
    {
        _BaseMap ("Albedo (sRGB)", 2D) = "white" {}
        _BaseColor ("Albedo Tint", Color) = (1, 1, 1, 1)
        _HouseMaskMap ("House Color Mask (R)", 2D) = "black" {}
        _HouseColorPrimary ("House Color Primary", Color) = (0.18, 0.52, 0.94, 1.0)
        _HouseColorAccent ("House Color Accent", Color) = (0.08, 0.24, 0.50, 1.0)
        _AlphaCutoff ("Alpha Cutoff", Range(0, 1)) = 0.0
        _IsInvalid ("Is Invalid (0=Valid, 1=Invalid)", Float) = 0.0
        _TintColor ("Invalid Tint Color", Color) = (1.0, 0.22, 0.18, 0.72)
        _GhostAlpha ("Ghost Opacity", Range(0.2, 0.95)) = 0.68
        _RimPower ("Fresnel Rim Power", Float) = 2.4
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull Mode", Float) = 2
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent+20"
            "IgnoreProjector" = "True"
        }

        // Pass 1: Depth prepass writes outermost shell depth only (ColorMask 0),
        // eliminating double-blended interior walls, cranes, and back-faces on translucent 3D ghosts.
        Pass
        {
            Name "GhostDepthPrepass"
            ZWrite On
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex DepthVert
            #pragma fragment DepthFrag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half4 _BaseColor;
                half4 _HouseColorPrimary;
                half4 _HouseColorAccent;
                half4 _TintColor;
                half _AlphaCutoff;
                float _IsInvalid;
                float _GhostAlpha;
                float _RimPower;
            CBUFFER_END

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);

            struct DepthAttr
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
            };

            struct DepthVary
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
            };

            DepthVary DepthVert(DepthAttr input)
            {
                DepthVary o;
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            half4 DepthFrag(DepthVary input) : SV_Target
            {
                if (_AlphaCutoff > 0.001h)
                {
                    half a = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a;
                    clip(a - _AlphaCutoff);
                }
                return 0;
            }
            ENDHLSL
        }

        // Pass 2: Authentic RA3 translucent real-texture building preview with faction paint,
        // directional lighting, subtle Fresnel rim when valid, and crisp warning red when invalid.
        Pass
        {
            Name "PlacementGhostForward"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half4 _BaseColor;
                half4 _HouseColorPrimary;
                half4 _HouseColorAccent;
                half4 _TintColor;
                half _AlphaCutoff;
                float _IsInvalid;
                float _GhostAlpha;
                float _RimPower;
            CBUFFER_END

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            TEXTURE2D(_HouseMaskMap);
            SAMPLER(sampler_HouseMaskMap);

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                float3 normalWS   : TEXCOORD2;
            };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                VertexPositionInputs pos = GetVertexPositionInputs(input.positionOS.xyz);
                o.positionCS = pos.positionCS;
                o.positionWS = pos.positionWS;
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half4 baseSample = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
                if (_AlphaCutoff > 0.001h)
                {
                    clip(baseSample.a - _AlphaCutoff);
                }

                half3 albedo = baseSample.rgb * _BaseColor.rgb;
                half houseMask = SAMPLE_TEXTURE2D(_HouseMaskMap, sampler_HouseMaskMap, input.uv).r;
                half rawLuma = dot(albedo, half3(0.2126h, 0.7152h, 0.0722h));
                half panelDetail = smoothstep(0.02h, 0.58h, rawLuma);
                half paintMask = smoothstep(0.05h, 0.34h, houseMask);
                half3 housePaint = lerp(_HouseColorAccent.rgb * 0.96h, _HouseColorPrimary.rgb * 1.24h, panelDetail);
                albedo = lerp(albedo * lerp(0.88h, 1.18h, panelDetail), housePaint * lerp(0.78h, 1.16h, panelDetail), paintMask);

                float3 n = normalize(input.normalWS);
                float3 v = normalize(GetWorldSpaceViewDir(input.positionWS));
                Light mainLight = GetMainLight();
                half ndl = saturate(dot(n, mainLight.direction)) * 0.62h + 0.48h;
                half fresnel = pow(1.0h - saturate(abs(dot(n, v))), (half)_RimPower);

                half3 litCol = albedo * ndl;
                if (_IsInvalid < 0.5)
                {
                    half3 validCol = litCol + _HouseColorPrimary.rgb * fresnel * 0.20h + half3(0.06h, 0.12h, 0.10h) * fresnel;
                    half validAlpha = saturate((half)_GhostAlpha + fresnel * 0.16h);
                    return half4(validCol, validAlpha);
                }

                half3 badCol = lerp(litCol, _TintColor.rgb * 1.20h, 0.65h) + _TintColor.rgb * fresnel * 0.45h;
                half badAlpha = saturate((half)_GhostAlpha + 0.06h + fresnel * 0.14h);
                return half4(badCol, badAlpha);
            }
            ENDHLSL
        }
    }
}
