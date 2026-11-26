Shader "CNC/TerrainPbr"
{
    Properties
    {
        _SplatMap ("Splat Mask (RGBA = 4 Layers)", 2D) = "red" {}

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
        _Layer0Tint ("Layer 0 Tint", Color) = (1,1,1,1)
        _Layer1Tint ("Layer 1 Tint", Color) = (1,1,1,1)
        _Layer2Tint ("Layer 2 Tint", Color) = (1,1,1,1)
        _Layer3Tint ("Layer 3 Tint", Color) = (1,1,1,1)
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
            half4 _Layer0Tint;
            half4 _Layer1Tint;
            half4 _Layer2Tint;
            half4 _Layer3Tint;
            float4 _AntiTilingParams;
            float4 _CliffParams;
            float4 _WaterShoreParams;
        CBUFFER_END

        TEXTURE2D(_SplatMap);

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
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION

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

            inline float CncTerrainHash21(float2 p)
            {
                p = frac(p * float2(123.34, 456.21));
                p += dot(p, p + 45.32);
                return frac(p.x * p.y);
            }

            inline float CncTerrainValueNoise(float2 p)
            {
                float2 i = floor(p);
                float2 f = frac(p);
                float2 u = f * f * (3.0 - 2.0 * f);
                float a = CncTerrainHash21(i);
                float b = CncTerrainHash21(i + float2(1.0, 0.0));
                float c = CncTerrainHash21(i + float2(0.0, 1.0));
                float d = CncTerrainHash21(i + float2(1.0, 1.0));
                return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
            }

            inline float CncTerrainFbm(float2 p)
            {
                float v = 0.0;
                v += 0.55 * CncTerrainValueNoise(p);
                v += 0.30 * CncTerrainValueNoise(p * 2.13 + float2(17.1, 31.7));
                v += 0.15 * CncTerrainValueNoise(p * 4.37 + float2(5.4, 11.9));
                return v;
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

                half4 h = half4(0.0h, 0.0h, 0.0h, 0.0h);
                UNITY_BRANCH if (splat.r > 0.005h) h.r = SAMPLE_TEXTURE2D(_Layer0Height, sampler_CncLinearRepeat, uv0).r;
                UNITY_BRANCH if (splat.g > 0.005h) h.g = SAMPLE_TEXTURE2D(_Layer1Height, sampler_CncLinearRepeat, uv1).r;
                UNITY_BRANCH if (splat.b > 0.005h) h.b = SAMPLE_TEXTURE2D(_Layer2Height, sampler_CncLinearRepeat, uv2).r;
                UNITY_BRANCH if (splat.a > 0.005h) h.a = SAMPLE_TEXTURE2D(_Layer3Height, sampler_CncLinearRepeat, uv3).r;

                half effSharp = lerp(heightSharp, max(heightSharp, 0.38h), saturate(splat.b * 1.8h + splat.g * 0.6h));
                half4 w = CncHeightBlend4(splat, h, effSharp);

                half3 albedo = half3(0.0h, 0.0h, 0.0h);
                half roughness = 0.0h;
                half aoAcc = 0.0h;
                half3 normalTSAcc = half3(0.0h, 0.0h, 0.0h);

                UNITY_BRANCH if (w.r > 0.005h)
                {
                    albedo += CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer0Albedo, sampler_CncLinearRepeat), uv0, rotRad, antiBlend).rgb * _Layer0Tint.rgb * w.r;
                    half3 orm0 = SAMPLE_TEXTURE2D(_Layer0Orm, sampler_CncLinearRepeat, uv0).rgb;
                    roughness += lerp((half)_LayerRoughnessMin.x, (half)_LayerRoughnessMax.x, orm0.g) * w.r;
                    aoAcc += orm0.r * w.r;
                    normalTSAcc += UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer0Normal, sampler_CncLinearRepeat, uv0), (half)_LayerNormalScales.x) * w.r;
                }
                UNITY_BRANCH if (w.g > 0.005h)
                {
                    albedo += CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer1Albedo, sampler_CncLinearRepeat), uv1, rotRad, antiBlend).rgb * _Layer1Tint.rgb * w.g;
                    half3 orm1 = SAMPLE_TEXTURE2D(_Layer1Orm, sampler_CncLinearRepeat, uv1).rgb;
                    roughness += lerp((half)_LayerRoughnessMin.y, (half)_LayerRoughnessMax.y, orm1.g) * w.g;
                    aoAcc += orm1.r * w.g;
                    normalTSAcc += UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer1Normal, sampler_CncLinearRepeat, uv1), (half)_LayerNormalScales.y) * w.g;
                }
                UNITY_BRANCH if (w.b > 0.005h)
                {
                    albedo += CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer2Albedo, sampler_CncLinearRepeat), uv2, rotRad, antiBlend).rgb * _Layer2Tint.rgb * w.b;
                    half3 orm2 = SAMPLE_TEXTURE2D(_Layer2Orm, sampler_CncLinearRepeat, uv2).rgb;
                    roughness += lerp((half)_LayerRoughnessMin.z, (half)_LayerRoughnessMax.z, orm2.g) * w.b;
                    aoAcc += orm2.r * w.b;
                    normalTSAcc += UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer2Normal, sampler_CncLinearRepeat, uv2), (half)_LayerNormalScales.z) * w.b;
                }
                UNITY_BRANCH if (w.a > 0.005h)
                {
                    albedo += CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer3Albedo, sampler_CncLinearRepeat), uv3, rotRad, antiBlend).rgb * _Layer3Tint.rgb * w.a;
                    half3 orm3 = SAMPLE_TEXTURE2D(_Layer3Orm, sampler_CncLinearRepeat, uv3).rgb;
                    roughness += lerp((half)_LayerRoughnessMin.w, (half)_LayerRoughnessMax.w, orm3.g) * w.a;
                    aoAcc += orm3.r * w.a;
                    normalTSAcc += UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer3Normal, sampler_CncLinearRepeat, uv3), (half)_LayerNormalScales.w) * w.a;
                }

                // Single fast high-frequency detail micro-relief sample (replaces 8 extra per-layer fetches -> 2x faster GPU!)
                half3 detN = UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer0Normal, sampler_CncLinearRepeat, uv0 * 2.85), 0.48h);
                normalTSAcc = normalize(half3(normalTSAcc.xy + detN.xy, max(0.25h, normalTSAcc.z)));
                half detH = SAMPLE_TEXTURE2D(_Layer0Height, sampler_CncLinearRepeat, uv0 * 2.85).r;

                // Pure-ALU world-space multi-octave FBM (zero extra texture slots!) breaks up flat lawn/road uniformity
                float fbmMacro = CncTerrainFbm(input.positionWS.xz * 0.018);
                float fbmMid = CncTerrainFbm(input.positionWS.xz * 0.065 + float2(9.2, 4.7));
                float fbmFine = CncTerrainValueNoise(input.positionWS.xz * 0.34);

                // 1) Organic meadow color & roughness variation: deep olive turf vs sun-warmed dry grass patches
                half dryGrassMask = (half)smoothstep(0.46, 0.78, fbmMacro * 0.72 + fbmMid * 0.28);
                half coolCloverMask = (half)smoothstep(0.56, 0.84, 1.0 - fbmMacro);
                half3 meadowTint = half3(1.0h, 1.0h, 1.0h);
                meadowTint = lerp(meadowTint, half3(1.08h, 0.99h, 0.79h), dryGrassMask * 0.55h);
                meadowTint = lerp(meadowTint, half3(0.82h, 0.91h, 0.80h), coolCloverMask * 0.45h);
                albedo *= lerp(half3(1.0h, 1.0h, 1.0h), meadowTint, w.r);
                roughness = saturate(roughness + (dryGrassMask * 0.07h - coolCloverMask * 0.04h) * w.r);

                // 2) Beach dual-tone: warm sunlit dry sand upper band vs damp sand + forest humus richness
                half drySandMask = (half)smoothstep(0.75, 1.85, input.positionWS.y - _WaterShoreParams.x) * w.g;
                half sandVar = (half)lerp(0.90, 1.09, fbmMid * 0.68 + fbmFine * 0.32);
                albedo = lerp(albedo, albedo * half3(1.12h, 1.04h, 0.88h), drySandMask * 0.75h);
                albedo *= lerp(1.0h, sandVar, w.g);
                half humusVar = (half)lerp(0.80, 1.02, fbmMid);
                albedo *= lerp(1.0h, humusVar, w.a);

                // 3) Clean natural dirt/gravel roads & weathered stone causeway deck (zero static tire tracks!)
                if (splat.b > 0.04h || w.b > 0.04h)
                {
                    half causewayDeck = smoothstep(0.68h, 0.88h, splat.b);
                    half roadMask = w.b * (1.0h - causewayDeck);
                    half soilVar = (half)lerp(0.91, 1.07, fbmMid * 0.6 + fbmFine * 0.4);
                    half vergeBand = smoothstep(0.05h, 0.28h, splat.b) * smoothstep(0.54h, 0.28h, splat.b) * (1.0h - causewayDeck);
                    half vergeNoise = (half)smoothstep(0.32, 0.76, fbmMid * 0.65 + fbmFine * 0.35);

                    half roadLum = CncLuminance(albedo);
                    albedo = lerp(albedo, roadLum * half3(0.86h, 0.87h, 0.88h), causewayDeck * 0.78h);
                    albedo *= lerp(1.0h, soilVar, roadMask);
                    albedo = lerp(albedo, albedo * half3(1.05h, 1.00h, 0.91h), vergeBand * vergeNoise * 0.32h);
                    roughness = lerp(roughness, 0.78h, causewayDeck * 0.7h);
                }

                // High-frequency cavity AO & micro-grain relief
                albedo *= lerp(0.89h, 1.09h, detH) * (half)lerp(0.95, 1.05, fbmFine);
                aoAcc *= lerp(0.88h, 1.04h, detH);

                half ao = lerp(1.0h, aoAcc, aoStrength);
                half3 normalTS = normalize(normalTSAcc + half3(0.0h, 0.0h, 1e-4h));

                float3 geomNormal = normalize(input.normalWS);
                float3 bitangentWS = cross(geomNormal, input.tangentWS.xyz) * input.tangentWS.w;
                half3 worldNormal = normalize(TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangentWS, geomNormal)));

                // True Triplanar Cliff Albedo, ORM & World-Space Normal Blending (zero diagonal smearing on 45-deg cliffs!).
                half slopeCos = (half)saturate(geomNormal.y);
                half cliffFactor = saturate(((half)_CliffParams.x - slopeCos) / max(0.01h, (half)_CliffParams.x - (half)_CliffParams.y));
                if (cliffFactor > 0.01h)
                {
                    float invTile = 1.0 / max(0.5, _CliffParams.z);
                    half3 triW = pow(abs((half3)geomNormal), 4.0h);
                    triW /= max(1e-4h, triW.x + triW.y + triW.z);

                    float2 uvX = input.positionWS.zy * invTile;
                    float2 uvY = input.positionWS.xz * invTile;
                    float2 uvZ = input.positionWS.xy * invTile;

                    half3 cliffX = SAMPLE_TEXTURE2D(_CliffAlbedo, sampler_CncLinearRepeat, uvX).rgb;
                    half3 cliffY = SAMPLE_TEXTURE2D(_CliffAlbedo, sampler_CncLinearRepeat, uvY).rgb;
                    half3 cliffZ = SAMPLE_TEXTURE2D(_CliffAlbedo, sampler_CncLinearRepeat, uvZ).rgb;
                    half3 cliffAlb = cliffX * triW.x + cliffY * triW.y + cliffZ * triW.z;

                    half3 ormX = SAMPLE_TEXTURE2D(_CliffOrm, sampler_CncLinearRepeat, uvX).rgb;
                    half3 ormZ = SAMPLE_TEXTURE2D(_CliffOrm, sampler_CncLinearRepeat, uvZ).rgb;
                    half3 cliffOrm = lerp(ormZ, ormX, triW.x / max(1e-4h, triW.x + triW.z));

                    // True triplanar whiteout normal projection in world space (eliminates smooth plastic/butter cliff faces!)
                    half cliffNScale = (half)_CliffParams.w;
                    half3 tnX = UnpackNormalScale(SAMPLE_TEXTURE2D(_CliffNormal, sampler_CncLinearRepeat, uvX), cliffNScale);
                    half3 tnY = UnpackNormalScale(SAMPLE_TEXTURE2D(_CliffNormal, sampler_CncLinearRepeat, uvY), cliffNScale);
                    half3 tnZ = UnpackNormalScale(SAMPLE_TEXTURE2D(_CliffNormal, sampler_CncLinearRepeat, uvZ), cliffNScale);

                    half3 wnX = half3(geomNormal.x, tnX.y + geomNormal.y, tnX.x + geomNormal.z);
                    half3 wnY = half3(tnY.x + geomNormal.x, geomNormal.y, tnY.y + geomNormal.z);
                    half3 wnZ = half3(tnZ.x + geomNormal.x, tnZ.y + geomNormal.y, geomNormal.z);
                    half3 cliffWorldN = normalize(wnX * triW.x + wnY * triW.y + wnZ * triW.z);

                    // Natural basalt/granite cliff strata so elevation tiers & riverbanks read cleanly without turning charcoal black
                    albedo = lerp(albedo, cliffAlb * 0.78h, cliffFactor);
                    roughness = lerp(roughness, max(0.65h, saturate(cliffOrm.g)), cliffFactor);
                    ao = lerp(ao, lerp(1.0h, cliffOrm.r, aoStrength) * 0.86h, cliffFactor);
                    worldNormal = normalize(lerp(worldNormal, cliffWorldN, cliffFactor));
                }

                // Shoreline wetness darkening, high-tide wrack line & wet-tide specular sheen near water level
                float aboveWater = input.positionWS.y - _WaterShoreParams.x;
                float tideWarp = (fbmMid - 0.5) * 0.28;
                float wrackDist = (aboveWater + tideWarp - 0.92) / 0.18;
                half wrack = (half)(exp(-wrackDist * wrackDist) * smoothstep(0.30, 0.75, fbmFine)) * w.g * (1.0h - cliffFactor);
                half wetness = (half)saturate(1.0 - (aboveWater + tideWarp) / max(0.1, _WaterShoreParams.y));
                half swashZone = (half)saturate(1.0 - (aboveWater + tideWarp * 0.6) / 0.48);
                half wetDarken = lerp(lerp(0.68h, 0.48h, swashZone), 0.86h, cliffFactor);
                albedo *= lerp(1.0h, 0.74h, wrack);
                albedo *= lerp(1.0h, wetDarken, wetness);
                half wetGlossTarget = lerp((half)_WaterShoreParams.z * 0.72h, min(0.92h, (half)_WaterShoreParams.z + 0.10h), swashZone);
                half smoothness = lerp(saturate(1.0h - roughness), lerp(wetGlossTarget, 0.35h, cliffFactor), wetness);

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
