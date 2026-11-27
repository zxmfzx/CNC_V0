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

        private readonly Dictionary<int, (GameObject Go, UnitRigDriver Rig)> _entityViews =
            new Dictionary<int, (GameObject, UnitRigDriver)>(128);
        private readonly HashSet<int> _pendingSpawns = new HashSet<int>();
        private readonly Dictionary<int, GameObject> _projectileViews = new Dictionary<int, GameObject>(64);
        private readonly HashSet<int> _pendingWreckProjectiles = new HashSet<int>();
        private readonly HashSet<int> _aliveScratch = new HashSet<int>();
        private readonly List<int> _deadScratch = new List<int>(16);
        private readonly HashSet<int> _activeProjScratch = new HashSet<int>();
        private readonly List<int> _deadProjScratch = new List<int>(16);
        private readonly Material _projectileFallbackMat;
        private readonly Material _contactShadowMat;
        private readonly Mesh _contactShadowQuadMesh;
        private readonly WaterInteractionRenderer _waterInteraction;

        public int ActiveEntityViewCount => _entityViews.Count;
        public int PendingSpawnCount => _pendingSpawns.Count;

        public EntityViewSync(
            SimulationWorld world,
            AssetProvider assets,
            MaterialPool materials,
            DataDrivenFxAndAudioSystem fxAudio,
            Transform parent,
            DisposableScope scope,
            WaterInteractionRenderer waterInteraction = null)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _materials = materials ?? throw new ArgumentNullException(nameof(materials));
            _fxAudio = fxAudio;
            _scope = scope ?? throw new ArgumentNullException(nameof(scope));
            _waterInteraction = waterInteraction;

            var go = new GameObject("CNC_EntityViews");
            if (parent != null) go.transform.SetParent(parent, false);
            _scope.Track(go, UnityObjectReleaser.Release);
            _root = go.transform;

            var unlit = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find(CncShaderIds.ShaderFallbackError);
            _projectileFallbackMat = new Material(unlit) { name = "CNC_ProjectileTracerMat", color = new Color(1f, 0.85f, 0.35f) };
            _scope.Track(_projectileFallbackMat, UnityObjectReleaser.Release);

            // Soft radial contact shadow shared by all ground units & structures (eliminates floating 3D look in 2.5D iso view).
            _contactShadowMat = CreateContactShadowMaterial(_scope);
            _contactShadowQuadMesh = CreateGroundQuadMesh(_scope);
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

                if (!_entityViews.TryGetValue(e.EntityId, out var entry))
                {
                    if (_pendingSpawns.Add(e.EntityId))
                    {
                        _ = SpawnEntityViewAsync(e);
                    }
                    continue;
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
                    bool recentlyFired = (_world.MatchTimeSec - e.LastFiredSec) < 0.35f;
                    float hpRatio = e.MaxHp > 0f ? e.Hp / e.MaxHp : 1f;
                    entry.Rig.ApplyVisualState(bodyYaw, turretYaw, moving, recentlyFired, hpRatio);
                }
            }

            _deadScratch.Clear();
            foreach (var kvp in _entityViews)
            {
                if (!_aliveScratch.Contains(kvp.Key))
                {
                    UnityObjectReleaser.Release(kvp.Value.Go);
                    _deadScratch.Add(kvp.Key);
                }
            }
            for (int i = 0; i < _deadScratch.Count; i++)
            {
                _entityViews.Remove(_deadScratch[i]);
                _pendingSpawns.Remove(_deadScratch[i]);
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

        private async System.Threading.Tasks.Task SpawnEntityViewAsync(SimEntity entity)
        {
            try
            {
                _world.Database.Models.TryGetById(entity.Spec.ModelId, out var modelSpec);
                int houseSlot = _world.TryGetSeat(entity.OwnerSeatId, out var seat) ? seat.HouseColorSlot : 0;

                var go = await _assets.InstantiateModelAsync(
                    modelSpec, _materials, houseSlot, _root, $"Entity_{entity.EntityId}_{entity.Spec.Id}");

                if (_scope.IsDisposed || _root == null || go == null || !entity.IsAlive)
                {
                    if (go != null) UnityObjectReleaser.Release(go);
                    return;
                }

                go.transform.position = new Vector3(entity.Position.X, entity.Position.Y, entity.Position.Z);
                go.transform.rotation = Quaternion.Euler(0f, entity.YawDeg, 0f);

                // Grounding contact AO shadow directly underneath hull / foundation (skip Airborne units).
                if (!string.Equals(entity.Spec.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    AttachContactShadow(go.transform, entity.Spec);
                }

                var rig = go.AddComponent<UnitRigDriver>();
                rig.Bind(modelSpec);
                _entityViews[entity.EntityId] = (go, rig);
            }
            finally
            {
                _pendingSpawns.Remove(entity.EntityId);
            }
        }

        private void AttachContactShadow(Transform parent, EntitySpec spec)
        {
            if (_contactShadowMat == null || _contactShadowQuadMesh == null || spec == null) return;
            var shadowGo = new GameObject("ContactShadow");
            shadowGo.transform.SetParent(parent, false);
            shadowGo.transform.localPosition = new Vector3(0f, 0.06f, 0f);

            float sx, sz;
            if (string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase) &&
                spec.BuildingGridSize != null && spec.BuildingGridSize.Length >= 2)
            {
                float cell = _world.Map?.Spec?.Bounds?.CellSizeMeters ?? 4f;
                sx = Mathf.Max(2.5f, spec.BuildingGridSize[0] * cell * 0.96f);
                sz = Mathf.Max(2.5f, spec.BuildingGridSize[1] * cell * 0.96f);
            }
            else
            {
                float r = Mathf.Max(0.8f, spec.FootprintRadiusMeters);
                sx = r * 2.5f;
                sz = r * 2.8f;
            }
            shadowGo.transform.localScale = new Vector3(sx, 1f, sz);

            var mf = shadowGo.AddComponent<MeshFilter>();
            mf.sharedMesh = _contactShadowQuadMesh;
            var mr = shadowGo.AddComponent<MeshRenderer>();
            mr.sharedMaterial = _contactShadowMat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }

        private static Material CreateContactShadowMaterial(DisposableScope scope)
        {
            var shader = Shader.Find("Sprites/Default");
            if (shader == null) return null;

            const int res = 64;
            var tex = new Texture2D(res, res, TextureFormat.RGBA32, mipChain: false, linear: false)
            {
                name = "CNC_ContactShadowRadial",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var px = new Color32[res * res];
            for (int y = 0; y < res; y++)
            {
                float fy = (y + 0.5f) / res * 2f - 1f;
                for (int x = 0; x < res; x++)
                {
                    float fx = (x + 0.5f) / res * 2f - 1f;
                    float r = Mathf.Sqrt(fx * fx + fy * fy);
                    float a = Mathf.Clamp01(1f - Mathf.SmoothStep(0.20f, 1.0f, r));
                    a = a * a * 0.48f;
                    px[y * res + x] = new Color32(12, 16, 22, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(px);
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            scope.Track(tex, UnityObjectReleaser.Release);

            var mat = new Material(shader)
            {
                name = "CNC_ContactShadowMat",
                mainTexture = tex,
                color = Color.white,
                renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent - 50
            };
            scope.Track(mat, UnityObjectReleaser.Release);
            return mat;
        }

        private static Mesh CreateGroundQuadMesh(DisposableScope scope)
        {
            var mesh = new Mesh { name = "CNC_ContactShadowQuad" };
            mesh.vertices = new[]
            {
                new Vector3(-0.5f, 0f, -0.5f),
                new Vector3( 0.5f, 0f, -0.5f),
                new Vector3(-0.5f, 0f,  0.5f),
                new Vector3( 0.5f, 0f,  0.5f)
            };
            mesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f)
            };
            mesh.normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up };
            mesh.triangles = new[] { 0, 2, 1, 1, 2, 3 };
            mesh.RecalculateBounds();
            scope.Track(mesh, UnityObjectReleaser.Release);
            return mesh;
        }

        private async System.Threading.Tasks.Task SpawnWreckProjectileViewAsync(SimProjectile p, ModelSpec wreckModel)
        {
            int houseSlot = _world.TryGetSeat(p.OwnerSeatId, out var seat) ? seat.HouseColorSlot : 0;
            var go = await _assets.InstantiateModelAsync(
                wreckModel, _materials, houseSlot, _root, $"WreckProj_{p.ProjectileId}_{wreckModel.Id}");

            if (_scope.IsDisposed || _root == null || go == null || !p.IsActive)
            {
                if (go != null) UnityObjectReleaser.Release(go);
                _pendingWreckProjectiles.Remove(p.ProjectileId);
                return;
            }

            go.transform.position = new Vector3(p.Position.X, p.Position.Y, p.Position.Z);
            _projectileViews[p.ProjectileId] = go;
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
