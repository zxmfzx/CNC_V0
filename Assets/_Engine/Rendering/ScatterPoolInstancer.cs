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
    /// Deterministic GPU-instanced scatter renderer driven by BiomeSpec.ScatterPools.
    /// Performs frustum-culled batch submission (up to 1023 matrices/call) for thousands of rocks/trees
    /// with zero GameObject overhead per instance.
    /// </summary>
    public sealed class ScatterPoolInstancer : MonoBehaviour
    {
        private sealed class InstancedBatchGroup
        {
            public Mesh Mesh;
            public Material Material;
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
            float areaSqm = Mathf.Max(1f, playable.Width * playable.Height);

            for (int p = 0; p < biome.ScatterPools.Count; p++)
            {
                var pool = biome.ScatterPools[p];
                if (pool.DensityPer100Sqm <= 0.001f) continue;

                Mesh protoMesh = BuildProceduralRockPropMesh(scope, $"ScatterProp_{pool.Id}");
                Material propMat = await ResolveScatterMaterialAsync(pool, db, materials, scope);

                int targetCount = Mathf.Clamp(Mathf.RoundToInt((areaSqm / 100f) * pool.DensityPer100Sqm), 0, 4096);
                var rng = new System.Random(pool.Id.GetHashCode() ^ map.Spec.Id.GetHashCode());
                var matrices = new List<Matrix4x4>(targetCount);
                var boundsList = new List<Bounds>(targetCount);

                float minS = pool.ScaleRange != null && pool.ScaleRange.Length >= 2 ? pool.ScaleRange[0] : 0.85f;
                float maxS = pool.ScaleRange != null && pool.ScaleRange.Length >= 2 ? pool.ScaleRange[1] : 1.35f;

                for (int i = 0; i < targetCount * 2 && matrices.Count < targetCount; i++)
                {
                    float wx = Mathf.Lerp(playable.MinX, playable.MaxX, (float)rng.NextDouble());
                    float wz = Mathf.Lerp(playable.MinZ, playable.MaxZ, (float)rng.NextDouble());

                    float slope = map.Terrain.SampleSlopeDeg(wx, wz);
                    if (slope > pool.MaxSlopeDeg) continue;

                    float h = map.Terrain.SampleHeight(wx, wz);
                    float water = map.Terrain.SampleWaterLevel(wx, wz);
                    if (!float.IsNegativeInfinity(water) && (h - water) < pool.MinAboveWaterMeters) continue;

                    var cell = map.Terrain.WorldToCell(wx, wz);
                    if (string.Equals(map.Nav.GetSurfaceTag(cell.X, cell.Y), "Road", StringComparison.OrdinalIgnoreCase))
                        continue;

                    float scale = Mathf.Lerp(minS, maxS, (float)rng.NextDouble());
                    float yaw = (float)rng.NextDouble() * 360f;
                    var n = map.Terrain.SampleNormal(wx, wz);
                    Quaternion slopeRot = Quaternion.FromToRotation(Vector3.up, new Vector3(n.X, n.Y, n.Z));
                    Quaternion rot = Quaternion.Slerp(Quaternion.identity, slopeRot, Mathf.Clamp01(pool.AlignToSlope)) *
                                     Quaternion.Euler(0f, yaw, 0f);

                    var pos = new Vector3(wx, h, wz);
                    matrices.Add(Matrix4x4.TRS(pos, rot, Vector3.one * scale));
                    boundsList.Add(new Bounds(pos + Vector3.up * scale, Vector3.one * (scale * 2.5f)));
                }

                if (matrices.Count > 0)
                {
                    _groups.Add(new InstancedBatchGroup
                    {
                        Mesh = protoMesh,
                        Material = propMat,
                        AllMatrices = matrices.ToArray(),
                        InstanceBounds = boundsList.ToArray(),
                        VisibleScratch = new Matrix4x4[Math.Min(1023, matrices.Count)]
                    });
                    TotalInstanceCount += matrices.Count;
                }
            }
        }

        public void SetCullCamera(Camera cam) => _cullCamera = cam;

        private void LateUpdate()
        {
            if (_groups.Count == 0) return;
            var cam = _cullCamera != null ? _cullCamera : Camera.main;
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
                        Graphics.DrawMeshInstanced(grp.Mesh, 0, grp.Material, grp.VisibleScratch, batchCount,
                            null, ShadowCastingMode.On, receiveShadows: true);
                        batchCount = 0;
                    }
                }

                if (batchCount > 0)
                {
                    Graphics.DrawMeshInstanced(grp.Mesh, 0, grp.Material, grp.VisibleScratch, batchCount,
                        null, ShadowCastingMode.On, receiveShadows: true);
                }
            }

            LastRenderedCount = totalRendered;
        }

        private static async Task<Material> ResolveScatterMaterialAsync(
            BiomeScatterPoolSpec pool,
            ContentDatabase db,
            MaterialPool materials,
            DisposableScope scope)
        {
            if (pool.ModelIds != null && pool.ModelIds.Count > 0 &&
                db.Models.TryGetById(pool.ModelIds[0], out var mSpec) &&
                mSpec.MaterialSlots != null)
            {
                foreach (var kvp in mSpec.MaterialSlots)
                {
                    var pooled = await materials.GetOrCreateUnitMaterialAsync(kvp.Value, houseColorSlot: 0);
                    pooled.enableInstancing = true;
                    return pooled;
                }
            }

            var shader = Shader.Find(CncShaderIds.ShaderPropInstanced) ?? Shader.Find(CncShaderIds.ShaderUnitBuilding);
            var fallback = new Material(shader)
            {
                name = $"ScatterMat_{pool.Id}",
                enableInstancing = true
            };
            fallback.SetColor(CncShaderIds.BaseColor, new Color(0.42f, 0.46f, 0.40f, 1f));
            scope.Track(fallback, UnityObjectReleaser.Release);
            return fallback;
        }

        private static Mesh BuildProceduralRockPropMesh(DisposableScope scope, string name)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var shared = go.GetComponent<MeshFilter>().sharedMesh;
            var copy = Instantiate(shared);
            copy.name = name;
            UnityObjectReleaser.Release(go);
            scope.Track(copy, UnityObjectReleaser.Release);
            return copy;
        }
    }
}
