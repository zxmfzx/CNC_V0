using System;
using System.Collections.Generic;
using System.Globalization;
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
        Heavy = 3
    }

    /// <summary>
    /// Fixed Kane's Wrath (C&amp;C3 KW) 5-Module Tactical UI Skeleton (1920x1080 reference, HiDPI scaled).
    /// Skeleton geometry &amp; state machine stay fixed; all colors, alpha, panel plates, button bases,
    /// instrument bezels, card sockets, icons, and emblems are 100% driven by UiThemeSpec (*.uitheme.json).
    ///   - M1 (280x370, top-right): Top Tools + Menu, Left Slim Power Bar, Square Radar (with frustum), Funds, 4 Square Tabs (Q/W/E/R)
    ///   - M2 (280xDyn, mid-right): State A (Fixed 3x5=15 Production Grid), State B (Same-Type Unit Cards), State C (Mixed-Type Grouped Cards)
    ///   - M3 (280x244, bot-right): Title+HP, Count Slot, Big F Ability Slot, Big Portrait/Faction Emblem, 3 Extension Slots (hidden when nothing selected)
    ///   - M4 (460x36,  bot-left) : Permanent ultra-thin Command (5) + Stance (4) micro bar
    ///   - M5 (floating)          : Read-only Hover Detail Tooltip + Esc System Menu
    /// </summary>
    public sealed class CncClassicSidebar : MonoBehaviour
    {
        public const float SidebarWidth = 280f;
        public const float ReferenceHeight = 1080f;
        private const float M1Height = 370f;
        private const float M3Height = 244f;
        private const float M4Width = 460f;
        private const float M4Height = 36f;
        private const int RadarResolution = 96;
        private const int MaxGridSlots = 15;

        private static readonly string[] TabNames = { "建筑 (Q)", "防御 (W)", "步兵 (E)", "重工 (R)" };
        private static readonly string[] TabShortTags = { "Q", "W", "E", "R" };
        private static readonly string[] ProdIconKeys = { "Buildings", "Defenses", "Infantry", "Vehicles" };

        private BattlefieldBootstrap _boot;
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private HumanInputSeat _humanInput;
        private RtsCameraController _camera;
        private AssetProvider _assets;
        private DisposableScope _scope;

        private CncSidebarTab _activeTab = CncSidebarTab.Buildings;
        private bool _showingSelectionGrid;
        private bool _m2Expanded = true;
        private int _lastObservedSelectionRev = -1;
        private int _lastObservedEmptyClickRev = -1;
        private readonly List<EntitySpec>[] _prodTabEntities = new List<EntitySpec>[4];
        private readonly Dictionary<string, Texture2D> _uiTextures = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _uiTexturesPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Zero-GC reusable selection aggregation buffers
        private readonly List<SimEntity> _selectedEntitiesScratch = new List<SimEntity>(64);
        private readonly List<SelectionGroupEntry> _selectionGroupsScratch = new List<SelectionGroupEntry>(16);
        private int _lastClickedCardEntityId = -1;
        private float _lastClickedCardTime = -10f;

        private struct SelectionGroupEntry
        {
            public EntitySpec Spec;
            public int Count;
            public float TotalHp;
            public float TotalMaxHp;
        }

        // Data-driven UI Theme (baked from ContentDatabase.UiThemes; hot-reloadable!)
        private UiThemeSpec _activeTheme = new UiThemeSpec();
        private Color _colPanelBg = new Color(0.08f, 0.06f, 0.07f, 0.86f);
        private Color _colInstrumentBg = new Color(0.04f, 0.03f, 0.04f, 0.94f);
        private Color _colCardBg = new Color(0.14f, 0.11f, 0.12f, 0.88f);
        private Color _colCardDisabledBg = new Color(0.08f, 0.07f, 0.08f, 0.72f);
        private Color _colBorder = new Color(0.42f, 0.30f, 0.18f, 0.95f);
        private Color _factionAccent = new Color(0.90f, 0.66f, 0.18f, 1f);
        private Color _colBtnHighlight = new Color(0.50f, 0.36f, 0.14f, 0.95f);
        private Color _colBtnHighlightBorder = new Color(1f, 0.86f, 0.35f, 1f);
        private Color _colSelCardBorder = new Color(1f, 0.86f, 0.35f, 1f);
        private Color _colStanceActiveBg = new Color(0.90f, 0.66f, 0.18f, 0.95f);
        private Color _colStanceActiveBorder = Color.white;
        private Color _colFunds = new Color(1f, 0.86f, 0.35f, 1f);
        private Color _colText = new Color(0.96f, 0.94f, 0.90f, 1f);
        private Color _colMutedText = new Color(0.65f, 0.60f, 0.54f, 1f);
        private Color _colPowerSupply = new Color(0.20f, 0.82f, 0.32f, 1f);
        private Color _colPowerDemand = new Color(0.90f, 0.22f, 0.18f, 1f);
        private Color _colHotkeyText = new Color(1f, 0.86f, 0.35f, 1f);
        private Color32 _colRadarFrustum = new Color32(245, 195, 70, 255);
        private Color32 _colRadarOre = new Color32(110, 245, 130, 255);
        private Color32 _colRadarEnemy = new Color32(245, 65, 60, 255);
        private float _progressVeilAlpha = 0.50f;
        private float _disabledDimAlpha = 0.52f;
        private int _sliceBorderPx = 14;
        private string _overrideThemeId;

        // Radar & UI state
        private Texture2D _pixel;
        private Texture2D _radarTex;
        private Color32[] _radarBasePixels;
        private Color32[] _radarFramePixels;
        private float _nextRadarRefreshTime;
        private bool _radarDragging;
        private bool _escMenuOpen;

        // Floating tooltip state (M5)
        private string _hoverTitle;
        private string _hoverBody;
        private Vector2 _hoverAnchor;
        private bool _hoverFromBottomBar;

        // Cached GUIStyles
        private GUIStyle _headerStyle;
        private GUIStyle _fundsStyle;
        private GUIStyle _smallStyle;
        private GUIStyle _centerBoldStyle;
        private GUIStyle _bigCountStyle;
        private GUIStyle _tooltipBodyStyle;
        private bool _stylesBuilt;

        public UiThemeSpec ActiveTheme => _activeTheme;

        public void SetThemeOverride(string uiThemeId)
        {
            _overrideThemeId = uiThemeId;
            ResolveActiveTheme();
        }

        public void Bind(
            BattlefieldBootstrap boot,
            SimulationWorld world,
            IPlayerSeat seat,
            HumanInputSeat humanInput,
            RtsCameraController cameraController,
            AssetProvider assets,
            DisposableScope scope)
        {
            _boot = boot;
            _world = world;
            _seat = seat;
            _humanInput = humanInput;
            _camera = cameraController;
            _assets = assets;
            _scope = scope;
            _uiTextures.Clear();
            _uiTexturesPending.Clear();

            for (int i = 0; i < _prodTabEntities.Length; i++)
            {
                _prodTabEntities[i] ??= new List<EntitySpec>(8);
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

            for (int i = 0; i < _prodTabEntities.Length; i++)
            {
                _prodTabEntities[i]?.Clear();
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

            ResolveActiveTheme();

            var entities = _world.Database.Entities;
            for (int i = 0; i < entities.Count; i++)
            {
                var spec = entities[i];
                if (!string.IsNullOrEmpty(spec.FactionId) &&
                    !string.Equals(spec.FactionId, _seat.FactionId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                int idx = ClassifyProdTabIndex(spec);
                _prodTabEntities[idx].Add(spec);
            }

            if (_prodTabEntities[(int)_activeTab].Count == 0)
            {
                for (int i = 0; i < _prodTabEntities.Length; i++)
                {
                    if (_prodTabEntities[i].Count > 0)
                    {
                        _activeTab = (CncSidebarTab)i;
                        break;
                    }
                }
            }
        }

        private void ResolveActiveTheme()
        {
            UiThemeSpec resolved = null;
            var db = _world?.Database;
            if (db != null && db.UiThemes != null)
            {
                if (!string.IsNullOrWhiteSpace(_overrideThemeId))
                    db.UiThemes.TryGetById(_overrideThemeId, out resolved);
                if (resolved == null && _seat != null && db.Factions.TryGetById(_seat.FactionId, out var fac) &&
                    !string.IsNullOrWhiteSpace(fac.UiThemeId))
                    db.UiThemes.TryGetById(fac.UiThemeId, out resolved);
                if (resolved == null && db.UiThemes.Count > 0)
                    resolved = db.UiThemes[0];
            }

            _activeTheme = resolved ?? new UiThemeSpec();
            var c = _activeTheme.Colors ?? new UiThemeColorsSpec();
            var l = _activeTheme.Layout ?? new UiThemeLayoutSpec();

            _colPanelBg = CncShaderIds.ParseHex(c.PanelBgHex, new Color(0.08f, 0.06f, 0.07f, 1f));
            _colPanelBg.a = Mathf.Clamp01(c.PanelBgAlpha);
            _colInstrumentBg = CncShaderIds.ParseHex(c.InstrumentBgHex, new Color(0.04f, 0.03f, 0.04f, 1f));
            _colInstrumentBg.a = 0.94f;
            _colCardBg = CncShaderIds.ParseHex(c.CardBgHex, new Color(0.14f, 0.11f, 0.12f, 1f));
            _colCardBg.a = 0.88f;
            _colCardDisabledBg = CncShaderIds.ParseHex(c.CardDisabledBgHex, new Color(0.08f, 0.07f, 0.08f, 1f));
            _colCardDisabledBg.a = 0.72f;
            _colBorder = CncShaderIds.ParseHex(c.BorderHex, new Color(0.42f, 0.30f, 0.18f, 1f));
            if (!string.IsNullOrWhiteSpace(c.AccentHex))
                _factionAccent = CncShaderIds.ParseHex(c.AccentHex, _factionAccent);
            _colBtnHighlight = CncShaderIds.ParseHex(c.ButtonHighlightHex, Color.Lerp(_colCardBg, _factionAccent, 0.55f));
            _colBtnHighlightBorder = CncShaderIds.ParseHex(c.ButtonHighlightBorderHex, _colFunds);
            _colSelCardBorder = CncShaderIds.ParseHex(c.SelectionCardBorderHex, _colFunds);
            _colStanceActiveBg = CncShaderIds.ParseHex(c.StanceActiveBgHex, Color.Lerp(_colCardBg, _factionAccent, 0.65f));
            _colStanceActiveBorder = CncShaderIds.ParseHex(c.StanceActiveBorderHex, Color.white);
            _colFunds = CncShaderIds.ParseHex(c.FundsTextHex, new Color(1f, 0.86f, 0.35f, 1f));
            _colText = CncShaderIds.ParseHex(c.TextHex, new Color(0.96f, 0.94f, 0.90f, 1f));
            _colMutedText = CncShaderIds.ParseHex(c.MutedTextHex, new Color(0.65f, 0.60f, 0.54f, 1f));
            _colPowerSupply = CncShaderIds.ParseHex(c.PowerSupplyHex, new Color(0.20f, 0.82f, 0.32f, 1f));
            _colPowerDemand = CncShaderIds.ParseHex(c.PowerDemandHex, new Color(0.90f, 0.22f, 0.18f, 1f));
            _colHotkeyText = CncShaderIds.ParseHex(c.HotkeyTextHex, new Color(1f, 0.86f, 0.35f, 1f));
            _colRadarFrustum = CncShaderIds.ParseHex(c.RadarFrustumHex, new Color(0.96f, 0.76f, 0.27f, 1f));
            _colRadarOre = CncShaderIds.ParseHex(c.RadarOreHex, new Color(0.43f, 0.96f, 0.51f, 1f));
            _colRadarEnemy = CncShaderIds.ParseHex(c.RadarEnemyHex, new Color(0.96f, 0.25f, 0.24f, 1f));
            _progressVeilAlpha = Mathf.Clamp01(c.ProgressVeilAlpha);
            _disabledDimAlpha = Mathf.Clamp01(c.DisabledDimAlpha);
            _sliceBorderPx = Mathf.Clamp(l.SliceBorderPx, 2, 48);
            _stylesBuilt = false;
        }

        private static int ClassifyProdTabIndex(EntitySpec spec)
        {
            string cat = spec.Category ?? string.Empty;
            if (string.Equals(cat, "Structure", StringComparison.OrdinalIgnoreCase))
            {
                if (spec.Tags != null)
                {
                    for (int i = 0; i < spec.Tags.Count; i++)
                    {
                        if (string.Equals(spec.Tags[i], "Defense", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(spec.Tags[i], "Turret", StringComparison.OrdinalIgnoreCase))
                            return 1; // Defenses (W)
                    }
                }
                return 0; // Buildings (Q)
            }
            if (string.Equals(cat, "Infantry", StringComparison.OrdinalIgnoreCase)) return 2; // Infantry (E)
            // Heavy (R): Vehicles, Aircraft, and Naval all share the single Heavy queue (gated by prerequisites).
            return 3;
        }

        private static float UiScale => Mathf.Max(0.6f, Screen.height / ReferenceHeight);

        private void ToggleOrSelectTab(CncSidebarTab tab)
        {
            if (!_showingSelectionGrid && _activeTab == tab)
            {
                _m2Expanded = !_m2Expanded;
            }
            else
            {
                _showingSelectionGrid = false;
                _activeTab = tab;
                _m2Expanded = true;
            }
        }

        private static bool TryResolveStructureBuildTab(EntitySpec spec, out CncSidebarTab tab)
        {
            tab = CncSidebarTab.Buildings;
            if (spec == null || !string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                return false;

            if (spec.Tags != null)
            {
                for (int i = 0; i < spec.Tags.Count; i++)
                {
                    string t = spec.Tags[i];
                    if (string.Equals(t, "ConstructionYard", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t, "Hub", StringComparison.OrdinalIgnoreCase))
                    {
                        tab = CncSidebarTab.Buildings;
                        return true;
                    }
                    if (string.Equals(t, "Defense", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t, "Turret", StringComparison.OrdinalIgnoreCase))
                    {
                        tab = CncSidebarTab.Defenses;
                        return true;
                    }
                    if (string.Equals(t, "InfantryFactory", StringComparison.OrdinalIgnoreCase))
                    {
                        tab = CncSidebarTab.Infantry;
                        return true;
                    }
                    if (string.Equals(t, "VehicleFactory", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t, "AircraftFactory", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t, "NavalFactory", StringComparison.OrdinalIgnoreCase))
                    {
                        tab = CncSidebarTab.Heavy;
                        return true;
                    }
                }
            }
            return false;
        }

        private void Update()
        {
            if (_world == null || _seat == null || _humanInput == null) return;

            // Q / W / E / R production tab hotkeys (when Esc menu is closed)
            if (!_escMenuOpen)
            {
                if (CncInputReader.WasKeyPressed(Key.Q)) ToggleOrSelectTab(CncSidebarTab.Buildings);
                else if (CncInputReader.WasKeyPressed(Key.W)) ToggleOrSelectTab(CncSidebarTab.Defenses);
                else if (CncInputReader.WasKeyPressed(Key.E)) ToggleOrSelectTab(CncSidebarTab.Infantry);
                else if (CncInputReader.WasKeyPressed(Key.R)) ToggleOrSelectTab(CncSidebarTab.Heavy);
            }

            // Clicking empty ground on the battlefield collapses BOTH M3 (selection detail) AND M2 (15-slot build grid)!
            if (_humanInput.EmptyGroundClickRevision != _lastObservedEmptyClickRev)
            {
                _lastObservedEmptyClickRev = _humanInput.EmptyGroundClickRevision;
                _showingSelectionGrid = false;
                _m2Expanded = false;
            }

            // Smart selection response:
            //   - Clicking a production building (ConYard / Barracks / WarFactory) auto-switches & expands its matching Q/W/E/R tab!
            //   - Selecting 2+ units auto-opens the multi-selection grid in M2!
            if (_humanInput.SelectionRevision != _lastObservedSelectionRev)
            {
                _lastObservedSelectionRev = _humanInput.SelectionRevision;
                RefreshSelectionScratch();
                int selCount = _selectedEntitiesScratch.Count;
                if (selCount >= 2)
                {
                    _showingSelectionGrid = true;
                    _m2Expanded = true;
                }
                else if (selCount == 1 && TryResolveStructureBuildTab(_selectedEntitiesScratch[0].Spec, out var structTab))
                {
                    _showingSelectionGrid = false;
                    _activeTab = structTab;
                    _m2Expanded = true;
                }
                else if (selCount == 0)
                {
                    _showingSelectionGrid = false;
                }
            }

            UpdateInputBlockingRects();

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
                CncInputReader.RegisterUiBlockingRect("CncEscMenu", new Rect(0f, 0f, Screen.width, Screen.height));
            else
                CncInputReader.UnregisterUiBlockingRect("CncEscMenu");
        }

        private float ComputeCurrentM2Height()
        {
            if (!_m2Expanded) return 0f;
            if (_showingSelectionGrid)
            {
                RefreshSelectionScratch();
                if (_selectedEntitiesScratch.Count == 0) return 0f;
                bool isGrouped = _selectionGroupsScratch.Count > 1 || _selectedEntitiesScratch.Count > MaxGridSlots;
                int cards = Mathf.Min(MaxGridSlots, isGrouped ? _selectionGroupsScratch.Count : _selectedEntitiesScratch.Count);
                int rows = Mathf.Clamp((cards + 2) / 3, 1, 5);
                return 4f + rows * 88f + 2f;
            }
            else
            {
                // Production tabs always display the fixed 3x5 = 15-slot Kane's Wrath grid when expanded.
                return 4f + 5 * 88f + 2f;
            }
        }

        private void UpdateInputBlockingRects()
        {
            float s = UiScale;
            float vw = Screen.width / s;
            float vh = Screen.height / s;
            float rx = vw - SidebarWidth;

            // M1 (top-right radar)
            CncInputReader.RegisterUiBlockingRect("KwM1Radar", new Rect(rx * s, 0f, SidebarWidth * s, M1Height * s));

            // M2 (mid-right dynamic) - ONLY blocks its actual visible height!
            float m2H = ComputeCurrentM2Height();
            if (m2H > 1f)
                CncInputReader.RegisterUiBlockingRect("KwM2Dynamic", new Rect(rx * s, M1Height * s, SidebarWidth * s, m2H * s));
            else
                CncInputReader.UnregisterUiBlockingRect("KwM2Dynamic");

            // M3 (bottom-right selection panel) - ONLY visible & input-blocking when 1+ entities are selected!
            if (_humanInput != null && _humanInput.SelectedEntityIds.Count > 0)
                CncInputReader.RegisterUiBlockingRect("KwM3Selection", new Rect(rx * s, (vh - M3Height) * s, SidebarWidth * s, M3Height * s));
            else
                CncInputReader.UnregisterUiBlockingRect("KwM3Selection");

            // M4 (bottom-left permanent thin command & stance bar)
            CncInputReader.RegisterUiBlockingRect("KwM4BottomBar", new Rect(0f, (vh - M4Height) * s, M4Width * s, M4Height * s));
        }

        private void OnDisable()
        {
            CncInputReader.UnregisterUiBlockingRect("KwM1Radar");
            CncInputReader.UnregisterUiBlockingRect("KwM2Dynamic");
            CncInputReader.UnregisterUiBlockingRect("KwM3Selection");
            CncInputReader.UnregisterUiBlockingRect("KwM4BottomBar");
            CncInputReader.UnregisterUiBlockingRect("CncEscMenu");
            _escMenuOpen = false;
        }

        private void EnsureStyles()
        {
            if (_stylesBuilt) return;
            _stylesBuilt = true;

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            _headerStyle.normal.textColor = _colText;

            _fundsStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 16,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            _fundsStyle.normal.textColor = _colFunds;

            _smallStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleCenter
            };
            _smallStyle.normal.textColor = _colText;

            _centerBoldStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true
            };
            _centerBoldStyle.normal.textColor = _colText;

            _bigCountStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 18,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.LowerCenter
            };
            _bigCountStyle.normal.textColor = Color.white;

            _tooltipBodyStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                wordWrap = true,
                alignment = TextAnchor.UpperLeft
            };
            _tooltipBodyStyle.normal.textColor = _colText;
        }

        private void RefreshSelectionScratch()
        {
            _selectedEntitiesScratch.Clear();
            _selectionGroupsScratch.Clear();
            if (_world == null || _humanInput == null) return;

            var selIds = _humanInput.SelectedEntityIds;
            if (selIds.Count == 0) return;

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

                _selectedEntitiesScratch.Add(e);

                int foundGroup = -1;
                for (int g = 0; g < _selectionGroupsScratch.Count; g++)
                {
                    if (string.Equals(_selectionGroupsScratch[g].Spec.Id, e.Spec.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        foundGroup = g;
                        break;
                    }
                }
                if (foundGroup >= 0)
                {
                    var cur = _selectionGroupsScratch[foundGroup];
                    cur.Count++;
                    cur.TotalHp += e.Hp;
                    cur.TotalMaxHp += e.MaxHp;
                    _selectionGroupsScratch[foundGroup] = cur;
                }
                else
                {
                    _selectionGroupsScratch.Add(new SelectionGroupEntry
                    {
                        Spec = e.Spec,
                        Count = 1,
                        TotalHp = e.Hp,
                        TotalMaxHp = e.MaxHp
                    });
                }
            }
        }

        private void OnGUI()
        {
            if (_world == null || _seat == null || _humanInput == null || _pixel == null) return;
            EnsureStyles();

            var obs = _humanInput.CachedObservation;
            if (obs == null) return;

            RefreshSelectionScratch();

            float s = UiScale;
            float vw = Screen.width / s;
            float vh = Screen.height / s;
            float rx = vw - SidebarWidth;

            var prevMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));

            _hoverTitle = null;
            _hoverBody = null;

            // M1: Top-Right Radar, Tools, Power, Funds & 4 Square Tabs (280 x 370)
            DrawM1RadarPanel(new Rect(rx, 0f, SidebarWidth, M1Height), obs);

            // M2: Mid-Right Dynamic Content (Production Grid OR Same-Type Cards OR Mixed-Type Groups)
            float m2H = ComputeCurrentM2Height();
            if (m2H > 1f)
            {
                DrawM2DynamicPanel(new Rect(rx, M1Height, SidebarWidth, m2H), obs.Economy.Funds);
            }

            // M3: Bottom-Right Selection Detail Panel (280 x 244) - ONLY shown when 1+ entity is selected!
            if (_selectedEntitiesScratch.Count > 0)
            {
                DrawM3SelectionPanel(new Rect(rx, vh - M3Height, SidebarWidth, M3Height));
            }

            // M4: Bottom-Left Permanent Ultra-Thin Command & Stance Bar (460 x 36)
            DrawM4BottomCommandBar(new Rect(0f, vh - M4Height, M4Width, M4Height));

            // M5: Global Floating Tooltip (read-only)
            if (!string.IsNullOrEmpty(_hoverTitle) && !_escMenuOpen)
            {
                DrawM5Tooltip(vw, vh, rx);
            }

            if (_escMenuOpen)
            {
                DrawEscSystemMenu(vw, vh);
            }

            GUI.matrix = prevMatrix;
        }

        // =====================================================================
        // M1: TOP-RIGHT RADAR & STRATEGIC HEADER (280 x 370)
        // =====================================================================
        private void DrawM1RadarPanel(Rect r, SeatObservationSnapshot obs)
        {
            var texs = _activeTheme.Textures;
            DrawPanelPlate(r, texs?.M1PanelBgUri, texs?.WindowFrameUri);

            // 1. Top Tool Bar: Sell ($), Power (⚡), Repair (🔧) + Right Menu Button
            DrawKwToolButton(new Rect(r.x + 10f, r.y + 8f, 50f, 26f), "Sell", "$", "变卖建筑", "建筑变卖模式（后续接入变卖逻辑）。");
            DrawKwToolButton(new Rect(r.x + 64f, r.y + 8f, 50f, 26f), "Power", "⚡", "电力开关", "开关单个建筑供电。");
            DrawKwToolButton(new Rect(r.x + 118f, r.y + 8f, 50f, 26f), "Repair", "🔧", "修理模式", "建筑修理模式。");

            Rect menuBtn = new Rect(r.x + 236f, r.y + 8f, 34f, 26f);
            bool menuHover = IsHovered(menuBtn);
            DrawButtonBase(menuBtn, _escMenuOpen, menuHover, _escMenuOpen ? _factionAccent : _colCardBg, _factionAccent);
            GUI.Label(menuBtn, "≡", _centerBoldStyle);
            if (GUI.Button(menuBtn, GUIContent.none, GUIStyle.none)) _escMenuOpen = !_escMenuOpen;
            RegisterHover(menuBtn, "系统菜单 (Esc)", "打开暂停 / 重开 / 退出游戏菜单。", false);

            // 2. Left Slim Vertical Power Gauge (14 x 244, strictly flush with Radar bottom!)
            Rect pwr = new Rect(r.x + 8f, r.y + 40f, 14f, 244f);
            DrawSolid(pwr, _colInstrumentBg);
            var econ = obs.Economy;
            float maxPwr = Mathf.Max(50f, econ.PowerProduced, econ.PowerConsumed);
            float supH = (pwr.height - 4f) * Mathf.Clamp01(econ.PowerProduced / maxPwr);
            float demY = pwr.yMax - 2f - (pwr.height - 4f) * Mathf.Clamp01(econ.PowerConsumed / maxPwr);
            Rect fillRect = new Rect(pwr.x + 2f, pwr.yMax - 2f - supH, pwr.width - 4f, supH);
            Color pwrCol = econ.IsLowPower ? _colPowerDemand : _colPowerSupply;
            var pwrFillTex = TryGetUiTexture(texs?.PowerBarFillUri);
            if (pwrFillTex != null)
            {
                Color prev = GUI.color;
                GUI.color = pwrCol;
                GUI.DrawTexture(fillRect, pwrFillTex, ScaleMode.StretchToFill);
                GUI.color = prev;
            }
            else
            {
                DrawSolid(fillRect, pwrCol);
                for (float ty = pwr.y + 8f; ty < pwr.yMax - 4f; ty += 8f)
                    DrawSolid(new Rect(pwr.x + 2f, ty, pwr.width - 4f, 1f), new Color(0f, 0f, 0f, 0.55f));
            }
            DrawSolid(new Rect(pwr.x + 1f, demY - 1f, pwr.width - 2f, 2f), Color.white);
            DrawOverlayFrame(pwr, texs?.PowerBarFrameUri, _colBorder);
            RegisterHover(pwr, "电力仪 (Power)", $"发电: {econ.PowerProduced} | 耗电: {econ.PowerConsumed}\n状态: {(econ.IsLowPower ? "低电警告！" : "供电正常")}", false);

            // 3. Square Live Radar (244 x 244, bottom flush at y = 284)
            Rect radarRect = new Rect(r.x + 28f, r.y + 40f, 244f, 244f);
            DrawSolid(radarRect, _colInstrumentBg);
            if (_radarTex != null) GUI.DrawTexture(radarRect, _radarTex, ScaleMode.StretchToFill);
            DrawOverlayFrame(radarRect, texs?.RadarFrameUri, _colBorder);
            HandleRadarInteraction(radarRect);

            // 4. Thin Centered Funds Readout spanning full width below Radar + Power Bar (264 x 20, no commas)
            Rect fundsRect = new Rect(r.x + 8f, r.y + 286f, 264f, 20f);
            DrawWellBox(fundsRect, texs?.FundsBgUri, _colInstrumentBg, _colBorder);
            int prevFundsSize = _fundsStyle.fontSize;
            _fundsStyle.fontSize = 14;
            GUI.Label(fundsRect, econ.Funds.ToString(CultureInfo.InvariantCulture), _fundsStyle);
            _fundsStyle.fontSize = prevFundsSize;
            RegisterHover(fundsRect, "资金 (Funds)", $"当前可用资金: ${econ.Funds:N0}\n矿车自动采矿返航持续增加。", false);

            // 5. Bottom 4 Perfect 1:1 Square Tabs (56 x 56): Q 建筑 / W 防御 / E 步兵 / R 重工
            float tabSize = 56f;
            float tabStep = 69.3f;
            float startX = r.x + 8f;
            float tabY = r.y + 310f;
            for (int i = 0; i < 4; i++)
            {
                Rect tr = new Rect(startX + i * tabStep, tabY, tabSize, tabSize);
                var tabEnum = (CncSidebarTab)i;
                bool active = _m2Expanded && !_showingSelectionGrid && _activeTab == tabEnum;
                bool hovered = IsHovered(tr);
                int itemCount = _prodTabEntities[i]?.Count ?? 0;

                Color bg = active ? _colBtnHighlight : (itemCount > 0 ? _colCardBg : _colCardDisabledBg);
                DrawButtonBase(tr, active, hovered, bg, active ? _colBtnHighlightBorder : _colBorder);

                string key = ProdIconKeys[i];
                string uri = null;
                if (active && _activeTheme.Textures?.CategoryIconOnUris != null)
                    _activeTheme.Textures.CategoryIconOnUris.TryGetValue(key, out uri);
                if (string.IsNullOrEmpty(uri) && _activeTheme.Textures?.CategoryIconUris != null)
                    _activeTheme.Textures.CategoryIconUris.TryGetValue(key, out uri);
                var icon = TryGetUiTexture(uri);

                if (icon != null)
                {
                    GUI.DrawTexture(new Rect(tr.x + 5f, tr.y + 5f, tr.width - 10f, tr.height - 10f), icon, ScaleMode.ScaleToFit);
                }
                else
                {
                    _smallStyle.normal.textColor = active ? Color.black : (itemCount > 0 ? _colText : _colMutedText);
                    GUI.Label(tr, TabShortTags[i], _smallStyle);
                    _smallStyle.normal.textColor = _colText;
                }

                // Subtle Q / W / E / R corner hotkey letter
                _smallStyle.normal.textColor = active ? Color.white : _colHotkeyText;
                GUI.Label(new Rect(tr.x + 2f, tr.y + 1f, 14f, 14f), TabShortTags[i], _smallStyle);
                _smallStyle.normal.textColor = _colText;

                if (GUI.Button(tr, GUIContent.none, GUIStyle.none))
                {
                    ToggleOrSelectTab(tabEnum);
                }

                RegisterHover(tr, TabNames[i], $"单建造序列 | 可用项: {itemCount}\n快捷键 [{TabShortTags[i]}] 切换或折叠；多座同类工厂自动加速生产。", false);
            }
        }

        // =====================================================================
        // M2: MID-RIGHT DYNAMIC CONTENT (PRODUCTION / SAME-TYPE / MIXED-TYPE)
        // =====================================================================
        private void DrawM2DynamicPanel(Rect r, int funds)
        {
            var texs = _activeTheme.Textures;
            DrawPanelPlate(r, texs?.M2PanelBgUri, texs?.WindowFrameUri);

            if (_showingSelectionGrid)
            {
                bool isGrouped = _selectionGroupsScratch.Count > 1 || _selectedEntitiesScratch.Count > MaxGridSlots;
                if (isGrouped)
                    DrawM2MixedSelectionGroups(r);
                else
                    DrawM2SingleTypeIndividualCards(r);
            }
            else
            {
                DrawM2ProductionGrid(r, funds);
            }
        }

        private void DrawM2ProductionGrid(Rect r, int funds)
        {
            var list = _prodTabEntities[(int)_activeTab];
            int itemCount = list?.Count ?? 0;

            var texs = _activeTheme.Textures;
            var emptySlotTex = TryGetUiTexture(texs?.EmptySlotUri);
            var cardFrameTex = TryGetUiTexture(texs?.CardFrameUri);
            var selFrameTex = TryGetUiTexture(texs?.CardSelectedFrameUri);
            for (int i = 0; i < MaxGridSlots; i++)
            {
                int col = i % 3;
                int row = i / 3;
                // Fixed 3x5 = 15-slot Kane's Wrath grid: 86x86 slots, 2px gap
                Rect card = new Rect(r.x + 9f + col * 88f, r.y + 4f + row * 88f, 86f, 86f);

                if (i >= itemCount)
                {
                    if (emptySlotTex != null)
                    {
                        GUI.DrawTexture(card, emptySlotTex, ScaleMode.StretchToFill);
                    }
                    else
                    {
                        DrawSolid(card, _colCardDisabledBg);
                        if (cardFrameTex != null)
                        {
                            Color prev = GUI.color;
                            GUI.color = new Color(1f, 1f, 1f, 0.45f);
                            GUI.DrawTexture(card, cardFrameTex, ScaleMode.StretchToFill);
                            GUI.color = prev;
                        }
                        else
                        {
                            DrawBorder(card, _colBorder * 0.55f);
                        }
                    }
                    continue;
                }

                var spec = list[i];

                bool isStruct = string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                bool isActivePlace = isStruct && string.Equals(_humanInput.ActiveBuildStructureId, spec.Id, StringComparison.OrdinalIgnoreCase);
                bool canAfford = funds >= spec.Cost;
                bool hovered = Event.current != null && card.Contains(Event.current.mousePosition);
                GetQueueInfo(spec.Id, out int qCount, out float progress);

                DrawSolid(card, canAfford ? _colCardBg : _colCardDisabledBg);
                var cameo = TryGetUiTexture(spec.IconUri);
                if (cameo != null)
                {
                    Color prevCol = GUI.color;
                    if (!canAfford) GUI.color = new Color(0.55f, 0.55f, 0.55f, 0.72f);
                    GUI.DrawTexture(new Rect(card.x + 1f, card.y + 1f, card.width - 2f, card.height - 2f), cameo, ScaleMode.ScaleAndCrop);
                    GUI.color = prevCol;
                }
                else
                {
                    GUI.Label(card, spec.DisplayName, _centerBoldStyle);
                }

                if (progress > 0.001f)
                {
                    float remH = (card.height - 2f) * (1f - progress);
                    DrawSolid(new Rect(card.x + 1f, card.y + 1f, card.width - 2f, remH), new Color(0f, 0f, 0f, _progressVeilAlpha));
                    DrawSolid(new Rect(card.x + 1f, card.yMax - 4f, (card.width - 2f) * progress, 3f), _colPowerSupply);
                }

                if ((hovered || isActivePlace) && selFrameTex != null)
                    GUI.DrawTexture(card, selFrameTex, ScaleMode.StretchToFill);
                else if (cardFrameTex != null)
                    GUI.DrawTexture(card, cardFrameTex, ScaleMode.StretchToFill);
                else
                    DrawBorder(card, isActivePlace ? _colBtnHighlightBorder : (hovered ? _factionAccent : _colBorder));

                // Pure Kane's Wrath card: NO price bar clutter; show white count ONLY when queued!
                if (qCount > 0)
                {
                    GUI.Label(new Rect(card.x, card.y, card.width, card.height - 4f), qCount.ToString(), _bigCountStyle);
                }

                if (GUI.Button(card, GUIContent.none, GUIStyle.none))
                {
                    if (isStruct) _humanInput.BeginBuildPlacement(spec.Id);
                    else _humanInput.SubmitProduce(spec.Id);
                }

                if (hovered)
                {
                    RegisterHover(card, spec.DisplayName,
                        $"造价: ${spec.Cost} | 耗时: {spec.BuildTimeSec:F0}s\n生命: {spec.MaxHp:F0} | 护甲: {spec.ArmorType}" +
                        (spec.PowerDelta != 0 ? $"\n电力: {spec.PowerDelta:+0;-0;0}" : string.Empty) +
                        (!string.IsNullOrEmpty(spec.DeployIntoEntityId) ? "\n>> 主动技能 (F): 可部署 / 收纳" : string.Empty), false);
                }
            }
        }

        // State B: Same-type multi-selection (up to 15 individual cards with gold border + HP bar)
        private void DrawM2SingleTypeIndividualCards(Rect r)
        {
            int count = Mathf.Min(MaxGridSlots, _selectedEntitiesScratch.Count);
            var selFrameTex = TryGetUiTexture(_activeTheme.Textures?.CardSelectedFrameUri)
                ?? TryGetUiTexture(_activeTheme.Textures?.CardFrameUri);
            for (int i = 0; i < count; i++)
            {
                var ent = _selectedEntitiesScratch[i];
                int col = i % 3;
                int row = i / 3;
                Rect card = new Rect(r.x + 9f + col * 88f, r.y + 4f + row * 88f, 86f, 86f);

                DrawSolid(card, _colCardBg);
                var cameo = TryGetUiTexture(ent.Spec.IconUri);
                if (cameo != null)
                    GUI.DrawTexture(new Rect(card.x + 2f, card.y + 2f, card.width - 4f, card.height - 8f), cameo, ScaleMode.ScaleAndCrop);
                else
                    GUI.Label(card, ent.Spec.DisplayName, _centerBoldStyle);

                if (selFrameTex != null)
                    GUI.DrawTexture(card, selFrameTex, ScaleMode.StretchToFill);
                else
                    DrawBorder(card, _colSelCardBorder);

                // Individual HP bar along bottom edge
                float hpRatio = ent.MaxHp > 0f ? Mathf.Clamp01(ent.Hp / ent.MaxHp) : 0f;
                DrawSolid(new Rect(card.x + 2f, card.yMax - 6f, card.width - 4f, 4f), _colInstrumentBg);
                DrawSolid(new Rect(card.x + 2f, card.yMax - 6f, (card.width - 4f) * hpRatio, 4f),
                    Color.Lerp(_colPowerDemand, _colPowerSupply, hpRatio));

                var ev = Event.current;
                if (ev != null && ev.type == EventType.MouseDown && card.Contains(ev.mousePosition))
                {
                    if (ev.button == 0)
                    {
                        bool isDouble = (_lastClickedCardEntityId == ent.EntityId) && (Time.unscaledTime - _lastClickedCardTime < 0.35f);
                        _lastClickedCardEntityId = ent.EntityId;
                        _lastClickedCardTime = Time.unscaledTime;
                        _humanInput.SelectSingleEntity(ent.EntityId);
                        if (isDouble) _camera?.FocusOn(new Vector3(ent.Position.X, 0f, ent.Position.Z));
                        ev.Use();
                    }
                    else if (ev.button == 1)
                    {
                        _humanInput.RemoveEntityFromSelection(ent.EntityId);
                        ev.Use();
                    }
                }

                RegisterHover(card, $"{ent.Spec.DisplayName} #{ent.EntityId}",
                    $"生命: {ent.Hp:F0} / {ent.MaxHp:F0}\n>> 左键: 单独选中 | 双击: 定位镜头\n>> 右键: 从选区剔除", false);
            }
        }

        // State C: Mixed-type multi-selection (up to 15 grouped cards with large count)
        private void DrawM2MixedSelectionGroups(Rect r)
        {
            int count = Mathf.Min(MaxGridSlots, _selectionGroupsScratch.Count);
            var selFrameTex = TryGetUiTexture(_activeTheme.Textures?.CardSelectedFrameUri)
                ?? TryGetUiTexture(_activeTheme.Textures?.CardFrameUri);
            for (int i = 0; i < count; i++)
            {
                var grp = _selectionGroupsScratch[i];
                int col = i % 3;
                int row = i / 3;
                Rect card = new Rect(r.x + 9f + col * 88f, r.y + 4f + row * 88f, 86f, 86f);

                DrawSolid(card, _colCardBg);
                var cameo = TryGetUiTexture(grp.Spec.IconUri);
                if (cameo != null)
                    GUI.DrawTexture(new Rect(card.x + 2f, card.y + 2f, card.width - 4f, card.height - 8f), cameo, ScaleMode.ScaleAndCrop);
                else
                    GUI.Label(card, grp.Spec.DisplayName, _centerBoldStyle);

                if (selFrameTex != null)
                    GUI.DrawTexture(card, selFrameTex, ScaleMode.StretchToFill);
                else
                    DrawBorder(card, _colFunds);

                // Bold centered group count (like Kane's Wrath "3", "13")
                GUI.Label(new Rect(card.x, card.y, card.width, card.height - 8f), grp.Count.ToString(), _bigCountStyle);

                // Group average HP bar
                float hpRatio = grp.TotalMaxHp > 0f ? Mathf.Clamp01(grp.TotalHp / grp.TotalMaxHp) : 0f;
                DrawSolid(new Rect(card.x + 2f, card.yMax - 6f, card.width - 4f, 4f), _colInstrumentBg);
                DrawSolid(new Rect(card.x + 2f, card.yMax - 6f, (card.width - 4f) * hpRatio, 4f),
                    Color.Lerp(_colPowerDemand, _colPowerSupply, hpRatio));

                var ev = Event.current;
                if (ev != null && ev.type == EventType.MouseDown && card.Contains(ev.mousePosition))
                {
                    if (ev.button == 0)
                    {
                        _humanInput.FilterSelectionByDefId(grp.Spec.Id);
                        ev.Use();
                    }
                    else if (ev.button == 1)
                    {
                        _humanInput.RemoveDefIdFromSelection(grp.Spec.Id);
                        ev.Use();
                    }
                }

                RegisterHover(card, $"{grp.Spec.DisplayName} (×{grp.Count})",
                    $"总生命: {grp.TotalHp:F0} / {grp.TotalMaxHp:F0}\n>> 左键: 仅选中该兵种\n>> 右键: 从混选中剔除该兵种", false);
            }
        }

        // =====================================================================
        // M3: BOTTOM-RIGHT SELECTION DETAIL & ACTIVE SKILL PANEL (280 x 244)
        // =====================================================================
        private void DrawM3SelectionPanel(Rect r)
        {
            var texs = _activeTheme.Textures;
            DrawPanelPlate(r, texs?.M3PanelBgUri, texs?.WindowFrameUri);

            bool hasSel = _selectedEntitiesScratch.Count > 0;
            bool isMixed = _selectionGroupsScratch.Count > 1;
            SimEntity primary = hasSel ? _selectedEntitiesScratch[0] : null;

            float totalHp = 0f, totalMaxHp = 0f;
            bool hasDeployOrPack = false, deployTargetIsStruct = false;
            for (int i = 0; i < _selectedEntitiesScratch.Count; i++)
            {
                var e = _selectedEntitiesScratch[i];
                totalHp += e.Hp;
                totalMaxHp += e.MaxHp;
                if (!string.IsNullOrEmpty(e.Spec.DeployIntoEntityId))
                {
                    hasDeployOrPack = true;
                    if (_world.Database.Entities.TryGetById(e.Spec.DeployIntoEntityId, out var tDef))
                        deployTargetIsStruct = string.Equals(tDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                }
            }

            // 1. Top Merged Title + Full-Bar HP Gauge (Kane's Wrath style: name centered directly over HP bar!)
            Rect titleBar = new Rect(r.x + 8f, r.y + 6f, 264f, 20f);
            DrawSolid(titleBar, _colInstrumentBg);
            float hpRatio = totalMaxHp > 0f ? Mathf.Clamp01(totalHp / totalMaxHp) : 0f;
            Color hpCol = Color.Lerp(_colPowerDemand, _colPowerSupply, hpRatio);
            DrawSolid(new Rect(titleBar.x + 1f, titleBar.y + 1f, (titleBar.width - 2f) * hpRatio, titleBar.height - 2f),
                new Color(hpCol.r * 0.65f, hpCol.g * 0.65f, hpCol.b * 0.65f, 0.92f));
            DrawOverlayFrame(titleBar, texs?.TitleBarFrameUri, _colBorder);
            string titleText = isMixed ? $"混合编队 ({_selectedEntitiesScratch.Count})" : primary.Spec.DisplayName;
            GUI.Label(titleBar, titleText, _headerStyle);

            // 2. Upper-Left Count Slot (84 x 66): recessed socket on single-select, bold xN on multi-select!
            Rect countSlot = new Rect(r.x + 8f, r.y + 32f, 84f, 66f);
            DrawWellBox(countSlot, texs?.EmptySlotUri, _colInstrumentBg, _colBorder);
            if (!isMixed && _selectedEntitiesScratch.Count > 1)
            {
                _bigCountStyle.alignment = TextAnchor.LowerRight;
                GUI.Label(new Rect(countSlot.x, countSlot.y, countSlot.width - 6f, countSlot.height - 4f), $"x{_selectedEntitiesScratch.Count}", _bigCountStyle);
                _bigCountStyle.alignment = TextAnchor.LowerCenter;
            }

            // 3. Lower-Left Big Active Ability Slot (84 x 76, full-bleed icon + subtle light F corner text)
            Rect abilSlot = new Rect(r.x + 8f, r.y + 102f, 84f, 76f);
            bool abilHover = hasDeployOrPack && IsHovered(abilSlot);
            DrawButtonBase(abilSlot, hasDeployOrPack, abilHover, hasDeployOrPack ? _colBtnHighlight : _colCardDisabledBg, hasDeployOrPack ? _colBtnHighlightBorder : _colBorder);
            {
                string key = hasDeployOrPack ? (deployTargetIsStruct ? "Deploy" : "Pack") : "Ability";
                string uri = null;
                texs?.SkillIconUris?.TryGetValue(key, out uri);
                var abilTex = TryGetUiTexture(uri);
                if (abilTex != null)
                {
                    GUI.DrawTexture(new Rect(abilSlot.x + 3f, abilSlot.y + 3f, abilSlot.width - 6f, abilSlot.height - 6f), abilTex, ScaleMode.ScaleToFit);
                }
                if (!hasDeployOrPack) DrawSolid(abilSlot, new Color(0f, 0f, 0f, _disabledDimAlpha));

                _smallStyle.normal.textColor = _colHotkeyText;
                GUI.Label(new Rect(abilSlot.x + 3f, abilSlot.y + 2f, 14f, 14f), "F", _smallStyle);
                _smallStyle.normal.textColor = _colText;

                if (hasDeployOrPack && GUI.Button(abilSlot, GUIContent.none, GUIStyle.none))
                    _humanInput.TriggerActiveAbility();

                RegisterHover(abilSlot,
                    hasDeployOrPack ? (deployTargetIsStruct ? "部署建造厂 (F)" : "收纳回 MCV (F)") : "主动技能 (F)",
                    hasDeployOrPack ? ">> 按 F 或点击立即部署 / 收纳变形。" : "当前对象无额外主动技能。", false);
            }

            // 4. Right Big Portrait / Faction Emblem Frame (174 x 146)
            Rect portraitBox = new Rect(r.x + 98f, r.y + 32f, 174f, 146f);
            DrawSolid(portraitBox, _colInstrumentBg);
            if (!isMixed)
            {
                string pUri = !string.IsNullOrEmpty(primary.Spec.PortraitUri) ? primary.Spec.PortraitUri : primary.Spec.IconUri;
                var pTex = TryGetUiTexture(pUri);
                if (pTex != null)
                    GUI.DrawTexture(new Rect(portraitBox.x + 2f, portraitBox.y + 2f, portraitBox.width - 4f, portraitBox.height - 4f), pTex, ScaleMode.ScaleAndCrop);
            }
            else
            {
                var emblem = TryGetUiTexture(texs?.FactionEmblemUri);
                if (emblem != null)
                    GUI.DrawTexture(new Rect(portraitBox.x + 8f, portraitBox.y + 8f, portraitBox.width - 16f, portraitBox.height - 16f), emblem, ScaleMode.ScaleToFit);
            }
            DrawOverlayFrame(portraitBox, texs?.PortraitFrameUri, _colBorder);

            // 5. Bottom 3 Compact Extension Slots (84 x 48 each, reserved for upgrades / rally / extra skills)
            for (int i = 0; i < 3; i++)
            {
                Rect ext = new Rect(r.x + 8f + i * 90f, r.y + 186f, 84f, 48f);
                DrawWellBox(ext, texs?.EmptySlotUri, _colCardDisabledBg, _colBorder * 0.75f);
            }
        }

        // =====================================================================
        // M4: BOTTOM-LEFT PERMANENT ULTRA-THIN COMMAND & STANCE BAR (460 x 38)
        // =====================================================================
        private static readonly (string Key, string Label, string Title, string Desc)[] LeftCmdItems =
        {
            ("AttackMove", "A",   "攻击移动 (A + 右键)",    ">> 按 A 或点击后，鼠标右键地面推进并自动攻击沿途敌军。"),
            ("Planning",   "ATK", "强制攻击 (Ctrl + 右键)", ">> 按住 Ctrl + 鼠标右键强打地面坐标或敌我任意单位。"),
            ("Stop",       "S",   "停止 (S)",               ">> 立即取消当前移动与攻击指令。"),
            ("Deploy",     "F",   "主动技能 / 部署收纳 (F)", ">> 触发当前选中单位的主动技能（MCV/建造厂互转）。"),
            ("Formation",  "FRM", "阵型展开",               ">> 自动利用空间网格维持单位间距，防重叠溅射。"),
        };

        private static readonly (string Key, string StanceTag, string Label, string Title, string Desc)[] RightStanceItems =
        {
            ("Aggressive", "Aggressive",       "侵", "侵略姿态",     ">> 主动追击并全力攻击视野内所有敌军。"),
            ("Guard",      "Default",          "警", "警戒姿态",     ">> 在当前位置附近自动迎击接近的敌军（默认）。"),
            ("HoldGround", "KiteAtMaxRange",   "守", "固守 / 风筝姿态", ">> 保持最大射程拉扯输出，不盲目深入追击。"),
            ("HoldFire",   "AutoRetreatLowHp", "避", "停火 / 规避姿态", ">> 血量过低时自动向基地方向后撤保命。"),
        };

        private void DrawM4BottomCommandBar(Rect bar)
        {
            var texs = _activeTheme.Textures;
            DrawPanelPlate(bar, texs?.M4PanelBgUri, texs?.WindowFrameUri);

            float bx = bar.x + 8f;
            float by = bar.y + 3f;
            float bw = 42f;
            float bh = 30f;

            // Left 5 tactical commands
            for (int i = 0; i < LeftCmdItems.Length; i++)
            {
                var item = LeftCmdItems[i];
                Rect r = new Rect(bx + i * 46f, by, bw, bh);
                bool active = (item.Key == "AttackMove" && _humanInput.IsAttackMoveArmed);
                bool hovered = IsHovered(r);
                DrawButtonBase(r, active, hovered, active ? _factionAccent : _colCardBg, active ? _colFunds : _colBorder);

                Texture2D tex = ResolveAuxOrSkillTex(item.Key);
                if (tex != null)
                    GUI.DrawTexture(new Rect(r.x + 4f, r.y + 2f, r.width - 8f, r.height - 4f), tex, ScaleMode.ScaleToFit);
                else
                    GUI.Label(r, item.Label, _smallStyle);

                if (GUI.Button(r, GUIContent.none, GUIStyle.none))
                {
                    if (item.Key == "AttackMove") _humanInput.ArmAttackMove();
                    else if (item.Key == "Stop") _humanInput.IssueStop();
                    else if (item.Key == "Deploy") _humanInput.TriggerActiveAbility();
                }
                RegisterHover(r, item.Title, item.Desc, fromBottomBar: true);
            }

            // Vertical divider
            float divX = bx + 5 * 46f + 4f;
            DrawSolid(new Rect(divX, bar.y + 5f, 2f, bar.height - 10f), _factionAccent);

            // Right 4 stances (active stance highlighted!)
            float sx = divX + 10f;
            string activeStance = _humanInput.ActiveStanceTag ?? "Default";
            for (int i = 0; i < RightStanceItems.Length; i++)
            {
                var st = RightStanceItems[i];
                Rect r = new Rect(sx + i * 48f, by, 44f, bh);
                bool active = string.Equals(activeStance, st.StanceTag, StringComparison.OrdinalIgnoreCase);
                bool hovered = IsHovered(r);

                DrawButtonBase(r, active, hovered, active ? _colStanceActiveBg : _colCardBg, active ? _colStanceActiveBorder : _colBorder);

                Texture2D tex = ResolveAuxOrSkillTex(st.Key);
                if (tex != null)
                    GUI.DrawTexture(new Rect(r.x + 4f, r.y + 2f, r.width - 8f, r.height - 4f), tex, ScaleMode.ScaleToFit);
                else
                    GUI.Label(r, st.Label, _smallStyle);

                if (GUI.Button(r, GUIContent.none, GUIStyle.none))
                {
                    _humanInput.SetReflexStanceForSelected(st.StanceTag);
                }
                RegisterHover(r, st.Title, st.Desc, fromBottomBar: true);
            }
        }

        private Texture2D ResolveAuxOrSkillTex(string key)
        {
            string uri = null;
            if (_activeTheme.Textures?.AuxButtonUris != null && _activeTheme.Textures.AuxButtonUris.TryGetValue(key, out uri) && !string.IsNullOrEmpty(uri))
                return TryGetUiTexture(uri);
            if (_activeTheme.Textures?.SkillIconUris != null && _activeTheme.Textures.SkillIconUris.TryGetValue(key, out uri) && !string.IsNullOrEmpty(uri))
                return TryGetUiTexture(uri);
            return null;
        }

        // =====================================================================
        // M5: GLOBAL FLOATING TOOLTIP & ESC SYSTEM MENU
        // =====================================================================
        private void DrawM5Tooltip(float vw, float vh, float sidebarLeftX)
        {
            float w = 310f;
            float h = 110f;
            float x = _hoverFromBottomBar
                ? Mathf.Clamp(_hoverAnchor.x, 10f, vw - w - SidebarWidth - 12f)
                : Mathf.Max(10f, sidebarLeftX - w - 10f);
            float y = _hoverFromBottomBar
                ? (vh - M4Height - h - 10f)
                : Mathf.Clamp(_hoverAnchor.y, 10f, vh - h - 10f);

            Rect box = new Rect(x, y, w, h);
            var tipTex = TryGetUiTexture(_activeTheme.Textures?.TooltipFrameUri);
            if (tipTex != null)
            {
                DrawSlicedTexture(box, tipTex);
            }
            else
            {
                DrawSolid(box, new Color(_colInstrumentBg.r, _colInstrumentBg.g, _colInstrumentBg.b, 0.94f));
                DrawSolid(new Rect(box.x, box.y, box.width, 2f), _factionAccent);
                DrawBorder(box, _factionAccent);
            }

            _headerStyle.alignment = TextAnchor.MiddleLeft;
            _headerStyle.normal.textColor = _colFunds;
            GUI.Label(new Rect(box.x + 10f, box.y + 6f, box.width - 20f, 22f), _hoverTitle, _headerStyle);
            _headerStyle.alignment = TextAnchor.MiddleCenter;
            _headerStyle.normal.textColor = _colText;

            GUI.Label(new Rect(box.x + 10f, box.y + 30f, box.width - 20f, box.height - 36f), _hoverBody ?? string.Empty, _tooltipBodyStyle);
        }

        private void RegisterHover(Rect rect, string title, string body, bool fromBottomBar)
        {
            if (Event.current != null && rect.Contains(Event.current.mousePosition))
            {
                _hoverTitle = title;
                _hoverBody = body;
                _hoverAnchor = new Vector2(rect.x, rect.y);
                _hoverFromBottomBar = fromBottomBar;
            }
        }

        private void DrawEscSystemMenu(float vw, float vh)
        {
            DrawSolid(new Rect(0f, 0f, vw, vh), new Color(0f, 0f, 0f, 0.58f));

            float mw = 300f;
            float mh = 228f;
            Rect modal = new Rect((vw - mw) * 0.5f, (vh - mh) * 0.5f, mw, mh);
            DrawPanelPlate(modal, _activeTheme.Textures?.ModalFrameUri, _activeTheme.Textures?.WindowFrameUri);

            GUI.Label(new Rect(modal.x, modal.y + 14f, modal.width, 28f), "SYSTEM MENU", _headerStyle);

            float bx = modal.x + 24f;
            float bw = modal.width - 48f;
            float bh = 42f;

            if (DrawModalButton(new Rect(bx, modal.y + 56f, bw, bh), "Resume Game (Esc)", true))
                _escMenuOpen = false;
            if (DrawModalButton(new Rect(bx, modal.y + 108f, bw, bh), "Restart Match", false))
            {
                _escMenuOpen = false;
                if (_boot != null) _ = _boot.BootMatchAsync(_boot.DefaultMapId);
            }
            if (DrawModalButton(new Rect(bx, modal.y + 160f, bw, bh), "Quit Game", false))
            {
                _escMenuOpen = false;
#if UNITY_EDITOR
                UnityEditor.EditorApplication.isPlaying = false;
#else
                Application.Quit();
#endif
            }
        }

        private bool DrawModalButton(Rect rect, string label, bool highlight)
        {
            bool hovered = IsHovered(rect);
            DrawButtonBase(rect, highlight, hovered, highlight ? Color.Lerp(_colCardBg, _factionAccent, 0.45f) : _colCardBg, highlight ? _factionAccent : _colBorder);
            bool clicked = GUI.Button(rect, GUIContent.none, GUIStyle.none);
            GUI.Label(rect, label, _centerBoldStyle);
            return clicked;
        }

        private void DrawKwToolButton(Rect rect, string toolKey, string fallbackGlyph, string title, string desc)
        {
            bool hovered = IsHovered(rect);
            DrawButtonBase(rect, false, hovered, _colCardBg, _colBorder);
            string uri = null;
            _activeTheme.Textures?.ToolIconUris?.TryGetValue(toolKey, out uri);
            var tex = TryGetUiTexture(uri);
            if (tex != null)
                GUI.DrawTexture(new Rect(rect.x + 3f, rect.y + 2f, rect.width - 6f, rect.height - 4f), tex, ScaleMode.ScaleToFit);
            else
                GUI.Label(rect, fallbackGlyph, _centerBoldStyle);
            RegisterHover(rect, title, desc, false);
        }

        private static bool IsHovered(Rect rect)
        {
            return Event.current != null && rect.Contains(Event.current.mousePosition);
        }

        private void DrawSlicedTexture(Rect rect, Texture2D tex)
        {
            if (Event.current == null || Event.current.type == EventType.Repaint)
            {
                int maxTexB = Mathf.Min(tex.width / 3, tex.height / 3);
                int maxRectB = Mathf.Max(1, Mathf.Min(Mathf.FloorToInt(rect.width * 0.42f), Mathf.FloorToInt(rect.height * 0.42f)));
                int b = Mathf.Clamp(_sliceBorderPx, 1, Mathf.Min(maxTexB, maxRectB));
                Graphics.DrawTexture(rect, tex, b, b, b, b);
            }
        }

        private void DrawPanelPlate(Rect rect, string modulePlateUri, string fallbackWindowUri)
        {
            var plateTex = TryGetUiTexture(modulePlateUri);
            if (plateTex != null)
            {
                // Per-module plates (M1/M2/M3/M4) support custom shaped armor silhouettes, chamfers, and rivets.
                GUI.DrawTexture(rect, plateTex, ScaleMode.StretchToFill);
                return;
            }
            var frameTex = TryGetUiTexture(fallbackWindowUri);
            if (frameTex != null)
            {
                DrawSlicedTexture(rect, frameTex);
                return;
            }
            DrawSolid(rect, _colPanelBg);
            DrawSolid(new Rect(rect.x, rect.y, 2f, rect.height), _factionAccent);
            DrawBorder(rect, _colBorder);
        }

        private void DrawButtonBase(Rect rect, bool active, bool hovered, Color fallbackBg, Color fallbackBorder)
        {
            var texs = _activeTheme.Textures;
            Texture2D tex = null;
            if (active) tex = TryGetUiTexture(texs?.ButtonActiveUri);
            if (tex == null && hovered) tex = TryGetUiTexture(texs?.ButtonHoverUri);
            if (tex == null) tex = TryGetUiTexture(texs?.ButtonNormalUri);

            if (tex != null)
            {
                DrawSlicedTexture(rect, tex);
                return;
            }
            DrawSolid(rect, fallbackBg);
            DrawBorder(rect, fallbackBorder);
        }

        private void DrawWellBox(Rect rect, string wellTexUri, Color fallbackBg, Color fallbackBorder)
        {
            var tex = TryGetUiTexture(wellTexUri);
            if (tex != null)
            {
                GUI.DrawTexture(rect, tex, ScaleMode.StretchToFill);
                return;
            }
            DrawSolid(rect, fallbackBg);
            DrawBorder(rect, fallbackBorder);
        }

        private void DrawOverlayFrame(Rect rect, string frameUri, Color fallbackBorder)
        {
            var tex = TryGetUiTexture(frameUri);
            if (tex != null)
            {
                GUI.DrawTexture(rect, tex, ScaleMode.StretchToFill);
                return;
            }
            DrawBorder(rect, fallbackBorder);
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
                        if (first) progress = Mathf.Clamp01(1f - item.RemainingSec / Mathf.Max(0.05f, item.TotalSec));
                    }
                    first = false;
                }
            }
        }

        // =====================================================================
        // LIVE RADAR TEXTURE (TERRAIN + FOG + BLIPS + TRAPEZOID FRUSTUM)
        // =====================================================================
        private void BakeRadarTerrainBase()
        {
            if (_world?.Map?.Terrain == null || _scope == null) return;

            if (_radarTex == null)
            {
                _radarTex = new Texture2D(RadarResolution, RadarResolution, TextureFormat.RGBA32, false)
                {
                    name = "CNC_KwRadarTex",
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
                float wz = bounds.MinZ + ((y + 0.5f) / RadarResolution) * sizeZ;
                for (int x = 0; x < RadarResolution; x++)
                {
                    float wx = bounds.MinX + ((x + 0.5f) / RadarResolution) * sizeX;
                    float h = terrain.SampleHeight(wx, wz);
                    float w = terrain.SampleWaterLevel(wx, wz);
                    Color c = (!float.IsNegativeInfinity(w) && h <= w + 0.05f)
                        ? new Color(0.11f, 0.24f, 0.42f, 1f)
                        : Color.Lerp(new Color(0.24f, 0.34f, 0.22f, 1f), new Color(0.50f, 0.48f, 0.44f, 1f), Mathf.Clamp01(h / 18f));
                    _radarBasePixels[y * RadarResolution + x] = c;
                }
            }

            var nodes = _world.Map.Spec.GameplayAnchors?.ResourceNodes;
            if (nodes != null)
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    if (n.PositionXZ == null || n.PositionXZ.Length < 2) continue;
                    int px = Mathf.Clamp(Mathf.RoundToInt(((n.PositionXZ[0] - bounds.MinX) / sizeX) * (RadarResolution - 1)), 1, RadarResolution - 2);
                    int py = Mathf.Clamp(Mathf.RoundToInt(((n.PositionXZ[1] - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 1, RadarResolution - 2);
                    StampDot(_radarBasePixels, px, py, 1, _colRadarOre);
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
                            _radarFramePixels[idx] = new Color32(10, 11, 13, 255);
                        else if (state == VisibilityState.Explored)
                        {
                            var p = _radarFramePixels[idx];
                            _radarFramePixels[idx] = new Color32((byte)(p.r * 0.45f), (byte)(p.g * 0.45f), (byte)(p.b * 0.45f), 255);
                        }
                    }
                }
            }

            Color32 ownColor = new Color32(
                (byte)Mathf.Clamp(Mathf.RoundToInt(_factionAccent.r * 255f), 40, 255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(_factionAccent.g * 255f), 80, 255),
                (byte)Mathf.Clamp(Mathf.RoundToInt(_factionAccent.b * 255f), 80, 255),
                255);
            Color32 enemyColor = _colRadarEnemy;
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
                    StampDot(_radarFramePixels, px, py, e.IsStructure ? 2 : 1, e.OwnerSeatId == _seat.SeatId ? ownColor : enemyColor);
                }
            }

            // Camera trapezoid frustum (Kane's Wrath amber frustum outline!)
            if (_camera != null && _camera.Camera != null)
            {
                Vector3 camPos = _camera.transform.position;
                Vector3 lookDir = _camera.transform.forward;
                float t = Mathf.Abs(lookDir.y) > 0.05f ? -camPos.y / lookDir.y : 0f;
                Vector3 focus = camPos + lookDir * Mathf.Clamp(t, 0f, 300f);
                int cx = Mathf.Clamp(Mathf.RoundToInt(((focus.x - bounds.MinX) / sizeX) * (RadarResolution - 1)), 6, RadarResolution - 7);
                int cy = Mathf.Clamp(Mathf.RoundToInt(((focus.z - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 5, RadarResolution - 6);
                DrawTrapezoid(_radarFramePixels, cx, cy, 8, 5, 4, _colRadarFrustum);
            }

            _radarTex.SetPixels32(_radarFramePixels);
            _radarTex.Apply(false, false);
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
            float nz = 1f - Mathf.Clamp01((guiMouse.y - radarRect.y) / Mathf.Max(1f, radarRect.height));
            var bounds = _world.Map.Terrain.PlayableBounds;
            _camera.FocusOn(new Vector3(Mathf.Lerp(bounds.MinX, bounds.MaxX, nx), 0f, Mathf.Lerp(bounds.MinZ, bounds.MaxZ, nz)));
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

        private static void DrawTrapezoid(Color32[] pixels, int cx, int cy, int topHalfW, int botHalfW, int halfH, Color32 col)
        {
            DrawLine(pixels, cx - topHalfW, cy + halfH, cx + topHalfW, cy + halfH, col);
            DrawLine(pixels, cx - botHalfW, cy - halfH, cx + botHalfW, cy - halfH, col);
            DrawLine(pixels, cx - topHalfW, cy + halfH, cx - botHalfW, cy - halfH, col);
            DrawLine(pixels, cx + topHalfW, cy + halfH, cx + botHalfW, cy - halfH, col);
        }

        private static void DrawLine(Color32[] pixels, int x0, int y0, int x1, int y1, Color32 col)
        {
            int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
            if (steps == 0) return;
            for (int i = 0; i <= steps; i++)
            {
                int x = x0 + (x1 - x0) * i / steps;
                int y = y0 + (y1 - y0) * i / steps;
                if (x >= 0 && x < RadarResolution && y >= 0 && y < RadarResolution)
                    pixels[y * RadarResolution + x] = col;
            }
        }

        private Texture2D TryGetUiTexture(string uri)
        {
            if (string.IsNullOrWhiteSpace(uri) || _assets == null) return null;
            if (_uiTextures.TryGetValue(uri, out var tex)) return tex;
            if (_uiTexturesPending.Add(uri))
            {
                _ = LoadUiTextureAsync(uri);
            }
            return null;
        }

        private async System.Threading.Tasks.Task LoadUiTextureAsync(string uri)
        {
            var tex = await _assets.LoadTextureAsync(uri, srgb: true, TextureFallbackKind.White);
            if (_scope != null && !_scope.IsDisposed && tex != null)
            {
                _uiTextures[uri] = tex;
            }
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
