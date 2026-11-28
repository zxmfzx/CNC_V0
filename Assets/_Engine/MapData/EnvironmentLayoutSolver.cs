using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.MapData
{
    public enum EnvPropLayerTier
    {
        VisualClutter = 0,
        VisualTopple = 1,
        SoftBlocker = 2,
        HardBlocker = 3
    }

    public readonly struct SolvedBridgeSegmentLayout
    {
        public readonly int BridgeId;
        public readonly int CausewayIndex;
        public readonly int SpanIndex;
        public readonly int SegmentIndex;
        public readonly Float3 Center;
        public readonly Float2 DirectionXZ;
        public readonly float HalfLengthMeters;
        public readonly float HalfWidthMeters;
        public readonly float WidthScale;
        public readonly float LengthScale;

        public SolvedBridgeSegmentLayout(
            int bridgeId,
            int causewayIndex,
            int spanIndex,
            int segmentIndex,
            Float3 center,
            Float2 directionXZ,
            float halfLengthMeters,
            float halfWidthMeters,
            float widthScale,
            float lengthScale)
        {
            BridgeId = bridgeId;
            CausewayIndex = causewayIndex;
            SpanIndex = spanIndex;
            SegmentIndex = segmentIndex;
            Center = center;
            DirectionXZ = directionXZ;
            HalfLengthMeters = halfLengthMeters;
            HalfWidthMeters = halfWidthMeters;
            WidthScale = widthScale;
            LengthScale = lengthScale;
        }
    }

    public readonly struct SolvedBridgeJunctionLayout
    {
        public readonly int CausewayA;
        public readonly int CausewayB;
        public readonly bool IsCross;
        public readonly Float3 Center;
        public readonly Float2 ForwardXZ;
        public readonly float ScaleX;
        public readonly float ScaleZ;

        public SolvedBridgeJunctionLayout(
            int causewayA,
            int causewayB,
            bool isCross,
            Float3 center,
            Float2 forwardXZ,
            float scaleX,
            float scaleZ)
        {
            CausewayA = causewayA;
            CausewayB = causewayB;
            IsCross = isCross;
            Center = center;
            ForwardXZ = forwardXZ;
            ScaleX = scaleX;
            ScaleZ = scaleZ;
        }
    }

    public readonly struct SolvedScatterPlacement
    {
        public readonly int ObstacleId; // >= 0 for Tier-2 blocking obstacles, -1 for Tier-3 pure visual clutter
        public readonly int PoolIndex;
        public readonly string PoolId;
        public readonly int VariantIndex;
        public readonly EnvPropLayerTier Tier;
        public readonly Float3 Position;
        public readonly Float3 SurfaceNormal;
        public readonly float YawDeg;
        public readonly float Scale;
        public readonly float AlignToSlope;
        public readonly float MaxHp;
        public readonly int CrushableLevel;
        public readonly float FootprintRadiusMeters;
        public readonly string StumpModelId;

        public SolvedScatterPlacement(
            int obstacleId,
            int poolIndex,
            string poolId,
            int variantIndex,
            EnvPropLayerTier tier,
            Float3 position,
            Float3 surfaceNormal,
            float yawDeg,
            float scale,
            float alignToSlope,
            float maxHp,
            int crushableLevel,
            float footprintRadiusMeters,
            string stumpModelId)
        {
            ObstacleId = obstacleId;
            PoolIndex = poolIndex;
            PoolId = poolId ?? string.Empty;
            VariantIndex = variantIndex;
            Tier = tier;
            Position = position;
            SurfaceNormal = surfaceNormal;
            YawDeg = yawDeg;
            Scale = scale;
            AlignToSlope = alignToSlope;
            MaxHp = maxHp;
            CrushableLevel = crushableLevel;
            FootprintRadiusMeters = footprintRadiusMeters;
            StumpModelId = stumpModelId ?? string.Empty;
        }
    }

    /// <summary>
    /// Pure C# deterministic layout solver shared 1-to-1 by SimulationWorld and MapViewAssembler/ScatterPoolInstancer.
    /// Guarantees that destructible bridges and Tier-2 blocking trees/boulders match millimeter-for-millimeter
    /// between deterministic 20Hz simulation and GPU-instanced rendering without any UnityEngine coupling.
    /// </summary>
    public static class EnvironmentLayoutSolver
    {
        public const float StandardBridgeSpanMeters = 16.0f;
        public const float BaseBridgeWidthMeters = 20.0f;

        public static EnvPropLayerTier ResolvePoolTier(BiomeScatterPoolSpec pool)
        {
            if (pool == null) return EnvPropLayerTier.VisualClutter;
            if (!string.IsNullOrWhiteSpace(pool.LayerTier))
            {
                if (string.Equals(pool.LayerTier, "HardBlocker", StringComparison.OrdinalIgnoreCase))
                    return EnvPropLayerTier.HardBlocker;
                if (string.Equals(pool.LayerTier, "SoftBlocker", StringComparison.OrdinalIgnoreCase))
                    return EnvPropLayerTier.SoftBlocker;
                if (string.Equals(pool.LayerTier, "VisualTopple", StringComparison.OrdinalIgnoreCase))
                    return EnvPropLayerTier.VisualTopple;
                if (string.Equals(pool.LayerTier, "VisualClutter", StringComparison.OrdinalIgnoreCase))
                    return EnvPropLayerTier.VisualClutter;
            }

            if (IsRockPool(pool)) return EnvPropLayerTier.HardBlocker;
            if (IsBushPool(pool)) return EnvPropLayerTier.VisualTopple;
            if (IsGroundDetailPool(pool)) return EnvPropLayerTier.VisualClutter;
            if (IsVegetationPool(pool)) return EnvPropLayerTier.SoftBlocker;
            return EnvPropLayerTier.VisualClutter;
        }

        public static void ResolveObstacleStats(
            BiomeScatterPoolSpec pool,
            EnvPropLayerTier tier,
            float scale,
            out float maxHp,
            out int crushableLevel,
            out float footprintRadius,
            out string stumpModelId)
        {
            float s = Math.Max(0.5f, scale);
            if (tier == EnvPropLayerTier.HardBlocker)
            {
                maxHp = pool.MaxHp > 1f ? pool.MaxHp : 450f;
                crushableLevel = pool.CrushableLevel > 0 ? pool.CrushableLevel : 99;
                footprintRadius = (pool.FootprintRadiusMeters > 0.1f ? pool.FootprintRadiusMeters : 1.60f) * Math.Min(1.45f, Math.Max(0.75f, s * 0.85f));
                stumpModelId = pool.StumpModelId ?? string.Empty;
            }
            else if (tier == EnvPropLayerTier.SoftBlocker)
            {
                maxHp = pool.MaxHp > 1f ? pool.MaxHp : 160f;
                crushableLevel = pool.CrushableLevel > 0 ? pool.CrushableLevel : 2;
                footprintRadius = (pool.FootprintRadiusMeters > 0.1f ? pool.FootprintRadiusMeters : 1.35f) * Math.Min(1.30f, Math.Max(0.80f, s));
                stumpModelId = !string.IsNullOrWhiteSpace(pool.StumpModelId) ? pool.StumpModelId : "model_nature_prop_tree_stump";
            }
            else
            {
                maxHp = 0f;
                crushableLevel = 0;
                footprintRadius = 0f;
                stumpModelId = string.Empty;
            }
        }

        public static void SolveBridgeLayout(
            MapSpec spec,
            out List<SolvedBridgeSegmentLayout> segments,
            out List<SolvedBridgeJunctionLayout> junctions)
        {
            segments = new List<SolvedBridgeSegmentLayout>(64);
            junctions = new List<SolvedBridgeJunctionLayout>(16);

            var gen = spec?.Generator;
            if (gen == null || !gen.Enabled || gen.Causeways == null || gen.Causeways.Count == 0)
            {
                return;
            }

            var bounds = spec.Bounds ?? new MapBoundsSpec();
            float halfMapW = bounds.WidthMeters * 0.5f;
            float halfMapH = bounds.HeightMeters * 0.5f;
            bool hasIslands = gen.Islands != null && gen.Islands.Count > 0;

            var causewayCutouts = new List<(float StartS, float EndS)>[gen.Causeways.Count];
            for (int c = 0; c < gen.Causeways.Count; c++)
            {
                causewayCutouts[c] = new List<(float StartS, float EndS)>(4);
            }

            var placedJunctionCenters = new List<Float2>(16);
            for (int a = 0; a < gen.Causeways.Count; a++)
            {
                var cwA = gen.Causeways[a];
                if (cwA?.StartXZ == null || cwA.StartXZ.Length < 2 || cwA.EndXZ == null || cwA.EndXZ.Length < 2) continue;
                Float2 a0 = new Float2(cwA.StartXZ[0], cwA.StartXZ[1]);
                Float2 a1 = new Float2(cwA.EndXZ[0], cwA.EndXZ[1]);
                float dAx = a1.X - a0.X;
                float dAz = a1.Y - a0.Y;
                float lenA = (float)Math.Sqrt(dAx * dAx + dAz * dAz);
                if (lenA < 6f) continue;
                Float2 dirA = new Float2(dAx / lenA, dAz / lenA);

                for (int b = a + 1; b < gen.Causeways.Count; b++)
                {
                    var cwB = gen.Causeways[b];
                    if (cwB?.StartXZ == null || cwB.StartXZ.Length < 2 || cwB.EndXZ == null || cwB.EndXZ.Length < 2) continue;
                    Float2 b0 = new Float2(cwB.StartXZ[0], cwB.StartXZ[1]);
                    Float2 b1 = new Float2(cwB.EndXZ[0], cwB.EndXZ[1]);
                    float dBx = b1.X - b0.X;
                    float dBz = b1.Y - b0.Y;
                    float lenB = (float)Math.Sqrt(dBx * dBx + dBz * dBz);
                    if (lenB < 6f) continue;
                    Float2 dirB = new Float2(dBx / lenB, dBz / lenB);

                    float cross2D = dirA.X * dirB.Y - dirA.Y * dirB.X;
                    if (Math.Abs(cross2D) < 0.55f) continue;

                    float diffX = b0.X - a0.X;
                    float diffZ = b0.Y - a0.Y;
                    float sA = (diffX * dirB.Y - diffZ * dirB.X) / cross2D;
                    float sB = (diffX * dirA.Y - diffZ * dirA.X) / cross2D;
                    if (sA < -1.5f || sA > lenA + 1.5f || sB < -1.5f || sB > lenB + 1.5f) continue;

                    float clampedSA = Math.Max(0f, Math.Min(lenA, sA));
                    Float2 hit = new Float2(a0.X + dirA.X * clampedSA, a0.Y + dirA.Y * clampedSA);
                    if (hasIslands && IsDeepInsideAnyIsland(hit.X, hit.Y, gen.Islands, marginMeters: 2.0f)) continue;
                    if (Math.Abs(hit.X) > halfMapW + 120f || Math.Abs(hit.Y) > halfMapH + 120f) continue;

                    bool aInterior = sA > 4.0f && sA < lenA - 4.0f;
                    bool bInterior = sB > 4.0f && sB < lenB - 4.0f;
                    if (!aInterior && !bInterior) continue;

                    float halfCutOnA = Math.Max(4.5f, cwB.WidthMeters * 0.5f);
                    float halfCutOnB = Math.Max(4.5f, cwA.WidthMeters * 0.5f);
                    causewayCutouts[a].Add((sA - halfCutOnA, sA + halfCutOnA));
                    causewayCutouts[b].Add((sB - halfCutOnB, sB + halfCutOnB));

                    bool duplicate = false;
                    for (int pIdx = 0; pIdx < placedJunctionCenters.Count; pIdx++)
                    {
                        float ddx = placedJunctionCenters[pIdx].X - hit.X;
                        float ddz = placedJunctionCenters[pIdx].Y - hit.Y;
                        if (ddx * ddx + ddz * ddz < 25f)
                        {
                            duplicate = true;
                            break;
                        }
                    }
                    if (duplicate) continue;
                    placedJunctionCenters.Add(hit);

                    bool isCross = aInterior && bInterior;
                    Float2 fwd;
                    float scaleX;
                    float scaleZ;
                    if (isCross)
                    {
                        fwd = dirA;
                        scaleX = ClampF(cwA.WidthMeters / BaseBridgeWidthMeters, 0.45f, 1.8f);
                        scaleZ = ClampF(cwB.WidthMeters / BaseBridgeWidthMeters, 0.45f, 1.8f);
                    }
                    else if (aInterior)
                    {
                        fwd = sB <= lenB * 0.5f ? dirB : new Float2(-dirB.X, -dirB.Y);
                        scaleX = ClampF(cwB.WidthMeters / BaseBridgeWidthMeters, 0.45f, 1.8f);
                        scaleZ = ClampF(cwA.WidthMeters / BaseBridgeWidthMeters, 0.45f, 1.8f);
                    }
                    else
                    {
                        fwd = sA <= lenA * 0.5f ? dirA : new Float2(-dirA.X, -dirA.Y);
                        scaleX = ClampF(cwA.WidthMeters / BaseBridgeWidthMeters, 0.45f, 1.8f);
                        scaleZ = ClampF(cwB.WidthMeters / BaseBridgeWidthMeters, 0.45f, 1.8f);
                    }

                    float deckY = Math.Max(cwA.HeightMeters, cwB.HeightMeters) + 0.085f;
                    junctions.Add(new SolvedBridgeJunctionLayout(
                        a, b, isCross, new Float3(hit.X, deckY, hit.Y), fwd, scaleX, scaleZ));
                }
            }

            int nextBridgeId = 1;
            for (int c = 0; c < gen.Causeways.Count; c++)
            {
                var cw = gen.Causeways[c];
                if (cw?.StartXZ == null || cw.StartXZ.Length < 2 || cw.EndXZ == null || cw.EndXZ.Length < 2) continue;
                Float2 pStart = new Float2(cw.StartXZ[0], cw.StartXZ[1]);
                Float2 pEnd = new Float2(cw.EndXZ[0], cw.EndXZ[1]);
                float dx = pEnd.X - pStart.X;
                float dz = pEnd.Y - pStart.Y;
                float totalLen = (float)Math.Sqrt(dx * dx + dz * dz);
                if (totalLen < 6f) continue;

                Float2 dir = new Float2(dx / totalLen, dz / totalLen);
                float widthScale = ClampF(cw.WidthMeters / BaseBridgeWidthMeters, 0.45f, 1.8f);
                var activeSpans = SubtractIntervals(0f, totalLen, causewayCutouts[c]);

                for (int spIdx = 0; spIdx < activeSpans.Count; spIdx++)
                {
                    float spanStart = activeSpans[spIdx].StartS;
                    float spanEnd = activeSpans[spIdx].EndS;
                    float spanLen = spanEnd - spanStart;
                    if (spanLen < 2.0f) continue;

                    int segCount = Math.Max(1, (int)Math.Round(spanLen / StandardBridgeSpanMeters, MidpointRounding.AwayFromZero));
                    float step = spanLen / segCount;
                    float lenScale = step / StandardBridgeSpanMeters;

                    for (int k = 0; k < segCount; k++)
                    {
                        float sMid = spanStart + (k + 0.5f) * step;
                        float mx = pStart.X + dir.X * sMid;
                        float mz = pStart.Y + dir.Y * sMid;
                        if (Math.Abs(mx) > halfMapW + 130f || Math.Abs(mz) > halfMapH + 130f) continue;
                        if (hasIslands && IsDeepInsideAnyIsland(mx, mz, gen.Islands, marginMeters: -6.5f)) continue;

                        segments.Add(new SolvedBridgeSegmentLayout(
                            nextBridgeId++,
                            c,
                            spIdx,
                            k,
                            new Float3(mx, cw.HeightMeters + 0.08f, mz),
                            dir,
                            step * 0.5f,
                            Math.Max(3.5f, cw.WidthMeters * 0.5f),
                            widthScale,
                            lenScale));
                    }
                }
            }
        }

        public static List<SolvedScatterPlacement> SolveBiomeScatter(BiomeSpec biome, LoadedMapPackage map)
        {
            var results = new List<SolvedScatterPlacement>(512);
            if (biome?.ScatterPools == null || biome.ScatterPools.Count == 0 || map == null)
            {
                return results;
            }

            var playable = map.Terrain.PlayableBounds;
            var mapBounds = map.Spec.Bounds;
            float halfMapW = mapBounds != null ? mapBounds.WidthMeters * 0.5f : playable.Width * 0.5f;
            float halfMapH = mapBounds != null ? mapBounds.HeightMeters * 0.5f : playable.Height * 0.5f;
            float scatterMinX = -halfMapW + 3f;
            float scatterMaxX = halfMapW - 3f;
            float scatterMinZ = -halfMapH + 3f;
            float scatterMaxZ = halfMapH - 3f;
            float areaSqm = Math.Max(1f, playable.Width * playable.Height);
            var groves = map.Spec.Generator?.ForestGroves;
            bool hasGroves = groves != null && groves.Count > 0;
            int nextObstacleId = 1;

            for (int p = 0; p < biome.ScatterPools.Count; p++)
            {
                var pool = biome.ScatterPools[p];
                if (pool == null || pool.DensityPer100Sqm <= 0.001f || pool.ModelIds == null || pool.ModelIds.Count == 0)
                {
                    continue;
                }

                int variantCount = pool.ModelIds.Count;
                EnvPropLayerTier tier = ResolvePoolTier(pool);
                bool isBlockingTier = tier == EnvPropLayerTier.HardBlocker || tier == EnvPropLayerTier.SoftBlocker;

                int targetCount = Math.Max(0, Math.Min(2048, (int)Math.Round((areaSqm / 100f) * pool.DensityPer100Sqm)));
                int seed = StableHash(pool.Id) ^ StableHash(map.Spec.Id);
                var rng = new Random(seed);

                float minS = pool.ScaleRange != null && pool.ScaleRange.Length >= 2 ? pool.ScaleRange[0] : 0.85f;
                float maxS = pool.ScaleRange != null && pool.ScaleRange.Length >= 2 ? pool.ScaleRange[1] : 1.35f;

                bool isForestBiased = hasGroves && IsVegetationPool(pool);
                bool isBushSkirt = IsBushPool(pool);
                bool isGroundDetail = IsGroundDetailPool(pool);
                bool enforceTreeSpacing = isForestBiased && !isBushSkirt && !isGroundDetail;
                List<Float2> placedTreeCoords = enforceTreeSpacing ? new List<Float2>(targetCount) : null;
                const float minTreeSpacingSq = 5.2f * 5.2f;
                int placed = 0;

                if (isForestBiased)
                {
                    int groveBudget = isGroundDetail ? (int)Math.Round(targetCount * 0.58f) : targetCount;
                    int perGrove = Math.Max(4, groveBudget / Math.Max(1, groves.Count));
                    for (int g = 0; g < groves.Count && placed < groveBudget; g++)
                    {
                        var grove = groves[g];
                        if (grove?.CenterXZ == null || grove.CenterXZ.Length < 2) continue;
                        int groveQuota = Math.Max(3, (int)Math.Round(perGrove * ClampF(grove.Density / 0.58f, 0.72f, 1.32f)));
                        int grovePlaced = 0;
                        float spread = Math.Max(8f, grove.RadiusMeters);

                        for (int attempt = 0; attempt < groveQuota * 10 && grovePlaced < groveQuota && placed < groveBudget; attempt++)
                        {
                            double ang = rng.NextDouble() * Math.PI * 2.0;
                            float rad;
                            if (isBushSkirt)
                            {
                                rad = rng.NextDouble() < 0.65
                                    ? LerpF(0.60f, 1.18f, (float)rng.NextDouble()) * spread
                                    : (float)Math.Sqrt(rng.NextDouble()) * 0.72f * spread;
                            }
                            else if (isGroundDetail)
                            {
                                rad = LerpF(0.50f, 1.28f, (float)rng.NextDouble()) * spread;
                            }
                            else
                            {
                                rad = (float)Math.Sqrt(rng.NextDouble()) * spread;
                            }
                            float wx = ClampF(grove.CenterXZ[0] + (float)Math.Cos(ang) * rad, scatterMinX, scatterMaxX);
                            float wz = ClampF(grove.CenterXZ[1] + (float)Math.Sin(ang) * rad, scatterMinZ, scatterMaxZ);

                            if (!TryValidatePlacement(wx, wz, pool, map, out float h, out Float3 normal)) continue;
                            if (placedTreeCoords != null)
                            {
                                bool tooClose = false;
                                for (int tIdx = 0; tIdx < placedTreeCoords.Count; tIdx++)
                                {
                                    float ddx = wx - placedTreeCoords[tIdx].X;
                                    float ddz = wz - placedTreeCoords[tIdx].Y;
                                    if (ddx * ddx + ddz * ddz < minTreeSpacingSq)
                                    {
                                        tooClose = true;
                                        break;
                                    }
                                }
                                if (tooClose) continue;
                                placedTreeCoords.Add(new Float2(wx, wz));
                            }

                            int vIdx = rng.Next(0, variantCount);
                            float scale = LerpF(minS, maxS, (float)rng.NextDouble());
                            float yaw = (float)rng.NextDouble() * 360f;
                            ResolveObstacleStats(pool, tier, scale, out float maxHp, out int crushLvl, out float fpRadius, out string stumpId);
                            int obsId = isBlockingTier ? nextObstacleId++ : -1;

                            results.Add(new SolvedScatterPlacement(
                                obsId, p, pool.Id, vIdx, tier,
                                new Float3(wx, h, wz), normal, yaw, scale, pool.AlignToSlope,
                                maxHp, crushLvl, fpRadius, stumpId));
                            grovePlaced++;
                            placed++;
                        }
                    }

                    if (isGroundDetail && placed < targetCount)
                    {
                        int remain = targetCount - placed;
                        for (int i = 0; i < remain * 3 && placed < targetCount; i++)
                        {
                            float wx = LerpF(scatterMinX, scatterMaxX, (float)rng.NextDouble());
                            float wz = LerpF(scatterMinZ, scatterMaxZ, (float)rng.NextDouble());
                            if (!TryValidatePlacement(wx, wz, pool, map, out float h, out Float3 normal)) continue;

                            int vIdx = rng.Next(0, variantCount);
                            float scale = LerpF(minS, maxS, (float)rng.NextDouble());
                            float yaw = (float)rng.NextDouble() * 360f;
                            results.Add(new SolvedScatterPlacement(
                                -1, p, pool.Id, vIdx, tier,
                                new Float3(wx, h, wz), normal, yaw, scale, pool.AlignToSlope,
                                0f, 0, 0f, string.Empty));
                            placed++;
                        }
                    }
                }
                else
                {
                    bool isRockPool = IsRockPool(pool);
                    int maxTries = isRockPool ? targetCount * 24 : targetCount * 6;
                    for (int i = 0; i < maxTries && placed < targetCount; i++)
                    {
                        float wx = LerpF(scatterMinX, scatterMaxX, (float)rng.NextDouble());
                        float wz = LerpF(scatterMinZ, scatterMaxZ, (float)rng.NextDouble());
                        if (!TryValidatePlacement(wx, wz, pool, map, out float h, out Float3 normal)) continue;

                        if (isRockPool)
                        {
                            float slopeDeg = map.Terrain.SampleSlopeDeg(wx, wz);
                            float waterY = map.Terrain.SampleWaterLevel(wx, wz);
                            float aboveWater = !float.IsNegativeInfinity(waterY) ? (h - waterY) : 99f;
                            float u = Clamp01((wx - playable.MinX) / Math.Max(1f, playable.Width));
                            float v = Clamp01((wz - playable.MinZ) / Math.Max(1f, playable.Height));
                            if (map.SynthesizedSplat != null && map.SynthesizedSplat.Rgba32Bytes != null)
                            {
                                int sx = Math.Max(0, Math.Min(map.SynthesizedSplat.Width - 1, (int)Math.Round(u * (map.SynthesizedSplat.Width - 1))));
                                int sy = Math.Max(0, Math.Min(map.SynthesizedSplat.Height - 1, (int)Math.Round(v * (map.SynthesizedSplat.Height - 1))));
                                byte roadWeight = map.SynthesizedSplat.Rgba32Bytes[(sy * map.SynthesizedSplat.Width + sx) * 4 + 2];
                                if (roadWeight > 36) continue;
                            }
                            bool hasEngineeredSeawalls = map.Spec.Generator?.Islands != null && map.Spec.Generator.Islands.Count > 0;
                            float forestNear = map.SynthesizedSplat != null ? map.SynthesizedSplat.SampleForestDensity(u, v) : 0f;
                            bool onCliff = !hasEngineeredSeawalls && slopeDeg >= 9.0f;
                            bool onForestEdge = forestNear >= 0.24f && slopeDeg >= 2.5f;
                            bool onCoastalToe = !hasEngineeredSeawalls && aboveWater >= 0.30f && aboveWater <= 2.6f && slopeDeg >= 5.2f;
                            if (!onCliff && !onForestEdge && !onCoastalToe) continue;
                        }

                        int vIdx = rng.Next(0, variantCount);
                        float scale = LerpF(minS, maxS, (float)rng.NextDouble());
                        float yaw = (float)rng.NextDouble() * 360f;
                        ResolveObstacleStats(pool, tier, scale, out float maxHp, out int crushLvl, out float fpRadius, out string stumpId);
                        int obsId = isBlockingTier ? nextObstacleId++ : -1;

                        results.Add(new SolvedScatterPlacement(
                            obsId, p, pool.Id, vIdx, tier,
                            new Float3(wx, h, wz), normal, yaw, scale, pool.AlignToSlope,
                            maxHp, crushLvl, fpRadius, stumpId));
                        placed++;
                    }
                }
            }

            return results;
        }

        public static bool TryValidatePlacement(
            float wx,
            float wz,
            BiomeScatterPoolSpec pool,
            LoadedMapPackage map,
            out float height,
            out Float3 normal)
        {
            height = 0f;
            normal = Float3.Up;

            float slope = map.Terrain.SampleSlopeDeg(wx, wz);
            if (slope > pool.MaxSlopeDeg) return false;

            height = map.Terrain.SampleHeight(wx, wz);
            float water = map.Terrain.SampleWaterLevel(wx, wz);
            if (!float.IsNegativeInfinity(water) && (height - water) < pool.MinAboveWaterMeters) return false;

            var cell = map.Terrain.WorldToCell(wx, wz);
            if (string.Equals(map.Nav.GetSurfaceTag(cell.X, cell.Y), "Road", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            float clearSpawnR = Math.Max(22f, map.Spec.Generator?.ClearSiteRadiusMeters ?? 28f);
            var spawns = map.Spec.GameplayAnchors?.SpawnPoints;
            if (spawns != null)
            {
                for (int i = 0; i < spawns.Count; i++)
                {
                    var p = spawns[i].PositionXZ;
                    if (p != null && p.Length >= 2)
                    {
                        float dx = wx - p[0], dz = wz - p[1];
                        if (dx * dx + dz * dz < clearSpawnR * clearSpawnR) return false;
                    }
                }
            }

            var ores = map.Spec.GameplayAnchors?.ResourceNodes;
            if (ores != null)
            {
                for (int i = 0; i < ores.Count; i++)
                {
                    var p = ores[i].PositionXZ;
                    if (p != null && p.Length >= 2)
                    {
                        float dx = wx - p[0], dz = wz - p[1];
                        if (dx * dx + dz * dz < 16f * 16f) return false;
                    }
                }
            }

            normal = map.Terrain.SampleNormal(wx, wz).Normalized();
            return true;
        }

        public static List<(float StartS, float EndS)> SubtractIntervals(float minS, float maxS, List<(float StartS, float EndS)> cutouts)
        {
            var result = new List<(float StartS, float EndS)> { (minS, maxS) };
            if (cutouts == null || cutouts.Count == 0) return result;
            for (int c = 0; c < cutouts.Count; c++)
            {
                float cutA = cutouts[c].StartS;
                float cutB = cutouts[c].EndS;
                if (cutB <= cutA) continue;
                var next = new List<(float StartS, float EndS)>(result.Count + 1);
                for (int i = 0; i < result.Count; i++)
                {
                    float a = result[i].StartS;
                    float b = result[i].EndS;
                    if (cutB <= a || cutA >= b)
                    {
                        next.Add((a, b));
                        continue;
                    }
                    if (cutA > a + 0.25f) next.Add((a, cutA));
                    if (cutB < b - 0.25f) next.Add((cutB, b));
                }
                result = next;
            }
            return result;
        }

        public static bool IsDeepInsideAnyIsland(float wx, float wz, List<MapGeneratorIslandSpec> islands, float marginMeters)
        {
            if (islands == null) return false;
            for (int i = 0; i < islands.Count; i++)
            {
                var isl = islands[i];
                if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2) continue;
                float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Math.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Math.Max(8f, isl.HalfSizeXZ[1]) : hx;
                float cr = Math.Max(1f, isl.CornerRadiusMeters);
                float rad = -isl.RotationDeg * (float)(Math.PI / 180.0);
                float c = (float)Math.Cos(rad);
                float s = (float)Math.Sin(rad);
                float dx = wx - isl.CenterXZ[0];
                float dz = wz - isl.CenterXZ[1];
                float rx = dx * c - dz * s;
                float rz = dx * s + dz * c;
                float qx = Math.Abs(rx) - Math.Max(1f, hx - cr);
                float qz = Math.Abs(rz) - Math.Max(1f, hz - cr);
                float outside = (float)Math.Sqrt(Math.Max(qx, 0f) * Math.Max(qx, 0f) + Math.Max(qz, 0f) * Math.Max(qz, 0f));
                float inside = Math.Min(Math.Max(qx, qz), 0f);
                if (outside + inside - cr < marginMeters) return true;
            }
            return false;
        }

        public static bool IsRockPool(BiomeScatterPoolSpec pool)
        {
            string id = pool?.Id ?? string.Empty;
            return id.IndexOf("rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("boulder", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsBushPool(BiomeScatterPoolSpec pool)
        {
            string id = pool?.Id ?? string.Empty;
            return id.IndexOf("bush", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("shrub", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("undergrowth", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsGroundDetailPool(BiomeScatterPoolSpec pool)
        {
            string id = pool?.Id ?? string.Empty;
            return id.IndexOf("detail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("fern", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("grass", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsVegetationPool(BiomeScatterPoolSpec pool)
        {
            string id = pool?.Id ?? string.Empty;
            if (IsRockPool(pool)) return false;
            return id.IndexOf("tree", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("forest", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("conifer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("taiga", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("oasis", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("bush", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("detail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("fern", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static float LerpF(float a, float b, float t) => a + (b - a) * t;
        private static float ClampF(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);
        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

        public static int StableHash(string s)
        {
            if (string.IsNullOrEmpty(s)) return 17;
            unchecked
            {
                int h = 23;
                for (int i = 0; i < s.Length; i++) h = h * 31 + s[i];
                return h;
            }
        }
    }
}
