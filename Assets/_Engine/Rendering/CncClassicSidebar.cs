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
    /// Transparent Logic Skeleton (316 -> 260 Stepped Big-Radar Layout) + Loose Custom Visual Canvas (1920x1080 reference, HiDPI scaled).
    /// - Logic Skeleton (interaction rects, input blocking, collapse state) is strictly fixed on a 316->260 / 244px integer grid.
    /// - Visual Canvas (theme PNG plates) extends into fixed bleed margins (purely visual, clicks pass through).
    ///   - M1 Logic Upper (316x338) + Lower Tabs (260x54) = 392h | Canvas (352x408)
    ///   - M2 Logic (260x0/76..348, mid-right)                   | Canvas (296xH+24, vertical 3-slice)
    ///   - M3 Logic (260x236, bot-right, hidden when 0 selected) | Canvas (296x252)
    ///   - M4 Logic (484x42,  bot-left)                          | Canvas (516x58)
    ///   - M5 Floating Tooltip &amp; Esc System Menu
    /// </summary>
    public sealed class CncClassicSidebar : MonoBehaviour
    {
        public const float M1UpperWidth = 316f;
        public const float SidebarWidth = 260f;
        public const float ReferenceHeight = 1080f;
        private const float M1UpperHeight = 338f;
        private const float M1TabBandHeight = 54f;
        private const float M1Height = M1UpperHeight + M1TabBandHeight; // 392px
        private const float M3Height = 236f;
        private const float M4Width = 484f;
        private const float M4Height = 42f;
        private const float CardWidth = 78f;
        private const float CardHeight = 64f;
        private const float CardGapX = 5f;
        private const float CardGapY = 4f;
        private const float CardPadY = 6f;
        private const float M1BleedLeft = 36f;
        private const float M1BleedBottom = 16f;
        private const float M2BleedLeft = 36f;
        private const float M2BleedVert = 12f;
        private const float M3BleedLeft = 36f;
        private const float M3BleedTop = 16f;
        private const float M4BleedRight = 32f;
        private const float M4BleedTop = 16f;
        private const int RadarResolution = 256;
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
        private bool _m2Expanded;
        private int _lastObservedSelectionRev = -1;
        private int _lastObservedEmptyClickRev = -1;
        private CncSidebarTab _lastPressedTab = CncSidebarTab.Buildings;
        private float _lastPressedTabTime = -10f;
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
        private Color _colTextShadow = new Color(0f, 0f, 0f, 0.82f);
        private Color _colPowerSupply = new Color(0.20f, 0.82f, 0.32f, 1f);
        private Color _colPowerWarning = new Color(0.95f, 0.76f, 0.19f, 1f);
        private Color _colPowerDemand = new Color(0.90f, 0.22f, 0.18f, 1f);
        private Color _colPowerSlider = Color.white;
        private Color _colHpHigh = new Color(0.19f, 0.84f, 0.33f, 1f);
        private Color _colHpMid = new Color(0.96f, 0.78f, 0.18f, 1f);
        private Color _colHpLow = new Color(0.92f, 0.21f, 0.18f, 1f);
        private Color _colHotkeyText = new Color(1f, 0.86f, 0.35f, 1f);
        private Color32 _colRadarFrustum = new Color32(245, 195, 70, 255);
        private Color32 _colRadarOre = new Color32(110, 245, 130, 255);
        private Color32 _colRadarEnemy = new Color32(245, 65, 60, 255);
        private Color32 _colRadarUnexplored = new Color32(10, 11, 13, 255);
        private Color _colRadarWater = new Color(0.11f, 0.24f, 0.42f, 1f);
        private Color _colRadarLandLow = new Color(0.24f, 0.34f, 0.22f, 1f);
        private Color _colRadarLandHigh = new Color(0.50f, 0.48f, 0.44f, 1f);
        private float _radarExploredDimMul = 0.48f;
        private Color _colProgressVeil = new Color(0.05f, 0.06f, 0.08f, 0.62f);
        private Color _colProgressEdgeGlow = new Color(1f, 0.89f, 0.50f, 0.75f);
        private Color _colProgressBar = new Color(0.20f, 0.84f, 0.35f, 1f);
        private Color _colDisabledCardTint = new Color(0.54f, 0.56f, 0.59f, 1f);
        private float _panelTextureOpacity = 1.0f;
        private float _radarFrustumFillAlpha = 0.18f;
        private float _progressVeilAlpha = 0.62f;
        private float _disabledDimAlpha = 0.50f;
        private int _cardProgressMode = 0; // 0=CW, 1=CCW, 2=TopDown, 3=BottomUp
        private int _progressBarHeightPx = 0;
        private int _powerTickCount = 36;
        private float _powerTickFillRatio = 0.76f;
        private float _powerTickOffAlpha = 0.32f;
        private int _powerTightThreshold = 25;
        private int _powerSliderW = 24;
        private int _powerSliderH = 12;
        private float _powerBarInsetX = 3f;
        private float _powerBarInsetY = 8f;
        private int _sliceBorderPx = 12;
        private int _m2VerticalCapPx = 28;
        private int _radarFrameBleedPx = 0;
        private int _powerFrameBleedPx = 0;
        private int _instrumentFrameBleedPx = 0;
        private int _fundsTextLeftPadPx = 0;
        private bool _showCollapseButton = false;
        private int _shadowOffsetPx = 1;
        private Font _themeFont;
        private Font _numericFont;
        private Material _cardVeilMat;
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

            if (_cardVeilMat == null && _scope != null)
            {
                var veilShader = Shader.Find(CncShaderIds.ShaderUiCardVeil);
                if (veilShader != null)
                {
                    _cardVeilMat = new Material(veilShader) { name = "CNC_UiCardVeilMat" };
                    _scope.Track(_cardVeilMat, UnityObjectReleaser.Release);
                }
            }

            RebuildCatalog();
            BakeRadarTerrainBase();
            _m2Expanded = _world != null && _seat != null && _world.GetPrimaryConstructionYard(_seat.SeatId) != null;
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
                // RA2 rule: Construction Yards are deployed from an MCV, never directly built from the Q sidebar.
                if (SimulationWorld.IsConstructionYard(spec))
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
            var t = _activeTheme.Typography ?? new UiThemeTypographySpec();
            var co = _activeTheme.CardOverlay ?? new UiThemeCardOverlaySpec();
            var pm = _activeTheme.PowerMeter ?? new UiThemePowerMeterSpec();
            var l = _activeTheme.Layout ?? new UiThemeLayoutSpec();

            _colPanelBg = CncShaderIds.ParseHex(c.PanelBgHex, new Color(0.08f, 0.06f, 0.07f, 1f));
            _colPanelBg.a = Mathf.Clamp01(c.PanelBgAlpha);
            _panelTextureOpacity = Mathf.Clamp01(c.PanelTextureOpacity);
            _colInstrumentBg = CncShaderIds.ParseHex(c.InstrumentBgHex, new Color(0.04f, 0.03f, 0.04f, 1f));
            _colInstrumentBg.a = Mathf.Clamp01(c.InstrumentBgAlpha);
            _colCardBg = CncShaderIds.ParseHex(c.CardBgHex, new Color(0.14f, 0.11f, 0.12f, 1f));
            _colCardBg.a = Mathf.Clamp01(c.CardBgAlpha);
            _colCardDisabledBg = CncShaderIds.ParseHex(c.CardDisabledBgHex, new Color(0.08f, 0.07f, 0.08f, 1f));
            _colCardDisabledBg.a = Mathf.Clamp01(c.CardDisabledBgAlpha);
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
            _colTextShadow = CncShaderIds.ParseHex(c.TextShadowHex, Color.black);
            _colTextShadow.a = Mathf.Clamp01(c.TextShadowAlpha);
            _colPowerSupply = CncShaderIds.ParseHex(c.PowerSupplyHex, new Color(0.20f, 0.82f, 0.32f, 1f));
            _colPowerWarning = CncShaderIds.ParseHex(c.PowerWarningHex, new Color(0.95f, 0.76f, 0.19f, 1f));
            _colPowerDemand = CncShaderIds.ParseHex(c.PowerDemandHex, new Color(0.90f, 0.22f, 0.18f, 1f));
            _colPowerSlider = CncShaderIds.ParseHex(c.PowerSliderHex, Color.white);
            _colHpHigh = CncShaderIds.ParseHex(c.HpHighHex, _colPowerSupply);
            _colHpMid = CncShaderIds.ParseHex(c.HpMidHex, new Color(0.96f, 0.78f, 0.18f, 1f));
            _colHpLow = CncShaderIds.ParseHex(c.HpLowHex, _colPowerDemand);
            _colHotkeyText = CncShaderIds.ParseHex(c.HotkeyTextHex, new Color(1f, 0.86f, 0.35f, 1f));
            _colRadarFrustum = CncShaderIds.ParseHex(c.RadarFrustumHex, new Color(0.96f, 0.76f, 0.27f, 1f));
            _radarFrustumFillAlpha = Mathf.Clamp01(c.RadarFrustumFillAlpha);
            _colRadarOre = CncShaderIds.ParseHex(c.RadarOreHex, new Color(0.43f, 0.96f, 0.51f, 1f));
            _colRadarEnemy = CncShaderIds.ParseHex(c.RadarEnemyHex, new Color(0.96f, 0.25f, 0.24f, 1f));
            _colRadarUnexplored = CncShaderIds.ParseHex(c.RadarUnexploredHex, new Color(0.04f, 0.043f, 0.05f, 1f));
            _colRadarWater = CncShaderIds.ParseHex(c.RadarWaterHex, new Color(0.11f, 0.24f, 0.42f, 1f));
            _colRadarLandLow = CncShaderIds.ParseHex(c.RadarLandLowHex, new Color(0.24f, 0.34f, 0.22f, 1f));
            _colRadarLandHigh = CncShaderIds.ParseHex(c.RadarLandHighHex, new Color(0.50f, 0.48f, 0.44f, 1f));
            _radarExploredDimMul = Mathf.Clamp01(c.RadarExploredDimMul);
            _progressVeilAlpha = Mathf.Clamp01(c.ProgressVeilAlpha);
            _colProgressVeil = CncShaderIds.ParseHex(c.ProgressVeilHex, new Color(0.05f, 0.06f, 0.08f, 1f));
            _colProgressVeil.a = _progressVeilAlpha;
            _colProgressEdgeGlow = CncShaderIds.ParseHex(c.ProgressEdgeGlowHex, new Color(1f, 0.89f, 0.50f, 1f));
            _colProgressEdgeGlow.a = Mathf.Clamp01(c.ProgressEdgeGlowAlpha);
            _colProgressBar = CncShaderIds.ParseHex(c.ProgressBarHex, _colPowerSupply);
            _colDisabledCardTint = CncShaderIds.ParseHex(c.DisabledCardTintHex, new Color(0.54f, 0.56f, 0.59f, 1f));
            _disabledDimAlpha = Mathf.Clamp01(c.DisabledDimAlpha);

            _cardProgressMode = ParseCardProgressMode(co.ProgressMode);
            _progressBarHeightPx = Mathf.Clamp(co.ProgressBarHeightPx, 0, 8);
            _powerTickCount = Mathf.Clamp(pm.TickCount, 0, 64);
            _powerTickFillRatio = Mathf.Clamp(pm.TickFillRatio, 0.3f, 1f);
            _powerTickOffAlpha = Mathf.Clamp01(pm.TickOffAlpha);
            _powerTightThreshold = Mathf.Max(0, pm.TightThreshold);
            _powerSliderW = Mathf.Clamp(pm.SliderWidthPx, 10, 40);
            _powerSliderH = Mathf.Clamp(pm.SliderHeightPx, 4, 24);
            _powerBarInsetX = Mathf.Clamp(pm.BarInsetX, 1f, 8f);
            _powerBarInsetY = Mathf.Clamp(pm.BarInsetY, 2f, 20f);

            _sliceBorderPx = Mathf.Clamp(l.SliceBorderPx, 2, 48);
            _m2VerticalCapPx = Mathf.Clamp(l.M2VerticalCapPx, 4, 96);
            _radarFrameBleedPx = Mathf.Clamp(l.RadarFrameBleedPx, 0, 24);
            _powerFrameBleedPx = Mathf.Clamp(l.PowerFrameBleedPx, 0, 16);
            _instrumentFrameBleedPx = Mathf.Clamp(l.InstrumentFrameBleedPx, 0, 16);
            _fundsTextLeftPadPx = Mathf.Clamp(l.FundsTextLeftPadPx, 0, 64);
            _showCollapseButton = l.ShowCollapseButton;
            _shadowOffsetPx = Mathf.Clamp(t.ShadowOffsetPx, 0, 3);
            _themeFont = _assets?.TryLoadFont(t.FontUri);
            _numericFont = _assets?.TryLoadFont(t.NumericFontUri) ?? _themeFont;
            _stylesBuilt = false;
            if (_radarTex != null) BakeRadarTerrainBase();
        }

        private static int ParseCardProgressMode(string mode)
        {
            if (string.Equals(mode, "RadialClockwise", StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.Equals(mode, "RadialCounterClockwise", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(mode, "VerticalTopDown", StringComparison.OrdinalIgnoreCase)) return 2;
            if (string.Equals(mode, "VerticalBottomUp", StringComparison.OrdinalIgnoreCase)) return 3;
            return 0;
        }

        private Color EvaluateHpColor(float ratio)
        {
            ratio = Mathf.Clamp01(ratio);
            return ratio >= 0.5f
                ? Color.Lerp(_colHpMid, _colHpHigh, (ratio - 0.5f) * 2f)
                : Color.Lerp(_colHpLow, _colHpMid, ratio * 2f);
        }

        private static int ClassifyProdTabIndex(EntitySpec spec)
        {
            string cat = spec.Category ?? string.Empty;
            if (string.Equals(cat, "Structure", StringComparison.OrdinalIgnoreCase))
                return SimulationWorld.IsDefenseStructure(spec) ? 1 : 0; // Defenses (W) vs Buildings (Q)
            if (string.Equals(cat, "Infantry", StringComparison.OrdinalIgnoreCase)) return 2; // Infantry (E)
            // Heavy (R): Vehicles, Aircraft, and Naval all share the single Heavy queue (gated by prerequisites).
            return 3;
        }

        private static float UiScale => Mathf.Max(0.6f, Screen.height / ReferenceHeight);

        private SimEntity ResolvePrimaryProducerForTab(CncSidebarTab tab)
        {
            if (_world == null || _seat == null) return null;
            switch (tab)
            {
                case CncSidebarTab.Buildings:
                case CncSidebarTab.Defenses:
                    return _world.GetPrimaryConstructionYard(_seat.SeatId);
                case CncSidebarTab.Infantry:
                    return _world.GetPrimaryBuilding(_seat.SeatId, PrimaryBuildingCategory.InfantryFactory);
                case CncSidebarTab.Heavy:
                    return _world.GetPrimaryBuilding(_seat.SeatId, PrimaryBuildingCategory.VehicleFactory)
                        ?? _world.GetPrimaryBuilding(_seat.SeatId, PrimaryBuildingCategory.AircraftFactory)
                        ?? _world.GetPrimaryBuilding(_seat.SeatId, PrimaryBuildingCategory.NavalFactory);
                default:
                    return null;
            }
        }

        /// <summary>
        /// Unified Red Alert 2 style Q/W/E/R selection (identical to left-clicking a production building):
        /// - Each key selects that category's Primary Producer Building (Q/W -> Primary ConYard, E -> Primary Barracks,
        ///   R -> Primary WarFactory/Airfield/NavalYard) and opens/keeps its build tab (never collapses on repeat press).
        /// - Double-pressing Q/W/E/R focuses camera onto that Primary Producer Building.
        /// - If the seat has NO live producer for that tab, the tab does NOT open (and for Q specifically, selects
        ///   the Primary MCV so the player can press F immediately to deploy).
        /// - On Q/W: arms any Ready structure for placement; switching tabs cancels any previous placement ghost.
        /// </summary>
        private void SelectProductionTab(CncSidebarTab tab)
        {
            if (_world == null || _seat == null || _humanInput == null) return;

            bool isDoublePress = (_lastPressedTab == tab) && (Time.unscaledTime - _lastPressedTabTime <= 0.35f);
            _lastPressedTab = tab;
            _lastPressedTabTime = Time.unscaledTime;

            SimEntity producer = ResolvePrimaryProducerForTab(tab);
            if (producer == null)
            {
                if (!string.IsNullOrEmpty(_humanInput.ActiveBuildStructureId))
                {
                    _humanInput.CancelPlacementGhost();
                }

                // Special Q helper: when no Construction Yard exists yet, select Primary MCV for quick F deploy!
                if (tab == CncSidebarTab.Buildings)
                {
                    var primaryMcv = _world.GetPrimaryMcv(_seat.SeatId);
                    if (primaryMcv != null)
                    {
                        _humanInput.SelectSingleEntity(primaryMcv.EntityId);
                        _lastObservedSelectionRev = _humanInput.SelectionRevision;
                        if (isDoublePress)
                        {
                            _camera?.FocusOn(new Vector3(primaryMcv.Position.X, 0f, primaryMcv.Position.Z));
                        }
                    }
                }
                return;
            }

            _showingSelectionGrid = false;
            _activeTab = tab;
            _m2Expanded = true;

            // Select the Primary Producer Building (same behavior as left-clicking it on the map)
            _humanInput.SelectSingleEntity(producer.EntityId);
            _lastObservedSelectionRev = _humanInput.SelectionRevision;
            if (isDoublePress)
            {
                _camera?.FocusOn(new Vector3(producer.Position.X, 0f, producer.Position.Z));
            }

            if (tab == CncSidebarTab.Buildings || tab == CncSidebarTab.Defenses)
            {
                string readyDefId = _world.GetReadyStructureDefId(_seat.SeatId, isDefense: tab == CncSidebarTab.Defenses);
                if (!string.IsNullOrEmpty(readyDefId))
                {
                    if (!string.Equals(_humanInput.ActiveBuildStructureId, readyDefId, StringComparison.OrdinalIgnoreCase))
                    {
                        _humanInput.BeginBuildPlacement(readyDefId);
                    }
                }
                else if (!string.IsNullOrEmpty(_humanInput.ActiveBuildStructureId))
                {
                    _humanInput.CancelPlacementGhost();
                }
            }
            else if (!string.IsNullOrEmpty(_humanInput.ActiveBuildStructureId))
            {
                _humanInput.CancelPlacementGhost();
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

            // Q / W / E / R production tab hotkeys + Space to set selected building as Primary (when Esc menu is closed)
            if (!_escMenuOpen)
            {
                if (CncInputReader.WasKeyPressed(Key.Q)) SelectProductionTab(CncSidebarTab.Buildings);
                else if (CncInputReader.WasKeyPressed(Key.W)) SelectProductionTab(CncSidebarTab.Defenses);
                else if (CncInputReader.WasKeyPressed(Key.E)) SelectProductionTab(CncSidebarTab.Infantry);
                else if (CncInputReader.WasKeyPressed(Key.R)) SelectProductionTab(CncSidebarTab.Heavy);
                else if (CncInputReader.WasKeyPressed(Key.Space)) _humanInput.TrySetPrimaryFromSelection();
            }

            // If the last producer building for the currently open production tab is packed or destroyed, collapse M2 automatically.
            if (_m2Expanded && !_showingSelectionGrid && ResolvePrimaryProducerForTab(_activeTab) == null)
            {
                _m2Expanded = false;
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
            int rows;
            if (_showingSelectionGrid)
            {
                RefreshSelectionScratch();
                if (_selectedEntitiesScratch.Count == 0) return 0f;
                bool isGrouped = _selectionGroupsScratch.Count > 1 || _selectedEntitiesScratch.Count > MaxGridSlots;
                int cards = Mathf.Min(MaxGridSlots, isGrouped ? _selectionGroupsScratch.Count : _selectedEntitiesScratch.Count);
                rows = Mathf.Clamp((cards + 2) / 3, 1, 5);
            }
            else
            {
                // Production tabs always display the fixed 3x5 = 15-slot grid when expanded (5 rows = 360px).
                rows = 5;
            }
            return CardPadY * 2f + rows * CardHeight + (rows - 1) * CardGapY;
        }

        private void UpdateInputBlockingRects()
        {
            float s = UiScale;
            float vw = Screen.width / s;
            float vh = Screen.height / s;
            float rxM1 = vw - M1UpperWidth;
            float rx = vw - SidebarWidth;

            // M1 stepped logic blocking: Upper radar+power (316x338) + Lower tabs (260x54, or full 316x54 when left Collapse latch is enabled).
            CncInputReader.RegisterUiBlockingRect("KwM1Radar", new Rect(rxM1 * s, 0f, M1UpperWidth * s, M1UpperHeight * s));
            if (_showCollapseButton)
                CncInputReader.RegisterUiBlockingRect("KwM1Tabs", new Rect(rxM1 * s, M1UpperHeight * s, M1UpperWidth * s, M1TabBandHeight * s));
            else
                CncInputReader.RegisterUiBlockingRect("KwM1Tabs", new Rect(rx * s, M1UpperHeight * s, SidebarWidth * s, M1TabBandHeight * s));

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
            CncInputReader.UnregisterUiBlockingRect("KwM1Tabs");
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

            var t = _activeTheme.Typography ?? new UiThemeTypographySpec();
            int headerSz = Mathf.Clamp(t.HeaderFontSize, 10, 18);
            int fundsSz = Mathf.Clamp(t.FundsFontSize, 11, 20);
            int countSz = Mathf.Clamp(t.CountFontSize, 12, 26);
            int hotkeySz = Mathf.Clamp(t.HotkeyFontSize, 8, 14);
            int tipSz = Mathf.Clamp(t.TooltipFontSize, 10, 16);

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                font = _themeFont,
                fontSize = headerSz,
                fontStyle = t.HeaderBold ? FontStyle.Bold : FontStyle.Normal,
                alignment = TextAnchor.MiddleCenter
            };
            _headerStyle.normal.textColor = _colText;

            _fundsStyle = new GUIStyle(GUI.skin.label)
            {
                font = _numericFont,
                fontSize = fundsSz,
                fontStyle = t.FundsBold ? FontStyle.Bold : FontStyle.Normal,
                alignment = TextAnchor.MiddleCenter
            };
            _fundsStyle.normal.textColor = _colFunds;

            _smallStyle = new GUIStyle(GUI.skin.label)
            {
                font = _themeFont,
                fontSize = hotkeySz,
                fontStyle = t.HotkeyBold ? FontStyle.Bold : FontStyle.Normal,
                alignment = TextAnchor.MiddleCenter
            };
            _smallStyle.normal.textColor = _colText;

            _centerBoldStyle = new GUIStyle(GUI.skin.label)
            {
                font = _themeFont,
                fontSize = Mathf.Clamp(headerSz - 1, 10, 16),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true
            };
            _centerBoldStyle.normal.textColor = _colText;

            _bigCountStyle = new GUIStyle(GUI.skin.label)
            {
                font = _numericFont,
                fontSize = countSz,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.LowerCenter
            };
            _bigCountStyle.normal.textColor = Color.white;

            _tooltipBodyStyle = new GUIStyle(GUI.skin.label)
            {
                font = _themeFont,
                fontSize = tipSz,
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

            // Z-Order: Draw M2 FIRST so M1's bottom lip & shadow cleanly overlap M2's top tuck!
            // When M2 collapses (m2H == 0), M2 is completely skipped and M1's standalone bottom edge sits cleanly over the battlefield.
            float m2H = ComputeCurrentM2Height();
            if (m2H > 1f)
            {
                DrawM2DynamicPanel(new Rect(rx, M1Height, SidebarWidth, m2H), obs.Economy.Funds);
            }

            // M1: Stepped Big-Radar Command Header (Upper 316x338 + Lower Tabs 260x54 = 392h)
            DrawM1RadarPanel(new Rect(vw - M1UpperWidth, 0f, M1UpperWidth, M1Height), rx, obs);

            // M3: Bottom-Right Selection Detail Panel (Logic 260x236 | Canvas 300x252) - ONLY shown when 1+ entity is selected!
            if (_selectedEntitiesScratch.Count > 0)
            {
                DrawM3SelectionPanel(new Rect(rx, vh - M3Height, SidebarWidth, M3Height));
            }

            // M4: Bottom-Left Permanent Micro Command & Stance Bar (Logic 484x42 | Canvas 516x58)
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
        // M1: STEPPED BIG-RADAR COMMAND HEADER (Upper 316x338 + Lower Tabs 260x54 = 392h)
        // =====================================================================
        private void DrawM1RadarPanel(Rect r, float lowerColumnX, SeatObservationSnapshot obs)
        {
            var texs = _activeTheme.Textures;

            // Main M1 stepped visual canvas (352 x 408: L+36, B+16)
            Rect canvas = new Rect(r.x - M1BleedLeft, r.y, r.width + M1BleedLeft, r.height + M1BleedBottom);
            DrawPanelPlate(r, canvas, texs?.M1PanelBgUri, texs?.WindowFrameUri);

            // 1. Top Tool Bar (aligned above the 272px radar: x = r.x + 36 .. r.x + 308, y: 6..34)
            DrawKwToolButton(new Rect(r.x + 36f,  r.y + 6f, 52f, 28f), "Sell",   "$", "变卖建筑", "建筑变卖模式（后续接入变卖逻辑）。");
            DrawKwToolButton(new Rect(r.x + 92f,  r.y + 6f, 52f, 28f), "Power",  "⚡", "电力开关", "开关单个建筑供电。");
            DrawKwToolButton(new Rect(r.x + 148f, r.y + 6f, 52f, 28f), "Repair", "🔧", "修理模式", "建筑修理模式。");

            Rect menuBtn = new Rect(r.x + 270f, r.y + 6f, 38f, 28f);
            bool menuHover = IsHovered(menuBtn);
            DrawButtonBase(menuBtn, _escMenuOpen, menuHover, _escMenuOpen ? _factionAccent : _colCardBg, _factionAccent);
            string menuIconUri = null;
            texs?.ToolIconUris?.TryGetValue("Menu", out menuIconUri);
            var menuTex = TryGetUiTexture(menuIconUri);
            if (menuTex != null)
                GUI.DrawTexture(new Rect(menuBtn.x + 5f, menuBtn.y + 3f, menuBtn.width - 10f, menuBtn.height - 6f), menuTex, ScaleMode.ScaleToFit);
            else
                DrawShadowedLabel(menuBtn, "≡", _centerBoldStyle);
            if (GUI.Button(menuBtn, GUIContent.none, GUIStyle.none)) _escMenuOpen = !_escMenuOpen;
            RegisterHover(menuBtn, "系统菜单 (Esc)", "打开暂停 / 重开 / 退出游戏菜单。", false);

            // 2. Wide Left Vertical Power Tube (20 x 272, x: +8..+28, y: 40..312, strictly flush with Big Radar!)
            Rect pwr = new Rect(r.x + 8f, r.y + 40f, 20f, 272f);
            bool hasPwrFrame = TryGetUiTexture(texs?.PowerBarFrameUri) != null;
            DrawSolid(hasPwrFrame ? new Rect(pwr.x + 1.5f, pwr.y + 2f, pwr.width - 3f, pwr.height - 4f) : pwr, _colInstrumentBg);
            var econ = obs.Economy;
            float maxPwr = Mathf.Max(50f, econ.PowerProduced, econ.PowerConsumed);
            float supFrac = Mathf.Clamp01(econ.PowerProduced / maxPwr);
            float demFrac = Mathf.Clamp01(econ.PowerConsumed / maxPwr);
            int surplus = econ.PowerProduced - econ.PowerConsumed;
            bool isTight = !econ.IsLowPower && econ.PowerConsumed > 0 && surplus <= _powerTightThreshold;
            Color pwrCol = econ.IsLowPower ? _colPowerDemand : (isTight ? _colPowerWarning : _colPowerSupply);

            Rect innerPwr = new Rect(pwr.x + _powerBarInsetX, pwr.y + _powerBarInsetY, pwr.width - _powerBarInsetX * 2f, pwr.height - _powerBarInsetY * 2f);
            var pwrFillTex = TryGetUiTexture(texs?.PowerBarFillUri);
            if (_powerTickCount > 0)
            {
                // Segmented LED ticks (e.g. 36 ticks) with dim unlit backdrop + bright active LEDs
                int litTicks = Mathf.RoundToInt(supFrac * _powerTickCount);
                float stepH = innerPwr.height / _powerTickCount;
                float tickH = Mathf.Max(1.5f, stepH * _powerTickFillRatio);
                Color offCol = new Color(0.20f, 0.23f, 0.26f, _powerTickOffAlpha);

                for (int ti = 0; ti < _powerTickCount; ti++)
                {
                    float ty = innerPwr.yMax - (ti + 1) * stepH + (stepH - tickH) * 0.5f;
                    Rect tr = new Rect(innerPwr.x, ty, innerPwr.width, tickH);
                    if (ti < litTicks)
                    {
                        if (pwrFillTex != null)
                        {
                            Color prev = GUI.color;
                            GUI.color = pwrCol;
                            GUI.DrawTexture(tr, pwrFillTex, ScaleMode.StretchToFill);
                            GUI.color = prev;
                        }
                        else
                        {
                            DrawSolid(tr, pwrCol);
                        }
                    }
                    else if (_powerTickOffAlpha > 0.01f)
                    {
                        DrawSolid(tr, offCol);
                    }
                }
            }
            else
            {
                // Continuous smooth column mode (powerMeter.tickCount == 0)
                float supH = innerPwr.height * supFrac;
                Rect fillRect = new Rect(innerPwr.x, innerPwr.yMax - supH, innerPwr.width, supH);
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
                }
            }

            // Sunken cavity collar / glass tube bezel frame BEFORE slider so the metal demand collar always slides cleanly ON TOP!
            DrawOverlayFrame(pwr, texs?.PowerBarFrameUri, _colBorder, _powerFrameBleedPx);

            // Top-layer mechanical demand collar slider (clearly visible even at 0 demand!)
            float demY = innerPwr.yMax - innerPwr.height * demFrac;
            Rect sliderRect = new Rect(
                pwr.x + (pwr.width - _powerSliderW) * 0.5f,
                demY - _powerSliderH * 0.5f,
                _powerSliderW,
                _powerSliderH);
            var sliderTex = TryGetUiTexture(texs?.PowerSliderUri);
            if (sliderTex != null)
            {
                GUI.DrawTexture(sliderRect, sliderTex, ScaleMode.StretchToFill);
            }
            else
            {
                DrawSolid(new Rect(pwr.x - 1f, demY - 1f, pwr.width + 2f, 3f), new Color(0f, 0f, 0f, 0.75f));
                DrawSolid(new Rect(pwr.x - 1f, demY - 1f, pwr.width + 2f, 2f), _colPowerSlider);
            }

            string pwrState = econ.IsLowPower ? "低电警告！" : (isTight ? "电力吃紧！" : "供电正常");
            RegisterHover(pwr, "电力仪 (Power)", $"发电: {econ.PowerProduced} | 耗电: {econ.PowerConsumed}\n状态: {pwrState}", false);

            // 3. Big Square Live Radar (272 x 272, x: +36..+308, y: 40..312)
            Rect radarRect = new Rect(r.x + 36f, r.y + 40f, 272f, 272f);
            var radarBgTex = TryGetUiTexture(texs?.RadarBgUri);
            if (radarBgTex != null)
                GUI.DrawTexture(radarRect, radarBgTex, ScaleMode.StretchToFill);
            else
                DrawSolid(radarRect, _colInstrumentBg);
            if (_radarTex != null) GUI.DrawTexture(radarRect, _radarTex, ScaleMode.StretchToFill);
            DrawOverlayFrame(radarRect, texs?.RadarFrameUri, _colBorder, _radarFrameBleedPx);
            HandleRadarInteraction(radarRect);

            // 4. Recessed Funds LCD Readout aligned with lower 244px core (x: lowerColumnX+8 .. +252, y: 315..337)
            Rect fundsRect = new Rect(lowerColumnX + 8f, r.y + 315f, 244f, 22f);
            DrawWellBox(fundsRect, texs?.FundsBgUri, _colInstrumentBg, _colBorder);
            Rect fundsTextRect = new Rect(fundsRect.x + _fundsTextLeftPadPx, fundsRect.y, fundsRect.width - _fundsTextLeftPadPx, fundsRect.height);
            DrawShadowedLabel(fundsTextRect, econ.Funds.ToString(CultureInfo.InvariantCulture), _fundsStyle);
            RegisterHover(fundsRect, "资金 (Funds)", $"当前可用资金: ${econ.Funds:N0}\n矿车自动采矿返航持续增加。", false);

            // 5. Optional Dedicated Left-Overhang Collapse/Expand Latch (occupies the 56x54 step slot to the left of Q!)
            if (_showCollapseButton)
            {
                Rect colBtn = new Rect(r.x + 8f, r.y + 342f, 48f, 46f);
                bool colHover = IsHovered(colBtn);
                DrawButtonBase(colBtn, _m2Expanded, colHover, _m2Expanded ? _colBtnHighlight : _colCardBg, _m2Expanded ? _colBtnHighlightBorder : _colBorder);

                string colUri = _m2Expanded && !string.IsNullOrEmpty(texs?.CollapseIconOnUri)
                    ? texs.CollapseIconOnUri
                    : texs?.CollapseIconUri;
                var colIcon = TryGetUiTexture(colUri);
                if (colIcon != null)
                {
                    GUI.DrawTexture(new Rect(colBtn.x + 7f, colBtn.y + 7f, colBtn.width - 14f, colBtn.height - 14f), colIcon, ScaleMode.ScaleToFit);
                }
                else
                {
                    DrawShadowedLabel(colBtn, _m2Expanded ? "▲" : "▼", _centerBoldStyle);
                }

                if (GUI.Button(colBtn, GUIContent.none, GUIStyle.none))
                {
                    _m2Expanded = !_m2Expanded;
                }
                RegisterHover(colBtn, _m2Expanded ? "收起面板" : "展开面板", "折叠或展开下方建造 / 编队网格面板，释放右侧战场视野。", false);
            }

            // 6. Stepped Lower Tab Band (width 260px, aligned directly above M2 3-column grid: 4 x 58x46, gap 4 -> 244px!)
            for (int i = 0; i < 4; i++)
            {
                Rect tr = new Rect(lowerColumnX + 8f + i * 62f, r.y + 342f, 58f, 46f);
                var tabEnum = (CncSidebarTab)i;
                bool active = _m2Expanded && !_showingSelectionGrid && _activeTab == tabEnum;
                bool hovered = IsHovered(tr);
                int itemCount = _prodTabEntities[i]?.Count ?? 0;
                bool hasProducer = ResolvePrimaryProducerForTab(tabEnum) != null;
                bool tabAvailable = itemCount > 0 && hasProducer;

                Color bg = active ? _colBtnHighlight : (tabAvailable ? _colCardBg : _colCardDisabledBg);
                DrawButtonBase(tr, active, hovered, bg, active ? _colBtnHighlightBorder : _colBorder, available: tabAvailable);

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

                // Subtle Q / W / E / R corner hotkey letter with drop shadow
                _smallStyle.normal.textColor = active ? Color.white : _colHotkeyText;
                DrawShadowedLabel(new Rect(tr.x + 3f, tr.y + 1f, 16f, 15f), TabShortTags[i], _smallStyle);
                _smallStyle.normal.textColor = _colText;

                // RA2 status indicator on Q (Buildings) / W (Defenses): slim progress bar while building, pulsing gold when Ready!
                string tabStatusHint = string.Empty;
                if (i == 0 || i == 1)
                {
                    var slot = _world.GetStructureBuildSlot(_seat.SeatId, isDefense: i == 1);
                    if (slot.HasActive)
                    {
                        if (slot.IsReady)
                        {
                            float pulse = 0.65f + 0.35f * Mathf.Sin(Time.unscaledTime * 6.5f);
                            Color readyCol = new Color(_colFunds.r, _colFunds.g, _colFunds.b, pulse);
                            DrawSolid(new Rect(tr.x + 3f, tr.yMax - 5f, tr.width - 6f, 3f), readyCol);
                            DrawBorder(tr, readyCol);
                            tabStatusHint = $"\n[就绪] 按 [{TabShortTags[i]}] 立即选中摆放！";
                        }
                        else
                        {
                            DrawSolid(new Rect(tr.x + 3f, tr.yMax - 4f, (tr.width - 6f) * slot.Progress, 2f), _colProgressBar);
                            tabStatusHint = $"\n建造中: {slot.RemainingSec:F1}s";
                        }
                    }
                }

                if (GUI.Button(tr, GUIContent.none, GUIStyle.none))
                {
                    SelectProductionTab(tabEnum);
                }

                string tabDesc;
                if (i == 0)
                {
                    tabDesc = hasProducer
                        ? $"单建造序列 | 可用项: {itemCount}\n快捷键 [Q] 选中主基地并展开建筑栏（就绪时自动拿起摆放，双击 Q 聚焦，再次按下不隐藏）。{tabStatusHint}"
                        : "当前无已部署建造厂，建筑栏不可用。\n按 [Q] 选中主基地车后按 [F] 展开基地即可建造。";
                }
                else if (i == 1)
                {
                    tabDesc = hasProducer
                        ? $"单建造序列 | 可用项: {itemCount}\n快捷键 [W] 选中主基地并切换防御栏（取消建筑摆放，就绪时自动拿起摆放，再次按下不隐藏）。{tabStatusHint}"
                        : "当前无已部署建造厂，防御栏不可用。\n请先按 [Q] 选中主基地车并按 [F] 展开基地。";
                }
                else if (i == 2)
                {
                    tabDesc = hasProducer
                        ? $"单建造序列 | 可用项: {itemCount}\n快捷键 [E] 选中主兵营并展开步兵栏（双击 E 聚焦，再次按下不隐藏）；选中任意兵营按 [空格] 或双击可设为主要建筑。"
                        : "当前无已建成的兵营，步兵栏不可用。\n请先在建筑栏 (Q) 建造兵营。";
                }
                else
                {
                    tabDesc = hasProducer
                        ? $"单建造序列 | 可用项: {itemCount}\n快捷键 [R] 选中主重工并展开重工栏（双击 R 聚焦，再次按下不隐藏）；选中任意重工按 [空格] 或双击可设为主要建筑。"
                        : "当前无已建成的重工/空指部/船厂，重工栏不可用。\n请先在建筑栏 (Q) 建造机甲工厂。";
                }
                RegisterHover(tr, TabNames[i], tabDesc, false);
            }
        }

        // =====================================================================
        // M2: MID-RIGHT DYNAMIC CONTENT (Logic 260x80..360 | Canvas 300xH+24, Vertical 3-Slice)
        // =====================================================================
        private void DrawM2DynamicPanel(Rect r, int funds)
        {
            var texs = _activeTheme.Textures;
            Rect canvas = new Rect(r.x - M2BleedLeft, r.y - M2BleedVert, r.width + M2BleedLeft, r.height + M2BleedVert * 2f);
            DrawM2ThreeSlicePlate(r, canvas, texs?.M2PanelBgUri, texs?.WindowFrameUri);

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

        private static Rect GetGridCardRect(Rect panelRect, int index)
        {
            int col = index % 3;
            int row = index / 3;
            return new Rect(
                panelRect.x + 8f + col * (CardWidth + CardGapX),
                panelRect.y + CardPadY + row * (CardHeight + CardGapY),
                CardWidth,
                CardHeight);
        }

        private void DrawM2ProductionGrid(Rect r, int funds)
        {
            var list = _prodTabEntities[(int)_activeTab];
            int itemCount = list?.Count ?? 0;

            var texs = _activeTheme.Textures;
            var emptySlotTex = TryGetUiTexture(texs?.EmptySlotUri);
            var cardFrameTex = TryGetUiTexture(texs?.CardFrameUri);
            var hoverFrameTex = TryGetUiTexture(texs?.CardHoverFrameUri);
            var selFrameTex = TryGetUiTexture(texs?.CardSelectedFrameUri);
            var veilTex = TryGetUiTexture(texs?.ProgressVeilUri);
            for (int i = 0; i < MaxGridSlots; i++)
            {
                Rect card = GetGridCardRect(r, i);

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
                bool hasPrereq = _world.SeatHasPrerequisites(_seat.SeatId, spec.Prerequisites);
                bool hovered = Event.current != null && card.Contains(Event.current.mousePosition);

                bool isThisStructSlot = false;
                bool isOtherStructBusy = false;
                bool isStructReady = false;
                bool isStructBuilding = false;
                float structRemainingSec = 0f;
                int qCount = 0;
                float progress = 0f;

                if (isStruct)
                {
                    var slot = _world.GetStructureBuildSlot(_seat.SeatId, SimulationWorld.IsDefenseStructure(spec));
                    isThisStructSlot = slot.HasActive && string.Equals(slot.DefId, spec.Id, StringComparison.OrdinalIgnoreCase);
                    isOtherStructBusy = slot.HasActive && !isThisStructSlot;
                    isStructReady = isThisStructSlot && slot.IsReady;
                    isStructBuilding = isThisStructSlot && !slot.IsReady;
                    structRemainingSec = slot.RemainingSec;
                    if (isStructBuilding) progress = slot.Progress;
                }
                else
                {
                    GetQueueInfo(spec.Id, out qCount, out progress);
                }

                bool isActivePlace = isStructReady && string.Equals(_humanInput.ActiveBuildStructureId, spec.Id, StringComparison.OrdinalIgnoreCase);
                bool canBuild = isStruct
                    ? (isThisStructSlot || (!isOtherStructBusy && hasPrereq && funds >= spec.Cost))
                    : (hasPrereq && funds >= spec.Cost);

                DrawSolid(card, canBuild ? _colCardBg : _colCardDisabledBg);
                Rect innerCard = new Rect(card.x + 1f, card.y + 1f, card.width - 2f, card.height - 2f);
                var cameo = TryGetUiTexture(spec.IconUri);
                if (cameo != null)
                {
                    Color prevCol = GUI.color;
                    if (!canBuild)
                        GUI.color = Color.Lerp(Color.white, _colDisabledCardTint, _disabledDimAlpha);
                    GUI.DrawTexture(innerCard, cameo, ScaleMode.ScaleAndCrop);
                    GUI.color = prevCol;
                    if (!canBuild && !isThisStructSlot)
                    {
                        DrawSolid(innerCard, new Color(0.05f, 0.06f, 0.08f, 0.45f));
                    }
                }
                else
                {
                    GUI.Label(card, spec.DisplayName, _centerBoldStyle);
                }

                // 4-mode GPU anti-aliased frosted progress veil (CW / CCW / TopDown / BottomUp) + optional bottom bar
                if (isStructBuilding || (!isStruct && progress > 0.001f))
                {
                    DrawCardProgressVeil(innerCard, progress, veilTex);
                    if (_progressBarHeightPx > 0)
                    {
                        DrawSolid(new Rect(innerCard.x, innerCard.yMax - _progressBarHeightPx, innerCard.width * progress, _progressBarHeightPx), _colProgressBar);
                    }
                }

                // Distinct Active/Selected Frame vs Ready Pulse vs Hover Frame vs Normal Card Frame
                if (isActivePlace && selFrameTex != null)
                    GUI.DrawTexture(card, selFrameTex, ScaleMode.StretchToFill);
                else if (hovered && (hoverFrameTex ?? selFrameTex) != null)
                    GUI.DrawTexture(card, hoverFrameTex ?? selFrameTex, ScaleMode.StretchToFill);
                else if (cardFrameTex != null)
                    GUI.DrawTexture(card, cardFrameTex, ScaleMode.StretchToFill);
                else
                    DrawBorder(card, isActivePlace ? _colBtnHighlightBorder : (hovered ? _factionAccent : _colBorder));

                // RA2 "READY / 就绪" badge on completed structure card
                if (isStructReady)
                {
                    float pulse = isActivePlace ? 1f : (0.70f + 0.30f * Mathf.Sin(Time.unscaledTime * 6.5f));
                    DrawBorder(innerCard, new Color(_colFunds.r, _colFunds.g, _colFunds.b, pulse));
                    Rect badge = new Rect(innerCard.x + 4f, innerCard.yMax - 20f, innerCard.width - 8f, 16f);
                    DrawSolid(badge, new Color(0.06f, 0.08f, 0.10f, 0.86f));
                    Color origCol = _centerBoldStyle.normal.textColor;
                    _centerBoldStyle.normal.textColor = isActivePlace ? Color.white : _colFunds;
                    DrawShadowedLabel(badge, isActivePlace ? "摆放中" : "就绪", _centerBoldStyle);
                    _centerBoldStyle.normal.textColor = origCol;
                }
                // Pure Kane's Wrath unit card: NO price bar clutter; show white count ONLY when queued!
                else if (qCount > 0)
                {
                    DrawShadowedLabel(new Rect(card.x, card.y, card.width, card.height - 4f), qCount.ToString(), _bigCountStyle);
                }

                var ev = Event.current;
                if (ev != null && ev.type == EventType.MouseDown && card.Contains(ev.mousePosition))
                {
                    if (ev.button == 0)
                    {
                        if (isStruct)
                        {
                            if (isStructReady)
                            {
                                _humanInput.BeginBuildPlacement(spec.Id);
                            }
                            else if (!isStructBuilding && !isOtherStructBusy)
                            {
                                _humanInput.SubmitProduce(spec.Id);
                            }
                        }
                        else
                        {
                            _humanInput.SubmitProduce(spec.Id);
                        }
                        ev.Use();
                    }
                    else if (ev.button == 1)
                    {
                        if (isStruct && isThisStructSlot)
                        {
                            _humanInput.SubmitCancelProduction(spec.Id);
                            ev.Use();
                        }
                        else if (!isStruct && qCount > 0)
                        {
                            _humanInput.SubmitCancelProduction(spec.Id);
                            ev.Use();
                        }
                    }
                }

                if (hovered)
                {
                    string prereqLine = string.Empty;
                    if (!hasPrereq && spec.Prerequisites != null && spec.Prerequisites.Count > 0)
                    {
                        string pName = _world.Database.Entities.TryGetById(spec.Prerequisites[0], out var pSpec) && !string.IsNullOrEmpty(pSpec.DisplayName)
                            ? pSpec.DisplayName
                            : spec.Prerequisites[0];
                        prereqLine = $"\n[未解锁] 前置需要: {pName}";
                    }
                    string buildStateLine = string.Empty;
                    if (isStruct)
                    {
                        string tabKey = TabShortTags[(int)_activeTab];
                        if (isStructReady)
                            buildStateLine = $"\n>> [就绪] 左键或按 [{tabKey}] 选中摆放 | 右键取消并退款";
                        else if (isStructBuilding)
                            buildStateLine = $"\n>> 建造计时中 ({structRemainingSec:F1}s) | 右键取消并退款";
                        else if (isOtherStructBusy)
                            buildStateLine = "\n>> 当前建造栏已有建筑在建或就绪";
                    }
                    else if (qCount > 0)
                    {
                        buildStateLine = $"\n>> 队列中: ×{qCount} | 左键追加 | 右键取消并退款";
                    }
                    RegisterHover(card, spec.DisplayName,
                        $"造价: ${spec.Cost} | 耗时: {spec.BuildTimeSec:F0}s\n生命: {spec.MaxHp:F0} | 护甲: {spec.ArmorType}" +
                        (spec.PowerDelta != 0 ? $"\n电力: {spec.PowerDelta:+0;-0;0}" : string.Empty) +
                        prereqLine + buildStateLine +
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
                Rect card = GetGridCardRect(r, i);

                var cameo = TryGetUiTexture(ent.Spec.IconUri);
                if (cameo != null)
                    GUI.DrawTexture(new Rect(card.x + 2f, card.y + 2f, card.width - 4f, card.height - 8f), cameo, ScaleMode.ScaleAndCrop);
                else
                {
                    DrawSolid(card, _colCardBg);
                    GUI.Label(card, ent.Spec.DisplayName, _centerBoldStyle);
                }

                if (selFrameTex != null)
                    GUI.DrawTexture(card, selFrameTex, ScaleMode.StretchToFill);
                else
                    DrawBorder(card, _colSelCardBorder);

                // Individual HP bar along bottom edge (3-stop bright High->Mid->Low color)
                float hpRatio = ent.MaxHp > 0f ? Mathf.Clamp01(ent.Hp / ent.MaxHp) : 0f;
                DrawSolid(new Rect(card.x + 2f, card.yMax - 6f, card.width - 4f, 4f), _colInstrumentBg);
                DrawSolid(new Rect(card.x + 2f, card.yMax - 6f, (card.width - 4f) * hpRatio, 4f), EvaluateHpColor(hpRatio));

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
                Rect card = GetGridCardRect(r, i);

                var cameo = TryGetUiTexture(grp.Spec.IconUri);
                if (cameo != null)
                    GUI.DrawTexture(new Rect(card.x + 2f, card.y + 2f, card.width - 4f, card.height - 8f), cameo, ScaleMode.ScaleAndCrop);
                else
                {
                    DrawSolid(card, _colCardBg);
                    GUI.Label(card, grp.Spec.DisplayName, _centerBoldStyle);
                }

                if (selFrameTex != null)
                    GUI.DrawTexture(card, selFrameTex, ScaleMode.StretchToFill);
                else
                    DrawBorder(card, _colFunds);

                // Bold centered group count (like Kane's Wrath "3", "13")
                DrawShadowedLabel(new Rect(card.x, card.y, card.width, card.height - 8f), grp.Count.ToString(), _bigCountStyle);

                // Group average HP bar (3-stop bright High->Mid->Low color)
                float hpRatio = grp.TotalMaxHp > 0f ? Mathf.Clamp01(grp.TotalHp / grp.TotalMaxHp) : 0f;
                DrawSolid(new Rect(card.x + 2f, card.yMax - 6f, card.width - 4f, 4f), _colInstrumentBg);
                DrawSolid(new Rect(card.x + 2f, card.yMax - 6f, (card.width - 4f) * hpRatio, 4f), EvaluateHpColor(hpRatio));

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
        // M3: BOTTOM-RIGHT SELECTION DETAIL & ACTIVE SKILL PANEL (Logic 260x236 | Canvas 300x252)
        // =====================================================================
        private void DrawM3SelectionPanel(Rect r)
        {
            var texs = _activeTheme.Textures;
            Rect canvas = new Rect(r.x - M3BleedLeft, r.y - M3BleedTop, r.width + M3BleedLeft, r.height + M3BleedTop);
            DrawPanelPlate(r, canvas, texs?.M3PanelBgUri, texs?.WindowFrameUri);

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

            // 1. Top Merged Title + Full-Bar HP Gauge (x: 8..252, y: 6..28, 244 x 22)
            Rect titleBar = new Rect(r.x + 8f, r.y + 6f, 244f, 22f);
            bool hasTitleFrame = TryGetUiTexture(texs?.TitleBarFrameUri) != null;
            DrawSolid(hasTitleFrame ? new Rect(titleBar.x + 1.5f, titleBar.y + 1.5f, titleBar.width - 3f, titleBar.height - 3f) : titleBar, _colInstrumentBg);
            float hpRatio = totalMaxHp > 0f ? Mathf.Clamp01(totalHp / totalMaxHp) : 0f;
            Color hpCol = EvaluateHpColor(hpRatio);
            Rect hpRect = new Rect(titleBar.x + 2f, titleBar.y + 2f, (titleBar.width - 4f) * hpRatio, titleBar.height - 4f);
            var hpFillTex = TryGetUiTexture(texs?.HpBarFillUri);
            if (hpFillTex != null)
            {
                Color prev = GUI.color;
                GUI.color = new Color(hpCol.r, hpCol.g, hpCol.b, 0.94f);
                GUI.DrawTexture(hpRect, hpFillTex, ScaleMode.StretchToFill);
                GUI.color = prev;
            }
            else
            {
                DrawSolid(hpRect, new Color(hpCol.r * 0.65f, hpCol.g * 0.65f, hpCol.b * 0.65f, 0.92f));
            }
            DrawOverlayFrame(titleBar, texs?.TitleBarFrameUri, _colBorder, _instrumentFrameBleedPx);
            string titleText = isMixed
                ? $"混合编队 ({_selectedEntitiesScratch.Count})"
                : (_world.IsPrimaryBuilding(primary) ? $"{primary.Spec.DisplayName} [主要]" : primary.Spec.DisplayName);
            DrawShadowedLabel(titleBar, titleText, _headerStyle);

            // 2. Upper-Left Count Slot (x: 8..86, y: 34..94, 78 x 60, aligned with M2 Col 0!)
            Rect countSlot = new Rect(r.x + 8f, r.y + 34f, 78f, 60f);
            DrawWellBox(countSlot, texs?.EmptySlotUri, _colInstrumentBg, _colBorder);
            if (!isMixed && _selectedEntitiesScratch.Count > 1)
            {
                _bigCountStyle.alignment = TextAnchor.LowerRight;
                DrawShadowedLabel(new Rect(countSlot.x, countSlot.y, countSlot.width - 6f, countSlot.height - 4f), $"x{_selectedEntitiesScratch.Count}", _bigCountStyle);
                _bigCountStyle.alignment = TextAnchor.LowerCenter;
            }

            // 3. Lower-Left Big Active Ability Slot (x: 8..86, y: 98..174, 78 x 76)
            Rect abilSlot = new Rect(r.x + 8f, r.y + 98f, 78f, 76f);
            if (hasDeployOrPack)
            {
                bool abilHover = IsHovered(abilSlot);
                DrawButtonBase(abilSlot, true, abilHover, _colBtnHighlight, _colBtnHighlightBorder);
                string key = deployTargetIsStruct ? "Deploy" : "Pack";
                string uri = null;
                texs?.SkillIconUris?.TryGetValue(key, out uri);
                var abilTex = TryGetUiTexture(uri);
                if (abilTex != null)
                    GUI.DrawTexture(new Rect(abilSlot.x + 3f, abilSlot.y + 3f, abilSlot.width - 6f, abilSlot.height - 6f), abilTex, ScaleMode.ScaleToFit);

                _smallStyle.normal.textColor = _colHotkeyText;
                DrawShadowedLabel(new Rect(abilSlot.x + 4f, abilSlot.y + 2f, 16f, 15f), "F", _smallStyle);
                _smallStyle.normal.textColor = _colText;

                if (GUI.Button(abilSlot, GUIContent.none, GUIStyle.none))
                    _humanInput.TriggerActiveAbility();

                RegisterHover(abilSlot,
                    deployTargetIsStruct ? "部署建造厂 (F)" : "收纳回 MCV (F)",
                    ">> 按 F 或点击立即部署 / 收纳变形。", false);
            }
            else
            {
                // Clean empty recessed skill socket when selected entity has no active ability (no fake deploy icon!)
                DrawWellBox(abilSlot, texs?.EmptySlotUri, _colCardDisabledBg, _colBorder * 0.75f);
                RegisterHover(abilSlot, "主动技能 (F)", "当前对象无额外主动技能。", false);
            }

            // 4. Right Big Portrait / Faction Emblem Frame (x: 91..252, y: 34..174, 161 x 140, spans M2 Col 1+2!)
            Rect portraitBox = new Rect(r.x + 91f, r.y + 34f, 161f, 140f);
            if (TryGetUiTexture(texs?.PortraitFrameUri) == null)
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
            DrawOverlayFrame(portraitBox, texs?.PortraitFrameUri, _colBorder, _instrumentFrameBleedPx);

            // 5. Bottom 3 Compact Extension Slots (78 x 50 each, aligned 1:1 with M2 3 columns!)
            for (int i = 0; i < 3; i++)
            {
                Rect ext = new Rect(r.x + 8f + i * (CardWidth + CardGapX), r.y + 180f, CardWidth, 50f);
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
            ("Aggressive", "Aggressive",     "侵", "侵略姿态",     ">> 主动追击并优先集火视野内残血敌军。"),
            ("Guard",      "Default",        "警", "警戒姿态",     ">> 在当前位置附近自动迎击进入射程的敌军（默认）。"),
            ("HoldGround", "KiteAtMaxRange", "守", "固守 / 风筝姿态", ">> 保持最大射程拉扯输出，不盲目深入追击。"),
            ("HoldFire",   "RetreatBelowHp", "避", "规避后撤姿态",  ">> 生命低于 30% 时自动停火并向基地方向后撤保命。"),
        };

        private void DrawM4BottomCommandBar(Rect bar)
        {
            var texs = _activeTheme.Textures;
            Rect canvas = new Rect(bar.x, bar.y - M4BleedTop, bar.width + M4BleedRight, bar.height + M4BleedTop);
            DrawPanelPlate(bar, canvas, texs?.M4PanelBgUri, texs?.WindowFrameUri);

            float bx = bar.x + 8f;
            float by = bar.y + 5f;
            float bw = 46f;
            float bh = 32f;

            // Left 5 tactical commands (x: 8..254, 46x32, gap 4)
            for (int i = 0; i < LeftCmdItems.Length; i++)
            {
                var item = LeftCmdItems[i];
                Rect r = new Rect(bx + i * 50f, by, bw, bh);
                bool active = (item.Key == "AttackMove" && _humanInput.IsAttackMoveArmed);
                bool hovered = IsHovered(r);
                DrawButtonBase(r, active, hovered, active ? _factionAccent : _colCardBg, active ? _colFunds : _colBorder);

                Texture2D tex = ResolveAuxOrSkillTex(item.Key);
                if (tex != null)
                    GUI.DrawTexture(new Rect(r.x + 5f, r.y + 3f, r.width - 10f, r.height - 6f), tex, ScaleMode.ScaleToFit);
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

            // Vertical divider (x: 262..264)
            float divX = bar.x + 262f;
            DrawSolid(new Rect(divX, bar.y + 7f, 2f, bar.height - 14f), _factionAccent);

            // Right 4 stances (x: 272..476, 48x32, gap 4)
            float sx = bar.x + 272f;
            string activeStance = _humanInput.ActiveStanceTag ?? "Default";
            for (int i = 0; i < RightStanceItems.Length; i++)
            {
                var st = RightStanceItems[i];
                Rect r = new Rect(sx + i * 52f, by, 48f, bh);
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
            DrawShadowedLabel(new Rect(box.x + 10f, box.y + 6f, box.width - 20f, 22f), _hoverTitle, _headerStyle);
            _headerStyle.alignment = TextAnchor.MiddleCenter;
            _headerStyle.normal.textColor = _colText;

            DrawShadowedLabel(new Rect(box.x + 10f, box.y + 30f, box.width - 20f, box.height - 36f), _hoverBody ?? string.Empty, _tooltipBodyStyle);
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
            DrawPanelPlate(modal, modal, _activeTheme.Textures?.ModalFrameUri, _activeTheme.Textures?.WindowFrameUri);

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
                DrawShadowedLabel(rect, fallbackGlyph, _centerBoldStyle);
            RegisterHover(rect, title, desc, false);
        }

        private void DrawCardProgressVeil(Rect rect, float progress, Texture2D frostedTex)
        {
            if (_cardVeilMat != null)
            {
                if (Event.current == null || Event.current.type == EventType.Repaint)
                {
                    _cardVeilMat.SetColor("_VeilColor", _colProgressVeil);
                    _cardVeilMat.SetColor("_EdgeColor", _colProgressEdgeGlow);
                    _cardVeilMat.SetFloat("_Progress", Mathf.Clamp01(progress));
                    _cardVeilMat.SetFloat("_Mode", _cardProgressMode);
                    Graphics.DrawTexture(rect, frostedTex != null ? frostedTex : _pixel, _cardVeilMat);
                }
                return;
            }

            // Headless fallback if shader unavailable
            float remH = rect.height * (1f - Mathf.Clamp01(progress));
            float y = _cardProgressMode == 2 ? (rect.yMax - remH) : rect.y;
            DrawSolid(new Rect(rect.x, y, rect.width, remH), _colProgressVeil);
        }

        private static bool IsHovered(Rect rect)
        {
            return Event.current != null && rect.Contains(Event.current.mousePosition);
        }

        private void DrawSlicedTexture(Rect rect, Texture2D tex, float opacity = 1f)
        {
            if (Event.current == null || Event.current.type == EventType.Repaint)
            {
                // Adaptive border scaling for compact buttons (e.g., 46x32 M4 & 52x28 tools) so rims stay crisp and never crush icons!
                float minDim = Mathf.Min(rect.width, rect.height);
                float dimScale = Mathf.Clamp(minDim / 52f, 0.35f, 1f);
                int scaledB = Mathf.Max(2, Mathf.RoundToInt(_sliceBorderPx * dimScale));
                int maxTexB = Mathf.Min(tex.width / 3, tex.height / 3);
                int maxRectB = Mathf.Max(1, Mathf.FloorToInt(minDim * 0.32f));
                int b = Mathf.Clamp(scaledB, 1, Mathf.Min(maxTexB, maxRectB));
                if (opacity < 0.999f)
                {
                    Color prev = GUI.color;
                    GUI.color = new Color(1f, 1f, 1f, opacity);
                    Graphics.DrawTexture(rect, tex, b, b, b, b);
                    GUI.color = prev;
                }
                else
                {
                    Graphics.DrawTexture(rect, tex, b, b, b, b);
                }
            }
        }

        private void DrawTintedPanelTexture(Rect rect, Texture2D tex)
        {
            if (_panelTextureOpacity < 0.999f)
            {
                Color prev = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, _panelTextureOpacity);
                GUI.DrawTexture(rect, tex, ScaleMode.StretchToFill);
                GUI.color = prev;
            }
            else
            {
                GUI.DrawTexture(rect, tex, ScaleMode.StretchToFill);
            }
        }

        private void DrawPanelPlate(Rect logicRect, Rect visualCanvasRect, string modulePlateUri, string fallbackWindowUri)
        {
            var plateTex = TryGetUiTexture(modulePlateUri);
            if (plateTex != null)
            {
                // Visual canvas plate may extend outside logicRect (bleed margins); extra overhang is purely visual & passes clicks through.
                DrawTintedPanelTexture(visualCanvasRect, plateTex);
                return;
            }
            var frameTex = TryGetUiTexture(fallbackWindowUri);
            if (frameTex != null)
            {
                DrawSlicedTexture(logicRect, frameTex, _panelTextureOpacity);
                return;
            }
            DrawSolid(logicRect, _colPanelBg);
            DrawSolid(new Rect(logicRect.x, logicRect.y, 2f, logicRect.height), _factionAccent);
            DrawBorder(logicRect, _colBorder);
        }

        private void DrawM2ThreeSlicePlate(Rect logicRect, Rect visualCanvasRect, string modulePlateUri, string fallbackWindowUri)
        {
            var plateTex = TryGetUiTexture(modulePlateUri);
            if (plateTex != null)
            {
                // Horizontal width is fixed (296px) so left/right borders = 0 preserves arbitrary horizontal silhouettes 1:1;
                // top/bottom vertical caps prevent squashing bevels & rivets across 1..5 dynamic rows!
                if (Event.current == null || Event.current.type == EventType.Repaint)
                {
                    int maxTexCap = plateTex.height / 3;
                    int maxRectCap = Mathf.Max(1, Mathf.FloorToInt(visualCanvasRect.height * 0.42f));
                    int cap = Mathf.Clamp(_m2VerticalCapPx, 1, Mathf.Min(maxTexCap, maxRectCap));
                    if (_panelTextureOpacity < 0.999f)
                    {
                        Color prev = GUI.color;
                        GUI.color = new Color(1f, 1f, 1f, _panelTextureOpacity);
                        Graphics.DrawTexture(visualCanvasRect, plateTex, 0, 0, cap, cap);
                        GUI.color = prev;
                    }
                    else
                    {
                        Graphics.DrawTexture(visualCanvasRect, plateTex, 0, 0, cap, cap);
                    }
                }
                return;
            }
            DrawPanelPlate(logicRect, visualCanvasRect, null, fallbackWindowUri);
        }

        private void DrawShadowedLabel(Rect rect, string text, GUIStyle style)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (_shadowOffsetPx > 0 && _colTextShadow.a > 0.01f)
            {
                Color orig = style.normal.textColor;
                style.normal.textColor = _colTextShadow;
                GUI.Label(new Rect(rect.x + _shadowOffsetPx, rect.y + _shadowOffsetPx, rect.width, rect.height), text, style);
                style.normal.textColor = orig;
            }
            GUI.Label(rect, text, style);
        }

        private void DrawButtonBase(Rect rect, bool active, bool hovered, Color fallbackBg, Color fallbackBorder, bool available = false)
        {
            var texs = _activeTheme.Textures;
            Texture2D tex = null;
            if (active) tex = TryGetUiTexture(texs?.ButtonActiveUri);
            if (tex == null && hovered) tex = TryGetUiTexture(texs?.ButtonHoverUri);
            if (tex == null && available) tex = TryGetUiTexture(texs?.ButtonAvailableUri);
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

        private void DrawOverlayFrame(Rect rect, string frameUri, Color fallbackBorder, int bleedPx = 0)
        {
            var tex = TryGetUiTexture(frameUri);
            if (tex != null)
            {
                Rect drawRect = bleedPx > 0
                    ? new Rect(rect.x - bleedPx, rect.y - bleedPx, rect.width + bleedPx * 2f, rect.height + bleedPx * 2f)
                    : rect;
                GUI.DrawTexture(drawRect, tex, ScaleMode.StretchToFill);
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
                    filterMode = FilterMode.Bilinear
                };
                _scope.Track(_radarTex, UnityObjectReleaser.Release);
            }

            _radarBasePixels = new Color32[RadarResolution * RadarResolution];
            _radarFramePixels = new Color32[RadarResolution * RadarResolution];

            var terrain = _world.Map.Terrain;
            var bounds = terrain.PlayableBounds;
            float sizeX = Mathf.Max(1f, bounds.MaxX - bounds.MinX);
            float sizeZ = Mathf.Max(1f, bounds.MaxZ - bounds.MinZ);

            float stepX = sizeX / RadarResolution;
            float stepZ = sizeZ / RadarResolution;
            for (int y = 0; y < RadarResolution; y++)
            {
                float wz = bounds.MinZ + ((y + 0.5f) / RadarResolution) * sizeZ;
                for (int x = 0; x < RadarResolution; x++)
                {
                    float wx = bounds.MinX + ((x + 0.5f) / RadarResolution) * sizeX;
                    float h = terrain.SampleHeight(wx, wz);
                    float w = terrain.SampleWaterLevel(wx, wz);
                    Color c;
                    if (!float.IsNegativeInfinity(w) && h <= w + 0.05f)
                    {
                        c = _colRadarWater;
                    }
                    else
                    {
                        c = Color.Lerp(_colRadarLandLow, _colRadarLandHigh, Mathf.Clamp01(h / 18f));
                        // Directional relief hillshade + subtle tactical grid so flat test maps stay crisp
                        float hx = terrain.SampleHeight(wx + stepX, wz) - terrain.SampleHeight(wx - stepX, wz);
                        float hz = terrain.SampleHeight(wx, wz + stepZ) - terrain.SampleHeight(wx, wz - stepZ);
                        float shade = Mathf.Clamp(1f + (-hx + hz) * 0.14f, 0.72f, 1.28f);
                        if ((x % 32 == 0) || (y % 32 == 0)) shade *= 1.07f;
                        c = new Color(Mathf.Clamp01(c.r * shade), Mathf.Clamp01(c.g * shade), Mathf.Clamp01(c.b * shade), 1f);
                    }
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
            bool hasRadarBg = TryGetUiTexture(_activeTheme.Textures?.RadarBgUri) != null;
            Color32 unexpCol = hasRadarBg
                ? new Color32(_colRadarUnexplored.r, _colRadarUnexplored.g, _colRadarUnexplored.b, 145)
                : _colRadarUnexplored;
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
                            _radarFramePixels[idx] = unexpCol;
                        else if (state == VisibilityState.Explored)
                        {
                            var p = _radarFramePixels[idx];
                            _radarFramePixels[idx] = new Color32((byte)(p.r * _radarExploredDimMul), (byte)(p.g * _radarExploredDimMul), (byte)(p.b * _radarExploredDimMul), 255);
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
                    int px = Mathf.Clamp(Mathf.RoundToInt(((e.Position.X - bounds.MinX) / sizeX) * (RadarResolution - 1)), 2, RadarResolution - 3);
                    int py = Mathf.Clamp(Mathf.RoundToInt(((e.Position.Z - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 2, RadarResolution - 3);
                    Color32 c = e.OwnerSeatId == _seat.SeatId ? ownColor : (e.IsStaleGhost ? staleColor : enemyColor);
                    StampDot(_radarFramePixels, px, py, e.IsStructure ? 3 : 2, c);
                }
            }
            else
            {
                var ents = _world.Entities;
                for (int i = 0; i < ents.Count; i++)
                {
                    var e = ents[i];
                    if (!e.IsAlive) continue;
                    int px = Mathf.Clamp(Mathf.RoundToInt(((e.Position.X - bounds.MinX) / sizeX) * (RadarResolution - 1)), 2, RadarResolution - 3);
                    int py = Mathf.Clamp(Mathf.RoundToInt(((e.Position.Z - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 2, RadarResolution - 3);
                    StampDot(_radarFramePixels, px, py, e.IsStructure ? 3 : 2, e.OwnerSeatId == _seat.SeatId ? ownColor : enemyColor);
                }
            }

            // Smooth 256px Camera Trapezoid Frustum (translucent filled scan fan + crisp outline + center white crosshair!)
            if (_camera != null && _camera.Camera != null)
            {
                Vector3 camPos = _camera.transform.position;
                Vector3 lookDir = _camera.transform.forward;
                float t = Mathf.Abs(lookDir.y) > 0.05f ? -camPos.y / lookDir.y : 0f;
                Vector3 focus = camPos + lookDir * Mathf.Clamp(t, 0f, 300f);
                int cx = Mathf.Clamp(Mathf.RoundToInt(((focus.x - bounds.MinX) / sizeX) * (RadarResolution - 1)), 16, RadarResolution - 17);
                int cy = Mathf.Clamp(Mathf.RoundToInt(((focus.z - bounds.MinZ) / sizeZ) * (RadarResolution - 1)), 12, RadarResolution - 13);
                DrawTrapezoid(_radarFramePixels, cx, cy, 22, 14, 11, _colRadarFrustum, _radarFrustumFillAlpha);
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

        private static void DrawTrapezoid(Color32[] pixels, int cx, int cy, int topHalfW, int botHalfW, int halfH, Color32 col, float fillAlpha)
        {
            if (fillAlpha > 0.01f)
            {
                float a = Mathf.Clamp01(fillAlpha);
                float invA = 1f - a;
                int yMin = Math.Max(0, cy - halfH);
                int yMax = Math.Min(RadarResolution - 1, cy + halfH);
                for (int y = yMin; y <= yMax; y++)
                {
                    float v = (halfH > 0) ? (y - (cy - halfH)) / (float)(halfH * 2) : 0.5f;
                    int hw = Mathf.RoundToInt(Mathf.Lerp(botHalfW, topHalfW, v));
                    int xMin = Math.Max(0, cx - hw);
                    int xMax = Math.Min(RadarResolution - 1, cx + hw);
                    for (int x = xMin; x <= xMax; x++)
                    {
                        int idx = y * RadarResolution + x;
                        var dst = pixels[idx];
                        pixels[idx] = new Color32(
                            (byte)Mathf.Min(255, dst.r * invA + col.r * a),
                            (byte)Mathf.Min(255, dst.g * invA + col.g * a),
                            (byte)Mathf.Min(255, dst.b * invA + col.b * a),
                            255);
                    }
                }
            }

            DrawThickLine(pixels, cx - topHalfW, cy + halfH, cx + topHalfW, cy + halfH, col);
            DrawThickLine(pixels, cx - botHalfW, cy - halfH, cx + botHalfW, cy - halfH, col);
            DrawThickLine(pixels, cx - topHalfW, cy + halfH, cx - botHalfW, cy - halfH, col);
            DrawThickLine(pixels, cx + topHalfW, cy + halfH, cx + botHalfW, cy - halfH, col);

            // Subtle white center crosshair inside frustum (authentic RA3 focus marker)
            Color32 crossCol = new Color32(250, 248, 238, 255);
            DrawLine(pixels, cx - 3, cy, cx + 3, cy, crossCol);
            DrawLine(pixels, cx, cy - 3, cx, cy + 3, crossCol);
        }

        private static void DrawThickLine(Color32[] pixels, int x0, int y0, int x1, int y1, Color32 col)
        {
            DrawLine(pixels, x0, y0, x1, y1, col);
            if (Math.Abs(x1 - x0) >= Math.Abs(y1 - y0))
                DrawLine(pixels, x0, y0 + 1, x1, y1 + 1, col);
            else
                DrawLine(pixels, x0 + 1, y0, x1 + 1, y1, col);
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
