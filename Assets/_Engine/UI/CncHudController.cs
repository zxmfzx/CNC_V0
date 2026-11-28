using System;
using System.Collections.Generic;
using System.Globalization;
using Cnc.Core;
using Cnc.Rendering;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    /// <summary>
    /// Zero-OnGUI Unity 6 UI Toolkit recreation of the exact 1920x1080 stepped Big-Radar C&amp;C HUD
    /// (M1 316->260x392, M2 dynamic 260x0/76..348, M3 260x236 when selected, M4 bottom-left 484x42, M5 Tooltip &amp; Esc Menu).
    /// Binds 100% of external *.uitheme.json Blender-baked 3D plates, frames, 4-state buttons, icons, and Z/X/C hotkeys.
    /// </summary>
    public sealed class CncHudController : MonoBehaviour, IBattlefieldHud
    {
        // Exact 1920x1080 reference layout constants matching the Blender-baked 2x HiDPI Empire plates
        private const float M1UpperWidth = 316f;
        private const float SidebarWidth = 260f;
        private const float LowerOffsetX = M1UpperWidth - SidebarWidth; // 56px left overhang step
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
        private const int MaxGridSlots = 15;

        private static readonly string[] ProdIconKeys = { "Buildings", "Defenses", "Infantry", "Vehicles" };
        private static readonly string[] DefaultTabNames = { "建筑 (Q)", "防御 (W)", "步兵 (E)", "重工 (R)" };
        private static readonly string[] DefaultTabShortTags = { "Q", "W", "E", "R" };

        private static readonly (string Key, string Label, string Title, string Desc)[] M4LeftCommands =
        {
            ("AttackMove", "A",   "攻击移动 (A + 右键)",    ">> 按 A 或点击后，鼠标右键地面推进并自动攻击沿途敌军。"),
            ("Planning",   "ATK", "强制攻击 (Ctrl + 左键/右键)", ">> 按住 Ctrl + 鼠标左键或右键强打矿石、地面坐标或任意单位。"),
            ("Stop",       "S",   "停止 (S)",               ">> 立即取消当前移动与攻击指令。"),
            ("Deploy",     "F",   "主动技能 / 部署收纳 (F)", ">> 触发当前选中单位的主动技能（MCV/建造厂互转）。"),
            ("Formation",  "FRM", "阵型展开",               ">> 自动利用空间网格维持单位间距，防重叠溅射。"),
        };

        private static readonly (string Key, string StanceTag, string Label, string Title, string Desc)[] M4RightStances =
        {
            ("Aggressive", "Aggressive",     "侵", "侵略姿态",       ">> 主动追击并优先集火视野内残血敌军。"),
            ("Guard",      "Default",        "警", "警戒姿态",       ">> 在当前位置附近自动迎击进入射程的敌军（默认）。"),
            ("HoldGround", "KiteAtMaxRange", "守", "固守 / 风筝姿态", ">> 保持最大射程拉扯输出，不盲目深入追击。"),
            ("HoldFire",   "RetreatBelowHp", "避", "规避后撤姿态",    ">> 生命低于 30% 时自动停火并向基地方向后撤保命。"),
        };

        private sealed class TexturedButtonView
        {
            public VisualElement Root;
            public Image Icon;
            public Label FallbackLabel;
            public Label CornerTag;
            public string CommandKey;
            public string DefaultLabel;
            public string DefaultHoverTitle;
            public string DefaultHoverBody;
            public bool Hovered;
            public string HoverTitle;
            public string HoverBody;
            public bool FromBottomBar;
        }

        private sealed class CardSlotView
        {
            public VisualElement Root;
            public Image Cameo;
            public CardProgressVeilElement Veil;
            public Image FrameOverlay;
            public VisualElement HpBack;
            public VisualElement HpFill;
            public Label CenterCountLabel;
            public Label TopBadgeLabel;
            public Label BottomCostLabel;
            public Label FallbackNameLabel;
            public bool Hovered;
            public string HoverTitle;
            public string HoverBody;
            // Runtime binding for clicks
            public string ProdDefId;
            public int SingleEntityId;
            public string GroupDefId;
        }

        private struct SelectionGroupEntry
        {
            public EntitySpec Spec;
            public int Count;
            public float TotalHp;
            public float TotalMaxHp;
        }

        private sealed class WorldBadgeSlot
        {
            public VisualElement Root;
            public Image Icon;
            public Label FallbackLabel;
        }

        private BattlefieldBootstrap _boot;
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private HumanInputSeat _input;
        private RtsCameraController _camController;
        private AssetProvider _assets;
        private DisposableScope _scope;

        private UIDocument _uiDoc;
        private GameObject _hudGo;
        private UiThemeBinder _themeBinder;
        private UiThemeSpec _activeTheme;
        private string _themeOverrideId;
        private WorldHealthBarBatchRenderer _healthBarRenderer;

        // Root & layers
        private VisualElement _root;
        private VisualElement _worldBadgesLayer;
        private VisualElement _marqueeBox;

        // M1 (Top-Right 338/316->260 x 392)
        private VisualElement _m1Container;
        private VisualElement _m1Plate;
        private VisualElement _m1UpperHit;
        private VisualElement _m1LowerHit;
        private readonly TexturedButtonView[] _m1ToolButtons = new TexturedButtonView[3];
        private TexturedButtonView _m1MenuBtn;
        private VisualElement _powerBack;
        private PowerMeterElement _powerMeter;
        private Image _powerFrameOverlay;
        private Image _powerSliderCollar;
        private Image _radarBgImage;
        private RadarMinimapView _radarView;
        private Image _radarFrameOverlay;
        private VisualElement _fundsWell;
        private Label _fundsLabel;
        private TexturedButtonView _collapseBtn;
        private readonly List<TexturedButtonView> _tabViews = new List<TexturedButtonView>(4);
        private float _activeM1Width = M1UpperWidth;
        private float _activeM1Height = M1Height;
        private float _activeRadarSize = 272f;
        private float _activeRadarTop = 10f;

        // M2 (Mid-Right 260 x dynamic)
        private VisualElement _m2Container;
        private VisualElement _m2Plate;
        private readonly List<CardSlotView> _cardSlots = new List<CardSlotView>(MaxGridSlots);

        // M3 (Bottom-Right 260 x 236, hidden when 0 selected)
        private VisualElement _m3Container;
        private VisualElement _m3Plate;
        private VisualElement _m3TitleBack;
        private Image _m3HpFill;
        private Image _m3TitleFrameOverlay;
        private Label _m3TitleLabel;
        private VisualElement _m3CountSlot;
        private Label _m3CountLabel;
        private TexturedButtonView _m3AbilityBtn;
        private VisualElement _m3PortraitBack;
        private Image _m3PortraitImg;
        private Image _m3PortraitFrameOverlay;
        private readonly VisualElement[] _m3ExtSlots = new VisualElement[3];

        // M4 (Bottom-Left 484 x 42)
        private VisualElement _m4Container;
        private VisualElement _m4Plate;
        private readonly List<TexturedButtonView> _m4LeftBtns = new List<TexturedButtonView>(5);
        private VisualElement _m4Divider;
        private readonly List<TexturedButtonView> _m4RightBtns = new List<TexturedButtonView>(4);

        // M5 Tooltip, Status Toast, Esc System Menu
        private Label _statusToastLabel;
        private VisualElement _tooltipPanel;
        private VisualElement _tooltipAccentTop;
        private Label _tooltipTitle;
        private Label _tooltipBody;
        private VisualElement _pauseModalOverlay;
        private VisualElement _pauseModalBox;
        private Label _pauseModalTitle;
        private readonly List<TexturedButtonView> _modalButtons = new List<TexturedButtonView>(4);

        // Dynamic tabs & selection state (exact 2afb163 behavior)
        private readonly List<ProductionTabSpec> _tabs = new List<ProductionTabSpec>(4);
        private readonly List<List<EntitySpec>> _tabCatalogs = new List<List<EntitySpec>>(4);
        private readonly List<Key> _tabHotkeys = new List<Key>(4);
        private readonly List<SimEntity> _selectedScratch = new List<SimEntity>(64);
        private readonly List<SelectionGroupEntry> _selectionGroupsScratch = new List<SelectionGroupEntry>(16);
        private readonly List<WorldBadgeSlot> _worldBadgePool = new List<WorldBadgeSlot>(24);

        private int _activeTabIndex;
        private bool _m2Expanded;
        private bool _showingSelectionGrid;
        private int _lastObservedSelectionRev = -1;
        private int _lastObservedEmptyClickRev = -1;
        private int _lastPressedTabIndex = -1;
        private float _lastPressedTabTime = -10f;
        private int _lastClickedCardEntityId = -1;
        private float _lastClickedCardTime = -10f;
        private int _lastAppliedTexRev = -1;
        private bool _pauseMenuOpen;

        // Active hover tooltip tracking
        private VisualElement _hoveredElement;
        private string _hoverTitle;
        private string _hoverBody;
        private bool _hoverFromBottomBar;

        // Hotkeys
        private Key _keyFocusHome = Key.Space;
        private Key _keyPause = Key.Escape;
        private Key _keyToggleFog = Key.F9;

        private static readonly UiThemeLabelsSpec DefaultLabels = new UiThemeLabelsSpec();
        private UiThemeLabelsSpec ActiveLabels => _activeTheme?.Labels ?? DefaultLabels;

        public UiThemeSpec ActiveTheme => _activeTheme;

        public void Bind(
            BattlefieldBootstrap boot,
            SimulationWorld world,
            IPlayerSeat seat,
            HumanInputSeat input,
            RtsCameraController cameraController,
            AssetProvider assets,
            DisposableScope scope)
        {
            Unbind();

            _boot = boot;
            _world = world;
            _seat = seat;
            _input = input;
            _camController = cameraController;
            _assets = assets;
            _scope = scope;

            _themeBinder = new UiThemeBinder(_assets);
            ResolveActiveTheme();

            var panelSettings = PanelSettingsFactory.CreateRuntimePanelSettings("CNC_HudPanelSettings", sortingOrder: 10f, _scope);
            _hudGo = new GameObject("CNC_UiToolkitHud");
            _hudGo.transform.SetParent(transform, false);
            _scope?.Track(_hudGo, UnityObjectReleaser.Release);

            _uiDoc = _hudGo.AddComponent<UIDocument>();
            _uiDoc.panelSettings = panelSettings;

            _healthBarRenderer = _hudGo.AddComponent<WorldHealthBarBatchRenderer>();
            _healthBarRenderer.Bind(_boot, _world, _seat, _input, _camController?.Camera, _activeTheme, _scope);

            if (_input != null)
            {
                _input.OnToolModeChanged += HandleToolModeChanged;
            }

            BuildVisualTree();
            RebuildCatalog();
            RefreshHotkeys();
            HandleToolModeChanged(_input != null ? _input.ActiveToolMode : StructureToolMode.None);

            CncInputReader.RegisterUiPointerPredicate("CncHud", IsScreenPointOverHud);
        }

        public void Unbind()
        {
            CncInputReader.UnregisterUiPointerPredicate("CncHud");
            if (_input != null)
            {
                _input.OnToolModeChanged -= HandleToolModeChanged;
            }
            if (_pauseMenuOpen)
            {
                _pauseMenuOpen = false;
                Time.timeScale = 1f;
            }
            UnityEngine.Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
            _healthBarRenderer?.Unbind();
            _healthBarRenderer = null;
            if (_hudGo != null)
            {
                UnityObjectReleaser.Release(_hudGo);
                _hudGo = null;
            }
            _uiDoc = null;
            _root = null;
            _radarView = null;
            _tabViews.Clear();
            _cardSlots.Clear();
            _m4LeftBtns.Clear();
            _m4RightBtns.Clear();
            _modalButtons.Clear();
            _worldBadgePool.Clear();
            _selectedScratch.Clear();
            _selectionGroupsScratch.Clear();

            _activeTabIndex = 0;
            _m2Expanded = false;
            _showingSelectionGrid = false;
            _lastObservedSelectionRev = -1;
            _lastObservedEmptyClickRev = -1;
            _lastAppliedTexRev = -1;
            _pauseMenuOpen = false;
            _hoveredElement = null;
            _hoverTitle = null;
            _hoverBody = null;

            _boot = null;
            _world = null;
            _seat = null;
            _input = null;
            _camController = null;
            _assets = null;
            _scope = null;
        }

        public void SetThemeOverride(string themeId)
        {
            _themeOverrideId = themeId;
            ResolveActiveTheme();
            _lastAppliedTexRev = -1;
            ApplyThemeStyles();
        }

        public void TogglePauseMenu()
        {
            _pauseMenuOpen = !_pauseMenuOpen;
            if (_pauseModalOverlay != null)
            {
                _pauseModalOverlay.style.display = _pauseMenuOpen ? DisplayStyle.Flex : DisplayStyle.None;
            }
            Time.timeScale = _pauseMenuOpen ? 0f : 1f;
        }

        public void RebuildCatalog()
        {
            if (_world?.Database == null || _seat == null) return;
            ResolveActiveTheme();
            RefreshHotkeys();

            _tabs.Clear();
            var configured = _world.Database.GlobalRules?.ProductionTabs;
            if (configured != null && configured.Count > 0)
            {
                int limit = Math.Min(4, configured.Count);
                for (int i = 0; i < limit; i++) _tabs.Add(configured[i]);
            }
            else
            {
                _tabs.Add(new ProductionTabSpec { Id = "Buildings", DisplayName = "建筑", HotkeyAction = "TabBuildings", IsStructureTab = true, EntityCategories = new List<string> { "Structure" }, ExcludedTags = new List<string> { "Defense" } });
                _tabs.Add(new ProductionTabSpec { Id = "Defenses", DisplayName = "防御", HotkeyAction = "TabDefenses", IsStructureTab = true, EntityCategories = new List<string> { "Structure" }, RequiredTags = new List<string> { "Defense" } });
                _tabs.Add(new ProductionTabSpec { Id = "Infantry", DisplayName = "步兵", HotkeyAction = "TabInfantry", IsStructureTab = false, EntityCategories = new List<string> { "Infantry" } });
                _tabs.Add(new ProductionTabSpec { Id = "Vehicles", DisplayName = "重工", HotkeyAction = "TabVehicles", IsStructureTab = false, EntityCategories = new List<string> { "Vehicle", "Naval", "Aircraft" } });
            }

            _tabCatalogs.Clear();
            for (int t = 0; t < _tabs.Count; t++)
            {
                var tab = _tabs[t];
                var list = new List<EntitySpec>();
                var all = _world.Database.Entities;
                for (int i = 0; i < all.Count; i++)
                {
                    var e = all[i];
                    if (!string.IsNullOrEmpty(e.FactionId) && !string.IsNullOrEmpty(_seat.FactionId) &&
                        !string.Equals(e.FactionId, _seat.FactionId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (SimulationWorld.IsConstructionYard(e) || SimulationWorld.HasEntityTag(e, "TransformOnly")) continue;
                    if (MatchesTab(e, tab)) list.Add(e);
                }
                list.Sort((a, b) => a.Cost.CompareTo(b.Cost));
                _tabCatalogs.Add(list);
            }

            _activeTabIndex = Mathf.Clamp(_activeTabIndex, 0, Math.Max(0, _tabs.Count - 1));
            _lastAppliedTexRev = -1;
            ApplyThemeStyles();
        }

        private void ResolveActiveTheme()
        {
            var db = _world?.Database;
            if (db == null)
            {
                _activeTheme = new UiThemeSpec();
                _themeBinder?.SetTheme(_activeTheme);
                return;
            }

            UiThemeSpec found = null;
            if (!string.IsNullOrEmpty(_themeOverrideId)) db.UiThemes.TryGetById(_themeOverrideId, out found);
            if (found == null && _seat != null && db.Factions.TryGetById(_seat.FactionId, out var fac) && !string.IsNullOrEmpty(fac.UiThemeId))
            {
                db.UiThemes.TryGetById(fac.UiThemeId, out found);
            }
            if (found == null && db.UiThemes.Count > 0) found = db.UiThemes[0];
            _activeTheme = found ?? new UiThemeSpec();
            _themeBinder?.SetTheme(_activeTheme);
        }

        private void RefreshHotkeys()
        {
            var kb = _world?.Database?.Keybindings;
            _keyFocusHome = ParseBinding(kb, "FocusHome", Key.Space);
            _keyPause = ParseBinding(kb, "PauseMenu", Key.Escape);
            _keyToggleFog = ParseBinding(kb, "ToggleFog", Key.F9);

            _tabHotkeys.Clear();
            Key[] defaultTabs = { Key.Q, Key.W, Key.E, Key.R };
            for (int i = 0; i < 4; i++)
            {
                string act = i < _tabs.Count ? _tabs[i].HotkeyAction : string.Empty;
                _tabHotkeys.Add(ParseBinding(kb, act, defaultTabs[i]));
            }
        }

        private static Key ParseBinding(KeybindingsSpec kb, string action, Key fallback)
        {
            if (kb != null && !string.IsNullOrEmpty(action) &&
                CncInputReader.TryParseKey(kb.GetBinding(action, string.Empty), out var k))
            {
                return k;
            }
            return fallback;
        }

        private bool IsScreenPointOverHud(Vector2 screenPos)
        {
            if (_root == null || _root.panel == null) return false;
            Vector2 panelPos = RuntimePanelUtils.ScreenToPanel(_root.panel, new Vector2(screenPos.x, Screen.height - screenPos.y));
            var picked = _root.panel.Pick(panelPos);
            return picked != null && picked != _root;
        }

        // =====================================================================
        // VISUAL TREE CONSTRUCTION (EXACT 1920x1080 2afb163 COORDINATE SKELETON)
        // =====================================================================
        private void BuildVisualTree()
        {
            _root = _uiDoc.rootVisualElement;
            if (_root == null) return;
            _root.Clear();
            _root.pickingMode = PickingMode.Ignore;
            _root.style.position = Position.Absolute;
            _root.style.left = 0;
            _root.style.right = 0;
            _root.style.top = 0;
            _root.style.bottom = 0;

            // 1. World status pills layer (behind all HUD)
            _worldBadgesLayer = new VisualElement { name = "WorldBadgesLayer", pickingMode = PickingMode.Ignore };
            _worldBadgesLayer.style.position = Position.Absolute;
            _worldBadgesLayer.style.left = 0;
            _worldBadgesLayer.style.right = 0;
            _worldBadgesLayer.style.top = 0;
            _worldBadgesLayer.style.bottom = 0;
            _root.Add(_worldBadgesLayer);

            // 2. Marquee selection box (zero borderRadius -> zero stencil artifacts)
            _marqueeBox = new VisualElement { name = "SelectionMarquee", pickingMode = PickingMode.Ignore };
            _marqueeBox.style.position = Position.Absolute;
            _marqueeBox.style.display = DisplayStyle.None;
            _marqueeBox.style.backgroundColor = new Color(0.28f, 0.78f, 1f, 0.14f);
            UiThemeBinder.SetBorder(_marqueeBox, 1.5f, new Color(0.45f, 0.90f, 1f, 0.92f));
            _root.Add(_marqueeBox);

            // 3. Z-Order: M2 added BEFORE M1 so M1's 16px bottom bleed lip & shadow cleanly overlap M2's top tuck!
            BuildM2Panel();
            BuildM1Panel();
            BuildM3Panel();
            BuildM4Panel();
            BuildStatusToastAndTooltip();
            BuildPauseModal();
        }

        private void BuildM1Panel()
        {
            // M1 Logic Container: right: 0, top: 0, width: 316, height: 392
            // PickingMode.Ignore on outer wrapper so transparent lower-left step (56x54 when no collapse btn) doesn't eat clicks.
            _m1Container = new VisualElement { name = "M1_RadarHeader", pickingMode = PickingMode.Ignore };
            _m1Container.style.position = Position.Absolute;
            _m1Container.style.right = 0;
            _m1Container.style.top = 0;
            _m1Container.style.width = M1UpperWidth;
            _m1Container.style.height = M1Height;
            _root.Add(_m1Container);

            // Visual Bleed Canvas: (-36, 0, 352, 408) -> exact 1:2 of 704x816 m1_panel_bg.png!
            _m1Plate = new VisualElement { name = "M1_Plate", pickingMode = PickingMode.Ignore };
            _m1Plate.style.position = Position.Absolute;
            _m1Plate.style.left = -M1BleedLeft;
            _m1Plate.style.top = 0;
            _m1Plate.style.width = M1UpperWidth + M1BleedLeft;
            _m1Plate.style.height = M1Height + M1BleedBottom;
            _m1Container.Add(_m1Plate);

            // Logic input blockers for M1 upper and lower tab band
            _m1UpperHit = new VisualElement { name = "M1_UpperHit", pickingMode = PickingMode.Position };
            _m1UpperHit.style.position = Position.Absolute;
            _m1UpperHit.style.left = 0;
            _m1UpperHit.style.top = 0;
            _m1UpperHit.style.width = M1UpperWidth;
            _m1UpperHit.style.height = M1UpperHeight;
            _m1Container.Add(_m1UpperHit);

            _m1LowerHit = new VisualElement { name = "M1_LowerHit", pickingMode = PickingMode.Position };
            _m1LowerHit.style.position = Position.Absolute;
            _m1LowerHit.style.left = LowerOffsetX;
            _m1LowerHit.style.top = M1UpperHeight;
            _m1LowerHit.style.width = SidebarWidth;
            _m1LowerHit.style.height = M1TabBandHeight;
            _m1Container.Add(_m1LowerHit);

            // Optional top tool buttons (ONLY displayed if theme sets showTopToolBar=true; otherwise Z/X/C are pure hotkeys!)
            string[] toolKeys = { "Sell", "Power", "Repair" };
            string[] toolGlyphs = { "$", "⚡", "修" };
            string[] toolTitles = { "变卖建筑 (Z)", "电力开关 (X)", "修理建筑 (C)" };
            string[] toolDescs =
            {
                "快捷键 [Z]：左键点击己方建筑回收并返还部分资金。",
                "快捷键 [X]：左键点击己方耗电建筑断电或恢复供电。",
                "快捷键 [C]：左键点击受损己方建筑持续消耗资金修理。"
            };
            StructureToolMode[] toolModes = { StructureToolMode.Sell, StructureToolMode.Power, StructureToolMode.Repair };

            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                var tb = CreateTexturedButton($"M1_Tool_{toolKeys[i]}", 36f + i * 56f, 6f, 52f, 28f,
                    toolGlyphs[i], toolTitles[i], toolDescs[i], fromBottomBar: false,
                    onClick: () => _input?.ToggleToolMode(toolModes[idx]), commandKey: $"Tool{toolKeys[i]}");
                _m1Container.Add(tb.Root);
                _m1ToolButtons[i] = tb;
            }

            // 2. Wide Left Vertical Power Tube (dynamically sized 298px when top bar hidden, 272px when top bar shown)
            _powerBack = new VisualElement { name = "PowerTubeBack", pickingMode = PickingMode.Ignore };
            _powerBack.style.position = Position.Absolute;
            _powerBack.style.left = 8f;
            _powerBack.style.top = 10f;
            _powerBack.style.width = 20f;
            _powerBack.style.height = 298f;
            _m1Container.Add(_powerBack);

            _powerMeter = new PowerMeterElement { name = "PowerMeter" };
            _powerMeter.style.position = Position.Absolute;
            _powerMeter.style.left = 8f;
            _powerMeter.style.top = 10f;
            _powerMeter.style.width = 20f;
            _powerMeter.style.height = 298f;
            RegisterDynamicHover(_powerMeter, () =>
            {
                var econ = _input?.CachedObservation?.Economy;
                int prod = econ?.PowerProduced ?? 0;
                int cons = econ?.PowerConsumed ?? 0;
                int surplus = prod - cons;
                int tight = _activeTheme?.PowerMeter?.TightThreshold ?? 25;
                var lbls = ActiveLabels;
                string st = cons > prod ? lbls.PowerLowText : (cons > 0 && surplus <= tight ? lbls.PowerTightText : lbls.PowerOkText);
                return (lbls.PowerTitle, $"发电: {prod} | 耗电: {cons}\n状态: {st}", false);
            });
            _m1Container.Add(_powerMeter);

            _powerFrameOverlay = new Image { name = "PowerFrameOverlay", pickingMode = PickingMode.Ignore };
            _powerFrameOverlay.style.position = Position.Absolute;
            _m1Container.Add(_powerFrameOverlay);

            _powerSliderCollar = new Image { name = "PowerSliderCollar", pickingMode = PickingMode.Ignore };
            _powerSliderCollar.style.position = Position.Absolute;
            _m1Container.Add(_powerSliderCollar);

            // 3. Big Square Live Radar (enlarged 298x298 when Z/X/C top bar is omitted; ZERO borderRadius!)
            _radarBgImage = new Image { name = "RadarBg", pickingMode = PickingMode.Ignore };
            _radarBgImage.style.position = Position.Absolute;
            _radarBgImage.style.left = 34f;
            _radarBgImage.style.top = 10f;
            _radarBgImage.style.width = 298f;
            _radarBgImage.style.height = 298f;
            _m1Container.Add(_radarBgImage);

            _radarView = new RadarMinimapView(_scope);
            _radarView.Root.style.position = Position.Absolute;
            _radarView.Root.style.left = 34f;
            _radarView.Root.style.top = 10f;
            _radarView.Root.style.width = 298f;
            _radarView.Root.style.height = 298f;
            _m1Container.Add(_radarView.Root);
            _radarView.Bind(_world, _seat, _input, _camController, _activeTheme);

            _radarFrameOverlay = new Image { name = "RadarFrameOverlay", pickingMode = PickingMode.Ignore };
            _radarFrameOverlay.style.position = Position.Absolute;
            _m1Container.Add(_radarFrameOverlay);

            // Compact Esc System Menu button (added after radarFrameOverlay so it stays cleanly clickable in corner!)
            _m1MenuBtn = CreateTexturedButton("M1_MenuBtn", 308f, 10f, 24f, 24f,
                "≡", "系统菜单 (Esc)", "打开暂停 / 重开 / 切换战争迷雾 / 退出游戏菜单。", fromBottomBar: false,
                onClick: TogglePauseMenu);
            _m1Container.Add(_m1MenuBtn.Root);

            // 4. Recessed Funds LCD Readout (x: LowerOffsetX+8 = 64, y: 315, 244x22)
            _fundsWell = new VisualElement { name = "FundsWell", pickingMode = PickingMode.Position };
            _fundsWell.style.position = Position.Absolute;
            _fundsWell.style.left = LowerOffsetX + 8f;
            _fundsWell.style.top = 315f;
            _fundsWell.style.width = 244f;
            _fundsWell.style.height = 22f;
            RegisterDynamicHover(_fundsWell, () =>
            {
                int f = _input?.CachedObservation?.Economy?.Funds ?? 0;
                return (ActiveLabels.FundsTitle, $"当前可用资金: ${f:N0}\n矿车自动采矿返航持续增加。", false);
            });
            _m1Container.Add(_fundsWell);

            _fundsLabel = new Label("5000") { name = "FundsLabel", pickingMode = PickingMode.Ignore };
            _fundsLabel.style.position = Position.Absolute;
            _fundsLabel.style.left = 0;
            _fundsLabel.style.right = 0;
            _fundsLabel.style.top = 0;
            _fundsLabel.style.bottom = 0;
            _fundsLabel.style.unityTextAlign = TextAnchor.MiddleCenter;
            _fundsWell.Add(_fundsLabel);

            // 5. Left-Overhang Collapse/Expand Latch (x: 8, y: 342, 48x46)
            _collapseBtn = CreateTexturedButton("M1_CollapseBtn", 8f, 342f, 48f, 46f,
                "▼", "展开 / 收起面板", "折叠或展开下方建造 / 编队网格面板，释放右侧战场视野。", fromBottomBar: false,
                onClick: () => { _m2Expanded = !_m2Expanded; });
            _m1Container.Add(_collapseBtn.Root);

            // 6. 4 Stepped Lower Production Tabs (x: 64 + i*62, y: 342, 58x46)
            _tabViews.Clear();
            for (int i = 0; i < 4; i++)
            {
                int idx = i;
                var tv = CreateTexturedButton($"M1_Tab_{i}", LowerOffsetX + 8f + i * 62f, 342f, 58f, 46f,
                    DefaultTabShortTags[i], DefaultTabNames[i], string.Empty, fromBottomBar: false,
                    onClick: () => SelectProductionTab(idx));

                var corner = new Label(DefaultTabShortTags[i]) { pickingMode = PickingMode.Ignore };
                corner.style.position = Position.Absolute;
                corner.style.right = 2f;
                corner.style.bottom = 2f;
                corner.style.paddingLeft = 2f;
                corner.style.paddingRight = 2f;
                corner.style.backgroundColor = new Color(0.03f, 0.04f, 0.06f, 0.76f);
                corner.style.unityTextAlign = TextAnchor.LowerRight;
                tv.Root.Add(corner);
                tv.CornerTag = corner;

                _m1Container.Add(tv.Root);
                _tabViews.Add(tv);
            }
        }

        private void BuildM2Panel()
        {
            // M2 Logic Container: right: 0, top: 392, width: 260, height: dynamic (0 / 76..348)
            _m2Container = new VisualElement { name = "M2_DynamicGrid", pickingMode = PickingMode.Position };
            _m2Container.style.position = Position.Absolute;
            _m2Container.style.right = 0;
            _m2Container.style.top = M1Height;
            _m2Container.style.width = SidebarWidth;
            _m2Container.style.height = 0;
            _m2Container.style.display = DisplayStyle.None;
            _root.Add(_m2Container);

            // Visual Bleed Canvas: (-36, -12, 296, H + 24), vertical 3-slice
            _m2Plate = new VisualElement { name = "M2_Plate", pickingMode = PickingMode.Ignore };
            _m2Plate.style.position = Position.Absolute;
            _m2Plate.style.left = -M2BleedLeft;
            _m2Plate.style.top = -M2BleedVert;
            _m2Plate.style.width = SidebarWidth + M2BleedLeft;
            _m2Plate.style.height = 100f;
            _m2Container.Add(_m2Plate);

            _cardSlots.Clear();
            for (int i = 0; i < MaxGridSlots; i++)
            {
                int slotIdx = i;
                int col = i % 3;
                int row = i / 3;
                var slot = CreateCardSlot(8f + col * (CardWidth + CardGapX), CardPadY + row * (CardHeight + CardGapY), slotIdx);
                _cardSlots.Add(slot);
                _m2Container.Add(slot.Root);
            }
        }

        private CardSlotView CreateCardSlot(float leftPx, float topPx, int slotIndex)
        {
            // ZERO borderRadius on cards (exact crisp 78x64 baked frame silhouette, zero stencil white-box!)
            var card = new VisualElement { name = $"M2_Card_{slotIndex}", pickingMode = PickingMode.Position };
            card.style.position = Position.Absolute;
            card.style.left = leftPx;
            card.style.top = topPx;
            card.style.width = CardWidth;
            card.style.height = CardHeight;

            var cameo = new Image { pickingMode = PickingMode.Ignore };
            cameo.style.position = Position.Absolute;
            cameo.style.left = 2f;
            cameo.style.top = 2f;
            cameo.style.width = CardWidth - 4f;
            cameo.style.height = CardHeight - 4f;
            card.Add(cameo);

            var fallbackName = new Label("") { pickingMode = PickingMode.Ignore };
            fallbackName.style.position = Position.Absolute;
            fallbackName.style.left = 2f;
            fallbackName.style.right = 2f;
            fallbackName.style.top = 4f;
            fallbackName.style.bottom = 14f;
            fallbackName.style.whiteSpace = WhiteSpace.Normal;
            fallbackName.style.unityTextAlign = TextAnchor.MiddleCenter;
            card.Add(fallbackName);

            var veil = new CardProgressVeilElement();
            card.Add(veil);

            var hpBack = new VisualElement { pickingMode = PickingMode.Ignore };
            hpBack.style.position = Position.Absolute;
            hpBack.style.left = 2f;
            hpBack.style.bottom = 2f;
            hpBack.style.width = CardWidth - 4f;
            hpBack.style.height = 4f;
            hpBack.style.display = DisplayStyle.None;
            card.Add(hpBack);

            var hpFill = new VisualElement { pickingMode = PickingMode.Ignore };
            hpFill.style.position = Position.Absolute;
            hpFill.style.left = 0;
            hpFill.style.top = 0;
            hpFill.style.bottom = 0;
            hpFill.style.width = 0;
            hpBack.Add(hpFill);

            var frameOverlay = new Image { pickingMode = PickingMode.Ignore };
            frameOverlay.style.position = Position.Absolute;
            frameOverlay.style.left = 0;
            frameOverlay.style.top = 0;
            frameOverlay.style.width = CardWidth;
            frameOverlay.style.height = CardHeight;
            card.Add(frameOverlay);

            var centerCount = new Label("") { pickingMode = PickingMode.Ignore };
            centerCount.style.position = Position.Absolute;
            centerCount.style.left = 0;
            centerCount.style.right = 0;
            centerCount.style.top = 0;
            centerCount.style.bottom = 8f;
            centerCount.style.unityTextAlign = TextAnchor.LowerCenter;
            card.Add(centerCount);

            var topBadge = new Label("") { pickingMode = PickingMode.Ignore };
            topBadge.style.position = Position.Absolute;
            topBadge.style.right = 3f;
            topBadge.style.top = 2f;
            topBadge.style.paddingLeft = 3f;
            topBadge.style.paddingRight = 3f;
            topBadge.style.unityTextAlign = TextAnchor.UpperRight;
            card.Add(topBadge);

            var bottomCost = new Label("") { pickingMode = PickingMode.Ignore };
            bottomCost.style.position = Position.Absolute;
            bottomCost.style.left = 3f;
            bottomCost.style.bottom = 2f;
            bottomCost.style.paddingLeft = 3f;
            bottomCost.style.paddingRight = 3f;
            bottomCost.style.unityTextAlign = TextAnchor.LowerLeft;
            card.Add(bottomCost);

            var slot = new CardSlotView
            {
                Root = card,
                Cameo = cameo,
                Veil = veil,
                FrameOverlay = frameOverlay,
                HpBack = hpBack,
                HpFill = hpFill,
                CenterCountLabel = centerCount,
                TopBadgeLabel = topBadge,
                BottomCostLabel = bottomCost,
                FallbackNameLabel = fallbackName
            };

            card.RegisterCallback<PointerDownEvent>(evt =>
            {
                HandleCardSlotPointerDown(slot, evt.button);
                evt.StopPropagation();
            });
            card.RegisterCallback<PointerEnterEvent>(_ =>
            {
                slot.Hovered = true;
                if (!string.IsNullOrEmpty(slot.HoverTitle))
                {
                    SetHoveredTooltip(card, slot.HoverTitle, slot.HoverBody, fromBottomBar: false);
                }
            });
            card.RegisterCallback<PointerLeaveEvent>(_ =>
            {
                slot.Hovered = false;
                ClearHoveredTooltipIfOwner(card);
            });
            return slot;
        }

        private void BuildM3Panel()
        {
            // M3 Logic Container: right: 0, bottom: 0, width: 260, height: 236 (ONLY shown when 1+ entity selected!)
            _m3Container = new VisualElement { name = "M3_SelectionDetail", pickingMode = PickingMode.Position };
            _m3Container.style.position = Position.Absolute;
            _m3Container.style.right = 0;
            _m3Container.style.bottom = 0;
            _m3Container.style.width = SidebarWidth;
            _m3Container.style.height = M3Height;
            _m3Container.style.display = DisplayStyle.None;
            _root.Add(_m3Container);

            // Visual Bleed Canvas: (-36, -16, 296, 252) -> exact 1:2 of 592x504 m3_panel_bg.png!
            _m3Plate = new VisualElement { name = "M3_Plate", pickingMode = PickingMode.Ignore };
            _m3Plate.style.position = Position.Absolute;
            _m3Plate.style.left = -M3BleedLeft;
            _m3Plate.style.top = -M3BleedTop;
            _m3Plate.style.width = SidebarWidth + M3BleedLeft;
            _m3Plate.style.height = M3Height + M3BleedTop;
            _m3Container.Add(_m3Plate);

            // 1. Top Merged Title + Full-Bar HP Gauge (x: 8, y: 6, 244x22)
            _m3TitleBack = new VisualElement { name = "M3_TitleBack", pickingMode = PickingMode.Ignore };
            _m3TitleBack.style.position = Position.Absolute;
            _m3TitleBack.style.left = 8f;
            _m3TitleBack.style.top = 6f;
            _m3TitleBack.style.width = 244f;
            _m3TitleBack.style.height = 22f;
            _m3Container.Add(_m3TitleBack);

            _m3HpFill = new Image { name = "M3_HpFill", pickingMode = PickingMode.Ignore };
            _m3HpFill.style.position = Position.Absolute;
            _m3HpFill.style.left = 2f;
            _m3HpFill.style.top = 2f;
            _m3HpFill.style.width = 240f;
            _m3HpFill.style.height = 18f;
            _m3TitleBack.Add(_m3HpFill);

            _m3TitleFrameOverlay = new Image { name = "M3_TitleFrameOverlay", pickingMode = PickingMode.Ignore };
            _m3TitleFrameOverlay.style.position = Position.Absolute;
            _m3Container.Add(_m3TitleFrameOverlay);

            _m3TitleLabel = new Label("") { name = "M3_TitleLabel", pickingMode = PickingMode.Ignore };
            _m3TitleLabel.style.position = Position.Absolute;
            _m3TitleLabel.style.left = 8f;
            _m3TitleLabel.style.top = 5f;
            _m3TitleLabel.style.width = 244f;
            _m3TitleLabel.style.height = 22f;
            _m3TitleLabel.style.marginTop = 0f;
            _m3TitleLabel.style.marginBottom = 0f;
            _m3TitleLabel.style.paddingTop = 0f;
            _m3TitleLabel.style.paddingBottom = 2f;
            _m3TitleLabel.style.unityTextAlign = TextAnchor.MiddleCenter;
            _m3Container.Add(_m3TitleLabel);

            // 2. Upper-Left Count Slot (x: 8, y: 34, 78x60)
            _m3CountSlot = new VisualElement { name = "M3_CountSlot", pickingMode = PickingMode.Ignore };
            _m3CountSlot.style.position = Position.Absolute;
            _m3CountSlot.style.left = 8f;
            _m3CountSlot.style.top = 34f;
            _m3CountSlot.style.width = 78f;
            _m3CountSlot.style.height = 60f;
            _m3Container.Add(_m3CountSlot);

            _m3CountLabel = new Label("") { name = "M3_CountLabel", pickingMode = PickingMode.Ignore };
            _m3CountLabel.style.position = Position.Absolute;
            _m3CountLabel.style.left = 0;
            _m3CountLabel.style.right = 6f;
            _m3CountLabel.style.top = 0;
            _m3CountLabel.style.bottom = 4f;
            _m3CountLabel.style.unityTextAlign = TextAnchor.LowerRight;
            _m3CountSlot.Add(_m3CountLabel);

            // 3. Lower-Left Big Active Ability Slot (x: 8, y: 98, 78x76)
            _m3AbilityBtn = CreateTexturedButton("M3_AbilitySlot", 8f, 98f, 78f, 76f,
                string.Empty, "主动技能 (F)", "当前对象无额外主动技能。", fromBottomBar: false,
                onClick: () => _input?.TriggerActiveAbility());
            var abilKey = new Label("F") { pickingMode = PickingMode.Ignore };
            abilKey.style.position = Position.Absolute;
            abilKey.style.left = 3f;
            abilKey.style.top = 3f;
            abilKey.style.paddingLeft = 3f;
            abilKey.style.paddingRight = 3f;
            abilKey.style.backgroundColor = new Color(0.03f, 0.04f, 0.06f, 0.76f);
            _m3AbilityBtn.Root.Add(abilKey);
            _m3AbilityBtn.CornerTag = abilKey;
            _m3Container.Add(_m3AbilityBtn.Root);

            // 4. Right Big Portrait / Faction Emblem Frame (x: 91, y: 34, 161x140)
            _m3PortraitBack = new VisualElement { name = "M3_PortraitBack", pickingMode = PickingMode.Ignore };
            _m3PortraitBack.style.position = Position.Absolute;
            _m3PortraitBack.style.left = 91f;
            _m3PortraitBack.style.top = 34f;
            _m3PortraitBack.style.width = 161f;
            _m3PortraitBack.style.height = 140f;
            _m3Container.Add(_m3PortraitBack);

            _m3PortraitImg = new Image { name = "M3_PortraitImg", pickingMode = PickingMode.Ignore };
            _m3PortraitImg.style.position = Position.Absolute;
            _m3PortraitImg.style.left = 2f;
            _m3PortraitImg.style.top = 2f;
            _m3PortraitImg.style.width = 157f;
            _m3PortraitImg.style.height = 136f;
            _m3PortraitBack.Add(_m3PortraitImg);

            _m3PortraitFrameOverlay = new Image { name = "M3_PortraitFrameOverlay", pickingMode = PickingMode.Ignore };
            _m3PortraitFrameOverlay.style.position = Position.Absolute;
            _m3Container.Add(_m3PortraitFrameOverlay);

            // 5. Bottom 3 Extension Slots (x: 8 + i*83, y: 180, 78x50)
            for (int i = 0; i < 3; i++)
            {
                var ext = new VisualElement { name = $"M3_ExtSlot_{i}", pickingMode = PickingMode.Ignore };
                ext.style.position = Position.Absolute;
                ext.style.left = 8f + i * (CardWidth + CardGapX);
                ext.style.top = 180f;
                ext.style.width = CardWidth;
                ext.style.height = 50f;
                _m3Container.Add(ext);
                _m3ExtSlots[i] = ext;
            }
        }

        private void BuildM4Panel()
        {
            // M4 Logic Container: left: 0, bottom: 0, width: 484, height: 42
            _m4Container = new VisualElement { name = "M4_BottomCommandBar", pickingMode = PickingMode.Position };
            _m4Container.style.position = Position.Absolute;
            _m4Container.style.left = 0;
            _m4Container.style.bottom = 0;
            _m4Container.style.width = M4Width;
            _m4Container.style.height = M4Height;
            _root.Add(_m4Container);

            // Visual Bleed Canvas: (0, -16, 516, 58) -> exact 1:2 of 1032x116 m4_panel_bg.png!
            _m4Plate = new VisualElement { name = "M4_Plate", pickingMode = PickingMode.Ignore };
            _m4Plate.style.position = Position.Absolute;
            _m4Plate.style.left = 0;
            _m4Plate.style.top = -M4BleedTop;
            _m4Plate.style.width = M4Width + M4BleedRight;
            _m4Plate.style.height = M4Height + M4BleedTop;
            _m4Container.Add(_m4Plate);

            // Left 5 tactical commands (x: 8 + i*50, y: 5, 46x32)
            _m4LeftBtns.Clear();
            for (int i = 0; i < M4LeftCommands.Length; i++)
            {
                var item = M4LeftCommands[i];
                var btn = CreateTexturedButton($"M4_Cmd_{item.Key}", 8f + i * 50f, 5f, 46f, 32f,
                    item.Label, item.Title, item.Desc, fromBottomBar: true,
                    onClick: () =>
                    {
                        if (item.Key == "AttackMove") _input?.ArmAttackMove();
                        else if (item.Key == "Stop") _input?.IssueStop();
                        else if (item.Key == "Deploy") _input?.TriggerActiveAbility();
                    }, commandKey: item.Key);
                _m4Container.Add(btn.Root);
                _m4LeftBtns.Add(btn);
            }

            // Vertical divider (x: 262, y: 7, 2x28)
            _m4Divider = new VisualElement { name = "M4_Divider", pickingMode = PickingMode.Ignore };
            _m4Divider.style.position = Position.Absolute;
            _m4Divider.style.left = 262f;
            _m4Divider.style.top = 7f;
            _m4Divider.style.width = 2f;
            _m4Divider.style.height = M4Height - 14f;
            _m4Container.Add(_m4Divider);

            // Right 4 stances (x: 272 + i*52, y: 5, 48x32)
            _m4RightBtns.Clear();
            for (int i = 0; i < M4RightStances.Length; i++)
            {
                var st = M4RightStances[i];
                var btn = CreateTexturedButton($"M4_Stance_{st.Key}", 272f + i * 52f, 5f, 48f, 32f,
                    st.Label, st.Title, st.Desc, fromBottomBar: true,
                    onClick: () => _input?.SetReflexStanceForSelected(st.StanceTag), commandKey: st.Key);
                _m4Container.Add(btn.Root);
                _m4RightBtns.Add(btn);
            }
        }

        private void BuildStatusToastAndTooltip()
        {
            // Compact status toast directly above M4 (left: 10, bottom: 54)
            _statusToastLabel = new Label("") { name = "StatusToast", pickingMode = PickingMode.Ignore };
            _statusToastLabel.style.position = Position.Absolute;
            _statusToastLabel.style.left = 10f;
            _statusToastLabel.style.bottom = 54f;
            _statusToastLabel.style.paddingLeft = 10f;
            _statusToastLabel.style.paddingRight = 10f;
            _statusToastLabel.style.paddingTop = 4f;
            _statusToastLabel.style.paddingBottom = 4f;
            _statusToastLabel.style.backgroundColor = new Color(0.05f, 0.06f, 0.09f, 0.80f);
            _statusToastLabel.style.display = DisplayStyle.None;
            _root.Add(_statusToastLabel);

            // M5 Floating Tooltip (310x110)
            _tooltipPanel = new VisualElement { name = "M5_Tooltip", pickingMode = PickingMode.Ignore };
            _tooltipPanel.style.position = Position.Absolute;
            _tooltipPanel.style.width = 310f;
            _tooltipPanel.style.minHeight = 96f;
            _tooltipPanel.style.paddingLeft = 10f;
            _tooltipPanel.style.paddingRight = 10f;
            _tooltipPanel.style.paddingTop = 8f;
            _tooltipPanel.style.paddingBottom = 8f;
            _tooltipPanel.style.display = DisplayStyle.None;
            _root.Add(_tooltipPanel);

            _tooltipAccentTop = new VisualElement { pickingMode = PickingMode.Ignore };
            _tooltipAccentTop.style.position = Position.Absolute;
            _tooltipAccentTop.style.left = 0;
            _tooltipAccentTop.style.right = 0;
            _tooltipAccentTop.style.top = 0;
            _tooltipAccentTop.style.height = 2f;
            _tooltipPanel.Add(_tooltipAccentTop);

            _tooltipTitle = new Label("") { name = "TooltipTitle", pickingMode = PickingMode.Ignore };
            _tooltipTitle.style.marginBottom = 4f;
            _tooltipPanel.Add(_tooltipTitle);

            _tooltipBody = new Label("") { name = "TooltipBody", pickingMode = PickingMode.Ignore };
            _tooltipBody.style.whiteSpace = WhiteSpace.Normal;
            _tooltipPanel.Add(_tooltipBody);
        }

        private void BuildPauseModal()
        {
            _pauseModalOverlay = new VisualElement { name = "PauseModalOverlay", pickingMode = PickingMode.Position };
            _pauseModalOverlay.style.position = Position.Absolute;
            _pauseModalOverlay.style.left = 0;
            _pauseModalOverlay.style.right = 0;
            _pauseModalOverlay.style.top = 0;
            _pauseModalOverlay.style.bottom = 0;
            _pauseModalOverlay.style.backgroundColor = new Color(0f, 0f, 0f, 0.58f);
            _pauseModalOverlay.style.alignItems = Align.Center;
            _pauseModalOverlay.style.justifyContent = Justify.Center;
            _pauseModalOverlay.style.display = DisplayStyle.None;
            _root.Add(_pauseModalOverlay);

            _pauseModalBox = new VisualElement { name = "PauseModalBox", pickingMode = PickingMode.Position };
            _pauseModalBox.style.width = 300f;
            _pauseModalBox.style.height = 270f;
            _pauseModalOverlay.Add(_pauseModalBox);

            _pauseModalTitle = new Label("SYSTEM MENU") { pickingMode = PickingMode.Ignore };
            _pauseModalTitle.style.position = Position.Absolute;
            _pauseModalTitle.style.left = 0;
            _pauseModalTitle.style.right = 0;
            _pauseModalTitle.style.top = 14f;
            _pauseModalTitle.style.height = 28f;
            _pauseModalTitle.style.unityTextAlign = TextAnchor.MiddleCenter;
            _pauseModalBox.Add(_pauseModalTitle);

            _modalButtons.Clear();
            AddModalButton("继续游戏 (Esc)", 54f, TogglePauseMenu);
            AddModalButton("重新开始当前地图", 104f, () =>
            {
                TogglePauseMenu();
                if (_boot != null) _ = _boot.RestartCurrentMatchAsync();
            });
            AddModalButton("切换战争迷雾 (F9)", 154f, () =>
            {
                if (_boot != null) _boot.EnforceLocalFogOfWar = !_boot.EnforceLocalFogOfWar;
            });
            AddModalButton("退出游戏", 204f, () =>
            {
                Time.timeScale = 1f;
                Application.Quit();
            });
        }

        private void AddModalButton(string label, float topPx, Action onClick)
        {
            var btn = CreateTexturedButton($"ModalBtn_{_modalButtons.Count}", 24f, topPx, 252f, 40f,
                label, null, null, fromBottomBar: false, onClick: onClick);
            _pauseModalBox.Add(btn.Root);
            _modalButtons.Add(btn);
        }

        private TexturedButtonView CreateTexturedButton(
            string name,
            float leftPx,
            float topPx,
            float widthPx,
            float heightPx,
            string fallbackText,
            string hoverTitle,
            string hoverBody,
            bool fromBottomBar,
            Action onClick,
            string commandKey = null)
        {
            var root = new VisualElement { name = name, pickingMode = PickingMode.Position };
            root.style.position = Position.Absolute;
            root.style.left = leftPx;
            root.style.top = topPx;
            root.style.width = widthPx;
            root.style.height = heightPx;

            var icon = new Image { pickingMode = PickingMode.Ignore };
            icon.style.position = Position.Absolute;
            icon.style.left = 4f;
            icon.style.right = 4f;
            icon.style.top = 3f;
            icon.style.bottom = 3f;
            icon.style.display = DisplayStyle.None;
            root.Add(icon);

            var lbl = new Label(fallbackText ?? string.Empty) { pickingMode = PickingMode.Ignore };
            lbl.style.position = Position.Absolute;
            lbl.style.left = 0;
            lbl.style.right = 0;
            lbl.style.top = 0;
            lbl.style.bottom = 0;
            lbl.style.unityTextAlign = TextAnchor.MiddleCenter;
            root.Add(lbl);

            var view = new TexturedButtonView
            {
                Root = root,
                Icon = icon,
                FallbackLabel = lbl,
                CommandKey = commandKey,
                DefaultLabel = fallbackText ?? string.Empty,
                DefaultHoverTitle = hoverTitle,
                DefaultHoverBody = hoverBody,
                HoverTitle = hoverTitle,
                HoverBody = hoverBody,
                FromBottomBar = fromBottomBar
            };

            root.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button == 0)
                {
                    onClick?.Invoke();
                    evt.StopPropagation();
                }
            });
            root.RegisterCallback<PointerEnterEvent>(_ =>
            {
                view.Hovered = true;
                if (!string.IsNullOrEmpty(view.HoverTitle))
                {
                    SetHoveredTooltip(root, view.HoverTitle, view.HoverBody, view.FromBottomBar);
                }
            });
            root.RegisterCallback<PointerLeaveEvent>(_ =>
            {
                view.Hovered = false;
                ClearHoveredTooltipIfOwner(root);
            });

            return view;
        }

        private void RegisterStaticHover(VisualElement el, string title, string body, bool fromBottomBar)
        {
            el.RegisterCallback<PointerEnterEvent>(_ => SetHoveredTooltip(el, title, body, fromBottomBar));
            el.RegisterCallback<PointerLeaveEvent>(_ => ClearHoveredTooltipIfOwner(el));
        }

        private void RegisterDynamicHover(VisualElement el, Func<(string Title, string Body, bool FromBottomBar)> provider)
        {
            el.RegisterCallback<PointerEnterEvent>(_ =>
            {
                var info = provider();
                SetHoveredTooltip(el, info.Title, info.Body, info.FromBottomBar);
            });
            el.RegisterCallback<PointerLeaveEvent>(_ => ClearHoveredTooltipIfOwner(el));
        }

        private void SetHoveredTooltip(VisualElement owner, string title, string body, bool fromBottomBar)
        {
            _hoveredElement = owner;
            _hoverTitle = title;
            _hoverBody = body;
            _hoverFromBottomBar = fromBottomBar;
        }

        private void ClearHoveredTooltipIfOwner(VisualElement owner)
        {
            if (ReferenceEquals(_hoveredElement, owner))
            {
                _hoveredElement = null;
                _hoverTitle = null;
                _hoverBody = null;
            }
        }

        // =====================================================================
        // THEME APPLICATION (100% EXTERNAL *.uitheme.json PLATES + FRAMES)
        // =====================================================================
        private void ApplyThemeStyles()
        {
            if (_root == null || _themeBinder == null || _activeTheme == null) return;
            var cols = _activeTheme.Colors ?? new UiThemeColorsSpec();
            var typo = _activeTheme.Typography ?? new UiThemeTypographySpec();
            var lay = _activeTheme.Layout ?? new UiThemeLayoutSpec();
            var texs = _activeTheme.Textures ?? new UiThemeTexturesSpec();
            var pm = _activeTheme.PowerMeter ?? new UiThemePowerMeterSpec();

            float plateAlpha = Mathf.Clamp01(cols.PanelTextureOpacity);
            Color panelBg = _themeBinder.ParseColor(cols.PanelBgHex, new Color(0.08f, 0.10f, 0.13f), cols.PanelBgAlpha);
            Color instrBg = _themeBinder.ParseColor(cols.InstrumentBgHex, new Color(0.04f, 0.05f, 0.07f), cols.InstrumentBgAlpha);
            Color borderCol = _themeBinder.ParseColor(cols.BorderHex, new Color(0.38f, 0.48f, 0.60f), 0.92f);
            Color accentCol = _themeBinder.ParseColor(cols.AccentHex, new Color(0.85f, 0.20f, 0.16f), 1f);
            Color textCol = _themeBinder.ParseColor(cols.TextHex, Color.white);
            Color fundsCol = _themeBinder.ParseColor(cols.FundsTextHex, new Color(1f, 0.90f, 0.45f));
            Color hotkeyCol = _themeBinder.ParseColor(cols.HotkeyTextHex, new Color(1f, 0.89f, 0.48f));
            int slicePx = Mathf.Clamp(lay.SliceBorderPx, 2, 48);

            // Apply modern 1080p HiDPI UI scale (default 0.86 -> crisp 2.3x oversampled bevels & 30%+ open right-flank view!)
            float uiScale = Mathf.Clamp(lay.UiScale > 0.1f ? lay.UiScale : 0.86f, 0.70f, 1.25f);
            if (_uiDoc != null && _uiDoc.panelSettings != null)
            {
                _uiDoc.panelSettings.referenceResolution = new Vector2Int(
                    Mathf.RoundToInt(1920f / uiScale),
                    Mathf.RoundToInt(1080f / uiScale));
            }

            // M1 Stepped Skeleton: strictly lock width at 316px (zero horizontal plate distortion, 0.0px step alignment with 260px M2/M3!).
            // When ShowTopToolBar is false, shift M1 content up by 30px (total height 362px, matching 704x756 m1_panel_bg_compact.png).
            bool showTopTools = lay.ShowTopToolBar;
            float topShift = showTopTools ? 0f : 30f;
            _activeM1Width = M1UpperWidth;
            float activeUpperH = M1UpperHeight - topShift;
            _activeM1Height = M1Height - topShift;
            _activeRadarSize = 272f;
            _activeRadarTop = 40f - topShift;
            float radarLeft = 36f;
            float lowerOffX = LowerOffsetX;

            _m1Container.style.width = _activeM1Width;
            _m1Container.style.height = _activeM1Height;
            _m1UpperHit.style.width = _activeM1Width;
            _m1UpperHit.style.height = activeUpperH;
            _m1LowerHit.style.left = lowerOffX;
            _m1LowerHit.style.top = activeUpperH;
            _m2Container.style.top = _activeM1Height;

            // M1 Plate
            ApplyModulePlate(_m1Plate, texs.M1PanelBgUri, texs.WindowFrameUri, _activeM1Width, _activeM1Height,
                -M1BleedLeft, 0f, _activeM1Width + M1BleedLeft, _activeM1Height + M1BleedBottom, panelBg, borderCol, accentCol, slicePx, plateAlpha);

            // Optional top tool buttons (hidden when ShowTopToolBar == false — zero Z/X/C clutter!)
            for (int i = 0; i < 3; i++)
            {
                _m1ToolButtons[i].Root.style.display = showTopTools ? DisplayStyle.Flex : DisplayStyle.None;
            }

            // Esc Menu button: only visible if a custom theme explicitly enables ShowTopToolBar (otherwise Esc opens settings!)
            _m1MenuBtn.Root.style.display = showTopTools ? DisplayStyle.Flex : DisplayStyle.None;
            if (showTopTools)
            {
                _m1MenuBtn.Root.style.left = 270f;
                _m1MenuBtn.Root.style.top = 6f;
                _m1MenuBtn.Root.style.width = 38f;
                _m1MenuBtn.Root.style.height = 28f;
            }

            // M1 Power Tube backdrop + overlay frame + metal collar (flush with radar top & bottom!)
            var pwrFrameTex = _themeBinder.TryGetCachedTexture(texs.PowerBarFrameUri);
            int pwrBleed = Mathf.Clamp(lay.PowerFrameBleedPx, 0, 16);
            _powerBack.style.backgroundColor = instrBg;
            _powerBack.style.left = pwrFrameTex != null ? 9.5f : 8f;
            _powerBack.style.top = pwrFrameTex != null ? (_activeRadarTop + 2f) : _activeRadarTop;
            _powerBack.style.width = pwrFrameTex != null ? 17f : 20f;
            _powerBack.style.height = pwrFrameTex != null ? (_activeRadarSize - 4f) : _activeRadarSize;
            UiThemeBinder.SetBorder(_powerBack, pwrFrameTex != null ? 0f : 1f, borderCol);

            _powerMeter.style.top = _activeRadarTop;
            _powerMeter.style.height = _activeRadarSize;

            _powerFrameOverlay.style.left = 8f - pwrBleed;
            _powerFrameOverlay.style.top = _activeRadarTop - pwrBleed;
            _powerFrameOverlay.style.width = 20f + pwrBleed * 2f;
            _powerFrameOverlay.style.height = _activeRadarSize + pwrBleed * 2f;
            UiThemeBinder.ApplyImage(_powerFrameOverlay, pwrFrameTex, ScaleMode.StretchToFill, Color.white);

            var sliderTex = _themeBinder.TryGetCachedTexture(texs.PowerSliderUri);
            float sliderW = Mathf.Clamp(pm.SliderWidthPx, 10, 40);
            float sliderH = Mathf.Clamp(pm.SliderHeightPx, 4, 24);
            _powerSliderCollar.style.width = sliderW;
            _powerSliderCollar.style.height = sliderH;
            _powerSliderCollar.style.left = 8f + (20f - sliderW) * 0.5f;
            UiThemeBinder.ApplyImage(_powerSliderCollar, sliderTex, ScaleMode.StretchToFill, Color.white);

            // M1 Radar backdrop + overlay frame (enlarged 298x298 when top bar removed!)
            _radarBgImage.style.left = radarLeft;
            _radarBgImage.style.top = _activeRadarTop;
            _radarBgImage.style.width = _activeRadarSize;
            _radarBgImage.style.height = _activeRadarSize;
            _radarView.Root.style.left = radarLeft;
            _radarView.Root.style.top = _activeRadarTop;
            _radarView.Root.style.width = _activeRadarSize;
            _radarView.Root.style.height = _activeRadarSize;

            var radarBgTex = _themeBinder.TryGetCachedTexture(texs.RadarBgUri);
            UiThemeBinder.ApplyImage(_radarBgImage, radarBgTex, ScaleMode.StretchToFill, Color.white);
            if (radarBgTex == null) _radarView.Root.style.backgroundColor = instrBg;
            else _radarView.Root.style.backgroundColor = Color.clear;

            var radarFrameTex = _themeBinder.TryGetCachedTexture(texs.RadarFrameUri);
            int rBleed = Mathf.Clamp(lay.RadarFrameBleedPx, 0, 24);
            _radarFrameOverlay.style.left = radarLeft - rBleed;
            _radarFrameOverlay.style.top = _activeRadarTop - rBleed;
            _radarFrameOverlay.style.width = _activeRadarSize + rBleed * 2f;
            _radarFrameOverlay.style.height = _activeRadarSize + rBleed * 2f;
            UiThemeBinder.ApplyImage(_radarFrameOverlay, radarFrameTex, ScaleMode.StretchToFill, Color.white);
            UiThemeBinder.SetBorder(_radarView.Root, radarFrameTex != null ? 0f : 1f, borderCol);

            // M1 Funds well (strictly aligned with lower 260px M2/M3 column!)
            _fundsWell.style.left = lowerOffX + 8f;
            _fundsWell.style.top = 315f - topShift;
            var fundsBgTex = _themeBinder.TryGetCachedTexture(texs.FundsBgUri);
            if (fundsBgTex != null)
            {
                UiThemeBinder.ApplyRawPlate(_fundsWell, fundsBgTex, 1f);
            }
            else
            {
                _fundsWell.style.backgroundImage = StyleKeyword.None;
                _fundsWell.style.backgroundColor = instrBg;
                UiThemeBinder.SetBorder(_fundsWell, 1f, borderCol);
            }
            _fundsLabel.style.left = Mathf.Clamp(lay.FundsTextLeftPadPx, 0, 64);
            _themeBinder.ApplyFont(_fundsLabel, numeric: true, Mathf.Clamp(typo.FundsFontSize, 11, 20), typo.FundsBold, fundsCol);

            // M1 Collapse button (snug left of Q tab)
            _collapseBtn.Root.style.left = Math.Max(8f, lowerOffX - 48f);
            _collapseBtn.Root.style.top = 342f - topShift;
            _collapseBtn.Root.style.display = lay.ShowCollapseButton ? DisplayStyle.Flex : DisplayStyle.None;

            // M1 4 Production Tabs (strictly aligned above M2 3-column grid!)
            for (int i = 0; i < _tabViews.Count; i++)
            {
                _tabViews[i].Root.style.left = lowerOffX + 8f + i * 62f;
                _tabViews[i].Root.style.top = 342f - topShift;
                if (_tabViews[i].CornerTag != null)
                {
                    string keyStr = i < _tabHotkeys.Count && _tabHotkeys[i] != Key.None ? _tabHotkeys[i].ToString() : DefaultTabShortTags[i];
                    _tabViews[i].CornerTag.text = keyStr;
                    _themeBinder.ApplyFont(_tabViews[i].CornerTag, numeric: false, Mathf.Clamp(typo.HotkeyFontSize, 9, 13), typo.HotkeyBold, hotkeyCol);
                }
            }

            // M3 Plate & inner frames
            ApplyModulePlate(_m3Plate, texs.M3PanelBgUri, texs.WindowFrameUri, SidebarWidth, M3Height, -M3BleedLeft, -M3BleedTop, SidebarWidth + M3BleedLeft, M3Height + M3BleedTop, panelBg, borderCol, accentCol, slicePx, plateAlpha);

            int instBleed = Mathf.Clamp(lay.InstrumentFrameBleedPx, 0, 16);
            var titleFrameTex = _themeBinder.TryGetCachedTexture(texs.TitleBarFrameUri);
            _m3TitleBack.style.backgroundColor = instrBg;
            UiThemeBinder.SetBorder(_m3TitleBack, titleFrameTex != null ? 0f : 1f, borderCol);
            _m3TitleFrameOverlay.style.left = 8f - instBleed;
            _m3TitleFrameOverlay.style.top = 6f - instBleed;
            _m3TitleFrameOverlay.style.width = 244f + instBleed * 2f;
            _m3TitleFrameOverlay.style.height = 22f + instBleed * 2f;
            UiThemeBinder.ApplyImage(_m3TitleFrameOverlay, titleFrameTex, ScaleMode.StretchToFill, Color.white);
            _themeBinder.ApplyFont(_m3TitleLabel, numeric: false, Mathf.Clamp(typo.HeaderFontSize, 11, 16), typo.HeaderBold, textCol);

            var emptySlotTex = _themeBinder.TryGetCachedTexture(texs.EmptySlotUri);
            ApplyWell(_m3CountSlot, emptySlotTex, instrBg, borderCol);
            _themeBinder.ApplyFont(_m3CountLabel, numeric: true, Mathf.Clamp(typo.CountFontSize, 14, 24), true, Color.white);

            if (_m3AbilityBtn.CornerTag != null)
            {
                _themeBinder.ApplyFont(_m3AbilityBtn.CornerTag, numeric: false, Mathf.Clamp(typo.HotkeyFontSize, 9, 13), typo.HotkeyBold, hotkeyCol);
            }

            var portraitFrameTex = _themeBinder.TryGetCachedTexture(texs.PortraitFrameUri);
            _m3PortraitBack.style.backgroundColor = portraitFrameTex != null ? Color.clear : instrBg;
            UiThemeBinder.SetBorder(_m3PortraitBack, portraitFrameTex != null ? 0f : 1f, borderCol);
            _m3PortraitFrameOverlay.style.left = 91f - instBleed;
            _m3PortraitFrameOverlay.style.top = 34f - instBleed;
            _m3PortraitFrameOverlay.style.width = 161f + instBleed * 2f;
            _m3PortraitFrameOverlay.style.height = 140f + instBleed * 2f;
            UiThemeBinder.ApplyImage(_m3PortraitFrameOverlay, portraitFrameTex, ScaleMode.StretchToFill, Color.white);

            Color disBg = _themeBinder.ParseColor(cols.CardDisabledBgHex, new Color(0.08f, 0.09f, 0.11f), cols.CardDisabledBgAlpha);
            for (int i = 0; i < _m3ExtSlots.Length; i++)
            {
                ApplyWell(_m3ExtSlots[i], emptySlotTex, disBg, borderCol * 0.75f);
            }

            // M4 Bottom-Left Bar Plate & Divider
            ApplyModulePlate(_m4Plate, texs.M4PanelBgUri, texs.WindowFrameUri, M4Width, M4Height, 0f, -M4BleedTop, M4Width + M4BleedRight, M4Height + M4BleedTop, panelBg, borderCol, accentCol, slicePx, plateAlpha);
            _m4Divider.style.backgroundColor = accentCol;

            // M5 Tooltip & Status Toast & Pause Modal
            var tipTex = _themeBinder.TryGetCachedTexture(texs.TooltipFrameUri);
            if (tipTex != null)
            {
                UiThemeBinder.ApplyNineSlice(_tooltipPanel, tipTex, slicePx, 96f, 1f);
                _tooltipAccentTop.style.display = DisplayStyle.None;
            }
            else
            {
                _tooltipPanel.style.backgroundImage = StyleKeyword.None;
                _tooltipPanel.style.backgroundColor = new Color(instrBg.r, instrBg.g, instrBg.b, 0.94f);
                UiThemeBinder.SetBorder(_tooltipPanel, 1f, accentCol);
                _tooltipAccentTop.style.backgroundColor = accentCol;
                _tooltipAccentTop.style.display = DisplayStyle.Flex;
            }
            _themeBinder.ApplyFont(_tooltipTitle, numeric: false, Mathf.Clamp(typo.HeaderFontSize, 12, 16), true, fundsCol);
            _themeBinder.ApplyFont(_tooltipBody, numeric: false, Mathf.Clamp(typo.TooltipFontSize, 11, 14), false, textCol);
            _themeBinder.ApplyFont(_statusToastLabel, numeric: false, 12, false, textCol);
            UiThemeBinder.SetBorder(_statusToastLabel, 1f, new Color(borderCol.r, borderCol.g, borderCol.b, 0.75f));

            var modalTex = _themeBinder.TryGetCachedTexture(texs.ModalFrameUri);
            var winTex = _themeBinder.TryGetCachedTexture(texs.WindowFrameUri);
            if (modalTex != null)
            {
                UiThemeBinder.ApplyRawPlate(_pauseModalBox, modalTex, 1f);
            }
            else if (winTex != null)
            {
                UiThemeBinder.ApplyNineSlice(_pauseModalBox, winTex, slicePx, 260f, plateAlpha);
            }
            else
            {
                _pauseModalBox.style.backgroundImage = StyleKeyword.None;
                _pauseModalBox.style.backgroundColor = panelBg;
                UiThemeBinder.SetBorder(_pauseModalBox, 1.5f, borderCol);
            }
            _themeBinder.ApplyFont(_pauseModalTitle, numeric: false, 15, true, textCol);
            var lbls = ActiveLabels;
            _pauseModalTitle.text = lbls.PauseMenuTitle;
            if (_modalButtons.Count >= 4)
            {
                _modalButtons[0].FallbackLabel.text = lbls.PauseResumeText;
                _modalButtons[1].FallbackLabel.text = lbls.PauseRestartText;
                _modalButtons[2].FallbackLabel.text = lbls.PauseToggleFogText;
                _modalButtons[3].FallbackLabel.text = lbls.PauseQuitText;
            }
            ApplyCommandLabelOverrides(_m1ToolButtons);
            ApplyCommandLabelOverrides(_m4LeftBtns);
            ApplyCommandLabelOverrides(_m4RightBtns);

            // Card slot fonts
            for (int i = 0; i < _cardSlots.Count; i++)
            {
                var slot = _cardSlots[i];
                _themeBinder.ApplyFont(slot.CenterCountLabel, numeric: true, Mathf.Clamp(typo.CountFontSize, 14, 24), true, Color.white);
                _themeBinder.ApplyFont(slot.TopBadgeLabel, numeric: true, Mathf.Clamp(typo.HotkeyFontSize + 2, 11, 15), true, fundsCol);
                _themeBinder.ApplyFont(slot.BottomCostLabel, numeric: true, Mathf.Clamp(typo.HotkeyFontSize, 10, 12), true, fundsCol);
                _themeBinder.ApplyFont(slot.FallbackNameLabel, numeric: false, 11, true, textCol);
            }

            _radarView?.SetTheme(_activeTheme);
            _healthBarRenderer?.ApplyTheme(_activeTheme);
            HandleToolModeChanged(_input != null ? _input.ActiveToolMode : StructureToolMode.None);
            _lastAppliedTexRev = _themeBinder.TextureRevision;
        }

        private void ApplyCommandLabelOverrides(IReadOnlyList<TexturedButtonView> buttons)
        {
            if (buttons == null) return;
            var map = ActiveLabels.CommandTexts;
            for (int i = 0; i < buttons.Count; i++)
            {
                var btn = buttons[i];
                if (btn == null) continue;
                UiThemeCommandTextSpec spec = null;
                if (!string.IsNullOrEmpty(btn.CommandKey) && map != null)
                {
                    map.TryGetValue(btn.CommandKey, out spec);
                }
                btn.FallbackLabel.text = spec != null && !string.IsNullOrEmpty(spec.Label) ? spec.Label : btn.DefaultLabel;
                btn.HoverTitle = spec != null && !string.IsNullOrEmpty(spec.Title) ? spec.Title : btn.DefaultHoverTitle;
                btn.HoverBody = spec != null && !string.IsNullOrEmpty(spec.Description) ? spec.Description : btn.DefaultHoverBody;
            }
        }

        private void ApplyModulePlate(
            VisualElement plate,
            string moduleUri,
            string windowFallbackUri,
            float logicW,
            float logicH,
            float bleedLeft,
            float bleedTop,
            float bleedW,
            float bleedH,
            Color panelBg,
            Color borderCol,
            Color accentCol,
            int slicePx,
            float opacity)
        {
            var modTex = _themeBinder.TryGetCachedTexture(moduleUri);
            if (modTex != null)
            {
                plate.style.left = bleedLeft;
                plate.style.top = bleedTop;
                plate.style.width = bleedW;
                plate.style.height = bleedH;
                UiThemeBinder.ApplyRawPlate(plate, modTex, opacity);
                return;
            }

            plate.style.left = 0f;
            plate.style.top = 0f;
            plate.style.width = logicW;
            plate.style.height = logicH;
            var winTex = _themeBinder.TryGetCachedTexture(windowFallbackUri);
            if (winTex != null)
            {
                UiThemeBinder.ApplyNineSlice(plate, winTex, slicePx, Math.Min(logicW, logicH), opacity);
            }
            else
            {
                plate.style.backgroundImage = StyleKeyword.None;
                plate.style.backgroundColor = panelBg;
                UiThemeBinder.SetBorder(plate, 1.5f, borderCol);
                plate.style.borderLeftWidth = 2.5f;
                plate.style.borderLeftColor = accentCol;
            }
        }

        private static void ApplyWell(VisualElement el, Texture2D tex, Color fallbackBg, Color fallbackBorder)
        {
            if (tex != null)
            {
                UiThemeBinder.ApplyRawPlate(el, tex, 1f);
            }
            else
            {
                el.style.backgroundImage = StyleKeyword.None;
                el.style.backgroundColor = fallbackBg;
                UiThemeBinder.SetBorder(el, 1f, fallbackBorder);
            }
        }

        private void ApplyFourStateButton(
            TexturedButtonView btn,
            bool active,
            bool available,
            Color fallbackBg,
            Color fallbackBorder,
            Texture2D iconTex,
            float minDimPx,
            int fontSize,
            Color textCol,
            float iconPadX = 4f,
            float iconPadY = 3f)
        {
            var texs = _activeTheme?.Textures;
            int slicePx = Mathf.Clamp(_activeTheme?.Layout?.SliceBorderPx ?? 10, 2, 48);

            Texture2D plate = null;
            if (active) plate = _themeBinder.TryGetCachedTexture(texs?.ButtonActiveUri);
            if (plate == null && btn.Hovered) plate = _themeBinder.TryGetCachedTexture(texs?.ButtonHoverUri);
            if (plate == null && available) plate = _themeBinder.TryGetCachedTexture(texs?.ButtonAvailableUri);
            if (plate == null) plate = _themeBinder.TryGetCachedTexture(texs?.ButtonNormalUri);

            if (plate != null)
            {
                UiThemeBinder.ApplyNineSlice(btn.Root, plate, slicePx, minDimPx, 1f);
            }
            else
            {
                btn.Root.style.backgroundImage = StyleKeyword.None;
                btn.Root.style.backgroundColor = btn.Hovered ? Color.Lerp(fallbackBg, Color.white, 0.12f) : fallbackBg;
                UiThemeBinder.SetBorder(btn.Root, active ? 1.5f : 1f, fallbackBorder);
            }

            if (iconTex != null)
            {
                btn.Icon.style.left = iconPadX;
                btn.Icon.style.right = iconPadX;
                btn.Icon.style.top = iconPadY;
                btn.Icon.style.bottom = iconPadY;
                UiThemeBinder.ApplyImage(btn.Icon, iconTex, ScaleMode.ScaleToFit, Color.white);
                btn.FallbackLabel.style.display = DisplayStyle.None;
            }
            else
            {
                btn.Icon.style.display = DisplayStyle.None;
                btn.FallbackLabel.style.display = DisplayStyle.Flex;
                _themeBinder.ApplyFont(btn.FallbackLabel, numeric: false, fontSize, true, textCol);
            }
        }

        // =====================================================================
        // UPDATE LOOP & SELECTION / RA2 TAB INTERACTIONS
        // =====================================================================
        private void Update()
        {
            if (_world == null || _seat == null || _root == null) return;

            if (_themeBinder != null && _themeBinder.TextureRevision != _lastAppliedTexRev)
            {
                ApplyThemeStyles();
            }

            HandleGlobalHotkeys();
            SyncSelectionAutoPanelLogic();
            _radarView?.TickRefresh(_boot != null && _boot.EnforceLocalFogOfWar);

            RefreshSelectionScratch();
            SyncM1Live();
            SyncM2Live();
            SyncM3Live();
            SyncM4Live();
            SyncPauseModalButtons();
            SyncTooltipAndToast();
            SyncMarqueeBox();
            SyncWorldStatusPills();
        }

        private void HandleGlobalHotkeys()
        {
            if (CncInputReader.WasKeyPressed(_keyPause) && (_input == null || !_input.WasEscapeConsumedThisFrame))
            {
                TogglePauseMenu();
                return;
            }
            if (_pauseMenuOpen) return;

            if (CncInputReader.WasKeyPressed(_keyToggleFog) && _boot != null)
            {
                _boot.EnforceLocalFogOfWar = !_boot.EnforceLocalFogOfWar;
            }

            // Space: if selected building is a producer, set primary; else focus main base
            if (CncInputReader.WasKeyPressed(_keyFocusHome))
            {
                bool setPrimary = _input != null && _input.TrySetPrimaryFromSelection();
                if (!setPrimary)
                {
                    var mainBase = _world.GetPrimaryMainBase(_seat.SeatId);
                    if (mainBase != null)
                    {
                        _camController?.FocusOn(new Vector3(mainBase.Position.X, 0f, mainBase.Position.Z));
                    }
                }
            }

            for (int i = 0; i < _tabHotkeys.Count; i++)
            {
                if (_tabHotkeys[i] != Key.None && CncInputReader.WasKeyPressed(_tabHotkeys[i]))
                {
                    SelectProductionTab(i);
                    break;
                }
            }
        }

        private SimEntity ResolvePrimaryProducerForTab(int tabIndex)
        {
            if (_world == null || _seat == null) return null;
            switch (tabIndex)
            {
                case 0:
                case 1:
                    return _world.GetPrimaryConstructionYard(_seat.SeatId);
                case 2:
                    return _world.GetPrimaryBuilding(_seat.SeatId, PrimaryBuildingCategory.InfantryFactory);
                case 3:
                    return _world.GetPrimaryBuilding(_seat.SeatId, PrimaryBuildingCategory.VehicleFactory)
                        ?? _world.GetPrimaryBuilding(_seat.SeatId, PrimaryBuildingCategory.AircraftFactory)
                        ?? _world.GetPrimaryBuilding(_seat.SeatId, PrimaryBuildingCategory.NavalFactory);
                default:
                    return null;
            }
        }

        private void SelectProductionTab(int tabIndex)
        {
            if (_world == null || _seat == null || _input == null || tabIndex < 0 || tabIndex >= _tabs.Count) return;

            bool isDoublePress = (_lastPressedTabIndex == tabIndex) && (Time.unscaledTime - _lastPressedTabTime <= 0.35f);
            _lastPressedTabIndex = tabIndex;
            _lastPressedTabTime = Time.unscaledTime;

            SimEntity producer = ResolvePrimaryProducerForTab(tabIndex);
            if (producer == null)
            {
                if (!string.IsNullOrEmpty(_input.ActiveBuildStructureId))
                {
                    _input.CancelPlacementGhost();
                }

                // Classic RA2 Q helper: when no Construction Yard exists yet, select Primary MCV for quick F deploy!
                if (tabIndex == 0)
                {
                    var mcv = _world.GetPrimaryMcv(_seat.SeatId);
                    if (mcv != null)
                    {
                        _input.SelectSingleEntity(mcv.EntityId);
                        _lastObservedSelectionRev = _input.SelectionRevision;
                        if (isDoublePress)
                        {
                            _camController?.FocusOn(new Vector3(mcv.Position.X, 0f, mcv.Position.Z));
                        }
                    }
                }
                return;
            }

            _showingSelectionGrid = false;
            _activeTabIndex = tabIndex;
            _m2Expanded = true;

            _input.SelectSingleEntity(producer.EntityId);
            _lastObservedSelectionRev = _input.SelectionRevision;
            if (isDoublePress)
            {
                _camController?.FocusOn(new Vector3(producer.Position.X, 0f, producer.Position.Z));
            }

            if (tabIndex == 0 || tabIndex == 1)
            {
                string readyDefId = _world.GetReadyStructureDefId(_seat.SeatId, isDefense: tabIndex == 1);
                if (!string.IsNullOrEmpty(readyDefId))
                {
                    if (!string.Equals(_input.ActiveBuildStructureId, readyDefId, StringComparison.OrdinalIgnoreCase))
                    {
                        _input.BeginBuildPlacement(readyDefId);
                    }
                }
                else if (!string.IsNullOrEmpty(_input.ActiveBuildStructureId))
                {
                    _input.CancelPlacementGhost();
                }
            }
            else if (!string.IsNullOrEmpty(_input.ActiveBuildStructureId))
            {
                _input.CancelPlacementGhost();
            }
        }

        private void SyncSelectionAutoPanelLogic()
        {
            if (_input == null || _world == null || _seat == null) return;

            if (_input.SelectionRevision != _lastObservedSelectionRev)
            {
                _lastObservedSelectionRev = _input.SelectionRevision;
                var selIds = _input.SelectedEntityIds;
                if (selIds.Count > 1)
                {
                    _showingSelectionGrid = true;
                    _m2Expanded = true;
                }
                else if (selIds.Count == 1 && _world.TryGetEntity(selIds[0], out var single) && single.IsAlive && single.OwnerSeatId == _seat.SeatId)
                {
                    if (TryResolveStructureBuildTab(single.Spec, out int prodTab))
                    {
                        _showingSelectionGrid = false;
                        _activeTabIndex = prodTab;
                        _m2Expanded = true;
                    }
                    else
                    {
                        _showingSelectionGrid = false;
                    }
                }
                else if (selIds.Count == 0 && _showingSelectionGrid)
                {
                    _showingSelectionGrid = false;
                    _m2Expanded = false;
                }
            }

            if (_input.EmptyGroundClickRevision != _lastObservedEmptyClickRev)
            {
                bool hadPrev = _lastObservedEmptyClickRev >= 0;
                _lastObservedEmptyClickRev = _input.EmptyGroundClickRevision;
                // 点击地图空白区域时与 M3 同步自动收起 M2（无论当前处于建造栏还是编队网格），释放右侧战场视野
                if (hadPrev && string.IsNullOrEmpty(_input.ActiveBuildStructureId))
                {
                    _showingSelectionGrid = false;
                    _m2Expanded = false;
                }
            }
        }

        private static bool TryResolveStructureBuildTab(EntitySpec spec, out int tabIndex)
        {
            tabIndex = 0;
            if (spec == null || !string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase)) return false;
            if (spec.Tags == null) return false;
            for (int i = 0; i < spec.Tags.Count; i++)
            {
                string t = spec.Tags[i];
                if (string.Equals(t, "ConstructionYard", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t, "Hub", StringComparison.OrdinalIgnoreCase))
                {
                    tabIndex = 0;
                    return true;
                }
                if (string.Equals(t, "InfantryFactory", StringComparison.OrdinalIgnoreCase))
                {
                    tabIndex = 2;
                    return true;
                }
                if (string.Equals(t, "VehicleFactory", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t, "AircraftFactory", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t, "NavalFactory", StringComparison.OrdinalIgnoreCase))
                {
                    tabIndex = 3;
                    return true;
                }
            }
            return false;
        }

        private void RefreshSelectionScratch()
        {
            _selectedScratch.Clear();
            _selectionGroupsScratch.Clear();
            if (_world == null || _input == null) return;

            var selIds = _input.SelectedEntityIds;
            if (selIds.Count == 0) return;

            var ents = _world.Entities;
            for (int i = 0; i < ents.Count; i++)
            {
                var e = ents[i];
                if (!e.IsAlive) continue;
                if (!_input.IsEntitySelected(e.EntityId)) continue;

                _selectedScratch.Add(e);

                int found = -1;
                for (int g = 0; g < _selectionGroupsScratch.Count; g++)
                {
                    if (string.Equals(_selectionGroupsScratch[g].Spec.Id, e.Spec.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        found = g;
                        break;
                    }
                }
                if (found >= 0)
                {
                    var cur = _selectionGroupsScratch[found];
                    cur.Count++;
                    cur.TotalHp += e.Hp;
                    cur.TotalMaxHp += e.MaxHp;
                    _selectionGroupsScratch[found] = cur;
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

        // =====================================================================
        // LIVE MODULE SYNC (M1, M2, M3, M4, M5)
        // =====================================================================
        private void SyncM1Live()
        {
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            var texs = _activeTheme?.Textures;
            var pm = _activeTheme?.PowerMeter ?? new UiThemePowerMeterSpec();
            Color cardBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.14f, 0.16f, 0.20f), cols.CardBgAlpha);
            Color disBg = _themeBinder.ParseColor(cols.CardDisabledBgHex, new Color(0.08f, 0.09f, 0.11f), cols.CardDisabledBgAlpha);
            Color hlBg = _themeBinder.ParseColor(cols.ButtonHighlightHex, new Color(0.83f, 0.53f, 0.13f), 0.96f);
            Color borderCol = _themeBinder.ParseColor(cols.BorderHex, Color.gray);
            Color hlBorder = _themeBinder.ParseColor(cols.ButtonHighlightBorderHex, new Color(1f, 0.90f, 0.50f));
            Color accentCol = _themeBinder.ParseColor(cols.AccentHex, new Color(0.85f, 0.20f, 0.16f));
            Color textCol = _themeBinder.ParseColor(cols.TextHex, Color.white);

            var econ = _input?.CachedObservation?.Economy;
            if (econ != null)
            {
                _fundsLabel.text = econ.Funds.ToString(CultureInfo.InvariantCulture);

                var sliderTex = _themeBinder.TryGetCachedTexture(texs?.PowerSliderUri);
                _powerMeter.SetData(econ.PowerProduced, econ.PowerConsumed, _activeTheme, hasExternalCollarTexture: sliderTex != null);
                if (sliderTex != null)
                {
                    float demY = _powerMeter.ComputeDemandY(_activeRadarSize);
                    float sliderH = Mathf.Clamp(pm.SliderHeightPx, 4, 24);
                    _powerSliderCollar.style.top = _activeRadarTop + demY - sliderH * 0.5f;
                }
            }

            // Optional top tool buttons
            if (_activeTheme?.Layout?.ShowTopToolBar == true)
            {
                string[] keys = { "Sell", "Power", "Repair" };
                StructureToolMode[] modes = { StructureToolMode.Sell, StructureToolMode.Power, StructureToolMode.Repair };
                for (int i = 0; i < 3; i++)
                {
                    bool act = _input != null && _input.ActiveToolMode == modes[i];
                    string iconUri = null;
                    texs?.ToolIconUris?.TryGetValue(keys[i], out iconUri);
                    ApplyFourStateButton(_m1ToolButtons[i], act, available: true,
                        act ? hlBg : cardBg, act ? hlBorder : borderCol,
                        _themeBinder.TryGetCachedTexture(iconUri), 28f, 12, textCol, iconPadX: 3f, iconPadY: 2f);
                }
            }

            // Menu button (only synced when ShowTopToolBar=true; otherwise pure Esc hotkey)
            bool showTopTools = _activeTheme?.Layout?.ShowTopToolBar == true;
            if (showTopTools)
            {
                string menuUri = null;
                texs?.ToolIconUris?.TryGetValue("Menu", out menuUri);
                ApplyFourStateButton(_m1MenuBtn, _pauseMenuOpen, available: true,
                    _pauseMenuOpen ? accentCol : cardBg, accentCol,
                    _themeBinder.TryGetCachedTexture(menuUri), 28f, 12, textCol,
                    iconPadX: 5f, iconPadY: 3f);
            }

            // Left-overhang collapse button
            if (_activeTheme?.Layout?.ShowCollapseButton == true)
            {
                var lbls = ActiveLabels;
                string colUri = _m2Expanded && !string.IsNullOrEmpty(texs?.CollapseIconOnUri)
                    ? texs.CollapseIconOnUri
                    : texs?.CollapseIconUri;
                _collapseBtn.FallbackLabel.text = _m2Expanded ? "▲" : "▼";
                _collapseBtn.HoverTitle = _m2Expanded ? lbls.CollapseOpenLabel : lbls.CollapseClosedLabel;
                _collapseBtn.HoverBody = lbls.CollapseDesc;
                ApplyFourStateButton(_collapseBtn, _m2Expanded, available: true,
                    _m2Expanded ? hlBg : cardBg, _m2Expanded ? hlBorder : borderCol,
                    _themeBinder.TryGetCachedTexture(colUri), 46f, 13, textCol, iconPadX: 7f, iconPadY: 7f);
            }

            // 4 Production Tabs
            var lay = _activeTheme?.Layout ?? new UiThemeLayoutSpec();
            var typo = _activeTheme?.Typography ?? new UiThemeTypographySpec();
            float tabPad = Mathf.Clamp(lay.TabIconPaddingPx, 2f, 16f);
            Color hotkeyCol = _themeBinder.ParseColor(cols.HotkeyTextHex, new Color(1f, 0.89f, 0.48f));
            for (int i = 0; i < _tabViews.Count && i < _tabs.Count; i++)
            {
                var tv = _tabViews[i];
                bool active = _m2Expanded && !_showingSelectionGrid && _activeTabIndex == i;
                int itemCount = i < _tabCatalogs.Count ? _tabCatalogs[i].Count : 0;
                bool hasProducer = ResolvePrimaryProducerForTab(i) != null;
                bool tabAvail = itemCount > 0 && hasProducer;

                string key = i < ProdIconKeys.Length ? ProdIconKeys[i] : ProdIconKeys[0];
                string iconUri = null;
                if (active && texs?.CategoryIconOnUris != null) texs.CategoryIconOnUris.TryGetValue(key, out iconUri);
                if (string.IsNullOrEmpty(iconUri) && texs?.CategoryIconUris != null) texs.CategoryIconUris.TryGetValue(key, out iconUri);

                Color bg = active ? hlBg : (tabAvail ? cardBg : disBg);
                ApplyFourStateButton(tv, active, available: tabAvail, bg, active ? hlBorder : borderCol,
                    _themeBinder.TryGetCachedTexture(iconUri), 46f, 12, textCol, iconPadX: tabPad, iconPadY: Mathf.Max(2f, tabPad - 1f));
                tv.Icon.tintColor = tabAvail ? Color.white : new Color(0.50f, 0.52f, 0.56f, 0.72f);

                if (tv.CornerTag != null)
                {
                    tv.CornerTag.style.display = lay.ShowTabHotkeyBadge ? DisplayStyle.Flex : DisplayStyle.None;
                    Color cornerCol = tabAvail ? hotkeyCol : new Color(hotkeyCol.r * 0.55f, hotkeyCol.g * 0.55f, hotkeyCol.b * 0.55f, 0.48f);
                    _themeBinder.ApplyFont(tv.CornerTag, numeric: false, Mathf.Clamp(typo.HotkeyFontSize, 9, 13), typo.HotkeyBold, cornerCol);
                }

                string keyHint = i < _tabHotkeys.Count && _tabHotkeys[i] != Key.None ? _tabHotkeys[i].ToString() : DefaultTabShortTags[i];
                tv.HoverTitle = $"{_tabs[i].DisplayName} ({keyHint})";
                tv.HoverBody = tabAvail
                    ? $"可用项目: {itemCount} | 按 [{keyHint}] 选中主生产建筑并展开此建造栏（双击聚焦）。"
                    : (i == 0
                        ? "当前无已部署建造厂。按 [Q] 选中基地车后按 [F] 展开基地即可建造。"
                        : $"当前无对应生产建筑，请先在建筑栏建造前置工厂。");
            }
        }

        private float ComputeCurrentM2Height()
        {
            if (!_m2Expanded) return 0f;

            if (_showingSelectionGrid)
            {
                bool isGrouped = _selectionGroupsScratch.Count > 1 || _selectedScratch.Count > MaxGridSlots;
                int selCount = isGrouped ? Math.Min(MaxGridSlots, _selectionGroupsScratch.Count) : Math.Min(MaxGridSlots, _selectedScratch.Count);
                if (selCount <= 0) return 0f;
                int selRows = Mathf.Clamp((selCount + 2) / 3, 1, 5);
                return selRows * CardHeight + (selRows - 1) * CardGapY + CardPadY * 2f;
            }

            int catCount = (_activeTabIndex >= 0 && _activeTabIndex < _tabCatalogs.Count) ? Math.Min(MaxGridSlots, _tabCatalogs[_activeTabIndex].Count) : 0;
            int minRows = Mathf.Clamp(_activeTheme?.Layout?.CardRows ?? 4, 3, 5);
            int rows = Mathf.Clamp(Math.Max(minRows, (catCount + 2) / 3), 1, 5);
            return rows * CardHeight + (rows - 1) * CardGapY + CardPadY * 2f;
        }

        private void SyncM2Live()
        {
            float m2H = ComputeCurrentM2Height();
            if (m2H <= 1f)
            {
                _m2Container.style.display = DisplayStyle.None;
                return;
            }

            _m2Container.style.display = DisplayStyle.Flex;
            _m2Container.style.height = m2H;

            // Update vertical 3-slice M2 visual plate
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            var lay = _activeTheme?.Layout ?? new UiThemeLayoutSpec();
            var texs = _activeTheme?.Textures;
            Color panelBg = _themeBinder.ParseColor(cols.PanelBgHex, new Color(0.08f, 0.10f, 0.13f), cols.PanelBgAlpha);
            Color borderCol = _themeBinder.ParseColor(cols.BorderHex, Color.gray);
            Color accentCol = _themeBinder.ParseColor(cols.AccentHex, new Color(0.85f, 0.20f, 0.16f));
            float plateAlpha = Mathf.Clamp01(cols.PanelTextureOpacity);

            var m2Tex = _themeBinder.TryGetCachedTexture(texs?.M2PanelBgUri);
            if (m2Tex != null)
            {
                float plateW = SidebarWidth + M2BleedLeft;
                float plateH = m2H + M2BleedVert * 2f;
                _m2Plate.style.left = -M2BleedLeft;
                _m2Plate.style.top = -M2BleedVert;
                _m2Plate.style.width = plateW;
                _m2Plate.style.height = plateH;
                // Preserve exact 2x HiDPI texel-to-logical ratio (e.g. 296/592 = 0.5) so top/bottom 12px bleed & 6px frame lips never double in thickness!
                float sliceScale = Mathf.Clamp(plateW / Math.Max(1f, (float)m2Tex.width), 0.25f, 1f);
                int maxTexCap = Math.Max(1, Mathf.FloorToInt((plateH * 0.42f) / sliceScale));
                int cap = Math.Min(Mathf.Clamp(lay.M2VerticalCapPx, 4, 96), maxTexCap);
                UiThemeBinder.ApplyVerticalThreeSlice(_m2Plate, m2Tex, cap, plateAlpha, sliceScale);
            }
            else
            {
                ApplyModulePlate(_m2Plate, null, texs?.WindowFrameUri, SidebarWidth, m2H, 0f, 0f, SidebarWidth, m2H,
                    panelBg, borderCol, accentCol, Mathf.Clamp(lay.SliceBorderPx, 2, 48), plateAlpha);
            }

            int visibleRows = Mathf.Clamp(Mathf.RoundToInt((m2H - CardPadY * 2f + CardGapY) / (CardHeight + CardGapY)), 1, 5);
            int visibleSlotCount = visibleRows * 3;

            if (_showingSelectionGrid)
            {
                bool isGrouped = _selectionGroupsScratch.Count > 1 || _selectedScratch.Count > MaxGridSlots;
                if (isGrouped) SyncM2MixedSelectionGroups(visibleSlotCount);
                else SyncM2SingleTypeSelectionCards(visibleSlotCount);
            }
            else
            {
                SyncM2ProductionGrid(visibleSlotCount, _input?.CachedObservation?.Economy?.Funds ?? 0);
            }
        }

        private void SyncM2ProductionGrid(int visibleSlotCount, int funds)
        {
            var catalog = (_activeTabIndex >= 0 && _activeTabIndex < _tabCatalogs.Count) ? _tabCatalogs[_activeTabIndex] : null;
            int itemCount = catalog?.Count ?? 0;

            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            var texs = _activeTheme?.Textures;
            var sweepMode = CardProgressVeilElement.ParseMode(_activeTheme?.CardOverlay?.ProgressMode);

            Color veilCol = _themeBinder.ParseColor(cols.ProgressVeilHex, new Color(0.05f, 0.06f, 0.08f), cols.ProgressVeilAlpha);
            Color edgeCol = _themeBinder.ParseColor(cols.ProgressEdgeGlowHex, new Color(1f, 0.89f, 0.50f), cols.ProgressEdgeGlowAlpha);
            Color cardBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.14f, 0.16f, 0.20f), cols.CardBgAlpha);
            Color cardDisBg = _themeBinder.ParseColor(cols.CardDisabledBgHex, new Color(0.08f, 0.09f, 0.11f), cols.CardDisabledBgAlpha);
            Color borderCol = _themeBinder.ParseColor(cols.BorderHex, Color.gray);
            Color readyBorder = _themeBinder.ParseColor(cols.ButtonHighlightBorderHex, new Color(1f, 0.90f, 0.50f));
            Color disTint = _themeBinder.ParseColor(cols.DisabledCardTintHex, new Color(0.48f, 0.50f, 0.53f));

            var emptySlotTex = _themeBinder.TryGetCachedTexture(texs?.EmptySlotUri);
            var cardFrameTex = _themeBinder.TryGetCachedTexture(texs?.CardFrameUri);
            var hoverFrameTex = _themeBinder.TryGetCachedTexture(texs?.CardHoverFrameUri);
            var selFrameTex = _themeBinder.TryGetCachedTexture(texs?.CardSelectedFrameUri);

            bool hasHub = _world.GetPrimaryConstructionYard(_seat.SeatId) != null;

            for (int i = 0; i < _cardSlots.Count; i++)
            {
                var slot = _cardSlots[i];
                if (i >= visibleSlotCount)
                {
                    slot.Root.style.display = DisplayStyle.None;
                    continue;
                }
                slot.Root.style.display = DisplayStyle.Flex;
                slot.SingleEntityId = 0;
                slot.GroupDefId = null;
                slot.HpBack.style.display = DisplayStyle.None;
                slot.CenterCountLabel.text = string.Empty;

                if (i >= itemCount || catalog == null)
                {
                    // Quiet dark shutter empty_slot.png cavity!
                    slot.ProdDefId = null;
                    slot.HoverTitle = null;
                    slot.HoverBody = null;
                    slot.Cameo.style.display = DisplayStyle.None;
                    slot.FallbackNameLabel.text = string.Empty;
                    slot.TopBadgeLabel.text = string.Empty;
                    slot.TopBadgeLabel.style.backgroundColor = Color.clear;
                    slot.BottomCostLabel.text = string.Empty;
                    slot.BottomCostLabel.style.backgroundColor = Color.clear;
                    slot.Veil.SetState(1f, sweepMode, veilCol, edgeCol);

                    if (emptySlotTex != null)
                    {
                        slot.Root.style.backgroundColor = Color.clear;
                        UiThemeBinder.SetBorder(slot.Root, 0f, Color.clear);
                        UiThemeBinder.ApplyImage(slot.FrameOverlay, emptySlotTex, ScaleMode.StretchToFill, Color.white);
                    }
                    else
                    {
                        slot.Root.style.backgroundColor = cardDisBg;
                        UiThemeBinder.ApplyImage(slot.FrameOverlay, cardFrameTex, ScaleMode.StretchToFill, new Color(1f, 1f, 1f, 0.45f));
                        UiThemeBinder.SetBorder(slot.Root, cardFrameTex != null ? 0f : 1f, borderCol * 0.55f);
                    }
                    continue;
                }

                var spec = catalog[i];
                slot.ProdDefId = spec.Id;

                bool isStruct = string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                bool isNanoCoreStruct = isStruct && !string.IsNullOrWhiteSpace(spec.NanoCoreEntityId);
                bool isDef = isStruct && SimulationWorld.IsDefenseStructure(spec);
                bool hasProducerForItem = isStruct ? hasHub : _world.FindStrictProducerForSeat(_seat.SeatId, spec) != null;
                bool hasPrereq = _world.SeatHasPrerequisites(_seat.SeatId, spec.Prerequisites) && hasProducerForItem;
                bool affordable = funds >= spec.Cost;

                float progress = 1f;
                string topBadge = string.Empty;
                bool isReady = false;
                bool isBuilding = false;
                bool isOtherStructBusy = false;
                float structRemaining = 0f;
                int queued = 0;

                if (isStruct && !isNanoCoreStruct)
                {
                    var buildSlot = _world.GetStructureBuildSlot(_seat.SeatId, isDef);
                    if (buildSlot.HasActive)
                    {
                        if (string.Equals(buildSlot.DefId, spec.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            progress = buildSlot.Progress;
                            isReady = buildSlot.IsReady;
                            isBuilding = !isReady;
                            structRemaining = buildSlot.RemainingSec;
                            topBadge = isReady ? ActiveLabels.ReadyBadge : $"{Mathf.RoundToInt(progress * 100f)}%";
                        }
                        else
                        {
                            isOtherStructBusy = true;
                        }
                    }
                }
                else
                {
                    string queueId = isNanoCoreStruct ? spec.NanoCoreEntityId : spec.Id;
                    queued = CountQueuedAndProgress(queueId, out float headProg);
                    if (queued > 0)
                    {
                        progress = headProg;
                        topBadge = $"×{queued}";
                    }
                }

                bool dimmed = !hasPrereq || isOtherStructBusy;
                var cameoTex = _themeBinder.TryGetCachedTexture(spec.IconUri);
                if (cameoTex != null)
                {
                    Color cTint = dimmed ? new Color(disTint.r, disTint.g, disTint.b, 0.65f) : Color.white;
                    UiThemeBinder.ApplyImage(slot.Cameo, cameoTex, ScaleMode.ScaleAndCrop, cTint);
                    slot.FallbackNameLabel.text = string.Empty;
                }
                else
                {
                    slot.Cameo.style.display = DisplayStyle.None;
                    slot.FallbackNameLabel.text = string.IsNullOrEmpty(spec.DisplayName) ? spec.Id : spec.DisplayName;
                }

                slot.Root.style.backgroundColor = dimmed ? cardDisBg : cardBg;
                slot.Veil.SetState(progress, sweepMode, veilCol, edgeCol);

                Texture2D frameTex = isReady
                    ? (selFrameTex ?? hoverFrameTex ?? cardFrameTex)
                    : (slot.Hovered ? (hoverFrameTex ?? cardFrameTex) : cardFrameTex);
                UiThemeBinder.ApplyImage(slot.FrameOverlay, frameTex, ScaleMode.StretchToFill, Color.white);
                UiThemeBinder.SetBorder(slot.Root, frameTex != null ? 0f : (isReady ? 2f : 1f), isReady ? readyBorder : borderCol);

                slot.TopBadgeLabel.text = topBadge;
                slot.TopBadgeLabel.style.color = isReady ? new Color(0.32f, 1f, 0.45f, 1f) : new Color(1f, 0.90f, 0.40f, 1f);
                slot.TopBadgeLabel.style.backgroundColor = string.IsNullOrEmpty(topBadge) ? Color.clear : new Color(0.03f, 0.04f, 0.06f, 0.78f);
                bool hideCost = (_activeTheme?.Layout?.HideCostWhenConstructing ?? true) && (isBuilding || isReady || queued > 0);
                if (hideCost)
                {
                    slot.BottomCostLabel.text = string.Empty;
                    slot.BottomCostLabel.style.backgroundColor = Color.clear;
                }
                else
                {
                    slot.BottomCostLabel.text = $"${spec.Cost}";
                    slot.BottomCostLabel.style.color = affordable ? new Color(1f, 0.90f, 0.45f, 1f) : new Color(1f, 0.35f, 0.32f, 1f);
                    slot.BottomCostLabel.style.backgroundColor = new Color(0.03f, 0.04f, 0.06f, 0.76f);
                }

                // Hover tooltip details
                string prereqLine = string.Empty;
                if (!hasPrereq && spec.Prerequisites != null && spec.Prerequisites.Count > 0)
                {
                    string pName = _world.Database.Entities.TryGetById(spec.Prerequisites[0], out var pSpec) && !string.IsNullOrEmpty(pSpec.DisplayName)
                        ? pSpec.DisplayName : spec.Prerequisites[0];
                    prereqLine = $"\n[未解锁] 前置需要: {pName}";
                }
                string stateLine = string.Empty;
                if (isReady) stateLine = "\n>> [就绪] 左键选中摆放 | 右键取消并退款";
                else if (isBuilding) stateLine = $"\n>> 建造中 ({structRemaining:F1}s) | 右键取消并退款";
                else if (isNanoCoreStruct)
                    stateLine = queued > 0
                        ? $"\n>> 纳米核心队列: ×{queued} | 左键追加 | 右键取消"
                        : "\n>> [帝国纳米核心] 左键出核心车，开往任意位置按 [F] 展开";
                else if (queued > 0) stateLine = $"\n>> 队列中: ×{queued} | 左键追加 | 右键取消";

                slot.HoverTitle = spec.DisplayName;
                slot.HoverBody = $"造价: ${spec.Cost} | 耗时: {spec.BuildTimeSec:F0}s\n生命: {spec.MaxHp:F0} | 护甲: {spec.ArmorType}" +
                    (spec.PowerDelta != 0 ? $"\n电力: {spec.PowerDelta:+0;-0;0}" : string.Empty) + prereqLine + stateLine;
            }
        }

        private void SyncM2SingleTypeSelectionCards(int visibleSlotCount)
        {
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            var texs = _activeTheme?.Textures;
            Color cardBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.14f, 0.16f, 0.20f), cols.CardBgAlpha);
            Color instrBg = _themeBinder.ParseColor(cols.InstrumentBgHex, new Color(0.04f, 0.05f, 0.07f), cols.InstrumentBgAlpha);
            Color selBorder = _themeBinder.ParseColor(cols.SelectionCardBorderHex, new Color(1f, 0.90f, 0.48f));
            var selFrameTex = _themeBinder.TryGetCachedTexture(texs?.CardSelectedFrameUri) ?? _themeBinder.TryGetCachedTexture(texs?.CardFrameUri);
            var emptySlotTex = _themeBinder.TryGetCachedTexture(texs?.EmptySlotUri);

            int count = Math.Min(MaxGridSlots, _selectedScratch.Count);
            for (int i = 0; i < _cardSlots.Count; i++)
            {
                var slot = _cardSlots[i];
                if (i >= visibleSlotCount)
                {
                    slot.Root.style.display = DisplayStyle.None;
                    continue;
                }
                slot.Root.style.display = DisplayStyle.Flex;
                slot.ProdDefId = null;
                slot.GroupDefId = null;
                slot.TopBadgeLabel.text = string.Empty;
                slot.TopBadgeLabel.style.backgroundColor = Color.clear;
                slot.BottomCostLabel.text = string.Empty;
                slot.BottomCostLabel.style.backgroundColor = Color.clear;
                slot.CenterCountLabel.text = string.Empty;
                slot.Veil.SetState(1f, CardSweepMode.RadialClockwise, Color.clear, Color.clear);

                if (i >= count)
                {
                    slot.SingleEntityId = 0;
                    slot.HoverTitle = null;
                    slot.Cameo.style.display = DisplayStyle.None;
                    slot.FallbackNameLabel.text = string.Empty;
                    slot.HpBack.style.display = DisplayStyle.None;
                    UiThemeBinder.ApplyImage(slot.FrameOverlay, emptySlotTex, ScaleMode.StretchToFill, Color.white);
                    continue;
                }

                var ent = _selectedScratch[i];
                slot.SingleEntityId = ent.EntityId;
                var cameoTex = _themeBinder.TryGetCachedTexture(ent.Spec.IconUri);
                if (cameoTex != null)
                {
                    UiThemeBinder.ApplyImage(slot.Cameo, cameoTex, ScaleMode.ScaleAndCrop, Color.white);
                    slot.FallbackNameLabel.text = string.Empty;
                }
                else
                {
                    slot.Cameo.style.display = DisplayStyle.None;
                    slot.FallbackNameLabel.text = ent.Spec.DisplayName;
                }

                slot.Root.style.backgroundColor = cardBg;
                UiThemeBinder.ApplyImage(slot.FrameOverlay, selFrameTex, ScaleMode.StretchToFill, Color.white);
                UiThemeBinder.SetBorder(slot.Root, selFrameTex != null ? 0f : 1.5f, selBorder);

                float hpRatio = ent.MaxHp > 0f ? Mathf.Clamp01(ent.Hp / ent.MaxHp) : 0f;
                slot.HpBack.style.display = DisplayStyle.Flex;
                slot.HpBack.style.backgroundColor = instrBg;
                slot.HpFill.style.width = (CardWidth - 4f) * hpRatio;
                slot.HpFill.style.backgroundColor = EvaluateHpColor(hpRatio);

                slot.HoverTitle = $"{ent.Spec.DisplayName} #{ent.EntityId}";
                slot.HoverBody = $"生命: {ent.Hp:F0} / {ent.MaxHp:F0}\n>> 左键: 单独选中 | 双击: 定位镜头\n>> 右键: 从选区剔除";
            }
        }

        private void SyncM2MixedSelectionGroups(int visibleSlotCount)
        {
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            var texs = _activeTheme?.Textures;
            Color cardBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.14f, 0.16f, 0.20f), cols.CardBgAlpha);
            Color instrBg = _themeBinder.ParseColor(cols.InstrumentBgHex, new Color(0.04f, 0.05f, 0.07f), cols.InstrumentBgAlpha);
            Color selBorder = _themeBinder.ParseColor(cols.FundsTextHex, new Color(1f, 0.90f, 0.48f));
            var selFrameTex = _themeBinder.TryGetCachedTexture(texs?.CardSelectedFrameUri) ?? _themeBinder.TryGetCachedTexture(texs?.CardFrameUri);
            var emptySlotTex = _themeBinder.TryGetCachedTexture(texs?.EmptySlotUri);

            int count = Math.Min(MaxGridSlots, _selectionGroupsScratch.Count);
            for (int i = 0; i < _cardSlots.Count; i++)
            {
                var slot = _cardSlots[i];
                if (i >= visibleSlotCount)
                {
                    slot.Root.style.display = DisplayStyle.None;
                    continue;
                }
                slot.Root.style.display = DisplayStyle.Flex;
                slot.ProdDefId = null;
                slot.SingleEntityId = 0;
                slot.TopBadgeLabel.text = string.Empty;
                slot.TopBadgeLabel.style.backgroundColor = Color.clear;
                slot.BottomCostLabel.text = string.Empty;
                slot.BottomCostLabel.style.backgroundColor = Color.clear;
                slot.Veil.SetState(1f, CardSweepMode.RadialClockwise, Color.clear, Color.clear);

                if (i >= count)
                {
                    slot.GroupDefId = null;
                    slot.HoverTitle = null;
                    slot.Cameo.style.display = DisplayStyle.None;
                    slot.FallbackNameLabel.text = string.Empty;
                    slot.CenterCountLabel.text = string.Empty;
                    slot.HpBack.style.display = DisplayStyle.None;
                    UiThemeBinder.ApplyImage(slot.FrameOverlay, emptySlotTex, ScaleMode.StretchToFill, Color.white);
                    continue;
                }

                var grp = _selectionGroupsScratch[i];
                slot.GroupDefId = grp.Spec.Id;
                var cameoTex = _themeBinder.TryGetCachedTexture(grp.Spec.IconUri);
                if (cameoTex != null)
                {
                    UiThemeBinder.ApplyImage(slot.Cameo, cameoTex, ScaleMode.ScaleAndCrop, Color.white);
                    slot.FallbackNameLabel.text = string.Empty;
                }
                else
                {
                    slot.Cameo.style.display = DisplayStyle.None;
                    slot.FallbackNameLabel.text = grp.Spec.DisplayName;
                }

                slot.Root.style.backgroundColor = cardBg;
                UiThemeBinder.ApplyImage(slot.FrameOverlay, selFrameTex, ScaleMode.StretchToFill, Color.white);
                UiThemeBinder.SetBorder(slot.Root, selFrameTex != null ? 0f : 1.5f, selBorder);
                slot.CenterCountLabel.text = grp.Count.ToString(CultureInfo.InvariantCulture);

                float hpRatio = grp.TotalMaxHp > 0f ? Mathf.Clamp01(grp.TotalHp / grp.TotalMaxHp) : 0f;
                slot.HpBack.style.display = DisplayStyle.Flex;
                slot.HpBack.style.backgroundColor = instrBg;
                slot.HpFill.style.width = (CardWidth - 4f) * hpRatio;
                slot.HpFill.style.backgroundColor = EvaluateHpColor(hpRatio);

                slot.HoverTitle = $"{grp.Spec.DisplayName} (×{grp.Count})";
                slot.HoverBody = $"总生命: {grp.TotalHp:F0} / {grp.TotalMaxHp:F0}\n>> 左键: 仅选中该兵种\n>> 右键: 从混选中剔除";
            }
        }

        private void HandleCardSlotPointerDown(CardSlotView slot, int button)
        {
            if (_input == null) return;

            if (!string.IsNullOrEmpty(slot.ProdDefId))
            {
                if (button == 0) OnCardLeftClick(slot.ProdDefId);
                else if (button == 1) _input.SubmitCancelProduction(slot.ProdDefId);
                return;
            }

            if (slot.SingleEntityId > 0)
            {
                if (button == 0)
                {
                    bool isDouble = (_lastClickedCardEntityId == slot.SingleEntityId) && (Time.unscaledTime - _lastClickedCardTime < 0.35f);
                    _lastClickedCardEntityId = slot.SingleEntityId;
                    _lastClickedCardTime = Time.unscaledTime;
                    _input.SelectSingleEntity(slot.SingleEntityId);
                    if (isDouble && _world.TryGetEntity(slot.SingleEntityId, out var ent))
                    {
                        _camController?.FocusOn(new Vector3(ent.Position.X, 0f, ent.Position.Z));
                    }
                }
                else if (button == 1)
                {
                    _input.RemoveEntityFromSelection(slot.SingleEntityId);
                }
                return;
            }

            if (!string.IsNullOrEmpty(slot.GroupDefId))
            {
                if (button == 0) _input.FilterSelectionByDefId(slot.GroupDefId);
                else if (button == 1) _input.RemoveDefIdFromSelection(slot.GroupDefId);
            }
        }

        private void OnCardLeftClick(string defId)
        {
            if (_world == null || _seat == null || _input == null) return;
            if (!_world.Database.Entities.TryGetById(defId, out var spec)) return;

            if (string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase))
            {
                bool isDef = SimulationWorld.IsDefenseStructure(spec);
                string readyId = _world.GetReadyStructureDefId(_seat.SeatId, isDef);
                if (string.Equals(readyId, defId, StringComparison.OrdinalIgnoreCase))
                {
                    _input.BeginBuildPlacement(defId);
                    return;
                }
            }
            _input.SubmitProduce(defId);
        }

        private void SyncM3Live()
        {
            if (_selectedScratch.Count == 0)
            {
                _m3Container.style.display = DisplayStyle.None;
                return;
            }

            _m3Container.style.display = DisplayStyle.Flex;
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            var texs = _activeTheme?.Textures;

            bool isMixed = _selectionGroupsScratch.Count > 1;
            SimEntity primary = _selectedScratch[0];

            float totalHp = 0f, totalMaxHp = 0f;
            bool hasDeployOrPack = false, deployTargetIsStruct = false;
            for (int i = 0; i < _selectedScratch.Count; i++)
            {
                var e = _selectedScratch[i];
                totalHp += e.Hp;
                totalMaxHp += e.MaxHp;
                if (!string.IsNullOrEmpty(e.Spec.DeployIntoEntityId))
                {
                    hasDeployOrPack = true;
                    if (_world.Database.Entities.TryGetById(e.Spec.DeployIntoEntityId, out var tDef))
                        deployTargetIsStruct = string.Equals(tDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                }
            }

            // 1. Title + Full-bar HP gauge
            float hpRatio = totalMaxHp > 0f ? Mathf.Clamp01(totalHp / totalMaxHp) : 0f;
            Color hpCol = EvaluateHpColor(hpRatio);
            var hpFillTex = _themeBinder.TryGetCachedTexture(texs?.HpBarFillUri);
            _m3HpFill.style.width = 240f * hpRatio;
            if (hpFillTex != null)
            {
                _m3HpFill.style.backgroundColor = Color.clear;
                UiThemeBinder.ApplyImage(_m3HpFill, hpFillTex, ScaleMode.StretchToFill, new Color(hpCol.r * 0.72f, hpCol.g * 0.72f, hpCol.b * 0.72f, 0.94f));
            }
            else
            {
                _m3HpFill.image = null;
                _m3HpFill.style.display = DisplayStyle.Flex;
                _m3HpFill.style.backgroundColor = new Color(hpCol.r * 0.56f, hpCol.g * 0.56f, hpCol.b * 0.56f, 0.92f);
            }

            var lbls = ActiveLabels;
            string flags = string.Empty;
            if (!isMixed)
            {
                if (primary.IsPowerDisabled) flags += lbls.PowerOfflineSuffix;
                if (primary.IsRepairing) flags += lbls.RepairingSuffix;
                if (_world.IsPrimaryBuilding(primary)) flags += lbls.PrimarySuffix;
            }
            _m3TitleLabel.text = isMixed
                ? string.Format(CultureInfo.InvariantCulture, lbls.MixedSelectionFormat, _selectedScratch.Count)
                : $"{primary.Spec.DisplayName}{flags}";

            // 2. Count slot
            _m3CountLabel.text = (!isMixed && _selectedScratch.Count > 1) ? $"x{_selectedScratch.Count}" : string.Empty;

            // 3. Active Ability slot
            Color hlBg = _themeBinder.ParseColor(cols.ButtonHighlightHex, new Color(0.83f, 0.53f, 0.13f), 0.96f);
            Color hlBorder = _themeBinder.ParseColor(cols.ButtonHighlightBorderHex, new Color(1f, 0.90f, 0.50f));
            Color disBg = _themeBinder.ParseColor(cols.CardDisabledBgHex, new Color(0.08f, 0.09f, 0.11f), cols.CardDisabledBgAlpha);
            Color borderCol = _themeBinder.ParseColor(cols.BorderHex, Color.gray);
            Color textCol = _themeBinder.ParseColor(cols.TextHex, Color.white);

            if (hasDeployOrPack)
            {
                string key = deployTargetIsStruct ? "Deploy" : "Pack";
                string uri = null;
                texs?.SkillIconUris?.TryGetValue(key, out uri);
                ApplyFourStateButton(_m3AbilityBtn, active: false, available: true, hlBg, hlBorder,
                    _themeBinder.TryGetCachedTexture(uri), 76f, 12, textCol, iconPadX: 3f, iconPadY: 3f);
                _m3AbilityBtn.CornerTag.style.display = (_activeTheme?.Layout?.ShowTabHotkeyBadge ?? true) ? DisplayStyle.Flex : DisplayStyle.None;
                _m3AbilityBtn.HoverTitle = string.Format(CultureInfo.InvariantCulture, deployTargetIsStruct ? lbls.DeployTitle : lbls.PackTitle, "F");
                _m3AbilityBtn.HoverBody = string.Format(CultureInfo.InvariantCulture, lbls.DeployDesc, "F");
            }
            else
            {
                var emptySlotTex = _themeBinder.TryGetCachedTexture(texs?.EmptySlotUri);
                ApplyWell(_m3AbilityBtn.Root, emptySlotTex, disBg, borderCol * 0.75f);
                _m3AbilityBtn.Icon.style.display = DisplayStyle.None;
                _m3AbilityBtn.FallbackLabel.style.display = DisplayStyle.None;
                _m3AbilityBtn.CornerTag.style.display = DisplayStyle.None;
                _m3AbilityBtn.HoverTitle = string.Format(CultureInfo.InvariantCulture, lbls.NoAbilityTitle, "F");
                _m3AbilityBtn.HoverBody = lbls.NoAbilityDesc;
            }

            // 4. Portrait / Faction Emblem
            if (!isMixed)
            {
                string pUri = !string.IsNullOrEmpty(primary.Spec.PortraitUri) ? primary.Spec.PortraitUri : primary.Spec.IconUri;
                var pTex = _themeBinder.TryGetCachedTexture(pUri);
                _m3PortraitImg.style.left = 2f;
                _m3PortraitImg.style.top = 2f;
                _m3PortraitImg.style.width = 157f;
                _m3PortraitImg.style.height = 136f;
                UiThemeBinder.ApplyImage(_m3PortraitImg, pTex, ScaleMode.ScaleAndCrop, Color.white);
            }
            else
            {
                var emblemTex = _themeBinder.TryGetCachedTexture(texs?.FactionEmblemUri);
                _m3PortraitImg.style.left = 8f;
                _m3PortraitImg.style.top = 8f;
                _m3PortraitImg.style.width = 145f;
                _m3PortraitImg.style.height = 124f;
                UiThemeBinder.ApplyImage(_m3PortraitImg, emblemTex, ScaleMode.ScaleToFit, Color.white);
            }
        }

        private void SyncM4Live()
        {
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            Color cardBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.14f, 0.16f, 0.20f), cols.CardBgAlpha);
            Color borderCol = _themeBinder.ParseColor(cols.BorderHex, Color.gray);
            Color accentCol = _themeBinder.ParseColor(cols.AccentHex, new Color(0.85f, 0.20f, 0.16f));
            Color fundsCol = _themeBinder.ParseColor(cols.FundsTextHex, new Color(1f, 0.90f, 0.48f));
            Color stanceBg = _themeBinder.ParseColor(cols.StanceActiveBgHex, new Color(0.78f, 0.24f, 0.12f), 0.96f);
            Color stanceBorder = _themeBinder.ParseColor(cols.StanceActiveBorderHex, new Color(1f, 0.90f, 0.50f));
            Color textCol = _themeBinder.ParseColor(cols.TextHex, Color.white);

            float cmdPad = Mathf.Clamp(_activeTheme?.Layout?.CommandIconPaddingPx ?? 4f, 1f, 12f);
            for (int i = 0; i < _m4LeftBtns.Count && i < M4LeftCommands.Length; i++)
            {
                var item = M4LeftCommands[i];
                bool act = item.Key == "AttackMove" && _input != null && _input.IsAttackMoveArmed;
                ApplyFourStateButton(_m4LeftBtns[i], act, available: true,
                    act ? accentCol : cardBg, act ? fundsCol : borderCol,
                    ResolveAuxOrSkillTex(item.Key), 32f, 11, textCol, iconPadX: cmdPad + 1f, iconPadY: Math.Max(1f, cmdPad - 1f));
            }

            string curStance = _input?.ActiveStanceTag ?? "Default";
            for (int i = 0; i < _m4RightBtns.Count && i < M4RightStances.Length; i++)
            {
                var st = M4RightStances[i];
                bool act = string.Equals(curStance, st.StanceTag, StringComparison.OrdinalIgnoreCase);
                ApplyFourStateButton(_m4RightBtns[i], act, available: true,
                    act ? stanceBg : cardBg, act ? stanceBorder : borderCol,
                    ResolveAuxOrSkillTex(st.Key), 32f, 11, textCol, iconPadX: cmdPad, iconPadY: Math.Max(1f, cmdPad - 2f));
            }
        }

        private void SyncPauseModalButtons()
        {
            if (!_pauseMenuOpen) return;
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            Color cardBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.14f, 0.16f, 0.20f), cols.CardBgAlpha);
            Color accentCol = _themeBinder.ParseColor(cols.AccentHex, new Color(0.85f, 0.20f, 0.16f));
            Color borderCol = _themeBinder.ParseColor(cols.BorderHex, Color.gray);
            Color textCol = _themeBinder.ParseColor(cols.TextHex, Color.white);

            for (int i = 0; i < _modalButtons.Count; i++)
            {
                bool hl = i == 0;
                ApplyFourStateButton(_modalButtons[i], hl, available: true,
                    hl ? Color.Lerp(cardBg, accentCol, 0.45f) : cardBg,
                    hl ? accentCol : borderCol,
                    iconTex: null, 40f, 13, textCol);
            }
        }

        private Texture2D ResolveAuxOrSkillTex(string key)
        {
            var texs = _activeTheme?.Textures;
            string uri = null;
            if (texs?.AuxButtonUris != null && texs.AuxButtonUris.TryGetValue(key, out uri) && !string.IsNullOrEmpty(uri))
                return _themeBinder.TryGetCachedTexture(uri);
            if (texs?.SkillIconUris != null && texs.SkillIconUris.TryGetValue(key, out uri) && !string.IsNullOrEmpty(uri))
                return _themeBinder.TryGetCachedTexture(uri);
            return null;
        }

        private void SyncTooltipAndToast()
        {
            if (_input != null && !string.IsNullOrWhiteSpace(_input.LastAckStatus) && !string.Equals(_input.LastAckStatus, "就绪", StringComparison.Ordinal))
            {
                _statusToastLabel.style.display = DisplayStyle.Flex;
                _statusToastLabel.text = _input.LastAckStatus;
                _statusToastLabel.style.color = _input.LastAckIsError
                    ? new Color(1f, 0.44f, 0.38f, 1f)
                    : new Color(0.95f, 0.96f, 0.98f, 1f);
            }
            else
            {
                _statusToastLabel.style.display = DisplayStyle.None;
            }

            if (string.IsNullOrEmpty(_hoverTitle) || _pauseMenuOpen || _hoveredElement == null)
            {
                _tooltipPanel.style.display = DisplayStyle.None;
                return;
            }

            _tooltipPanel.style.display = DisplayStyle.Flex;
            _tooltipTitle.text = _hoverTitle;
            _tooltipBody.text = _hoverBody ?? string.Empty;

            Rect wb = _hoveredElement.worldBound;
            if (_hoverFromBottomBar)
            {
                _tooltipPanel.style.right = StyleKeyword.Auto;
                _tooltipPanel.style.top = StyleKeyword.Auto;
                _tooltipPanel.style.left = Mathf.Clamp(wb.xMin, 10f, Math.Max(10f, _root.resolvedStyle.width - 310f - SidebarWidth - 16f));
                _tooltipPanel.style.bottom = M4Height + 12f;
            }
            else
            {
                _tooltipPanel.style.left = StyleKeyword.Auto;
                _tooltipPanel.style.bottom = StyleKeyword.Auto;
                _tooltipPanel.style.right = _activeM1Width + 12f;
                float rootH = _root.resolvedStyle.height > 100f ? _root.resolvedStyle.height : 1080f;
                _tooltipPanel.style.top = Mathf.Clamp(wb.yMin, 10f, Math.Max(10f, rootH - 130f));
            }
        }

        private void HandleToolModeChanged(StructureToolMode mode)
        {
            // Zero permanent Z/X/C HUD clutter: tool feedback is pure cursor swap + transient bottom-left toast on hotkey press!
            ApplyToolCursor(mode);
        }

        private void ApplyToolCursor(StructureToolMode mode)
        {
            var texSpec = _activeTheme?.Textures;
            string cursorUri = mode switch
            {
                StructureToolMode.Sell => texSpec?.CursorSellUri,
                StructureToolMode.Power => texSpec?.CursorPowerUri,
                StructureToolMode.Repair => texSpec?.CursorRepairUri,
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(cursorUri) && _assets != null)
            {
                var cursorTex = _assets.TryLoadCursorTexture(cursorUri);
                if (cursorTex != null)
                {
                    UnityEngine.Cursor.SetCursor(cursorTex, new Vector2(cursorTex.width * 0.5f, cursorTex.height * 0.5f), CursorMode.Auto);
                    return;
                }
            }
            UnityEngine.Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
        }

        private Color EvaluateHpColor(float ratio)
        {
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            Color hpHigh = _themeBinder.ParseColor(cols.HpHighHex, new Color(0.18f, 0.88f, 0.32f));
            Color hpMid = _themeBinder.ParseColor(cols.HpMidHex, new Color(0.96f, 0.78f, 0.18f));
            Color hpLow = _themeBinder.ParseColor(cols.HpLowHex, new Color(0.92f, 0.21f, 0.18f));
            ratio = Mathf.Clamp01(ratio);
            return ratio >= 0.5f
                ? Color.Lerp(hpMid, hpHigh, (ratio - 0.5f) * 2f)
                : Color.Lerp(hpLow, hpMid, ratio * 2f);
        }

        private int CountQueuedAndProgress(string defId, out float headProgress)
        {
            headProgress = 1f;
            int total = 0;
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
                        if (first && total == 0 && item.TotalSec > 0.01f)
                        {
                            headProgress = Mathf.Clamp01(1f - item.RemainingSec / item.TotalSec);
                        }
                        total++;
                    }
                    first = false;
                }
            }
            return total;
        }

        private void SyncMarqueeBox()
        {
            if (_marqueeBox == null || _input == null || _root.panel == null) return;
            if (!_input.IsBoxDragging)
            {
                _marqueeBox.style.display = DisplayStyle.None;
                return;
            }

            Vector2 a = RuntimePanelUtils.ScreenToPanel(_root.panel, new Vector2(_input.DragStartScreen.x, Screen.height - _input.DragStartScreen.y));
            Vector2 b = RuntimePanelUtils.ScreenToPanel(_root.panel, new Vector2(_input.DragCurrentScreen.x, Screen.height - _input.DragCurrentScreen.y));
            _marqueeBox.style.display = DisplayStyle.Flex;
            _marqueeBox.style.left = Mathf.Min(a.x, b.x);
            _marqueeBox.style.top = Mathf.Min(a.y, b.y);
            _marqueeBox.style.width = Mathf.Abs(b.x - a.x);
            _marqueeBox.style.height = Mathf.Abs(b.y - a.y);
        }

        private void SyncWorldStatusPills()
        {
            if (_worldBadgesLayer == null || _root.panel == null || _camController?.Camera == null) return;
            var cam = _camController.Camera;
            var ents = _world.Entities;
            var statusIcons = _activeTheme?.Textures?.WorldStatusIconUris;
            float alpha = _boot != null ? Mathf.Clamp01(_boot.InterpolationAlpha) : 1f;
            int used = 0;

            for (int i = 0; i < ents.Count; i++)
            {
                var e = ents[i];
                if (!e.IsAlive || e.OwnerSeatId != _seat.SeatId) continue;
                bool showPrimary = _world.ShouldShowPrimaryBadge(e);
                bool showOffline = e.IsStructure && e.IsPowerDisabled;
                bool showRepair = e.IsStructure && e.IsRepairing;
                if (!showPrimary && !showOffline && !showRepair) continue;

                var prev = new Vector3(e.PrevPosition.X, e.PrevPosition.Y, e.PrevPosition.Z);
                var cur = new Vector3(e.Position.X, e.Position.Y, e.Position.Z);
                float anchorY = e.IsStructure ? 6.4f : 4.4f;
                Vector3 worldAnchor = Vector3.Lerp(prev, cur, alpha) + new Vector3(0f, anchorY, 0f);
                if (cam.WorldToScreenPoint(worldAnchor).z <= 0f) continue;

                string statusKey = showOffline ? "PowerOffline" : (showRepair ? "Repairing" : "Primary");
                Texture2D iconTex = null;
                if (statusIcons != null && statusIcons.TryGetValue(statusKey, out var iconUri) && !string.IsNullOrEmpty(iconUri))
                {
                    iconTex = _themeBinder?.TryGetCachedTexture(iconUri);
                }

                var slot = AcquireWorldBadge(used++);
                Vector2 panelPt = RuntimePanelUtils.CameraTransformWorldToPanel(_root.panel, worldAnchor, cam);

                if (iconTex != null)
                {
                    // Crisp extensible icon positioned cleanly above overhead health bar (zero overlap!)
                    const float iconSize = 22f;
                    slot.Root.style.width = iconSize;
                    slot.Root.style.height = iconSize;
                    slot.Root.style.backgroundColor = Color.clear;
                    UiThemeBinder.SetBorder(slot.Root, 0f, Color.clear);
                    UiThemeBinder.ApplyImage(slot.Icon, iconTex, ScaleMode.ScaleToFit, Color.white);
                    slot.FallbackLabel.style.display = DisplayStyle.None;
                    slot.Root.style.left = panelPt.x - iconSize * 0.5f;
                    slot.Root.style.top = panelPt.y - iconSize - 10f;
                }
                else
                {
                    var lbls = ActiveLabels;
                    string text = showOffline ? lbls.WorldOfflineText : (showRepair ? lbls.WorldRepairText : lbls.WorldPrimaryText);
                    Color border = showOffline
                        ? new Color(0.30f, 0.72f, 1f, 0.95f)
                        : (showRepair ? new Color(0.30f, 0.96f, 0.45f, 0.95f) : new Color(1f, 0.85f, 0.25f, 0.95f));
                    slot.Root.style.width = 46f;
                    slot.Root.style.height = 18f;
                    slot.Root.style.backgroundColor = new Color(0.05f, 0.06f, 0.09f, 0.86f);
                    UiThemeBinder.SetBorder(slot.Root, 1f, border);
                    slot.Icon.style.display = DisplayStyle.None;
                    slot.FallbackLabel.style.display = DisplayStyle.Flex;
                    slot.FallbackLabel.text = text;
                    slot.FallbackLabel.style.color = border;
                    slot.Root.style.left = panelPt.x - 23f;
                    slot.Root.style.top = panelPt.y - 26f;
                }

                slot.Root.style.display = DisplayStyle.Flex;
            }

            for (int i = used; i < _worldBadgePool.Count; i++)
            {
                _worldBadgePool[i].Root.style.display = DisplayStyle.None;
            }
        }

        private WorldBadgeSlot AcquireWorldBadge(int index)
        {
            while (_worldBadgePool.Count <= index)
            {
                var root = new VisualElement { pickingMode = PickingMode.Ignore };
                root.style.position = Position.Absolute;

                var icon = new Image { pickingMode = PickingMode.Ignore };
                icon.style.position = Position.Absolute;
                icon.style.left = 0;
                icon.style.right = 0;
                icon.style.top = 0;
                icon.style.bottom = 0;
                root.Add(icon);

                var lbl = new Label("") { pickingMode = PickingMode.Ignore };
                lbl.style.position = Position.Absolute;
                lbl.style.left = 0;
                lbl.style.right = 0;
                lbl.style.top = 0;
                lbl.style.bottom = 0;
                lbl.style.fontSize = 10;
                lbl.style.unityFontStyleAndWeight = FontStyle.Bold;
                lbl.style.unityTextAlign = TextAnchor.MiddleCenter;
                root.Add(lbl);

                _worldBadgesLayer.Add(root);
                _worldBadgePool.Add(new WorldBadgeSlot { Root = root, Icon = icon, FallbackLabel = lbl });
            }
            return _worldBadgePool[index];
        }

        private static bool MatchesTab(EntitySpec spec, ProductionTabSpec tab)
        {
            if (tab.EntityCategories != null && tab.EntityCategories.Count > 0)
            {
                bool catOk = false;
                for (int i = 0; i < tab.EntityCategories.Count; i++)
                {
                    if (string.Equals(spec.Category, tab.EntityCategories[i], StringComparison.OrdinalIgnoreCase))
                    {
                        catOk = true;
                        break;
                    }
                }
                if (!catOk) return false;
            }

            if (tab.RequiredTags != null)
            {
                for (int i = 0; i < tab.RequiredTags.Count; i++)
                {
                    if (!SimulationWorld.HasEntityTag(spec, tab.RequiredTags[i])) return false;
                }
            }

            if (tab.ExcludedTags != null)
            {
                for (int i = 0; i < tab.ExcludedTags.Count; i++)
                {
                    if (SimulationWorld.HasEntityTag(spec, tab.ExcludedTags[i])) return false;
                }
            }
            return true;
        }

        private void OnDestroy()
        {
            Unbind();
        }
    }
}
