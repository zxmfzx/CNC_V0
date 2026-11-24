Shader "CNC/TerrainPbr"
{
    Properties
    {
        _SplatMap ("Splat Mask (RGBA = 4 Layers)", 2D) = "red" {}
        _CliffWaterMask ("Cliff/Water Mask", 2D) = "black" {}

        _Layer0Albedo ("Layer 0 Albedo (R)", 2D) = "white" {}
        _Layer0Normal ("Layer 0 Normal", 2D) = "bump" {}
        _Layer0Orm ("Layer 0 ORM", 2D) = "white" {}
        _Layer0Height ("Layer 0 Height", 2D) = "gray" {}

        _Layer1Albedo ("Layer 1 Albedo (G)", 2D) = "white" {}
        _Layer1Normal ("Layer 1 Normal", 2D) = "bump" {}
        _Layer1Orm ("Layer 1 ORM", 2D) = "white" {}
        _Layer1Height ("Layer 1 Height", 2D) = "gray" {}

        _Layer2Albedo ("Layer 2 Albedo (B)", 2D) = "white" {}
        _Layer2Normal ("Layer 2 Normal", 2D) = "bump" {}
        _Layer2Orm ("Layer 2 ORM", 2D) = "white" {}
        _Layer2Height ("Layer 2 Height", 2D) = "gray" {}

        _Layer3Albedo ("Layer 3 Albedo (A)", 2D) = "white" {}
        _Layer3Normal ("Layer 3 Normal", 2D) = "bump" {}
        _Layer3Orm ("Layer 3 ORM", 2D) = "white" {}
        _Layer3Height ("Layer 3 Height", 2D) = "gray" {}

        _CliffAlbedo ("Cliff Albedo", 2D) = "gray" {}
        _CliffNormal ("Cliff Normal", 2D) = "bump" {}
        _CliffOrm ("Cliff ORM", 2D) = "white" {}

        _LayerTileMeters ("Layer Tile Meters (XYZW)", Vector) = (12,12,12,12)
        _LayerNormalScales ("Layer Normal Scales (XYZW)", Vector) = (1,1,1,1)
        _LayerRoughnessMin ("Layer Roughness Min (XYZW)", Vector) = (0.35,0.45,0.50,0.40)
        _LayerRoughnessMax ("Layer Roughness Max (XYZW)", Vector) = (0.85,0.92,0.95,0.88)
        _AntiTilingParams ("AntiTiling (RotRad, Blend, HeightSharpness, AoStrength)", Vector) = (0.645,0.40,0.20,0.85)
        _CliffParams ("Cliff (SlopeStartCos, SlopeFullCos, TriplanarTileMeters, CliffNormalScale)", Vector) = (0.898,0.809,10.0,1.2)
        _WaterShoreParams ("Water (WaterLevel, ShoreWetHeight, WetSmoothness, Unused)", Vector) = (0.0,1.2,0.82,0.0)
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
            float4 _SplatMap_ST;
            float4 _LayerTileMeters;
            float4 _LayerNormalScales;
            float4 _LayerRoughnessMin;
            float4 _LayerRoughnessMax;
            float4 _AntiTilingParams;
            float4 _CliffParams;
            float4 _WaterShoreParams;
        CBUFFER_END

        TEXTURE2D(_SplatMap);
        TEXTURE2D(_CliffWaterMask);

        TEXTURE2D(_Layer0Albedo); TEXTURE2D(_Layer0Normal); TEXTURE2D(_Layer0Orm); TEXTURE2D(_Layer0Height);
        TEXTURE2D(_Layer1Albedo); TEXTURE2D(_Layer1Normal); TEXTURE2D(_Layer1Orm); TEXTURE2D(_Layer1Height);
        TEXTURE2D(_Layer2Albedo); TEXTURE2D(_Layer2Normal); TEXTURE2D(_Layer2Orm); TEXTURE2D(_Layer2Height);
        TEXTURE2D(_Layer3Albedo); TEXTURE2D(_Layer3Normal); TEXTURE2D(_Layer3Orm); TEXTURE2D(_Layer3Height);

        TEXTURE2D(_CliffAlbedo); TEXTURE2D(_CliffNormal); TEXTURE2D(_CliffOrm);
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float4 tangentWS  : TEXCOORD2;
                float2 uv         : TEXCOORD3;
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
                output.uv = TRANSFORM_TEX(input.uv, _SplatMap);
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half4 splat = SAMPLE_TEXTURE2D(_SplatMap, sampler_CncLinearClamp, input.uv);
                half splatSum = splat.r + splat.g + splat.b + splat.a;
                splat = splatSum > 1e-4h ? (splat / splatSum) : half4(1.0h, 0.0h, 0.0h, 0.0h);

                float2 uv0 = input.positionWS.xz / max(0.5, _LayerTileMeters.x);
                float2 uv1 = input.positionWS.xz / max(0.5, _LayerTileMeters.y);
                float2 uv2 = input.positionWS.xz / max(0.5, _LayerTileMeters.z);
                float2 uv3 = input.positionWS.xz / max(0.5, _LayerTileMeters.w);

                half rotRad = (half)_AntiTilingParams.x;
                half antiBlend = (half)_AntiTilingParams.y;
                half heightSharp = (half)_AntiTilingParams.z;
                half aoStrength = (half)_AntiTilingParams.w;

                half4 h;
                h.r = SAMPLE_TEXTURE2D(_Layer0Height, sampler_CncLinearRepeat, uv0).r;
                h.g = SAMPLE_TEXTURE2D(_Layer1Height, sampler_CncLinearRepeat, uv1).r;
                h.b = SAMPLE_TEXTURE2D(_Layer2Height, sampler_CncLinearRepeat, uv2).r;
                h.a = SAMPLE_TEXTURE2D(_Layer3Height, sampler_CncLinearRepeat, uv3).r;

                half4 w = CncHeightBlend4(splat, h, heightSharp);

                half3 alb0 = CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer0Albedo, sampler_CncLinearRepeat), uv0, rotRad, antiBlend).rgb;
                half3 alb1 = CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer1Albedo, sampler_CncLinearRepeat), uv1, rotRad, antiBlend).rgb;
                half3 alb2 = CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer2Albedo, sampler_CncLinearRepeat), uv2, rotRad, antiBlend).rgb;
                half3 alb3 = CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer3Albedo, sampler_CncLinearRepeat), uv3, rotRad, antiBlend).rgb;
                half3 albedo = alb0 * w.r + alb1 * w.g + alb2 * w.b + alb3 * w.a;

                half3 orm0 = SAMPLE_TEXTURE2D(_Layer0Orm, sampler_CncLinearRepeat, uv0).rgb;
                half3 orm1 = SAMPLE_TEXTURE2D(_Layer1Orm, sampler_CncLinearRepeat, uv1).rgb;
                half3 orm2 = SAMPLE_TEXTURE2D(_Layer2Orm, sampler_CncLinearRepeat, uv2).rgb;
                half3 orm3 = SAMPLE_TEXTURE2D(_Layer3Orm, sampler_CncLinearRepeat, uv3).rgb;

                half r0 = lerp((half)_LayerRoughnessMin.x, (half)_LayerRoughnessMax.x, orm0.g);
                half r1 = lerp((half)_LayerRoughnessMin.y, (half)_LayerRoughnessMax.y, orm1.g);
                half r2 = lerp((half)_LayerRoughnessMin.z, (half)_LayerRoughnessMax.z, orm2.g);
                half r3 = lerp((half)_LayerRoughnessMin.w, (half)_LayerRoughnessMax.w, orm3.g);

                half roughness = r0 * w.r + r1 * w.g + r2 * w.b + r3 * w.a;
                half ao = lerp(1.0h, orm0.r * w.r + orm1.r * w.g + orm2.r * w.b + orm3.r * w.a, aoStrength);

                half3 n0 = UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer0Normal, sampler_CncLinearRepeat, uv0), (half)_LayerNormalScales.x);
                half3 n1 = UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer1Normal, sampler_CncLinearRepeat, uv1), (half)_LayerNormalScales.y);
                half3 n2 = UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer2Normal, sampler_CncLinearRepeat, uv2), (half)_LayerNormalScales.z);
                half3 n3 = UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer3Normal, sampler_CncLinearRepeat, uv3), (half)_LayerNormalScales.w);
                half3 normalTS = normalize(n0 * w.r + n1 * w.g + n2 * w.b + n3 * w.a);

                float3 geomNormal = normalize(input.normalWS);
                float3 bitangentWS = cross(geomNormal, input.tangentWS.xyz) * input.tangentWS.w;
                half3 worldNormal = normalize(TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, geomNormal)));

                // Steep-slope triplanar cliff blending.
                half slopeCos = (half)saturate(geomNormal.y);
                half cliffFactor = saturate(((half)_CliffParams.x - slopeCos) / max(0.01h, (half)_CliffParams.x - (half)_CliffParams.y));
                if (cliffFactor > 0.01h)
                {
                    float invTile = 1.0 / max(0.5, _CliffParams.z);
                    half3 triW = pow(abs((half3)geomNormal), 4.0h);
                    triW /= max(1e-4h, triW.x + triW.y + triW.z);

                    half3 cliffX = SAMPLE_TEXTURE2D(_CliffAlbedo, sampler_CncLinearRepeat, input.positionWS.zy * invTile).rgb;
                    half3 cliffY = SAMPLE_TEXTURE2D(_CliffAlbedo, sampler_CncLinearRepeat, input.positionWS.xz * invTile).rgb;
                    half3 cliffZ = SAMPLE_TEXTURE2D(_CliffAlbedo, sampler_CncLinearRepeat, input.positionWS.xy * invTile).rgb;
                    half3 cliffAlb = cliffX * triW.x + cliffY * triW.y + cliffZ * triW.z;

                    half3 cliffOrm = SAMPLE_TEXTURE2D(_CliffOrm, sampler_CncLinearRepeat, input.positionWS.xy * invTile).rgb;
                    half3 cliffN = UnpackNormalScale(SAMPLE_TEXTURE2D(_CliffNormal, sampler_CncLinearRepeat, input.positionWS.xy * invTile), (half)_CliffParams.w);
                    half3 cliffWorldN = normalize(TransformTangentToWorld(cliffN, half3x3(input.tangentWS.xyz, bitangentWS, geomNormal)));

                    albedo = lerp(albedo, cliffAlb, cliffFactor);
                    roughness = lerp(roughness, saturate(cliffOrm.g), cliffFactor);
                    ao = lerp(ao, lerp(1.0h, cliffOrm.r, aoStrength), cliffFactor);
                    worldNormal = normalize(lerp(worldNormal, cliffWorldN, cliffFactor));
                }

                // Shoreline wetness darkening & gloss boost near water level.
                float aboveWater = input.positionWS.y - _WaterShoreParams.x;
                half wetness = (half)saturate(1.0 - aboveWater / max(0.1, _WaterShoreParams.y));
                albedo *= lerp(1.0h, 0.58h, wetness);
                half smoothness = lerp(saturate(1.0h - roughness), (half)_WaterShoreParams.z, wetness);

                // RTS readability: gentle terrain saturation & luminance clamp so units pop cleanly.
                half terrainSat = _CncReadabilityParams.x > 0.01 ? (half)_CncReadabilityParams.x : 1.0h;
                albedo = CncAdjustSaturation(albedo, terrainSat);
                if (_CncReadabilityExtra.y > _CncReadabilityExtra.x)
                {
                    albedo = CncClampLuminance(albedo, (half)_CncReadabilityExtra.x, (half)_CncReadabilityExtra.y);
                }

                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                InputData inputData = CncBuildInputData(input.positionWS, worldNormal, shadowCoord);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.metallic = 0.0h;
                surfaceData.smoothness = smoothness;
                surfaceData.occlusion = saturate(ao);
                surfaceData.alpha = 1.0h;

                half4 lit = UniversalFragmentPBR(inputData, surfaceData);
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
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex ShadowVert
            #pragma fragment ShadowFrag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; };
            struct Varyings { float4 positionCS : SV_POSITION; };

            Varyings ShadowVert(Attributes input)
            {
                Varyings o;
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normWS = TransformObjectToWorldNormal(input.normalOS);
                o.positionCS = TransformWorldToHClip(ApplyShadowBias(posWS, normWS, _LightDirection));
                return o;
            }
            half4 ShadowFrag(Varyings input) : SV_Target { return 0; }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask R

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            struct Attributes { float4 positionOS : POSITION; };
            struct Varyings { float4 positionCS : SV_POSITION; };
            Varyings Vert(Attributes i) { Varyings o; o.positionCS = TransformObjectToHClip(i.positionOS.xyz); return o; }
            half4 Frag(Varyings i) : SV_Target { return 0; }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 normalWS : TEXCOORD0; };
            Varyings Vert(Attributes i) { Varyings o; o.positionCS = TransformObjectToHClip(i.positionOS.xyz); o.normalWS = TransformObjectToWorldNormal(i.normalOS); return o; }
            half4 Frag(Varyings i) : SV_Target { return half4(NormalizeNormalPerPixel(i.normalWS), 0.0h); }
            ENDHLSL
        }
    }
}
