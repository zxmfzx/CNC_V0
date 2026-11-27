using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.MapData;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cnc.Rendering
{
    /// <summary>
    /// True multi-submesh .glb GPU-instanced scatter renderer driven 100% by BiomeSpec.ScatterPools
    /// and optional parametric ForestGroves (zero PrimitiveType.Cube placeholders, zero GameObjects per tree).
    /// Renders real CC0 multi-material Bark + Foliage trees, bushes, ferns, grass clumps, and mossy rocks
    /// with frustum-culled GPU instancing receiving Fog-of-War, cloud shadows, and vertex wind sway.
    /// </summary>
    public sealed class ScatterPoolInstancer : MonoBehaviour
    {
        private sealed class InstancedBatchGroup
        {
            public Mesh Mesh;
            public int SubmeshIndex;
            public Material Material;
            public bool CastShadows;
            public bool ReceiveShadows;
            public Bounds[] InstanceBounds;
            public Matrix4x4[] AllMatrices;
            public Matrix4x4[] VisibleScratch;
        }

        private readonly List<InstancedBatchGroup> _groups = new List<InstancedBatchGroup>();
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private Camera _cullCamera;

        public int TotalInstanceCount { get; private set; }
        public int LastRenderedCount { get; private set; }

        public async Task BuildFromBiomeAsync(
            BiomeSpec biome,
            LoadedMapPackage map,
            ContentDatabase db,
            AssetProvider assets,
            MaterialPool materials,
            DisposableScope scope)
        {
            _groups.Clear();
            TotalInstanceCount = 0;
            if (biome?.ScatterPools == null || biome.ScatterPools.Count == 0 || map == null)
            {
                return;
            }

            var playable = map.Terrain.PlayableBounds;
            var mapBounds = map.Spec.Bounds;
            float halfMapW = mapBounds != null ? mapBounds.WidthMeters * 0.5f : playable.Width * 0.5f;
            float halfMapH = mapBounds != null ? mapBounds.HeightMeters * 0.5f : playable.Height * 0.5f;
            float scatterMinX = -halfMapW + 3f;
            float scatterMaxX = halfMapW - 3f;
            float scatterMinZ = -halfMapH + 3f;
            float scatterMaxZ = halfMapH - 3f;
            float areaSqm = Mathf.Max(1f, playable.Width * playable.Height);
            var groves = map.Spec.Generator?.ForestGroves;
            bool hasGroves = groves != null && groves.Count > 0;

            for (int p = 0; p < biome.ScatterPools.Count; p++)
            {
                var pool = biome.ScatterPools[p];
                if (pool == null || pool.DensityPer100Sqm <= 0.001f || pool.ModelIds == null || pool.ModelIds.Count == 0)
                {
                    continue;
                }

                // Resolve every real .glb model variant in pool.ModelIds
                var variants = new List<List<ModelSubmeshBatchPart>>(pool.ModelIds.Count);
                for (int m = 0; m < pool.ModelIds.Count; m++)
                {
                    if (!db.Models.TryGetById(pool.ModelIds[m], out var mSpec)) continue;
                    var parts = await assets.LoadInstancedModelPartsAsync(mSpec, materials, houseColorSlot: 0);
                    if (parts != null && parts.Count > 0)
                    {
                        variants.Add(parts);
                    }
                }
                if (variants.Count == 0)
                {
                    Debug.LogWarning($"[CNC-SCATTER] Pool '{pool.Id}' resolved 0 instanced variants (models={pool.ModelIds.Count}).");
                    continue;
                }

                // Per-variant lists of world TRS transforms
                var variantTransforms = new List<Matrix4x4>[variants.Count];
                for (int v = 0; v < variants.Count; v++) variantTransforms[v] = new List<Matrix4x4>(128);

                int targetCount = Mathf.Clamp(Mathf.RoundToInt((areaSqm / 100f) * pool.DensityPer100Sqm), 0, 2048);
                int seed = StableHash(pool.Id) ^ StableHash(map.Spec.Id);
                var rng = new System.Random(seed);

                float minS = pool.ScaleRange != null && pool.ScaleRange.Length >= 2 ? pool.ScaleRange[0] : 0.85f;
                float maxS = pool.ScaleRange != null && pool.ScaleRange.Length >= 2 ? pool.ScaleRange[1] : 1.35f;

                bool isForestBiased = hasGroves && IsVegetationPool(pool);
                bool isBushSkirt = IsBushPool(pool);
                bool isGroundDetail = IsGroundDetailPool(pool);
                bool enforceTreeSpacing = isForestBiased && !isBushSkirt && !isGroundDetail;
                List<Vector2> placedTreeCoords = enforceTreeSpacing ? new List<Vector2>(targetCount) : null;
                const float minTreeSpacingSq = 5.2f * 5.2f;
                int placed = 0;

                if (isForestBiased)
                {
                    // Cluster trees inside groves, and feather bushes/ferns into lush natural forest-edge skirts!
                    int groveBudget = isGroundDetail ? Mathf.RoundToInt(targetCount * 0.58f) : targetCount;
                    int perGrove = Math.Max(4, groveBudget / Math.Max(1, groves.Count));
                    for (int g = 0; g < groves.Count && placed < groveBudget; g++)
                    {
                        var grove = groves[g];
                        if (grove?.CenterXZ == null || grove.CenterXZ.Length < 2) continue;
                        int groveQuota = Math.Max(2, Mathf.RoundToInt(perGrove * Mathf.Clamp(grove.Density, 0.35f, 1.4f)));
                        float spread = Mathf.Max(8f, grove.RadiusMeters);

                        for (int attempt = 0; attempt < groveQuota * 6 && placed < groveBudget; attempt++)
                        {
                            double ang = rng.NextDouble() * Math.PI * 2.0;
                            float rad;
                            if (isBushSkirt)
                            {
                                // 65% along organic forest perimeter skirt (0.60..1.18 R), 35% forest interior undergrowth
                                rad = rng.NextDouble() < 0.65
                                    ? Mathf.Lerp(0.60f, 1.18f, (float)rng.NextDouble()) * spread
                                    : (float)Math.Sqrt(rng.NextDouble()) * 0.72f * spread;
                            }
                            else if (isGroundDetail)
                            {
                                // Feathered ferns & tufts spilling slightly past forest edges into sunlit clearings
                                rad = Mathf.Lerp(0.50f, 1.28f, (float)rng.NextDouble()) * spread;
                            }
                            else
                            {
                                rad = (float)Math.Sqrt(rng.NextDouble()) * spread;
                            }
                            float wx = Mathf.Clamp(grove.CenterXZ[0] + Mathf.Cos((float)ang) * rad, scatterMinX, scatterMaxX);
                            float wz = Mathf.Clamp(grove.CenterXZ[1] + Mathf.Sin((float)ang) * rad, scatterMinZ, scatterMaxZ);

                            if (!TryValidatePlacement(wx, wz, pool, map, out float h, out Vector3 normal)) continue;
                            if (placedTreeCoords != null)
                            {
                                bool tooClose = false;
                                for (int tIdx = 0; tIdx < placedTreeCoords.Count; tIdx++)
                                {
                                    float dx = wx - placedTreeCoords[tIdx].x;
                                    float dz = wz - placedTreeCoords[tIdx].y;
                                    if (dx * dx + dz * dz < minTreeSpacingSq)
                                    {
                                        tooClose = true;
                                        break;
                                    }
                                }
                                if (tooClose) continue;
                                placedTreeCoords.Add(new Vector2(wx, wz));
                            }

                            int vIdx = rng.Next(0, variants.Count);
                            float scale = Mathf.Lerp(minS, maxS, (float)rng.NextDouble());
                            float yaw = (float)rng.NextDouble() * 360f;
                            Quaternion slopeRot = Quaternion.FromToRotation(Vector3.up, normal);
                            Quaternion rot = Quaternion.Slerp(Quaternion.identity, slopeRot, Mathf.Clamp01(pool.AlignToSlope)) *
                                             Quaternion.Euler(0f, yaw, 0f);

                            variantTransforms[vIdx].Add(Matrix4x4.TRS(new Vector3(wx, h, wz), rot, Vector3.one * scale));
                            placed++;
                        }
                    }

                    // Fill remaining ground-detail budget with organic meadow tufts outside dense groves
                    if (isGroundDetail && placed < targetCount)
                    {
                        int remain = targetCount - placed;
                        for (int i = 0; i < remain * 3 && placed < targetCount; i++)
                        {
                            float wx = Mathf.Lerp(scatterMinX, scatterMaxX, (float)rng.NextDouble());
                            float wz = Mathf.Lerp(scatterMinZ, scatterMaxZ, (float)rng.NextDouble());
                            if (!TryValidatePlacement(wx, wz, pool, map, out float h, out Vector3 normal)) continue;

                            int vIdx = rng.Next(0, variants.Count);
                            float scale = Mathf.Lerp(minS, maxS, (float)rng.NextDouble());
                            float yaw = (float)rng.NextDouble() * 360f;
                            Quaternion slopeRot = Quaternion.FromToRotation(Vector3.up, normal);
                            Quaternion rot = Quaternion.Slerp(Quaternion.identity, slopeRot, Mathf.Clamp01(pool.AlignToSlope)) *
                                             Quaternion.Euler(0f, yaw, 0f);

                            variantTransforms[vIdx].Add(Matrix4x4.TRS(new Vector3(wx, h, wz), rot, Vector3.one * scale));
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
                        float wx = Mathf.Lerp(scatterMinX, scatterMaxX, (float)rng.NextDouble());
                        float wz = Mathf.Lerp(scatterMinZ, scatterMaxZ, (float)rng.NextDouble());
                        if (!TryValidatePlacement(wx, wz, pool, map, out float h, out Vector3 normal)) continue;

                        // Keep open flat buildable meadows & sand clean: cluster rocks on slopes, forest edges, or coastal headland toes
                        if (isRockPool)
                        {
                            float slopeDeg = map.Terrain.SampleSlopeDeg(wx, wz);
                            float waterY = map.Terrain.SampleWaterLevel(wx, wz);
                            float aboveWater = !float.IsNegativeInfinity(waterY) ? (h - waterY) : 99f;
                            float u = Mathf.Clamp01((wx - playable.MinX) / Mathf.Max(1f, playable.Width));
                            float v = Mathf.Clamp01((wz - playable.MinZ) / Mathf.Max(1f, playable.Height));
                            // 禁止海岸碎石生成在滨水混凝土步道与桥头硬质地坪上，避免黄石爬上护岸压顶石
                            if (map.SynthesizedSplat != null && map.SynthesizedSplat.Rgba32Bytes != null)
                            {
                                int sx = Mathf.Clamp(Mathf.RoundToInt(u * (map.SynthesizedSplat.Width - 1)), 0, map.SynthesizedSplat.Width - 1);
                                int sy = Mathf.Clamp(Mathf.RoundToInt(v * (map.SynthesizedSplat.Height - 1)), 0, map.SynthesizedSplat.Height - 1);
                                byte roadWeight = map.SynthesizedSplat.Rgba32Bytes[(sy * map.SynthesizedSplat.Width + sx) * 4 + 2];
                                if (roadWeight > 36)
                                {
                                    continue;
                                }
                            }
                            bool hasEngineeredSeawalls = map.Spec.Generator?.Islands != null && map.Spec.Generator.Islands.Count > 0;
                            float forestNear = map.SynthesizedSplat != null ? map.SynthesizedSplat.SampleForestDensity(u, v) : 0f;
                            bool onCliff = !hasEngineeredSeawalls && slopeDeg >= 9.0f;
                            bool onForestEdge = forestNear >= 0.24f && slopeDeg >= 2.5f;
                            bool onCoastalToe = !hasEngineeredSeawalls && aboveWater >= 0.30f && aboveWater <= 2.6f && slopeDeg >= 5.2f;
                            if (!onCliff && !onForestEdge && !onCoastalToe)
                            {
                                continue;
                            }
                        }

                        int vIdx = rng.Next(0, variants.Count);
                        float scale = Mathf.Lerp(minS, maxS, (float)rng.NextDouble());
                        float yaw = (float)rng.NextDouble() * 360f;
                        Quaternion slopeRot = Quaternion.FromToRotation(Vector3.up, normal);
                        Quaternion rot = Quaternion.Slerp(Quaternion.identity, slopeRot, Mathf.Clamp01(pool.AlignToSlope)) *
                                         Quaternion.Euler(0f, yaw, 0f);

                        variantTransforms[vIdx].Add(Matrix4x4.TRS(new Vector3(wx, h, wz), rot, Vector3.one * scale));
                        placed++;
                    }
                }

                // Expand each variant's placed instances across ALL of its submeshes (e.g., Bark + Foliage)!
                for (int v = 0; v < variants.Count; v++)
                {
                    var instances = variantTransforms[v];
                    if (instances.Count == 0) continue;
                    var parts = variants[v];
                    for (int partIdx = 0; partIdx < parts.Count; partIdx++)
                    {
                        var part = parts[partIdx];
                        var finalMatrices = new Matrix4x4[instances.Count];
                        var boundsArr = new Bounds[instances.Count];

                        for (int k = 0; k < instances.Count; k++)
                        {
                            Matrix4x4 m = instances[k] * part.LocalMatrix;
                            finalMatrices[k] = m;
                            boundsArr[k] = TransformBounds(part.LocalBounds, m);
                        }

                        _groups.Add(new InstancedBatchGroup
                        {
                            Mesh = part.Mesh,
                            SubmeshIndex = part.SubmeshIndex,
                            Material = part.Material,
                            CastShadows = part.CastShadows,
                            ReceiveShadows = part.ReceiveShadows,
                            AllMatrices = finalMatrices,
                            InstanceBounds = boundsArr,
                            VisibleScratch = new Matrix4x4[Math.Min(1023, finalMatrices.Length)]
                        });
                    }
                    TotalInstanceCount += instances.Count;
                }
            }
        }

        public void SetCullCamera(Camera cam) => _cullCamera = cam;

        private void LateUpdate() => SubmitInstancedBatches(null);

        public void SubmitInstancedBatches(Camera targetCamera = null)
        {
            if (_groups.Count == 0) return;
            var cam = targetCamera != null ? targetCamera : (_cullCamera != null ? _cullCamera : Camera.main);
            bool hasFrustum = cam != null;
            if (hasFrustum)
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            }

            int totalRendered = 0;
            for (int g = 0; g < _groups.Count; g++)
            {
                var grp = _groups[g];
                if (grp.Mesh == null || grp.Material == null) continue;

                var castMode = grp.CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
                int batchCount = 0;
                for (int i = 0; i < grp.AllMatrices.Length; i++)
                {
                    if (hasFrustum && !GeometryUtility.TestPlanesAABB(_frustumPlanes, grp.InstanceBounds[i]))
                    {
                        continue;
                    }

                    grp.VisibleScratch[batchCount++] = grp.AllMatrices[i];
                    totalRendered++;

                    if (batchCount == 1023)
                    {
                        Graphics.DrawMeshInstanced(grp.Mesh, grp.SubmeshIndex, grp.Material, grp.VisibleScratch, batchCount,
                            null, castMode, grp.ReceiveShadows, 0, targetCamera);
                        batchCount = 0;
                    }
                }

                if (batchCount > 0)
                {
                    Graphics.DrawMeshInstanced(grp.Mesh, grp.SubmeshIndex, grp.Material, grp.VisibleScratch, batchCount,
                        null, castMode, grp.ReceiveShadows, 0, targetCamera);
                }
            }

            LastRenderedCount = totalRendered;
        }

        private static bool TryValidatePlacement(
            float wx,
            float wz,
            BiomeScatterPoolSpec pool,
            LoadedMapPackage map,
            out float height,
            out Vector3 normal)
        {
            height = 0f;
            normal = Vector3.up;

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

            // Keep spawn points, resource nodes, and river causeway/ford clear of trees & boulders.
            float clearSpawnR = Mathf.Max(22f, map.Spec.Generator?.ClearSiteRadiusMeters ?? 28f);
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

            var n = map.Terrain.SampleNormal(wx, wz);
            normal = new Vector3(n.X, n.Y, n.Z).normalized;
            return true;
        }

        private static bool IsRockPool(BiomeScatterPoolSpec pool)
        {
            string id = pool?.Id ?? string.Empty;
            return id.IndexOf("rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("boulder", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsBushPool(BiomeScatterPoolSpec pool)
        {
            string id = pool?.Id ?? string.Empty;
            return id.IndexOf("bush", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("shrub", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("undergrowth", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsGroundDetailPool(BiomeScatterPoolSpec pool)
        {
            string id = pool?.Id ?? string.Empty;
            return id.IndexOf("detail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("fern", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("grass", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsVegetationPool(BiomeScatterPoolSpec pool)
        {
            string id = pool.Id ?? string.Empty;
            if (id.IndexOf("rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("boulder", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }
            return id.IndexOf("tree", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("forest", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("conifer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("taiga", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("oasis", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("bush", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("detail", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   id.IndexOf("fern", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Bounds TransformBounds(Bounds localBounds, Matrix4x4 m)
        {
            Vector3 center = m.MultiplyPoint3x4(localBounds.center);
            Vector3 ext = localBounds.extents;
            Vector3 axisX = m.MultiplyVector(new Vector3(ext.x, 0f, 0f));
            Vector3 axisY = m.MultiplyVector(new Vector3(0f, ext.y, 0f));
            Vector3 axisZ = m.MultiplyVector(new Vector3(0f, 0f, ext.z));
            Vector3 worldExt = new Vector3(
                Mathf.Abs(axisX.x) + Mathf.Abs(axisY.x) + Mathf.Abs(axisZ.x),
                Mathf.Abs(axisX.y) + Mathf.Abs(axisY.y) + Mathf.Abs(axisZ.y),
                Mathf.Abs(axisX.z) + Mathf.Abs(axisY.z) + Mathf.Abs(axisZ.z));
            return new Bounds(center, worldExt * 2f);
        }

        private static int StableHash(string s)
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
