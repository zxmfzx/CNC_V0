using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cnc.Rendering
{
    public enum CncSidebarTab
    {
        Buildings = 0,
        Defenses = 1,
        Infantry = 2,
        Vehicles = 3,
        Aircraft = 4,
        Naval = 5
    }

    /// <summary>
    /// Classic Command &amp; Conquer / Red Alert Right-Hand Tactical Command Sidebar.
    /// 100% data-driven from ContentDatabase.Entities + LoadedMapPackage + IPlayerSeat.
    /// Contains:
    ///   - Faction header, Funds readout, and classic vertical Power bar
    ///   - Interactive live Radar / Minimap (terrain + Fog of War + blips + click-to-jump camera)
    ///   - 6 classic CNC category tabs (Buildings, Defenses, Infantry, Vehicles, Aircraft, Naval)
    ///   - 2-column build/production cards with live queue badges &amp; progress bars
    ///   - Context-sensitive Selection &amp; Command Card (Attack-Move, Stop, Deploy/Pack/Ability F, Force-Attack)
    /// </summary>
    public sealed class CncClassicSidebar : MonoBehaviour
    {
        public const float ReferenceWidth = 340f;
        private const int RadarResolution = 96;

        private static readonly string[] TabLabels = { "Bld", "Def", "Inf", "Veh", "Air", "Nav" };

        private BattlefieldBootstrap _boot;
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private HumanInputSeat _humanInput;
        private RtsCameraController _camera;
        private DisposableScope _scope;

        private CncSidebarTab _activeTab = CncSidebarTab.Buildings;
        private readonly List<EntitySpec>[] _tabEntities = new List<EntitySpec>[6];
        private Vector2 _catalogScroll;

        // Reusable textures & styles (0 per-frame allocations)
        private Texture2D _pixel;
        private Texture2D _radarTex;
        private Color32[] _radarBasePixels;
        private Color32[] _radarFramePixels;
        private float _nextRadarRefreshTime;
        private bool _radarDragging;
        private bool _escMenuOpen;

        private GUIStyle _headerStyle;
        private GUIStyle _fundsStyle;
        private GUIStyle _smallLabelStyle;
        private GUIStyle _cardTitleStyle;
        private GUIStyle _cardCostStyle;
        private GUIStyle _feedbackStyle;
        private bool _stylesBuilt;

        private Color _factionAccent = new Color(0.22f, 0.56f, 0.96f, 1f);
        private string _factionDisplayName = "Commander";

        public void Bind(
            BattlefieldBootstrap boot,
            SimulationWorld world,
            IPlayerSeat seat,
            HumanInputSeat humanInput,
            RtsCameraController cameraController,
            DisposableScope scope)
        {
            _boot = boot;
            _world = world;
            _seat = seat;
            _humanInput = humanInput;
            _camera = cameraController;
            _scope = scope;

            for (int i = 0; i < _tabEntities.Length; i++)
            {
                _tabEntities[i] ??= new List<EntitySpec>(8);
            }

            if (_pixel == null && _scope != null)
            {
                _pixel = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _pixel.SetPixel(0, 0, Color.white);
                _pixel.Apply(false, true);
                _scope.Track(_pixel, UnityObjectReleaser.Release);
            }

            RebuildCatalog();
            BakeRadarTerrainBase();
        }

        public void RebuildCatalog()
        {
            if (_world?.Database == null || _seat == null) return;

            for (int i = 0; i < _tabEntities.Length; i++)
            {
                _tabEntities[i]?.Clear();
            }

            // Resolve faction display name & accent color from ContentDatabase (zero hardcoding!)
            if (_world.Database.Factions.TryGetById(_seat.FactionId, out var faction))
            {
                _factionDisplayName = string.IsNullOrWhiteSpace(faction.DisplayName) ? faction.Id : faction.DisplayName;
            }
            else
            {
                _factionDisplayName = _seat.FactionId ?? "Commander";
            }

            var palette = _world.Database.HouseColors?.Slots;
            if (palette != null)
            {
                for (int i = 0; i < palette.Count; i++)
                {
                    if (palette[i].Slot == _seat.HouseColorSlot)
                    {
                        _factionAccent = CncShaderIds.ParseHex(palette[i].PrimaryHex, _factionAccent);
                        break;
                    }
                }
            }

            var entities = _world.Database.Entities;
            for (int i = 0; i < entities.Count; i++)
            {
                var spec = entities[i];
                if (!string.IsNullOrEmpty(spec.FactionId) &&
                    !string.Equals(spec.FactionId, _seat.FactionId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var tab = ClassifyTab(spec);
                _tabEntities[(int)tab].Add(spec);
            }

            // Default to first non-empty tab
            if (_tabEntities[(int)_activeTab].Count == 0)
            {
                for (int i = 0; i < _tabEntities.Length; i++)
                {
                    if (_tabEntities[i].Count > 0)
                    {
                        _activeTab = (CncSidebarTab)i;
                        break;
                    }
                }
            }
        }

        private static CncSidebarTab ClassifyTab(EntitySpec spec)
        {
            string cat = spec.Category ?? string.Empty;
            string domain = spec.Locomotor?.Domain ?? string.Empty;

            if (string.Equals(cat, "Structure", StringComparison.OrdinalIgnoreCase))
            {
                if (spec.Tags != null)
                {
                    for (int i = 0; i < spec.Tags.Count; i++)
                    {
                        if (string.Equals(spec.Tags[i], "Defense", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(spec.Tags[i], "Turret", StringComparison.OrdinalIgnoreCase))
                        {
                            return CncSidebarTab.Defenses;
                        }
                    }
                }
                return CncSidebarTab.Buildings;
            }

            if (string.Equals(cat, "Infantry", StringComparison.OrdinalIgnoreCase))
                return CncSidebarTab.Infantry;

            if (string.Equals(cat, "Aircraft", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                return CncSidebarTab.Aircraft;

            if (string.Equals(cat, "Naval", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase))
                return CncSidebarTab.Naval;

            return CncSidebarTab.Vehicles;
        }

        private void BakeRadarTerrainBase()
        {
            if (_world?.Map?.Terrain == null || _scope == null) return;

            if (_radarTex == null)
            {
                _radarTex = new Texture2D(RadarResolution, RadarResolution, TextureFormat.RGBA32, false)
                {
                    name = "CNC_SidebarRadarTex",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Point
                };
                _scope.Track(_radarTex, UnityObjectReleaser.Release);
            }

            _radarBasePixels = new Color32[RadarResolution * RadarResolution];
            _radarFramePixels = new Color32[RadarResolution * RadarResolution];

            var terrain = _world.Map.Terrain;
            var bounds = terrain.PlayableBounds;
            float sizeX = Mathf.Max(1f, bounds.MaxX - bounds.MinX);
            float sizeZ = Mathf.Max(1f, bounds.MaxZ - bounds.MinZ);

            for (int y = 0; y < RadarResolution; y++)
            {
                float vz = (y + 0.5f) / RadarResolution;
                float wz = bounds.MinZ + vz * sizeZ;
                for (int x = 0; x < RadarResolution; x++)
                {
                    float vx = (x + 0.5f) / RadarResolution;
                    float wx = bounds.MinX + vx * sizeX;

                    float h = terrain.SampleHeight(wx, wz);
                    float w = terrain.SampleWaterLevel(wx, wz);
                    Color c;
                    if (!float.IsNegativeInfinity(w) && h <= w + 0.05f)
                    {
                        c = new Color(0.11f, 0.24f, 0.42f, 1f);
                    }
                    else
                    {
                        float t = Mathf.Clamp01(h / 18f);
                        c = Color.Lerp(new Color(0.24f, 0.34f, 0.22f, 1f), new Color(0.50f, 0.48f, 0.44f, 1f), t);
                    }
                    _radarBasePixels[y * RadarResolution + x] = c;
                }
            }

            // Stamp ore nodes onto radar base in warm gold
            var nodes = _world.Map.Spec.GameplayAnchors?.ResourceNodes;
            if (nodes != null)
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    if (n.PositionXZ == null || n.PositionXZ.Length < 2) continue;
                    int px = Mathf.Clamp(Mathf.RoundToInt(((n.PositionXZ[0] - bounds.MinX) / sizeX) * (RadarResolution - 1)), 1, RadarResolution - 2);
                    int py = Mathf.Clamp(Mathf.RoundToInt(((n.PositionXZ[1] - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 1, RadarResolution - 2);
                    StampDot(_radarBasePixels, px, py, 1, new Color32(235, 195, 55, 255));
                }
            }

            RefreshRadarFrame();
        }

        private void RefreshRadarFrame()
        {
            if (_radarTex == null || _radarBasePixels == null || _world == null || _seat == null) return;

            Array.Copy(_radarBasePixels, _radarFramePixels, _radarBasePixels.Length);

            var terrain = _world.Map.Terrain;
            var bounds = terrain.PlayableBounds;
            float sizeX = Mathf.Max(1f, bounds.MaxX - bounds.MinX);
            float sizeZ = Mathf.Max(1f, bounds.MaxZ - bounds.MinZ);

            // 1. Fog of War tint
            bool useFog = _boot != null && _boot.EnforceLocalFogOfWar && _seat.FogState != null;
            if (useFog)
            {
                var fog = _seat.FogState;
                for (int y = 0; y < RadarResolution; y++)
                {
                    float wz = bounds.MinZ + ((y + 0.5f) / RadarResolution) * sizeZ;
                    for (int x = 0; x < RadarResolution; x++)
                    {
                        float wx = bounds.MinX + ((x + 0.5f) / RadarResolution) * sizeX;
                        var cell = terrain.WorldToCell(wx, wz);
                        var state = fog.GetCellVisibility(cell.X, cell.Y);
                        int idx = y * RadarResolution + x;
                        if (state == VisibilityState.Unexplored)
                        {
                            _radarFramePixels[idx] = new Color32(10, 12, 16, 255);
                        }
                        else if (state == VisibilityState.Explored)
                        {
                            var p = _radarFramePixels[idx];
                            _radarFramePixels[idx] = new Color32((byte)(p.r * 0.45f), (byte)(p.g * 0.45f), (byte)(p.b * 0.45f), 255);
                        }
                    }
                }
            }

            // 2. Entity blips (respecting Fog-of-War observation when enabled)
            Color32 ownColor = new Color32(
                (byte)Mathf.Clamp(Mathf.RoundToInt(_factionAccent.r * 255f), 40, 255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(_factionAccent.g * 255f), 80, 255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(_factionAccent.b * 255f), 80, 255),
                255);
            Color32 enemyColor = new Color32(245, 65, 60, 255);
            Color32 staleColor = new Color32(160, 70, 70, 255);

            var obs = _humanInput?.CachedObservation;
            if (useFog && obs != null)
            {
                for (int i = 0; i < obs.VisibleEntities.Count; i++)
                {
                    var e = obs.VisibleEntities[i];
                    int px = Mathf.Clamp(Mathf.RoundToInt(((e.Position.X - bounds.MinX) / sizeX) * (RadarResolution - 1)), 1, RadarResolution - 2);
                    int py = Mathf.Clamp(Mathf.RoundToInt(((e.Position.Z - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 1, RadarResolution - 2);
                    Color32 c = e.OwnerSeatId == _seat.SeatId ? ownColor : (e.IsStaleGhost ? staleColor : enemyColor);
                    StampDot(_radarFramePixels, px, py, e.IsStructure ? 2 : 1, c);
                }
            }
            else
            {
                var ents = _world.Entities;
                for (int i = 0; i < ents.Count; i++)
                {
                    var e = ents[i];
                    if (!e.IsAlive) continue;
                    int px = Mathf.Clamp(Mathf.RoundToInt(((e.Position.X - bounds.MinX) / sizeX) * (RadarResolution - 1)), 1, RadarResolution - 2);
                    int py = Mathf.Clamp(Mathf.RoundToInt(((e.Position.Z - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 1, RadarResolution - 2);
                    Color32 c = e.OwnerSeatId == _seat.SeatId ? ownColor : enemyColor;
                    StampDot(_radarFramePixels, px, py, e.IsStructure ? 2 : 1, c);
                }
            }

            // 3. Camera focus indicator box
            if (_camera != null && _camera.Camera != null)
            {
                Vector3 camPos = _camera.transform.position;
                Vector3 lookDir = _camera.transform.forward;
                float t = Mathf.Abs(lookDir.y) > 0.05f ? -camPos.y / lookDir.y : 0f;
                Vector3 focus = camPos + lookDir * Mathf.Clamp(t, 0f, 300f);
                int cx = Mathf.Clamp(Mathf.RoundToInt(((focus.x - bounds.MinX) / sizeX) * (RadarResolution - 1)), 4, RadarResolution - 5);
                int cy = Mathf.Clamp(Mathf.RoundToInt(((focus.z - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 4, RadarResolution - 5);
                DrawRadarBoxOutline(_radarFramePixels, cx - 5, cy - 3, 10, 6, new Color32(245, 245, 245, 255));
            }

            _radarTex.SetPixels32(_radarFramePixels);
            _radarTex.Apply(false, false);
        }

        private static void StampDot(Color32[] pixels, int cx, int cy, int r, Color32 color)
        {
            for (int dy = -r; dy <= r; dy++)
            {
                int y = cy + dy;
                if (y < 0 || y >= RadarResolution) continue;
                for (int dx = -r; dx <= r; dx++)
                {
                    int x = cx + dx;
                    if (x < 0 || x >= RadarResolution) continue;
                    pixels[y * RadarResolution + x] = color;
                }
            }
        }

        private static void DrawRadarBoxOutline(Color32[] pixels, int x0, int y0, int w, int h, Color32 color)
        {
            for (int x = x0; x <= x0 + w; x++)
            {
                if (x >= 0 && x < RadarResolution)
                {
                    if (y0 >= 0 && y0 < RadarResolution) pixels[y0 * RadarResolution + x] = color;
                    if (y0 + h >= 0 && y0 + h < RadarResolution) pixels[(y0 + h) * RadarResolution + x] = color;
                }
            }
            for (int y = y0; y <= y0 + h; y++)
            {
                if (y >= 0 && y < RadarResolution)
                {
                    if (x0 >= 0 && x0 < RadarResolution) pixels[y * RadarResolution + x0] = color;
                    if (x0 + w >= 0 && x0 + w < RadarResolution) pixels[y * RadarResolution + (x0 + w)] = color;
                }
            }
        }

        private static float GetUiScale()
        {
            return Mathf.Clamp(Screen.height / 1080f, 1.0f, 2.2f);
        }

        private Rect GetSidebarLogicalRect(float scale)
        {
            float vw = Screen.width / scale;
            float vh = Screen.height / scale;
            return new Rect(vw - ReferenceWidth, 0f, ReferenceWidth, vh);
        }

        private void Update()
        {
            if (_world == null || _seat == null) return;

            float s = GetUiScale();
            Rect log = GetSidebarLogicalRect(s);
            CncInputReader.RegisterUiBlockingRect("CncClassicSidebar", new Rect(log.x * s, log.y * s, log.width * s, log.height * s));

            if (Time.unscaledTime >= _nextRadarRefreshTime)
            {
                _nextRadarRefreshTime = Time.unscaledTime + 0.16f;
                RefreshRadarFrame();
            }
        }

        private void LateUpdate()
        {
            if (_world == null || _seat == null) return;

            if (CncInputReader.WasKeyPressed(Key.Escape))
            {
                bool consumedByOrder = _humanInput != null && _humanInput.WasEscapeConsumedThisFrame;
                if (!consumedByOrder)
                {
                    _escMenuOpen = !_escMenuOpen;
                }
            }

            if (_escMenuOpen)
            {
                CncInputReader.RegisterUiBlockingRect("CncEscMenu", new Rect(0f, 0f, Screen.width, Screen.height));
            }
            else
            {
                CncInputReader.UnregisterUiBlockingRect("CncEscMenu");
            }
        }

        private void OnDisable()
        {
            CncInputReader.UnregisterUiBlockingRect("CncClassicSidebar");
            CncInputReader.UnregisterUiBlockingRect("CncEscMenu");
            _escMenuOpen = false;
        }

        private void EnsureStyles()
        {
            if (_stylesBuilt) return;
            _stylesBuilt = true;

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft
            };
            _headerStyle.normal.textColor = new Color(0.92f, 0.95f, 1f, 1f);

            _fundsStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 20,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight
            };
            _fundsStyle.normal.textColor = new Color(1f, 0.84f, 0.28f, 1f);

            _smallLabelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft
            };
            _smallLabelStyle.normal.textColor = new Color(0.76f, 0.82f, 0.88f, 1f);

            _cardTitleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.UpperLeft,
                wordWrap = true
            };
            _cardTitleStyle.normal.textColor = Color.white;

            _cardCostStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.LowerRight
            };
            _cardCostStyle.normal.textColor = new Color(1f, 0.84f, 0.30f, 1f);

            _feedbackStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                wordWrap = true,
                alignment = TextAnchor.MiddleLeft
            };
        }

        private void OnGUI()
        {
            if (_world == null || _seat == null || _humanInput == null || _pixel == null) return;
            EnsureStyles();

            var obs = _humanInput.CachedObservation;
            if (obs == null) return;

            float s = GetUiScale();
            var prevMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));

            Rect bar = GetSidebarLogicalRect(s);
            CncInputReader.RegisterUiBlockingRect("CncClassicSidebar", new Rect(bar.x * s, bar.y * s, bar.width * s, bar.height * s));

            // 1. Metallic dark-steel sidebar shell + faction accent left trim
            DrawSolid(bar, new Color(0.08f, 0.10f, 0.13f, 0.94f));
            DrawSolid(new Rect(bar.x, bar.y, 3f, bar.height), _factionAccent);
            DrawSolid(new Rect(bar.x + 3f, bar.y, bar.width - 3f, 2f), new Color(0.30f, 0.36f, 0.44f, 0.9f));

            float pad = 10f;
            float innerX = bar.x + pad + 2f;
            float innerW = bar.width - pad * 2f - 2f;
            float y = 8f;

            // 2. Top Header: Faction + Funds + Power readout
            Rect headerRect = new Rect(innerX, y, innerW, 44f);
            DrawSolid(headerRect, new Color(0.05f, 0.06f, 0.08f, 0.95f));
            DrawBorder(headerRect, new Color(0.28f, 0.34f, 0.42f, 1f));

            GUI.Label(new Rect(headerRect.x + 8f, headerRect.y + 3f, 175f, 20f), _factionDisplayName.ToUpperInvariant(), _headerStyle);
            string powerText = obs.Economy.IsLowPower
                ? $"LOW POWER {obs.Economy.PowerProduced}/{obs.Economy.PowerConsumed}"
                : $"POWER {obs.Economy.PowerProduced}/{obs.Economy.PowerConsumed}";
            _smallLabelStyle.normal.textColor = obs.Economy.IsLowPower
                ? new Color(1f, 0.32f, 0.28f, 1f)
                : new Color(0.35f, 0.92f, 0.48f, 1f);
            GUI.Label(new Rect(headerRect.x + 8f, headerRect.y + 23f, 185f, 18f), powerText, _smallLabelStyle);
            GUI.Label(new Rect(headerRect.x + 170f, headerRect.y + 4f, headerRect.width - 178f, 36f), $"${obs.Economy.Funds}", _fundsStyle);
            y += 50f;

            // 3. Radar / Minimap Module
            float radarH = 216f;
            Rect radarOuter = new Rect(innerX, y, innerW, radarH);
            DrawSolid(radarOuter, new Color(0.03f, 0.04f, 0.06f, 1f));
            DrawBorder(radarOuter, _factionAccent * 0.85f);

            Rect radarImg = new Rect(radarOuter.x + 4f, radarOuter.y + 4f, radarOuter.width - 8f, radarOuter.height - 8f);
            if (_radarTex != null)
            {
                GUI.DrawTexture(radarImg, _radarTex, ScaleMode.StretchToFill);
            }
            HandleRadarInteraction(radarImg);
            y += radarH + 8f;

            // 4. Category Tabs (6 classic CNC tabs)
            float tabW = innerW / TabLabels.Length;
            for (int i = 0; i < TabLabels.Length; i++)
            {
                Rect tr = new Rect(innerX + i * tabW, y, tabW - 2f, 28f);
                bool active = (int)_activeTab == i;
                bool hasItems = _tabEntities[i] != null && _tabEntities[i].Count > 0;
                Color bg = active
                    ? Color.Lerp(new Color(0.16f, 0.22f, 0.30f, 1f), _factionAccent, 0.45f)
                    : (hasItems ? new Color(0.13f, 0.16f, 0.21f, 1f) : new Color(0.09f, 0.10f, 0.12f, 0.8f));
                DrawSolid(tr, bg);
                DrawBorder(tr, active ? _factionAccent : new Color(0.26f, 0.30f, 0.36f, 1f));
                if (GUI.Button(tr, TabLabels[i], GUIStyle.none))
                {
                    _activeTab = (CncSidebarTab)i;
                }
                _smallLabelStyle.alignment = TextAnchor.MiddleCenter;
                _smallLabelStyle.normal.textColor = active ? Color.white : (hasItems ? new Color(0.82f, 0.86f, 0.90f, 1f) : new Color(0.45f, 0.48f, 0.52f, 1f));
                GUI.Label(tr, TabLabels[i], _smallLabelStyle);
            }
            _smallLabelStyle.alignment = TextAnchor.MiddleLeft;
            y += 34f;

            // Reserve bottom space for Selection Command Card + Feedback Strip
            bool hasSelection = _humanInput.SelectedEntityIds.Count > 0;
            float selectionH = hasSelection ? 148f : 0f;
            float feedbackH = 38f;
            float catalogH = Mathf.Max(140f, bar.height - y - selectionH - feedbackH - 16f);

            // 5. Left Vertical Power Bar + Right 2-Column Build/Production Grid
            float pwrW = 14f;
            Rect pwrRect = new Rect(innerX, y, pwrW, catalogH);
            DrawVerticalPowerBar(pwrRect, obs.Economy);

            Rect gridOuter = new Rect(innerX + pwrW + 6f, y, innerW - pwrW - 6f, catalogH);
            DrawSolid(gridOuter, new Color(0.05f, 0.07f, 0.09f, 0.92f));
            DrawBorder(gridOuter, new Color(0.24f, 0.29f, 0.36f, 1f));
            DrawCatalogGrid(gridOuter, obs.Economy.Funds);
            y += catalogH + 6f;

            // 6. Selection & Tactical Command Module (only shown when units/structures are selected)
            if (hasSelection)
            {
                Rect selRect = new Rect(innerX, y, innerW, selectionH - 4f);
                DrawSelectionCommandCard(selRect);
                y += selectionH;
            }

            // 7. Bottom Feedback Strip
            Rect fbRect = new Rect(innerX, bar.height - feedbackH - 6f, innerW, feedbackH);
            DrawSolid(fbRect, new Color(0.04f, 0.05f, 0.07f, 0.95f));
            DrawBorder(fbRect, _humanInput.LastAckIsError ? new Color(0.90f, 0.25f, 0.22f, 1f) : new Color(0.24f, 0.30f, 0.38f, 1f));
            _feedbackStyle.normal.textColor = _humanInput.LastAckIsError
                ? new Color(1f, 0.42f, 0.38f, 1f)
                : new Color(0.74f, 0.90f, 0.78f, 1f);
            GUI.Label(new Rect(fbRect.x + 8f, fbRect.y + 2f, fbRect.width - 16f, fbRect.height - 4f), _humanInput.LastAckStatus ?? string.Empty, _feedbackStyle);

            if (_escMenuOpen)
            {
                DrawEscSystemMenu(Screen.width / s, Screen.height / s);
            }

            GUI.matrix = prevMatrix;
        }

        private void DrawEscSystemMenu(float vw, float vh)
        {
            // Dim full-screen backdrop
            DrawSolid(new Rect(0f, 0f, vw, vh), new Color(0f, 0f, 0f, 0.58f));

            float mw = 300f;
            float mh = 228f;
            Rect modal = new Rect((vw - mw) * 0.5f, (vh - mh) * 0.5f, mw, mh);
            DrawSolid(modal, new Color(0.08f, 0.10f, 0.14f, 0.98f));
            DrawSolid(new Rect(modal.x, modal.y, modal.width, 4f), _factionAccent);
            DrawBorder(modal, _factionAccent);

            var prevAlign = _headerStyle.alignment;
            _headerStyle.alignment = TextAnchor.MiddleCenter;
            GUI.Label(new Rect(modal.x, modal.y + 14f, modal.width, 28f), "SYSTEM MENU", _headerStyle);
            _headerStyle.alignment = prevAlign;

            float bx = modal.x + 24f;
            float bw = modal.width - 48f;
            float bh = 42f;

            if (DrawCommandButton(new Rect(bx, modal.y + 56f, bw, bh), "Resume Game (Esc)", true))
            {
                _escMenuOpen = false;
            }

            if (DrawCommandButton(new Rect(bx, modal.y + 108f, bw, bh), "Restart Match", false))
            {
                _escMenuOpen = false;
                if (_boot != null)
                {
                    _ = _boot.BootMatchAsync(_boot.DefaultMapId);
                }
            }

            if (DrawCommandButton(new Rect(bx, modal.y + 160f, bw, bh), "Quit Game", false))
            {
                _escMenuOpen = false;
#if UNITY_EDITOR
                UnityEditor.EditorApplication.isPlaying = false;
#else
                Application.Quit();
#endif
            }
        }

        private void HandleRadarInteraction(Rect radarImgRect)
        {
            var ev = Event.current;
            if (ev == null || _world?.Map?.Terrain == null || _camera == null) return;

            if (ev.type == EventType.MouseDown && ev.button == 0 && radarImgRect.Contains(ev.mousePosition))
            {
                _radarDragging = true;
                JumpCameraFromRadar(radarImgRect, ev.mousePosition);
                ev.Use();
            }
            else if (ev.type == EventType.MouseDrag && _radarDragging)
            {
                JumpCameraFromRadar(radarImgRect, ev.mousePosition);
                ev.Use();
            }
            else if (ev.type == EventType.MouseUp && _radarDragging)
            {
                _radarDragging = false;
                ev.Use();
            }
        }

        private void JumpCameraFromRadar(Rect radarRect, Vector2 guiMouse)
        {
            float nx = Mathf.Clamp01((guiMouse.x - radarRect.x) / Mathf.Max(1f, radarRect.width));
            // IMGUI y=0 is top; terrain z=MaxZ is top of minimap
            float nz = 1f - Mathf.Clamp01((guiMouse.y - radarRect.y) / Mathf.Max(1f, radarRect.height));

            var bounds = _world.Map.Terrain.PlayableBounds;
            float wx = Mathf.Lerp(bounds.MinX, bounds.MaxX, nx);
            float wz = Mathf.Lerp(bounds.MinZ, bounds.MaxZ, nz);
            _camera.FocusOn(new Vector3(wx, 0f, wz));
        }

        private void DrawVerticalPowerBar(Rect rect, SeatEconomyState econ)
        {
            DrawSolid(rect, new Color(0.04f, 0.05f, 0.07f, 1f));
            DrawBorder(rect, new Color(0.28f, 0.33f, 0.40f, 1f));

            float maxScale = Mathf.Max(100f, econ.PowerProduced, econ.PowerConsumed);
            float fillRatio = Mathf.Clamp01(econ.PowerProduced / maxScale);
            float fillH = (rect.height - 4f) * fillRatio;

            Color barCol = econ.IsLowPower
                ? new Color(0.95f, 0.24f, 0.22f, 1f)
                : (econ.PowerConsumed > econ.PowerProduced * 0.8f
                    ? new Color(0.98f, 0.78f, 0.22f, 1f)
                    : new Color(0.22f, 0.88f, 0.38f, 1f));

            DrawSolid(new Rect(rect.x + 2f, rect.yMax - 2f - fillH, rect.width - 4f, fillH), barCol);

            // Demand notch line
            float demandRatio = Mathf.Clamp01(econ.PowerConsumed / maxScale);
            float notchY = rect.yMax - 2f - (rect.height - 4f) * demandRatio;
            DrawSolid(new Rect(rect.x + 1f, notchY - 1f, rect.width - 2f, 2f), Color.white);
        }

        private void DrawCatalogGrid(Rect outer, int funds)
        {
            var list = _tabEntities[(int)_activeTab];
            if (list == null || list.Count == 0)
            {
                _smallLabelStyle.alignment = TextAnchor.MiddleCenter;
                _smallLabelStyle.normal.textColor = new Color(0.50f, 0.54f, 0.60f, 1f);
                GUI.Label(outer, "No buildable items in this tab", _smallLabelStyle);
                _smallLabelStyle.alignment = TextAnchor.MiddleLeft;
                return;
            }

            float pad = 6f;
            float cardW = (outer.width - pad * 3f - 14f) * 0.5f;
            float cardH = 74f;
            int rows = (list.Count + 1) / 2;
            float contentH = rows * (cardH + pad) + pad;

            Rect viewRect = new Rect(0f, 0f, outer.width - 16f, Mathf.Max(outer.height - 4f, contentH));
            _catalogScroll = GUI.BeginScrollView(new Rect(outer.x + 2f, outer.y + 2f, outer.width - 4f, outer.height - 4f), _catalogScroll, viewRect);

            for (int i = 0; i < list.Count; i++)
            {
                var spec = list[i];
                int col = i % 2;
                int row = i / 2;
                Rect card = new Rect(pad + col * (cardW + pad), pad + row * (cardH + pad), cardW, cardH);

                bool isStruct = string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                bool isActivePlacement = isStruct && string.Equals(_humanInput.ActiveBuildStructureId, spec.Id, StringComparison.OrdinalIgnoreCase);
                bool canAfford = funds >= spec.Cost;

                GetQueueInfo(spec.Id, out int queuedCount, out float activeProgress);

                Color bg = isActivePlacement
                    ? Color.Lerp(new Color(0.14f, 0.28f, 0.20f, 1f), _factionAccent, 0.35f)
                    : (canAfford ? new Color(0.13f, 0.16f, 0.21f, 0.96f) : new Color(0.11f, 0.11f, 0.13f, 0.85f));
                DrawSolid(card, bg);
                DrawSolid(new Rect(card.x, card.y, card.width, 3f), isActivePlacement ? new Color(0.25f, 0.95f, 0.45f, 1f) : _factionAccent * 0.75f);
                DrawBorder(card, isActivePlacement ? new Color(0.25f, 0.95f, 0.45f, 1f) : new Color(0.28f, 0.33f, 0.40f, 1f));

                if (GUI.Button(card, GUIContent.none, GUIStyle.none))
                {
                    if (isStruct)
                    {
                        _humanInput.BeginBuildPlacement(spec.Id);
                    }
                    else
                    {
                        _humanInput.SubmitProduce(spec.Id);
                    }
                }

                // Title
                string title = string.IsNullOrWhiteSpace(spec.DisplayName) ? spec.Id : spec.DisplayName;
                GUI.Label(new Rect(card.x + 6f, card.y + 6f, card.width - 12f, 36f), title, _cardTitleStyle);

                // Tag / Power badge at bottom-left
                _smallLabelStyle.normal.textColor = new Color(0.68f, 0.78f, 0.88f, 1f);
                string sub = isStruct && spec.PowerDelta != 0
                    ? (spec.PowerDelta > 0 ? $"+{spec.PowerDelta} PWR" : $"{spec.PowerDelta} PWR")
                    : (queuedCount > 0 ? $"Q:{queuedCount}" : (isStruct ? "PLACE" : "BUILD"));
                GUI.Label(new Rect(card.x + 6f, card.yMax - 22f, card.width * 0.55f, 18f), sub, _smallLabelStyle);

                // Cost at bottom-right
                _cardCostStyle.normal.textColor = canAfford ? new Color(1f, 0.84f, 0.30f, 1f) : new Color(0.95f, 0.35f, 0.32f, 1f);
                GUI.Label(new Rect(card.x + 6f, card.yMax - 24f, card.width - 12f, 20f), $"${spec.Cost}", _cardCostStyle);

                // Live production progress overlay bar
                if (activeProgress > 0.001f)
                {
                    DrawSolid(new Rect(card.x + 2f, card.yMax - 4f, (card.width - 4f) * Mathf.Clamp01(activeProgress), 3f), new Color(0.25f, 0.95f, 0.48f, 1f));
                }
            }

            GUI.EndScrollView();
        }

        private void GetQueueInfo(string defId, out int count, out float progress)
        {
            count = 0;
            progress = 0f;
            var ents = _world.Entities;
            for (int i = 0; i < ents.Count; i++)
            {
                var e = ents[i];
                if (!e.IsAlive || e.OwnerSeatId != _seat.SeatId || e.ProductionQueue.Count == 0) continue;
                bool first = true;
                foreach (var item in e.ProductionQueue)
                {
                    if (string.Equals(item.DefId, defId, StringComparison.OrdinalIgnoreCase))
                    {
                        count++;
                        if (first)
                        {
                            progress = Mathf.Clamp01(1f - item.RemainingSec / Mathf.Max(0.05f, item.TotalSec));
                        }
                    }
                    first = false;
                }
            }
        }

        private void DrawSelectionCommandCard(Rect rect)
        {
            DrawSolid(rect, new Color(0.06f, 0.08f, 0.11f, 0.96f));
            DrawBorder(rect, _factionAccent * 0.85f);

            var selIds = _humanInput.SelectedEntityIds;
            SimEntity primary = null;
            float totalHp = 0f;
            float totalMaxHp = 0f;
            bool hasDeployOrPack = false;
            bool deployTargetIsStruct = false;

            var ents = _world.Entities;
            for (int i = 0; i < ents.Count; i++)
            {
                var e = ents[i];
                if (!e.IsAlive) continue;
                bool matched = false;
                for (int j = 0; j < selIds.Count; j++)
                {
                    if (selIds[j] == e.EntityId) { matched = true; break; }
                }
                if (!matched) continue;

                primary ??= e;
                totalHp += e.Hp;
                totalMaxHp += e.MaxHp;

                if (!string.IsNullOrEmpty(e.Spec.DeployIntoEntityId))
                {
                    hasDeployOrPack = true;
                    if (_world.Database.Entities.TryGetById(e.Spec.DeployIntoEntityId, out var tDef))
                    {
                        deployTargetIsStruct = string.Equals(tDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }

            string title = primary != null
                ? (selIds.Count > 1 ? $"{primary.Spec.DisplayName}  (x{selIds.Count})" : primary.Spec.DisplayName)
                : $"Selected ({selIds.Count})";

            GUI.Label(new Rect(rect.x + 8f, rect.y + 6f, rect.width - 16f, 20f), title, _headerStyle);

            // Aggregate HP bar
            float hpRatio = totalMaxHp > 0f ? Mathf.Clamp01(totalHp / totalMaxHp) : 0f;
            Rect hpBg = new Rect(rect.x + 8f, rect.y + 28f, rect.width - 16f, 10f);
            DrawSolid(hpBg, new Color(0.02f, 0.03f, 0.04f, 1f));
            DrawSolid(new Rect(hpBg.x + 1f, hpBg.y + 1f, (hpBg.width - 2f) * hpRatio, hpBg.height - 2f),
                Color.Lerp(new Color(0.95f, 0.25f, 0.22f, 1f), new Color(0.24f, 0.90f, 0.40f, 1f), hpRatio));

            // 2x2 Tactical Command Buttons
            float btnY = rect.y + 46f;
            float btnW = (rect.width - 24f) * 0.5f;
            float btnH = 40f;

            // 1. Attack-Move (A)
            Rect b1 = new Rect(rect.x + 8f, btnY, btnW, btnH);
            if (DrawCommandButton(b1, "Attack-Move (A)", _humanInput.IsAttackMoveArmed))
            {
                _humanInput.ArmAttackMove();
            }

            // 2. Stop (S)
            Rect b2 = new Rect(rect.x + 16f + btnW, btnY, btnW, btnH);
            if (DrawCommandButton(b2, "Stop (S)", false))
            {
                _humanInput.IssueStop();
            }

            // 3. Active Ability / Deploy-Pack (F)
            string fLabel = hasDeployOrPack
                ? (deployTargetIsStruct ? "Deploy (F)" : "Pack to MCV (F)")
                : "Ability (F)";
            Rect b3 = new Rect(rect.x + 8f, btnY + btnH + 6f, btnW, btnH);
            if (DrawCommandButton(b3, fLabel, hasDeployOrPack))
            {
                _humanInput.TriggerActiveAbility();
            }

            // 4. Force-Attack hint badge (Ctrl+LMB)
            Rect b4 = new Rect(rect.x + 16f + btnW, btnY + btnH + 6f, btnW, btnH);
            DrawSolid(b4, new Color(0.10f, 0.12f, 0.16f, 0.9f));
            DrawBorder(b4, new Color(0.25f, 0.29f, 0.35f, 1f));
            _smallLabelStyle.alignment = TextAnchor.MiddleCenter;
            _smallLabelStyle.normal.textColor = new Color(0.86f, 0.72f, 0.56f, 1f);
            GUI.Label(b4, "Force-Atk\nCtrl + LMB", _smallLabelStyle);
            _smallLabelStyle.alignment = TextAnchor.MiddleLeft;
        }

        private bool DrawCommandButton(Rect rect, string label, bool highlight)
        {
            Color bg = highlight
                ? Color.Lerp(new Color(0.18f, 0.26f, 0.34f, 1f), _factionAccent, 0.45f)
                : new Color(0.14f, 0.18f, 0.24f, 0.95f);
            DrawSolid(rect, bg);
            DrawBorder(rect, highlight ? _factionAccent : new Color(0.30f, 0.36f, 0.44f, 1f));

            bool clicked = GUI.Button(rect, GUIContent.none, GUIStyle.none);
            _smallLabelStyle.alignment = TextAnchor.MiddleCenter;
            _smallLabelStyle.normal.textColor = Color.white;
            GUI.Label(rect, label, _smallLabelStyle);
            _smallLabelStyle.alignment = TextAnchor.MiddleLeft;
            return clicked;
        }

        private void DrawSolid(Rect r, Color c)
        {
            Color prev = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, _pixel);
            GUI.color = prev;
        }

        private void DrawBorder(Rect r, Color c)
        {
            DrawSolid(new Rect(r.x, r.y, r.width, 1f), c);
            DrawSolid(new Rect(r.x, r.yMax - 1f, r.width, 1f), c);
            DrawSolid(new Rect(r.x, r.y, 1f, r.height), c);
            DrawSolid(new Rect(r.xMax - 1f, r.y, 1f, r.height), c);
        }
    }
}
