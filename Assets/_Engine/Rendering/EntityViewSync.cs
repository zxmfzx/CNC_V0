using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cnc.Rendering
{
    /// <summary>
    /// Hybrid Tiered Visual Synchronizer supporting both classic RA3 animated GameObjects and 10,000+ unit battles:
    /// - Tier 0 (Full GameObject + UnitRigDriver): structures (doors/buildup/sell-dissolve), actively transforming units
    ///   (with zero-hitch background pre-instantiation), Nano-Cores, and the first 128 mobile units.
    /// - Tier 1 (Zero-GameObject GPU Instancing): excess mobile army units automatically batch by (ModelId, HouseSlot)
    ///   via Graphics.RenderMeshInstanced with camera frustum culling &amp; identical CNC/UnitBuildingPbr faction shading,
    ///   and promote seamlessly to Tier 0 if they begin transforming!
    /// - Zero-GameObject Projectile Instancing: all standard shells/tracers batch via Graphics.RenderMeshInstanced.
    /// </summary>
    public sealed class EntityViewSync
    {
        private const string EggUnpackModelId = "model_empire_egg_unpack";
        private const float SellDissolveDurationSec = 2.0f;
        private const int Tier0MobileUnitCap = 128;
        private const int MaxInstancesPerBatch = 1023;

        private sealed class InstancedUnitBucket
        {
            public string ModelId;
            public int HouseSlot;
            public List<ModelSubmeshBatchPart> Parts;
            public bool Loading;
            public readonly List<Matrix4x4> Matrices = new List<Matrix4x4>(256);
        }

        private readonly SimulationWorld _world;
        private readonly AssetProvider _assets;
        private readonly MaterialPool _materials;
        private readonly DataDrivenFxAndAudioSystem _fxAudio;
        private readonly DisposableScope _scope;
        private readonly Transform _root;

        private readonly Dictionary<int, (GameObject Go, UnitRigDriver Rig, string ModelId)> _entityViews =
            new Dictionary<int, (GameObject, UnitRigDriver, string)>(256);
        private readonly Dictionary<int, (GameObject Go, UnitRigDriver Rig, string ModelId)> _prebuiltTransformViews =
            new Dictionary<int, (GameObject, UnitRigDriver, string)>(8);
        private readonly HashSet<int> _pendingTransformPrebuilds = new HashSet<int>();
        private readonly Dictionary<int, int> _deployedFromEntityId = new Dictionary<int, int>(8);
        private readonly HashSet<int> _transformedAwayEntityIds = new HashSet<int>();
        private readonly HashSet<int> _soldEntityIds = new HashSet<int>();

        // Tier-1 GPU Instanced crowd buckets keyed by (modelId, houseSlot)
        private readonly Dictionary<(string ModelId, int HouseSlot), InstancedUnitBucket> _instancedBuckets =
            new Dictionary<(string, int), InstancedUnitBucket>(64);
        private readonly List<InstancedUnitBucket> _instancedBucketList = new List<InstancedUnitBucket>(64);
        private readonly Matrix4x4[] _batchUploadScratch = new Matrix4x4[MaxInstancesPerBatch];
        private readonly Plane[] _frustumPlanes = new Plane[6];

        // Zero-GameObject GPU Instanced shell/tracer projectiles
        private readonly Mesh _tracerMesh;
        private readonly Material _projectileFallbackMat;
        private readonly List<Matrix4x4> _tracerMatrices = new List<Matrix4x4>(256);
        private readonly Dictionary<int, GameObject> _wreckProjectileViews = new Dictionary<int, GameObject>(32);
        private readonly HashSet<int> _pendingWreckProjectiles = new HashSet<int>();

        private readonly List<(GameObject Go, float RemainingSec)> _dyingViews =
            new List<(GameObject, float)>(16);
        private readonly HashSet<int> _pendingSpawns = new HashSet<int>();
        private readonly HashSet<int> _aliveTier0Scratch = new HashSet<int>();
        private readonly List<int> _deadScratch = new List<int>(16);
        private readonly HashSet<int> _activeWreckScratch = new HashSet<int>();
        private readonly List<int> _deadProjScratch = new List<int>(16);
        private readonly WaterInteractionRenderer _waterInteraction;
        private readonly ScatterPoolInstancer _scatterInstancer;
        private readonly BridgeVisualController _bridgeVisuals;

        public int ActiveEntityViewCount => _entityViews.Count;
        public int LastInstancedUnitCount { get; private set; }
        public int LastInstancedProjectileCount { get; private set; }
        public int PendingSpawnCount => _pendingSpawns.Count;

        public EntityViewSync(
            SimulationWorld world,
            AssetProvider assets,
            MaterialPool materials,
            DataDrivenFxAndAudioSystem fxAudio,
            Transform parent,
            DisposableScope scope,
            WaterInteractionRenderer waterInteraction = null,
            ScatterPoolInstancer scatterInstancer = null,
            BridgeVisualController bridgeVisuals = null)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _materials = materials ?? throw new ArgumentNullException(nameof(materials));
            _fxAudio = fxAudio;
            _scope = scope ?? throw new ArgumentNullException(nameof(scope));
            _waterInteraction = waterInteraction;
            _scatterInstancer = scatterInstancer;
            _bridgeVisuals = bridgeVisuals;

            var go = new GameObject("CNC_EntityViews");
            if (parent != null) go.transform.SetParent(parent, false);
            _scope.Track(go, UnityObjectReleaser.Release);
            _root = go.transform;

            var unlit = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find(CncShaderIds.ShaderFallbackError);
            _projectileFallbackMat = new Material(unlit)
            {
                name = "CNC_ProjectileTracerInstMat",
                color = new Color(1f, 0.85f, 0.35f),
                enableInstancing = true
            };
            _scope.Track(_projectileFallbackMat, UnityObjectReleaser.Release);

            // Extract shared sphere mesh once for zero-GameObject GPU-instanced shell tracers
            var tmpSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            var tmpMf = tmpSphere.GetComponent<MeshFilter>();
            _tracerMesh = tmpMf != null ? tmpMf.sharedMesh : null;
            UnityObjectReleaser.Release(tmpSphere);
        }

        public void ConsumeSimEvents()
        {
            var events = _world.LastTickEvents;
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                var pos = new Vector3(ev.Position.X, ev.Position.Y, ev.Position.Z);
                if (ev.Kind == SimEventKind.EntitySpawned)
                {
                    if (_scatterInstancer != null && _world.TryGetEntity(ev.SourceEntityId, out var spawnedEnt) && spawnedEnt.IsStructure)
                    {
                        SimulationWorld.GetRotatedStructureFootprintMeters(spawnedEnt.Spec, spawnedEnt.YawDeg, out float wm, out float hm);
                        _scatterInstancer.OnStructurePlaced(pos, wm, hm);
                    }
                }
                else if (ev.Kind == SimEventKind.EntityDeployed)
                {
                    if (ev.SourceEntityId > 0 && ev.TargetEntityId > 0)
                    {
                        _deployedFromEntityId[ev.SourceEntityId] = ev.TargetEntityId;
                        _transformedAwayEntityIds.Add(ev.TargetEntityId);
                    }
                }
                else if (ev.Kind == SimEventKind.StructureSold)
                {
                    if (ev.SourceEntityId > 0)
                    {
                        _soldEntityIds.Add(ev.SourceEntityId);
                    }
                }
                else if (ev.Kind == SimEventKind.ProjectileImpacted)
                {
                    float blastRadius = 2.6f;
                    if (_world.Database.Weapons.TryGetById(ev.TagOrAssetId, out var impWpn) && impWpn.SplashRadiusMeters > 0.1f)
                    {
                        blastRadius = Mathf.Max(2.2f, impWpn.SplashRadiusMeters);
                    }
                    _scatterInstancer?.OnExplosionImpact(pos, blastRadius);

                    if (_waterInteraction != null && _waterInteraction.IsWaterAt(pos.x, pos.z, out float waterY))
                    {
                        var splashPos = new Vector3(pos.x, waterY + 0.05f, pos.z);
                        _fxAudio?.TriggerFx("fx_water_splash", splashPos);
                        _waterInteraction.SpawnImpactRipple(splashPos, 5.2f, 1.15f);
                    }
                    else
                    {
                        string fxId = ev.TagOrAssetId;
                        if (_world.Database.Weapons.TryGetById(ev.TagOrAssetId, out var wpn) && !string.IsNullOrEmpty(wpn.ImpactFxId))
                        {
                            fxId = wpn.ImpactFxId;
                        }
                        _fxAudio?.TriggerFx(fxId, pos);
                    }
                }
                else if (ev.Kind == SimEventKind.EnvObstacleDestroyed)
                {
                    var dir = new Vector3(ev.SecondaryPosition.X, ev.SecondaryPosition.Y, ev.SecondaryPosition.Z);
                    _scatterInstancer?.OnEnvObstacleDestroyed(ev.TargetEntityId, dir);
                    if (string.Equals(ev.TagOrAssetId, "Blast", StringComparison.OrdinalIgnoreCase))
                    {
                        _fxAudio?.TriggerFx("fx_cannon_explosion", pos);
                    }
                }
                else if (ev.Kind == SimEventKind.BridgeDestroyed)
                {
                    _bridgeVisuals?.SetBridgeDestroyed(ev.TargetEntityId, destroyed: true);
                    _fxAudio?.TriggerFx("fx_cannon_explosion", pos);
                    _fxAudio?.TriggerFx("fx_water_splash", pos);
                    _waterInteraction?.SpawnImpactRipple(pos, 9.5f, 1.65f);
                }
                else if (ev.Kind == SimEventKind.BridgeRepaired)
                {
                    _bridgeVisuals?.SetBridgeDestroyed(ev.TargetEntityId, destroyed: false);
                }
                else if (ev.Kind == SimEventKind.WeaponFired)
                {
                    if (_world.Database.Weapons.TryGetById(ev.TagOrAssetId, out var wpn))
                    {
                        if (!string.IsNullOrEmpty(wpn.FireFxId)) _fxAudio?.TriggerFx(wpn.FireFxId, pos);
                        if (!string.IsNullOrEmpty(wpn.FireAudioId)) _ = _fxAudio?.PlayAudioAsync(wpn.FireAudioId, pos);
                    }
                }
                else if (ev.Kind == SimEventKind.EntityDestroyed || ev.Kind == SimEventKind.EntityCrushed)
                {
                    if (_waterInteraction != null && _waterInteraction.IsWaterAt(pos.x, pos.z, out float waterY))
                    {
                        var splashPos = new Vector3(pos.x, waterY + 0.05f, pos.z);
                        _fxAudio?.TriggerFx("fx_water_splash", splashPos);
                        _waterInteraction.SpawnImpactRipple(splashPos, 7.0f, 1.45f);
                    }
                    string deathFx = _world.Database.GlobalRules?.DefaultDeathFxId;
                    if (!string.IsNullOrEmpty(deathFx))
                    {
                        _fxAudio?.TriggerFx(deathFx, pos);
                    }
                }
            }
        }

        public void SyncInterpolated(float alpha01, HashSet<int> visibleEntityIdsFilter = null)
        {
            float t = Mathf.Clamp01(alpha01);
            _aliveTier0Scratch.Clear();

            for (int b = 0; b < _instancedBucketList.Count; b++)
            {
                _instancedBucketList[b].Matrices.Clear();
            }

            Camera cam = Camera.main;
            bool hasFrustum = cam != null;
            if (hasFrustum)
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            }

            var entities = _world.Entities;
            int tier0MobileCount = 0;
            int instancedCount = 0;

            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive) continue;

                string desiredModelId = (e.IsTransforming && !string.IsNullOrEmpty(e.TransformModelId))
                    ? e.TransformModelId
                    : e.Spec.ModelId;

                bool forceTier0 = e.IsStructure || e.IsTransforming ||
                    _entityViews.ContainsKey(e.EntityId) ||
                    _deployedFromEntityId.ContainsKey(e.EntityId) ||
                    SimulationWorld.HasEntityTag(e.Spec, "NanoCore") ||
                    SimulationWorld.HasEntityTag(e.Spec, "MCV");

                bool useTier0 = forceTier0 || tier0MobileCount < Tier0MobileUnitCap;
                if (useTier0 && !e.IsStructure)
                {
                    tier0MobileCount++;
                }

                if (useTier0)
                {
                    _aliveTier0Scratch.Add(e.EntityId);
                    if (!_entityViews.TryGetValue(e.EntityId, out var entry))
                    {
                        if (!TryAdoptPrebuiltTransformView(e, desiredModelId, visibleEntityIdsFilter, out entry))
                        {
                            if (_pendingSpawns.Add(e.EntityId))
                            {
                                _ = SpawnEntityViewAsync(e, desiredModelId, isTransformVisual: e.IsTransforming);
                            }
                            continue;
                        }
                    }

                    if (!string.Equals(entry.ModelId, desiredModelId, StringComparison.OrdinalIgnoreCase) &&
                        _pendingSpawns.Add(e.EntityId))
                    {
                        _ = SwapEntityViewModelAsync(e, desiredModelId, isTransformVisual: e.IsTransforming);
                    }

                    bool visible = visibleEntityIdsFilter == null || visibleEntityIdsFilter.Contains(e.EntityId);
                    if (entry.Go.activeSelf != visible) entry.Go.SetActive(visible);
                    if (!visible) continue;

                    var prev = new Vector3(e.PrevPosition.X, e.PrevPosition.Y, e.PrevPosition.Z);
                    var cur = new Vector3(e.Position.X, e.Position.Y, e.Position.Z);
                    entry.Go.transform.position = Vector3.Lerp(prev, cur, t);

                    float bodyYaw = Mathf.LerpAngle(e.PrevYawDeg, e.YawDeg, t);
                    entry.Go.transform.rotation = Quaternion.Euler(0f, bodyYaw, 0f);

                    if (entry.Rig != null)
                    {
                        float turretYaw = Mathf.LerpAngle(e.PrevTurretYawDeg, e.TurretYawDeg, t);
                        bool moving = e.Velocity.LengthSquared > 0.04f;
                        bool recentlyFired = (_world.MatchTimeSec - e.LastFiredSec) < 0.65f;
                        float hpRatio = e.MaxHp > 0f ? e.Hp / e.MaxHp : 1f;
                        if (e.IsStructure)
                        {
                            entry.Rig.ApplyFactoryDoorState(e.IsFactoryDoorOpen);
                        }
                        entry.Rig.ApplyVisualState(bodyYaw, turretYaw, moving, recentlyFired, hpRatio);
                    }
                }
                else
                {
                    // Tier-1 Zero-GameObject GPU Instanced crowd path (supports 10,000+ units!)
                    if (visibleEntityIdsFilter != null && !visibleEntityIdsFilter.Contains(e.EntityId))
                    {
                        continue;
                    }

                    Vector3 interpPos = new Vector3(
                        e.PrevPosition.X + (e.Position.X - e.PrevPosition.X) * t,
                        e.PrevPosition.Y + (e.Position.Y - e.PrevPosition.Y) * t,
                        e.PrevPosition.Z + (e.Position.Z - e.PrevPosition.Z) * t);

                    if (hasFrustum && !IsSphereInFrustum(interpPos, Math.Max(3.5f, e.Spec.FootprintRadiusMeters * 2.2f)))
                    {
                        continue;
                    }

                    int houseSlot = _world.TryGetSeat(e.OwnerSeatId, out var seat) ? seat.HouseColorSlot : 0;
                    var bucket = GetOrRequestInstancedBucket(desiredModelId, houseSlot);
                    if (bucket != null && bucket.Parts != null && bucket.Parts.Count > 0)
                    {
                        float bodyYaw = Mathf.LerpAngle(e.PrevYawDeg, e.YawDeg, t);
                        bucket.Matrices.Add(Matrix4x4.TRS(interpPos, Quaternion.Euler(0f, bodyYaw, 0f), Vector3.one));
                        instancedCount++;
                    }
                }
            }

            LastInstancedUnitCount = instancedCount;
            RenderTier1InstancedBuckets();

            _deadScratch.Clear();
            foreach (var kvp in _entityViews)
            {
                if (!_aliveTier0Scratch.Contains(kvp.Key))
                {
                    if (_soldEntityIds.Remove(kvp.Key))
                    {
                        kvp.Value.Rig?.PlaySellDissolve(SellDissolveDurationSec);
                        _dyingViews.Add((kvp.Value.Go, SellDissolveDurationSec + 0.05f));
                    }
                    else if (_transformedAwayEntityIds.Remove(kvp.Key))
                    {
                        UnityObjectReleaser.Release(kvp.Value.Go);
                    }
                    else if (kvp.Value.Rig != null && kvp.Value.Rig.TryPlayDie(out float dieDur))
                    {
                        _dyingViews.Add((kvp.Value.Go, dieDur + 0.15f));
                    }
                    else
                    {
                        UnityObjectReleaser.Release(kvp.Value.Go);
                    }
                    _deadScratch.Add(kvp.Key);
                }
            }
            for (int i = 0; i < _deadScratch.Count; i++)
            {
                int deadId = _deadScratch[i];
                _entityViews.Remove(deadId);
                _pendingSpawns.Remove(deadId);
                if (_prebuiltTransformViews.TryGetValue(deadId, out var orphanedPrebuilt))
                {
                    if (orphanedPrebuilt.Go != null) UnityObjectReleaser.Release(orphanedPrebuilt.Go);
                    _prebuiltTransformViews.Remove(deadId);
                }
                _pendingTransformPrebuilds.Remove(deadId);
            }

            float frameDt = Time.deltaTime;
            for (int i = _dyingViews.Count - 1; i >= 0; i--)
            {
                var dv = _dyingViews[i];
                dv.RemainingSec -= frameDt;
                if (dv.RemainingSec <= 0f || dv.Go == null)
                {
                    if (dv.Go != null) UnityObjectReleaser.Release(dv.Go);
                    _dyingViews.RemoveAt(i);
                }
                else
                {
                    _dyingViews[i] = dv;
                }
            }

            // Sync projectiles: zero-GameObject GPU Instancing for all shells/tracers + .glb views for falling wrecks!
            _tracerMatrices.Clear();
            _activeWreckScratch.Clear();
            var projs = _world.Projectiles;
            var tracerScale = new Vector3(0.42f, 0.42f, 0.95f);

            for (int i = 0; i < projs.Count; i++)
            {
                var p = projs[i];
                if (!p.IsActive) continue;

                Vector3 pPos = new Vector3(
                    p.PrevPosition.X + (p.Position.X - p.PrevPosition.X) * t,
                    p.PrevPosition.Y + (p.Position.Y - p.PrevPosition.Y) * t,
                    p.PrevPosition.Z + (p.Position.Z - p.PrevPosition.Z) * t);

                if (string.IsNullOrEmpty(p.VisualModelId))
                {
                    if (!hasFrustum || IsSphereInFrustum(pPos, 1.5f))
                    {
                        Vector3 vel = new Vector3(p.Velocity.X, p.Velocity.Y, p.Velocity.Z);
                        Quaternion rot = vel.sqrMagnitude > 0.01f
                            ? Quaternion.LookRotation(vel.normalized, Vector3.up)
                            : Quaternion.identity;
                        _tracerMatrices.Add(Matrix4x4.TRS(pPos, rot, tracerScale));
                    }
                    continue;
                }

                _activeWreckScratch.Add(p.ProjectileId);
                if (!_wreckProjectileViews.TryGetValue(p.ProjectileId, out var pView))
                {
                    if (_world.Database.Models.TryGetById(p.VisualModelId, out var wreckModel) &&
                        _pendingWreckProjectiles.Add(p.ProjectileId))
                    {
                        _ = SpawnWreckProjectileViewAsync(p, wreckModel);
                    }
                    continue;
                }

                pView.transform.position = pPos;
                Vector3 wVel = new Vector3(p.Velocity.X, p.Velocity.Y, p.Velocity.Z);
                if (wVel.sqrMagnitude > 0.01f)
                {
                    pView.transform.rotation = Quaternion.LookRotation(wVel.normalized, Vector3.up) * Quaternion.Euler(0f, 0f, p.AgeSec * 220f);
                }
            }

            LastInstancedProjectileCount = _tracerMatrices.Count;
            RenderInstancedTracers();

            _deadProjScratch.Clear();
            foreach (var kvp in _wreckProjectileViews)
            {
                if (!_activeWreckScratch.Contains(kvp.Key))
                {
                    UnityObjectReleaser.Release(kvp.Value);
                    _deadProjScratch.Add(kvp.Key);
                }
            }
            for (int i = 0; i < _deadProjScratch.Count; i++)
            {
                _wreckProjectileViews.Remove(_deadProjScratch[i]);
                _pendingWreckProjectiles.Remove(_deadProjScratch[i]);
            }
        }

        private InstancedUnitBucket GetOrRequestInstancedBucket(string modelId, int houseSlot)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return null;
            var key = (modelId, houseSlot);
            if (_instancedBuckets.TryGetValue(key, out var bucket))
            {
                return bucket;
            }

            bucket = new InstancedUnitBucket { ModelId = modelId, HouseSlot = houseSlot, Loading = true };
            _instancedBuckets[key] = bucket;
            _instancedBucketList.Add(bucket);
            _ = LoadInstancedBucketAsync(bucket);
            return bucket;
        }

        private async System.Threading.Tasks.Task LoadInstancedBucketAsync(InstancedUnitBucket bucket)
        {
            try
            {
                if (_world.Database.Models.TryGetById(bucket.ModelId, out var spec))
                {
                    bucket.Parts = await _assets.LoadInstancedUnitPartsAsync(spec, _materials, bucket.HouseSlot);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[CNC-VIEW] LoadInstancedBucketAsync failed for '{bucket.ModelId}': {ex.Message}");
            }
            finally
            {
                bucket.Loading = false;
            }
        }

        private void RenderTier1InstancedBuckets()
        {
            for (int b = 0; b < _instancedBucketList.Count; b++)
            {
                var bucket = _instancedBucketList[b];
                int count = bucket.Matrices.Count;
                if (count == 0 || bucket.Parts == null) continue;

                for (int p = 0; p < bucket.Parts.Count; p++)
                {
                    var part = bucket.Parts[p];
                    if (part.Mesh == null || part.Material == null) continue;

                    var rp = new RenderParams(part.Material)
                    {
                        shadowCastingMode = part.CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
                        receiveShadows = part.ReceiveShadows
                    };

                    int offset = 0;
                    while (offset < count)
                    {
                        int batch = Math.Min(MaxInstancesPerBatch, count - offset);
                        for (int k = 0; k < batch; k++)
                        {
                            _batchUploadScratch[k] = bucket.Matrices[offset + k] * part.LocalMatrix;
                        }
                        Graphics.RenderMeshInstanced(rp, part.Mesh, part.SubmeshIndex, _batchUploadScratch, batch);
                        offset += batch;
                    }
                }
            }
        }

        private void RenderInstancedTracers()
        {
            int count = _tracerMatrices.Count;
            if (count == 0 || _tracerMesh == null || _projectileFallbackMat == null) return;

            var rp = new RenderParams(_projectileFallbackMat)
            {
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false
            };

            int offset = 0;
            while (offset < count)
            {
                int batch = Math.Min(MaxInstancesPerBatch, count - offset);
                for (int k = 0; k < batch; k++)
                {
                    _batchUploadScratch[k] = _tracerMatrices[offset + k];
                }
                Graphics.RenderMeshInstanced(rp, _tracerMesh, 0, _batchUploadScratch, batch);
                offset += batch;
            }
        }

        private bool IsSphereInFrustum(Vector3 center, float radius)
        {
            for (int i = 0; i < 6; i++)
            {
                if (_frustumPlanes[i].GetDistanceToPoint(center) < -radius)
                {
                    return false;
                }
            }
            return true;
        }

        private bool TryAdoptPrebuiltTransformView(
            SimEntity entity,
            string desiredModelId,
            HashSet<int> visibleEntityIdsFilter,
            out (GameObject Go, UnitRigDriver Rig, string ModelId) adopted)
        {
            adopted = default;
            if (!_deployedFromEntityId.TryGetValue(entity.EntityId, out int deployerId))
            {
                return false;
            }
            _deployedFromEntityId.Remove(entity.EntityId);

            if (!_prebuiltTransformViews.TryGetValue(deployerId, out var prebuilt))
            {
                return false;
            }
            _prebuiltTransformViews.Remove(deployerId);

            if (prebuilt.Go == null || !string.Equals(prebuilt.ModelId, desiredModelId, StringComparison.OrdinalIgnoreCase))
            {
                if (prebuilt.Go != null) UnityObjectReleaser.Release(prebuilt.Go);
                return false;
            }

            prebuilt.Go.name = $"Entity_{entity.EntityId}_{desiredModelId}";
            prebuilt.Go.transform.position = new Vector3(entity.Position.X, entity.Position.Y, entity.Position.Z);
            prebuilt.Go.transform.rotation = Quaternion.Euler(0f, entity.YawDeg, 0f);
            bool visible = visibleEntityIdsFilter == null || visibleEntityIdsFilter.Contains(entity.EntityId);
            prebuilt.Go.SetActive(visible);

            _entityViews[entity.EntityId] = prebuilt;
            adopted = prebuilt;
            return true;
        }

        private async System.Threading.Tasks.Task SwapEntityViewModelAsync(SimEntity entity, string modelId, bool isTransformVisual)
        {
            if (isTransformVisual &&
                !string.IsNullOrEmpty(entity.TransformTargetDefId) &&
                _world.Database.Entities.TryGetById(entity.TransformTargetDefId, out var targetDef) &&
                !string.IsNullOrEmpty(targetDef.ModelId) &&
                _world.Database.Models.TryGetById(targetDef.ModelId, out var targetModel) &&
                _pendingTransformPrebuilds.Add(entity.EntityId))
            {
                _ = PrebuildTransformTargetAsync(entity, targetDef, targetModel);
            }
            await SpawnEntityViewAsync(entity, modelId, isTransformVisual, replaceExisting: true);
        }

        private async System.Threading.Tasks.Task PrebuildTransformTargetAsync(
            SimEntity transformingEntity,
            EntitySpec targetDef,
            ModelSpec targetModel)
        {
            try
            {
                int houseSlot = _world.TryGetSeat(transformingEntity.OwnerSeatId, out var seat) ? seat.HouseColorSlot : 0;
                var go = await _assets.InstantiateModelAsync(
                    targetModel, _materials, houseSlot, _root, $"Prebuilt_{transformingEntity.EntityId}_{targetModel.Id}");

                if (_scope.IsDisposed || _root == null || go == null || !transformingEntity.IsAlive)
                {
                    if (go != null) UnityObjectReleaser.Release(go);
                    return;
                }

                go.transform.position = new Vector3(transformingEntity.Position.X, transformingEntity.Position.Y, transformingEntity.Position.Z);
                go.transform.rotation = Quaternion.Euler(0f, transformingEntity.YawDeg, 0f);

                var rig = go.AddComponent<UnitRigDriver>();
                var clips = _assets.GetCachedAnimationClips(targetModel.MeshUri);
                bool targetIsStruct = string.Equals(targetDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                string domain = targetDef.Locomotor?.Domain ?? "Land";
                bool isTracked = !targetIsStruct &&
                    !string.Equals(targetDef.Category, "Infantry", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase);

                rig.Bind(targetModel, clips, playBuildIntro: false, isTrackedVehicle: isTracked, useNanoUnpackRise: false);
                go.SetActive(false);

                if (_prebuiltTransformViews.TryGetValue(transformingEntity.EntityId, out var prev) && prev.Go != null)
                {
                    UnityObjectReleaser.Release(prev.Go);
                }
                _prebuiltTransformViews[transformingEntity.EntityId] = (go, rig, targetModel.Id);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[CNC-VIEW] PrebuildTransformTargetAsync failed for entity #{transformingEntity?.EntityId}: {ex.Message}");
            }
            finally
            {
                _pendingTransformPrebuilds.Remove(transformingEntity.EntityId);
            }
        }

        private async System.Threading.Tasks.Task SpawnEntityViewAsync(SimEntity entity, string modelIdOverride = null, bool isTransformVisual = false, bool replaceExisting = false)
        {
            try
            {
                string resolvedModelId = !string.IsNullOrEmpty(modelIdOverride) ? modelIdOverride : entity.Spec.ModelId;
                _world.Database.Models.TryGetById(resolvedModelId, out var modelSpec);
                int houseSlot = _world.TryGetSeat(entity.OwnerSeatId, out var seat) ? seat.HouseColorSlot : 0;

                var go = await _assets.InstantiateModelAsync(
                    modelSpec, _materials, houseSlot, _root, $"Entity_{entity.EntityId}_{resolvedModelId}");

                if (_scope.IsDisposed || _root == null || go == null || !entity.IsAlive)
                {
                    if (go != null) UnityObjectReleaser.Release(go);
                    return;
                }

                go.transform.position = new Vector3(entity.Position.X, entity.Position.Y, entity.Position.Z);
                go.transform.rotation = Quaternion.Euler(0f, entity.YawDeg, 0f);

                var rig = go.AddComponent<UnitRigDriver>();
                var clips = _assets.GetCachedAnimationClips(modelSpec?.MeshUri);
                if (isTransformVisual)
                {
                    rig.Bind(modelSpec, clips, playBuildIntro: false);
                    rig.PlayTransform(Mathf.Max(0.25f, entity.TransformDurationSec - entity.TransformElapsedSec), entity.TransformReverse);
                }
                else
                {
                    string domain = entity.Spec.Locomotor?.Domain ?? "Land";
                    bool isTrackedVehicle = !entity.IsStructure &&
                        !string.Equals(entity.Spec.Category, "Infantry", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase);
                    bool useNanoUnpackRise = entity.IsStructure &&
                        _world.MatchTimeSec > 0.5f &&
                        !string.IsNullOrWhiteSpace(entity.Spec.NanoCoreEntityId);
                    rig.Bind(modelSpec, clips, playBuildIntro: entity.IsStructure, isTrackedVehicle: isTrackedVehicle, useNanoUnpackRise: useNanoUnpackRise);

                    if (useNanoUnpackRise)
                    {
                        _ = SpawnEggUnpackScaffoldAsync(entity.Position, entity.YawDeg, houseSlot);
                    }
                }

                if (replaceExisting && _entityViews.TryGetValue(entity.EntityId, out var oldEntry) && oldEntry.Go != null)
                {
                    UnityObjectReleaser.Release(oldEntry.Go);
                }
                _entityViews[entity.EntityId] = (go, rig, resolvedModelId);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[CNC-VIEW] SpawnEntityViewAsync failed for entity #{entity?.EntityId}: {ex.Message}");
            }
            finally
            {
                _pendingSpawns.Remove(entity.EntityId);
            }
        }

        private async System.Threading.Tasks.Task SpawnEggUnpackScaffoldAsync(Float3 pos, float yawDeg, int houseSlot)
        {
            try
            {
                if (!_world.Database.Models.TryGetById(EggUnpackModelId, out var eggModel)) return;
                var go = await _assets.InstantiateModelAsync(
                    eggModel, _materials, houseSlot, _root, $"EggUnpack_{_world.WorldTick}");

                if (_scope.IsDisposed || _root == null || go == null)
                {
                    if (go != null) UnityObjectReleaser.Release(go);
                    return;
                }

                go.transform.position = new Vector3(pos.X, pos.Y, pos.Z);
                go.transform.rotation = Quaternion.Euler(0f, yawDeg, 0f);
                var rig = go.AddComponent<UnitRigDriver>();
                var clips = _assets.GetCachedAnimationClips(eggModel.MeshUri);
                rig.Bind(eggModel, clips, playBuildIntro: false);
                rig.PlayOneShotBuild(1.90f);
                _dyingViews.Add((go, 1.98f));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[CNC-VIEW] SpawnEggUnpackScaffoldAsync failed: {ex.Message}");
            }
        }

        private async System.Threading.Tasks.Task SpawnWreckProjectileViewAsync(SimProjectile p, ModelSpec wreckModel)
        {
            try
            {
                int houseSlot = _world.TryGetSeat(p.OwnerSeatId, out var seat) ? seat.HouseColorSlot : 0;
                var go = await _assets.InstantiateModelAsync(
                    wreckModel, _materials, houseSlot, _root, $"WreckProj_{p.ProjectileId}_{wreckModel.Id}");

                if (_scope.IsDisposed || _root == null || go == null || !p.IsActive)
                {
                    if (go != null) UnityObjectReleaser.Release(go);
                    return;
                }

                go.transform.position = new Vector3(p.Position.X, p.Position.Y, p.Position.Z);
                _wreckProjectileViews[p.ProjectileId] = go;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[CNC-VIEW] SpawnWreckProjectileViewAsync failed for projectile #{p?.ProjectileId}: {ex.Message}");
            }
            finally
            {
                _pendingWreckProjectiles.Remove(p.ProjectileId);
            }
        }
    }
}
