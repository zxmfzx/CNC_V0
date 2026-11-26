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

        private BattlefieldBootstrap _boot;
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private HumanInputSeat _input;
        private Camera _camera;
        private Mesh _quadMesh;
        private Material _barMat;

        private readonly Matrix4x4[] _matrices = new Matrix4x4[MaxBatch];
        private readonly float[] _fills = new float[MaxBatch];
        private readonly Vector4[] _barColors = new Vector4[MaxBatch];
        private readonly Vector4[] _bgColors = new Vector4[MaxBatch];
        private readonly Vector4[] _borderColors = new Vector4[MaxBatch];
        private MaterialPropertyBlock _mpb;

        private Color _hpHigh = new Color(0.19f, 0.88f, 0.34f, 1f);
        private Color _hpMid = new Color(0.96f, 0.78f, 0.18f, 1f);
        private Color _hpLow = new Color(0.92f, 0.21f, 0.18f, 1f);
        private Color _enemyCol = new Color(0.96f, 0.25f, 0.25f, 1f);
        private Color _selCol = new Color(0.32f, 0.86f, 1.0f, 0.96f);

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
                _barMat = new Material(shader) { name = "CNC_WorldHealthBarInstancedMat", enableInstancing = true };
                scope.Track(_barMat, UnityObjectReleaser.Release);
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
            if (_world == null || _seat == null || _input == null || _camera == null || _quadMesh == null || _barMat == null)
            {
                return;
            }

            bool enforceFog = _boot == null || _boot.EnforceLocalFogOfWar;
            float alpha = _boot != null ? Mathf.Clamp01(_boot.InterpolationAlpha) : 1f;

            Quaternion billboardRot = _camera.transform.rotation;
            Vector3 camUp = _camera.transform.up;
            Vector3 camPos = _camera.transform.position;
            Vector4 bgVec = new Vector4(0.05f, 0.06f, 0.08f, 0.86f);
            Vector4 borderVec = new Vector4(0f, 0f, 0f, 0.94f);
            Vector4 selVec = new Vector4(_selCol.r, _selCol.g, _selCol.b, _selCol.a);
            Vector4 clearBorder = new Vector4(0f, 0f, 0f, 0f);

            int count = 0;

            if (enforceFog)
            {
                var obs = _input.CachedObservation;
                if (obs?.VisibleEntities == null || obs.VisibleEntities.Count == 0) return;

                for (int i = 0; i < obs.VisibleEntities.Count; i++)
                {
                    var e = obs.VisibleEntities[i];
                    if (e.IsStaleGhost) continue;

                    Vector3 worldPos;
                    if (_world.TryGetEntity(e.EntityId, out var simEnt) && simEnt.IsAlive)
                    {
                        var prev = new Vector3(simEnt.PrevPosition.X, simEnt.PrevPosition.Y, simEnt.PrevPosition.Z);
                        var cur = new Vector3(simEnt.Position.X, simEnt.Position.Y, simEnt.Position.Z);
                        worldPos = Vector3.Lerp(prev, cur, alpha);
                    }
                    else
                    {
                        worldPos = new Vector3(e.Position.X, e.Position.Y, e.Position.Z);
                    }

                    EmitBarForEntity(ref count, e.EntityId, e.OwnerSeatId, e.IsStructure, e.Hp, e.MaxHp, worldPos,
                        billboardRot, camUp, camPos, bgVec, borderVec, selVec, clearBorder);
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

                    EmitBarForEntity(ref count, simEnt.EntityId, simEnt.OwnerSeatId, simEnt.IsStructure, simEnt.Hp, simEnt.MaxHp, worldPos,
                        billboardRot, camUp, camPos, bgVec, borderVec, selVec, clearBorder);
                }
            }

            FlushBatch(ref count);
        }

        private void EmitBarForEntity(
            ref int count,
            int entityId,
            int ownerSeatId,
            bool isStructure,
            float hp,
            float maxHp,
            Vector3 worldPos,
            Quaternion billboardRot,
            Vector3 camUp,
            Vector3 camPos,
            Vector4 bgVec,
            Vector4 borderVec,
            Vector4 selVec,
            Vector4 clearBorder)
        {
            bool selected = _input.IsEntitySelected(entityId);
            bool damaged = hp < maxHp - 0.1f;
            if (!selected && !damaged) return;

            float yOffset = isStructure ? 5.2f : 3.4f;
            Vector3 anchor = new Vector3(worldPos.x, worldPos.y + yOffset, worldPos.z);
            float dist = Vector3.Distance(camPos, anchor);
            float distScale = Mathf.Clamp(dist * 0.0115f, 0.55f, 3.6f);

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

            PushInstance(ref count, anchor, billboardRot, new Vector3(w, h, 1f), hpRatio,
                new Vector4(hpCol.r, hpCol.g, hpCol.b, 1f), bgVec, borderVec);

            if (selected)
            {
                Vector3 underPos = anchor - camUp * (h * 0.85f);
                PushInstance(ref count, underPos, billboardRot, new Vector3(w, h * 0.38f, 1f), 1f,
                    selVec, selVec, clearBorder);
            }
        }

        private void PushInstance(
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
                FlushBatch(ref count);
            }

            _matrices[count] = Matrix4x4.TRS(pos, rot, scale);
            _fills[count] = fill;
            _barColors[count] = barColor;
            _bgColors[count] = bgColor;
            _borderColors[count] = borderColor;
            count++;
        }

        private void FlushBatch(ref int count)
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
