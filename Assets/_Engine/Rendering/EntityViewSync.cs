using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.Simulation;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Stateless visual synchronizer bridging 20Hz SimulationWorld entities &amp; ballistic projectiles
    /// to interpolated 60-240 FPS Unity GameObjects while obeying the local player's Fog of War.
    /// </summary>
    public sealed class EntityViewSync
    {
        private readonly SimulationWorld _world;
        private readonly AssetProvider _assets;
        private readonly MaterialPool _materials;
        private readonly DataDrivenFxAndAudioSystem _fxAudio;
        private readonly DisposableScope _scope;
        private readonly Transform _root;

        private readonly Dictionary<int, GameObject> _entityViews = new Dictionary<int, GameObject>(128);
        private readonly HashSet<int> _pendingSpawns = new HashSet<int>();
        private readonly Dictionary<int, GameObject> _projectileViews = new Dictionary<int, GameObject>(64);
        private readonly Material _projectileFallbackMat;

        public int ActiveEntityViewCount => _entityViews.Count;

        public EntityViewSync(
            SimulationWorld world,
            AssetProvider assets,
            MaterialPool materials,
            DataDrivenFxAndAudioSystem fxAudio,
            Transform parent,
            DisposableScope scope)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _materials = materials ?? throw new ArgumentNullException(nameof(materials));
            _fxAudio = fxAudio;
            _scope = scope ?? throw new ArgumentNullException(nameof(scope));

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
                if (ev.Kind == SimEventKind.ProjectileImpacted)
                {
                    _fxAudio?.TriggerFx(string.IsNullOrEmpty(ev.TagOrAssetId) ? "fx_cannon_explosion" : ev.TagOrAssetId, pos);
                }
                else if (ev.Kind == SimEventKind.WeaponFired)
                {
                    _ = _fxAudio?.PlayAudioAsync("sfx_cannon_fire", pos);
                }
                else if (ev.Kind == SimEventKind.EntityDestroyed)
                {
                    _fxAudio?.TriggerFx("fx_cannon_explosion", pos);
                }
            }
        }

        public void SyncInterpolated(float alpha01, HashSet<int> visibleEntityIdsFilter = null)
        {
            float t = Mathf.Clamp01(alpha01);
            var aliveSet = new HashSet<int>();

            // 1. Sync entities
            var entities = _world.Entities;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive) continue;
                aliveSet.Add(e.EntityId);

                if (!_entityViews.TryGetValue(e.EntityId, out var view))
                {
                    if (_pendingSpawns.Add(e.EntityId))
                    {
                        _ = SpawnEntityViewAsync(e);
                    }
                    continue;
                }

                bool visible = visibleEntityIdsFilter == null || visibleEntityIdsFilter.Contains(e.EntityId);
                if (view.activeSelf != visible) view.SetActive(visible);
                if (!visible) continue;

                var prev = new Vector3(e.PrevPosition.X, e.PrevPosition.Y, e.PrevPosition.Z);
                var cur = new Vector3(e.Position.X, e.Position.Y, e.Position.Z);
                view.transform.position = Vector3.Lerp(prev, cur, t);
                view.transform.rotation = Quaternion.Slerp(
                    Quaternion.Euler(0f, e.PrevYawDeg, 0f),
                    Quaternion.Euler(0f, e.YawDeg, 0f),
                    t);
            }

            // Destroy views for dead entities
            var deadIds = new List<int>();
            foreach (var kvp in _entityViews)
            {
                if (!aliveSet.Contains(kvp.Key))
                {
                    UnityObjectReleaser.Release(kvp.Value);
                    deadIds.Add(kvp.Key);
                }
            }
            for (int i = 0; i < deadIds.Count; i++)
            {
                _entityViews.Remove(deadIds[i]);
                _pendingSpawns.Remove(deadIds[i]);
            }

            // 2. Sync unified projectiles (shells + falling aircraft wrecks)
            var activeProjIds = new HashSet<int>();
            var projs = _world.Projectiles;
            for (int i = 0; i < projs.Count; i++)
            {
                var p = projs[i];
                if (!p.IsActive) continue;
                activeProjIds.Add(p.ProjectileId);

                if (!_projectileViews.TryGetValue(p.ProjectileId, out var pView))
                {
                    pView = CreateProjectileView(p);
                    _projectileViews[p.ProjectileId] = pView;
                }

                var prev = new Vector3(p.PrevPosition.X, p.PrevPosition.Y, p.PrevPosition.Z);
                var cur = new Vector3(p.Position.X, p.Position.Y, p.Position.Z);
                pView.transform.position = Vector3.Lerp(prev, cur, t);
            }

            var deadProjIds = new List<int>();
            foreach (var kvp in _projectileViews)
            {
                if (!activeProjIds.Contains(kvp.Key))
                {
                    UnityObjectReleaser.Release(kvp.Value);
                    deadProjIds.Add(kvp.Key);
                }
            }
            for (int i = 0; i < deadProjIds.Count; i++)
            {
                _projectileViews.Remove(deadProjIds[i]);
            }
        }

        private async System.Threading.Tasks.Task SpawnEntityViewAsync(SimEntity entity)
        {
            _world.Database.Models.TryGetById(entity.Spec.ModelId, out var modelSpec);
            int houseSlot = _world.TryGetSeat(entity.OwnerSeatId, out var seat) ? seat.HouseColorSlot : 0;

            var go = await _assets.InstantiateModelAsync(
                modelSpec, _materials, houseSlot, _root, $"Entity_{entity.EntityId}_{entity.Spec.Id}");

            if (!entity.IsAlive)
            {
                UnityObjectReleaser.Release(go);
                _pendingSpawns.Remove(entity.EntityId);
                return;
            }

            go.transform.position = new Vector3(entity.Position.X, entity.Position.Y, entity.Position.Z);
            go.transform.rotation = Quaternion.Euler(0f, entity.YawDeg, 0f);
            _entityViews[entity.EntityId] = go;
        }

        private GameObject CreateProjectileView(SimProjectile p)
        {
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = $"Projectile_{p.ProjectileId}";
            sphere.transform.SetParent(_root, false);
            sphere.transform.localScale = string.IsNullOrEmpty(p.VisualModelId)
                ? new Vector3(0.45f, 0.45f, 0.9f)
                : new Vector3(1.8f, 1.2f, 2.2f);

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
