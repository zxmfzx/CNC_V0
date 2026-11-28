using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.Simulation;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Stateless visual synchronizer bridging 20Hz SimulationWorld entities &amp; ballistic projectiles
    /// to interpolated 60-240 FPS Unity GameObjects, driving UnitRigDriver (turret bones + animations)
    /// and real .glb falling wreck models while obeying Fog of War.
    /// </summary>
    public sealed class EntityViewSync
    {
        private readonly SimulationWorld _world;
        private readonly AssetProvider _assets;
        private readonly MaterialPool _materials;
        private readonly DataDrivenFxAndAudioSystem _fxAudio;
        private readonly DisposableScope _scope;
        private readonly Transform _root;

        private readonly Dictionary<int, (GameObject Go, UnitRigDriver Rig, string ModelId)> _entityViews =
            new Dictionary<int, (GameObject, UnitRigDriver, string)>(128);
        private readonly List<(GameObject Go, float RemainingSec)> _dyingViews =
            new List<(GameObject, float)>(16);
        private readonly HashSet<int> _pendingSpawns = new HashSet<int>();
        private readonly Dictionary<int, GameObject> _projectileViews = new Dictionary<int, GameObject>(64);
        private readonly HashSet<int> _pendingWreckProjectiles = new HashSet<int>();
        private readonly HashSet<int> _aliveScratch = new HashSet<int>();
        private readonly List<int> _deadScratch = new List<int>(16);
        private readonly HashSet<int> _activeProjScratch = new HashSet<int>();
        private readonly List<int> _deadProjScratch = new List<int>(16);
        private readonly Material _projectileFallbackMat;
        private readonly WaterInteractionRenderer _waterInteraction;
        private readonly ScatterPoolInstancer _scatterInstancer;
        private readonly BridgeVisualController _bridgeVisuals;

        public int ActiveEntityViewCount => _entityViews.Count;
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
            _projectileFallbackMat = new Material(unlit) { name = "CNC_ProjectileTracerMat", color = new Color(1f, 0.85f, 0.35f) };
            _scope.Track(_projectileFallbackMat, UnityObjectReleaser.Release);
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
                        SimulationWorld.GetStructureFootprintMeters(spawnedEnt.Spec, out float wm, out float hm);
                        _scatterInstancer.OnStructurePlaced(pos, wm, hm);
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
            _aliveScratch.Clear();

            var entities = _world.Entities;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive) continue;
                _aliveScratch.Add(e.EntityId);

                string desiredModelId = (e.IsTransforming && !string.IsNullOrEmpty(e.TransformModelId))
                    ? e.TransformModelId
                    : e.Spec.ModelId;

                if (!_entityViews.TryGetValue(e.EntityId, out var entry))
                {
                    if (_pendingSpawns.Add(e.EntityId))
                    {
                        _ = SpawnEntityViewAsync(e, desiredModelId, isTransformVisual: e.IsTransforming);
                    }
                    continue;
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
                    entry.Rig.ApplyVisualState(bodyYaw, turretYaw, moving, recentlyFired, hpRatio);
                }
            }

            _deadScratch.Clear();
            foreach (var kvp in _entityViews)
            {
                if (!_aliveScratch.Contains(kvp.Key))
                {
                    if (kvp.Value.Rig != null && kvp.Value.Rig.TryPlayDie(out float dieDur))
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
                _entityViews.Remove(_deadScratch[i]);
                _pendingSpawns.Remove(_deadScratch[i]);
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

            // Sync unified projectiles (shells + real .glb falling wrecks!)
            _activeProjScratch.Clear();
            var projs = _world.Projectiles;
            for (int i = 0; i < projs.Count; i++)
            {
                var p = projs[i];
                if (!p.IsActive) continue;
                _activeProjScratch.Add(p.ProjectileId);

                if (!_projectileViews.TryGetValue(p.ProjectileId, out var pView))
                {
                    if (!string.IsNullOrEmpty(p.VisualModelId) && _world.Database.Models.TryGetById(p.VisualModelId, out var wreckModel))
                    {
                        if (_pendingWreckProjectiles.Add(p.ProjectileId))
                        {
                            _ = SpawnWreckProjectileViewAsync(p, wreckModel);
                        }
                        continue;
                    }

                    pView = CreateShellTracerView(p);
                    _projectileViews[p.ProjectileId] = pView;
                }

                var prev = new Vector3(p.PrevPosition.X, p.PrevPosition.Y, p.PrevPosition.Z);
                var cur = new Vector3(p.Position.X, p.Position.Y, p.Position.Z);
                pView.transform.position = Vector3.Lerp(prev, cur, t);

                Vector3 vel = new Vector3(p.Velocity.X, p.Velocity.Y, p.Velocity.Z);
                if (vel.sqrMagnitude > 0.01f)
                {
                    Quaternion align = Quaternion.LookRotation(vel.normalized, Vector3.up);
                    if (!string.IsNullOrEmpty(p.VisualModelId))
                    {
                        // Tumble roll for falling aircraft/turret debris!
                        align *= Quaternion.Euler(0f, 0f, p.AgeSec * 220f);
                    }
                    pView.transform.rotation = align;
                }
            }

            _deadProjScratch.Clear();
            foreach (var kvp in _projectileViews)
            {
                if (!_activeProjScratch.Contains(kvp.Key))
                {
                    UnityObjectReleaser.Release(kvp.Value);
                    _deadProjScratch.Add(kvp.Key);
                }
            }
            for (int i = 0; i < _deadProjScratch.Count; i++)
            {
                _projectileViews.Remove(_deadProjScratch[i]);
                _pendingWreckProjectiles.Remove(_deadProjScratch[i]);
            }
        }

        private async System.Threading.Tasks.Task SwapEntityViewModelAsync(SimEntity entity, string modelId, bool isTransformVisual)
        {
            if (isTransformVisual && !string.IsNullOrEmpty(entity.TransformTargetDefId) &&
                _world.Database.Entities.TryGetById(entity.TransformTargetDefId, out var targetDef) &&
                !string.IsNullOrEmpty(targetDef.ModelId) &&
                _world.Database.Models.TryGetById(targetDef.ModelId, out var targetModel))
            {
                // Pre-load final GLB in background during the 2.37s/3.53s transform animation to prevent hitching on completion
                _ = _assets.PrewarmModelAsync(targetModel);
            }
            await SpawnEntityViewAsync(entity, modelId, isTransformVisual, replaceExisting: true);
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
                    // Empire Nano-Core buildings (non-ConYard structures) unpack with crisp RA3 nano-assembly rise
                    bool useNanoUnpackRise = entity.IsStructure &&
                        _world.MatchTimeSec > 0.5f &&
                        !string.IsNullOrWhiteSpace(entity.Spec.NanoCoreEntityId);
                    rig.Bind(modelSpec, clips, playBuildIntro: entity.IsStructure, isTrackedVehicle: isTrackedVehicle, useNanoUnpackRise: useNanoUnpackRise);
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
                _projectileViews[p.ProjectileId] = go;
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

        private GameObject CreateShellTracerView(SimProjectile p)
        {
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = $"Shell_{p.ProjectileId}";
            sphere.transform.SetParent(_root, false);
            sphere.transform.localScale = new Vector3(0.42f, 0.42f, 0.95f);

            if (sphere.TryGetComponent<Collider>(out var col))
            {
                UnityObjectReleaser.Release(col);
            }
            if (sphere.TryGetComponent<Renderer>(out var r))
            {
                r.sharedMaterial = _projectileFallbackMat;
            }
            return sphere;
        }
    }
}
