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
        _BuildClipParams ("Build/Sell Wipe (On, ClipYWS, BandW, IsSell)", Vector) = (0, 9999, 0.55, 0)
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
            float4 _BuildClipParams;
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
            #pragma multi_compile_instancing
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
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS  : SV_POSITION;
                float3 positionWS  : TEXCOORD0;
                float3 normalWS    : TEXCOORD1;
                float4 tangentWS   : TEXCOORD2;
                float2 uv          : TEXCOORD3;
                float  heightOS    : TEXCOORD4;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                VertexPositionInputs posInputs = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS, input.tangentOS);

                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                output.normalWS = normInputs.normalWS;
                output.tangentWS = float4(normInputs.tangentWS, input.tangentOS.w);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                output.heightOS = input.positionOS.y;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                if (_BuildClipParams.x > 0.5)
                {
                    clip(_BuildClipParams.y - input.positionWS.y);
                }

                half4 baseSample = SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv);
                #ifdef _ALPHATEST_ON
                    clip(baseSample.a - _AlphaCutoff);
                #endif

                half3 albedo = baseSample.rgb * _BaseColor.rgb;
                half houseMask = SAMPLE_TEXTURE2D(_HouseMaskMap, sampler_CncLinearRepeat, input.uv).r;
                half rawLuma = CncLuminance(albedo);

                half houseSat = _CncReadabilityParams.w > 0.01 ? (half)_CncReadabilityParams.w : 1.22h;
                half panelDetail = smoothstep(0.02h, 0.58h, rawLuma);
                // RA3 鲜明阵营涂装：保留原版明快饱和的瓷白/军蓝/绯红/帝金高识别度，同时保留面板明暗层次
                half3 houseRaw = lerp(_HouseColorAccent.rgb * 0.96h, _HouseColorPrimary.rgb * 1.24h, panelDetail);
                half3 houseTint = CncAdjustSaturation(houseRaw, houseSat);
                half paintMask = smoothstep(0.05h, 0.34h, houseMask);
                // RA3 高反差瓷白/黑铁 S 型对比曲线：压实深黑机械骨架与深蓝光伏板，提亮高光白瓷甲并保留红/金/蓝固有色彩
                half contrastLift = lerp(0.84h, 1.24h, smoothstep(0.03h, 0.48h, rawLuma));
                half3 liftedAlbedo = albedo * contrastLift;
                half3 crispUnpainted = CncAdjustSaturation(liftedAlbedo, 1.22h);
                // 仅保留极轻微表面质感变化，不再用厚重污渍把帝国瓷白涂装压成灰暗冷战钢板
                half weatherGrime = (half)CncAntiTileNoise(input.positionWS.xz * 0.55 + input.uv * 7.5);
                half grimeMod = lerp(0.97h, 1.03h, weatherGrime);
                albedo = lerp(crispUnpainted, houseTint * lerp(0.76h, 1.18h, panelDetail), paintMask) * grimeMod;

                half unitSat = _CncReadabilityParams.z > 0.01 ? (half)_CncReadabilityParams.z : 1.18h;
                albedo = CncAdjustSaturation(albedo, unitSat);

                half3 normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_CncLinearRepeat, input.uv), _BumpScale);
                float3 bitangentWS = cross(input.normalWS, input.tangentWS.xyz) * input.tangentWS.w;
                half3 normalWS = normalize(TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, input.normalWS)));

                half ao = 1.0h;
                half roughness = 0.45h;
                half metallic = 0.0h;

                #ifdef _WORKFLOW_SPEC_REMAP
                    half4 specSample = SAMPLE_TEXTURE2D(_SpecMap, sampler_CncLinearRepeat, input.uv);
                    half specMask = specSample.r;
                    half envMask = specSample.g;
                    half specSignal = saturate(specMask * 0.85h + envMask * 0.55h);
                    half microGrain = ((half)CncAntiTileNoise(input.uv * 96.0) - 0.5h) * 0.03h;
                    // RA3 标志性清漆瓷面与精工金属高光：让帝国白瓷/盟军精钢/苏联烤漆保持通透立体感
                    half tightSpec = smoothstep(0.18h, 0.85h, specSignal);
                    roughness = saturate(lerp((half)_RoughnessRemap.y * 0.86h, (half)_RoughnessRemap.x * 0.82h, tightSpec) + microGrain);
                    half bareMetal = lerp((half)_MetallicRemap.x, (half)_MetallicRemap.y, smoothstep(0.24h, 0.86h, specSignal));
                    half enamelMetal = lerp(0.06h, 0.18h, tightSpec);
                    metallic = lerp(bareMetal, enamelMetal, paintMask);
                    roughness = lerp(roughness, clamp(roughness * 0.88h, 0.28h, 0.58h), paintMask);
                    // 温和腔体与底部接地 AO，保留缝隙立体感但绝不把明亮瓷白建筑底盘压黑发灰
                    half cavityAo = lerp(0.64h, 1.0h, smoothstep(0.008h, 0.075h, rawLuma));
                    ao = lerp(1.0h, cavityAo, _AoStrength * 0.78h);
                    half baseFactor = smoothstep(0.0h, 1.35h, max(0.0h, (half)input.heightOS));
                    ao *= lerp(0.84h, 1.0h, baseFactor);
                #else
                    half3 orm = SAMPLE_TEXTURE2D(_OrmMap, sampler_CncLinearRepeat, input.uv).rgb;
                    ao = lerp(1.0h, orm.r, _AoStrength);
                    // 为硬表面石材与混凝土同样注入轻微粗糙度微差避免反光呆板
                    roughness = saturate(lerp((half)_RoughnessRemap.x, (half)_RoughnessRemap.y, orm.g) + (0.5h - weatherGrime) * 0.06h);
                    metallic = lerp((half)_MetallicRemap.x, (half)_MetallicRemap.y, orm.b);
                    // 为入水硬表面砌石护岸与桥墩叠加真实水线湿石潮痕暗化与半哑光湿石质感
                    if (_CncWaterParams.y > 0.5)
                    {
                        float aboveWater = input.positionWS.y - _CncWaterParams.x;
                        float tideJitter = (CncAntiTileNoise(input.positionWS.xz * 0.65) - 0.5) * 0.20;
                        // 使用非线性陡峭衰减曲线塑造底部 1.05m 清晰厚重的港湾湿石潮痕带
                        half rawWet = (half)saturate(1.0 - (aboveWater + tideJitter) / 1.05);
                        // 强化潮间带下半段湿润压暗饱和度使其在强侧光下依然清晰可辨
                        half wetWall = pow(rawWet, 0.70h);
                        // 采用不受静态合批顶点烘焙影响的纯石材非金属特征识别硬景护岸，避开涉水步兵与金属路灯
                        half isPureMasonry = 1.0h - smoothstep(0.01h, 0.06h, (half)_MetallicRemap.y);
                        // 仅在入水砌石护岸潮间带叠加克制的湿润青苔色温
                        half mossBand = (half)(smoothstep(-0.15, 0.14, aboveWater) * (1.0 - smoothstep(0.24, 0.65, aboveWater + tideJitter))) * isPureMasonry;
                        // 柔和但清晰的潮间带湿石暗化，保持背光面砌石肌理清晰不发黑
                        half wetDarkStrength = lerp(0.20h, 0.72h, isPureMasonry);
                        albedo *= lerp(half3(1.0h, 1.0h, 1.0h), half3(0.48h, 0.52h, 0.50h), wetWall * wetDarkStrength);
                        // 在水线上缘混入自然海港青苔色调
                        albedo *= lerp(half3(1.0h, 1.0h, 1.0h), half3(0.76h, 0.86h, 0.70h), mossBand * 0.42h);
                        // 将湿石粗糙度维持在半哑光 0.46，兼顾水润感与石材清晰度
                        roughness = lerp(roughness, 0.46h, wetWall * lerp(0.25h, 0.65h, isPureMasonry));
                    }
                #endif

                half3 emissive = SAMPLE_TEXTURE2D(_EmissiveMap, sampler_CncLinearRepeat, input.uv).rgb * _EmissiveColor.rgb;
                if (_BuildClipParams.x > 0.5)
                {
                    float distToCut = max(0.0, _BuildClipParams.y - input.positionWS.y);
                    float bandW = max(0.08, _BuildClipParams.z);
                    half band = (half)(1.0 - smoothstep(0.0, bandW, distToCut));
                    half scanGrid = (half)(0.78 + 0.22 * sin(input.positionWS.y * 28.0 + input.positionWS.x * 6.0));
                    half3 buildCol = half3(0.32h, 1.35h, 1.85h);
                    half3 sellCol = half3(1.75h, 0.92h, 0.28h);
                    half3 wipeCol = lerp(buildCol, sellCol, step(0.5h, (half)_BuildClipParams.w));
                    emissive += wipeCol * (band * band * 2.35h * scanGrid);
                }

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

                // Subtle RTS readability rim highlight for crisp unit separation from terrain (neutral-warm so porcelain stays bright white).
                half rimStrength = (half)_CncReadabilityExtra.w;
                if (rimStrength > 0.001h)
                {
                    half ndotv = saturate(dot(inputData.normalWS, inputData.viewDirectionWS));
                    half rim = pow(1.0h - ndotv, 4.5h) * rimStrength * saturate(inputData.normalWS.y * 0.5h + 0.5h);
                    lit.rgb += lerp(half3(1.0h, 0.98h, 0.95h), houseTint, 0.38h) * rim;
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
            #pragma multi_compile_instancing
            #pragma shader_feature_local _ALPHATEST_ON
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
                float  posYWS     : TEXCOORD1;
            };

            Varyings ShadowVert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                output.posYWS = posWS.y;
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
                if (_BuildClipParams.x > 0.5)
                {
                    clip(_BuildClipParams.y - input.posYWS);
                }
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
            #pragma multi_compile_instancing
            #pragma shader_feature_local _ALPHATEST_ON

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
                float  posYWS     : TEXCOORD1;
            };

            Varyings DepthVert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                output.posYWS = posWS.y;
                output.positionCS = TransformWorldToHClip(posWS);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            half4 DepthFrag(Varyings input) : SV_Target
            {
                if (_BuildClipParams.x > 0.5)
                {
                    clip(_BuildClipParams.y - input.posYWS);
                }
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
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex DepthNormalsVert
            #pragma fragment DepthNormalsFrag
            #pragma multi_compile_instancing
            #pragma shader_feature_local _ALPHATEST_ON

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
                float3 normalWS   : TEXCOORD0;
                float2 uv         : TEXCOORD1;
                float  posYWS     : TEXCOORD2;
            };

            Varyings DepthNormalsVert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                output.posYWS = posWS.y;
                output.positionCS = TransformWorldToHClip(posWS);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return output;
            }

            half4 DepthNormalsFrag(Varyings input) : SV_Target
            {
                if (_BuildClipParams.x > 0.5)
                {
                    clip(_BuildClipParams.y - input.posYWS);
                }
                #ifdef _ALPHATEST_ON
                    clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv).a - _AlphaCutoff);
                #endif
                return half4(NormalizeNormalPerPixel(input.normalWS), 0.0h);
            }
            ENDHLSL
        }
    }
}
