using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.MapData
{
    public sealed class SynthesizedSplatData
    {
        public int Width { get; }
        public int Height { get; }
        public byte[] Rgba32Bytes { get; }
        public float[] ForestFloorDensity { get; }

        public SynthesizedSplatData(int width, int height, byte[] rgba32Bytes, float[] forestFloorDensity)
        {
            Width = width;
            Height = height;
            Rgba32Bytes = rgba32Bytes;
            ForestFloorDensity = forestFloorDensity;
        }

        public float SampleForestDensity(float u01, float v01)
        {
            if (ForestFloorDensity == null || ForestFloorDensity.Length != Width * Height) return 0f;
            int x = Math.Max(0, Math.Min(Width - 1, (int)(u01 * (Width - 1))));
            int y = Math.Max(0, Math.Min(Height - 1, (int)(v01 * (Height - 1))));
            return ForestFloorDensity[y * Width + x];
        }
    }

    public sealed class SynthesizedMapResult
    {
        public TerrainHeightGrid Terrain { get; }
        public NavStaticGrid Nav { get; }
        public SynthesizedSplatData Splat { get; }

        public SynthesizedMapResult(TerrainHeightGrid terrain, NavStaticGrid nav, SynthesizedSplatData splat)
        {
            Terrain = terrain;
            Nav = nav;
            Splat = splat;
        }
    }

    /// <summary>
    /// Pure C# deterministic parametric map generator (zero UnityEngine dependencies).
    /// Synthesizes high-resolution 16-bit TerrainHeightGrid, NavStaticGrid, smooth Catmull-Rom convoy road networks,
    /// woodland forest humus masks, and 4-channel RGBA biome splat maps directly from MapSpec.Generator JSON.
    /// Changing MapSpec.BiomeId instantly reskins the entire terrain with zero binary regeneration.
    /// </summary>
    public static class ParametricMapSynthesizer
    {
        public static SynthesizedMapResult Synthesize(MapSpec spec)
        {
            if (spec == null) throw new ArgumentNullException(nameof(spec));
            var bounds = spec.Bounds ?? new MapBoundsSpec();
            var gen = spec.Generator ?? new MapGeneratorSpec();

            int hRes = Math.Max(32, Math.Min(1025, gen.HeightmapResolution));
            int sRes = Math.Max(64, Math.Min(1024, gen.SplatResolution));
            float widthM = Math.Max(64f, bounds.WidthMeters);
            float heightM = Math.Max(64f, bounds.HeightMeters);
            float minElev = bounds.MinElevationMeters;
            float maxElev = Math.Max(minElev + 4f, bounds.MaxElevationMeters);
            float elevSpan = maxElev - minElev;
            float waterLevel = bounds.HasWater ? bounds.WaterLevelMeters : minElev - 5f;

            var noise = new DeterministicPerlin2D(gen.Seed);
            var sampledRoads = BuildRoadPolylines(gen, spec.Roads);
            bool hasCauseway = gen.River != null && gen.River.Enabled &&
                               gen.River.CausewayStartXZ != null && gen.River.CausewayStartXZ.Length >= 2 &&
                               gen.River.CausewayEndXZ != null && gen.River.CausewayEndXZ.Length >= 2;
            float cwAx = hasCauseway ? gen.River.CausewayStartXZ[0] : 0f;
            float cwAz = hasCauseway ? gen.River.CausewayStartXZ[1] : 0f;
            float cwBx = hasCauseway ? gen.River.CausewayEndXZ[0] : 0f;
            float cwBz = hasCauseway ? gen.River.CausewayEndXZ[1] : 0f;

            // Pre-compute island amphibious slipways and resource node center elevations
            var solvedSlipways = (gen.Islands != null && gen.Islands.Count > 0) ? SolveIslandSlipways(gen) : null;
            var resourceNodes = spec.GameplayAnchors?.ResourceNodes;
            var spawnPoints = spec.GameplayAnchors?.SpawnPoints;
            float[] oreCenterHeights = null;
            if (resourceNodes != null && resourceNodes.Count > 0)
            {
                oreCenterHeights = new float[resourceNodes.Count];
                for (int i = 0; i < resourceNodes.Count; i++)
                {
                    var rn = resourceNodes[i].PositionXZ;
                    if (rn != null && rn.Length >= 2)
                    {
                        float uxOre = Clamp01((rn[0] + widthM * 0.5f) / widthM);
                        float vzOre = Clamp01((rn[1] + heightM * 0.5f) / heightM);
                        oreCenterHeights[i] = EvaluateHeight(rn[0], rn[1], uxOre, vzOre, widthM, gen, noise, bounds, solvedSlipways);
                    }
                }
            }

            // 1. Synthesize 16-bit height grid
            var heightsU16 = new ushort[hRes * hRes];
            float invH = 1f / (hRes - 1);

            for (int z = 0; z < hRes; z++)
            {
                float vz = z * invH;
                float wz = (vz - 0.5f) * heightM;
                for (int x = 0; x < hRes; x++)
                {
                    float ux = x * invH;
                    float wx = (ux - 0.5f) * widthM;
                    float h = EvaluateHeight(wx, wz, ux, vz, widthM, gen, noise, bounds, solvedSlipways);

                    // Gently level dry land under ore deposits so OreDecal & 43m mineral fields seat flush on uneven slopes
                    if (oreCenterHeights != null && h > waterLevel + 1.5f)
                    {
                        for (int rIdx = 0; rIdx < resourceNodes.Count; rIdx++)
                        {
                            var rn = resourceNodes[rIdx].PositionXZ;
                            if (rn == null || rn.Length < 2) continue;
                            float dOre = Distance2D(wx, wz, rn[0], rn[1]);
                            if (dOre < 23.5f)
                            {
                                float oreFlat = 1f - SmoothStep(13.5f, 23.5f, dOre);
                                h = Lerp(h, oreCenterHeights[rIdx], oreFlat * 0.90f);
                            }
                        }
                    }

                    // Subtle roadbed depression & raised grassy shoulder berms on dry inland terrain ONLY.
                    // Strictly gated by water-elevation safety factor so river fords & beaches never deepen or block NavStaticGrid!
                    if (sampledRoads.Count > 0)
                    {
                        float roadDist = DistToPolylines(wx, wz, sampledRoads);
                        if (roadDist < 8.5f)
                        {
                            float fordSafety = bounds.HasWater
                                ? SmoothStep(waterLevel + 0.8f, waterLevel + 2.2f, h)
                                : 1f;
                            if (hasCauseway && fordSafety > 0.001f)
                            {
                                float dCw = DistToSegment2D(wx, wz, cwAx, cwAz, cwBx, cwBz);
                                if (dCw < gen.River.CausewayWidthMeters * 1.45f)
                                {
                                    fordSafety = 0f;
                                }
                            }
                            if (gen.Causeways != null && gen.Causeways.Count > 0 && fordSafety > 0.001f)
                            {
                                for (int cIdx = 0; cIdx < gen.Causeways.Count; cIdx++)
                                {
                                    var cw = gen.Causeways[cIdx];
                                    if (cw?.StartXZ == null || cw.StartXZ.Length < 2 || cw.EndXZ == null || cw.EndXZ.Length < 2) continue;
                                    float dCw = DistToSegment2D(wx, wz, cw.StartXZ[0], cw.StartXZ[1], cw.EndXZ[0], cw.EndXZ[1]);
                                    if (dCw < cw.WidthMeters * 0.9f)
                                    {
                                        fordSafety = 0f;
                                        break;
                                    }
                                }
                            }
                            if (fordSafety > 0.001f)
                            {
                                float roadBed = 1f - SmoothStep(1.5f, 4.4f, roadDist);
                                float shoulderBerm = SmoothStep(3.4f, 5.2f, roadDist) * (1f - SmoothStep(5.2f, 8.2f, roadDist));
                                h += (-0.14f * roadBed + 0.055f * shoulderBerm) * fordSafety;
                            }
                        }
                    }

                    float norm = Clamp01((h - minElev) / elevSpan);
                    heightsU16[z * hRes + x] = (ushort)Math.Round(norm * 65535f);
                }
            }

            var terrain = new TerrainHeightGrid(hRes, hRes, heightsU16, bounds, spec.WaterBodies);

            // 2. Build forest-floor humus density mask from ForestGroves (respecting key sites & roads)
            var forestMask = new float[sRes * sRes];
            // 额外构建外扩 4m 的林缘草坪裙边遮罩，在不改变树木落点范围的前提下让绿茵托出灌木外圈
            var turfApronMask = new float[sRes * sRes];
            if (gen.ForestGroves != null && gen.ForestGroves.Count > 0)
            {
                for (int g = 0; g < gen.ForestGroves.Count; g++)
                {
                    var grove = gen.ForestGroves[g];
                    if (grove?.CenterXZ == null || grove.CenterXZ.Length < 2) continue;
                    float gx = grove.CenterXZ[0];
                    float gz = grove.CenterXZ[1];
                    float radM = Math.Max(6f, grove.RadiusMeters);
                    // 将草坪裙边收紧至贴合树丛外缘（1.05 倍林径加 1.4m），避免在林间空隙露出过大平滑圆盘
                    float turfRadM = radM * 1.05f + 1.4f;
                    float uC = (gx + widthM * 0.5f) / widthM;
                    float vC = (gz + heightM * 0.5f) / heightM;
                    // 按外扩后的草坪半径加上边缘破形余量计算像素包围盒
                    float uRad = (turfRadM + 4.5f) / widthM;
                    // 同步外扩纵向包围盒避免不规则草坪边角被裁切
                    float vRad = (turfRadM + 4.5f) / heightM;
                    int x0 = Math.Max(0, (int)Math.Floor((uC - uRad) * (sRes - 1)));
                    int x1 = Math.Min(sRes - 1, (int)Math.Ceiling((uC + uRad) * (sRes - 1)));
                    int y0 = Math.Max(0, (int)Math.Floor((vC - vRad) * (sRes - 1)));
                    int y1 = Math.Min(sRes - 1, (int)Math.Ceiling((vC + vRad) * (sRes - 1)));

                    for (int py = y0; py <= y1; py++)
                    {
                        float pv = (py + 0.5f) / sRes;
                        float pwz = (pv - 0.5f) * heightM;
                        for (int px = x0; px <= x1; px++)
                        {
                            float pu = (px + 0.5f) / sRes;
                            float pwx = (pu - 0.5f) * widthM;
                            float d = Distance2D(pwx, pwz, gx, gz);
                            // Domain-warp grove perimeter with multi-octave noise so woodland floors are organic, never hard circles
                            float warp = (noise.Sample01(pu * 10.5f + 3.7f, pv * 10.5f + 8.3f) - 0.5f) * radM * 0.72f
                                       + (noise.Sample01(pu * 23.0f + 1.1f, pv * 23.0f + 5.9f) - 0.5f) * radM * 0.28f;
                            float effD = d + warp;
                            // 用双频不规则边缘破形扰动打破规整圆形草斑感，同时控制内缩幅度不缩回树冠下
                            float turfWarp = (noise.Sample01(pu * 13.5f + 2.1f, pv * 13.5f + 6.7f) - 0.5f) * radM * 0.34f
                                           + (noise.Sample01(pu * 29.0f + 5.3f, pv * 29.0f + 1.9f) - 0.5f) * 2.4f;
                            // 计算带自然波浪边界的草坪有效距离
                            float effTurfD = d + turfWarp;
                            int idx = py * sRes + px;
                            // 在外扩草坪裙边半径内写入平滑自然的绿地底座权重
                            if (effTurfD < turfRadM)
                            {
                                // 计算林缘草坪由外向内渐变的自然羽化曲线
                                float turfT = Clamp01(1f - effTurfD / turfRadM);
                                // 让最外缘形成柔和渐散而非锐利圆形边界
                                float turfW = SmoothStep(0.0f, 0.36f, turfT);
                                // 保留多个相邻树林叠加时的最大草坪覆盖权重
                                if (turfW > turfApronMask[idx]) turfApronMask[idx] = turfW;
                            }
                            if (effD >= radM) continue;
                            float t = Clamp01(1f - effD / radM);
                            float w = t * t * Math.Min(1f, Math.Max(0.2f, grove.Density));
                            if (w > forestMask[idx]) forestMask[idx] = w;
                        }
                    }
                }
            }

            // Clear forest density near spawn anchors, resource nodes, and convoy roads
            for (int py = 0; py < sRes; py++)
            {
                float pv = (py + 0.5f) / sRes;
                float pwz = (pv - 0.5f) * heightM;
                for (int px = 0; px < sRes; px++)
                {
                    int idx = py * sRes + px;
                    // 若该像素既无林木密度也无草坪裙边则直接跳过检测
                    if (forestMask[idx] <= 0.001f && turfApronMask[idx] <= 0.001f) continue;
                    float pu = (px + 0.5f) / sRes;
                    float pwx = (pu - 0.5f) * widthM;

                    if (!IsClearForForest(pwx, pwz, spec, gen, sampledRoads))
                    {
                        forestMask[idx] = 0f;
                    }
                    // 对草坪裙边仅避让出生点与矿区（道路与步道由着色器 splat.b 精确隔离），防止靠近引道的林缘草坪被整片裁空
                    if (turfApronMask[idx] > 0.001f && IsInsideTurfExclusionZone(pwx, pwz, spec, gen))
                    {
                        // 清除出生点与矿坑范围内的草坪裙边
                        turfApronMask[idx] = 0f;
                    }
                }
            }

            // 3. Synthesize 4-channel biome-agnostic RGBA splat map:
            //    R = Primary ground (grass / snow / gravel base)
            //    G = Shoreline / beach / farmland variation
            //    B = Convoy roads / sand tracks / staging yards
            //    A = Woodland humus / forest earth / dark mud variation
            //    (Steep cliffs automatically receive biome triplanar rock in CncTerrainPbr shader!)
            var splatBytes = new byte[sRes * sRes * 4];
            bool hasIslands = gen.Islands != null && gen.Islands.Count > 0;

            for (int y = 0; y < sRes; y++)
            {
                float v = (y + 0.5f) / sRes;
                float wz = (v - 0.5f) * heightM;
                for (int x = 0; x < sRes; x++)
                {
                    float u = (x + 0.5f) / sRes;
                    float wx = (u - 0.5f) * widthM;

                    float h = terrain.SampleHeight(wx, wz);
                    float slopeDeg = terrain.SampleSlopeDeg(wx, wz);
                    float nMacro = noise.Sample01(u * 4.2f + 2.2f, v * 4.2f + 5.7f);
                    float nMid = noise.Sample01(u * 9.5f + 6.4f, v * 9.5f + 3.1f);
                    float nDetail = noise.Sample01(u * 22.0f + 8.1f, v * 22.0f + 1.9f);

                    // G: wet beach / dry shoreline with multi-frequency wind-blown dune tongues & tufted grass intrusion
                    float wShore;
                    if (bounds.HasWater)
                    {
                        float shoreHeightNoise = (nMacro - 0.5f) * 2.3f + (nMid - 0.5f) * 1.55f + (nDetail - 0.5f) * 0.90f;
                        wShore = 1f - SmoothStep(waterLevel + 0.55f, waterLevel + 3.25f, h + shoreHeightNoise);
                        if (h > waterLevel + 1.45f && (nMid * 0.58f + nDetail * 0.42f) > 0.60f)
                        {
                            wShore *= 0.32f;
                        }
                    }
                    else
                    {
                        wShore = Clamp01((nMacro - 0.42f) * 1.6f) * 0.55f;
                    }

                    // B: clean smooth natural dirt/gravel road + graded ford ramps + engineered stone causeway deck (zero static tire tracks!)
                    float rawRoadDist = DistToPolylines(wx, wz, sampledRoads);
                    float edgeWarp = (nMid - 0.5f) * 2.8f + (nDetail - 0.5f) * 1.6f;
                    float roadSlopeGate = 1f - SmoothStep(16.0f, 23.0f, slopeDeg);
                    float roadWaterGate = bounds.HasWater ? SmoothStep(waterLevel - 0.45f, waterLevel + 0.55f, h) : 1f;
                    float roadCore = 1f - SmoothStep(1.8f, 5.2f, rawRoadDist + edgeWarp * SmoothStep(1.2f, 3.4f, rawRoadDist));
                    float wRoad = roadCore * roadWaterGate * roadSlopeGate * (0.68f + 0.12f * nDetail);

                    bool hasDistinctInnerCore = false;
                    if (hasIslands)
                    {
                        for (int i = 0; i < gen.Islands.Count; i++)
                        {
                            if (gen.Islands[i] != null && gen.Islands[i].InnerGrassRatio < 0.90f)
                            {
                                hasDistinctInnerCore = true;
                                break;
                            }
                        }

                        if (hasDistinctInnerCore)
                        {
                            float dInnerMin = 9999f;
                            for (int i = 0; i < gen.Islands.Count; i++)
                            {
                                var isl = gen.Islands[i];
                                if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2) continue;
                                float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Math.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                                float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Math.Max(8f, isl.HalfSizeXZ[1]) : hx;
                                float bound = Math.Max(hx, hz) * 1.45f + 16f;
                                if (Math.Abs(wx - isl.CenterXZ[0]) > bound || Math.Abs(wz - isl.CenterXZ[1]) > bound) continue;
                                float ratio = Math.Max(0.25f, Math.Min(0.92f, isl.InnerGrassRatio));
                                float cr = Math.Max(1f, isl.CornerRadiusMeters * ratio);
                                float di = SignedDistRotatedRoundedBox(wx, wz, isl.CenterXZ[0], isl.CenterXZ[1], hx * ratio, hz * ratio, isl.RotationDeg, cr);
                                if (di < dInnerMin) dInnerMin = di;
                            }

                            float rimNoise = (nMacro - 0.5f) * 4.5f + (nMid - 0.5f) * 3.6f + (nDetail - 0.5f) * 2.0f;
                            float sandyApron = SmoothStep(-4.2f, 3.6f, dInnerMin + rimNoise);
                            wShore = Lerp(0.02f, Math.Max(wShore, 0.84f), sandyApron);
                        }
                        else
                        {
                            float dIslandEdgeMin = 9999f;
                            for (int i = 0; i < gen.Islands.Count; i++)
                            {
                                var isl = gen.Islands[i];
                                if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2) continue;
                                float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Math.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                                float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Math.Max(8f, isl.HalfSizeXZ[1]) : hx;
                                float bound = Math.Max(hx, hz) * 1.45f + Math.Max(6f, isl.FalloffMeters) + 18f;
                                if (Math.Abs(wx - isl.CenterXZ[0]) > bound || Math.Abs(wz - isl.CenterXZ[1]) > bound) continue;
                                float di = SignedDistRotatedRoundedBox(wx, wz, isl.CenterXZ[0], isl.CenterXZ[1], hx, hz, isl.RotationDeg, Math.Max(1f, isl.CornerRadiusMeters));
                                if (di < dIslandEdgeMin) dIslandEdgeMin = di;
                            }

                            float bluffRim = SmoothStep(-2.8f, 1.5f, dIslandEdgeMin + (nMacro - 0.5f) * 2.6f + (nMid - 0.5f) * 1.6f);
                            float lowShore = bounds.HasWater
                                ? (1f - SmoothStep(waterLevel + 0.2f, waterLevel + 2.2f, h + (nMid - 0.5f) * 0.8f))
                                : 0f;
                            float slopeGravel = SmoothStep(8.0f, 18.0f, slopeDeg) * 0.65f;
                            wShore = Clamp01(Math.Max(lowShore, Math.Max(bluffRim * 0.50f, slopeGravel)));
                        }
                    }

                    float cwDeck = 0f;
                    if (hasIslands && gen.Causeways != null && gen.Causeways.Count > 0)
                    {
                        float cwCoreUnion = 0f;
                        float dInnerBridgeMin = 9999f;
                        float dIslEdgeMin = 9999f;
                        for (int i = 0; i < gen.Islands.Count; i++)
                        {
                            var isl = gen.Islands[i];
                            if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2) continue;
                            float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Math.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                            float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Math.Max(8f, isl.HalfSizeXZ[1]) : hx;
                            float bound = Math.Max(hx, hz) * 1.45f + Math.Max(6f, isl.FalloffMeters) + 18f;
                            if (Math.Abs(wx - isl.CenterXZ[0]) > bound || Math.Abs(wz - isl.CenterXZ[1]) > bound) continue;
                            float crOuter = Math.Max(1f, isl.CornerRadiusMeters);
                            float dEdge = SignedDistRotatedRoundedBox(wx, wz, isl.CenterXZ[0], isl.CenterXZ[1], hx, hz, isl.RotationDeg, crOuter);
                            if (dEdge < dIslEdgeMin) dIslEdgeMin = dEdge;
                            float ratio = Math.Max(0.25f, Math.Min(0.92f, isl.InnerGrassRatio));
                            float cr = Math.Max(1f, isl.CornerRadiusMeters * ratio);
                            float di = SignedDistRotatedRoundedBox(wx, wz, isl.CenterXZ[0], isl.CenterXZ[1], hx * ratio, hz * ratio, isl.RotationDeg, cr);
                            if (di < dInnerBridgeMin) dInnerBridgeMin = di;
                        }
                        for (int cIdx = 0; cIdx < gen.Causeways.Count; cIdx++)
                        {
                            var cw = gen.Causeways[cIdx];
                            if (cw?.StartXZ == null || cw.StartXZ.Length < 2 || cw.EndXZ == null || cw.EndXZ.Length < 2) continue;
                            float halfW = Math.Max(3.5f, cw.WidthMeters * 0.5f);
                            float pad = halfW + 6f;
                            float minX = Math.Min(cw.StartXZ[0], cw.EndXZ[0]) - pad;
                            float maxX = Math.Max(cw.StartXZ[0], cw.EndXZ[0]) + pad;
                            float minZ = Math.Min(cw.StartXZ[1], cw.EndXZ[1]) - pad;
                            float maxZ = Math.Max(cw.StartXZ[1], cw.EndXZ[1]) + pad;
                            if (wx < minX || wx > maxX || wz < minZ || wz > maxZ) continue;
                            float dCw = DistToSegment2D(wx, wz, cw.StartXZ[0], cw.StartXZ[1], cw.EndXZ[0], cw.EndXZ[1]);
                            float cwCore = 1f - SmoothStep(halfW * 0.52f, halfW * 0.92f, dCw + (nDetail - 0.5f) * 0.9f);
                            cwCoreUnion = 1f - (1f - cwCoreUnion) * (1f - cwCore);
                        }
                        if (cwCoreUnion > 0.02f)
                        {
                            if (hasDistinctInnerCore && dInnerBridgeMin > 2.2f)
                            {
                                float bridgeFactor = cwCoreUnion * SmoothStep(2.5f, 9.5f, dInnerBridgeMin);
                                cwDeck = Math.Max(cwDeck, bridgeFactor * 0.65f);
                                wRoad = Math.Max(wRoad, bridgeFactor * 0.62f);
                            }
                            else if (!hasDistinctInnerCore)
                            {
                                float bridgeFactor = cwCoreUnion * SmoothStep(-14.0f, 1.5f, dIslEdgeMin);
                                cwDeck = Math.Max(cwDeck, bridgeFactor * 0.78f);
                                wRoad = Math.Max(wRoad, bridgeFactor * 0.86f);
                            }
                        }
                        // 在每座岛屿护岸内侧铺设 7.5m 宽的滨水硬化混凝土步道环带，打破大片空白裸沙感
                        if (dIslEdgeMin < 0.8f && dIslEdgeMin > -8.8f)
                        {
                            float promenadeMask = SmoothStep(-8.8f, -6.4f, dIslEdgeMin) * (1f - SmoothStep(-0.4f, 0.8f, dIslEdgeMin));
                            wRoad = Math.Max(wRoad, promenadeMask * 0.84f);
                            cwDeck = Math.Max(cwDeck, promenadeMask * 0.62f);
                        }
                    }

                    if (hasCauseway)
                    {
                        float dCw = DistToSegment2D(wx, wz, cwAx, cwAz, cwBx, cwBz) + (nDetail - 0.5f) * 0.8f;
                        cwDeck = 1f - SmoothStep(gen.River.CausewayWidthMeters * 0.46f, gen.River.CausewayWidthMeters * 0.76f, dCw);
                        if (cwDeck > 0.05f)
                        {
                            wRoad = Math.Max(wRoad, cwDeck * 0.97f);
                        }
                    }

                    // 强化林带遮罩并合并外扩 4m 草坪裙边，同时收敛裸沙区背景斑驳以防误出零散草点
                    float fMask = forestMask[y * sRes + x];
                    // 读取当前像素的外扩公园草坪裙边覆盖权重
                    float turfApron = turfApronMask[y * sRes + x];
                    // 合并林芯与外扩草坪裙边权重，确保最外圈灌木外侧显露饱满绿茵
                    float lushGroveWeight = Math.Max(SmoothStep(0.025f, 0.22f, fMask), turfApron) * 0.96f;
                    // 收敛非树林区的低频地表微变化上限，使其严格低于着色器林下草坪触发阈值
                    float meadowMottle = hasIslands
                        ? (hasDistinctInnerCore
                            ? Clamp01((nMacro * 0.65f + nMid * 0.35f - 0.46f) * 1.45f) * 0.14f
                            : Clamp01((nMacro * 0.64f + nMid * 0.36f - 0.46f) * 1.45f) * 0.12f)
                        : Clamp01((nMacro * 0.65f + nMid * 0.35f - 0.52f) * 1.35f) * 0.14f;
                    // 放宽海岛台地水位高度门控，使各高度岛屿树丛外缘草坪均可完整显露
                    float aboveWater = bounds.HasWater ? SmoothStep(waterLevel + 0.8f, waterLevel + 2.4f, h) : 1f;
                    // 合成最终林地通道权重供着色器区分外扩公园草坪与普通沙地
                    float wWoodland = Clamp01(Math.Max(lushGroveWeight * (0.88f + 0.12f * nDetail), meadowMottle)) * aboveWater;

                    if (resourceNodes != null)
                    {
                        for (int rIdx = 0; rIdx < resourceNodes.Count; rIdx++)
                        {
                            var rn = resourceNodes[rIdx].PositionXZ;
                            if (rn == null || rn.Length < 2) continue;
                            // 三频噪声破边：彻底打破矿区底色正圆贴纸边界，使矿砂沿地貌自然犬牙交错渗出
                            float oreEdgeNoise = (nMacro - 0.5f) * 9.5f + (nMid - 0.5f) * 5.8f + (nDetail - 0.5f) * 2.6f;
                            float od = Distance2D(wx, wz, rn[0], rn[1]) + oreEdgeNoise;
                            float maxR = hasIslands ? 23.5f : 13.5f;
                            if (od < maxR)
                            {
                                float orePad = hasIslands
                                    ? (1f - SmoothStep(7.5f, 23.5f, od))
                                    : (1f - SmoothStep(3.8f, 13.5f, od));
                                orePad *= 0.72f + 0.28f * nMid;
                                wWoodland = Math.Max(wWoodland, orePad * 0.72f);
                                wRoad = Math.Max(wRoad, orePad * 0.16f);
                            }
                        }
                    }

                    if (spec.PlacedProps != null)
                    {
                        for (int propIdx = 0; propIdx < spec.PlacedProps.Count; propIdx++)
                        {
                            var prop = spec.PlacedProps[propIdx];
                            if (prop?.Position == null || prop.Position.Length < 3 || string.IsNullOrEmpty(prop.ModelId)) continue;
                            if (prop.ModelId.IndexOf("derrick", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            float dd = Distance2D(wx, wz, prop.Position[0], prop.Position[2]) + (nMid - 0.5f) * 1.4f + (nDetail - 0.5f) * 0.8f;
                            if (dd < 6.2f)
                            {
                                float derrickPad = 1f - SmoothStep(2.6f, 6.2f, dd);
                                wRoad = Math.Max(wRoad, derrickPad * 0.38f);
                            }
                        }
                    }

                    float spawnSuppress = 0f;
                    if (!hasIslands && spawnPoints != null)
                    {
                        for (int sIdx = 0; sIdx < spawnPoints.Count; sIdx++)
                        {
                            var sp = spawnPoints[sIdx].PositionXZ;
                            if (sp == null || sp.Length < 2) continue;
                            float sd = Distance2D(wx, wz, sp[0], sp[1]) + (nMid - 0.5f) * 4.5f + (nDetail - 0.5f) * 2.2f;
                            if (sd < 17.5f)
                            {
                                float pad = 1f - SmoothStep(8.5f, 17.5f, sd);
                                wRoad = Math.Max(wRoad, pad * 0.78f);
                                if (pad > spawnSuppress) spawnSuppress = pad;
                            }
                        }
                    }

                    // 在林缘草坪区充分压低主沙地通道占比，避免四通道归一化把草坪权重稀释掉
                    float nonPrimary = Clamp01(wShore + wRoad + wWoodland * 0.96f);
                    float wPrimary = Clamp01(1f - nonPrimary) * (0.86f + 0.24f * nDetail);
                    wPrimary *= (1f - spawnSuppress * 0.72f);
                    if (cwDeck > 0.05f)
                    {
                        float deckSuppress = 1f - cwDeck * 0.94f;
                        wPrimary *= deckSuppress;
                        wShore *= deckSuppress;
                        wWoodland *= deckSuppress;
                    }

                    float sum = Math.Max(1e-4f, wPrimary + wShore + wRoad + wWoodland);
                    int pIdx = (y * sRes + x) * 4;
                    splatBytes[pIdx + 0] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(wPrimary / sum * 255f)));
                    splatBytes[pIdx + 1] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(wShore / sum * 255f)));
                    splatBytes[pIdx + 2] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(wRoad / sum * 255f)));
                    splatBytes[pIdx + 3] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(wWoodland / sum * 255f)));
                }
            }

            // 4. Bake NavStaticGrid & stamp Road + ForestCover surface tags
            var nav = NavStaticGrid.BakeFromTerrain(terrain);
            byte roadSurfaceId = nav.RegisterSurfaceTag("Road");
            byte forestSurfaceId = nav.RegisterSurfaceTag("ForestCover");

            for (int z = 0; z < nav.Height; z++)
            {
                for (int x = 0; x < nav.Width; x++)
                {
                    var wp = terrain.CellToWorld(x, z);
                    if (DistToPolylines(wp.X, wp.Y, sampledRoads) <= 5.0f)
                    {
                        nav.SetSurfaceId(x, z, roadSurfaceId);
                    }
                    else if (gen.Causeways != null && gen.Causeways.Count > 0 &&
                             (nav.GetFlags(x, z) & NavCellFlags.PassableLand) != 0 &&
                             IsNearArchipelagoCauseway(wp.X, wp.Y, gen.Causeways, 0.42f, 0f))
                    {
                        nav.SetSurfaceId(x, z, roadSurfaceId);
                    }
                    else
                    {
                        float u = Clamp01((wp.X + widthM * 0.5f) / widthM);
                        float v = Clamp01((wp.Y + heightM * 0.5f) / heightM);
                        int sx = Math.Min(sRes - 1, (int)(u * (sRes - 1)));
                        int sy = Math.Min(sRes - 1, (int)(v * (sRes - 1)));
                        if (forestMask[sy * sRes + sx] >= 0.35f)
                        {
                            nav.SetSurfaceId(x, z, forestSurfaceId);
                        }
                    }
                }
            }

            if (spec.Roads != null)
            {
                for (int i = 0; i < spec.Roads.Count; i++)
                {
                    nav.StampRoadCorridor(terrain, spec.Roads[i]);
                }
            }

            var splat = new SynthesizedSplatData(sRes, sRes, splatBytes, forestMask);
            return new SynthesizedMapResult(terrain, nav, splat);
        }

        public readonly struct SolvedIslandSlipway
        {
            public readonly int IslandIndex;
            public readonly Float2 MouthCenterXZ;
            public readonly Float2 OutwardDirXZ;
            public readonly float HalfWidthMeters;
            public readonly float InlandLengthMeters;
            public readonly float SeaLengthMeters;
            public readonly float DeckHeightMeters;

            public SolvedIslandSlipway(
                int islandIndex,
                Float2 mouthCenterXZ,
                Float2 outwardDirXZ,
                float halfWidthMeters,
                float inlandLengthMeters,
                float seaLengthMeters,
                float deckHeightMeters)
            {
                IslandIndex = islandIndex;
                MouthCenterXZ = mouthCenterXZ;
                OutwardDirXZ = outwardDirXZ;
                HalfWidthMeters = halfWidthMeters;
                InlandLengthMeters = inlandLengthMeters;
                SeaLengthMeters = seaLengthMeters;
                DeckHeightMeters = deckHeightMeters;
            }
        }

        /// <summary>
        /// Deterministically places 1 gentle amphibious landing slipway (slope ~9 deg, 13m wide) per archipelago island
        /// on a coast clear of causeway bridges so amphibious units (Empire Nano-Cores, MCV, Tsunami Tank) can drive
        /// cleanly between island land and open sea while masonry seawalls open neatly around the slipway mouth.
        /// </summary>
        public static List<SolvedIslandSlipway> SolveIslandSlipways(MapGeneratorSpec gen)
        {
            var slipways = new List<SolvedIslandSlipway>(16);
            if (gen == null || gen.Islands == null || gen.Islands.Count == 0)
            {
                return slipways;
            }

            const float SlipwayHalfWidth = 7.5f;
            const float InlandLen = 19.0f;
            const float SeaLen = 19.0f;

            for (int i = 0; i < gen.Islands.Count; i++)
            {
                var isl = gen.Islands[i];
                if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2) continue;
                float cx = isl.CenterXZ[0];
                float cz = isl.CenterXZ[1];
                float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Math.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Math.Max(8f, isl.HalfSizeXZ[1]) : hx;
                double rad = isl.RotationDeg * (Math.PI / 180.0);
                float cosA = (float)Math.Cos(rad);
                float sinA = (float)Math.Sin(rad);
                Float2 axisX = new Float2(cosA, sinA);
                Float2 axisZ = new Float2(-sinA, cosA);

                (Float2 Outward, Float2 Tangent, float EdgeDist, float HalfSpan)[] sides =
                {
                    (axisZ, axisX, hz, Math.Max(0f, hx - 12f)),
                    (new Float2(-axisZ.X, -axisZ.Y), new Float2(-axisX.X, -axisX.Y), hz, Math.Max(0f, hx - 12f)),
                    (axisX, new Float2(-axisZ.X, -axisZ.Y), hx, Math.Max(0f, hz - 12f)),
                    (new Float2(-axisX.X, -axisX.Y), axisZ, hx, Math.Max(0f, hz - 12f))
                };

                float toCenterX = -cx;
                float toCenterZ = -cz;
                float toCenterLen = (float)Math.Sqrt(toCenterX * toCenterX + toCenterZ * toCenterZ);
                if (toCenterLen > 1f) { toCenterX /= toCenterLen; toCenterZ /= toCenterLen; }
                else { toCenterX = 0f; toCenterZ = -1f; }

                bool found = false;
                float bestScore = float.NegativeInfinity;
                Float2 bestMouth = default;
                Float2 bestOut = default;

                float[] alongFractions = { 0f, 0.42f, -0.42f, 0.68f, -0.68f };
                for (int s = 0; s < sides.Length; s++)
                {
                    var side = sides[s];
                    if (side.HalfSpan < SlipwayHalfWidth + 2f) continue;

                    for (int f = 0; f < alongFractions.Length; f++)
                    {
                        float along = side.HalfSpan * alongFractions[f];
                        if (Math.Abs(along) + SlipwayHalfWidth + 4f > side.HalfSpan + 8f) continue;

                        float mx = cx + side.Outward.X * side.EdgeDist + side.Tangent.X * along;
                        float mz = cz + side.Outward.Y * side.EdgeDist + side.Tangent.Y * along;

                        bool hitsBridge = false;
                        if (gen.Causeways != null)
                        {
                            for (int c = 0; c < gen.Causeways.Count; c++)
                            {
                                var cw = gen.Causeways[c];
                                if (cw?.StartXZ == null || cw.StartXZ.Length < 2 || cw.EndXZ == null || cw.EndXZ.Length < 2) continue;
                                float dCw = DistToSegment2D(mx, mz, cw.StartXZ[0], cw.StartXZ[1], cw.EndXZ[0], cw.EndXZ[1]);
                                if (dCw < cw.WidthMeters * 0.5f + SlipwayHalfWidth + 7.5f)
                                {
                                    hitsBridge = true;
                                    break;
                                }
                            }
                        }
                        if (hitsBridge) continue;

                        float alignCenter = side.Outward.X * toCenterX + side.Outward.Y * toCenterZ;
                        float centerBonus = f == 0 ? 0.6f : 0f;
                        float score = alignCenter + centerBonus;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestMouth = new Float2(mx, mz);
                            bestOut = side.Outward;
                            found = true;
                        }
                    }
                }

                if (found)
                {
                    slipways.Add(new SolvedIslandSlipway(i, bestMouth, bestOut, SlipwayHalfWidth, InlandLen, SeaLen, isl.HeightMeters));
                }
            }

            return slipways;
        }

        public static bool IsInsideIslandSlipwayOpening(float wx, float wz, List<SolvedIslandSlipway> slipways, float extraMargin = 1.5f)
        {
            if (slipways == null || slipways.Count == 0) return false;
            for (int i = 0; i < slipways.Count; i++)
            {
                var sw = slipways[i];
                float dx = wx - sw.MouthCenterXZ.X;
                float dz = wz - sw.MouthCenterXZ.Y;
                float alongOut = dx * sw.OutwardDirXZ.X + dz * sw.OutwardDirXZ.Y;
                float across = Math.Abs(-dx * sw.OutwardDirXZ.Y + dz * sw.OutwardDirXZ.X);
                if (across <= sw.HalfWidthMeters + extraMargin &&
                    alongOut >= -sw.InlandLengthMeters * 0.6f &&
                    alongOut <= sw.SeaLengthMeters * 0.6f)
                {
                    return true;
                }
            }
            return false;
        }

        private static float EvaluateHeight(
            float wx,
            float wz,
            float ux,
            float vz,
            float sizeM,
            MapGeneratorSpec gen,
            DeterministicPerlin2D noise,
            MapBoundsSpec bounds,
            List<SolvedIslandSlipway> slipways = null)
        {
            float scaleNorm = sizeM / 512f;
            float along = (wx - wz) * 0.70710678f;
            float inland = (wx + wz) * 0.70710678f;

            float nMacro = noise.SampleSigned(ux * 3.1f + 1.7f, vz * 3.1f + 2.9f);
            float nMacro2 = noise.SampleSigned(ux * 2.4f + 7.3f, vz * 2.4f + 1.1f);
            float nMid = noise.SampleSigned(ux * 7.2f + 5.3f, vz * 7.2f + 4.1f);
            float nFine = noise.SampleSigned(ux * 15.0f + 9.2f, vz * 15.0f + 6.4f);
            float ridge = 1f - Math.Abs(noise.SampleSigned(ux * 4.6f + 11.4f, vz * 4.6f + 8.7f) * 2f);
            ridge = Math.Max(0f, ridge);
            ridge *= ridge;

            float h;
            if (gen.Islands != null && gen.Islands.Count > 0)
            {
                float seaFloor = (gen.Coast != null ? gen.Coast.SeaFloorMeters : 0.8f) + nMacro * 0.22f + nMid * 0.10f;
                h = seaFloor;

                float cwUnion = 0f;
                float cwCorridorMax = 0f;
                float cwFlareMax = 0f;
                float targetCwH = 6.1f;
                if (gen.Causeways != null)
                {
                    for (int i = 0; i < gen.Causeways.Count; i++)
                    {
                        var cw = gen.Causeways[i];
                        if (cw?.StartXZ == null || cw.StartXZ.Length < 2 || cw.EndXZ == null || cw.EndXZ.Length < 2) continue;
                        float halfW = Math.Max(3.5f, cw.WidthMeters * 0.5f);
                        float pad = halfW + 12f;
                        float minX = Math.Min(cw.StartXZ[0], cw.EndXZ[0]) - pad;
                        float maxX = Math.Max(cw.StartXZ[0], cw.EndXZ[0]) + pad;
                        float minZ = Math.Min(cw.StartXZ[1], cw.EndXZ[1]) - pad;
                        float maxZ = Math.Max(cw.StartXZ[1], cw.EndXZ[1]) + pad;
                        if (wx < minX || wx > maxX || wz < minZ || wz > maxZ) continue;
                        float dCw = DistToSegment2D(wx, wz, cw.StartXZ[0], cw.StartXZ[1], cw.EndXZ[0], cw.EndXZ[1]);
                        float cwCorridor = 1f - SmoothStep(halfW - 1.2f, halfW + 2.2f, dCw);
                        if (cwCorridor > cwCorridorMax) cwCorridorMax = cwCorridor;
                        float cwFlare = 1f - SmoothStep(halfW * 0.85f, halfW + 8.5f, dCw);
                        if (cwFlare > cwFlareMax) cwFlareMax = cwFlare;

                        // 将桥底承托地形严格收拢在钢混桥面箱梁投影内（保留充足通行净宽，彻底消除桥侧裸露黄沙土坡）
                        float cwMask = 1f - SmoothStep(Math.Max(2.0f, halfW - 2.3f), Math.Max(3.0f, halfW - 0.2f), dCw);
                        // 让伸出地图边界的外围装饰长桥在触及 ±512m 边界前平滑沉入海底，彻底消除边界直角白沙三角
                        float halfMapX = bounds.WidthMeters * 0.5f;
                        float halfMapZ = bounds.HeightMeters * 0.5f;
                        float edgeDist = Math.Max(Math.Abs(wx) - (halfMapX - 18f), Math.Abs(wz) - (halfMapZ - 18f));
                        float borderSink = 1f - SmoothStep(0f, 14f, edgeDist);
                        cwMask *= borderSink;
                        cwUnion = 1f - (1f - cwUnion) * (1f - cwMask);
                        if (cwMask > 0.01f) targetCwH = cw.HeightMeters;
                    }
                }

                for (int i = 0; i < gen.Islands.Count; i++)
                {
                    var isl = gen.Islands[i];
                    if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2) continue;
                    float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Math.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                    float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Math.Max(8f, isl.HalfSizeXZ[1]) : hx;
                    float bound = Math.Max(hx, hz) * 1.45f + Math.Max(6f, isl.FalloffMeters) + 18f;
                    if (Math.Abs(wx - isl.CenterXZ[0]) > bound || Math.Abs(wz - isl.CenterXZ[1]) > bound) continue;
                    float dBox = SignedDistRotatedRoundedBox(wx, wz, isl.CenterXZ[0], isl.CenterXZ[1], hx, hz, isl.RotationDeg, Math.Max(1f, isl.CornerRadiusMeters));

                    // Organic sandstone erosion along non-bridge coasts + wide crease-free flared bridge approaches
                    float edgeZone = SmoothStep(-6.0f, 5.0f, dBox);
                    float rimWarp = ((ridge - 0.38f) * 5.2f + nMacro2 * 3.4f + nMid * 2.5f + nFine * 1.1f) * edgeZone * (1f - cwFlareMax * 0.96f);
                    float topH = isl.HeightMeters + nMacro * 0.24f + nMid * 0.09f;
                    float rampBlend = SmoothStep(-22.0f, -0.5f, dBox) * cwFlareMax;
                    float gradedTopH = Lerp(topH, targetCwH, rampBlend);
                    float rawMask = 1f - SmoothStep(0f, Math.Max(3.6f, isl.FalloffMeters), dBox + rimWarp);
                    // Subtle rocky coastal terrace bench mid-cliff (away from bridge ramps) for layered cliff shadows
                    float terrace = (1f - cwFlareMax) * (float)Math.Sin(rawMask * Math.PI * 2.0) * 0.09f
                                  * SmoothStep(0.15f, 0.45f, rawMask) * (1f - SmoothStep(0.55f, 0.85f, rawMask));
                    float mask = Clamp01(rawMask + terrace);
                    h = Math.Max(h, Lerp(seaFloor, gradedTopH, mask));
                }

                // Carve smooth gentle amphibious slipways (< 12 deg slope) connecting each island deck down into open sea
                if (slipways != null && slipways.Count > 0)
                {
                    float waterLvl = bounds.WaterLevelMeters;
                    for (int sIdx = 0; sIdx < slipways.Count; sIdx++)
                    {
                        var sw = slipways[sIdx];
                        float dx = wx - sw.MouthCenterXZ.X;
                        float dz = wz - sw.MouthCenterXZ.Y;
                        float alongOut = dx * sw.OutwardDirXZ.X + dz * sw.OutwardDirXZ.Y;
                        if (alongOut < -sw.InlandLengthMeters - 4f || alongOut > sw.SeaLengthMeters + 4f) continue;
                        float across = Math.Abs(-dx * sw.OutwardDirXZ.Y + dz * sw.OutwardDirXZ.X);
                        if (across > sw.HalfWidthMeters + 4.5f) continue;

                        float acrossMask = 1f - SmoothStep(sw.HalfWidthMeters - 1.0f, sw.HalfWidthMeters + 3.8f, across);
                        float longitudinalT = Clamp01((alongOut + sw.InlandLengthMeters) / Math.Max(1f, sw.InlandLengthMeters + sw.SeaLengthMeters));
                        // Gentle linear-smooth ramp from island deck height down to deep navigable sea floor
                        float rampTargetH = Lerp(sw.DeckHeightMeters, Math.Min(seaFloor, waterLvl - 1.85f), SmoothStep(0.04f, 0.96f, longitudinalT));
                        float endFade = SmoothStep(-sw.InlandLengthMeters - 3.0f, -sw.InlandLengthMeters + 2.5f, alongOut)
                                      * (1f - SmoothStep(sw.SeaLengthMeters - 2.5f, sw.SeaLengthMeters + 3.0f, alongOut));
                        float blend = Clamp01(acrossMask * endFade);
                        if (blend > 0.001f)
                        {
                            h = Lerp(h, rampTargetH, blend);
                        }
                    }
                }

                if (cwUnion > 0.001f)
                {
                    h = Math.Max(h, Lerp(seaFloor, targetCwH + nFine * 0.03f, cwUnion));
                }
            }
            else if (gen.Coast != null && gen.Coast.Enabled)
            {
                float coastWarp = (float)Math.Sin(along * 0.014f / Math.Max(0.35f, scaleNorm) + 0.45f) * (26f * scaleNorm)
                                  + nMacro * gen.Coast.CoastWarpMeters + nMid * (15f * scaleNorm);
                float effInland = inland + coastWarp;
                float seaToBeach = SmoothStep(gen.Coast.CoastlineOffsetMeters - 33f * scaleNorm, gen.Coast.CoastlineOffsetMeters + 29f * scaleNorm, effInland);
                float coastalBluff = SmoothStep(gen.Coast.CoastlineOffsetMeters + 53f * scaleNorm, gen.Coast.CoastlineOffsetMeters + 71f * scaleNorm, effInland);

                h = gen.Coast.SeaFloorMeters
                    + seaToBeach * gen.Coast.BeachElevationDelta
                    + coastalBluff * (gen.Coast.InlandBluffDelta + nMacro * gen.MacroNoiseAmpMeters + nMid * 1.3f + nFine * 0.35f);

                if (gen.MountainPeakBoostMeters > 0.1f)
                {
                    // Heavily domain-warped organic mountain massif (zero artificial parallel straight levees)
                    float ridge2 = 1f - Math.Abs(noise.SampleSigned(ux * 7.8f + 3.2f, vz * 7.8f + 13.5f) * 2f);
                    ridge2 = Math.Max(0f, ridge2);
                    ridge2 *= ridge2;

                    float mtnWarp = nMacro * (84f * scaleNorm)
                                  + nMacro2 * (58f * scaleNorm)
                                  + nMid * (28f * scaleNorm)
                                  + (float)Math.Sin(along * 0.021f / Math.Max(0.35f, scaleNorm) + 1.1f) * (36f * scaleNorm);
                    float mtnInland = inland + mtnWarp;
                    float mtnMask = SmoothStep(gen.MountainStartInlandMeters + 12f * scaleNorm,
                        gen.MountainStartInlandMeters + 148f * scaleNorm, mtnInland);
                    float peakShape = mtnMask * mtnMask;
                    float relief = 0.24f + ridge * 0.50f + ridge2 * 0.26f;
                    h += mtnMask * (gen.MountainPeakBoostMeters * 0.34f * relief + nMid * 2.4f + nFine * 0.65f)
                         + peakShape * (gen.MountainPeakBoostMeters * 0.66f * relief);
                }
            }
            else if (string.Equals(gen.Archetype, "AridBasin", StringComparison.OrdinalIgnoreCase))
            {
                // Central dried salt basin surrounded by terraced sandstone rims
                float rCenter = (float)Math.Sqrt(wx * wx + wz * wz) + nMacro * 24f + nMid * 8f;
                float basinRim = SmoothStep(sizeM * 0.14f, sizeM * 0.34f, rCenter);
                float outerMesa = SmoothStep(sizeM * 0.36f, sizeM * 0.48f, rCenter);
                h = gen.BaseElevationMeters * 0.55f
                    + basinRim * (gen.BaseElevationMeters * 0.50f + nMacro * gen.MacroNoiseAmpMeters + nMid * 0.8f)
                    + outerMesa * (gen.MountainPeakBoostMeters * 0.55f + ridge * gen.MountainPeakBoostMeters * 0.45f);
            }
            else
            {
                // Rolling symmetric valley / snowfront with gentle outer alpine flanks
                float flankDist = Math.Abs(along) + nMacro * 28f * scaleNorm;
                float flankLift = SmoothStep(sizeM * 0.24f, sizeM * 0.46f, flankDist);
                h = gen.BaseElevationMeters
                    + nMacro * gen.MacroNoiseAmpMeters + nMid * 1.1f + nFine * 0.3f
                    + flankLift * (gen.MountainPeakBoostMeters * 0.50f + ridge * gen.MountainPeakBoostMeters * 0.50f);
            }

            // Domain-warped tactical plateaus (command bases, center valleys, elevated outposts)
            if (gen.Plateaus != null)
            {
                for (int i = 0; i < gen.Plateaus.Count; i++)
                {
                    var p = gen.Plateaus[i];
                    if (p?.CenterXZ == null || p.CenterXZ.Length < 2) continue;
                    float dx = (wx - p.CenterXZ[0]) * (p.ScaleX > 0.05f ? p.ScaleX : 1f);
                    float dz = (wz - p.CenterXZ[1]) * (p.ScaleZ > 0.05f ? p.ScaleZ : 1f);
                    float d = (float)Math.Sqrt(dx * dx + dz * dz) + nMacro * p.WarpMeters + nMacro2 * (p.WarpMeters * 0.6f) + nMid * 13.5f + nFine * 4.2f;
                    float mask = 1f - SmoothStep(p.RadiusMeters, p.RadiusMeters + Math.Max(4f, p.FalloffMeters), d);
                    h = Lerp(h, p.HeightMeters, mask * Clamp01(p.BlendWeight));
                }
            }

            // Winding river carving + tactical causeway bridge + shallow tank ford with graded approach ramps
            if (gen.River != null && gen.River.Enabled)
            {
                var r = gen.River;
                float riverX = r.CenterOffsetX + r.SlopeXPerZ * wz + (float)Math.Sin(wz * r.MeanderFreq + 0.25f) * r.MeanderAmpMeters + nMid * 9f;
                float riverDist = Math.Abs(wx - riverX);
                float narrowT = SmoothStep(sizeM * 0.16f, sizeM * 0.42f, wz);
                float bankOuter = Lerp(r.BankOuterMeters, r.BankOuterMeters * 0.72f, narrowT);
                float bankInner = Lerp(r.BankInnerMeters, r.BankInnerMeters * 0.75f, narrowT);

                float fordMask = 0f;
                if (r.FordCenterXZ != null && r.FordCenterXZ.Length >= 2)
                {
                    float dFord = Distance2D(wx, wz, r.FordCenterXZ[0], r.FordCenterXZ[1]);
                    fordMask = 1f - SmoothStep(r.FordRadiusMeters * 0.65f, r.FordRadiusMeters * 1.35f, dFord);
                }

                // Widen ford banks so vehicles drive smoothly down gentle approach ramps rather than dropping off steep cliffs
                float effBankOuter = Lerp(bankOuter, bankOuter + 24f, fordMask);
                float effBankInner = Lerp(bankInner, bankInner * 0.65f, fordMask);
                float riverCarve = 1f - SmoothStep(effBankInner, effBankOuter, riverDist);

                float causewayMask = 0f;
                if (r.CausewayStartXZ != null && r.CausewayStartXZ.Length >= 2 &&
                    r.CausewayEndXZ != null && r.CausewayEndXZ.Length >= 2)
                {
                    float dCw = DistToSegment2D(wx, wz, r.CausewayStartXZ[0], r.CausewayStartXZ[1], r.CausewayEndXZ[0], r.CausewayEndXZ[1]);
                    causewayMask = 1f - SmoothStep(r.CausewayWidthMeters * 0.56f, r.CausewayWidthMeters * 1.12f, dCw);
                }

                float riverTarget = Lerp(r.RiverBedMeters, r.FordBedMeters, fordMask);
                h = Lerp(h, riverTarget, riverCarve * (1f - causewayMask));
                if (causewayMask > 0.001f)
                {
                    h = Lerp(h, r.CausewayHeightMeters, causewayMask * SmoothStep(0.05f, 0.55f, riverCarve));
                }
            }

            return Math.Max(bounds.MinElevationMeters, Math.Min(bounds.MaxElevationMeters, h));
        }

        private static bool IsClearForForest(float wx, float wz, MapSpec spec, MapGeneratorSpec gen, List<Float2[]> sampledRoads)
        {
            float clearR = Math.Max(14f, gen.ClearSiteRadiusMeters);
            var spawns = spec.GameplayAnchors?.SpawnPoints;
            if (spawns != null)
            {
                for (int i = 0; i < spawns.Count; i++)
                {
                    var p = spawns[i].PositionXZ;
                    if (p != null && p.Length >= 2 && Distance2D(wx, wz, p[0], p[1]) < clearR) return false;
                }
            }

            var ores = spec.GameplayAnchors?.ResourceNodes;
            if (ores != null)
            {
                for (int i = 0; i < ores.Count; i++)
                {
                    var p = ores[i].PositionXZ;
                    if (p != null && p.Length >= 2 && Distance2D(wx, wz, p[0], p[1]) < 18f) return false;
                }
            }

            if (gen.River != null && gen.River.Enabled)
            {
                if (gen.River.CausewayStartXZ != null && gen.River.CausewayStartXZ.Length >= 2 &&
                    gen.River.CausewayEndXZ != null && gen.River.CausewayEndXZ.Length >= 2 &&
                    DistToSegment2D(wx, wz, gen.River.CausewayStartXZ[0], gen.River.CausewayStartXZ[1],
                        gen.River.CausewayEndXZ[0], gen.River.CausewayEndXZ[1]) < 18f)
                {
                    return false;
                }
                if (gen.River.FordCenterXZ != null && gen.River.FordCenterXZ.Length >= 2 &&
                    Distance2D(wx, wz, gen.River.FordCenterXZ[0], gen.River.FordCenterXZ[1]) < 20f)
                {
                    return false;
                }
            }

            if (gen.Causeways != null && gen.Causeways.Count > 0 && IsNearArchipelagoCauseway(wx, wz, gen.Causeways, 0.65f, 4.5f))
            {
                return false;
            }

            if (DistToPolylines(wx, wz, sampledRoads) < 11f) return false;
            return true;
        }

        // 判断指定坐标是否落入出生点或矿坑核心禁草区，允许林缘草坪靠近引道边缘（由 splat.b 精确隔离路面）
        private static bool IsInsideTurfExclusionZone(float wx, float wz, MapSpec spec, MapGeneratorSpec gen)
        {
            // 按出生点安全半径的一定比例保留开阔建造厂落脚沙地
            float spawnClearR = Math.Max(12f, gen.ClearSiteRadiusMeters * 0.72f);
            // 读取地图出生点集合用于校验禁草半径
            var spawns = spec.GameplayAnchors?.SpawnPoints;
            if (spawns != null)
            {
                // 逐一检测是否侵入任一出生点核心建造区
                for (int i = 0; i < spawns.Count; i++)
                {
                    // 读取当前出生点平面坐标
                    var p = spawns[i].PositionXZ;
                    // 落入出生点核心半径内时返回禁草标记
                    if (p != null && p.Length >= 2 && Distance2D(wx, wz, p[0], p[1]) < spawnClearR)
                    {
                        return true;
                    }
                }
            }

            // 读取地图矿脉锚点集合确保金矿床不被绿草覆盖
            var ores = spec.GameplayAnchors?.ResourceNodes;
            if (ores != null)
            {
                // 逐一检测是否落入矿坑底床核心范围
                for (int i = 0; i < ores.Count; i++)
                {
                    // 读取当前矿点平面坐标
                    var p = ores[i].PositionXZ;
                    // 距矿心不足 16.5m 时禁止绘制草坪
                    if (p != null && p.Length >= 2 && Distance2D(wx, wz, p[0], p[1]) < 16.5f)
                    {
                        return true;
                    }
                }
            }

            // 未落入出生点与矿区禁草范围则允许绘制林缘草坪
            return false;
        }

        private static bool IsNearArchipelagoCauseway(
            float wx,
            float wz,
            List<MapGeneratorCausewaySpec> causeways,
            float widthFactor,
            float extraMeters)
        {
            for (int i = 0; i < causeways.Count; i++)
            {
                var cw = causeways[i];
                if (cw?.StartXZ == null || cw.StartXZ.Length < 2 || cw.EndXZ == null || cw.EndXZ.Length < 2) continue;
                float d = DistToSegment2D(wx, wz, cw.StartXZ[0], cw.StartXZ[1], cw.EndXZ[0], cw.EndXZ[1]);
                if (d <= cw.WidthMeters * widthFactor + extraMeters) return true;
            }
            return false;
        }

        private static float SignedDistRotatedRoundedBox(
            float px,
            float pz,
            float cx,
            float cz,
            float hx,
            float hz,
            float rotDeg,
            float cornerR)
        {
            double rad = -rotDeg * (Math.PI / 180.0);
            float c = (float)Math.Cos(rad);
            float s = (float)Math.Sin(rad);
            float dx = px - cx;
            float dz = pz - cz;
            float rx = dx * c - dz * s;
            float rz = dx * s + dz * c;
            float qx = Math.Abs(rx) - Math.Max(1f, hx - cornerR);
            float qz = Math.Abs(rz) - Math.Max(1f, hz - cornerR);
            float ox = Math.Max(qx, 0f);
            float oz = Math.Max(qz, 0f);
            float outside = (float)Math.Sqrt(ox * ox + oz * oz);
            float inside = Math.Min(Math.Max(qx, qz), 0f);
            return outside + inside - cornerR;
        }

        private static List<Float2[]> BuildRoadPolylines(MapGeneratorSpec gen, List<MapRoadSpec> explicitRoads)
        {
            var chains = new List<Float2[]>();
            if (gen.ConvoyRoadSplines != null)
            {
                for (int i = 0; i < gen.ConvoyRoadSplines.Count; i++)
                {
                    var ctrl = gen.ConvoyRoadSplines[i];
                    if (ctrl == null || ctrl.Count < 2) continue;
                    var pts = new Float2[ctrl.Count];
                    for (int k = 0; k < ctrl.Count; k++)
                    {
                        pts[k] = new Float2(ctrl[k][0], ctrl[k][1]);
                    }
                    chains.Add(SampleCatmullRom(pts, segsPerSpan: 6));
                }
            }
            if (explicitRoads != null)
            {
                for (int i = 0; i < explicitRoads.Count; i++)
                {
                    var r = explicitRoads[i];
                    if (r?.PointsXZ == null || r.PointsXZ.Count < 2) continue;
                    var pts = new Float2[r.PointsXZ.Count];
                    for (int k = 0; k < r.PointsXZ.Count; k++)
                    {
                        pts[k] = new Float2(r.PointsXZ[k][0], r.PointsXZ[k][1]);
                    }
                    chains.Add(pts);
                }
            }
            return chains;
        }

        private static Float2[] SampleCatmullRom(Float2[] ctrl, int segsPerSpan)
        {
            if (ctrl.Length < 2) return ctrl;
            var pts = new List<Float2>((ctrl.Length - 1) * segsPerSpan + 1);
            for (int i = 0; i < ctrl.Length - 1; i++)
            {
                Float2 p0 = ctrl[Math.Max(0, i - 1)];
                Float2 p1 = ctrl[i];
                Float2 p2 = ctrl[i + 1];
                Float2 p3 = ctrl[Math.Min(ctrl.Length - 1, i + 2)];
                int steps = i == ctrl.Length - 2 ? segsPerSpan : segsPerSpan - 1;
                for (int s = 0; s <= steps; s++)
                {
                    float t = (float)s / segsPerSpan;
                    float t2 = t * t;
                    float t3 = t2 * t;
                    float x = 0.5f * ((2f * p1.X) + (-p0.X + p2.X) * t + (2f * p0.X - 5f * p1.X + 4f * p2.X - p3.X) * t2 + (-p0.X + 3f * p1.X - 3f * p2.X + p3.X) * t3);
                    float y = 0.5f * ((2f * p1.Y) + (-p0.Y + p2.Y) * t + (2f * p0.Y - 5f * p1.Y + 4f * p2.Y - p3.Y) * t2 + (-p0.Y + 3f * p1.Y - 3f * p2.Y + p3.Y) * t3);
                    pts.Add(new Float2(x, y));
                }
            }
            return pts.ToArray();
        }

        private static float DistToPolylines(float wx, float wz, List<Float2[]> chains)
        {
            float best = 9999f;
            for (int c = 0; c < chains.Count; c++)
            {
                var pts = chains[c];
                for (int i = 0; i < pts.Length - 1; i++)
                {
                    float d = DistToSegment2D(wx, wz, pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y);
                    if (d < best) best = d;
                }
            }
            return best;
        }

        private static float DistToSegment2D(float px, float pz, float ax, float az, float bx, float bz)
        {
            float abx = bx - ax;
            float abz = bz - az;
            float lenSq = abx * abx + abz * abz;
            if (lenSq < 1e-5f) return Distance2D(px, pz, ax, az);
            float t = Clamp01(((px - ax) * abx + (pz - az) * abz) / lenSq);
            return Distance2D(px, pz, ax + abx * t, az + abz * t);
        }

        private static float Distance2D(float x0, float z0, float x1, float z1)
        {
            float dx = x1 - x0;
            float dz = z1 - z0;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        private static float SmoothStep(float e0, float e1, float x)
        {
            float t = Clamp01((x - e0) / Math.Max(1e-4f, e1 - e0));
            return t * t * (3f - 2f * t);
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

        private sealed class DeterministicPerlin2D
        {
            private readonly int[] _perm = new int[512];

            public DeterministicPerlin2D(int seed)
            {
                var p = new int[256];
                for (int i = 0; i < 256; i++) p[i] = i;
                var rng = new Random(seed);
                for (int i = 255; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    (p[i], p[j]) = (p[j], p[i]);
                }
                for (int i = 0; i < 512; i++) _perm[i] = p[i & 255];
            }

            public float SampleSigned(float x, float y)
            {
                int xi = (int)Math.Floor(x) & 255;
                int yi = (int)Math.Floor(y) & 255;
                float xf = x - (float)Math.Floor(x);
                float yf = y - (float)Math.Floor(y);
                float u = Fade(xf);
                float v = Fade(yf);

                int aa = _perm[_perm[xi] + yi];
                int ab = _perm[_perm[xi] + yi + 1];
                int ba = _perm[_perm[xi + 1] + yi];
                int bb = _perm[_perm[xi + 1] + yi + 1];

                float x1 = Lerp(Grad(aa, xf, yf), Grad(ba, xf - 1f, yf), u);
                float x2 = Lerp(Grad(ab, xf, yf - 1f), Grad(bb, xf - 1f, yf - 1f), u);
                return Lerp(x1, x2, v) * 0.5f; // roughly [-0.5, +0.5]
            }

            public float Sample01(float x, float y) => Clamp01(SampleSigned(x, y) + 0.5f);

            private static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

            private static float Grad(int hash, float x, float y)
            {
                switch (hash & 7)
                {
                    case 0: return x + y;
                    case 1: return -x + y;
                    case 2: return x - y;
                    case 3: return -x - y;
                    case 4: return x;
                    case 5: return -x;
                    case 6: return y;
                    default: return -y;
                }
            }
        }
    }
}
