using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cnc.Rendering
{
    /// <summary>
    /// GPU-instanced classic Red Alert 2 crystalline gold &amp; gem ore carpet renderer.
    /// Synchronizes 1-to-1 with authoritative SimulationWorld.OrePatches so ore spreads organically around drills,
    /// grows in visual stages, depletes edge-inward as harvesters mine, and vanishes immediately when blasted by weapons.
    /// </summary>
    public sealed class ResourceVeinCarpetRenderer : MonoBehaviour
    {
        private struct VeinCluster
        {
            public int PatchIndex;
            public int VeinIndex;
            public int VariantIndex; // 0 = Gold, 1 = Ruby Gem, 2 = Emerald Gem
            public float Threshold01;
            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 BaseScale;
            public Bounds MaxBounds;
        }

        private sealed class BatchBucket
        {
            public Mesh Mesh;
            public int SubmeshIndex;
            public Material Material;
            public Matrix4x4 LocalMatrix;
            public bool CastShadows;
            public bool ReceiveShadows;
            public int[] ClusterIndices;
            public Matrix4x4[] ScratchMatrices;
        }

        private readonly List<VeinCluster> _clusters = new List<VeinCluster>(1536);
        private readonly List<BatchBucket> _buckets = new List<BatchBucket>(12);
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private readonly List<ModelSubmeshBatchPart>[] _variantParts = new List<ModelSubmeshBatchPart>[3];
        private LoadedMapPackage _map;
        private SimulationWorld _world;
        private Camera _cullCamera;
        private int[] _veinClusterCounts = Array.Empty<int>();
        private int _boundPatchCount = -1;

        public int TotalClusterCount => _clusters.Count;

        public void BindWorld(SimulationWorld world)
        {
            _world = world;
            if (_world != null && _world.OrePatches.Count > 0 && _variantParts[0] != null)
            {
                RebuildFromWorldOrePatches();
            }
        }

        public void SetCullCamera(Camera cam) => _cullCamera = cam;

        public async Task BuildAsync(
            LoadedMapPackage map,
            ContentDatabase db,
            AssetProvider assets,
            MaterialPool materials)
        {
            _map = map;
            _clusters.Clear();
            _buckets.Clear();
            _boundPatchCount = -1;

            if (map == null || db == null || assets == null) return;

            string[] variantIds = { "model_prop_gold_ore", "model_prop_gem_ruby", "model_prop_gem_emerald" };
            for (int v = 0; v < variantIds.Length; v++)
            {
                if (db.Models.TryGetById(variantIds[v], out var mSpec))
                {
                    _variantParts[v] = await assets.LoadInstancedModelPartsAsync(mSpec, materials, houseColorSlot: 0);
                }
            }

            if (_variantParts[0] == null || _variantParts[0].Count == 0)
            {
                return;
            }

            if (_world != null && _world.OrePatches.Count > 0)
            {
                RebuildFromWorldOrePatches();
            }
            else
            {
                BuildStaticPreviewFromAnchors(map);
            }
        }

        private void RebuildFromWorldOrePatches()
        {
            var patches = _world.OrePatches;
            _clusters.Clear();
            _buckets.Clear();
            _boundPatchCount = patches.Count;

            var bucketLookup = new List<int>[_variantParts.Length];
            for (int v = 0; v < _variantParts.Length; v++) bucketLookup[v] = new List<int>(256);

            for (int i = 0; i < patches.Count; i++)
            {
                var p = patches[i];
                int vIdx = p.VariantIndex;
                if (vIdx < 0 || vIdx >= _variantParts.Length || _variantParts[vIdx] == null || _variantParts[vIdx].Count == 0)
                {
                    vIdx = 0;
                }

                var nrm = _map != null ? _map.Terrain.SampleNormal(p.Position.X, p.Position.Z) : Float3.Up;
                Quaternion slopeRot = Quaternion.Slerp(
                    Quaternion.identity,
                    Quaternion.FromToRotation(Vector3.up, new Vector3(nrm.X, nrm.Y, nrm.Z).normalized),
                    0.35f);
                Quaternion rot = slopeRot * Quaternion.Euler(0f, p.YawDeg, 0f);
                Vector3 baseScale = new Vector3(p.VisualScale.X, p.VisualScale.Y, p.VisualScale.Z);
                Vector3 pos = new Vector3(p.Position.X, p.Position.Y - 0.05f * baseScale.y, p.Position.Z);

                int clusterIdx = _clusters.Count;
                _clusters.Add(new VeinCluster
                {
                    PatchIndex = i,
                    VeinIndex = p.VeinIndex,
                    VariantIndex = vIdx,
                    Threshold01 = 0f,
                    Position = pos,
                    Rotation = rot,
                    BaseScale = baseScale,
                    MaxBounds = new Bounds(pos + Vector3.up * 0.4f, new Vector3(baseScale.x * 2.5f, baseScale.y * 1.6f, baseScale.z * 2.5f))
                });
                bucketLookup[vIdx].Add(clusterIdx);
            }

            PopulateBuckets(bucketLookup);
        }

        private void BuildStaticPreviewFromAnchors(LoadedMapPackage map)
        {
            var anchors = map?.Spec?.GameplayAnchors?.ResourceNodes;
            if (anchors == null || anchors.Count == 0) return;

            bool isGrand = Math.Min(map.Terrain.WorldWidthMeters, map.Terrain.WorldHeightMeters) >= 750f;
            float maxRadius = isGrand ? 21.5f : 10.2f;
            int pointCount = isGrand ? 112 : 42;

            _veinClusterCounts = new int[anchors.Count];
            var bucketLookup = new List<int>[_variantParts.Length];
            for (int v = 0; v < _variantParts.Length; v++) bucketLookup[v] = new List<int>(128);

            for (int n = 0; n < anchors.Count; n++)
            {
                var anchor = anchors[n];
                if (anchor?.PositionXZ == null || anchor.PositionXZ.Length < 2) continue;

                float cx = anchor.PositionXZ[0];
                float cz = anchor.PositionXZ[1];
                bool isGem = string.Equals(anchor.OreKind, "Gems", StringComparison.OrdinalIgnoreCase);
                var rng = new System.Random(StableHash(anchor.Id) ^ (n * 7919 + 131));

                var rawPts = new List<(float Dist, float X, float Z, float Scale, float Yaw, int Variant)>(pointCount);
                const float goldenAngle = 2.39996323f;

                for (int idx = 0; idx < pointCount; idx++)
                {
                    float frac = (idx + 0.35f) / pointCount;
                    float theta = idx * goldenAngle + (float)(rng.NextDouble() * 2.0 - 1.0) * 0.24f;
                    float organicEdge = 0.90f + 0.14f * Mathf.Sin(theta * 3f + n * 1.7f);
                    float radius = Mathf.Clamp(
                        Mathf.Lerp(2.6f, maxRadius * organicEdge, Mathf.Sqrt(frac)) + (float)(rng.NextDouble() * 2.0 - 1.0) * 0.35f,
                        2.6f,
                        maxRadius + 0.4f);

                    float wx = cx + Mathf.Cos(theta) * radius;
                    float wz = cz + Mathf.Sin(theta) * radius;

                    float scale = radius < maxRadius * 0.4f
                        ? Mathf.Lerp(1.22f, 1.52f, (float)rng.NextDouble())
                        : Mathf.Lerp(0.85f, 1.18f, (float)rng.NextDouble());

                    int variant = 0;
                    if (isGem)
                    {
                        double roll = rng.NextDouble();
                        if (roll < 0.50 && _variantParts[1] != null) variant = 1;
                        else if (roll < 0.80 && _variantParts[2] != null) variant = 2;
                    }

                    rawPts.Add((radius, wx, wz, scale, (float)rng.NextDouble() * 360f, variant));
                }

                rawPts.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                int count = rawPts.Count;
                _veinClusterCounts[n] = count;

                for (int k = 0; k < count; k++)
                {
                    var p = rawPts[k];
                    float h = map.Terrain.SampleHeight(p.X, p.Z);
                    var nrm = map.Terrain.SampleNormal(p.X, p.Z);
                    Quaternion slopeRot = Quaternion.Slerp(
                        Quaternion.identity,
                        Quaternion.FromToRotation(Vector3.up, new Vector3(nrm.X, nrm.Y, nrm.Z).normalized),
                        0.35f);
                    Quaternion rot = slopeRot * Quaternion.Euler(0f, p.Yaw, 0f);
                    Vector3 pos = new Vector3(p.X, h - 0.05f * p.Scale, p.Z);

                    int clusterIdx = _clusters.Count;
                    _clusters.Add(new VeinCluster
                    {
                        PatchIndex = -1,
                        VeinIndex = n,
                        VariantIndex = p.Variant,
                        Threshold01 = count > 0 ? (float)k / count : 0f,
                        Position = pos,
                        Rotation = rot,
                        BaseScale = Vector3.one * p.Scale,
                        MaxBounds = new Bounds(pos + Vector3.up * 0.35f, new Vector3(p.Scale * 2.5f, 1.4f, p.Scale * 2.5f))
                    });
                    bucketLookup[p.Variant].Add(clusterIdx);
                }
            }

            PopulateBuckets(bucketLookup);
        }

        private void PopulateBuckets(List<int>[] bucketLookup)
        {
            for (int v = 0; v < _variantParts.Length; v++)
            {
                var cIndices = bucketLookup[v];
                var parts = _variantParts[v];
                if (cIndices.Count == 0 || parts == null || parts.Count == 0) continue;

                int[] idxArr = cIndices.ToArray();
                for (int s = 0; s < parts.Count; s++)
                {
                    var part = parts[s];
                    _buckets.Add(new BatchBucket
                    {
                        Mesh = part.Mesh,
                        SubmeshIndex = part.SubmeshIndex,
                        Material = part.Material,
                        LocalMatrix = part.LocalMatrix,
                        CastShadows = part.CastShadows,
                        ReceiveShadows = part.ReceiveShadows,
                        ClusterIndices = idxArr,
                        ScratchMatrices = new Matrix4x4[Math.Min(1023, idxArr.Length)]
                    });
                }
            }
        }

        private void LateUpdate() => SubmitInstancedBatches(null);

        public void SubmitInstancedBatches(Camera targetCamera = null)
        {
            if (_world != null && _boundPatchCount != _world.OrePatches.Count && _variantParts[0] != null)
            {
                RebuildFromWorldOrePatches();
            }

            if (_buckets.Count == 0 || _clusters.Count == 0) return;
            var cam = targetCamera != null ? targetCamera : (_cullCamera != null ? _cullCamera : Camera.main);
            bool hasFrustum = cam != null;
            if (hasFrustum)
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            }

            var patches = _world?.OrePatches;
            var nodes = _world?.ResourceNodes;

            for (int b = 0; b < _buckets.Count; b++)
            {
                var bucket = _buckets[b];
                if (bucket.Mesh == null || bucket.Material == null) continue;

                var castMode = bucket.CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
                int batchCount = 0;
                int[] indices = bucket.ClusterIndices;

                for (int i = 0; i < indices.Length; i++)
                {
                    VeinCluster cl = _clusters[indices[i]];
                    Vector3 finalScale;

                    if (cl.PatchIndex >= 0 && patches != null && cl.PatchIndex < patches.Count)
                    {
                        var patch = patches[cl.PatchIndex];
                        if (!patch.IsActive) continue;
                        float stageMul = 0.45f + 0.60f * Mathf.Sqrt(patch.StageRatio);
                        finalScale = cl.BaseScale * stageMul;
                    }
                    else
                    {
                        float ratio = (nodes != null && cl.VeinIndex < nodes.Count) ? nodes[cl.VeinIndex].RemainingRatio : 1f;
                        if (ratio <= cl.Threshold01) continue;
                        int veinCount = cl.VeinIndex < _veinClusterCounts.Length ? Math.Max(1, _veinClusterCounts[cl.VeinIndex]) : 112;
                        float edgeFade = Mathf.Clamp01((ratio - cl.Threshold01) * veinCount * 0.5f);
                        if (edgeFade <= 0.04f) continue;
                        finalScale = cl.BaseScale * edgeFade;
                    }

                    if (hasFrustum && !GeometryUtility.TestPlanesAABB(_frustumPlanes, cl.MaxBounds))
                    {
                        continue;
                    }

                    bucket.ScratchMatrices[batchCount++] =
                        Matrix4x4.TRS(cl.Position, cl.Rotation, finalScale) * bucket.LocalMatrix;

                    if (batchCount == 1023)
                    {
                        Graphics.DrawMeshInstanced(bucket.Mesh, bucket.SubmeshIndex, bucket.Material,
                            bucket.ScratchMatrices, batchCount, null, castMode, bucket.ReceiveShadows, 0, targetCamera);
                        batchCount = 0;
                    }
                }

                if (batchCount > 0)
                {
                    Graphics.DrawMeshInstanced(bucket.Mesh, bucket.SubmeshIndex, bucket.Material,
                        bucket.ScratchMatrices, batchCount, null, castMode, bucket.ReceiveShadows, 0, targetCamera);
                }
            }
        }

        private static int StableHash(string s)
        {
            if (string.IsNullOrEmpty(s)) return 19;
            unchecked
            {
                int h = 23;
                for (int i = 0; i < s.Length; i++) h = h * 31 + s[i];
                return h;
            }
        }
    }
}
