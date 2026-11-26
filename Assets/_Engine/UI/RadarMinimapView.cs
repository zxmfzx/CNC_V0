using System;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Rendering;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    /// <summary>
    /// Enlarged UI Toolkit tactical radar minimap (296x296+ with zero top tool bar).
    /// Renders hillshaded terrain, live Fog-of-War, ore nodes, unit/structure blips, and camera frustum polygon.
    /// Supports LMB click/drag camera panning and RMB direct minimap Move/Attack-Move commands.
    /// </summary>
    public sealed class RadarMinimapView
    {
        private const int TexRes = 160;

        private readonly VisualElement _container;
        private readonly Image _image;
        private readonly Texture2D _radarTex;
        private readonly Color32[] _baseTerrainPixels = new Color32[TexRes * TexRes];
        private readonly Color32[] _framePixels = new Color32[TexRes * TexRes];

        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private HumanInputSeat _input;
        private RtsCameraController _camController;
        private UiThemeSpec _theme;
        private bool _isDraggingRadar;
        private float _nextRefreshUnscaled;

        public VisualElement Root => _container;

        public RadarMinimapView(DisposableScope scope)
        {
            _container = new VisualElement
            {
                name = "RadarContainer",
                pickingMode = PickingMode.Position
            };
            _container.style.position = Position.Relative;
            _container.style.overflow = Overflow.Hidden;

            _radarTex = new Texture2D(TexRes, TexRes, TextureFormat.RGBA32, mipChain: false, linear: false)
            {
                name = "CNC_UiToolkitRadarTex",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            scope?.Track(_radarTex, UnityObjectReleaser.Release);

            _image = new Image
            {
                name = "RadarImage",
                image = _radarTex,
                scaleMode = ScaleMode.StretchToFill,
                pickingMode = PickingMode.Position
            };
            _image.style.width = Length.Percent(100);
            _image.style.height = Length.Percent(100);
            _container.Add(_image);

            _image.RegisterCallback<PointerDownEvent>(OnPointerDown);
            _image.RegisterCallback<PointerMoveEvent>(OnPointerMove);
            _image.RegisterCallback<PointerUpEvent>(OnPointerUp);
        }

        public void Bind(SimulationWorld world, IPlayerSeat seat, HumanInputSeat input, RtsCameraController cam, UiThemeSpec theme)
        {
            _world = world;
            _seat = seat;
            _input = input;
            _camController = cam;
            _theme = theme ?? new UiThemeSpec();
            BakeTerrainBase();
            RefreshNow(enforceFog: true);
        }

        public void SetTheme(UiThemeSpec theme)
        {
            _theme = theme ?? new UiThemeSpec();
            BakeTerrainBase();
            _nextRefreshUnscaled = 0f;
        }

        public void TickRefresh(bool enforceFog)
        {
            if (_world == null || _seat == null) return;
            if (Time.unscaledTime < _nextRefreshUnscaled) return;
            _nextRefreshUnscaled = Time.unscaledTime + 0.066f; // ~15Hz smooth minimap
            RefreshNow(enforceFog);
        }

        private void BakeTerrainBase()
        {
            if (_world?.Map?.Terrain == null) return;
            var terrain = _world.Map.Terrain;
            var bounds = _world.Map.Spec.Bounds ?? new MapBoundsSpec();
            var cols = _theme?.Colors ?? new UiThemeColorsSpec();

            Color waterCol = CncShaderIds.ParseHex(cols.RadarWaterHex, new Color(0.11f, 0.25f, 0.43f));
            Color landLow = CncShaderIds.ParseHex(cols.RadarLandLowHex, new Color(0.25f, 0.36f, 0.23f));
            Color landHigh = CncShaderIds.ParseHex(cols.RadarLandHighHex, new Color(0.54f, 0.51f, 0.47f));
            Vector3 sunDir = new Vector3(0.55f, 0.65f, 0.52f).normalized;

            float halfW = bounds.WidthMeters * 0.5f;
            float halfH = bounds.HeightMeters * 0.5f;
            float elevSpan = Mathf.Max(1f, bounds.MaxElevationMeters - bounds.MinElevationMeters);

            for (int y = 0; y < TexRes; y++)
            {
                float v = (y + 0.5f) / TexRes;
                float wz = v * bounds.HeightMeters - halfH;
                for (int x = 0; x < TexRes; x++)
                {
                    float u = (x + 0.5f) / TexRes;
                    float wx = u * bounds.WidthMeters - halfW;
                    float h = terrain.SampleHeight(wx, wz);
                    float wLvl = terrain.SampleWaterLevel(wx, wz);

                    Color c;
                    if (!float.IsNegativeInfinity(wLvl) && h < wLvl)
                    {
                        float depthT = Mathf.Clamp01((wLvl - h) / 4.5f);
                        c = Color.Lerp(waterCol * 1.15f, waterCol * 0.55f, depthT);
                    }
                    else
                    {
                        float hNorm = Mathf.Clamp01((h - bounds.MinElevationMeters) / elevSpan);
                        var n = terrain.SampleNormal(wx, wz);
                        float shade = Mathf.Clamp(Vector3.Dot(new Vector3(n.X, n.Y, n.Z), sunDir) * 0.55f + 0.58f, 0.52f, 1.22f);
                        c = Color.Lerp(landLow, landHigh, hNorm) * shade;
                    }
                    c.a = 1f;
                    _baseTerrainPixels[y * TexRes + x] = c;
                }
            }
        }

        private void RefreshNow(bool enforceFog)
        {
            if (_world == null || _seat == null || _radarTex == null) return;
            var terrain = _world.Map.Terrain;
            var bounds = _world.Map.Spec.Bounds ?? new MapBoundsSpec();
            var cols = _theme?.Colors ?? new UiThemeColorsSpec();

            Color32 unexpCol = CncShaderIds.ParseHex(cols.RadarUnexploredHex, new Color(0.05f, 0.06f, 0.08f));
            float exploredDim = Mathf.Clamp(cols.RadarExploredDimMul, 0.25f, 0.85f);
            Color32 oreCol = CncShaderIds.ParseHex(cols.RadarOreHex, new Color(1.0f, 0.83f, 0.28f));
            Color32 enemyCol = CncShaderIds.ParseHex(cols.RadarEnemyHex, new Color(0.96f, 0.24f, 0.22f));
            Color32 ownCol = new Color32(56, 244, 122, 255);
            Color32 blipRim = new Color32(10, 14, 18, 255);
            Color32 frustumCol = CncShaderIds.ParseHex(cols.RadarFrustumHex, new Color(0.98f, 0.78f, 0.28f));

            var fog = _seat.FogState;
            int fgW = fog != null ? fog.GridWidth : 1;
            int fgH = fog != null ? fog.GridHeight : 1;

            // 1. Terrain + Fog-of-War layer
            for (int y = 0; y < TexRes; y++)
            {
                int fz = Mathf.Clamp((y * fgH) / TexRes, 0, fgH - 1);
                for (int x = 0; x < TexRes; x++)
                {
                    int idx = y * TexRes + x;
                    Color32 baseC = _baseTerrainPixels[idx];
                    if (!enforceFog || fog == null)
                    {
                        _framePixels[idx] = baseC;
                        continue;
                    }

                    int fx = Mathf.Clamp((x * fgW) / TexRes, 0, fgW - 1);
                    var vis = fog.GetCellVisibility(fx, fz);
                    if (vis == VisibilityState.Unexplored)
                    {
                        _framePixels[idx] = unexpCol;
                    }
                    else if (vis == VisibilityState.Explored)
                    {
                        _framePixels[idx] = new Color32(
                            (byte)(baseC.r * exploredDim),
                            (byte)(baseC.g * exploredDim),
                            (byte)(baseC.b * exploredDim),
                            255);
                    }
                    else
                    {
                        _framePixels[idx] = baseC;
                    }
                }
            }

            float halfW = bounds.WidthMeters * 0.5f;
            float halfH = bounds.HeightMeters * 0.5f;
            float invW = 1f / Mathf.Max(1f, bounds.WidthMeters);
            float invH = 1f / Mathf.Max(1f, bounds.HeightMeters);

            // 2. Resource nodes (bright gold diamond with dark contrast rim — distinct from friendly green units)
            var nodes = _world.ResourceNodes;
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].RemainingValue <= 0f) continue;
                int px = Mathf.Clamp((int)(((nodes[i].Position.X + halfW) * invW) * (TexRes - 1)), 0, TexRes - 1);
                int py = Mathf.Clamp((int)(((nodes[i].Position.Z + halfH) * invH) * (TexRes - 1)), 0, TexRes - 1);
                StampDiamondWithOutline(px, py, 3, oreCol, blipRim);
            }

            // 3. Entities (strictly Fog-filtered when enforceFog is true; full live entities in Clear LookDev mode)
            if (enforceFog)
            {
                var obs = _input?.CachedObservation;
                if (obs?.VisibleEntities != null)
                {
                    for (int i = 0; i < obs.VisibleEntities.Count; i++)
                    {
                        var e = obs.VisibleEntities[i];
                        int px = Mathf.Clamp((int)(((e.Position.X + halfW) * invW) * (TexRes - 1)), 0, TexRes - 1);
                        int py = Mathf.Clamp((int)(((e.Position.Z + halfH) * invH) * (TexRes - 1)), 0, TexRes - 1);
                        Color32 col = e.OwnerSeatId == _seat.SeatId
                            ? ownCol
                            : (e.IsStaleGhost ? new Color32(180, 120, 75, 255) : enemyCol);
                        StampDotWithOutline(px, py, e.IsStructure ? 3 : 2, col, blipRim);
                    }
                }
            }
            else
            {
                var ents = _world.Entities;
                for (int i = 0; i < ents.Count; i++)
                {
                    var e = ents[i];
                    if (!e.IsAlive) continue;
                    int px = Mathf.Clamp((int)(((e.Position.X + halfW) * invW) * (TexRes - 1)), 0, TexRes - 1);
                    int py = Mathf.Clamp((int)(((e.Position.Z + halfH) * invH) * (TexRes - 1)), 0, TexRes - 1);
                    Color32 col = e.OwnerSeatId == _seat.SeatId ? ownCol : enemyCol;
                    StampDotWithOutline(px, py, e.IsStructure ? 3 : 2, col, blipRim);
                }
            }

            // 4. Camera viewport trapezoid frustum outline (Liang-Barsky clipped so out-of-bounds edges stay straight!)
            var cam = _camController?.Camera;
            if (cam != null)
            {
                var c0 = ProjectViewportCornerToRadarUnclamped(cam, 0f, 0f, halfW, halfH, invW, invH);
                var c1 = ProjectViewportCornerToRadarUnclamped(cam, 1f, 0f, halfW, halfH, invW, invH);
                var c2 = ProjectViewportCornerToRadarUnclamped(cam, 1f, 1f, halfW, halfH, invW, invH);
                var c3 = ProjectViewportCornerToRadarUnclamped(cam, 0f, 1f, halfW, halfH, invW, invH);
                DrawClippedLine(c0, c1, frustumCol);
                DrawClippedLine(c1, c2, frustumCol);
                DrawClippedLine(c2, c3, frustumCol);
                DrawClippedLine(c3, c0, frustumCol);
            }

            _radarTex.SetPixels32(_framePixels);
            _radarTex.Apply(updateMipmaps: false, makeNoLongerReadable: false);
        }

        private Vector2 ProjectViewportCornerToRadarUnclamped(Camera cam, float vx, float vy, float halfW, float halfH, float invW, float invH)
        {
            Ray ray = cam.ViewportPointToRay(new Vector3(vx, vy, 0f));
            float planeY = _world?.Map?.Spec?.Bounds?.WaterLevelMeters ?? 5f;
            float t = Mathf.Abs(ray.direction.y) > 1e-4f ? (planeY - ray.origin.y) / ray.direction.y : 200f;
            Vector3 wp = ray.origin + ray.direction * Mathf.Clamp(t, 10f, 1600f);
            float px = ((wp.x + halfW) * invW) * (TexRes - 1);
            float py = ((wp.z + halfH) * invH) * (TexRes - 1);
            return new Vector2(px, py);
        }

        private void DrawClippedLine(Vector2 a, Vector2 b, Color32 col)
        {
            float x0 = a.x, y0 = a.y, x1 = b.x, y1 = b.y;
            float dx = x1 - x0, dy = y1 - y0;
            float t0 = 0f, t1 = 1f;
            float maxB = TexRes - 1;

            if (!ClipEdge(-dx, x0, ref t0, ref t1)) return;
            if (!ClipEdge(dx, maxB - x0, ref t0, ref t1)) return;
            if (!ClipEdge(-dy, y0, ref t0, ref t1)) return;
            if (!ClipEdge(dy, maxB - y0, ref t0, ref t1)) return;

            int cx0 = Mathf.Clamp(Mathf.RoundToInt(x0 + t0 * dx), 0, TexRes - 1);
            int cy0 = Mathf.Clamp(Mathf.RoundToInt(y0 + t0 * dy), 0, TexRes - 1);
            int cx1 = Mathf.Clamp(Mathf.RoundToInt(x0 + t1 * dx), 0, TexRes - 1);
            int cy1 = Mathf.Clamp(Mathf.RoundToInt(y0 + t1 * dy), 0, TexRes - 1);
            DrawLine(cx0, cy0, cx1, cy1, col);
        }

        private static bool ClipEdge(float p, float q, ref float t0, ref float t1)
        {
            if (Mathf.Abs(p) < 1e-6f) return q >= 0f;
            float r = q / p;
            if (p < 0f)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        private void StampDotWithOutline(int cx, int cy, int r, Color32 fill, Color32 outline)
        {
            for (int dy = -r; dy <= r; dy++)
            {
                int y = cy + dy;
                if (y < 0 || y >= TexRes) continue;
                for (int dx = -r; dx <= r; dx++)
                {
                    int x = cx + dx;
                    if (x < 0 || x >= TexRes) continue;
                    bool isBorder = Math.Abs(dx) == r || Math.Abs(dy) == r;
                    _framePixels[y * TexRes + x] = isBorder ? outline : fill;
                }
            }
        }

        private void StampDiamondWithOutline(int cx, int cy, int r, Color32 fill, Color32 outline)
        {
            for (int dy = -r; dy <= r; dy++)
            {
                int y = cy + dy;
                if (y < 0 || y >= TexRes) continue;
                for (int dx = -r; dx <= r; dx++)
                {
                    int dist = Math.Abs(dx) + Math.Abs(dy);
                    if (dist > r) continue;
                    int x = cx + dx;
                    if (x < 0 || x >= TexRes) continue;
                    _framePixels[y * TexRes + x] = (dist == r) ? outline : fill;
                }
            }
        }

        private void DrawLine(int x0, int y0, int x1, int y1, Color32 col)
        {
            int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
            int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
            int err = dx + dy;
            while (true)
            {
                if (x0 >= 0 && x0 < TexRes && y0 >= 0 && y0 < TexRes) _framePixels[y0 * TexRes + x0] = col;
                if (x0 == x1 && y0 == y1) break;
                int e2 = 2 * err;
                if (e2 >= dy) { err += dy; x0 += sx; }
                if (e2 <= dx) { err += dx; y0 += sy; }
            }
        }

        private void OnPointerDown(PointerDownEvent evt)
        {
            if (_world == null || _camController == null) return;
            Vector3 worldPos = LocalToWorldXZ(evt.localPosition);

            if (evt.button == 0)
            {
                _isDraggingRadar = true;
                _image.CapturePointer(evt.pointerId);
                _camController.FocusOn(worldPos);
                evt.StopPropagation();
            }
            else if (evt.button == 1 && _input != null && _input.SelectedEntityIds.Count > 0)
            {
                _input.IssueMoveOrAttackMoveToWorld(worldPos, attackMove: CncInputReader.IsShiftHeld || _input.IsAttackMoveArmed);
                evt.StopPropagation();
            }
        }

        private void OnPointerMove(PointerMoveEvent evt)
        {
            if (!_isDraggingRadar || _camController == null) return;
            _camController.FocusOn(LocalToWorldXZ(evt.localPosition));
            evt.StopPropagation();
        }

        private void OnPointerUp(PointerUpEvent evt)
        {
            if (_isDraggingRadar && evt.button == 0)
            {
                _isDraggingRadar = false;
                if (_image.HasPointerCapture(evt.pointerId)) _image.ReleasePointer(evt.pointerId);
                evt.StopPropagation();
            }
        }

        private Vector3 LocalToWorldXZ(Vector2 localPos)
        {
            Rect r = _image.contentRect;
            float u = Mathf.Clamp01(localPos.x / Mathf.Max(1f, r.width));
            // UI Toolkit local Y=0 is top (North = +Z), Y=height is bottom (South = -Z)
            float v = 1f - Mathf.Clamp01(localPos.y / Mathf.Max(1f, r.height));
            var b = _world.Map.Spec.Bounds ?? new MapBoundsSpec();
            float wx = (u - 0.5f) * b.WidthMeters;
            float wz = (v - 0.5f) * b.HeightMeters;
            float wy = _world.Map.Terrain.SampleHeight(wx, wz);
            return new Vector3(wx, wy, wz);
        }
    }
}
