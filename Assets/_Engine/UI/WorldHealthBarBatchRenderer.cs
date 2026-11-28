using System;
using Cnc.Core;
using Cnc.Rendering;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cnc.UI
{
    /// <summary>
    /// GPU-Instanced world-space overhead health bar &amp; selection underline renderer (zero OnGUI).
    /// Renders all visible damaged or selected units &amp; structures in 1-2 Graphics.DrawMeshInstanced batches.
    /// </summary>
    public sealed class WorldHealthBarBatchRenderer : MonoBehaviour
    {
        private const int MaxBatch = 512;

        private static readonly int FillRatioId = Shader.PropertyToID("_FillRatio");
        private static readonly int BarColorId = Shader.PropertyToID("_BarColor");
        private static readonly int BgColorId = Shader.PropertyToID("_BgColor");
        private static readonly int BorderColorId = Shader.PropertyToID("_BorderColor");
        private static readonly int ZTestId = Shader.PropertyToID("_ZTest");
        private static readonly int ZOffsetFactorId = Shader.PropertyToID("_ZOffsetFactor");
        private static readonly int ZOffsetUnitsId = Shader.PropertyToID("_ZOffsetUnits");

        private BattlefieldBootstrap _boot;
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private HumanInputSeat _input;
        private Camera _camera;
        private Mesh _quadMesh;
        private Material _barMat;
        private Material _groundRingMat;

        private readonly Matrix4x4[] _matrices = new Matrix4x4[MaxBatch];
        private readonly float[] _fills = new float[MaxBatch];
        private readonly Vector4[] _barColors = new Vector4[MaxBatch];
        private readonly Vector4[] _bgColors = new Vector4[MaxBatch];
        private readonly Vector4[] _borderColors = new Vector4[MaxBatch];

        private readonly Matrix4x4[] _ringMatrices = new Matrix4x4[MaxBatch];
        private readonly float[] _ringFills = new float[MaxBatch];
        private readonly Vector4[] _ringBarColors = new Vector4[MaxBatch];
        private readonly Vector4[] _ringBgColors = new Vector4[MaxBatch];
        private readonly Vector4[] _ringBorderColors = new Vector4[MaxBatch];
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private MaterialPropertyBlock _mpb;

        private bool IsSphereInFrustum(Vector3 center, float radius)
        {
            for (int p = 0; p < 6; p++)
            {
                if (_frustumPlanes[p].GetDistanceToPoint(center) < -radius)
                {
                    return false;
                }
            }
            return true;
        }

        private Color _hpHigh = new Color(0.19f, 0.88f, 0.34f, 1f);
        private Color _hpMid = new Color(0.96f, 0.78f, 0.18f, 1f);
        private Color _hpLow = new Color(0.92f, 0.21f, 0.18f, 1f);
        private Color _enemyCol = new Color(0.96f, 0.25f, 0.25f, 1f);

        public void Bind(
            BattlefieldBootstrap boot,
            SimulationWorld world,
            IPlayerSeat seat,
            HumanInputSeat input,
            Camera cam,
            UiThemeSpec theme,
            DisposableScope scope)
        {
            _boot = boot;
            _world = world;
            _seat = seat;
            _input = input;
            _camera = cam;
            ApplyTheme(theme);

            _mpb ??= new MaterialPropertyBlock();

            if (_quadMesh == null && scope != null)
            {
                _quadMesh = CreateUnitQuad(scope);
                var shader = Shader.Find(CncShaderIds.ShaderWorldHealthBar) ?? Shader.Find("Universal Render Pipeline/Unlit");

                // Overhead health bars: ZTest Always so bars stay legible above tall geometry
                _barMat = new Material(shader) { name = "CNC_WorldHealthBarInstancedMat", enableInstancing = true, renderQueue = 3050 };
                if (_barMat.HasProperty(ZTestId)) _barMat.SetFloat(ZTestId, (float)CompareFunction.Always);
                scope.Track(_barMat, UnityObjectReleaser.Release);

                // Ground selection rings: ZTest LEqual + depth bias so rings hug terrain & are occluded behind 3D unit/building hulls!
                _groundRingMat = new Material(shader) { name = "CNC_GroundSelectionRingInstancedMat", enableInstancing = true, renderQueue = 2990 };
                if (_groundRingMat.HasProperty(ZTestId)) _groundRingMat.SetFloat(ZTestId, (float)CompareFunction.LessEqual);
                if (_groundRingMat.HasProperty(ZOffsetFactorId)) _groundRingMat.SetFloat(ZOffsetFactorId, -2f);
                if (_groundRingMat.HasProperty(ZOffsetUnitsId)) _groundRingMat.SetFloat(ZOffsetUnitsId, -2f);
                scope.Track(_groundRingMat, UnityObjectReleaser.Release);
            }
        }

        public void Unbind()
        {
            _boot = null;
            _world = null;
            _seat = null;
            _input = null;
            _camera = null;
            _quadMesh = null;
            _barMat = null;
            _groundRingMat = null;
        }

        public void ApplyTheme(UiThemeSpec theme)
        {
            var cols = theme?.Colors;
            if (cols == null) return;
            _hpHigh = CncShaderIds.ParseHex(cols.HpHighHex, _hpHigh);
            _hpMid = CncShaderIds.ParseHex(cols.HpMidHex, _hpMid);
            _hpLow = CncShaderIds.ParseHex(cols.HpLowHex, _hpLow);
            _enemyCol = CncShaderIds.ParseHex(cols.RadarEnemyHex, _enemyCol);
        }

        private void LateUpdate()
        {
            if (_world == null || _seat == null || _input == null || _camera == null || _quadMesh == null || _barMat == null || _groundRingMat == null)
            {
                return;
            }

            bool enforceFog = _boot == null || _boot.EnforceLocalFogOfWar;
            float alpha = _boot != null ? Mathf.Clamp01(_boot.InterpolationAlpha) : 1f;

            Quaternion billboardRot = _camera.transform.rotation;
            Vector3 camPos = _camera.transform.position;
            Vector4 bgVec = new Vector4(0.05f, 0.06f, 0.08f, 0.86f);
            Vector4 borderVec = new Vector4(0f, 0f, 0f, 0.94f);
            GeometryUtility.CalculateFrustumPlanes(_camera, _frustumPlanes);

            int barCount = 0;
            int ringCount = 0;

            if (enforceFog)
            {
                var obs = _input.CachedObservation;
                if (obs?.VisibleEntities == null || obs.VisibleEntities.Count == 0) return;

                for (int i = 0; i < obs.VisibleEntities.Count; i++)
                {
                    var e = obs.VisibleEntities[i];
                    if (e.IsStaleGhost) continue;

                    Vector3 worldPos;
                    float footprintR = e.IsStructure ? 4.8f : 2.6f;
                    float yawDeg = 0f;
                    EntitySpec entSpec = null;
                    if (_world.TryGetEntity(e.EntityId, out var simEnt) && simEnt.IsAlive)
                    {
                        var prev = new Vector3(simEnt.PrevPosition.X, simEnt.PrevPosition.Y, simEnt.PrevPosition.Z);
                        var cur = new Vector3(simEnt.Position.X, simEnt.Position.Y, simEnt.Position.Z);
                        worldPos = Vector3.Lerp(prev, cur, alpha);
                        yawDeg = Mathf.LerpAngle(simEnt.PrevYawDeg, simEnt.YawDeg, alpha);
                        entSpec = simEnt.Spec;
                        if (entSpec != null && entSpec.FootprintRadiusMeters > 0.2f)
                        {
                            footprintR = entSpec.FootprintRadiusMeters;
                        }
                    }
                    else
                    {
                        worldPos = new Vector3(e.Position.X, e.Position.Y, e.Position.Z);
                    }

                    if (!IsSphereInFrustum(worldPos, e.IsStructure ? 18f : 7.5f)) continue;

                    EmitBarForEntity(ref barCount, ref ringCount, e.EntityId, e.OwnerSeatId, e.IsStructure, entSpec, footprintR, yawDeg, e.Hp, e.MaxHp, worldPos,
                        billboardRot, camPos, bgVec, borderVec);
                }
            }
            else
            {
                var ents = _world.Entities;
                for (int i = 0; i < ents.Count; i++)
                {
                    var simEnt = ents[i];
                    if (!simEnt.IsAlive) continue;
                    var prev = new Vector3(simEnt.PrevPosition.X, simEnt.PrevPosition.Y, simEnt.PrevPosition.Z);
                    var cur = new Vector3(simEnt.Position.X, simEnt.Position.Y, simEnt.Position.Z);
                    Vector3 worldPos = Vector3.Lerp(prev, cur, alpha);
                    if (!IsSphereInFrustum(worldPos, simEnt.IsStructure ? 18f : 7.5f)) continue;

                    float yawDeg = Mathf.LerpAngle(simEnt.PrevYawDeg, simEnt.YawDeg, alpha);
                    float footprintR = simEnt.Spec != null && simEnt.Spec.FootprintRadiusMeters > 0.2f
                        ? simEnt.Spec.FootprintRadiusMeters
                        : (simEnt.IsStructure ? 4.8f : 2.6f);

                    EmitBarForEntity(ref barCount, ref ringCount, simEnt.EntityId, simEnt.OwnerSeatId, simEnt.IsStructure, simEnt.Spec, footprintR, yawDeg, simEnt.Hp, simEnt.MaxHp, worldPos,
                        billboardRot, camPos, bgVec, borderVec);
                }
            }

            FlushRingBatch(ref ringCount);
            FlushBarBatch(ref barCount);
        }

        private Color ResolveSelectionFactionColor(int ownerSeatId)
        {
            if (ownerSeatId != _seat.SeatId)
            {
                return _enemyCol;
            }

            if (_world != null && _world.TryGetSeat(ownerSeatId, out var seatState) &&
                _world.Database?.HouseColors?.Slots != null)
            {
                var slots = _world.Database.HouseColors.Slots;
                for (int i = 0; i < slots.Count; i++)
                {
                    if (slots[i].Slot == seatState.HouseColorSlot)
                    {
                        Color houseCol = CncShaderIds.ParseHex(slots[i].PrimaryHex, new Color(1f, 0.76f, 0.22f, 1f));
                        // Lift slightly toward crisp luminous white-tint (Relic Essence style) so gold/blue/red stays sleek and legible over bright sand & deep water
                        return Color.Lerp(houseCol, Color.white, 0.22f);
                    }
                }
            }
            return new Color(0.98f, 0.84f, 0.36f, 1f);
        }

        private void EmitBarForEntity(
            ref int barCount,
            ref int ringCount,
            int entityId,
            int ownerSeatId,
            bool isStructure,
            EntitySpec spec,
            float footprintRadius,
            float yawDeg,
            float hp,
            float maxHp,
            Vector3 worldPos,
            Quaternion billboardRot,
            Vector3 camPos,
            Vector4 bgVec,
            Vector4 borderVec)
        {
            // 1) Ground surface elevation & terrain normal for slope-conforming rings & contact shadows
            var terrain = _world.Map?.Terrain;
            float groundY = terrain != null ? terrain.SampleHeight(worldPos.x, worldPos.z) : worldPos.y;
            float waterY = terrain != null ? terrain.SampleWaterLevel(worldPos.x, worldPos.z) : float.NegativeInfinity;
            bool onWater = !float.IsNegativeInfinity(waterY) && waterY > groundY + 0.05f;
            float surfaceY = onWater ? waterY : groundY;
            float heightAboveSurface = Mathf.Max(0f, worldPos.y - surfaceY);
            float heightAtten = Mathf.Clamp01(1f - heightAboveSurface * 0.22f);

            Vector3 surfNormal = Vector3.up;
            if (!onWater && terrain != null)
            {
                var fn = terrain.SampleNormal(worldPos.x, worldPos.z).Normalized();
                surfNormal = new Vector3(fn.X, fn.Y, fn.Z);
                if (surfNormal.sqrMagnitude < 0.01f || surfNormal.y < 0.35f) surfNormal = Vector3.up;
            }
            Quaternion slopeAlign = Quaternion.FromToRotation(Vector3.up, surfNormal);

            if (heightAtten > 0.05f)
            {
                float aoDiameter = Mathf.Clamp(footprintRadius * (isStructure ? 2.55f : 2.75f), isStructure ? 5.4f : 3.4f, isStructure ? 25.0f : 12.5f);
                float aoAlpha = (isStructure ? 0.56f : 0.44f) * heightAtten * (onWater ? 0.45f : 1.0f);
                Vector3 aoPos = new Vector3(worldPos.x, surfaceY + 0.07f, worldPos.z);
                PushRingInstance(ref ringCount, aoPos, slopeAlign * Quaternion.Euler(90f, 0f, 0f),
                    new Vector3(aoDiameter, aoDiameter, 1f), -2.0f,
                    new Vector4(0.03f, 0.045f, 0.065f, aoAlpha), bgVec, borderVec);
            }

            bool selected = _input.IsEntitySelected(entityId);
            bool hovered = !selected && _input.HoveredEntityId == entityId;
            bool damaged = hp < maxHp - 0.1f;
            if (!selected && !hovered && !damaged) return;

            if (selected || hovered)
            {
                // Relic-style faction-colored ground indicator differentiated by unit class:
                //  - Structure: footprint-matched L-shaped corner brackets (-4.0)
                //  - Air: ground-projected dashed ring (-5.0)
                //  - Vehicle / Naval: thin ring + rotating forward facing chevron (-3.0)
                //  - Infantry: minimalist thin ring (-1.0)
                bool isAir = !isStructure && string.Equals(spec?.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase);
                bool isInfantry = !isStructure && string.Equals(spec?.Category, "Infantry", StringComparison.OrdinalIgnoreCase);

                Color baseSelCol = ResolveSelectionFactionColor(ownerSeatId);
                float ringAlpha = selected ? 0.94f : 0.48f;
                if (hovered) baseSelCol = Color.Lerp(baseSelCol, Color.white, 0.30f);
                Vector4 ringCol = new Vector4(baseSelCol.r, baseSelCol.g, baseSelCol.b, ringAlpha);
                Vector4 ringBorder = new Vector4(0.02f, 0.03f, 0.05f, selected ? 0.88f : 0.48f);

                Vector3 ringPos = new Vector3(worldPos.x, surfaceY + 0.13f, worldPos.z);
                if (isStructure)
                {
                    float wm = footprintRadius * 2.15f;
                    float hm = footprintRadius * 2.15f;
                    if (spec != null)
                    {
                        SimulationWorld.GetRotatedStructureFootprintMeters(spec, yawDeg, out wm, out hm);
                        wm = Mathf.Clamp(wm * 1.12f, 4.8f, 26.0f);
                        hm = Mathf.Clamp(hm * 1.12f, 4.8f, 26.0f);
                    }
                    PushRingInstance(ref ringCount, ringPos, slopeAlign * Quaternion.Euler(90f, 0f, 0f),
                        new Vector3(wm, hm, 1f), -4.0f, ringCol, bgVec, ringBorder);
                }
                else if (isAir)
                {
                    float airDiam = Mathf.Clamp(footprintRadius * 2.85f, 3.6f, 14.0f);
                    PushRingInstance(ref ringCount, ringPos, slopeAlign * Quaternion.Euler(90f, 0f, 0f),
                        new Vector3(airDiam, airDiam, 1f), -5.0f, ringCol, bgVec, ringBorder);
                }
                else if (isInfantry)
                {
                    float infDiam = Mathf.Clamp(footprintRadius * 2.65f, 2.2f, 6.0f);
                    PushRingInstance(ref ringCount, ringPos, slopeAlign * Quaternion.Euler(90f, 0f, 0f),
                        new Vector3(infDiam, infDiam, 1f), -1.0f, ringCol, bgVec, ringBorder);
                }
                else
                {
                    // Vehicle / Naval: rotate quad with unit yaw so quad +Y (chevron) aligns cleanly with unit +Z forward!
                    float vehDiam = Mathf.Clamp(footprintRadius * 3.10f, 4.4f, 16.5f);
                    Quaternion vehRot = slopeAlign * Quaternion.Euler(0f, yawDeg, 0f) * Quaternion.Euler(90f, 0f, 0f);
                    PushRingInstance(ref ringCount, ringPos, vehRot,
                        new Vector3(vehDiam, vehDiam, 1f), -3.0f, ringCol, bgVec, ringBorder);
                }
            }

            if (!selected && !damaged) return;

            float yOffset = isStructure ? 5.2f : 3.4f;
            Vector3 anchor = new Vector3(worldPos.x, worldPos.y + yOffset, worldPos.z);
            float dist = Vector3.Distance(camPos, anchor);
            float distScale = Mathf.Clamp(dist * 0.0105f, 0.52f, 3.2f);

            float w = (isStructure ? 4.4f : 2.9f) * distScale;
            float h = 0.42f * distScale;
            float hpRatio = maxHp > 0f ? Mathf.Clamp01(hp / maxHp) : 0f;

            Color hpCol;
            if (ownerSeatId == _seat.SeatId)
            {
                hpCol = hpRatio > 0.55f
                    ? Color.Lerp(_hpMid, _hpHigh, (hpRatio - 0.55f) / 0.45f)
                    : Color.Lerp(_hpLow, _hpMid, hpRatio / 0.55f);
            }
            else
            {
                hpCol = _enemyCol;
            }

            PushBarInstance(ref barCount, anchor, billboardRot, new Vector3(w, h, 1f), hpRatio,
                new Vector4(hpCol.r, hpCol.g, hpCol.b, 1f), bgVec, borderVec);
        }

        private void PushBarInstance(
            ref int count,
            Vector3 pos,
            Quaternion rot,
            Vector3 scale,
            float fill,
            Vector4 barColor,
            Vector4 bgColor,
            Vector4 borderColor)
        {
            if (count >= MaxBatch)
            {
                FlushBarBatch(ref count);
            }

            _matrices[count] = Matrix4x4.TRS(pos, rot, scale);
            _fills[count] = fill;
            _barColors[count] = barColor;
            _bgColors[count] = bgColor;
            _borderColors[count] = borderColor;
            count++;
        }

        private void PushRingInstance(
            ref int count,
            Vector3 pos,
            Quaternion rot,
            Vector3 scale,
            float fill,
            Vector4 barColor,
            Vector4 bgColor,
            Vector4 borderColor)
        {
            if (count >= MaxBatch)
            {
                FlushRingBatch(ref count);
            }

            _ringMatrices[count] = Matrix4x4.TRS(pos, rot, scale);
            _ringFills[count] = fill;
            _ringBarColors[count] = barColor;
            _ringBgColors[count] = bgColor;
            _ringBorderColors[count] = borderColor;
            count++;
        }

        private void FlushBarBatch(ref int count)
        {
            if (count <= 0) return;
            _mpb.Clear();
            _mpb.SetFloatArray(FillRatioId, _fills);
            _mpb.SetVectorArray(BarColorId, _barColors);
            _mpb.SetVectorArray(BgColorId, _bgColors);
            _mpb.SetVectorArray(BorderColorId, _borderColors);
            Graphics.DrawMeshInstanced(_quadMesh, 0, _barMat, _matrices, count, _mpb, ShadowCastingMode.Off, receiveShadows: false);
            count = 0;
        }

        private void FlushRingBatch(ref int count)
        {
            if (count <= 0) return;
            _mpb.Clear();
            _mpb.SetFloatArray(FillRatioId, _ringFills);
            _mpb.SetVectorArray(BarColorId, _ringBarColors);
            _mpb.SetVectorArray(BgColorId, _ringBgColors);
            _mpb.SetVectorArray(BorderColorId, _ringBorderColors);
            Graphics.DrawMeshInstanced(_quadMesh, 0, _groundRingMat, _ringMatrices, count, _mpb, ShadowCastingMode.Off, receiveShadows: false);
            count = 0;
        }

        private static Mesh CreateUnitQuad(DisposableScope scope)
        {
            var mesh = new Mesh { name = "CNC_HealthBarQuad" };
            mesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3( 0.5f, -0.5f, 0f),
                new Vector3(-0.5f,  0.5f, 0f),
                new Vector3( 0.5f,  0.5f, 0f)
            };
            mesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f)
            };
            mesh.triangles = new[] { 0, 2, 1, 1, 2, 3 };
            mesh.RecalculateBounds();
            scope.Track(mesh, UnityObjectReleaser.Release);
            return mesh;
        }
    }
}
