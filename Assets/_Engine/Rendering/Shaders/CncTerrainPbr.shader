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
        _CliffTint ("Cliff Tint", Color) = (1,1,1,1)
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
            half4 _CliffTint;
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
                    normalTSAcc += CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_Layer0Normal, sampler_CncLinearRepeat), uv0, (half)_LayerNormalScales.x, rotRad, antiBlend) * w.r;
                }
                UNITY_BRANCH if (w.g > 0.005h)
                {
                    albedo += CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer1Albedo, sampler_CncLinearRepeat), uv1, rotRad, antiBlend).rgb * _Layer1Tint.rgb * w.g;
                    half3 orm1 = SAMPLE_TEXTURE2D(_Layer1Orm, sampler_CncLinearRepeat, uv1).rgb;
                    roughness += lerp((half)_LayerRoughnessMin.y, (half)_LayerRoughnessMax.y, orm1.g) * w.g;
                    aoAcc += orm1.r * w.g;
                    normalTSAcc += CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_Layer1Normal, sampler_CncLinearRepeat), uv1, (half)_LayerNormalScales.y, rotRad, antiBlend) * w.g;
                }
                UNITY_BRANCH if (w.b > 0.005h)
                {
                    albedo += CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer2Albedo, sampler_CncLinearRepeat), uv2, rotRad, antiBlend).rgb * _Layer2Tint.rgb * w.b;
                    half3 orm2 = SAMPLE_TEXTURE2D(_Layer2Orm, sampler_CncLinearRepeat, uv2).rgb;
                    roughness += lerp((half)_LayerRoughnessMin.z, (half)_LayerRoughnessMax.z, orm2.g) * w.b;
                    aoAcc += orm2.r * w.b;
                    normalTSAcc += CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_Layer2Normal, sampler_CncLinearRepeat), uv2, (half)_LayerNormalScales.z, rotRad, antiBlend) * w.b;
                }
                UNITY_BRANCH if (w.a > 0.005h)
                {
                    albedo += CncSampleAntiTiling(TEXTURE2D_ARGS(_Layer3Albedo, sampler_CncLinearRepeat), uv3, rotRad, antiBlend).rgb * _Layer3Tint.rgb * w.a;
                    half3 orm3 = SAMPLE_TEXTURE2D(_Layer3Orm, sampler_CncLinearRepeat, uv3).rgb;
                    roughness += lerp((half)_LayerRoughnessMin.w, (half)_LayerRoughnessMax.w, orm3.g) * w.a;
                    aoAcc += orm3.r * w.a;
                    normalTSAcc += CncSampleAntiTilingNormal(TEXTURE2D_ARGS(_Layer3Normal, sampler_CncLinearRepeat), uv3, (half)_LayerNormalScales.w, rotRad, antiBlend) * w.a;
                }

                // 大幅降低二次旋转细节法线强度，消除沙地在低角度侧光下干涉产生的密集虫纹沟壑
                float2 detUv = CncRotateUV(uv0 * 1.85 + float2(0.41, 0.19), 0.92h);
                // 仅保留极轻微颗粒微表面法线，维持微缩沙盘台面细腻温润质感
                half3 detN = UnpackNormalScale(SAMPLE_TEXTURE2D(_Layer0Normal, sampler_CncLinearRepeat, detUv), 0.07h);
                detN.xy = (half2)CncRotateUV(detN.xy, -0.92h);
                normalTSAcc = normalize(half3(normalTSAcc.xy + detN.xy, max(0.25h, normalTSAcc.z)));
                half detH = SAMPLE_TEXTURE2D(_Layer0Height, sampler_CncLinearRepeat, detUv).r;

                // Pure-ALU world-space multi-octave FBM (zero extra texture slots!) breaks up flat lawn/road uniformity
                float fbmMacro = CncTerrainFbm(input.positionWS.xz * 0.018);
                float fbmMid = CncTerrainFbm(input.positionWS.xz * 0.065 + float2(9.2, 4.7));
                float fbmFine = CncTerrainValueNoise(input.positionWS.xz * 0.34);

                // 1) Grass biome micro-variation (strictly gated to lush green layers; identity 1.0 on desert/snow/soil).
                half dryGrassMask = (half)smoothstep(0.46, 0.78, fbmMacro * 0.72 + fbmMid * 0.28);
                half coolCloverMask = (half)smoothstep(0.56, 0.84, 1.0 - fbmMacro);
                half isGrassBase = step(albedo.r * 1.06h, albedo.g) * step(albedo.b * 1.15h, albedo.g);
                half3 meadowTint = half3(1.0h, 1.0h, 1.0h);
                meadowTint = lerp(meadowTint, lerp(half3(1.0h, 1.0h, 1.0h), half3(1.08h, 0.99h, 0.79h), isGrassBase), dryGrassMask * 0.55h);
                meadowTint = lerp(meadowTint, lerp(half3(1.0h, 1.0h, 1.0h), half3(0.82h, 0.91h, 0.80h), isGrassBase), coolCloverMask * 0.45h);
                albedo *= lerp(half3(1.0h, 1.0h, 1.0h), meadowTint, w.r);
                roughness = saturate(roughness + (dryGrassMask * 0.05h - coolCloverMask * 0.03h) * w.r * isGrassBase);

                // 通用低频宏观变化（Macro Variation：色阶 + 轻微冷暖色相 + 粗糙度双调制，沙漠/雪地/都市所有主题插件通用）
                half macroBlend = (half)(fbmMacro * 0.68 + fbmMid * 0.32);
                half macroVar = lerp(0.90h, 1.07h, macroBlend);
                // 极克制的宏观暖阳脊 vs 压实微凉谷色温差，打破大片单色平铺空旷感而不改主色相
                half3 macroTempTint = lerp(half3(0.975h, 0.985h, 1.015h), half3(1.025h, 1.005h, 0.965h), macroBlend);
                // 保持细腻微缩砂砾微差而不再拉出黑褐色沟谷
                half microVar = lerp(0.96h, 1.04h, detH) * (half)lerp(0.97, 1.03, fbmFine);
                albedo *= macroVar * microVar * macroTempTint;
                // 温和叠加微起伏遮蔽与宏观松紧粗糙度变化
                aoAcc *= lerp(0.94h, 1.03h, detH);
                roughness = saturate(roughness + (0.5h - detH) * 0.06h + (macroBlend - 0.5h) * 0.14h);

                // 3) 道路/滨水步道压实粗糙度 + 内缘接缝接触压暗（Grounding Edge AO，让硬质步道自然嵌入地面而非生硬贴片）
                if (splat.b > 0.04h || w.b > 0.04h)
                {
                    half causewayDeck = smoothstep(0.68h, 0.88h, splat.b);
                    roughness = lerp(roughness, 0.78h, causewayDeck * 0.50h);
                    half promenadeSeam = splat.b * (1.0h - splat.b) * 4.0h;
                    aoAcc *= lerp(1.0h, 0.89h, promenadeSeam * (half)lerp(0.75, 1.0, fbmMid));
                }

                // 4) 严格保持地形四通道完全由 Biome 主题插件材质驱动（移除硬编码绿草色，确保沙漠/雪地/都市插件正交纯净）
                // 仅在树林/生态通道 (splat.a) 内部叠加温和的林下接触微遮蔽，增强植被接地立体感而不篡改固有色相
                if (splat.a > 0.15h && splat.b < 0.12h)
                {
                    half groveCoreAo = smoothstep(0.28h, 0.82h, splat.a) * (1.0h - smoothstep(0.04h, 0.12h, splat.b));
                    aoAcc *= lerp(1.0h, 0.90h, groveCoreAo);
                }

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

                    // Natural cliff strata faithful to material tint & scanned rock ORM
                    albedo = lerp(albedo, cliffAlb * _CliffTint.rgb, cliffFactor);
                    roughness = lerp(roughness, max(0.65h, saturate(cliffOrm.g)), cliffFactor);
                    ao = lerp(ao, lerp(1.0h, cliffOrm.r, aoStrength), cliffFactor);
                    worldNormal = normalize(lerp(worldNormal, cliffWorldN, cliffFactor));
                }

                // 在陡坡岸缘顶线叠加风化压顶石高亮带，强化微缩沙盘的硬表面台地边界秩序
                float aboveWater = input.positionWS.y - _WaterShoreParams.x;
                half copingBand = smoothstep(0.08h, 0.34h, cliffFactor) * (1.0h - smoothstep(0.42h, 0.78h, cliffFactor));
                half copingHeightGate = (half)smoothstep(1.35, 2.35, aboveWater);
                albedo = lerp(albedo, albedo * half3(1.08h, 1.06h, 1.02h), copingBand * copingHeightGate * 0.55h);
                ao *= lerp(1.0h, 0.86h, smoothstep(0.45h, 0.90h, cliffFactor) * (1.0h - copingHeightGate * 0.4h));

                // 强化岸际潮湿压暗、高潮线水渍以及陡坡护岸下缘湿石暗带
                float tideWarp = (fbmMid - 0.5) * 0.28;
                float wrackDist = (aboveWater + tideWarp - 0.92) / 0.18;
                half wrack = (half)(exp(-wrackDist * wrackDist) * smoothstep(0.30, 0.75, fbmFine)) * w.g * (1.0h - cliffFactor);
                half wetness = (half)saturate(1.0 - (aboveWater + tideWarp) / max(0.1, _WaterShoreParams.y));
                half swashZone = (half)saturate(1.0 - (aboveWater + tideWarp * 0.6) / 0.48);
                // 护岸崖壁水线区施加更深邃的湿石暗化，贴合海港砌石潮汐浸润质感
                half cliffWetDarken = lerp(0.76h, 0.58h, swashZone);
                half wetDarken = lerp(lerp(0.84h, 0.70h, swashZone), cliffWetDarken, cliffFactor);
                albedo *= lerp(1.0h, 0.86h, wrack);
                albedo *= lerp(1.0h, wetDarken, wetness);
                half wetGlossTarget = lerp((half)_WaterShoreParams.z * 0.72h, min(0.92h, (half)_WaterShoreParams.z + 0.10h), swashZone);
                half smoothness = lerp(saturate(1.0h - roughness), lerp(wetGlossTarget, 0.48h, cliffFactor), wetness);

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
