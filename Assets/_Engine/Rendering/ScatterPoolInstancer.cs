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
    /// True multi-submesh .glb GPU-instanced scatter & reactive prop renderer driven 100% by
    /// EnvironmentLayoutSolver + BiomeSpec.ScatterPools + Promenade clutter.
    /// - Tier-2 (HardBlocker / SoftBlocker): 1-to-1 bound to SimulationWorld.EnvObstacles by ObstacleId;
    ///   permanently hides on destruction, plays directional topple animation for trees, and spawns permanent stumps.
    /// - Tier-3 (VisualTopple / VisualClutter): 100% client-side zero-sim-cost reactive props (street lamps, bushes, grass);
    ///   permanently topples/flattens on vehicle drive-over, explosions, or structure foundation placement.
    /// </summary>
    public sealed class ScatterPoolInstancer : MonoBehaviour
    {
        private sealed class InstancedBatchGroup
        {
            public Mesh Mesh;
            public int SubmeshIndex;
            public Material Material;
            public Matrix4x4 LocalMatrix;
            public bool CastShadows;
            public bool ReceiveShadows;
            public Bounds[] InstanceBounds;
            public Matrix4x4[] AllMatrices;
            public bool[] AliveFlags;
            public Matrix4x4[] VisibleScratch;
        }

        private sealed class InstanceRecord
        {
            public int ObstacleId;
            public EnvPropLayerTier Tier;
            public Vector3 Position;
            public Quaternion Rotation;
            public float Scale;
            public float ReactionRadius;
            public string StumpModelId;
            public bool Alive = true;
            public List<ModelSubmeshBatchPart> Parts;
            public readonly List<(int GroupIdx, int SlotIdx)> Slots = new List<(int, int)>(2);
        }

        private sealed class ToppleAnimation
        {
            public List<ModelSubmeshBatchPart> Parts;
            public Vector3 Position;
            public Quaternion BaseRotation;
            public Vector3 FallAxis;
            public float Scale;
            public float ElapsedSec;
            public float FallDurationSec;
            public float HoldDurationSec;
        }

        private sealed class StumpBatchGroup
        {
            public List<ModelSubmeshBatchPart> Parts;
            public readonly List<Matrix4x4> Matrices = new List<Matrix4x4>(64);
            public Matrix4x4[] Scratch = new Matrix4x4[64];
        }

        private readonly List<InstancedBatchGroup> _groups = new List<InstancedBatchGroup>(32);
        private readonly List<InstanceRecord> _allRecords = new List<InstanceRecord>(1024);
        private readonly Dictionary<int, InstanceRecord> _obstacleRecords = new Dictionary<int, InstanceRecord>(256);
        private readonly List<InstanceRecord> _tier3Records = new List<InstanceRecord>(512);
        private readonly Dictionary<long, List<InstanceRecord>> _tier3Buckets = new Dictionary<long, List<InstanceRecord>>(256);
        private int _indexedTier3Count;
        private const float Tier3BucketSizeMeters = 8.0f;
        private const float InvTier3BucketSize = 1.0f / Tier3BucketSizeMeters;
        private readonly Dictionary<string, StumpBatchGroup> _stumpGroups = new Dictionary<string, StumpBatchGroup>(StringComparer.OrdinalIgnoreCase);
        private readonly List<ToppleAnimation> _activeTopples = new List<ToppleAnimation>(32);
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private Camera _cullCamera;

        public int TotalInstanceCount { get; private set; }
        public int LastRenderedCount { get; private set; }
        public int DestroyedInstanceCount { get; private set; }
        public int ActiveToppleCount => _activeTopples.Count;

        public async Task BuildFromBiomeAsync(
            BiomeSpec biome,
            LoadedMapPackage map,
            ContentDatabase db,
            AssetProvider assets,
            MaterialPool materials,
            DisposableScope scope)
        {
            _groups.Clear();
            _allRecords.Clear();
            _obstacleRecords.Clear();
            _tier3Records.Clear();
            _stumpGroups.Clear();
            _activeTopples.Clear();
            TotalInstanceCount = 0;
            DestroyedInstanceCount = 0;

            if (biome?.ScatterPools == null || biome.ScatterPools.Count == 0 || map == null)
            {
                return;
            }

            // 仅按当前主题中实际存在的 SoftBlocker 树木池预加载对应树桩模型
            var uniqueStumpIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int p = 0; p < biome.ScatterPools.Count; p++)
            {
                var pool = biome.ScatterPools[p];
                if (pool == null) continue;
                if (!string.IsNullOrWhiteSpace(pool.StumpModelId))
                {
                    uniqueStumpIds.Add(pool.StumpModelId);
                }
                else if (EnvironmentLayoutSolver.ResolvePoolTier(pool) == EnvPropLayerTier.SoftBlocker)
                {
                    uniqueStumpIds.Add("model_nature_prop_tree_stump");
                }
            }
            foreach (string stumpId in uniqueStumpIds)
            {
                if (db.Models.TryGetById(stumpId, out var stumpSpec))
                {
                    var stumpParts = await assets.LoadInstancedModelPartsAsync(stumpSpec, materials, houseColorSlot: 0);
                    if (stumpParts != null && stumpParts.Count > 0)
                    {
                        _stumpGroups[stumpId] = new StumpBatchGroup { Parts = stumpParts };
                    }
                }
            }

            // 按池预加载所有变体网格
            var poolVariants = new List<List<ModelSubmeshBatchPart>>[biome.ScatterPools.Count];
            for (int p = 0; p < biome.ScatterPools.Count; p++)
            {
                var pool = biome.ScatterPools[p];
                if (pool?.ModelIds == null || pool.ModelIds.Count == 0) continue;
                var list = new List<List<ModelSubmeshBatchPart>>(pool.ModelIds.Count);
                for (int m = 0; m < pool.ModelIds.Count; m++)
                {
                    if (!db.Models.TryGetById(pool.ModelIds[m], out var mSpec)) continue;
                    var parts = await assets.LoadInstancedModelPartsAsync(mSpec, materials, houseColorSlot: 0);
                    if (parts != null && parts.Count > 0)
                    {
                        list.Add(parts);
                    }
                }
                poolVariants[p] = list;
            }

            // 调用与 SimulationWorld 完全一致的确定性布局求解器，保证第 2 层阻挡物坐标与 ID 1:1 严格对齐
            var placements = EnvironmentLayoutSolver.SolveBiomeScatter(biome, map);

            // 按 (PoolIndex, VariantIndex) 分组构建 GPU Instancing 批次
            var bucketRecords = new Dictionary<(int PoolIdx, int VarIdx), List<InstanceRecord>>(32);
            for (int i = 0; i < placements.Count; i++)
            {
                var pl = placements[i];
                if (pl.PoolIndex < 0 || pl.PoolIndex >= poolVariants.Length) continue;
                var variants = poolVariants[pl.PoolIndex];
                if (variants == null || variants.Count == 0) continue;
                int vIdx = Math.Abs(pl.VariantIndex) % variants.Count;
                var parts = variants[vIdx];

                Vector3 pos = new Vector3(pl.Position.X, pl.Position.Y, pl.Position.Z);
                Vector3 nrm = new Vector3(pl.SurfaceNormal.X, pl.SurfaceNormal.Y, pl.SurfaceNormal.Z);
                Quaternion slopeRot = Quaternion.FromToRotation(Vector3.up, nrm.sqrMagnitude > 1e-4f ? nrm.normalized : Vector3.up);
                Quaternion rot = Quaternion.Slerp(Quaternion.identity, slopeRot, Mathf.Clamp01(pl.AlignToSlope)) * Quaternion.Euler(0f, pl.YawDeg, 0f);

                float reactR = pl.Tier == EnvPropLayerTier.VisualTopple ? 1.05f : (pl.Tier == EnvPropLayerTier.VisualClutter ? 0.75f : pl.FootprintRadiusMeters);
                var rec = new InstanceRecord
                {
                    ObstacleId = pl.ObstacleId,
                    Tier = pl.Tier,
                    Position = pos,
                    Rotation = rot,
                    Scale = pl.Scale,
                    ReactionRadius = reactR,
                    StumpModelId = pl.StumpModelId,
                    Parts = parts,
                    Alive = true
                };

                _allRecords.Add(rec);
                if (rec.ObstacleId > 0)
                {
                    _obstacleRecords[rec.ObstacleId] = rec;
                }
                else
                {
                    _tier3Records.Add(rec);
                }

                var key = (pl.PoolIndex, vIdx);
                if (!bucketRecords.TryGetValue(key, out var list))
                {
                    list = new List<InstanceRecord>(64);
                    bucketRecords[key] = list;
                }
                list.Add(rec);
            }

            foreach (var kvp in bucketRecords)
            {
                AppendBatchForRecords(kvp.Value);
            }
        }

        /// <summary>
        /// Registers additional Tier-3 reactive visual props (such as promenade street lamps) into GPU instancing
        /// so they have zero simulation/pathing cost yet topple permanently when hit by tanks, blasts, or structures.
        /// </summary>
        public async Task AddReactiveClutterPlacementsAsync(
            ModelSpec modelSpec,
            List<(Vector3 Pos, Quaternion Rot, float Scale)> transforms,
            EnvPropLayerTier tier,
            float reactionRadius,
            AssetProvider assets,
            MaterialPool materials)
        {
            if (modelSpec == null || transforms == null || transforms.Count == 0 || assets == null || materials == null)
            {
                return;
            }

            var parts = await assets.LoadInstancedModelPartsAsync(modelSpec, materials, houseColorSlot: 0);
            if (parts == null || parts.Count == 0) return;

            var recs = new List<InstanceRecord>(transforms.Count);
            for (int i = 0; i < transforms.Count; i++)
            {
                var tr = transforms[i];
                var rec = new InstanceRecord
                {
                    ObstacleId = -1,
                    Tier = tier,
                    Position = tr.Pos,
                    Rotation = tr.Rot,
                    Scale = tr.Scale,
                    ReactionRadius = Mathf.Max(0.45f, reactionRadius),
                    StumpModelId = string.Empty,
                    Parts = parts,
                    Alive = true
                };
                _allRecords.Add(rec);
                _tier3Records.Add(rec);
                recs.Add(rec);
            }

            AppendBatchForRecords(recs);
        }

        private void AppendBatchForRecords(List<InstanceRecord> recs)
        {
            if (recs == null || recs.Count == 0) return;
            var parts = recs[0].Parts;
            if (parts == null || parts.Count == 0) return;

            for (int partIdx = 0; partIdx < parts.Count; partIdx++)
            {
                var part = parts[partIdx];
                int groupIdx = _groups.Count;
                var matrices = new Matrix4x4[recs.Count];
                var boundsArr = new Bounds[recs.Count];
                var aliveArr = new bool[recs.Count];

                for (int k = 0; k < recs.Count; k++)
                {
                    var r = recs[k];
                    Matrix4x4 trs = Matrix4x4.TRS(r.Position, r.Rotation, Vector3.one * r.Scale);
                    Matrix4x4 m = trs * part.LocalMatrix;
                    matrices[k] = m;
                    boundsArr[k] = TransformBounds(part.LocalBounds, m);
                    aliveArr[k] = r.Alive;
                    r.Slots.Add((groupIdx, k));
                }

                _groups.Add(new InstancedBatchGroup
                {
                    Mesh = part.Mesh,
                    SubmeshIndex = part.SubmeshIndex,
                    Material = part.Material,
                    LocalMatrix = part.LocalMatrix,
                    CastShadows = part.CastShadows,
                    ReceiveShadows = part.ReceiveShadows,
                    AllMatrices = matrices,
                    InstanceBounds = boundsArr,
                    AliveFlags = aliveArr,
                    VisibleScratch = new Matrix4x4[Math.Min(1023, matrices.Length)]
                });
            }

            TotalInstanceCount += recs.Count;
        }

        public void OnEnvObstacleDestroyed(int obstacleId, Vector3 hitDirection)
        {
            if (!_obstacleRecords.TryGetValue(obstacleId, out var rec) || !rec.Alive)
            {
                return;
            }

            bool isTree = rec.Tier == EnvPropLayerTier.SoftBlocker;
            KillInstanceRecord(rec, hitDirection, playTopple: isTree, spawnStump: isTree);
        }

        public void OnExplosionImpact(Vector3 center, float radiusMeters)
        {
            if (_tier3Records.Count == 0 || radiusMeters <= 0.1f) return;
            float r = radiusMeters + 1.25f;
            float rSq = r * r;

            for (int i = 0; i < _tier3Records.Count; i++)
            {
                var rec = _tier3Records[i];
                if (!rec.Alive) continue;
                float dx = rec.Position.x - center.x;
                float dz = rec.Position.z - center.z;
                if (dx * dx + dz * dz > rSq) continue;

                Vector3 outDir = new Vector3(dx, 0f, dz);
                if (outDir.sqrMagnitude < 1e-4f) outDir = Vector3.forward;
                KillInstanceRecord(rec, outDir.normalized, playTopple: rec.Tier == EnvPropLayerTier.VisualTopple, spawnStump: false);
            }
        }

        public void OnStructurePlaced(Vector3 center, float widthMeters, float heightMeters)
        {
            if (_tier3Records.Count == 0) return;
            float halfW = widthMeters * 0.5f + 1.2f;
            float halfH = heightMeters * 0.5f + 1.2f;

            for (int i = 0; i < _tier3Records.Count; i++)
            {
                var rec = _tier3Records[i];
                if (!rec.Alive) continue;
                if (Mathf.Abs(rec.Position.x - center.x) <= halfW && Mathf.Abs(rec.Position.z - center.z) <= halfH)
                {
                    KillInstanceRecord(rec, Vector3.zero, playTopple: false, spawnStump: false);
                }
            }
        }

        private static long EncodeTier3BucketKey(int bx, int bz) => ((long)(uint)bx << 32) | (uint)bz;

        private void EnsureTier3SpatialIndex()
        {
            while (_indexedTier3Count < _tier3Records.Count)
            {
                var rec = _tier3Records[_indexedTier3Count++];
                int bx = Mathf.FloorToInt(rec.Position.x * InvTier3BucketSize);
                int bz = Mathf.FloorToInt(rec.Position.z * InvTier3BucketSize);
                long key = EncodeTier3BucketKey(bx, bz);
                if (!_tier3Buckets.TryGetValue(key, out var list))
                {
                    list = new List<InstanceRecord>(8);
                    _tier3Buckets[key] = list;
                }
                list.Add(rec);
            }
        }

        public void TickVehicleClutterReactions(SimulationWorld world)
        {
            if (world == null || _tier3Records.Count == 0) return;
            EnsureTier3SpatialIndex();
            var entities = world.Entities;
            for (int eIdx = 0; eIdx < entities.Count; eIdx++)
            {
                var ent = entities[eIdx];
                if (!ent.IsAlive || ent.IsStructure) continue;
                if (string.Equals(ent.Spec.Category, "Infantry", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(ent.Spec.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase)) continue;
                if (ent.Velocity.LengthSquared < 0.04f) continue;

                float vehR = Mathf.Max(1.1f, ent.Spec.FootprintRadiusMeters * 0.92f);
                int cbX = Mathf.FloorToInt(ent.Position.X * InvTier3BucketSize);
                int cbZ = Mathf.FloorToInt(ent.Position.Z * InvTier3BucketSize);
                Vector3 velDir = default;
                bool hasVelDir = false;

                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (!_tier3Buckets.TryGetValue(EncodeTier3BucketKey(cbX + dx, cbZ + dz), out var bucket))
                        {
                            continue;
                        }
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            var rec = bucket[i];
                            if (!rec.Alive) continue;
                            float rx = rec.Position.x - ent.Position.X;
                            float rz = rec.Position.z - ent.Position.Z;
                            float hitR = vehR + rec.ReactionRadius;
                            if (rx * rx + rz * rz > hitR * hitR) continue;

                            if (!hasVelDir)
                            {
                                velDir = new Vector3(ent.Velocity.X, 0f, ent.Velocity.Z).normalized;
                                hasVelDir = true;
                            }
                            KillInstanceRecord(rec, velDir, playTopple: rec.Tier == EnvPropLayerTier.VisualTopple, spawnStump: false);
                        }
                    }
                }
            }
        }

        private void KillInstanceRecord(InstanceRecord rec, Vector3 hitDir, bool playTopple, bool spawnStump)
        {
            if (rec == null || !rec.Alive) return;
            rec.Alive = false;
            DestroyedInstanceCount++;

            for (int i = 0; i < rec.Slots.Count; i++)
            {
                var (gIdx, sIdx) = rec.Slots[i];
                if (gIdx >= 0 && gIdx < _groups.Count)
                {
                    var grp = _groups[gIdx];
                    if (sIdx >= 0 && sIdx < grp.AliveFlags.Length)
                    {
                        grp.AliveFlags[sIdx] = false;
                    }
                }
            }

            if (playTopple && rec.Parts != null && rec.Parts.Count > 0 && _activeTopples.Count < 48)
            {
                Vector3 flatDir = new Vector3(hitDir.x, 0f, hitDir.z);
                if (flatDir.sqrMagnitude < 1e-4f) flatDir = Vector3.forward;
                flatDir.Normalize();
                Vector3 fallAxis = Vector3.Cross(Vector3.up, flatDir).normalized;
                if (fallAxis.sqrMagnitude < 1e-4f) fallAxis = Vector3.right;

                _activeTopples.Add(new ToppleAnimation
                {
                    Parts = rec.Parts,
                    Position = rec.Position,
                    BaseRotation = rec.Rotation,
                    FallAxis = fallAxis,
                    Scale = rec.Scale,
                    ElapsedSec = 0f,
                    FallDurationSec = rec.Tier == EnvPropLayerTier.SoftBlocker ? 0.72f : 0.48f,
                    HoldDurationSec = 0.55f
                });
            }

            if (spawnStump && !string.IsNullOrEmpty(rec.StumpModelId) &&
                _stumpGroups.TryGetValue(rec.StumpModelId, out var stumpGrp))
            {
                Matrix4x4 stumpTrs = Matrix4x4.TRS(rec.Position, rec.Rotation, Vector3.one * (rec.Scale * 0.85f));
                stumpGrp.Matrices.Add(stumpTrs);
            }
        }

        public void SetCullCamera(Camera cam) => _cullCamera = cam;

        private void LateUpdate()
        {
            UpdateToppleAnimations(Time.deltaTime);
            SubmitInstancedBatches(null);
        }

        private void UpdateToppleAnimations(float dt)
        {
            if (_activeTopples.Count == 0) return;
            float safeDt = Mathf.Clamp(dt, 0f, 0.05f);
            for (int i = _activeTopples.Count - 1; i >= 0; i--)
            {
                var anim = _activeTopples[i];
                anim.ElapsedSec += safeDt;
                float total = anim.FallDurationSec + anim.HoldDurationSec;
                if (anim.ElapsedSec >= total)
                {
                    _activeTopples.RemoveAt(i);
                }
            }
        }

        public void SubmitInstancedBatches(Camera targetCamera = null)
        {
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
                    if (!grp.AliveFlags[i]) continue;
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

            // 渲染被撞倒或炸断后永久残留的树桩批次
            foreach (var kvp in _stumpGroups)
            {
                var sg = kvp.Value;
                int count = sg.Matrices.Count;
                if (count == 0 || sg.Parts == null) continue;

                for (int p = 0; p < sg.Parts.Count; p++)
                {
                    var part = sg.Parts[p];
                    var castMode = part.CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
                    int offset = 0;
                    while (offset < count)
                    {
                        int chunk = Math.Min(1023, count - offset);
                        if (sg.Scratch.Length < chunk) sg.Scratch = new Matrix4x4[Math.Min(1023, Math.Max(chunk, sg.Scratch.Length * 2))];
                        for (int k = 0; k < chunk; k++)
                        {
                            sg.Scratch[k] = sg.Matrices[offset + k] * part.LocalMatrix;
                        }
                        Graphics.DrawMeshInstanced(part.Mesh, part.SubmeshIndex, part.Material, sg.Scratch, chunk,
                            null, castMode, part.ReceiveShadows, 0, targetCamera);
                        offset += chunk;
                        totalRendered += chunk;
                    }
                }
            }

            // 渲染正在倾倒中的树木与路灯动画（零 GameObject 分配）
            for (int i = 0; i < _activeTopples.Count; i++)
            {
                var anim = _activeTopples[i];
                float tFall = Mathf.Clamp01(anim.ElapsedSec / Mathf.Max(0.05f, anim.FallDurationSec));
                // 重力加速倾倒并在落地时微弹一下
                float angleDeg = tFall * tFall * 86f;
                if (tFall >= 1f)
                {
                    float bounceT = Mathf.Clamp01((anim.ElapsedSec - anim.FallDurationSec) / 0.18f);
                    angleDeg = 86f - Mathf.Sin(bounceT * Mathf.PI) * 5.5f;
                }
                float fadeT = anim.ElapsedSec > anim.FallDurationSec + 0.15f
                    ? Mathf.Clamp01((anim.ElapsedSec - (anim.FallDurationSec + 0.15f)) / Math.Max(0.05f, anim.HoldDurationSec - 0.15f))
                    : 0f;
                float sinkY = -fadeT * 0.85f;
                float curScale = anim.Scale * (1f - fadeT * 0.25f);

                Quaternion curRot = Quaternion.AngleAxis(angleDeg, anim.FallAxis) * anim.BaseRotation;
                Matrix4x4 trs = Matrix4x4.TRS(anim.Position + new Vector3(0f, sinkY, 0f), curRot, Vector3.one * curScale);
                for (int p = 0; p < anim.Parts.Count; p++)
                {
                    var part = anim.Parts[p];
                    Graphics.DrawMesh(part.Mesh, trs * part.LocalMatrix, part.Material, 0, targetCamera, part.SubmeshIndex, null, part.CastShadows, part.ReceiveShadows);
                }
            }

            LastRenderedCount = totalRendered;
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
    }
}
