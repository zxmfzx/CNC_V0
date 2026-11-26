Shader "CNC/UnitBuildingPbr"
{
    Properties
    {
        _BaseMap ("Albedo (sRGB)", 2D) = "white" {}
        _BaseColor ("Albedo Tint", Color) = (1,1,1,1)
        _BumpMap ("Normal Map (Linear)", 2D) = "bump" {}
        _BumpScale ("Normal Scale", Float) = 1.0
        _OrmMap ("ORM (R=AO, G=Roughness, B=Metallic)", 2D) = "white" {}
        _SpecMap ("Specular / Gloss Map (SpecRemap)", 2D) = "black" {}
        _HouseMaskMap ("House Color Mask (R)", 2D) = "black" {}
        _EmissiveMap ("Emissive Map", 2D) = "black" {}
        _EmissiveColor ("Emissive Tint", Color) = (0,0,0,1)
        _HouseColorPrimary ("House Color Primary", Color) = (0.15,0.45,0.9,1)
        _HouseColorAccent ("House Color Accent", Color) = (0.08,0.22,0.48,1)
        _RoughnessRemap ("Roughness Remap (Min,Max)", Vector) = (0.15,0.90,0,0)
        _MetallicRemap ("Metallic Remap (Min,Max)", Vector) = (0.0,1.0,0,0)
        _AoStrength ("AO Strength", Range(0,1)) = 0.85
        _AlphaCutoff ("Alpha Cutoff", Range(0,1)) = 0.0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull Mode", Float) = 2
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
            half4 _EmissiveColor;
            half4 _HouseColorPrimary;
            half4 _HouseColorAccent;
            float4 _RoughnessRemap;
            float4 _MetallicRemap;
            half _BumpScale;
            half _AoStrength;
            half _AlphaCutoff;
        CBUFFER_END

        TEXTURE2D(_BaseMap);
        TEXTURE2D(_BumpMap);
        TEXTURE2D(_OrmMap);
        TEXTURE2D(_SpecMap);
        TEXTURE2D(_HouseMaskMap);
        TEXTURE2D(_EmissiveMap);
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma shader_feature_local _WORKFLOW_SPEC_REMAP
            #pragma shader_feature_local _ALPHATEST_ON

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS  : SV_POSITION;
                float3 positionWS  : TEXCOORD0;
                float3 normalWS    : TEXCOORD1;
                float4 tangentWS   : TEXCOORD2;
                float2 uv          : TEXCOORD3;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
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
                half4 baseSample = SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv);
                #ifdef _ALPHATEST_ON
                    clip(baseSample.a - _AlphaCutoff);
                #endif

                half3 albedo = baseSample.rgb * _BaseColor.rgb;
                half houseMask = SAMPLE_TEXTURE2D(_HouseMaskMap, sampler_CncLinearRepeat, input.uv).r;
                half houseSat = _CncReadabilityParams.w > 0.01 ? (half)_CncReadabilityParams.w : 1.0h;
                half lumaBase = max(0.25h, CncLuminance(albedo));
                half3 houseRaw = lerp(_HouseColorAccent.rgb, _HouseColorPrimary.rgb, saturate(lumaBase * 1.35h));
                half3 houseTint = CncAdjustSaturation(houseRaw, houseSat);
                albedo = lerp(albedo, houseTint * lumaBase * 1.45h, saturate(houseMask));

                half unitSat = _CncReadabilityParams.z > 0.01 ? (half)_CncReadabilityParams.z : 1.0h;
                albedo = CncAdjustSaturation(albedo, unitSat);

                half3 normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_CncLinearRepeat, input.uv), _BumpScale);
                float3 bitangentWS = cross(input.normalWS, input.tangentWS.xyz) * input.tangentWS.w;
                half3 normalWS = normalize(TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, input.normalWS)));

                half ao = 1.0h;
                half roughness = 0.5h;
                half metallic = 0.0h;

                #ifdef _WORKFLOW_SPEC_REMAP
                    half4 specSample = SAMPLE_TEXTURE2D(_SpecMap, sampler_CncLinearRepeat, input.uv);
                    roughness = lerp((half)_RoughnessRemap.x, (half)_RoughnessRemap.y, saturate(1.0h - specSample.g));
                    metallic = lerp((half)_MetallicRemap.x, (half)_MetallicRemap.y, saturate(specSample.r));
                    ao = lerp(1.0h, saturate(specSample.b > 0.01h ? specSample.b : 1.0h), _AoStrength);
                #else
                    half3 orm = SAMPLE_TEXTURE2D(_OrmMap, sampler_CncLinearRepeat, input.uv).rgb;
                    ao = lerp(1.0h, orm.r, _AoStrength);
                    roughness = lerp((half)_RoughnessRemap.x, (half)_RoughnessRemap.y, orm.g);
                    metallic = lerp((half)_MetallicRemap.x, (half)_MetallicRemap.y, orm.b);
                #endif

                half3 emissive = SAMPLE_TEXTURE2D(_EmissiveMap, sampler_CncLinearRepeat, input.uv).rgb * _EmissiveColor.rgb;

                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                InputData inputData = CncBuildInputData(input.positionWS, normalWS, shadowCoord);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.metallic = saturate(metallic);
                surfaceData.specular = half3(0.0h, 0.0h, 0.0h);
                surfaceData.smoothness = saturate(1.0h - roughness);
                surfaceData.normalTS = normalTS;
                surfaceData.occlusion = saturate(ao);
                surfaceData.emission = emissive;
                surfaceData.alpha = 1.0h;

                half4 lit = UniversalFragmentPBR(inputData, surfaceData);

                // Subtle RTS readability rim highlight for crisp unit separation from terrain.
                half rimStrength = (half)_CncReadabilityExtra.w;
                if (rimStrength > 0.001h)
                {
                    half ndotv = saturate(dot(inputData.normalWS, inputData.viewDirectionWS));
                    half rim = pow(1.0h - ndotv, 3.0h) * rimStrength;
                    lit.rgb += lerp(half3(0.85h, 0.92h, 1.0h), houseTint, 0.35h) * rim;
                }

                lit.rgb *= lerp(1.0h, CncSampleCloudShadow(input.positionWS), 0.75h);
                lit.rgb = CncApplyHeightDistanceFog(lit.rgb, input.positionWS);
                return half4(lit.rgb, 1.0h);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex ShadowVert
            #pragma fragment ShadowFrag
            #pragma shader_feature_local _ALPHATEST_ON
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;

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
            };

            Varyings ShadowVert(Attributes input)
            {
                Varyings output;
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normWS = TransformObjectToWorldNormal(input.normalOS);
                posWS = ApplyShadowBias(posWS, normWS, _LightDirection);
                output.positionCS = TransformWorldToHClip(posWS);
                #if UNITY_REVERSED_Z
                    output.positionCS.z = min(output.positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                    output.positionCS.z = max(output.positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            half4 ShadowFrag(Varyings input) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    half alpha = SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv).a;
                    clip(alpha - _AlphaCutoff);
                #endif
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask R
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex DepthVert
            #pragma fragment DepthFrag
            #pragma shader_feature_local _ALPHATEST_ON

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

            Varyings DepthVert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            half4 DepthFrag(Varyings input) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv).a - _AlphaCutoff);
                #endif
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On

            HLSLPROGRAM
            #pragma vertex DepthNormalsVert
            #pragma fragment DepthNormalsFrag

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 normalWS   : TEXCOORD0;
            };

            Varyings DepthNormalsVert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                return output;
            }

            half4 DepthNormalsFrag(Varyings input) : SV_Target
            {
                return half4(NormalizeNormalPerPixel(input.normalWS), 0.0h);
            }
            ENDHLSL
        }
    }
}
