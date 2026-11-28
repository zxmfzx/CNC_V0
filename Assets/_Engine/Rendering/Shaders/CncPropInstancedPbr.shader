Shader "CNC/PropInstancedPbr"
{
    Properties
    {
        _BaseMap ("Albedo (sRGB)", 2D) = "white" {}
        _BaseColor ("Tint", Color) = (1,1,1,1)
        _BumpMap ("Normal Map", 2D) = "bump" {}
        _BumpScale ("Normal Scale", Float) = 1.0
        _OrmMap ("ORM (R=AO, G=Roughness, B=Metallic)", 2D) = "white" {}
        _RoughnessRemap ("Roughness Remap", Vector) = (0.35,0.92,0,0)
        _MetallicRemap ("Metallic Remap", Vector) = (0.0,0.12,0,0)
        _EmissiveColor ("Emissive", Color) = (0,0,0,0)
        _AlphaCutoff ("Alpha Cutoff", Range(0,1)) = 0.36
        _Cull ("Cull Mode (0=Off, 2=Back)", Float) = 2
        _WindParams ("Wind (Amplitude, Frequency, HeightStart, Unused)", Vector) = (0.06,1.6,0.6,0)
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
            float4 _RoughnessRemap;
            float4 _MetallicRemap;
            half4 _EmissiveColor;
            float4 _WindParams;
            half _BumpScale;
            half _AlphaCutoff;
            float _Cull;
        CBUFFER_END

        TEXTURE2D(_BaseMap);
        TEXTURE2D(_BumpMap);
        TEXTURE2D(_OrmMap);

        inline float3 CncApplyPropWind(float3 posOS)
        {
            float amp = _WindParams.x;
            if (amp <= 1e-4) return posOS;
            float windWeight = saturate((posOS.y - _WindParams.z) * 0.35);
            float3 worldOrigin = float3(UNITY_MATRIX_M[0].w, UNITY_MATRIX_M[1].w, UNITY_MATRIX_M[2].w);
            float phase = _Time.y * _WindParams.y + worldOrigin.x * 0.23 + worldOrigin.z * 0.29;
            posOS.x += sin(phase) * amp * windWeight;
            posOS.z += cos(phase * 0.83) * (amp * 0.55) * windWeight;
            return posOS;
        }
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
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            // 开启屏幕空间环境光遮蔽接收，使实例化树林、绿篱与海岸礁石融入大尺度 AO
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile_local _ _ALPHATEST_ON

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
                float3 positionOS : TEXCOORD4;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 posOS = CncApplyPropWind(input.positionOS.xyz);
                VertexPositionInputs posInputs = GetVertexPositionInputs(posOS);
                VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS, input.tangentOS);

                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                output.normalWS = normInputs.normalWS;
                output.tangentWS = float4(normInputs.tangentWS, input.tangentOS.w);
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                output.positionOS = input.positionOS.xyz;
                return output;
            }

            half4 Frag(Varyings input, FRONT_FACE_TYPE facing : FRONT_FACE_SEMANTIC) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                half4 baseSample = SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv);
                #ifdef _ALPHATEST_ON
                    clip(baseSample.a - _AlphaCutoff);
                #endif

                half3 albedo = baseSample.rgb * _BaseColor.rgb;
                half propSat = _CncReadabilityParams.y > 0.01 ? (half)_CncReadabilityParams.y : 1.0h;
                albedo = CncAdjustSaturation(albedo, propSat);

                half3 orm = SAMPLE_TEXTURE2D(_OrmMap, sampler_CncLinearRepeat, input.uv).rgb;
                half roughness = lerp((half)_RoughnessRemap.x, (half)_RoughnessRemap.y, orm.g);
                half3 normalTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_CncLinearRepeat, input.uv), _BumpScale);

                float3 nWS = IS_FRONT_VFACE(facing, input.normalWS, -input.normalWS);
                float3 bitangentWS = cross(nWS, input.tangentWS.xyz) * input.tangentWS.w;
                half3 normalWS = normalize(TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, nWS)));
                half foliageAo = 1.0h;

                #ifdef _ALPHATEST_ON
                    // Foliage card volume boost: blend toward spherical canopy normal & add warm oasis color diversity
                    float3 instPos = float3(UNITY_MATRIX_M[0].w, UNITY_MATRIX_M[1].w, UNITY_MATRIX_M[2].w);
                    half instHash = (half)frac(sin(dot(instPos.xz, float2(12.9898, 78.233))) * 43758.5453);
                    albedo *= lerp(half3(0.92h, 0.97h, 0.82h), half3(1.10h, 1.03h, 0.88h), instHash);

                    // 增强树冠立体体积与向阳暖亮叶簇层次，消除暗部死黑树洞感
                    float3 sphereLocal = float3(input.positionOS.x, max(0.25, input.positionOS.y - 0.9) * 0.85 + 0.25, input.positionOS.z);
                    half3 canopyNormalWS = normalize((half3)TransformObjectToWorldDir(normalize(sphereLocal)));
                    normalWS = normalize(lerp(normalWS, canopyNormalWS, 0.76h));
                    half crownTop = saturate((half)(input.positionOS.y * 0.32));
                    foliageAo = lerp(0.68h, 1.10h, crownTop);
                    albedo *= lerp(half3(0.92h, 1.00h, 0.96h), half3(1.14h, 1.18h, 0.78h), crownTop * 0.55h);
                #endif

                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                InputData inputData = CncBuildInputData(input.positionWS, normalWS, shadowCoord);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.metallic = saturate(lerp((half)_MetallicRemap.x, (half)_MetallicRemap.y, orm.b));
                surfaceData.smoothness = saturate(1.0h - roughness);
                surfaceData.occlusion = saturate(orm.r * foliageAo);
                surfaceData.emission = _EmissiveColor.rgb;
                surfaceData.alpha = 1.0h;

                half4 lit = UniversalFragmentPBR(inputData, surfaceData);
                #ifdef _ALPHATEST_ON
                    // 采用三参数主光采样并加阴影视锥边界守卫，防止植被透光在阴影边缘拉丝
                    Light mainLight = GetMainLight(shadowCoord, input.positionWS, half4(1.0h, 1.0h, 1.0h, 1.0h));
                    bool shadowInBounds = !BEYOND_SHADOW_FAR(shadowCoord) &&
                        shadowCoord.x > 0.004 && shadowCoord.x < 0.996 &&
                        shadowCoord.y > 0.004 && shadowCoord.y < 0.996;
                    half safeShadow = shadowInBounds ? (half)mainLight.shadowAttenuation : 1.0h;
                    half3 viewDirWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                    half backLit = pow(saturate(dot(viewDirWS, -mainLight.direction + normalWS * 0.35h)), 2.2h);
                    half wrapLift = saturate(dot(normalWS, mainLight.direction) * 0.5h + 0.5h) * (1.0h - saturate(dot(normalWS, mainLight.direction)));
                    half3 sssTint = albedo * half3(1.18h, 1.28h, 0.56h) * mainLight.color;
                    lit.rgb += sssTint * (backLit * 0.52h + wrapLift * 0.30h) * surfaceData.occlusion * lerp(0.65h, 1.0h, safeShadow);
                #endif
                lit.rgb *= CncSampleCloudShadow(input.positionWS);
                lit.rgb = CncApplyHeightDistanceFog(lit.rgb, input.positionWS);
                return half4(lit.rgb, 1.0h);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            Cull [_Cull]
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex ShadowVert
            #pragma fragment ShadowFrag
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ _ALPHATEST_ON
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
            };

            Varyings ShadowVert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posOS = CncApplyPropWind(input.positionOS.xyz);
                float3 posWS = TransformObjectToWorld(posOS);
                float3 normWS = TransformObjectToWorldNormal(input.normalOS);
                o.positionCS = TransformWorldToHClip(ApplyShadowBias(posWS, normWS, _LightDirection));
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            half4 ShadowFrag(Varyings input) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv).a - _AlphaCutoff);
                #endif
                return 0;
            }
            ENDHLSL
        }

        // 补充实例化深度预通道，供 URP 深度重建与水体岸线深度读取
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            Cull [_Cull]
            ZWrite On
            ColorMask R

            HLSLPROGRAM
            #pragma vertex DepthVert
            #pragma fragment DepthFrag
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ _ALPHATEST_ON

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
            };

            // 同步风摆偏移并输出深度裁剪坐标
            Varyings DepthVert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posOS = CncApplyPropWind(input.positionOS.xyz);
                o.positionCS = TransformObjectToHClip(posOS);
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            // 按透贴裁切叶片透明区域后写入深度
            half4 DepthFrag(Varyings input) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv).a - _AlphaCutoff);
                #endif
                return 0;
            }
            ENDHLSL
        }

        // 补充实例化深度法线通道，支撑 DepthNormals 模式的大尺度树冠与礁石 SSAO
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            Cull [_Cull]
            ZWrite On

            HLSLPROGRAM
            #pragma vertex DepthNormalsVert
            #pragma fragment DepthNormalsFrag
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ _ALPHATEST_ON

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
            };

            // 同步风摆变换并输出世界法线用于法线缓冲重建
            Varyings DepthNormalsVert(Attributes input)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(input);
                float3 posOS = CncApplyPropWind(input.positionOS.xyz);
                o.positionCS = TransformObjectToHClip(posOS);
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            // 裁切透贴边缘并写入归一化世界法线
            half4 DepthNormalsFrag(Varyings input) : SV_Target
            {
                #ifdef _ALPHATEST_ON
                    clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_CncLinearRepeat, input.uv).a - _AlphaCutoff);
                #endif
                return half4(NormalizeNormalPerPixel(input.normalWS), 0.0h);
            }
            ENDHLSL
        }
    }
}
