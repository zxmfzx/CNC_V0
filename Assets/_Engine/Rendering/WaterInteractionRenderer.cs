using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cnc.Rendering
{
    /// <summary>
    /// GPU-instanced reflection-free water surface interactions:
    /// - Moving ship / amphibious / wading V-wakes & stern wash
    /// - Stationary floating concentric ripples
    /// - Expanding shockwave rings when shells or falling wrecks hit water
    /// </summary>
    public sealed class WaterInteractionRenderer
    {
        private struct ImpactRipple
        {
            public Vector3 Position;
            public float RadiusMeters;
            public float AgeSec;
            public float DurationSec;
            public float Seed;
        }

        private const int MaxBatchInstances = 1023;
        private const int MaxImpactRipples = 96;

        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int RippleParamsId = Shader.PropertyToID("_RippleParams");

        private readonly SimulationWorld _world;
        private readonly ITerrainSampler _terrain;
        private readonly DisposableScope _scope;
        private readonly Mesh _quadMesh;
        private readonly Material _rippleMat;
        private readonly MaterialPropertyBlock _mpb;

        private readonly Matrix4x4[] _matrices = new Matrix4x4[MaxBatchInstances];
        private readonly Vector4[] _colors = new Vector4[MaxBatchInstances];
        private readonly Vector4[] _rippleParams = new Vector4[MaxBatchInstances];

        private readonly ImpactRipple[] _impacts = new ImpactRipple[MaxImpactRipples];
        private int _impactCount;
        private float _trailEmitAccumulator;

        public WaterInteractionRenderer(SimulationWorld world, DisposableScope scope)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _terrain = world.Map?.Terrain;
            _scope = scope ?? throw new ArgumentNullException(nameof(scope));
            _mpb = new MaterialPropertyBlock();

            _quadMesh = CreateUnitQuadMesh(scope);
            var shader = Shader.Find(CncShaderIds.ShaderWaterRipple);
            if (shader != null)
            {
                _rippleMat = new Material(shader)
                {
                    name = "CNC_WaterRippleInstancedMat",
                    enableInstancing = true
                };
                scope.Track(_rippleMat, UnityObjectReleaser.Release);
            }
        }

        public bool IsWaterAt(float worldX, float worldZ, out float waterY)
        {
            if (_terrain == null)
            {
                waterY = 0f;
                return false;
            }
            waterY = _terrain.SampleWaterLevel(worldX, worldZ);
            return _terrain.SampleWaterDepth(worldX, worldZ) > 0.15f;
        }

        public void SpawnImpactRipple(Vector3 worldPos, float radiusMeters = 4.5f, float durationSec = 1.05f)
        {
            if (_terrain == null) return;
            if (!IsWaterAt(worldPos.x, worldPos.z, out float waterY)) return;

            var item = new ImpactRipple
            {
                Position = new Vector3(worldPos.x, waterY + 0.055f, worldPos.z),
                RadiusMeters = Mathf.Max(2.2f, radiusMeters),
                AgeSec = 0f,
                DurationSec = Mathf.Max(0.35f, durationSec),
                Seed = (Mathf.Abs(worldPos.x * 0.13f + worldPos.z * 0.29f) % 1f)
            };

            if (_impactCount < MaxImpactRipples)
            {
                _impacts[_impactCount++] = item;
            }
            else
            {
                // Replace oldest active slot
                int oldestIdx = 0;
                float oldestRatio = -1f;
                for (int i = 0; i < _impactCount; i++)
                {
                    float ratio = _impacts[i].AgeSec / _impacts[i].DurationSec;
                    if (ratio > oldestRatio)
                    {
                        oldestRatio = ratio;
                        oldestIdx = i;
                    }
                }
                _impacts[oldestIdx] = item;
            }
        }

        public void RenderFrame(float dt, float interpolationAlpha, HashSet<int> visibleEntityIds)
        {
            if (_terrain == null || _quadMesh == null || _rippleMat == null) return;

            float safeDt = Mathf.Clamp(dt, 0f, 0.1f);
            _trailEmitAccumulator += safeDt;
            bool emitWakeTrail = _trailEmitAccumulator >= 0.30f;
            if (emitWakeTrail) _trailEmitAccumulator %= 0.30f;

            // Advance active impact/trail ripples
            for (int i = _impactCount - 1; i >= 0; i--)
            {
                _impacts[i].AgeSec += safeDt;
                if (_impacts[i].AgeSec >= _impacts[i].DurationSec)
                {
                    _impacts[i] = _impacts[--_impactCount];
                }
            }

            int count = 0;
            float alpha = Mathf.Clamp01(interpolationAlpha);
            float now = Time.time;

            // 1. Live ships / amphibious / wading units on water
            var entities = _world.Entities;
            for (int i = 0; i < entities.Count && count < MaxBatchInstances; i++)
            {
                var ent = entities[i];
                if (!ent.IsAlive || ent.IsStructure) continue;
                if (string.Equals(ent.Spec?.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase)) continue;
                if (visibleEntityIds != null && !visibleEntityIds.Contains(ent.EntityId)) continue;

                float px = Mathf.Lerp(ent.PrevPosition.X, ent.Position.X, alpha);
                float pz = Mathf.Lerp(ent.PrevPosition.Z, ent.Position.Z, alpha);
                if (!IsWaterAt(px, pz, out float waterY)) continue;

                float vx = ent.Velocity.X;
                float vz = ent.Velocity.Z;
                float speed = Mathf.Sqrt(vx * vx + vz * vz);
                float r = Mathf.Max(1.1f, ent.Spec?.FootprintRadiusMeters ?? 1.8f);
                float seed = (ent.EntityId * 0.371f) % 1f;

                if (speed > 0.45f)
                {
                    float yaw = speed > 0.7f
                        ? Mathf.Atan2(vx, vz) * Mathf.Rad2Deg
                        : Mathf.LerpAngle(ent.PrevYawDeg, ent.YawDeg, alpha);

                    Quaternion rot = Quaternion.Euler(0f, yaw, 0f);
                    Vector3 fwd = rot * Vector3.forward;
                    Vector3 wakePos = new Vector3(px, waterY + 0.045f, pz) - fwd * (r * 0.85f);
                    Vector3 wakeScale = new Vector3(r * 4.4f, 1f, r * 5.8f);

                    float wakeAlpha = Mathf.Clamp(0.45f + speed * 0.035f, 0.48f, 0.80f);
                    _matrices[count] = Matrix4x4.TRS(wakePos, rot, wakeScale);
                    _colors[count] = new Vector4(0.90f, 0.97f, 1.0f, wakeAlpha);
                    _rippleParams[count] = new Vector4(1f, (now * 0.9f + seed) % 1f, 0.075f, seed);
                    count++;

                    if (emitWakeTrail)
                    {
                        Vector3 sternPos = new Vector3(px, waterY + 0.04f, pz) - fwd * (r * 1.15f);
                        SpawnImpactRipple(sternPos, r * 2.2f, 0.95f);
                    }
                }
                else
                {
                    float idleSize = r * 2.9f;
                    _matrices[count] = Matrix4x4.TRS(
                        new Vector3(px, waterY + 0.04f, pz),
                        Quaternion.identity,
                        new Vector3(idleSize, 1f, idleSize));
                    _colors[count] = new Vector4(0.84f, 0.94f, 1.0f, 0.34f);
                    _rippleParams[count] = new Vector4(0f, (now * 0.42f + seed) % 1f, 0.065f, seed);
                    count++;
                }
            }

            // 2. Expanding water splashes & stern wake rings
            for (int i = 0; i < _impactCount && count < MaxBatchInstances; i++)
            {
                ref readonly var imp = ref _impacts[i];
                float phase = Mathf.Clamp01(imp.AgeSec / imp.DurationSec);
                float d = imp.RadiusMeters * 2.0f;
                _matrices[count] = Matrix4x4.TRS(
                    imp.Position,
                    Quaternion.identity,
                    new Vector3(d, 1f, d));
                _colors[count] = new Vector4(0.94f, 0.98f, 1.0f, 0.78f);
                _rippleParams[count] = new Vector4(2f, phase, 0.065f, imp.Seed);
                count++;
            }

            if (count == 0) return;

            _mpb.Clear();
            _mpb.SetVectorArray(ColorId, _colors);
            _mpb.SetVectorArray(RippleParamsId, _rippleParams);

            Graphics.DrawMeshInstanced(
                _quadMesh,
                0,
                _rippleMat,
                _matrices,
                count,
                _mpb,
                ShadowCastingMode.Off,
                receiveShadows: false);
        }

        private static Mesh CreateUnitQuadMesh(DisposableScope scope)
        {
            var mesh = new Mesh { name = "CNC_WaterRippleQuad" };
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
    }
}
