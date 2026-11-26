using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.Rendering;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    /// <summary>
    /// Modular, zero-OnGUI Unity 6 UI Toolkit HUD implementing IBattlefieldHud:
    /// - Enlarged Radar (296x296+ by default) with ZERO top tool buttons (replaced by Z/X/C hotkeys &amp; compact status badge)
    /// - External *.uitheme.json styling &amp; hot-reloadable skins
    /// - External global_rules.json dynamic productionTabs[] + keybindings.json hotkeys
    /// - Anti-aliased vector CardProgressVeilElement radial/vertical sweeps
    /// - GPU-instanced WorldHealthBarBatchRenderer + lightweight UI Toolkit world status pills ([主要]/[断电]/[修理])
    /// - Selection marquee box &amp; Pause Modal (restarting the active map cleanly!)
    /// </summary>
    public sealed class CncHudController : MonoBehaviour, IBattlefieldHud
    {
        private sealed class CardSlotView
        {
            public VisualElement Root;
            public VisualElement Icon;
            public CardProgressVeilElement Veil;
            public Label TitleLabel;
            public Label CostLabel;
            public Label BadgeLabel;
            public string BoundDefId;
        }

        private BattlefieldBootstrap _boot;
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private HumanInputSeat _input;
        private RtsCameraController _camController;
        private AssetProvider _assets;
        private DisposableScope _scope;

        private UIDocument _uiDoc;
        private UiThemeBinder _themeBinder;
        private UiThemeSpec _activeTheme;
        private string _themeOverrideId;
        private WorldHealthBarBatchRenderer _healthBarRenderer;

        // Top-level UI Toolkit hierarchy
        private VisualElement _root;
        private VisualElement _sidebarColumn;
        private VisualElement _m1RadarPanel;
        private RadarMinimapView _radarView;
        private Label _fundsLabel;
        private Label _toolModeBadge;
        private VisualElement _m2ProductionPanel;
        private PowerMeterElement _powerMeter;
        private VisualElement _tabStrip;
        private VisualElement _cardGrid;
        private VisualElement _m3SelectionPanel;
        private Label _selTitleLabel;
        private Label _selDetailLabel;
        private VisualElement _selActionsRow;
        private VisualElement _stanceRow;
        private VisualElement _marqueeBox;
        private VisualElement _worldBadgesLayer;
        private VisualElement _tooltipPanel;
        private Label _tooltipTitle;
        private Label _tooltipBody;
        private VisualElement _pauseModalOverlay;
        private Label _statusToastLabel;

        private readonly List<Button> _tabButtons = new List<Button>(6);
        private readonly List<ProductionTabSpec> _tabs = new List<ProductionTabSpec>(6);
        private readonly List<CardSlotView> _cardSlots = new List<CardSlotView>(12);
        private readonly List<List<EntitySpec>> _tabCatalogs = new List<List<EntitySpec>>(6);
        private readonly Dictionary<string, Button> _stanceButtons = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Label> _worldBadgePool = new List<Label>(24);

        private int _activeTabIndex;
        private bool _pauseMenuOpen;
        private string _hoveredDefId;
        private Key _keyFocusHome = Key.Space;
        private Key _keyPause = Key.Escape;
        private Key _keyToggleFog = Key.F9;
        private readonly List<Key> _tabHotkeys = new List<Key>(6);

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
            var hudGo = new GameObject("CNC_UiToolkitHud");
            hudGo.transform.SetParent(transform, false);
            _scope?.Track(hudGo, UnityObjectReleaser.Release);

            _uiDoc = hudGo.AddComponent<UIDocument>();
            _uiDoc.panelSettings = panelSettings;

            _healthBarRenderer = hudGo.AddComponent<WorldHealthBarBatchRenderer>();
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
            _uiDoc = null;
            _root = null;
            _radarView = null;
            _tabButtons.Clear();
            _cardSlots.Clear();
            _stanceButtons.Clear();
            _worldBadgePool.Clear();
            _pauseMenuOpen = false;
            _hoveredDefId = null;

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
            ApplyThemeToAllElements();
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
                _tabs.AddRange(configured);
            }
            else
            {
                _tabs.Add(new ProductionTabSpec { Id = "Buildings", DisplayName = "建筑", HotkeyAction = "TabBuildings", IsStructureTab = true, EntityCategories = new List<string> { "Structure" }, ExcludedTags = new List<string> { "Defense" } });
                _tabs.Add(new ProductionTabSpec { Id = "Defenses", DisplayName = "防御", HotkeyAction = "TabDefenses", IsStructureTab = true, EntityCategories = new List<string> { "Structure" }, RequiredTags = new List<string> { "Defense" } });
                _tabs.Add(new ProductionTabSpec { Id = "Infantry", DisplayName = "步兵", HotkeyAction = "TabInfantry", IsStructureTab = false, EntityCategories = new List<string> { "Infantry" } });
                _tabs.Add(new ProductionTabSpec { Id = "Vehicles", DisplayName = "载具", HotkeyAction = "TabVehicles", IsStructureTab = false, EntityCategories = new List<string> { "Vehicle", "Naval", "Aircraft" } });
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
                    if (SimulationWorld.IsConstructionYard(e)) continue;
                    if (MatchesTab(e, tab)) list.Add(e);
                }
                list.Sort((a, b) => a.Cost.CompareTo(b.Cost));
                _tabCatalogs.Add(list);
            }

            _activeTabIndex = Mathf.Clamp(_activeTabIndex, 0, Math.Max(0, _tabs.Count - 1));
            RebuildTabButtons();
            ApplyThemeToAllElements();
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
            Key[] defaultTabs = { Key.Q, Key.W, Key.E, Key.R, Key.T, Key.Y };
            for (int i = 0; i < _tabs.Count; i++)
            {
                Key fb = i < defaultTabs.Length ? defaultTabs[i] : Key.None;
                _tabHotkeys.Add(ParseBinding(kb, _tabs[i].HotkeyAction, fb));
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

            // World status badges layer (behind panels, zero pointer intercept)
            _worldBadgesLayer = new VisualElement { name = "WorldBadgesLayer", pickingMode = PickingMode.Ignore };
            _worldBadgesLayer.style.position = Position.Absolute;
            _worldBadgesLayer.style.left = 0;
            _worldBadgesLayer.style.right = 0;
            _worldBadgesLayer.style.top = 0;
            _worldBadgesLayer.style.bottom = 0;
            _root.Add(_worldBadgesLayer);

            // Box-select marquee (pure UI Toolkit, zero OnGUI!)
            _marqueeBox = new VisualElement { name = "SelectionMarquee", pickingMode = PickingMode.Ignore };
            _marqueeBox.style.position = Position.Absolute;
            _marqueeBox.style.display = DisplayStyle.None;
            _marqueeBox.style.backgroundColor = new Color(0.28f, 0.78f, 1f, 0.14f);
            UiThemeBinder.SetBorder(_marqueeBox, 1.5f, new Color(0.45f, 0.90f, 1f, 0.92f));
            _root.Add(_marqueeBox);

            // Bottom-left compact status toast
            _statusToastLabel = new Label("就绪") { name = "StatusToast", pickingMode = PickingMode.Ignore };
            _statusToastLabel.style.position = Position.Absolute;
            _statusToastLabel.style.left = 14;
            _statusToastLabel.style.bottom = 14;
            _statusToastLabel.style.paddingLeft = 10;
            _statusToastLabel.style.paddingRight = 10;
            _statusToastLabel.style.paddingTop = 4;
            _statusToastLabel.style.paddingBottom = 4;
            _statusToastLabel.style.backgroundColor = new Color(0.05f, 0.07f, 0.10f, 0.78f);
            _statusToastLabel.style.borderTopLeftRadius = 3;
            _statusToastLabel.style.borderTopRightRadius = 3;
            _statusToastLabel.style.borderBottomLeftRadius = 3;
            _statusToastLabel.style.borderBottomRightRadius = 3;
            _root.Add(_statusToastLabel);

            // Right-docked classic C&C sidebar column
            var lay = _activeTheme?.Layout ?? new UiThemeLayoutSpec();
            int sidebarW = Mathf.Clamp(lay.SidebarWidthPx, 280, 400);
            int radarSz = Mathf.Clamp(lay.RadarSizePx, 220, sidebarW - 14);

            _sidebarColumn = new VisualElement { name = "RightSidebar", pickingMode = PickingMode.Ignore };
            _sidebarColumn.style.position = Position.Absolute;
            _sidebarColumn.style.right = 8;
            _sidebarColumn.style.top = 8;
            _sidebarColumn.style.bottom = 8;
            _sidebarColumn.style.width = sidebarW;
            _sidebarColumn.style.flexDirection = FlexDirection.Column;
            _root.Add(_sidebarColumn);

            // === M1: Enlarged Radar + Funds + Compact Z/X/C Hotkey Indicator (ZERO top buttons!) ===
            _m1RadarPanel = new VisualElement { name = "M1_RadarPanel", pickingMode = PickingMode.Position };
            _m1RadarPanel.style.paddingLeft = 8;
            _m1RadarPanel.style.paddingRight = 8;
            _m1RadarPanel.style.paddingTop = 8;
            _m1RadarPanel.style.paddingBottom = 6;
            _m1RadarPanel.style.marginBottom = 6;
            _m1RadarPanel.style.alignItems = Align.Center;
            _sidebarColumn.Add(_m1RadarPanel);

            _radarView = new RadarMinimapView(_scope);
            _radarView.Root.style.width = radarSz;
            _radarView.Root.style.height = radarSz;
            _radarView.Root.style.marginBottom = 6;
            _m1RadarPanel.Add(_radarView.Root);
            _radarView.Bind(_world, _seat, _input, _camController, _activeTheme);

            var fundsRow = new VisualElement { name = "FundsRow", pickingMode = PickingMode.Ignore };
            fundsRow.style.width = Length.Percent(100);
            fundsRow.style.flexDirection = FlexDirection.Row;
            fundsRow.style.justifyContent = Justify.SpaceBetween;
            fundsRow.style.alignItems = Align.Center;
            _m1RadarPanel.Add(fundsRow);

            _fundsLabel = new Label("$ 5000") { name = "FundsLabel" };
            _fundsLabel.style.paddingLeft = 8;
            _fundsLabel.style.paddingRight = 8;
            _fundsLabel.style.paddingTop = 3;
            _fundsLabel.style.paddingBottom = 3;
            _fundsLabel.style.flexGrow = 1;
            _fundsLabel.style.unityTextAlign = TextAnchor.MiddleLeft;
            fundsRow.Add(_fundsLabel);

            _toolModeBadge = new Label("Z卖 X电 C修") { name = "ToolModeBadge" };
            _toolModeBadge.style.marginLeft = 6;
            _toolModeBadge.style.paddingLeft = 7;
            _toolModeBadge.style.paddingRight = 7;
            _toolModeBadge.style.paddingTop = 3;
            _toolModeBadge.style.paddingBottom = 3;
            _toolModeBadge.style.borderTopLeftRadius = 3;
            _toolModeBadge.style.borderTopRightRadius = 3;
            _toolModeBadge.style.borderBottomLeftRadius = 3;
            _toolModeBadge.style.borderBottomRightRadius = 3;
            _toolModeBadge.style.unityTextAlign = TextAnchor.MiddleCenter;
            fundsRow.Add(_toolModeBadge);

            // === M2: Power Bar + Dynamic Production Tabs + Build Card Grid ===
            _m2ProductionPanel = new VisualElement { name = "M2_ProductionPanel", pickingMode = PickingMode.Position };
            _m2ProductionPanel.style.flexGrow = 1;
            _m2ProductionPanel.style.flexDirection = FlexDirection.Row;
            _m2ProductionPanel.style.paddingLeft = 6;
            _m2ProductionPanel.style.paddingRight = 6;
            _m2ProductionPanel.style.paddingTop = 6;
            _m2ProductionPanel.style.paddingBottom = 6;
            _m2ProductionPanel.style.marginBottom = 6;
            _sidebarColumn.Add(_m2ProductionPanel);

            _powerMeter = new PowerMeterElement { name = "PowerMeter" };
            _powerMeter.style.width = Mathf.Clamp(lay.PowerBarWidthPx, 16, 32);
            _powerMeter.style.height = Length.Percent(100);
            _powerMeter.style.marginRight = 6;
            _m2ProductionPanel.Add(_powerMeter);

            var rightBuildCol = new VisualElement { name = "BuildRightCol", pickingMode = PickingMode.Ignore };
            rightBuildCol.style.flexGrow = 1;
            rightBuildCol.style.flexDirection = FlexDirection.Column;
            _m2ProductionPanel.Add(rightBuildCol);

            _tabStrip = new VisualElement { name = "ProductionTabs", pickingMode = PickingMode.Position };
            _tabStrip.style.flexDirection = FlexDirection.Row;
            _tabStrip.style.height = 30;
            _tabStrip.style.marginBottom = 6;
            rightBuildCol.Add(_tabStrip);

            _cardGrid = new VisualElement { name = "ProductionCardGrid", pickingMode = PickingMode.Position };
            _cardGrid.style.flexDirection = FlexDirection.Row;
            _cardGrid.style.flexWrap = Wrap.Wrap;
            _cardGrid.style.flexGrow = 1;
            _cardGrid.style.alignContent = Align.FlexStart;
            rightBuildCol.Add(_cardGrid);

            int slotCount = Mathf.Clamp(lay.CardCols * lay.CardRows, 6, 16);
            int cardW = Mathf.Clamp(lay.CardWidthPx, 68, 110);
            int cardH = Mathf.Clamp(lay.CardHeightPx, 54, 92);
            int gap = Mathf.Clamp(lay.CardGapPx, 2, 10);

            for (int i = 0; i < slotCount; i++)
            {
                var slot = CreateCardSlot(cardW, cardH, gap);
                _cardSlots.Add(slot);
                _cardGrid.Add(slot.Root);
            }

            // === M3: Selection Detail + Tactical Reflex Stances + Command Row ===
            _m3SelectionPanel = new VisualElement { name = "M3_SelectionPanel", pickingMode = PickingMode.Position };
            _m3SelectionPanel.style.paddingLeft = 8;
            _m3SelectionPanel.style.paddingRight = 8;
            _m3SelectionPanel.style.paddingTop = 6;
            _m3SelectionPanel.style.paddingBottom = 8;
            _m3SelectionPanel.style.minHeight = 148;
            _sidebarColumn.Add(_m3SelectionPanel);

            _selTitleLabel = new Label("未选中目标") { name = "SelectionTitle" };
            _selTitleLabel.style.marginBottom = 2;
            _m3SelectionPanel.Add(_selTitleLabel);

            _selDetailLabel = new Label("框选己方单位或按 Q/W/E/R 建造") { name = "SelectionDetail" };
            _selDetailLabel.style.marginBottom = 6;
            _selDetailLabel.style.whiteSpace = WhiteSpace.Normal;
            _m3SelectionPanel.Add(_selDetailLabel);

            _selActionsRow = new VisualElement { name = "SelectionActionsRow" };
            _selActionsRow.style.flexDirection = FlexDirection.Row;
            _selActionsRow.style.marginBottom = 6;
            _m3SelectionPanel.Add(_selActionsRow);

            AddCommandButton(_selActionsRow, "攻击(A)", () => _input?.ArmAttackMove());
            AddCommandButton(_selActionsRow, "停止(S)", () => _input?.IssueStop());
            AddCommandButton(_selActionsRow, "部署(F)", () => _input?.TriggerActiveAbility());
            AddCommandButton(_selActionsRow, "设为主建", () => _input?.TrySetPrimaryFromSelection());

            _stanceRow = new VisualElement { name = "StanceRow" };
            _stanceRow.style.flexDirection = FlexDirection.Row;
            _stanceRow.style.flexWrap = Wrap.Wrap;
            _m3SelectionPanel.Add(_stanceRow);

            AddStanceButton("Aggressive", "激进");
            AddStanceButton("FocusAntiArmor", "反甲");
            AddStanceButton("KiteAtMaxRange", "风筝");
            AddStanceButton("HarassHarvesters", "袭矿");
            AddStanceButton("RetreatBelowHp", "保命");
            AddStanceButton("Default", "默认");

            // Hover Tooltip (left of sidebar)
            _tooltipPanel = new VisualElement { name = "CardTooltip", pickingMode = PickingMode.Ignore };
            _tooltipPanel.style.position = Position.Absolute;
            _tooltipPanel.style.right = sidebarW + 18;
            _tooltipPanel.style.top = radarSz + 40;
            _tooltipPanel.style.width = 240;
            _tooltipPanel.style.paddingLeft = 10;
            _tooltipPanel.style.paddingRight = 10;
            _tooltipPanel.style.paddingTop = 8;
            _tooltipPanel.style.paddingBottom = 8;
            _tooltipPanel.style.display = DisplayStyle.None;
            _root.Add(_tooltipPanel);

            _tooltipTitle = new Label("") { name = "TooltipTitle" };
            _tooltipBody = new Label("") { name = "TooltipBody" };
            _tooltipBody.style.whiteSpace = WhiteSpace.Normal;
            _tooltipBody.style.marginTop = 4;
            _tooltipPanel.Add(_tooltipTitle);
            _tooltipPanel.Add(_tooltipBody);

            // Esc Pause Modal Overlay
            BuildPauseModal();
        }

        private CardSlotView CreateCardSlot(int widthPx, int heightPx, int gapPx)
        {
            var card = new VisualElement { pickingMode = PickingMode.Position };
            card.style.width = widthPx;
            card.style.height = heightPx;
            card.style.marginRight = gapPx;
            card.style.marginBottom = gapPx;
            card.style.position = Position.Relative;
            card.style.overflow = Overflow.Hidden;
            card.style.justifyContent = Justify.SpaceBetween;

            var icon = new VisualElement { pickingMode = PickingMode.Ignore };
            icon.style.position = Position.Absolute;
            icon.style.left = 2;
            icon.style.right = 2;
            icon.style.top = 2;
            icon.style.bottom = 2;
            card.Add(icon);

            var veil = new CardProgressVeilElement();
            card.Add(veil);

            var title = new Label("") { pickingMode = PickingMode.Ignore };
            title.style.fontSize = 10;
            title.style.unityTextAlign = TextAnchor.UpperLeft;
            title.style.paddingLeft = 3;
            title.style.paddingTop = 2;
            title.style.backgroundColor = new Color(0f, 0f, 0f, 0.55f);
            card.Add(title);

            var bottomRow = new VisualElement { pickingMode = PickingMode.Ignore };
            bottomRow.style.flexDirection = FlexDirection.Row;
            bottomRow.style.justifyContent = Justify.SpaceBetween;
            bottomRow.style.backgroundColor = new Color(0f, 0f, 0f, 0.62f);
            bottomRow.style.paddingLeft = 3;
            bottomRow.style.paddingRight = 3;
            card.Add(bottomRow);

            var cost = new Label("") { pickingMode = PickingMode.Ignore };
            cost.style.fontSize = 10;
            bottomRow.Add(cost);

            var badge = new Label("") { pickingMode = PickingMode.Ignore };
            badge.style.fontSize = 11;
            badge.style.unityFontStyleAndWeight = FontStyle.Bold;
            bottomRow.Add(badge);

            var slot = new CardSlotView
            {
                Root = card,
                Icon = icon,
                Veil = veil,
                TitleLabel = title,
                CostLabel = cost,
                BadgeLabel = badge
            };

            card.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (string.IsNullOrEmpty(slot.BoundDefId)) return;
                if (evt.button == 0) OnCardLeftClick(slot.BoundDefId);
                else if (evt.button == 1) _input?.SubmitCancelProduction(slot.BoundDefId);
                evt.StopPropagation();
            });
            card.RegisterCallback<PointerEnterEvent>(_ => { _hoveredDefId = slot.BoundDefId; });
            card.RegisterCallback<PointerLeaveEvent>(_ => { if (_hoveredDefId == slot.BoundDefId) _hoveredDefId = null; });
            return slot;
        }

        private void AddCommandButton(VisualElement parent, string text, Action onClick)
        {
            var btn = new Button(onClick) { text = text };
            btn.style.flexGrow = 1;
            btn.style.height = 24;
            btn.style.fontSize = 11;
            btn.style.marginRight = 3;
            btn.style.paddingLeft = 2;
            btn.style.paddingRight = 2;
            parent.Add(btn);
        }

        private void AddStanceButton(string stanceTag, string label)
        {
            var btn = new Button(() => _input?.SetReflexStanceForSelected(stanceTag)) { text = label };
            btn.style.height = 22;
            btn.style.fontSize = 10;
            btn.style.marginRight = 3;
            btn.style.marginBottom = 3;
            btn.style.paddingLeft = 6;
            btn.style.paddingRight = 6;
            _stanceRow.Add(btn);
            _stanceButtons[stanceTag] = btn;
        }

        private void RebuildTabButtons()
        {
            if (_tabStrip == null) return;
            _tabStrip.Clear();
            _tabButtons.Clear();

            for (int i = 0; i < _tabs.Count; i++)
            {
                int idx = i;
                string keyHint = i < _tabHotkeys.Count && _tabHotkeys[i] != Key.None ? _tabHotkeys[i].ToString() : string.Empty;
                string txt = string.IsNullOrEmpty(keyHint) ? _tabs[i].DisplayName : $"{_tabs[i].DisplayName}({keyHint})";
                var btn = new Button(() => SelectTab(idx)) { text = txt };
                btn.style.flexGrow = 1;
                btn.style.fontSize = 11;
                btn.style.marginRight = 2;
                btn.style.paddingLeft = 2;
                btn.style.paddingRight = 2;
                _tabStrip.Add(btn);
                _tabButtons.Add(btn);
            }
        }

        private void SelectTab(int index)
        {
            if (index < 0 || index >= _tabs.Count) return;
            _activeTabIndex = index;
            // Classic RA2 convenience: pressing Q selects/focuses MCV if no Construction Yard is deployed yet
            if (index == 0 && _world != null && _seat != null && _world.GetPrimaryConstructionYard(_seat.SeatId) == null)
            {
                var mcv = _world.GetPrimaryMcv(_seat.SeatId);
                if (mcv != null) _input?.SelectSingleEntity(mcv.EntityId);
            }
            UpdateTabHighlights();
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

            var modal = new VisualElement { name = "PauseModalBox", pickingMode = PickingMode.Position };
            modal.style.width = 320;
            modal.style.paddingLeft = 20;
            modal.style.paddingRight = 20;
            modal.style.paddingTop = 18;
            modal.style.paddingBottom = 18;
            modal.style.alignItems = Align.Stretch;
            _themeBinder?.ApplyPanelStyle(modal, _activeTheme?.Textures?.ModalFrameUri);
            _pauseModalOverlay.Add(modal);

            var title = new Label("战局暂停 (Esc)") { style = { fontSize = 18, unityFontStyleAndWeight = FontStyle.Bold, unityTextAlign = TextAnchor.MiddleCenter, marginBottom = 14 } };
            title.style.color = Color.white;
            modal.Add(title);

            modal.Add(CreateModalButton("继续战斗", TogglePauseMenu));
            modal.Add(CreateModalButton("重新开始当前地图", () =>
            {
                TogglePauseMenu();
                if (_boot != null) _ = _boot.RestartCurrentMatchAsync();
            }));
            modal.Add(CreateModalButton("切换战争迷雾 (F9)", () =>
            {
                if (_boot != null) _boot.EnforceLocalFogOfWar = !_boot.EnforceLocalFogOfWar;
            }));
            modal.Add(CreateModalButton("退出游戏", () =>
            {
                Time.timeScale = 1f;
                Application.Quit();
            }));
        }

        private static Button CreateModalButton(string label, Action onClick)
        {
            var b = new Button(onClick) { text = label };
            b.style.height = 34;
            b.style.marginBottom = 8;
            b.style.fontSize = 13;
            return b;
        }

        private void ApplyThemeToAllElements()
        {
            if (_root == null || _themeBinder == null || _activeTheme == null) return;
            var cols = _activeTheme.Colors ?? new UiThemeColorsSpec();
            var typo = _activeTheme.Typography ?? new UiThemeTypographySpec();
            var tex = _activeTheme.Textures ?? new UiThemeTexturesSpec();

            _themeBinder.ApplyPanelStyle(_m1RadarPanel, tex.M1PanelBgUri);
            _themeBinder.ApplyPanelStyle(_m2ProductionPanel, tex.M2PanelBgUri);
            _themeBinder.ApplyPanelStyle(_m3SelectionPanel, tex.M3PanelBgUri);
            _themeBinder.ApplyPanelStyle(_tooltipPanel, tex.TooltipFrameUri, isInstrument: true);

            Color textCol = _themeBinder.ParseColor(cols.TextHex, Color.white);
            Color mutedCol = _themeBinder.ParseColor(cols.MutedTextHex, Color.gray);
            Color fundsCol = _themeBinder.ParseColor(cols.FundsTextHex, new Color(1f, 0.86f, 0.3f));

            _themeBinder.ApplyFont(_fundsLabel, numeric: true, typo.FundsFontSize, typo.FundsBold, fundsCol);
            _fundsLabel.style.backgroundColor = _themeBinder.ParseColor(cols.InstrumentBgHex, new Color(0.04f, 0.05f, 0.07f), cols.InstrumentBgAlpha);
            _themeBinder.ApplyFont(_selTitleLabel, numeric: false, typo.HeaderFontSize, typo.HeaderBold, textCol);
            _themeBinder.ApplyFont(_selDetailLabel, numeric: false, typo.TooltipFontSize, false, mutedCol);
            _themeBinder.ApplyFont(_tooltipTitle, numeric: false, typo.HeaderFontSize, true, fundsCol);
            _themeBinder.ApplyFont(_tooltipBody, numeric: false, typo.TooltipFontSize, false, textCol);
            _themeBinder.ApplyFont(_statusToastLabel, numeric: false, 12, false, textCol);

            _radarView?.SetTheme(_activeTheme);
            _healthBarRenderer?.ApplyTheme(_activeTheme);
            UpdateTabHighlights();
        }

        private void UpdateTabHighlights()
        {
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            Color activeBg = _themeBinder.ParseColor(cols.AccentHex, new Color(0.22f, 0.56f, 0.96f), 0.95f);
            Color normalBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.14f, 0.17f, 0.22f), 0.92f);
            Color border = _themeBinder.ParseColor(cols.BorderHex, Color.gray);
            Color hlBorder = _themeBinder.ParseColor(cols.ButtonHighlightBorderHex, new Color(1f, 0.88f, 0.35f));

            for (int i = 0; i < _tabButtons.Count; i++)
            {
                bool active = i == _activeTabIndex;
                _tabButtons[i].style.backgroundColor = active ? activeBg : normalBg;
                _tabButtons[i].style.color = Color.white;
                UiThemeBinder.SetBorder(_tabButtons[i], active ? 1.5f : 1f, active ? hlBorder : border);
            }
        }

        private void HandleToolModeChanged(StructureToolMode mode)
        {
            if (_toolModeBadge != null)
            {
                switch (mode)
                {
                    case StructureToolMode.Sell:
                        _toolModeBadge.text = "[Z 卖除中]";
                        _toolModeBadge.style.backgroundColor = new Color(0.85f, 0.52f, 0.08f, 0.96f);
                        _toolModeBadge.style.color = Color.white;
                        break;
                    case StructureToolMode.Power:
                        _toolModeBadge.text = "[X 断电中]";
                        _toolModeBadge.style.backgroundColor = new Color(0.15f, 0.52f, 0.88f, 0.96f);
                        _toolModeBadge.style.color = Color.white;
                        break;
                    case StructureToolMode.Repair:
                        _toolModeBadge.text = "[C 修理中]";
                        _toolModeBadge.style.backgroundColor = new Color(0.16f, 0.72f, 0.30f, 0.96f);
                        _toolModeBadge.style.color = Color.white;
                        break;
                    default:
                        _toolModeBadge.text = "Z卖 X电 C修";
                        _toolModeBadge.style.backgroundColor = new Color(0.10f, 0.13f, 0.18f, 0.88f);
                        _toolModeBadge.style.color = new Color(0.75f, 0.82f, 0.90f, 1f);
                        break;
                }
            }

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
                    Vector2 hotspot = new Vector2(cursorTex.width * 0.5f, cursorTex.height * 0.5f);
                    UnityEngine.Cursor.SetCursor(cursorTex, hotspot, CursorMode.Auto);
                    return;
                }
            }

            UnityEngine.Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
        }

        private void Update()
        {
            if (_world == null || _seat == null || _root == null) return;

            HandleGlobalHotkeys();
            _radarView?.TickRefresh(_boot != null && _boot.EnforceLocalFogOfWar);
            SyncHudData();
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
            if (CncInputReader.WasKeyPressed(_keyFocusHome))
            {
                var mainBase = _world.GetPrimaryMainBase(_seat.SeatId);
                if (mainBase != null)
                {
                    _camController?.FocusOn(new Vector3(mainBase.Position.X, 0f, mainBase.Position.Z));
                }
            }

            for (int i = 0; i < _tabHotkeys.Count; i++)
            {
                if (_tabHotkeys[i] != Key.None && CncInputReader.WasKeyPressed(_tabHotkeys[i]))
                {
                    SelectTab(i);
                    break;
                }
            }
        }

        private void SyncHudData()
        {
            var obs = _input?.CachedObservation;
            var econ = obs?.Economy;
            if (econ != null)
            {
                _fundsLabel.text = $"$ {econ.Funds:N0}";
                _powerMeter?.SetData(econ.PowerProduced, econ.PowerConsumed, _activeTheme);
            }

            if (_input != null)
            {
                _statusToastLabel.text = _input.LastAckStatus;
                _statusToastLabel.style.color = _input.LastAckIsError
                    ? new Color(1f, 0.42f, 0.38f, 1f)
                    : new Color(0.92f, 0.96f, 1f, 1f);
            }

            SyncProductionCards(econ?.Funds ?? 0);
            SyncSelectionPanel();
            SyncTooltip();
        }

        private void SyncProductionCards(int currentFunds)
        {
            var catalog = (_activeTabIndex >= 0 && _activeTabIndex < _tabCatalogs.Count) ? _tabCatalogs[_activeTabIndex] : null;
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            var sweepMode = CardProgressVeilElement.ParseMode(_activeTheme?.CardOverlay?.ProgressMode);
            Color veilCol = _themeBinder.ParseColor(cols.ProgressVeilHex, new Color(0.05f, 0.06f, 0.08f), cols.ProgressVeilAlpha);
            Color edgeCol = _themeBinder.ParseColor(cols.ProgressEdgeGlowHex, new Color(1f, 0.89f, 0.50f), cols.ProgressEdgeGlowAlpha);
            Color cardBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.13f, 0.16f, 0.22f), cols.CardBgAlpha);
            Color cardDisBg = _themeBinder.ParseColor(cols.CardDisabledBgHex, new Color(0.08f, 0.09f, 0.11f), cols.CardDisabledBgAlpha);
            Color borderCol = _themeBinder.ParseColor(cols.BorderHex, Color.gray);
            Color readyBorder = _themeBinder.ParseColor(cols.ButtonHighlightBorderHex, new Color(1f, 0.88f, 0.35f));

            bool hasHub = _world.GetPrimaryConstructionYard(_seat.SeatId) != null;

            for (int i = 0; i < _cardSlots.Count; i++)
            {
                var slot = _cardSlots[i];
                if (catalog == null || i >= catalog.Count)
                {
                    slot.BoundDefId = null;
                    slot.Root.style.visibility = Visibility.Hidden;
                    continue;
                }

                var spec = catalog[i];
                slot.Root.style.visibility = Visibility.Visible;
                if (!string.Equals(slot.BoundDefId, spec.Id, StringComparison.OrdinalIgnoreCase))
                {
                    slot.BoundDefId = spec.Id;
                    slot.Icon.style.backgroundImage = StyleKeyword.None;
                    if (!string.IsNullOrWhiteSpace(spec.IconUri))
                    {
                        _ = _themeBinder.ApplyTextureAsync(slot.Icon, spec.IconUri);
                    }
                }

                bool isStruct = string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                bool prereqOk = _world.SeatHasPrerequisites(_seat.SeatId, spec.Prerequisites) && (!isStruct || hasHub);
                bool affordable = currentFunds >= spec.Cost;

                float progress = 1f;
                string badgeText = string.Empty;
                bool isReady = false;

                if (isStruct)
                {
                    var buildSlot = _world.GetStructureBuildSlot(_seat.SeatId, SimulationWorld.IsDefenseStructure(spec));
                    if (buildSlot.HasActive && string.Equals(buildSlot.DefId, spec.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        progress = buildSlot.Progress;
                        isReady = buildSlot.IsReady;
                        badgeText = isReady ? "就绪" : $"{Mathf.RoundToInt(progress * 100f)}%";
                    }
                }
                else
                {
                    int queued = CountQueuedAndProgress(spec.Id, out float headProgress);
                    if (queued > 0)
                    {
                        progress = headProgress;
                        badgeText = $"×{queued}";
                    }
                }

                slot.TitleLabel.text = string.IsNullOrEmpty(spec.DisplayName) ? spec.Id : spec.DisplayName;
                slot.TitleLabel.style.color = prereqOk ? Color.white : new Color(0.55f, 0.58f, 0.62f, 1f);
                slot.CostLabel.text = $"${spec.Cost}";
                slot.CostLabel.style.color = affordable ? new Color(1f, 0.88f, 0.36f, 1f) : new Color(1f, 0.35f, 0.32f, 1f);
                slot.BadgeLabel.text = badgeText;
                slot.BadgeLabel.style.color = isReady ? new Color(0.32f, 1f, 0.45f, 1f) : new Color(1f, 0.90f, 0.35f, 1f);

                slot.Root.style.backgroundColor = prereqOk ? cardBg : cardDisBg;
                slot.Icon.style.unityBackgroundImageTintColor = prereqOk ? Color.white : new Color(0.45f, 0.45f, 0.48f, 0.65f);
                UiThemeBinder.SetBorder(slot.Root, isReady ? 2f : 1f, isReady ? readyBorder : borderCol);
                slot.Veil.SetState(progress, sweepMode, veilCol, edgeCol);
            }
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

        private void SyncSelectionPanel()
        {
            var sel = _input?.SelectedEntityIds;
            if (sel == null || sel.Count == 0)
            {
                _selTitleLabel.text = "未选中目标";
                _selDetailLabel.text = "框选单位/建筑 | Z卖除 X断电 C修理 | 空格回基地";
            }
            else if (sel.Count == 1 && _world.TryGetEntity(sel[0], out var ent) && ent.IsAlive)
            {
                string flags = string.Empty;
                if (ent.IsPowerDisabled) flags += " [已断电]";
                if (ent.IsRepairing) flags += " [修理中]";
                if (_world.IsPrimaryBuilding(ent)) flags += " [主要]";
                _selTitleLabel.text = $"{ent.Spec.DisplayName}{flags}";
                _selDetailLabel.text = $"生命：{Mathf.CeilToInt(ent.Hp)}/{Mathf.CeilToInt(ent.MaxHp)} | 护甲：{ent.Spec.ArmorType} | 姿态：{ent.ReflexStance}";
            }
            else
            {
                _selTitleLabel.text = $"已选中 {sel.Count} 个单位";
                _selDetailLabel.text = $"当前姿态：{_input.ActiveStanceTag} | A 攻击移动 | S 停止 | Ctrl+右键 强制开火";
            }

            string curStance = _input?.ActiveStanceTag ?? "Default";
            var cols = _activeTheme?.Colors ?? new UiThemeColorsSpec();
            Color activeStanceBg = _themeBinder.ParseColor(cols.StanceActiveBgHex, new Color(0.22f, 0.56f, 0.96f), 0.95f);
            Color normalBg = _themeBinder.ParseColor(cols.CardBgHex, new Color(0.14f, 0.17f, 0.22f), 0.92f);

            foreach (var kv in _stanceButtons)
            {
                bool active = string.Equals(kv.Key, curStance, StringComparison.OrdinalIgnoreCase);
                kv.Value.style.backgroundColor = active ? activeStanceBg : normalBg;
                kv.Value.style.color = Color.white;
            }
        }

        private void SyncTooltip()
        {
            if (string.IsNullOrEmpty(_hoveredDefId) || !_world.Database.Entities.TryGetById(_hoveredDefId, out var spec))
            {
                _tooltipPanel.style.display = DisplayStyle.None;
                return;
            }
            _tooltipPanel.style.display = DisplayStyle.Flex;
            _tooltipTitle.text = $"{spec.DisplayName}  (${spec.Cost} | {spec.BuildTimeSec:F0}s)";
            string pwr = spec.PowerDelta != 0 ? $"电力：{(spec.PowerDelta > 0 ? "+" : "")}{spec.PowerDelta}\n" : string.Empty;
            string hint = spec.AiCard?.AiUsageHint ?? string.Empty;
            _tooltipBody.text = $"{pwr}生命：{spec.MaxHp:F0} | 护甲：{spec.ArmorType}\n{hint}";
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
                Vector3 worldAnchor = Vector3.Lerp(prev, cur, alpha) + new Vector3(0f, 6.4f, 0f);
                if (cam.WorldToScreenPoint(worldAnchor).z <= 0f) continue;

                string text = showOffline ? "断电" : (showRepair ? "修理中" : "主要");
                Color border = showOffline
                    ? new Color(0.30f, 0.72f, 1f, 0.95f)
                    : (showRepair ? new Color(0.30f, 0.96f, 0.45f, 0.95f) : new Color(1f, 0.85f, 0.25f, 0.95f));

                var lbl = AcquireWorldBadge(used++);
                lbl.text = text;
                lbl.style.color = border;
                UiThemeBinder.SetBorder(lbl, 1f, border);

                Vector2 panelPt = RuntimePanelUtils.CameraTransformWorldToPanel(_root.panel, worldAnchor, cam);
                lbl.style.left = panelPt.x - 24f;
                lbl.style.top = panelPt.y - 10f;
                lbl.style.display = DisplayStyle.Flex;
            }

            for (int i = used; i < _worldBadgePool.Count; i++)
            {
                _worldBadgePool[i].style.display = DisplayStyle.None;
            }
        }

        private Label AcquireWorldBadge(int index)
        {
            while (_worldBadgePool.Count <= index)
            {
                var lbl = new Label("") { pickingMode = PickingMode.Ignore };
                lbl.style.position = Position.Absolute;
                lbl.style.width = 48;
                lbl.style.height = 18;
                lbl.style.fontSize = 10;
                lbl.style.unityFontStyleAndWeight = FontStyle.Bold;
                lbl.style.unityTextAlign = TextAnchor.MiddleCenter;
                lbl.style.backgroundColor = new Color(0.05f, 0.06f, 0.09f, 0.84f);
                lbl.style.borderTopLeftRadius = 2;
                lbl.style.borderTopRightRadius = 2;
                lbl.style.borderBottomLeftRadius = 2;
                lbl.style.borderBottomRightRadius = 2;
                _worldBadgesLayer.Add(lbl);
                _worldBadgePool.Add(lbl);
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
