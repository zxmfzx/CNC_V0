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
        Vehicles = 3,
        Aircraft = 4,
        Naval = 5
    }

    /// <summary>
    /// Authentic RA3 / CNC 3-Module Right-Hand Command Sidebar (380x1080 reference geometry).
    /// 100% data-driven from ContentDatabase + LoadedMapPackage + IPlayerSeat:
    ///   - Module 1 (380x360): Header (Faction, Funds, Population, Menu), Dual-Track Power Gauge (28x274) + Square Radar (274x274)
    ///   - Module 2 (380x440): 6 Category Tabs (48x48, click active tab to collapse) + 3x3 Build/Unit Cards (348x348)
    ///   - Module 3 (380x280): Context-sensitive Selection Window (only visible &amp; input-blocking when entities are selected):
    ///       Title + Count | Upper Row: 2x2 Status Slots (1-4) + Portrait/HP | Lower Row: 3 Big Square Skill Slots (Slot 0 = F)
    ///   - Passive Hover Detail Tooltip floating left of the sidebar + Esc System Menu.
    /// </summary>
    public sealed class CncClassicSidebar : MonoBehaviour
    {
        public const float ReferenceWidth = 380f;
        public const float ReferenceHeight = 1080f;
        private const int RadarResolution = 96;

        private static readonly string[] TabLabels = { "建筑", "防御", "步兵", "战车", "飞机", "海军" };
        private static readonly string[] TabShortTags = { "BLD", "DEF", "INF", "VEH", "AIR", "NAV" };
        private static readonly string[] TabIconKeys = { "Buildings", "Defenses", "Infantry", "Vehicles", "Aircraft", "Naval" };

        private BattlefieldBootstrap _boot;
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private HumanInputSeat _humanInput;
        private RtsCameraController _camera;
        private AssetProvider _assets;
        private DisposableScope _scope;

        private CncSidebarTab _activeTab = CncSidebarTab.Buildings;
        private bool _catalogExpanded = true;
        private readonly List<EntitySpec>[] _tabEntities = new List<EntitySpec>[6];
        private readonly Dictionary<string, Texture2D> _uiTextures = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _uiTexturesPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Vector2 _catalogScroll;

        // Data-driven UI Theme (baked from ContentDatabase.UiThemes; hot-reloadable!)
        private UiThemeSpec _activeTheme = new UiThemeSpec();
        private Color _colPanelBg = new Color(0.08f, 0.10f, 0.13f, 0.95f);
        private Color _colInstrumentBg = new Color(0.03f, 0.04f, 0.06f, 1f);
        private Color _colCardBg = new Color(0.13f, 0.16f, 0.22f, 0.98f);
        private Color _colCardDisabledBg = new Color(0.10f, 0.10f, 0.12f, 0.88f);
        private Color _colBorder = new Color(0.28f, 0.34f, 0.42f, 0.95f);
        private Color _colFunds = new Color(1f, 0.86f, 0.30f, 1f);
        private Color _colText = new Color(0.92f, 0.95f, 1f, 1f);
        private Color _colMutedText = new Color(0.60f, 0.66f, 0.72f, 1f);
        private Color _colPowerSupply = new Color(0.18f, 0.78f, 0.28f, 1f);
        private Color _colPowerDemand = new Color(0.88f, 0.20f, 0.18f, 1f);
        private Color _colHotkeyBg = new Color(0.05f, 0.06f, 0.09f, 0.95f);
        private Color _colHotkeyText = new Color(1f, 0.86f, 0.30f, 1f);
        private Color _colError = new Color(1f, 0.42f, 0.38f, 1f);
        private Color _colSuccess = new Color(0.68f, 0.88f, 0.74f, 1f);
        private int _sliceBorderPx = 14;
        private float _moduleGapPx = 6f;
        private bool _showCardFooterOverlay = true;
        private float _radarToGridOverlapPx = 4f;
        private float _connectorHeightPx = 26f;
        private float _auxBarWidthPx = 352f;
        private float _auxBarHeightPx = 54f;
        private string _overrideThemeId;
        private bool _auxBarOpen;

        public UiThemeSpec ActiveTheme => _activeTheme;

        public void SetThemeOverride(string uiThemeId)
        {
            _overrideThemeId = uiThemeId;
            ResolveActiveTheme();
        }

        // Reusable textures & styles (0 per-frame allocations)
        private Texture2D _pixel;
        private Texture2D _radarTex;
        private Color32[] _radarBasePixels;
        private Color32[] _radarFramePixels;
        private float _nextRadarRefreshTime;
        private bool _radarDragging;
        private bool _escMenuOpen;

        private string _hoverTitle;
        private string _hoverBody;
        private float _hoverY;

        private GUIStyle _headerStyle;
        private GUIStyle _fundsStyle;
        private GUIStyle _smallStyle;
        private GUIStyle _centerBoldStyle;
        private GUIStyle _cardTitleStyle;
        private GUIStyle _cardCostStyle;
        private GUIStyle _tooltipBodyStyle;
        private bool _stylesBuilt;

        private Color _factionAccent = new Color(0.22f, 0.56f, 0.96f, 1f);
        private string _factionDisplayName = "ALLIES";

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

            if (_world.Database.Factions.TryGetById(_seat.FactionId, out var faction))
            {
                _factionDisplayName = string.IsNullOrWhiteSpace(faction.DisplayName) ? faction.Id : faction.DisplayName;
            }
            else
            {
                _factionDisplayName = _seat.FactionId ?? "ALLIES";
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
                _tabEntities[(int)ClassifyTab(spec)].Add(spec);
            }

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

        private void ResolveActiveTheme()
        {
            UiThemeSpec resolved = null;
            var db = _world?.Database;
            if (db != null && db.UiThemes != null)
            {
                if (!string.IsNullOrWhiteSpace(_overrideThemeId))
                {
                    db.UiThemes.TryGetById(_overrideThemeId, out resolved);
                }
                if (resolved == null && _seat != null && db.Factions.TryGetById(_seat.FactionId, out var fac) &&
                    !string.IsNullOrWhiteSpace(fac.UiThemeId))
                {
                    db.UiThemes.TryGetById(fac.UiThemeId, out resolved);
                }
                if (resolved == null && db.UiThemes.Count > 0)
                {
                    resolved = db.UiThemes[0];
                }
            }

            _activeTheme = resolved ?? new UiThemeSpec();
            var c = _activeTheme.Colors ?? new UiThemeColorsSpec();
            var l = _activeTheme.Layout ?? new UiThemeLayoutSpec();

            _colPanelBg = CncShaderIds.ParseHex(c.PanelBgHex, new Color(0.08f, 0.10f, 0.13f, 1f));
            _colPanelBg.a = Mathf.Clamp01(c.PanelBgAlpha);
            _colInstrumentBg = CncShaderIds.ParseHex(c.InstrumentBgHex, new Color(0.03f, 0.04f, 0.06f, 1f));
            _colCardBg = CncShaderIds.ParseHex(c.CardBgHex, new Color(0.13f, 0.16f, 0.22f, 1f));
            _colCardDisabledBg = CncShaderIds.ParseHex(c.CardDisabledBgHex, new Color(0.10f, 0.10f, 0.12f, 1f));
            _colBorder = CncShaderIds.ParseHex(c.BorderHex, new Color(0.28f, 0.34f, 0.42f, 1f));
            if (!string.IsNullOrWhiteSpace(c.AccentHex))
            {
                _factionAccent = CncShaderIds.ParseHex(c.AccentHex, _factionAccent);
            }
            _colFunds = CncShaderIds.ParseHex(c.FundsTextHex, new Color(1f, 0.86f, 0.30f, 1f));
            _colText = CncShaderIds.ParseHex(c.TextHex, new Color(0.92f, 0.95f, 1f, 1f));
            _colMutedText = CncShaderIds.ParseHex(c.MutedTextHex, new Color(0.60f, 0.66f, 0.72f, 1f));
            _colPowerSupply = CncShaderIds.ParseHex(c.PowerSupplyHex, new Color(0.18f, 0.78f, 0.28f, 1f));
            _colPowerDemand = CncShaderIds.ParseHex(c.PowerDemandHex, new Color(0.88f, 0.20f, 0.18f, 1f));
            _colHotkeyBg = CncShaderIds.ParseHex(c.HotkeyBadgeBgHex, new Color(0.05f, 0.06f, 0.09f, 1f));
            _colHotkeyText = CncShaderIds.ParseHex(c.HotkeyTextHex, new Color(1f, 0.86f, 0.30f, 1f));
            _colError = CncShaderIds.ParseHex(c.ErrorHex, new Color(1f, 0.42f, 0.38f, 1f));
            _colSuccess = CncShaderIds.ParseHex(c.SuccessHex, new Color(0.68f, 0.88f, 0.74f, 1f));

            _sliceBorderPx = Mathf.Clamp(l.SliceBorderPx, 2, 48);
            _moduleGapPx = Mathf.Clamp(l.ModuleGapPx, 0f, 16f);
            _showCardFooterOverlay = l.ShowCardFooterOverlay;
            _radarToGridOverlapPx = Mathf.Clamp(l.RadarToGridOverlapPx, 0f, 16f);
            _connectorHeightPx = Mathf.Clamp(l.ConnectorHeightPx, 12f, 48f);
            _auxBarWidthPx = Mathf.Clamp(l.AuxBarWidthPx, 200f, 520f);
            _auxBarHeightPx = Mathf.Clamp(l.AuxBarHeightPx, 36f, 84f);
            _stylesBuilt = false; // refresh cached style text colors cleanly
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
            if (string.Equals(cat, "Infantry", StringComparison.OrdinalIgnoreCase)) return CncSidebarTab.Infantry;
            if (string.Equals(cat, "Aircraft", StringComparison.OrdinalIgnoreCase) || string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                return CncSidebarTab.Aircraft;
            if (string.Equals(cat, "Naval", StringComparison.OrdinalIgnoreCase) || string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase))
                return CncSidebarTab.Naval;
            return CncSidebarTab.Vehicles;
        }

        private static float UiScale => Mathf.Max(0.6f, Screen.height / ReferenceHeight);

        private Rect R(float panelX, float x, float y, float w, float h) => new Rect(panelX + x, y, w, h);

        private void Update()
        {
            if (_world == null || _seat == null) return;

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
            {
                CncInputReader.RegisterUiBlockingRect("CncEscMenu", new Rect(0f, 0f, Screen.width, Screen.height));
            }
            else
            {
                CncInputReader.UnregisterUiBlockingRect("CncEscMenu");
            }
        }

        private bool IsTexturedRa3Mode =>
            _activeTheme?.Textures != null &&
            !string.IsNullOrWhiteSpace(_activeTheme.Textures.RadarFrameUri) &&
            !string.IsNullOrWhiteSpace(_activeTheme.Textures.BuildGridFrameUri) &&
            !string.IsNullOrWhiteSpace(_activeTheme.Textures.SelectionFrameUri);

        private void UpdateInputBlockingRects()
        {
            float s = UiScale;
            float vw = Screen.width / s;
            float vh = Screen.height / s;

            if (IsTexturedRa3Mode)
            {
                float radX = vw - 340f;
                CncInputReader.RegisterUiBlockingRect("CncSidebarMain", new Rect(radX * s, 0f, 340f * s, 380f * s));
                bool gridOpen = _catalogExpanded && _tabEntities[(int)_activeTab] != null && _tabEntities[(int)_activeTab].Count > 0;
                if (gridOpen)
                {
                    float gridX = radX + 340f * 0.285f;
                    float gridW = vw - gridX;
                    float gridH = gridW / 0.6176f;
                    float gridY = 380f - _radarToGridOverlapPx;
                    CncInputReader.RegisterUiBlockingRect("CncSidebarGrid", new Rect(gridX * s, gridY * s, gridW * s, gridH * s));
                }
                else
                {
                    CncInputReader.UnregisterUiBlockingRect("CncSidebarGrid");
                }

                float selX = vw - 300f;
                float selY = vh - 238f;
                CncInputReader.RegisterUiBlockingRect("CncSidebarSelection", new Rect(selX * s, selY * s, 300f * s, 238f * s));

                if (_auxBarOpen)
                {
                    float toggleLeft = selX + 300f * 0.165f;
                    float auxX = toggleLeft - _auxBarWidthPx - 2f;
                    float auxY = vh - _auxBarHeightPx - 6f;
                    CncInputReader.RegisterUiBlockingRect("CncSidebarAuxBar", new Rect(auxX * s, auxY * s, _auxBarWidthPx * s, _auxBarHeightPx * s));
                }
                else
                {
                    CncInputReader.UnregisterUiBlockingRect("CncSidebarAuxBar");
                }

                if (!string.IsNullOrWhiteSpace(_activeTheme.Textures?.ExpPanelUri))
                {
                    CncInputReader.RegisterUiBlockingRect("CncSidebarExpPanel", new Rect(0f, (vh - 86f) * s, 235f * s, 86f * s));
                }
                else
                {
                    CncInputReader.UnregisterUiBlockingRect("CncSidebarExpPanel");
                }
                return;
            }

            CncInputReader.UnregisterUiBlockingRect("CncSidebarGrid");
            CncInputReader.UnregisterUiBlockingRect("CncSidebarAuxBar");
            CncInputReader.UnregisterUiBlockingRect("CncSidebarExpPanel");
            float panelX = vw - ReferenceWidth;
            bool catalogOpen = _catalogExpanded && _tabEntities[(int)_activeTab] != null && _tabEntities[(int)_activeTab].Count > 0;
            float mainH = catalogOpen ? 800f : 436f;
            CncInputReader.RegisterUiBlockingRect("CncSidebarMain", new Rect(panelX * s, 0f, ReferenceWidth * s, mainH * s));

            bool hasSelection = _humanInput != null && _humanInput.SelectedEntityIds.Count > 0;
            if (hasSelection)
            {
                float selY = vh - 280f;
                CncInputReader.RegisterUiBlockingRect("CncSidebarSelection", new Rect(panelX * s, selY * s, ReferenceWidth * s, 280f * s));
            }
            else
            {
                CncInputReader.UnregisterUiBlockingRect("CncSidebarSelection");
            }
        }

        private void OnDisable()
        {
            CncInputReader.UnregisterUiBlockingRect("CncSidebarMain");
            CncInputReader.UnregisterUiBlockingRect("CncSidebarGrid");
            CncInputReader.UnregisterUiBlockingRect("CncSidebarAuxBar");
            CncInputReader.UnregisterUiBlockingRect("CncSidebarSelection");
            CncInputReader.UnregisterUiBlockingRect("CncSidebarExpPanel");
            CncInputReader.UnregisterUiBlockingRect("CncEscMenu");
            _escMenuOpen = false;
            _auxBarOpen = false;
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
            _headerStyle.normal.textColor = _colText;

            _fundsStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 21,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft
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
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true
            };
            _centerBoldStyle.normal.textColor = Color.white;

            _cardTitleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.UpperLeft,
                wordWrap = true
            };
            _cardTitleStyle.normal.textColor = Color.white;

            _cardCostStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.LowerRight
            };
            _cardCostStyle.normal.textColor = new Color(1f, 0.84f, 0.28f, 1f);

            _tooltipBodyStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                wordWrap = true,
                alignment = TextAnchor.UpperLeft
            };
            _tooltipBodyStyle.normal.textColor = new Color(0.86f, 0.90f, 0.94f, 1f);
        }

        private void OnGUI()
        {
            if (_world == null || _seat == null || _humanInput == null || _pixel == null) return;
            EnsureStyles();

            var obs = _humanInput.CachedObservation;
            if (obs == null) return;

            float s = UiScale;
            float vw = Screen.width / s;
            float vh = Screen.height / s;
            float panelX = vw - ReferenceWidth;

            var prevMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));

            _hoverTitle = null;
            _hoverBody = null;

            if (IsTexturedRa3Mode)
            {
                DrawAuthenticRa3Hud(vw, vh, obs);
            }
            else
            {
                // =========================================================
                // FALLBACK PROCEDURAL 3-MODULE SIDEBAR (when no frame textures are set)
                // =========================================================
                Rect radarModule = R(panelX, 0f, 0f, ReferenceWidth, 360f - _moduleGapPx * 0.5f);
                DrawModuleFrame(radarModule);
                DrawHeaderBar(panelX, obs);
                DrawDualTrackPowerGauge(panelX, obs.Economy);
                DrawSquareRadar(panelX);

                bool catalogOpen = _catalogExpanded && _tabEntities[(int)_activeTab] != null && _tabEntities[(int)_activeTab].Count > 0;
                float mod2Top = 360f + _moduleGapPx * 0.5f;
                Rect catalogModule = R(panelX, 0f, mod2Top, ReferenceWidth, (catalogOpen ? 440f : 76f) - _moduleGapPx);
                DrawModuleFrame(catalogModule);
                DrawSixCategoryTabs(panelX);
                if (catalogOpen)
                {
                    DrawThreeByThreeCatalog(panelX, obs.Economy.Funds);
                }

                DrawFeedbackStrip(panelX, catalogModule.yMax - 22f);

                if (_humanInput.SelectedEntityIds.Count > 0)
                {
                    Rect selModule = new Rect(panelX, vh - 280f + _moduleGapPx * 0.5f, ReferenceWidth, 280f - _moduleGapPx * 0.5f);
                    DrawSelectionModule(selModule);
                }
            }

            // Passive hover tooltip floating to the left of the sidebar
            if (!string.IsNullOrEmpty(_hoverTitle) && !_escMenuOpen)
            {
                DrawHoverTooltip(IsTexturedRa3Mode ? vw - 344f : panelX, vh);
            }

            if (_escMenuOpen)
            {
                DrawEscSystemMenu(vw, vh);
            }

            GUI.matrix = prevMatrix;
        }

        private static Rect SubRect(Rect parent, float nx, float ny, float nw, float nh) =>
            new Rect(parent.x + parent.width * nx, parent.y + parent.height * ny, parent.width * nw, parent.height * nh);

        private void DrawAuthenticRa3Hud(float vw, float vh, SeatObservationSnapshot obs)
        {
            var texSpec = _activeTheme.Textures;
            var radarFrame = TryGetUiTexture(texSpec.RadarFrameUri);
            var gridFrame = TryGetUiTexture(texSpec.BuildGridFrameUri);
            var selFrame = TryGetUiTexture(texSpec.SelectionFrameUri);

            // =================================================================
            // 1. TOP-RIGHT RADAR CHASSIS (340 x 380, exact 1040:1160 RA3 ratio)
            // =================================================================
            Rect rad = new Rect(vw - 340f, 0f, 340f, 380f);
            Rect radarHole = SubRect(rad, 0.180f, 0.038f, 0.780f, 0.702f);
            DrawSolid(radarHole, new Color(0.02f, 0.03f, 0.05f, 1f));
            if (_radarTex != null)
            {
                GUI.DrawTexture(radarHole, _radarTex, ScaleMode.StretchToFill);
            }
            HandleRadarInteraction(radarHole);

            if (radarFrame != null)
            {
                GUI.DrawTexture(rad, radarFrame, ScaleMode.StretchToFill);
            }

            // Left vertical power bar inside chassis channel (0.082..0.120, 0.048..0.710)
            Rect pwrCh = SubRect(rad, 0.082f, 0.048f, 0.038f, 0.662f);
            var econ = obs.Economy;
            float maxPwr = Mathf.Max(50f, econ.PowerProduced, econ.PowerConsumed);
            float supH = pwrCh.height * Mathf.Clamp01(econ.PowerProduced / maxPwr);
            float demY = pwrCh.yMax - pwrCh.height * Mathf.Clamp01(econ.PowerConsumed / maxPwr);
            Color pwrCol = econ.IsLowPower ? _colPowerDemand : _colPowerSupply;
            DrawSolid(new Rect(pwrCh.x, pwrCh.yMax - supH, pwrCh.width, supH), pwrCol);
            DrawSolid(new Rect(pwrCh.x - 1f, demY - 1f, pwrCh.width + 2f, 2f), Color.white);
            RegisterHover(pwrCh, "电力仪表 (Power)", $"发电: {econ.PowerProduced} | 耗电: {econ.PowerConsumed}\n状态: {(econ.IsLowPower ? "低电警告！" : "正常")}");

            // Row 1 Tool Buttons: Repair / Sell / Power
            DrawRa3ToolButton(SubRect(rad, 0.145f, 0.782f, 0.140f, 0.068f), "Repair", "修理模式", "建筑修理工具（后续接入修理逻辑）。");
            DrawRa3ToolButton(SubRect(rad, 0.295f, 0.782f, 0.142f, 0.068f), "Sell", "变卖建筑", "建筑变卖工具（后续接入变卖逻辑）。");
            DrawRa3ToolButton(SubRect(rad, 0.448f, 0.782f, 0.142f, 0.068f), "Power", "电力开关", "开关建筑供电（后续接入断电逻辑）。");

            // Row 1 Funds LCD
            Rect fundsLcd = SubRect(rad, 0.658f, 0.784f, 0.292f, 0.064f);
            var prevFundsAlign = _fundsStyle.alignment;
            int prevFundsSize = _fundsStyle.fontSize;
            _fundsStyle.alignment = TextAnchor.MiddleRight;
            _fundsStyle.fontSize = 18;
            GUI.Label(new Rect(fundsLcd.x, fundsLcd.y, fundsLcd.width - 8f, fundsLcd.height), econ.Funds.ToString("N0", CultureInfo.InvariantCulture), _fundsStyle);
            _fundsStyle.alignment = prevFundsAlign;
            _fundsStyle.fontSize = prevFundsSize;
            RegisterHover(fundsLcd, "资金 (Funds)", $"当前可用资金: ${econ.Funds:N0}");

            // Row 2 Collapse Button + 6 RA3 Category Tabs
            Rect colBtn = SubRect(rad, 0.146f, 0.878f, 0.108f, 0.092f);
            var colTex = TryGetUiTexture(_catalogExpanded ? texSpec.CollapseIconOnUri : texSpec.CollapseIconUri);
            if (colTex != null) GUI.DrawTexture(colBtn, colTex, ScaleMode.ScaleToFit);
            if (GUI.Button(colBtn, GUIContent.none, GUIStyle.none)) _catalogExpanded = !_catalogExpanded;
            RegisterHover(colBtn, "折叠/展开建造栏", "点击收起或展开下方 3×5 建造面板。");

            for (int i = 0; i < TabIconKeys.Length; i++)
            {
                Rect tr = SubRect(rad, 0.288f + i * 0.1125f, 0.878f, 0.106f, 0.092f);
                bool active = _catalogExpanded && (int)_activeTab == i;
                string uri = null;
                if (active && texSpec.CategoryIconOnUris != null) texSpec.CategoryIconOnUris.TryGetValue(TabIconKeys[i], out uri);
                if (string.IsNullOrEmpty(uri) && texSpec.CategoryIconUris != null) texSpec.CategoryIconUris.TryGetValue(TabIconKeys[i], out uri);
                var tTex = TryGetUiTexture(uri);
                if (tTex != null)
                {
                    GUI.DrawTexture(tr, tTex, ScaleMode.ScaleToFit);
                }
                else
                {
                    GUI.Label(tr, TabShortTags[i], _smallStyle);
                }
                if (GUI.Button(tr, GUIContent.none, GUIStyle.none))
                {
                    if ((int)_activeTab == i) _catalogExpanded = !_catalogExpanded;
                    else { _activeTab = (CncSidebarTab)i; _catalogExpanded = true; }
                }
                int cnt = _tabEntities[i]?.Count ?? 0;
                RegisterHover(tr, $"{TabLabels[i]} ({TabShortTags[i]})", $"可用项: {cnt}\n点击切换分类；再次点击折叠建造栏。");
            }

            // =================================================================
            // 2. SEAMLESS 3x5 BUILD GRID CHASSIS (ALIGNED TO TAB 0 LEFT EDGE!)
            // =================================================================
            var activeList = _tabEntities[(int)_activeTab];
            if (_catalogExpanded && activeList != null && activeList.Count > 0)
            {
                float gridX = rad.x + rad.width * 0.285f;
                float gridW = vw - gridX;
                float gridH = gridW / 0.6176f;
                float gridY = rad.yMax - _radarToGridOverlapPx;
                Rect grid = new Rect(gridX, gridY, gridW, gridH);
                if (gridFrame != null)
                {
                    GUI.DrawTexture(grid, gridFrame, ScaleMode.StretchToFill);
                }

                // Subtle golden outer border on left/bottom/right of Build Grid to continue tab_conn seamlessly
                Color goldEdge = new Color(0.95f, 0.76f, 0.16f, 0.92f);
                DrawSolid(new Rect(grid.x, grid.y, 1.5f, grid.height), goldEdge);
                DrawSolid(new Rect(grid.xMax - 1.5f, grid.y, 1.5f, grid.height), goldEdge);
                DrawSolid(new Rect(grid.x, grid.yMax - 1.5f, grid.width, 1.5f), goldEdge);

                // Golden tab connector aligned pixel-perfectly to Tab 0..5 width & sitting directly on gridY
                int tabIdx = (int)_activeTab;
                Texture2D connTex = (texSpec.TabConnectorUris != null && tabIdx >= 0 && tabIdx < texSpec.TabConnectorUris.Count)
                    ? TryGetUiTexture(texSpec.TabConnectorUris[tabIdx])
                    : null;
                if (connTex != null)
                {
                    float connW = rad.width * 0.683f;
                    float connH = rad.height * 0.125f;
                    Rect connOverlay = new Rect(gridX, rad.y + rad.height * 0.870f, connW, connH);
                    GUI.DrawTexture(connOverlay, connTex, ScaleMode.StretchToFill);
                }

                // Queue Header text inside top strip
                Rect qHdr = SubRect(grid, 0.14f, 0.014f, 0.72f, 0.052f);
                _smallStyle.normal.textColor = _colFunds;
                GUI.Label(qHdr, $"{TabLabels[(int)_activeTab]}  ({activeList.Count})", _smallStyle);

                var hoverFrameTex = TryGetUiTexture(texSpec.CardSelectedFrameUri);
                int maxSlots = Mathf.Min(15, activeList.Count);
                for (int i = 0; i < maxSlots; i++)
                {
                    var spec = activeList[i];
                    int col = i % 3;
                    int row = i / 3;
                    Rect cell = SubRect(grid, 0.084f + col * 0.292f, 0.098f + row * 0.173f, 0.258f, 0.153f);

                    bool isStruct = string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                    bool isActivePlacement = isStruct && string.Equals(_humanInput.ActiveBuildStructureId, spec.Id, StringComparison.OrdinalIgnoreCase);
                    bool canAfford = econ.Funds >= spec.Cost;
                    bool isHovered = Event.current != null && cell.Contains(Event.current.mousePosition);
                    GetQueueInfo(spec.Id, out int queuedCount, out float activeProgress);

                    var cameoTex = TryGetUiTexture(spec.IconUri);
                    if (cameoTex != null)
                    {
                        GUI.DrawTexture(cell, cameoTex, ScaleMode.ScaleAndCrop);
                    }
                    else
                    {
                        DrawSolid(cell, _colCardBg);
                        GUI.Label(cell, spec.DisplayName, _cardTitleStyle);
                    }

                    if (!canAfford)
                    {
                        DrawSolid(cell, new Color(0f, 0f, 0f, 0.48f));
                    }

                    if (activeProgress > 0.001f)
                    {
                        float remH = cell.height * (1f - activeProgress);
                        DrawSolid(new Rect(cell.x, cell.y, cell.width, remH), new Color(0f, 0f, 0f, 0.50f));
                        DrawSolid(new Rect(cell.x, cell.yMax - 3f, cell.width * activeProgress, 3f), new Color(0.25f, 0.95f, 0.48f, 1f));
                    }

                    if ((isHovered || isActivePlacement) && hoverFrameTex != null)
                    {
                        GUI.DrawTexture(new Rect(cell.x - 3f, cell.y - 3f, cell.width + 6f, cell.height + 6f), hoverFrameTex, ScaleMode.StretchToFill);
                    }

                    // Compact clean cost pill in bottom-right corner (never covers full Cameo art!)
                    Rect costPill = new Rect(cell.xMax - 40f, cell.yMax - 15f, 39f, 14f);
                    DrawSolid(costPill, new Color(0.02f, 0.03f, 0.05f, 0.82f));
                    _cardCostStyle.fontSize = 10;
                    _cardCostStyle.normal.textColor = canAfford ? _colFunds : _colError;
                    GUI.Label(new Rect(costPill.x, costPill.y - 1f, costPill.width - 2f, costPill.height + 2f), $"${spec.Cost}", _cardCostStyle);
                    _cardCostStyle.fontSize = 11;

                    if (queuedCount > 0)
                    {
                        Rect qBadge = new Rect(cell.xMax - 20f, cell.y + 2f, 18f, 16f);
                        DrawSolid(qBadge, _factionAccent);
                        _smallStyle.normal.textColor = Color.white;
                        GUI.Label(qBadge, queuedCount.ToString(), _smallStyle);
                    }

                    if (GUI.Button(cell, GUIContent.none, GUIStyle.none))
                    {
                        if (isStruct) _humanInput.BeginBuildPlacement(spec.Id);
                        else _humanInput.SubmitProduce(spec.Id);
                    }

                    if (isHovered)
                    {
                        _hoverTitle = string.IsNullOrWhiteSpace(spec.DisplayName) ? spec.Id : spec.DisplayName;
                        _hoverBody = $"费用: ${spec.Cost} | 耗时: {spec.BuildTimeSec:F0}s\n生命: {spec.MaxHp:F0} | 护甲: {spec.ArmorType}" +
                                     (spec.PowerDelta != 0 ? $"\n电力: {spec.PowerDelta:+0;-0;0}" : string.Empty) +
                                     (!string.IsNullOrEmpty(spec.DeployIntoEntityId) ? "\n主动技能 (F): 可部署 / 收纳变形" : string.Empty);
                        _hoverY = cell.y;
                    }
                }
            }

            // =================================================================
            // 3. BOTTOM-RIGHT SELECTION CHASSIS (300 x 238, exact 780:620 RA3 ratio)
            // =================================================================
            Rect sel = new Rect(vw - 300f, vh - 238f, 300f, 238f);
            if (selFrame != null)
            {
                GUI.DrawTexture(sel, selFrame, ScaleMode.StretchToFill);
            }

            // Query current selection
            var selIds = _humanInput.SelectedEntityIds;
            SimEntity primary = null;
            float totalHp = 0f, totalMaxHp = 0f;
            bool hasDeployOrPack = false, deployTargetIsStruct = false;
            if (selIds.Count > 0)
            {
                var ents = _world.Entities;
                for (int i = 0; i < ents.Count; i++)
                {
                    var e = ents[i];
                    if (!e.IsAlive) continue;
                    bool matched = false;
                    for (int j = 0; j < selIds.Count; j++) { if (selIds[j] == e.EntityId) { matched = true; break; } }
                    if (!matched) continue;
                    primary ??= e;
                    totalHp += e.Hp;
                    totalMaxHp += e.MaxHp;
                    if (!string.IsNullOrEmpty(e.Spec.DeployIntoEntityId))
                    {
                        hasDeployOrPack = true;
                        if (_world.Database.Entities.TryGetById(e.Spec.DeployIntoEntityId, out var tDef))
                            deployTargetIsStruct = string.Equals(tDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }

            // Top LCD Bar: Selected name + HP bar (or Faction + status feedback when idle)
            Rect topLcd = SubRect(sel, 0.115f, 0.068f, 0.785f, 0.122f);
            if (primary != null)
            {
                string selTitle = selIds.Count > 1 ? $"{primary.Spec.DisplayName} ×{selIds.Count}" : primary.Spec.DisplayName;
                _smallStyle.alignment = TextAnchor.MiddleLeft;
                _smallStyle.normal.textColor = _colText;
                GUI.Label(new Rect(topLcd.x + 6f, topLcd.y, topLcd.width - 76f, topLcd.height - 6f), selTitle, _smallStyle);
                _smallStyle.alignment = TextAnchor.MiddleRight;
                GUI.Label(new Rect(topLcd.x, topLcd.y, topLcd.width - 6f, topLcd.height - 6f), $"{totalHp:F0}/{totalMaxHp:F0}", _smallStyle);
                _smallStyle.alignment = TextAnchor.MiddleCenter;

                float hpRatio = totalMaxHp > 0f ? Mathf.Clamp01(totalHp / totalMaxHp) : 0f;
                DrawSolid(new Rect(topLcd.x + 4f, topLcd.yMax - 5f, (topLcd.width - 8f) * hpRatio, 4f),
                    Color.Lerp(_colPowerDemand, _colPowerSupply, hpRatio));
            }
            else
            {
                _smallStyle.alignment = TextAnchor.MiddleLeft;
                _smallStyle.normal.textColor = _humanInput.LastAckIsError ? _colError : _colSuccess;
                GUI.Label(new Rect(topLcd.x + 6f, topLcd.y, topLcd.width - 12f, topLcd.height), _humanInput.LastAckStatus ?? _factionDisplayName, _smallStyle);
                _smallStyle.alignment = TextAnchor.MiddleCenter;
            }

            // Right Big Screen: Selected Unit Cameo OR Active Faction Emblem (just like RA3!)
            Rect bigScreen = SubRect(sel, 0.402f, 0.222f, 0.506f, 0.474f);
            DrawSolid(bigScreen, new Color(0.04f, 0.05f, 0.07f, 1f));
            if (primary != null)
            {
                string pUri = !string.IsNullOrEmpty(primary.Spec.PortraitUri) ? primary.Spec.PortraitUri : primary.Spec.IconUri;
                var pTex = TryGetUiTexture(pUri);
                if (pTex != null) GUI.DrawTexture(bigScreen, pTex, ScaleMode.ScaleAndCrop);
            }
            else
            {
                var emblemTex = TryGetUiTexture(texSpec.FactionEmblemUri);
                if (emblemTex != null) GUI.DrawTexture(bigScreen, emblemTex, ScaleMode.ScaleToFit);
            }

            // Left Big Square Honeycomb Socket: Active Ability (F)
            Rect abilRect = SubRect(sel, 0.122f, 0.232f, 0.226f, 0.296f);
            if (primary != null)
            {
                string abilKey = hasDeployOrPack ? (deployTargetIsStruct ? "Deploy" : "Pack") : "Ability";
                string abilUri = null;
                texSpec.SkillIconUris?.TryGetValue(abilKey, out abilUri);
                var abilTex = TryGetUiTexture(abilUri);
                if (abilTex != null) GUI.DrawTexture(abilRect, abilTex, ScaleMode.ScaleAndCrop);
                if (!hasDeployOrPack) DrawSolid(abilRect, new Color(0f, 0f, 0f, 0.55f));

                Rect fBadge = new Rect(abilRect.x + 2f, abilRect.y + 2f, 18f, 16f);
                DrawSolid(fBadge, _colHotkeyBg);
                DrawBorder(fBadge, _factionAccent);
                _smallStyle.normal.textColor = _colHotkeyText;
                GUI.Label(fBadge, "F", _smallStyle);

                if (hasDeployOrPack && GUI.Button(abilRect, GUIContent.none, GUIStyle.none))
                {
                    _humanInput.TriggerActiveAbility();
                }
                RegisterHover(abilRect, hasDeployOrPack ? (deployTargetIsStruct ? "部署建造厂 (F)" : "收纳回 MCV (F)") : "主动技能 (F)",
                    hasDeployOrPack ? "按 F 或点击立即执行部署/收纳。" : "当前选中单位无额外主动技能。");
            }

            // Standalone vertical 《 / 》 Auxiliary Bar Toggle in the exact left notch of hud_selection_frame
            Rect auxToggleRect = SubRect(sel, 0.165f, 0.755f, 0.128f, 0.190f);
            DrawSolid(auxToggleRect, _auxBarOpen ? Color.Lerp(_colCardBg, _factionAccent, 0.45f) : _colCardBg);
            DrawBorder(auxToggleRect, _auxBarOpen ? _factionAccent : _colBorder);
            _centerBoldStyle.normal.textColor = _colFunds;
            GUI.Label(auxToggleRect, _auxBarOpen ? "»" : "«", _centerBoldStyle);
            _centerBoldStyle.normal.textColor = _colText;
            if (GUI.Button(auxToggleRect, GUIContent.none, GUIStyle.none))
            {
                _auxBarOpen = !_auxBarOpen;
            }
            RegisterHover(auxToggleRect, _auxBarOpen ? "收起辅助指令栏 (»)" : "展开辅助指令栏 («)", "展开或收起左侧 RA3 高级姿态/微操辅助栏。");

            // Authentic RA3 Bottom 4 Sockets: Attack-Move / Stop / Guard(Force-Atk) / Help(Menu)
            bool hasSel = primary != null;
            DrawRa3BottomCommand(SubRect(sel, 0.312f, 0.762f, 0.138f, 0.176f), _humanInput.IsAttackMoveArmed ? "AttackMoveOn" : "AttackMove", "攻击移动 (A+左键)", "按 A 或点击后左键地面攻击移动。", hasSel, () => _humanInput.ArmAttackMove());
            DrawRa3BottomCommand(SubRect(sel, 0.462f, 0.762f, 0.138f, 0.176f), "Stop", "停止 (S)", "立即停止当前移动与攻击。", hasSel, () => _humanInput.IssueStop());
            DrawRa3BottomCommand(SubRect(sel, 0.612f, 0.762f, 0.138f, 0.176f), "Guard", "警戒 / 强制攻击 (Ctrl+左键)", "点击设为警戒姿态；按住 Ctrl + 左键强打地面或敌我目标。", hasSel, () =>
            {
                if (_humanInput.SelectedEntityIds.Count > 0)
                {
                    _seat.SubmitCommand(new SeatCommand
                    {
                        CommandId = "cmd_guard",
                        SeatId = _seat.SeatId,
                        Kind = SeatCommandKind.SetReflexStance,
                        EntityIds = new List<int>(_humanInput.SelectedEntityIds),
                        StanceTag = "Default"
                    });
                }
            });
            DrawRa3BottomCommand(SubRect(sel, 0.762f, 0.762f, 0.138f, 0.176f), "Help", "系统菜单 (Esc)", "打开暂停 / 重开 / 退出游戏菜单。", true, () => _escMenuOpen = !_escMenuOpen);

            // Expandable Auxiliary Command Bar flush to the left of the « toggle button
            if (_auxBarOpen)
            {
                DrawRa3AuxiliaryBar(auxToggleRect.x, vh, texSpec);
            }

            // =================================================================
            // 4. BOTTOM-LEFT PROTOCOL / EXPERIENCE PANEL (hud_exp_panel.png)
            // =================================================================
            var expTex = TryGetUiTexture(texSpec.ExpPanelUri);
            if (expTex != null)
            {
                Rect expRect = new Rect(0f, vh - 86f, 235f, 86f);
                GUI.DrawTexture(expRect, expTex, ScaleMode.StretchToFill);
                RegisterHover(expRect, "机密协议 / 指挥官等级", "RA3 科技协议与指挥官经验槽位（后续接入超级武器/支援协议）。");
            }
        }

        private static readonly (string Key, string Title, string Desc, string StanceTag)[] AuxButtons =
        {
            ("Aggressive", "侵略姿态", "主动追击并全力攻击范围内所有敌军。", "Aggressive"),
            ("Guard",      "警戒姿态", "在当前位置附近自动迎击接近的敌军。", "Default"),
            ("HoldGround", "固守阵地", "原地坚守不追击，优先远程风筝/防御。", "KiteAtMaxRange"),
            ("HoldFire",   "停火 / 规避", "低血量自动后撤规避火力。", "AutoRetreatLowHp"),
            ("Stop",       "停止 (S)", "立即停止当前移动与攻击指令。", null),
            ("Waypoint",   "攻击移动 (A)", "按 A 或点击后左键地面攻击移动。", null),
            ("Planning",   "强制攻击 (Ctrl+左键)", "按住 Ctrl + 左键强打地面或敌我任意单位。", null),
            ("Formation",  "阵型展开", "利用空间网格自动保持队列间距。", null),
        };

        private void DrawRa3AuxiliaryBar(float anchorRightX, float vh, UiThemeTexturesSpec texSpec)
        {
            float auxX = anchorRightX - _auxBarWidthPx - 2f;
            float auxY = vh - _auxBarHeightPx - 6f;
            Rect bar = new Rect(auxX, auxY, _auxBarWidthPx, _auxBarHeightPx);

            var frameTex = TryGetUiTexture(texSpec.AuxBarFrameUri);
            if (frameTex != null)
            {
                GUI.DrawTexture(bar, frameTex, ScaleMode.StretchToFill);
            }
            else
            {
                DrawModuleFrame(bar);
            }

            float padX = 12f;
            float padY = 8f;
            float usableW = bar.width - padX * 2f;
            float slotStep = usableW / AuxButtons.Length;
            float btnSize = Mathf.Min(slotStep - 4f, bar.height - padY * 2f);

            for (int i = 0; i < AuxButtons.Length; i++)
            {
                var item = AuxButtons[i];
                Rect br = new Rect(bar.x + padX + i * slotStep + (slotStep - btnSize) * 0.5f, bar.y + (bar.height - btnSize) * 0.5f, btnSize, btnSize);
                string uri = null;
                texSpec.AuxButtonUris?.TryGetValue(item.Key, out uri);
                var bTex = TryGetUiTexture(uri);
                if (bTex != null)
                {
                    GUI.DrawTexture(br, bTex, ScaleMode.ScaleToFit);
                }
                else
                {
                    DrawCardSurface(br, false, false);
                    GUI.Label(br, item.Key.Substring(0, 2), _smallStyle);
                }

                if (GUI.Button(br, GUIContent.none, GUIStyle.none))
                {
                    if (item.Key == "Stop")
                    {
                        _humanInput.IssueStop();
                    }
                    else if (item.Key == "Waypoint")
                    {
                        _humanInput.ArmAttackMove();
                    }
                    else if (!string.IsNullOrEmpty(item.StanceTag) && _humanInput.SelectedEntityIds.Count > 0)
                    {
                        _seat.SubmitCommand(new SeatCommand
                        {
                            CommandId = $"aux_{item.Key}",
                            SeatId = _seat.SeatId,
                            Kind = SeatCommandKind.SetReflexStance,
                            EntityIds = new List<int>(_humanInput.SelectedEntityIds),
                            StanceTag = item.StanceTag
                        });
                    }
                }
                RegisterHover(br, item.Title, item.Desc);
            }
        }

        private void DrawRa3ToolButton(Rect rect, string toolKey, string title, string desc)
        {
            string uri = null;
            _activeTheme.Textures?.ToolIconUris?.TryGetValue(toolKey, out uri);
            var tex = TryGetUiTexture(uri);
            if (tex != null) GUI.DrawTexture(rect, tex, ScaleMode.ScaleToFit);
            RegisterHover(rect, title, desc);
        }

        private void DrawRa3BottomCommand(Rect rect, string skillKey, string title, string desc, bool enabled, Action onClick)
        {
            string uri = null;
            _activeTheme.Textures?.SkillIconUris?.TryGetValue(skillKey, out uri);
            var tex = TryGetUiTexture(uri);
            if (tex != null) GUI.DrawTexture(rect, tex, ScaleMode.ScaleToFit);
            if (!enabled)
            {
                DrawSolid(rect, new Color(0f, 0f, 0f, 0.55f));
            }
            if (enabled && onClick != null && GUI.Button(rect, GUIContent.none, GUIStyle.none))
            {
                onClick();
            }
            RegisterHover(rect, title, enabled ? desc : desc + "\n（请先选中我方单位）");
        }

        private void DrawHeaderBar(float panelX, SeatObservationSnapshot obs)
        {
            // Faction Badge / Emblem (16, 16, 44, 32)
            Rect badge = R(panelX, 16f, 16f, 44f, 32f);
            var emblemTex = TryGetUiTexture(_activeTheme.Textures?.FactionEmblemUri);
            if (emblemTex != null)
            {
                GUI.DrawTexture(badge, emblemTex, ScaleMode.ScaleToFit);
            }
            else
            {
                DrawSolid(badge, Color.Lerp(_colInstrumentBg, _factionAccent, 0.55f));
                DrawBorder(badge, _factionAccent);
                string tag = _factionDisplayName.Length >= 3 ? _factionDisplayName.Substring(0, 3).ToUpperInvariant() : _factionDisplayName.ToUpperInvariant();
                GUI.Label(badge, tag, _centerBoldStyle);
            }

            // Funds Instrument (64, 16, 198, 32)
            Rect fundsRect = R(panelX, 64f, 16f, 198f, 32f);
            DrawInstrumentSurface(fundsRect);
            string fundsStr = obs.Economy.Funds.ToString("N0", CultureInfo.InvariantCulture);
            GUI.Label(new Rect(fundsRect.x + 10f, fundsRect.y, fundsRect.width - 14f, fundsRect.height), "$ " + fundsStr, _fundsStyle);
            RegisterHover(fundsRect, "资金 (Funds)", $"当前可用资金: $ {fundsStr}\n矿车自动采矿返航持续增加。");

            // Living Units Population (266, 16, 60, 32)
            int livingUnits = CountLivingOwnedUnits();
            Rect popRect = R(panelX, 266f, 16f, 60f, 32f);
            DrawInstrumentSurface(popRect);
            _smallStyle.normal.textColor = _colText;
            GUI.Label(popRect, $"U:{livingUnits}", _smallStyle);
            RegisterHover(popRect, "部队数量", $"当前在场存活我方单位: {livingUnits}");

            // System Menu Button ≡ (332, 16, 32, 32)
            Rect menuRect = R(panelX, 332f, 16f, 32f, 32f);
            DrawSolid(menuRect, _escMenuOpen ? _factionAccent : _colCardBg);
            DrawBorder(menuRect, _factionAccent);
            if (GUI.Button(menuRect, GUIContent.none, GUIStyle.none))
            {
                _escMenuOpen = !_escMenuOpen;
            }
            GUI.Label(menuRect, "≡", _centerBoldStyle);
            RegisterHover(menuRect, "系统菜单 (Esc)", "点击打开暂停 / 重开 / 退出游戏菜单。");
        }

        private void DrawDualTrackPowerGauge(float panelX, SeatEconomyState econ)
        {
            // Exact RA3/CNC_StartAnew vertical dual-track gauge beside Radar: (16, 70, 28, 274)
            Rect outer = R(panelX, 16f, 70f, 28f, 274f);
            DrawSolid(outer, new Color(0.03f, 0.04f, 0.06f, 1f));
            DrawBorder(outer, econ.IsLowPower ? new Color(0.95f, 0.24f, 0.22f, 1f) : new Color(0.30f, 0.36f, 0.44f, 1f));

            float trackTop = outer.y + 4f;
            float trackH = 230f;
            float maxScale = Mathf.Max(50f, econ.PowerProduced, econ.PowerConsumed);

            // Left track = Green Supply, Right track = Red Demand
            float supRatio = Mathf.Clamp01(econ.PowerProduced / maxScale);
            float demRatio = Mathf.Clamp01(econ.PowerConsumed / maxScale);
            float supH = trackH * supRatio;
            float demH = trackH * demRatio;

            DrawSolid(new Rect(outer.x + 3f, trackTop + trackH - supH, 10f, supH), _colPowerSupply);
            DrawSolid(new Rect(outer.x + 15f, trackTop + trackH - demH, 10f, demH), _colPowerDemand);

            // Horizontal segment ticks every 16px
            for (float ty = trackTop + 16f; ty < trackTop + trackH; ty += 16f)
            {
                DrawSolid(new Rect(outer.x + 2f, ty, outer.width - 4f, 1f), new Color(0.03f, 0.04f, 0.06f, 0.85f));
            }

            // Bottom numeric instrument (17, 308, 26, 34): Supply top, Demand bottom
            Rect numBg = R(panelX, 18f, 308f, 24f, 34f);
            DrawSolid(numBg, new Color(0.02f, 0.03f, 0.05f, 1f));
            _smallStyle.normal.textColor = new Color(0.36f, 0.94f, 0.48f, 1f);
            GUI.Label(new Rect(numBg.x - 1f, numBg.y, 26f, 16f), econ.PowerProduced.ToString(), _smallStyle);
            _smallStyle.normal.textColor = new Color(1f, 0.44f, 0.38f, 1f);
            GUI.Label(new Rect(numBg.x - 1f, numBg.y + 16f, 26f, 16f), econ.PowerConsumed.ToString(), _smallStyle);

            RegisterHover(outer, "电力双轨仪", $"发电 (绿): {econ.PowerProduced}\n耗电 (红): {econ.PowerConsumed}\n状态: {(econ.IsLowPower ? "低电警告！" : "供电正常")}");
        }

        private void DrawSquareRadar(float panelX)
        {
            // Radar Screen Frame (56, 62, 308, 290) + Square Map Viewport (73, 70, 274, 274)
            Rect screen = R(panelX, 56f, 62f, 308f, 290f);
            DrawSolid(screen, new Color(0.03f, 0.04f, 0.06f, 1f));
            DrawBorder(screen, _factionAccent * 0.85f);

            Rect viewport = R(panelX, 73f, 70f, 274f, 274f);
            if (_radarTex != null)
            {
                GUI.DrawTexture(viewport, _radarTex, ScaleMode.StretchToFill);
            }
            DrawBorder(viewport, new Color(0.24f, 0.30f, 0.38f, 1f));
            HandleRadarInteraction(viewport);
        }

        private void DrawSixCategoryTabs(float panelX)
        {
            // Exact 6 equal 48x48 category buttons: x = 16 + i*60, y = 376
            for (int i = 0; i < TabLabels.Length; i++)
            {
                Rect tr = R(panelX, 16f + i * 60f, 376f, 48f, 48f);
                bool selected = _catalogExpanded && (int)_activeTab == i;
                int count = _tabEntities[i]?.Count ?? 0;

                DrawCardSurface(tr, selected: selected, disabled: count == 0);

                if (GUI.Button(tr, GUIContent.none, GUIStyle.none))
                {
                    if ((int)_activeTab == i)
                    {
                        _catalogExpanded = !_catalogExpanded;
                    }
                    else
                    {
                        _activeTab = (CncSidebarTab)i;
                        _catalogExpanded = true;
                    }
                }

                Texture2D catIcon = null;
                if (_activeTheme.Textures?.CategoryIconUris != null &&
                    _activeTheme.Textures.CategoryIconUris.TryGetValue(TabIconKeys[i], out var catUri))
                {
                    catIcon = TryGetUiTexture(catUri);
                }

                if (catIcon != null)
                {
                    GUI.DrawTexture(new Rect(tr.x + 6f, tr.y + 6f, tr.width - 12f, tr.height - 12f), catIcon, ScaleMode.ScaleToFit);
                }
                else
                {
                    _centerBoldStyle.normal.textColor = selected ? _colText : (count > 0 ? _colText : _colMutedText);
                    GUI.Label(new Rect(tr.x, tr.y + 4f, tr.width, 24f), TabShortTags[i], _centerBoldStyle);
                    _smallStyle.normal.textColor = selected ? _colFunds : _colMutedText;
                    GUI.Label(new Rect(tr.x, tr.y + 26f, tr.width, 18f), TabLabels[i], _smallStyle);
                }

                RegisterHover(tr, $"{TabLabels[i]} ({TabShortTags[i]})", $"可用项: {count}\n点击切换分类；再次点击当前分类可折叠/展开建造栏。");
            }
            _centerBoldStyle.normal.textColor = Color.white;
        }

        private void DrawThreeByThreeCatalog(float panelX, int funds)
        {
            // CatalogViewport = (16, 436, 348, 340) -> 3 columns of 108x104 cards
            Rect outer = R(panelX, 16f, 436f, 348f, 336f);
            DrawSolid(outer, new Color(0.04f, 0.05f, 0.07f, 0.95f));
            DrawBorder(outer, new Color(0.22f, 0.28f, 0.35f, 1f));

            var list = _tabEntities[(int)_activeTab];
            float pad = 6f;
            float cardW = 104f;
            float cardH = 104f;
            int rows = (list.Count + 2) / 3;
            float contentH = Mathf.Max(outer.height - 4f, rows * (cardH + pad) + pad);

            _catalogScroll = GUI.BeginScrollView(
                new Rect(outer.x + 2f, outer.y + 2f, outer.width - 4f, outer.height - 4f),
                _catalogScroll,
                new Rect(0f, 0f, outer.width - 20f, contentH));

            for (int i = 0; i < list.Count; i++)
            {
                var spec = list[i];
                int col = i % 3;
                int row = i / 3;
                Rect card = new Rect(pad + col * (cardW + pad), pad + row * (cardH + pad), cardW, cardH);

                bool isStruct = string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                bool isActivePlacement = isStruct && string.Equals(_humanInput.ActiveBuildStructureId, spec.Id, StringComparison.OrdinalIgnoreCase);
                bool canAfford = funds >= spec.Cost;
                GetQueueInfo(spec.Id, out int queuedCount, out float activeProgress);

                DrawCardSurface(card, selected: isActivePlacement, disabled: !canAfford);

                if (GUI.Button(card, GUIContent.none, GUIStyle.none))
                {
                    if (isStruct) _humanInput.BeginBuildPlacement(spec.Id);
                    else _humanInput.SubmitProduce(spec.Id);
                }

                // Draw HD Card Art from ContentPacks if configured via EntitySpec.IconUri
                var cardTex = TryGetUiTexture(spec.IconUri);
                if (cardTex != null)
                {
                    Rect imgRect = new Rect(card.x + 3f, card.y + 4f, card.width - 6f, card.height - 8f);
                    GUI.DrawTexture(imgRect, cardTex, ScaleMode.ScaleAndCrop);
                    if (!canAfford)
                    {
                        DrawSolid(imgRect, new Color(0f, 0f, 0f, 0.48f));
                    }
                    if (_showCardFooterOverlay)
                    {
                        DrawSolid(new Rect(card.x + 2f, card.yMax - 36f, card.width - 4f, 34f), new Color(0.03f, 0.04f, 0.06f, 0.80f));
                    }
                }

                string title = string.IsNullOrWhiteSpace(spec.DisplayName) ? spec.Id : spec.DisplayName;
                Rect titleRect = cardTex != null
                    ? new Rect(card.x + 5f, card.yMax - 35f, card.width - 10f, 18f)
                    : new Rect(card.x + 6f, card.y + 8f, card.width - 12f, 52f);
                GUI.Label(titleRect, title, _cardTitleStyle);

                if (queuedCount > 0)
                {
                    Rect qBadge = new Rect(card.xMax - 28f, card.y + 6f, 24f, 18f);
                    DrawSolid(qBadge, _factionAccent);
                    _smallStyle.normal.textColor = Color.white;
                    GUI.Label(qBadge, queuedCount.ToString(), _smallStyle);
                }

                // Bottom cost & power/role tag
                _smallStyle.normal.textColor = new Color(0.68f, 0.78f, 0.88f, 1f);
                string tag = isStruct && spec.PowerDelta != 0
                    ? (spec.PowerDelta > 0 ? $"+{spec.PowerDelta}P" : $"{spec.PowerDelta}P")
                    : (isStruct ? "BLD" : "UNIT");
                GUI.Label(new Rect(card.x + 4f, card.yMax - 22f, 44f, 18f), tag, _smallStyle);

                _cardCostStyle.normal.textColor = canAfford ? new Color(1f, 0.84f, 0.30f, 1f) : new Color(0.95f, 0.35f, 0.32f, 1f);
                GUI.Label(new Rect(card.x + 4f, card.yMax - 22f, card.width - 8f, 18f), $"${spec.Cost}", _cardCostStyle);

                // Radial-style top-down progress veil when building
                if (activeProgress > 0.001f)
                {
                    float remH = (card.height - 4f) * (1f - activeProgress);
                    DrawSolid(new Rect(card.x + 2f, card.y + 2f, card.width - 4f, remH), new Color(0f, 0f, 0f, 0.45f));
                    DrawSolid(new Rect(card.x + 2f, card.yMax - 4f, (card.width - 4f) * activeProgress, 3f), new Color(0.25f, 0.95f, 0.48f, 1f));
                }

                // Register hover detail using screen-mapped Y
                Vector2 mPos = Event.current != null ? Event.current.mousePosition : Vector2.zero;
                if (card.Contains(mPos))
                {
                    _hoverTitle = title;
                    _hoverBody = $"费用: ${spec.Cost} | 耗时: {spec.BuildTimeSec:F0}s\n生命: {spec.MaxHp:F0} | 护甲: {spec.ArmorType}" +
                                 (spec.PowerDelta != 0 ? $"\n电力: {spec.PowerDelta:+0;-0;0}" : string.Empty) +
                                 (!string.IsNullOrEmpty(spec.DeployIntoEntityId) ? "\n主动技能 (F): 可部署 / 收纳变形" : string.Empty);
                    _hoverY = outer.y + card.y - _catalogScroll.y;
                }
            }

            GUI.EndScrollView();
        }

        private void DrawFeedbackStrip(float panelX, float y)
        {
            Rect r = R(panelX, 16f, y, 348f, 18f);
            _smallStyle.alignment = TextAnchor.MiddleLeft;
            _smallStyle.normal.textColor = _humanInput.LastAckIsError
                ? new Color(1f, 0.42f, 0.38f, 1f)
                : new Color(0.68f, 0.88f, 0.74f, 1f);
            GUI.Label(r, _humanInput.LastAckStatus ?? string.Empty, _smallStyle);
            _smallStyle.alignment = TextAnchor.MiddleCenter;
        }

        private void DrawSelectionModule(Rect sel)
        {
            // Exact RA3/CNC_StartAnew 380x280 Selection Window:
            //   Title (16,12,348,24)
            //   Upper Row (y=40..148): 2x2 Status Slots (1-4) + Portrait/HP Box
            //   Lower Row (y=156..264): 3 Equal 108x108 Skill/Command Slots (Slot 0 = F)
            DrawModuleFrame(sel);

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

            // 1. Title & Count Bar (16, 12, 348, 24)
            Rect titleBg = new Rect(sel.x + 16f, sel.y + 12f, 348f, 24f);
            DrawSolid(titleBg, new Color(0.03f, 0.04f, 0.06f, 1f));
            DrawBorder(titleBg, new Color(0.28f, 0.34f, 0.42f, 1f));
            string title = primary != null ? primary.Spec.DisplayName : "Selected";
            GUI.Label(new Rect(titleBg.x + 8f, titleBg.y, 280f, 24f), title, _headerStyle);
            _headerStyle.alignment = TextAnchor.MiddleRight;
            GUI.Label(new Rect(titleBg.x + 286f, titleBg.y, 54f, 24f), $"× {selIds.Count}", _headerStyle);
            _headerStyle.alignment = TextAnchor.MiddleLeft;

            // 2. Upper Row Left: 2x2 Read-Only Status/Capability Slots (1-4)
            string[] statusVals =
            {
                primary != null ? ShortArmor(primary.Spec.ArmorType) : "-",
                primary?.Spec.Locomotor != null ? primary.Spec.Locomotor.Domain : "FIX",
                primary?.Spec.Locomotor != null ? $"{primary.Spec.Locomotor.MaxSpeed:F0}m" : "HUB",
                primary?.Spec.Locomotor != null ? $"C{primary.Spec.Locomotor.CrushLevel}" : (primary != null && primary.Spec.PowerDelta != 0 ? $"{primary.Spec.PowerDelta:+0;-0}P" : "-")
            };
            for (int slot = 0; slot < 4; slot++)
            {
                Rect sr = new Rect(sel.x + 16f + (slot % 2) * 60f, sel.y + 40f + (slot / 2) * 60f, 48f, 48f);
                DrawSolid(sr, new Color(0.06f, 0.08f, 0.11f, 1f));
                DrawBorder(sr, new Color(0.26f, 0.31f, 0.38f, 1f));
                _smallStyle.normal.textColor = new Color(0.55f, 0.62f, 0.70f, 1f);
                GUI.Label(new Rect(sr.x + 2f, sr.y + 1f, 14f, 14f), (slot + 1).ToString(), _smallStyle);
                _smallStyle.normal.textColor = new Color(0.86f, 0.92f, 0.98f, 1f);
                GUI.Label(new Rect(sr.x + 2f, sr.y + 16f, sr.width - 4f, 26f), statusVals[slot], _smallStyle);
            }

            // 3. Upper Row Right: Portrait & HP Telemetry Frame (136, 40, 228, 108)
            Rect portrait = new Rect(sel.x + 136f, sel.y + 40f, 228f, 108f);
            DrawSolid(portrait, new Color(0.05f, 0.07f, 0.10f, 1f));
            DrawSolid(new Rect(portrait.x, portrait.y, portrait.width, 3f), _factionAccent);
            DrawBorder(portrait, _factionAccent * 0.85f);

            string portraitUri = primary != null
                ? (!string.IsNullOrEmpty(primary.Spec.PortraitUri) ? primary.Spec.PortraitUri : primary.Spec.IconUri)
                : null;
            var pTex = TryGetUiTexture(portraitUri);
            if (pTex != null)
            {
                Rect pImg = new Rect(portrait.x + 6f, portrait.y + 6f, 96f, 96f);
                GUI.DrawTexture(pImg, pTex, ScaleMode.ScaleToFit);
            }

            float infoX = pTex != null ? portrait.x + 106f : portrait.x + 8f;
            float infoW = pTex != null ? portrait.width - 114f : portrait.width - 16f;

            string role = primary?.Spec.AiCard?.Role ?? primary?.Spec.Category ?? "Unit";
            GUI.Label(new Rect(infoX, portrait.y + 10f, infoW, 24f), role.ToUpperInvariant(), _centerBoldStyle);

            float hpRatio = totalMaxHp > 0f ? Mathf.Clamp01(totalHp / totalMaxHp) : 0f;
            _smallStyle.normal.textColor = Color.white;
            GUI.Label(new Rect(infoX, portrait.y + 38f, infoW, 20f), $"HP {totalHp:F0}/{totalMaxHp:F0}", _smallStyle);

            Rect hpBg = new Rect(infoX + 4f, portrait.y + 62f, infoW - 8f, 14f);
            DrawSolid(hpBg, new Color(0.02f, 0.03f, 0.04f, 1f));
            DrawSolid(new Rect(hpBg.x + 1f, hpBg.y + 1f, (hpBg.width - 2f) * hpRatio, hpBg.height - 2f),
                Color.Lerp(new Color(0.95f, 0.24f, 0.22f, 1f), new Color(0.24f, 0.90f, 0.40f, 1f), hpRatio));

            _smallStyle.normal.textColor = new Color(0.86f, 0.72f, 0.56f, 1f);
            GUI.Label(new Rect(infoX, portrait.y + 84f, infoW, 18f), "Ctrl+LMB 强攻", _smallStyle);

            // 4. Lower Row: 3 Equal 108x108 Square Skill/Command Slots (Slot 0 strictly bound to F!)
            float skillY = sel.y + 156f;
            // Slot 0: Active Ability / Deploy-Pack (F)
            Rect s0 = new Rect(sel.x + 16f, skillY, 108f, 108f);
            string fTitle = hasDeployOrPack ? (deployTargetIsStruct ? "部署\n建造厂" : "收纳\nMCV") : "主动技能";
            if (DrawBigSkillSlot(s0, "F", fTitle, hasDeployOrPack, hasDeployOrPack))
            {
                _humanInput.TriggerActiveAbility();
            }
            RegisterHover(s0, "主动技能 (F)", hasDeployOrPack
                ? (deployTargetIsStruct ? "将当前 MCV 原地展开为建造厂。" : "将当前建造厂收纳回 MCV 移动车辆。")
                : "当前单位暂无特殊主动技能。");

            // Slot 1: Attack-Move (A)
            Rect s1 = new Rect(sel.x + 136f, skillY, 108f, 108f);
            bool canMove = primary != null && !primary.IsStructure;
            if (DrawBigSkillSlot(s1, "A", "攻击移动", _humanInput.IsAttackMoveArmed, canMove))
            {
                _humanInput.ArmAttackMove();
            }
            RegisterHover(s1, "攻击移动 (A + 左键)", "向目标点推进并自动攻击沿途敌军。");

            // Slot 2: Stop (S)
            Rect s2 = new Rect(sel.x + 256f, skillY, 108f, 108f);
            if (DrawBigSkillSlot(s2, "S", "停止", false, true))
            {
                _humanInput.IssueStop();
            }
            RegisterHover(s2, "停止 (S)", "立即停止当前移动与攻击指令。");
        }

        private bool DrawBigSkillSlot(Rect rect, string hotkey, string title, bool active, bool available)
        {
            DrawCardSurface(rect, selected: active, disabled: !available);

            // Optional skill icon from UiThemeSpec.Textures.SkillIconUris
            string skillKey = hotkey == "F" ? "Ability" : (hotkey == "A" ? "AttackMove" : "Stop");
            Texture2D skillTex = null;
            if (_activeTheme.Textures?.SkillIconUris != null &&
                _activeTheme.Textures.SkillIconUris.TryGetValue(skillKey, out var skillUri))
            {
                skillTex = TryGetUiTexture(skillUri);
            }
            if (skillTex != null)
            {
                GUI.DrawTexture(new Rect(rect.x + 24f, rect.y + 14f, 60f, 52f), skillTex, ScaleMode.ScaleToFit);
            }

            // High-contrast dark hotkey badge in top-left corner (always legible on any faction accent!)
            Rect hk = new Rect(rect.x + 5f, rect.y + 5f, 22f, 20f);
            DrawSolid(hk, _colHotkeyBg);
            DrawBorder(hk, _factionAccent);
            _smallStyle.normal.textColor = _colHotkeyText;
            GUI.Label(hk, hotkey, _smallStyle);

            _centerBoldStyle.normal.textColor = available ? _colText : _colMutedText;
            Rect lblRect = skillTex != null
                ? new Rect(rect.x + 4f, rect.yMax - 30f, rect.width - 8f, 26f)
                : new Rect(rect.x + 6f, rect.y + 28f, rect.width - 12f, rect.height - 34f);
            GUI.Label(lblRect, title, _centerBoldStyle);
            _centerBoldStyle.normal.textColor = _colText;

            if (!available) return false;
            return GUI.Button(rect, GUIContent.none, GUIStyle.none);
        }

        private void DrawHoverTooltip(float panelX, float vh)
        {
            float w = 290f;
            float h = 112f;
            float x = Mathf.Max(12f, panelX - w - 12f);
            float y = Mathf.Clamp(_hoverY, 12f, vh - h - 12f);
            Rect box = new Rect(x, y, w, h);

            DrawSolid(box, new Color(0.06f, 0.08f, 0.11f, 0.96f));
            DrawSolid(new Rect(box.x, box.y, box.width, 3f), _factionAccent);
            DrawBorder(box, _factionAccent * 0.85f);

            GUI.Label(new Rect(box.x + 10f, box.y + 8f, box.width - 20f, 22f), _hoverTitle, _headerStyle);
            GUI.Label(new Rect(box.x + 10f, box.y + 32f, box.width - 20f, box.height - 38f), _hoverBody ?? string.Empty, _tooltipBodyStyle);
        }

        private void RegisterHover(Rect rect, string title, string body)
        {
            if (Event.current != null && rect.Contains(Event.current.mousePosition))
            {
                _hoverTitle = title;
                _hoverBody = body;
                _hoverY = rect.y;
            }
        }

        private void DrawEscSystemMenu(float vw, float vh)
        {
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

            if (DrawModalButton(new Rect(bx, modal.y + 56f, bw, bh), "Resume Game (Esc)", true))
            {
                _escMenuOpen = false;
            }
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
            Color bg = highlight
                ? Color.Lerp(new Color(0.18f, 0.26f, 0.34f, 1f), _factionAccent, 0.45f)
                : new Color(0.14f, 0.18f, 0.24f, 0.96f);
            DrawSolid(rect, bg);
            DrawBorder(rect, highlight ? _factionAccent : new Color(0.30f, 0.36f, 0.44f, 1f));
            bool clicked = GUI.Button(rect, GUIContent.none, GUIStyle.none);
            GUI.Label(rect, label, _centerBoldStyle);
            return clicked;
        }

        private void DrawModuleFrame(Rect rect)
        {
            var frameTex = TryGetUiTexture(_activeTheme.Textures?.WindowFrameUri);
            if (frameTex != null)
            {
                DrawNineSlice(rect, frameTex, _sliceBorderPx);
                return;
            }
            DrawSolid(rect, _colPanelBg);
            DrawSolid(new Rect(rect.x, rect.y, 3f, rect.height), _factionAccent);
            DrawBorder(rect, _colBorder);
        }

        private void DrawInstrumentSurface(Rect rect)
        {
            var bgTex = TryGetUiTexture(_activeTheme.Textures?.InstrumentBgUri);
            if (bgTex != null)
            {
                DrawNineSlice(rect, bgTex, Mathf.Min(8, _sliceBorderPx));
                return;
            }
            DrawSolid(rect, _colInstrumentBg);
            DrawBorder(rect, _colBorder);
        }

        private void DrawCardSurface(Rect rect, bool selected, bool disabled)
        {
            string uri = selected && !string.IsNullOrWhiteSpace(_activeTheme.Textures?.CardSelectedFrameUri)
                ? _activeTheme.Textures.CardSelectedFrameUri
                : _activeTheme.Textures?.CardFrameUri;
            var frameTex = TryGetUiTexture(uri);
            if (frameTex != null)
            {
                DrawNineSlice(rect, frameTex, Mathf.Min(10, _sliceBorderPx));
                if (disabled) DrawSolid(rect, new Color(0f, 0f, 0f, 0.35f));
                return;
            }

            Color bg = selected
                ? Color.Lerp(_colCardBg, _factionAccent, 0.38f)
                : (disabled ? _colCardDisabledBg : _colCardBg);
            DrawSolid(rect, bg);
            DrawSolid(new Rect(rect.x, rect.y, rect.width, 3f), selected ? _factionAccent : _colBorder);
            DrawBorder(rect, selected ? _factionAccent : _colBorder);
        }

        private static void DrawNineSlice(Rect rect, Texture2D tex, int border)
        {
            if (Event.current != null && Event.current.type != EventType.Repaint) return;
            int b = Mathf.Clamp(border, 1, Mathf.Min(tex.width / 3, tex.height / 3));
            Graphics.DrawTexture(rect, tex, b, b, b, b);
        }

        private int CountLivingOwnedUnits()
        {
            int c = 0;
            var ents = _world.Entities;
            for (int i = 0; i < ents.Count; i++)
            {
                var e = ents[i];
                if (e.IsAlive && e.OwnerSeatId == _seat.SeatId && !e.IsStructure) c++;
            }
            return c;
        }

        private static string ShortArmor(string armor)
        {
            if (string.IsNullOrEmpty(armor)) return "-";
            if (armor.StartsWith("Heavy", StringComparison.OrdinalIgnoreCase)) return "HVY";
            if (armor.StartsWith("Medium", StringComparison.OrdinalIgnoreCase)) return "MED";
            if (armor.StartsWith("Light", StringComparison.OrdinalIgnoreCase)) return "LGT";
            if (armor.StartsWith("Struct", StringComparison.OrdinalIgnoreCase)) return "STR";
            if (armor.StartsWith("Inf", StringComparison.OrdinalIgnoreCase)) return "INF";
            return armor.Length > 3 ? armor.Substring(0, 3).ToUpperInvariant() : armor.ToUpperInvariant();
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
