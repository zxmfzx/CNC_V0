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
    /// GPU-instanced classic Red Alert 2 fine micro-crystal gold &amp; gem carpet renderer.
    /// Scatters 44 ankle-high crystalline patches per MapGameplayAnchors.ResourceNode
    /// and dynamically depletes outer-to-inner clusters in real time as harvesters drain RemainingRatio.
    /// </summary>
    public sealed class ResourceVeinCarpetRenderer : MonoBehaviour
    {
        private struct VeinCluster
        {
            public int VeinIndex;
            public int VariantIndex; // 0 = Gold, 1 = Ruby Gem, 2 = Emerald Gem
            public float Threshold01;
            public Vector3 Position;
            public Quaternion Rotation;
            public float BaseScale;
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

        private readonly List<VeinCluster> _clusters = new List<VeinCluster>(512);
        private readonly List<BatchBucket> _buckets = new List<BatchBucket>(12);
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private SimulationWorld _world;
        private Camera _cullCamera;
        private int[] _veinClusterCounts = Array.Empty<int>();

        public int TotalClusterCount => _clusters.Count;

        public void BindWorld(SimulationWorld world) => _world = world;
        public void SetCullCamera(Camera cam) => _cullCamera = cam;

        public async Task BuildAsync(
            LoadedMapPackage map,
            ContentDatabase db,
            AssetProvider assets,
            MaterialPool materials)
        {
            _clusters.Clear();
            _buckets.Clear();

            var anchors = map?.Spec?.GameplayAnchors?.ResourceNodes;
            if (anchors == null || anchors.Count == 0 || db == null || assets == null)
            {
                return;
            }

            string[] variantIds = { "model_prop_gold_ore", "model_prop_gem_ruby", "model_prop_gem_emerald" };
            var variantParts = new List<ModelSubmeshBatchPart>[variantIds.Length];
            for (int v = 0; v < variantIds.Length; v++)
            {
                if (db.Models.TryGetById(variantIds[v], out var mSpec))
                {
                    variantParts[v] = await assets.LoadInstancedModelPartsAsync(mSpec, materials, houseColorSlot: 0);
                }
            }

            if (variantParts[0] == null || variantParts[0].Count == 0)
            {
                return;
            }

            _veinClusterCounts = new int[anchors.Count];
            var bucketLookup = new List<int>[variantIds.Length];
            for (int v = 0; v < variantIds.Length; v++) bucketLookup[v] = new List<int>(64);

            for (int n = 0; n < anchors.Count; n++)
            {
                var anchor = anchors[n];
                if (anchor?.PositionXZ == null || anchor.PositionXZ.Length < 2) continue;

                float cx = anchor.PositionXZ[0];
                float cz = anchor.PositionXZ[1];
                bool isGem = string.Equals(anchor.OreKind, "Gems", StringComparison.OrdinalIgnoreCase);
                var rng = new System.Random(StableHash(anchor.Id) ^ (n * 7919 + 131));

                var rawPts = new List<(float Dist, float X, float Z, float Scale, float Yaw, int Variant)>(144);
                const int pointCount = 144;
                const float maxRadius = 7.4f;
                const float goldenAngle = 2.39996323f;

                for (int idx = 0; idx < pointCount; idx++)
                {
                    float frac = (idx + 0.35f) / pointCount;
                    float theta = idx * goldenAngle + (float)(rng.NextDouble() * 2.0 - 1.0) * 0.24f;
                    float organicEdge = 0.94f + 0.08f * Mathf.Sin(theta * 3f + n * 1.7f);
                    float radius = Mathf.Clamp(
                        Mathf.Lerp(0.28f, maxRadius * organicEdge, Mathf.Sqrt(frac)) + (float)(rng.NextDouble() * 2.0 - 1.0) * 0.20f,
                        0.28f,
                        maxRadius + 0.35f);

                    float wx = cx + Mathf.Cos(theta) * radius;
                    float wz = cz + Mathf.Sin(theta) * radius;

                    float scale;
                    if (radius <= 4.0f) scale = Mathf.Lerp(1.14f, 1.36f, (float)rng.NextDouble());
                    else if (radius <= 6.2f) scale = Mathf.Lerp(0.92f, 1.14f, (float)rng.NextDouble());
                    else scale = Mathf.Lerp(0.70f, 0.90f, (float)rng.NextDouble());

                    int variant = 0;
                    if (isGem)
                    {
                        double roll = rng.NextDouble();
                        if (roll < 0.50 && variantParts[1] != null) variant = 1;
                        else if (roll < 0.80 && variantParts[2] != null) variant = 2;
                    }

                    rawPts.Add((radius, wx, wz, scale, (float)rng.NextDouble() * 360f, variant));
                }

                // Sort inner -> outer so higher thresholds sit on the outside and deplete first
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
                    Vector3 pos = new Vector3(p.X, h - 0.04f * p.Scale, p.Z);

                    int clusterIdx = _clusters.Count;
                    _clusters.Add(new VeinCluster
                    {
                        VeinIndex = n,
                        VariantIndex = p.Variant,
                        Threshold01 = count > 0 ? (float)k / count : 0f,
                        Position = pos,
                        Rotation = rot,
                        BaseScale = p.Scale,
                        MaxBounds = new Bounds(pos + Vector3.up * 0.25f, new Vector3(p.Scale * 2.2f, 1.0f, p.Scale * 2.2f))
                    });
                    bucketLookup[p.Variant].Add(clusterIdx);
                }
            }

            for (int v = 0; v < variantIds.Length; v++)
            {
                var cIndices = bucketLookup[v];
                var parts = variantParts[v];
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
            if (_buckets.Count == 0 || _clusters.Count == 0) return;
            var cam = targetCamera != null ? targetCamera : (_cullCamera != null ? _cullCamera : Camera.main);
            bool hasFrustum = cam != null;
            if (hasFrustum)
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            }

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
                    float ratio = (nodes != null && cl.VeinIndex < nodes.Count) ? nodes[cl.VeinIndex].RemainingRatio : 1f;
                    if (ratio <= cl.Threshold01) continue;

                    if (hasFrustum && !GeometryUtility.TestPlanesAABB(_frustumPlanes, cl.MaxBounds))
                    {
                        continue;
                    }

                    int veinCount = cl.VeinIndex < _veinClusterCounts.Length ? Math.Max(1, _veinClusterCounts[cl.VeinIndex]) : 112;
                    float edgeFade = Mathf.Clamp01((ratio - cl.Threshold01) * veinCount * 0.5f);
                    float effScale = cl.BaseScale * edgeFade;
                    if (effScale <= 0.04f) continue;

                    bucket.ScratchMatrices[batchCount++] =
                        Matrix4x4.TRS(cl.Position, cl.Rotation, new Vector3(effScale, effScale, effScale)) * bucket.LocalMatrix;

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
