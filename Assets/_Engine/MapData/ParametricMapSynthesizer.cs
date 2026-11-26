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

            int hRes = Math.Max(32, Math.Min(513, gen.HeightmapResolution));
            int sRes = Math.Max(64, Math.Min(1024, gen.SplatResolution));
            float widthM = Math.Max(64f, bounds.WidthMeters);
            float heightM = Math.Max(64f, bounds.HeightMeters);
            float minElev = bounds.MinElevationMeters;
            float maxElev = Math.Max(minElev + 4f, bounds.MaxElevationMeters);
            float elevSpan = maxElev - minElev;
            float waterLevel = bounds.HasWater ? bounds.WaterLevelMeters : minElev - 5f;

            var noise = new DeterministicPerlin2D(gen.Seed);
            var sampledRoads = BuildRoadPolylines(gen, spec.Roads);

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
                    float h = EvaluateHeight(wx, wz, ux, vz, widthM, gen, noise, bounds);
                    float norm = Clamp01((h - minElev) / elevSpan);
                    heightsU16[z * hRes + x] = (ushort)Math.Round(norm * 65535f);
                }
            }

            var terrain = new TerrainHeightGrid(hRes, hRes, heightsU16, bounds, spec.WaterBodies);

            // 2. Build forest-floor humus density mask from ForestGroves (respecting key sites & roads)
            var forestMask = new float[sRes * sRes];
            if (gen.ForestGroves != null && gen.ForestGroves.Count > 0)
            {
                for (int g = 0; g < gen.ForestGroves.Count; g++)
                {
                    var grove = gen.ForestGroves[g];
                    if (grove?.CenterXZ == null || grove.CenterXZ.Length < 2) continue;
                    float gx = grove.CenterXZ[0];
                    float gz = grove.CenterXZ[1];
                    float radM = Math.Max(6f, grove.RadiusMeters);
                    float uC = (gx + widthM * 0.5f) / widthM;
                    float vC = (gz + heightM * 0.5f) / heightM;
                    float uRad = radM / widthM;
                    float vRad = radM / heightM;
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
                            if (effD >= radM) continue;
                            float t = Clamp01(1f - effD / radM);
                            float w = t * t * Math.Min(1f, Math.Max(0.2f, grove.Density));
                            int idx = py * sRes + px;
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
                    if (forestMask[idx] <= 0.001f) continue;
                    float pu = (px + 0.5f) / sRes;
                    float pwx = (pu - 0.5f) * widthM;

                    if (!IsClearForForest(pwx, pwz, spec, gen, sampledRoads))
                    {
                        forestMask[idx] = 0f;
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
            bool hasCauseway = gen.River != null && gen.River.Enabled &&
                               gen.River.CausewayStartXZ != null && gen.River.CausewayStartXZ.Length >= 2 &&
                               gen.River.CausewayEndXZ != null && gen.River.CausewayEndXZ.Length >= 2;
            float cwAx = hasCauseway ? gen.River.CausewayStartXZ[0] : 0f;
            float cwAz = hasCauseway ? gen.River.CausewayStartXZ[1] : 0f;
            float cwBx = hasCauseway ? gen.River.CausewayEndXZ[0] : 0f;
            float cwBz = hasCauseway ? gen.River.CausewayEndXZ[1] : 0f;

            for (int y = 0; y < sRes; y++)
            {
                float v = (y + 0.5f) / sRes;
                float wz = (v - 0.5f) * heightM;
                for (int x = 0; x < sRes; x++)
                {
                    float u = (x + 0.5f) / sRes;
                    float wx = (u - 0.5f) * widthM;

                    float h = terrain.SampleHeight(wx, wz);
                    float nMacro = noise.Sample01(u * 4.2f + 2.2f, v * 4.2f + 5.7f);
                    float nMid = noise.Sample01(u * 9.5f + 6.4f, v * 9.5f + 3.1f);
                    float nDetail = noise.Sample01(u * 22.0f + 8.1f, v * 22.0f + 1.9f);

                    // G: wet beach / dry shoreline / macro meadow variation
                    float wShore = bounds.HasWater
                        ? (1f - SmoothStep(waterLevel + 0.6f, waterLevel + 3.2f, h + (nMacro - 0.5f) * 1.4f))
                        : Clamp01((nMacro - 0.42f) * 1.6f) * 0.55f;

                    // B: convoy highways + causeway deck (organic feathered edges with natural soil breakup)
                    float roadDist = DistToPolylines(wx, wz, sampledRoads) + (nMid - 0.5f) * 3.8f + (nDetail - 0.5f) * 2.1f;
                    float wRoad = (1f - SmoothStep(2.4f, 6.4f, roadDist)) *
                                  (bounds.HasWater ? SmoothStep(waterLevel - 0.2f, waterLevel + 0.9f, h) : 1f) *
                                  (0.68f + 0.14f * nDetail);
                    if (hasCauseway)
                    {
                        float dCw = DistToSegment2D(wx, wz, cwAx, cwAz, cwBx, cwBz) + (nDetail - 0.5f) * 1.8f;
                        float cwDeck = (1f - SmoothStep(gen.River.CausewayWidthMeters * 0.52f, gen.River.CausewayWidthMeters * 1.05f, dCw)) * 0.88f;
                        if (cwDeck > wRoad) wRoad = cwDeck;
                    }

                    // A: organic woodland humus under forest groves + subtle anti-tiling meadow mottling
                    float fMask = forestMask[y * sRes + x];
                    float meadowMottle = Clamp01((nMacro * 0.65f + nMid * 0.35f - 0.52f) * 1.35f) * 0.22f;
                    float aboveWater = bounds.HasWater ? SmoothStep(waterLevel + 1.6f, waterLevel + 4.0f, h) : 1f;
                    float wWoodland = Clamp01(fMask * (0.48f + 0.24f * nDetail) + meadowMottle) * aboveWater;

                    // R: primary biome base layer
                    float nonPrimary = Clamp01(wShore + wRoad + wWoodland * 0.80f);
                    float wPrimary = Clamp01(1f - nonPrimary) * (0.86f + 0.24f * nDetail);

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

        private static float EvaluateHeight(
            float wx,
            float wz,
            float ux,
            float vz,
            float sizeM,
            MapGeneratorSpec gen,
            DeterministicPerlin2D noise,
            MapBoundsSpec bounds)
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
            if (gen.Coast != null && gen.Coast.Enabled)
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
                    float d = (float)Math.Sqrt(dx * dx + dz * dz) + nMacro * p.WarpMeters + nMacro2 * (p.WarpMeters * 0.6f) + nMid * 8f;
                    float mask = 1f - SmoothStep(p.RadiusMeters, p.RadiusMeters + Math.Max(4f, p.FalloffMeters), d);
                    h = Lerp(h, p.HeightMeters, mask * Clamp01(p.BlendWeight));
                }
            }

            // Winding river carving + tactical causeway bridge + shallow tank ford
            if (gen.River != null && gen.River.Enabled)
            {
                var r = gen.River;
                float riverX = r.CenterOffsetX + r.SlopeXPerZ * wz + (float)Math.Sin(wz * r.MeanderFreq + 0.25f) * r.MeanderAmpMeters + nMid * 9f;
                float riverDist = Math.Abs(wx - riverX);
                float narrowT = SmoothStep(sizeM * 0.16f, sizeM * 0.42f, wz);
                float bankOuter = Lerp(r.BankOuterMeters, r.BankOuterMeters * 0.72f, narrowT);
                float bankInner = Lerp(r.BankInnerMeters, r.BankInnerMeters * 0.75f, narrowT);
                float riverCarve = 1f - SmoothStep(bankInner, bankOuter, riverDist);

                float causewayMask = 0f;
                if (r.CausewayStartXZ != null && r.CausewayStartXZ.Length >= 2 &&
                    r.CausewayEndXZ != null && r.CausewayEndXZ.Length >= 2)
                {
                    float dCw = DistToSegment2D(wx, wz, r.CausewayStartXZ[0], r.CausewayStartXZ[1], r.CausewayEndXZ[0], r.CausewayEndXZ[1]);
                    causewayMask = 1f - SmoothStep(r.CausewayWidthMeters * 0.85f, r.CausewayWidthMeters * 1.45f, dCw);
                }

                float fordMask = 0f;
                if (r.FordCenterXZ != null && r.FordCenterXZ.Length >= 2)
                {
                    float dFord = Distance2D(wx, wz, r.FordCenterXZ[0], r.FordCenterXZ[1]);
                    fordMask = 1f - SmoothStep(r.FordRadiusMeters * 0.65f, r.FordRadiusMeters * 1.35f, dFord);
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

            if (DistToPolylines(wx, wz, sampledRoads) < 11f) return false;
            return true;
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
