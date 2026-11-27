using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Cnc.AgentBridge;
using Cnc.Core;
using Cnc.Rendering;
using Cnc.Simulation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace Cnc.LookDev
{
    /// <summary>
    /// Zero-OnGUI Unity 6 UI Toolkit Testing &amp; LookDev Control Panel attached to Battlefield.unity.
    /// Provides live parametric map switching, style preset / ACES / lighting / readability sliders
    /// with Delta JSON writeback, UI theme live switching, mechanics sandboxing, and AI stream inspection.
    /// </summary>
    [RequireComponent(typeof(BattlefieldBootstrap))]
    public sealed class BattlefieldAllInOnePanel : MonoBehaviour
    {
        private sealed class SliderBinding
        {
            public string Label;
            public Label ValueLabel;
            public Slider Slider;
            public Func<float> Getter;
            public Action<float> Setter;
        }

        private BattlefieldBootstrap _boot;
        private BattlefieldAgentBinder _agentBinder;

        private GameObject _uiGo;
        private PanelSettings _panelSettings;
        private UIDocument _uiDoc;
        private VisualElement _root;
        private Button _collapsedBtn;
        private VisualElement _drawer;
        private Button _fowBtn;
        private Label _statusLabel;

        private readonly Button[] _tabButtons = new Button[3];
        private readonly VisualElement[] _tabBodies = new VisualElement[3];
        private int _activeTab;
        private bool _panelVisible;
        private Key _toggleKey = Key.F1;

        // Tab 0 (Style & Map) dynamic widgets
        private Label _styleStatsLabel;
        private Label _cameraStatsLabel;
        private Label _currentMapLabel;
        private VisualElement _mapButtonsContainer;
        private VisualElement _styleButtonsContainer;
        private Label _uiThemeHeaderLabel;
        private VisualElement _uiThemeButtonsContainer;
        private readonly List<SliderBinding> _sliderBindings = new List<SliderBinding>(12);

        // Tab 1 (Mechanics) dynamic widgets
        private Label _simStatsLabel;

        // Tab 2 (AI Stream) dynamic widgets
        private Label _aiStatsLabel;
        private Label _aiThoughtsLabel;
        private Label _eventFeedLabel;

        private float _sunElev = 48f;
        private float _sunAzim = 38f;
        private float _sunInt = 2.4f;
        private float _exposure = 0.15f;
        private float _contrast = 12f;
        private float _saturation = 4f;
        private float _temp = 3f;
        private float _terrainSat = 0.88f;
        private float _unitSat = 1.05f;
        private float _unitRim = 0.11f;
        private float _cloudStrength = 0.22f;

        private float _uiRefreshAccum;
        private string _status = "测试面板已就绪（按 F1 展开 / 收起）";
        private readonly List<string> _eventFeed = new List<string>(32);
        private readonly Dictionary<string, string> _mapDisplayNameCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Color BgDrawer = new Color(0.06f, 0.08f, 0.12f, 0.94f);
        private static readonly Color BgCard = new Color(0.11f, 0.14f, 0.20f, 0.92f);
        private static readonly Color BgButton = new Color(0.16f, 0.21f, 0.29f, 0.96f);
        private static readonly Color BgButtonActive = new Color(0.20f, 0.45f, 0.78f, 0.98f);
        private static readonly Color BorderSubtle = new Color(0.32f, 0.42f, 0.56f, 0.65f);
        private static readonly Color TextPrimary = new Color(0.94f, 0.96f, 0.99f, 1f);
        private static readonly Color TextMuted = new Color(0.72f, 0.79f, 0.88f, 1f);

        private void OnEnable()
        {
            _boot = GetComponent<BattlefieldBootstrap>();
            _agentBinder = GetComponent<BattlefieldAgentBinder>();
            if (_boot != null)
            {
                _boot.OnMatchBooted += HandleMatchBooted;
            }

            EnsureUiBuilt();
            CncInputReader.RegisterUiPointerPredicate("BattlefieldAllInOnePanel", IsScreenPointOverPanel);
        }

        private void OnDisable()
        {
            CncInputReader.UnregisterUiPointerPredicate("BattlefieldAllInOnePanel");
            if (_boot != null)
            {
                _boot.OnMatchBooted -= HandleMatchBooted;
            }
        }

        private void OnDestroy()
        {
            CncInputReader.UnregisterUiPointerPredicate("BattlefieldAllInOnePanel");
            if (_uiGo != null)
            {
                UnityObjectReleaser.Release(_uiGo);
                _uiGo = null;
            }
            if (_panelSettings != null)
            {
                UnityObjectReleaser.Release(_panelSettings);
                _panelSettings = null;
            }
        }

        private void HandleMatchBooted(SimulationWorld world, IPlayerSeat aiSeat)
        {
            EnsureUiBuilt();
            RefreshToggleHotkey();
            SyncSlidersFromActiveStyle();
            _mapDisplayNameCache.Clear();
            RebuildDynamicCatalogButtons();
            AddFeed($"对局已加载：{world.Map.Spec.DisplayName} | 实体数={world.Entities.Count}");
            SetStatus($"已加载地图：{world.Map.Spec.DisplayName}");
            RefreshLiveLabels();
        }

        private void RefreshToggleHotkey()
        {
            _toggleKey = Key.F1;
            var bindings = _boot?.Database?.Keybindings?.Bindings;
            if (bindings != null &&
                bindings.TryGetValue("ToggleLookDev", out var keyName) &&
                CncInputReader.TryParseKey(keyName, out var parsed))
            {
                _toggleKey = parsed;
            }
            if (_collapsedBtn != null)
            {
                _collapsedBtn.text = $"测试与画面调优 ({_toggleKey})";
            }
        }

        private void Update()
        {
            if (_boot == null || _boot.World == null) return;

            if (CncInputReader.WasKeyPressed(_toggleKey))
            {
                SetPanelVisible(!_panelVisible);
            }

            if (!_panelVisible) return;

            _uiRefreshAccum += Time.unscaledDeltaTime;
            if (_uiRefreshAccum >= 0.15f)
            {
                _uiRefreshAccum = 0f;
                RefreshLiveLabels();
            }
        }

        private bool IsScreenPointOverPanel(Vector2 screenPos)
        {
            if (_root == null || _root.panel == null) return false;
            Vector2 flipped = new Vector2(screenPos.x, Screen.height - screenPos.y);
            Vector2 panelPos = RuntimePanelUtils.ScreenToPanel(_root.panel, flipped);
            var picked = _root.panel.Pick(panelPos);
            return picked != null && picked != _root;
        }

        private void SetPanelVisible(bool visible)
        {
            _panelVisible = visible;
            if (_collapsedBtn != null)
            {
                _collapsedBtn.style.display = _panelVisible ? DisplayStyle.None : DisplayStyle.Flex;
            }
            if (_drawer != null)
            {
                _drawer.style.display = _panelVisible ? DisplayStyle.Flex : DisplayStyle.None;
            }
            if (_panelVisible)
            {
                SyncSlidersFromActiveStyle();
                RefreshLiveLabels();
            }
        }

        private void EnsureUiBuilt()
        {
            if (_uiDoc != null && _root != null) return;

            _panelSettings = CncPanelSettingsUtility.CreateRuntimePanelSettings("CNC_LookDevPanelSettings", sortingOrder: 20f);

            _uiGo = new GameObject("CNC_LookDevUiToolkit");
            _uiGo.transform.SetParent(transform, false);
            _uiDoc = _uiGo.AddComponent<UIDocument>();
            _uiDoc.panelSettings = _panelSettings;

            _root = _uiDoc.rootVisualElement;
            _root.pickingMode = PickingMode.Ignore;
            _root.style.position = Position.Absolute;
            _root.style.left = 0;
            _root.style.top = 0;
            _root.style.right = 0;
            _root.style.bottom = 0;

            // Collapsed top-left pill button
            _collapsedBtn = CreateStyledButton($"测试与画面调优 ({_toggleKey})", () => SetPanelVisible(true));
            _collapsedBtn.style.position = Position.Absolute;
            _collapsedBtn.style.left = 14;
            _collapsedBtn.style.top = 14;
            _collapsedBtn.style.width = 188;
            _collapsedBtn.style.height = 32;
            _collapsedBtn.style.fontSize = 12;
            _collapsedBtn.style.unityFontStyleAndWeight = FontStyle.Bold;
            _collapsedBtn.style.backgroundColor = BgDrawer;
            SetBorder(_collapsedBtn, 1.5f, new Color(0.42f, 0.54f, 0.70f, 0.85f), 4f);
            _root.Add(_collapsedBtn);

            // Expanded drawer (bottom=66 keeps bottom-left M4 command bar 100% unobstructed!)
            _drawer = new VisualElement();
            _drawer.style.position = Position.Absolute;
            _drawer.style.left = 14;
            _drawer.style.top = 14;
            _drawer.style.bottom = 66;
            _drawer.style.width = 368;
            _drawer.style.backgroundColor = BgDrawer;
            SetBorder(_drawer, 1f, BorderSubtle, 6f);
            _drawer.style.paddingLeft = 10;
            _drawer.style.paddingRight = 10;
            _drawer.style.paddingTop = 8;
            _drawer.style.paddingBottom = 8;
            _drawer.style.flexDirection = FlexDirection.Column;
            _root.Add(_drawer);

            // Header bar
            var header = CreateRow(marginBottom: 6);
            header.style.justifyContent = Justify.SpaceBetween;
            header.style.alignItems = Align.Center;
            var title = new Label("红警测试与画面调优面板 (F1)");
            title.style.color = TextPrimary;
            title.style.fontSize = 13;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            header.Add(title);

            var closeBtn = CreateStyledButton("收起", () => SetPanelVisible(false));
            closeBtn.style.width = 52;
            closeBtn.style.height = 24;
            header.Add(closeBtn);
            _drawer.Add(header);

            // Global Fog & HotReload bar
            var globalRow = CreateRow(marginBottom: 4);
            _fowBtn = CreateStyledButton("战争迷雾：开", () =>
            {
                if (_boot == null) return;
                _boot.EnforceLocalFogOfWar = !_boot.EnforceLocalFogOfWar;
                SetStatus(_boot.EnforceLocalFogOfWar ? "已开启战争迷雾。" : "已关闭战争迷雾（全图可见）。");
                RefreshLiveLabels();
            });
            _fowBtn.style.flexGrow = 1;
            _fowBtn.style.marginRight = 4;
            globalRow.Add(_fowBtn);

            var reloadBtn = CreateStyledButton("热重载数据包", () =>
            {
                if (_boot == null) return;
                _boot.ForceHotReload();
                RefreshToggleHotkey();
                SyncSlidersFromActiveStyle();
                _mapDisplayNameCache.Clear();
                RebuildDynamicCatalogButtons();
                SetStatus($"已热重载外部数据包（第 {_boot.HotReloadCount} 次）。");
                RefreshLiveLabels();
            });
            reloadBtn.style.width = 108;
            globalRow.Add(reloadBtn);
            _drawer.Add(globalRow);

            // Camera focus bookmarks
            var focusRow = CreateRow(marginBottom: 6);
            var btnHome = CreateStyledButton("视角：我方基地", () => FocusSpawn(0, new Vector3(-26f, 0f, 58f)));
            btnHome.style.flexGrow = 1;
            btnHome.style.marginRight = 4;
            var btnMid = CreateStyledButton("视角：中央阵地", () => _boot?.CameraController?.FocusOn(Vector3.zero));
            btnMid.style.flexGrow = 1;
            btnMid.style.marginRight = 4;
            var btnEnemy = CreateStyledButton("视角：敌方基地", () => FocusSpawn(1, new Vector3(58f, 0f, -26f)));
            btnEnemy.style.flexGrow = 1;
            focusRow.Add(btnHome);
            focusRow.Add(btnMid);
            focusRow.Add(btnEnemy);
            _drawer.Add(focusRow);

            // Tab strip
            var tabRow = CreateRow(marginBottom: 6);
            string[] tabTitles = { "画面 / 地图", "机制测试", "AI 指挥流" };
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                var tb = CreateStyledButton(tabTitles[i], () => SelectTab(idx));
                tb.style.flexGrow = 1;
                if (i < 2) tb.style.marginRight = 4;
                _tabButtons[i] = tb;
                tabRow.Add(tb);
            }
            _drawer.Add(tabRow);

            // Scroll body
            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.style.flexGrow = 1;
            scroll.style.marginBottom = 6;
            _drawer.Add(scroll);

            _tabBodies[0] = BuildStyleLookDevTab();
            _tabBodies[1] = BuildMechanicsTab();
            _tabBodies[2] = BuildAiStreamTab();
            for (int i = 0; i < 3; i++)
            {
                scroll.Add(_tabBodies[i]);
            }

            // Bottom status strip
            _statusLabel = new Label(_status);
            _statusLabel.style.backgroundColor = BgCard;
            _statusLabel.style.color = new Color(0.95f, 0.88f, 0.55f, 1f);
            _statusLabel.style.fontSize = 11;
            _statusLabel.style.whiteSpace = WhiteSpace.Normal;
            _statusLabel.style.paddingLeft = 6;
            _statusLabel.style.paddingRight = 6;
            _statusLabel.style.paddingTop = 5;
            _statusLabel.style.paddingBottom = 5;
            SetBorder(_statusLabel, 1f, BorderSubtle, 4f);
            _drawer.Add(_statusLabel);

            SelectTab(0);
            SetPanelVisible(_panelVisible);
        }

        private VisualElement BuildStyleLookDevTab()
        {
            var root = new VisualElement();

            _styleStatsLabel = CreateInfoLabel("当前光影：— | SRP 材质池：0");
            root.Add(_styleStatsLabel);

            _cameraStatsLabel = CreateSectionHeader("镜头：微透视 26°");
            root.Add(_cameraStatsLabel);

            var camRow = CreateRow(marginBottom: 6);
            var bRa3 = CreateStyledButton("微透视2.5D(默认)", () => _boot?.CameraController?.SetCameraPreset(26f, 0f, 48f, orthographic: false));
            bRa3.style.flexGrow = 1;
            bRa3.style.marginRight = 3;
            var bRa2 = CreateStyledButton("红警2真·正交", () => _boot?.CameraController?.SetCameraPreset(26f, 0f, 48f, orthographic: true));
            bRa2.style.flexGrow = 1;
            bRa2.style.marginRight = 3;
            var b3d = CreateStyledButton("传统3D(42°)", () => _boot?.CameraController?.SetCameraPreset(42f, 0f, 52f, orthographic: false));
            b3d.style.flexGrow = 1;
            camRow.Add(bRa3);
            camRow.Add(bRa2);
            camRow.Add(b3d);
            root.Add(camRow);

            _currentMapLabel = CreateSectionHeader("当前地图：— [参数化外部包]");
            root.Add(_currentMapLabel);
            _mapButtonsContainer = new VisualElement();
            _mapButtonsContainer.style.marginBottom = 6;
            root.Add(_mapButtonsContainer);

            root.Add(CreateSectionHeader("光影与影调预设："));
            _styleButtonsContainer = new VisualElement();
            _styleButtonsContainer.style.marginBottom = 6;
            root.Add(_styleButtonsContainer);

            _uiThemeHeaderLabel = CreateSectionHeader("侧边栏皮肤：默认");
            root.Add(_uiThemeHeaderLabel);
            _uiThemeButtonsContainer = CreateRow(marginBottom: 6);
            _uiThemeButtonsContainer.style.flexWrap = Wrap.Wrap;
            root.Add(_uiThemeButtonsContainer);

            root.Add(CreateSectionHeader("实时光影与可读性微调："));
            _sliderBindings.Clear();
            AddSlider(root, "太阳仰角", 10f, 85f, () => _sunElev, v => _sunElev = v);
            AddSlider(root, "太阳方位角", 0f, 360f, () => _sunAzim, v => _sunAzim = v);
            AddSlider(root, "主光强度", 0.4f, 4.5f, () => _sunInt, v => _sunInt = v);
            AddSlider(root, "ACES 曝光", -1.5f, 1.5f, () => _exposure, v => _exposure = v);
            AddSlider(root, "画面对比度", -30f, 50f, () => _contrast, v => _contrast = v);
            AddSlider(root, "全局饱和度", -40f, 40f, () => _saturation, v => _saturation = v);
            AddSlider(root, "色温冷暖", -30f, 30f, () => _temp, v => _temp = v);
            AddSlider(root, "地表饱和度", 0.4f, 1.3f, () => _terrainSat, v => _terrainSat = v);
            AddSlider(root, "单位饱和度", 0.6f, 1.4f, () => _unitSat, v => _unitSat = v);
            AddSlider(root, "单位轮廓光", 0.0f, 0.35f, () => _unitRim, v => _unitRim = v);
            AddSlider(root, "云影强度", 0.0f, 0.6f, () => _cloudStrength, v => _cloudStrength = v);

            var saveBtn = CreateStyledButton("保存当前调色差量 → 10_hd_override", WriteDeltaStyleToOverridePack);
            saveBtn.style.marginTop = 8;
            saveBtn.style.backgroundColor = new Color(0.16f, 0.42f, 0.28f, 0.96f);
            root.Add(saveBtn);

            return root;
        }

        private VisualElement BuildMechanicsTab()
        {
            var root = new VisualElement();

            root.Add(CreateSectionHeader("1. 单位战斗、碾压与编队防重叠"));
            var bTanks = CreateStyledButton("基地刷 3 辆盟军坦克（测自动散开）", () =>
            {
                var world = _boot?.World;
                if (world == null) return;
                Float3 pos = GetFriendlySpawnAnchor(new Float3(-64f, 0f, -64f));
                for (int i = 0; i < 3; i++)
                {
                    world.SpawnEntity("unit_allied_guardian_tank", 1, pos);
                }
                _boot.CameraController?.FocusOn(new Vector3(pos.X, 0f, pos.Z));
                SetStatus("已在我方基地生成 3 辆重叠坦克，观察空间网格自动散开！");
                AddFeed($"在 ({pos.X:F0}, {pos.Z:F0}) 生成 3 辆盟军坦克");
            });
            bTanks.style.marginBottom = 4;
            root.Add(bTanks);

            var bEnemies = CreateStyledButton("中路刷敌方步兵+坦克（测交火与碾压）", () =>
            {
                var world = _boot?.World;
                if (world == null) return;
                world.SpawnEntity("unit_soviet_conscript", 2, new Float3(-4f, 0f, 0f));
                world.SpawnEntity("unit_soviet_conscript", 2, new Float3(0f, 0f, 3f));
                world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(8f, 0f, 0f));
                world.SpawnEntity("unit_empire_king_oni", 2, new Float3(12f, 0f, -6f));
                _boot.CameraController?.FocusOn(Vector3.zero);
                SetStatus("已在中路刷新敌方测试部队！");
                AddFeed("在中路 (0,0) 刷新敌方测试部队");
            });
            bEnemies.style.marginBottom = 8;
            root.Add(bEnemies);

            root.Add(CreateSectionHeader("2. 地形辐射与坠机残骸溅射"));
            var bRad = CreateStyledButton("中路投放 20 秒辐射区（伤步兵、坦克免疫）", () =>
            {
                var world = _boot?.World;
                if (world == null) return;
                world.AddDynamicSurfaceZone("RadiationZone", new Float2(0f, 0f), radiusMeters: 22f, durationSec: 20f);
                world.SpawnEntity("unit_soviet_conscript", 2, new Float3(0f, 0f, 0f));
                _boot.CameraController?.FocusOn(Vector3.zero);
                SetStatus("已在中路投放 20 秒辐射区（步兵持续掉血，重甲免疫）！");
                AddFeed("在中路投放 20 秒辐射区");
            });
            bRad.style.marginBottom = 4;
            root.Add(bRad);

            var bWreck = CreateStyledButton("中路空投坠落残骸（测友伤溅射）", () =>
            {
                var world = _boot?.World;
                if (world == null) return;
                world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(10f, 0f, 0f));
                world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(12f, 0f, 1f));
                world.SpawnBallisticProjectile(
                    ownerSeatId: 1,
                    weaponId: "wpn_aircraft_wreck_crash",
                    visualModelId: "model_allied_guardian_tank",
                    startPos: new Float3(-6f, 26f, 0f),
                    initialVelocity: new Float3(8.5f, 1.0f, 0f));
                _boot.CameraController?.FocusOn(new Vector3(10f, 0f, 0f));
                SetStatus("已发射翻滚坠落残骸，落点 (10,0) 造成敌我溅射！");
                AddFeed("发射翻滚坠落残骸落向 (10,0)");
            });
            bWreck.style.marginBottom = 4;
            root.Add(bWreck);

            var bWaterTest = CreateStyledButton("海面动态测试：刷海啸两栖舰队 + 落水炮击水柱", () =>
            {
                var world = _boot?.World;
                if (world == null) return;
                bool isGrand = (world.Map?.Spec?.Bounds?.WidthMeters ?? 512f) >= 900f;
                float lakeX = 0f;
                float lakeZ = isGrand ? -188f : -82f;
                for (int i = -1; i <= 1; i++)
                {
                    var u = world.SpawnEntity("unit_empire_tsunami_tank", 1, new Float3(lakeX - 18f, 0f, lakeZ + i * 7f), 90f);
                    if (u != null)
                    {
                        u.Waypoints.Add(new Float3(lakeX + 18f, 0f, lakeZ + i * 7f));
                        u.WaypointIndex = 0;
                    }
                }
                for (int s = 0; s < 3; s++)
                {
                    world.SpawnBallisticProjectile(
                        ownerSeatId: 1,
                        weaponId: "wpn_tank_cannon_120mm",
                        visualModelId: "model_allied_guardian_tank",
                        startPos: new Float3(lakeX - 16f, 18f, lakeZ + (s - 1) * 6f),
                        initialVelocity: new Float3(10.5f, 3.0f, (s - 1) * 1.4f));
                }
                _boot.CameraController?.FocusOn(new Vector3(lakeX, 0f, lakeZ));
                SetStatus("已在深水湖区部署 3 辆巡航两栖海啸坦克与落水炮弹，观察船尾V形尾迹与水柱波纹！");
                AddFeed("在 (0, -82) 湖区触发两栖尾迹与落水波纹测试");
            });
            bWaterTest.style.marginBottom = 8;
            root.Add(bWaterTest);

            root.Add(CreateSectionHeader("3. 采矿经济与 50ms 战术反射"));
            var bEco = CreateStyledButton("基地一键部署精炼厂 + 自动矿车", () =>
            {
                var world = _boot?.World;
                if (world == null) return;
                Float3 anchor = GetFriendlySpawnAnchor(new Float3(-76f, 0f, -72f));
                world.SpawnEntity("struct_allied_conyard", 1, anchor);
                world.SpawnEntity("struct_allied_refinery", 1, new Float3(anchor.X - 10f, 0f, anchor.Z + 18f));
                world.SpawnEntity("unit_allied_harvester", 1, new Float3(anchor.X - 13f, 0f, anchor.Z + 22f));
                _boot.CameraController?.FocusOn(new Vector3(anchor.X - 10f, 0f, anchor.Z + 18f));
                SetStatus("矿车已启动自动采矿返航，注意观察右上资金上涨！");
                AddFeed("在基地旁部署精炼厂与自动矿车");
            });
            bEco.style.marginBottom = 4;
            root.Add(bEco);

            var bKite = CreateStyledButton("将当前选中单位设为【风筝拉扯姿态】", () =>
            {
                var sel = _boot?.HumanInput?.SelectedEntityIds;
                if (sel != null && sel.Count > 0 && _boot.HumanSeat != null)
                {
                    var ack = _boot.HumanSeat.SubmitCommand(new SeatCommand
                    {
                        CommandId = "ui_kite",
                        SeatId = _boot.HumanSeat.SeatId,
                        Kind = SeatCommandKind.SetReflexStance,
                        EntityIds = new List<int>(sel),
                        StanceTag = "KiteAtMaxRange"
                    });
                    SetStatus($"[{ack.Code}] 已将 {sel.Count} 个单位切换为最大射程风筝姿态");
                }
                else
                {
                    SetStatus("请先左键框选至少 1 个己方单位。");
                }
            });
            bKite.style.marginBottom = 8;
            root.Add(bKite);

            _simStatsLabel = CreateInfoLabel("仿真帧：0 | 实体：0 | 弹道：0 | 散布植被：0");
            root.Add(_simStatsLabel);
            return root;
        }

        private VisualElement BuildAiStreamTab()
        {
            var root = new VisualElement();

            _aiStatsLabel = CreateInfoLabel("AI 指挥官会话未绑定。");
            root.Add(_aiStatsLabel);

            var hbBtn = CreateStyledButton("立即推送一次战局摘要（Heartbeat）", () =>
            {
                _agentBinder?.ActiveSession?.SendHeartbeatDigest();
                AddFeed("[发出] 已手动向 AI 席位 2 推送战局心跳摘要。");
                RefreshLiveLabels();
            });
            hbBtn.style.marginBottom = 6;
            root.Add(hbBtn);

            root.Add(CreateSectionHeader("AI 战术思考流："));
            _aiThoughtsLabel = CreateInfoLabel("暂无 AI 思考记录。");
            _aiThoughtsLabel.style.backgroundColor = BgCard;
            _aiThoughtsLabel.style.paddingLeft = 6;
            _aiThoughtsLabel.style.paddingRight = 6;
            _aiThoughtsLabel.style.paddingTop = 4;
            _aiThoughtsLabel.style.paddingBottom = 4;
            _aiThoughtsLabel.style.marginBottom = 6;
            root.Add(_aiThoughtsLabel);

            root.Add(CreateSectionHeader("最近事件记录："));
            _eventFeedLabel = CreateInfoLabel("暂无事件。");
            _eventFeedLabel.style.backgroundColor = BgCard;
            _eventFeedLabel.style.paddingLeft = 6;
            _eventFeedLabel.style.paddingRight = 6;
            _eventFeedLabel.style.paddingTop = 4;
            _eventFeedLabel.style.paddingBottom = 4;
            root.Add(_eventFeedLabel);

            return root;
        }

        private void SelectTab(int index)
        {
            _activeTab = Mathf.Clamp(index, 0, 2);
            for (int i = 0; i < 3; i++)
            {
                if (_tabBodies[i] != null)
                {
                    _tabBodies[i].style.display = (i == _activeTab) ? DisplayStyle.Flex : DisplayStyle.None;
                }
                if (_tabButtons[i] != null)
                {
                    _tabButtons[i].style.backgroundColor = (i == _activeTab) ? BgButtonActive : BgButton;
                }
            }
            RefreshLiveLabels();
        }

        private void RebuildDynamicCatalogButtons()
        {
            if (_mapButtonsContainer == null || _styleButtonsContainer == null || _uiThemeButtonsContainer == null) return;

            // 1. Maps
            _mapButtonsContainer.Clear();
            var fs = _boot?.FileSystem;
            if (fs != null)
            {
                string mapsDir = Path.Combine(fs.RootDirectory, "00_base", "maps");
                if (Directory.Exists(mapsDir))
                {
                    var dirs = Directory.GetDirectories(mapsDir);
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < dirs.Length; i += 2)
                    {
                        var row = CreateRow(marginBottom: 3);
                        for (int j = i; j < i + 2 && j < dirs.Length; j++)
                        {
                            string mapId = Path.GetFileName(dirs[j]);
                            string label = ResolveMapDisplayName(dirs[j], mapId);
                            var btn = CreateStyledButton(label, () =>
                            {
                                SetStatus($"正在切换参数化/外部地图：{label} ...");
                                _ = _boot.BootMatchAsync(mapId);
                            });
                            btn.style.flexGrow = 1;
                            if (j == i && j + 1 < dirs.Length) btn.style.marginRight = 3;
                            row.Add(btn);
                        }
                        _mapButtonsContainer.Add(row);
                    }
                }
            }

            // 2. Styles
            _styleButtonsContainer.Clear();
            var db = _boot?.Database;
            if (db != null)
            {
                for (int i = 0; i < db.Styles.Count; i += 2)
                {
                    var row = CreateRow(marginBottom: 3);
                    for (int j = i; j < i + 2 && j < db.Styles.Count; j++)
                    {
                        var st = db.Styles[j];
                        string styleId = st.Id;
                        string label = string.IsNullOrWhiteSpace(st.DisplayName) ? st.Id : st.DisplayName;
                        var btn = CreateStyledButton(label, () => _ = ApplyPresetAsync(styleId, label));
                        btn.style.flexGrow = 1;
                        if (j == i && j + 1 < db.Styles.Count) btn.style.marginRight = 3;
                        row.Add(btn);
                    }
                    _styleButtonsContainer.Add(row);
                }

                // 3. UI Themes
                _uiThemeButtonsContainer.Clear();
                if (db.UiThemes != null)
                {
                    for (int i = 0; i < db.UiThemes.Count; i++)
                    {
                        var ut = db.UiThemes[i];
                        string themeId = ut.Id;
                        string utLabel = LocalizeUiThemeName(ut);
                        var btn = CreateStyledButton(utLabel, () =>
                        {
                            _boot.Hud?.SetThemeOverride(themeId);
                            SetStatus($"已切换侧边栏皮肤 → {utLabel}");
                            RefreshLiveLabels();
                        });
                        btn.style.flexGrow = 1;
                        btn.style.marginRight = 3;
                        btn.style.marginBottom = 3;
                        _uiThemeButtonsContainer.Add(btn);
                    }
                }
            }
        }

        private void RefreshLiveLabels()
        {
            if (_boot == null || _boot.World == null) return;

            if (_fowBtn != null)
            {
                _fowBtn.text = _boot.EnforceLocalFogOfWar ? "战争迷雾：开" : "战争迷雾：关（全图透视）";
            }

            if (_activeTab == 0)
            {
                string activeStyleName = _boot.StyleDirector?.ActiveStyle?.DisplayName ?? _boot.StyleDirector?.ActiveStyle?.Id ?? "无";
                _styleStatsLabel.text = $"当前光影：{activeStyleName} | SRP 材质池：{_boot.MaterialPool?.PooledUnitMaterialCount ?? 0}";

                string projMode = (_boot.CameraController != null && _boot.CameraController.IsOrthographic)
                    ? "真·正交"
                    : $"微透视 {_boot.CameraController?.FieldOfViewDeg ?? 26f:F0}°";
                _cameraStatsLabel.text = $"镜头：{projMode} | 高度 {_boot.CameraController?.HeightMeters ?? 72f:F0}m | 俯仰 {_boot.CameraController?.PitchDeg ?? 45f:F0}°";

                string curMapName = _boot.World.Map?.Spec?.DisplayName ?? _boot.World.Map?.Spec?.Id ?? "无";
                bool isParam = _boot.World.Map?.Spec?.Generator != null && _boot.World.Map.Spec.Generator.Enabled;
                _currentMapLabel.text = $"当前地图：{curMapName} {(isParam ? "[纯参数合成]" : "[外部数据包]")}";

                string activeThemeLabel = LocalizeUiThemeName(_boot.Hud?.ActiveTheme);
                _uiThemeHeaderLabel.text = $"侧边栏皮肤：{activeThemeLabel}";
            }
            else if (_activeTab == 1)
            {
                var world = _boot.World;
                _simStatsLabel.text = $"仿真帧：{world.WorldTick} | 实体：{world.Entities.Count} | 弹道：{world.Projectiles.Count} | 散布真树/植被：{_boot.MapView?.ScatteredInstanceCount ?? 0}";
            }
            else if (_activeTab == 2)
            {
                var session = _agentBinder?.ActiveSession;
                _aiStatsLabel.text = session != null
                    ? $"AI 通道：{session.ChannelName} | 心跳：{session.HeartbeatsSent} | 指令：{session.CommandsDispatched} | 侦察：{session.LensResponsesSent}"
                    : "AI 指挥官会话未绑定。";

                if (session != null && session.RecentThoughts.Count > 0)
                {
                    _aiThoughtsLabel.text = string.Join("\n", session.RecentThoughts);
                }
                else
                {
                    _aiThoughtsLabel.text = "暂无 AI 思考记录。";
                }

                if (_eventFeed.Count > 0)
                {
                    var rev = new List<string>(_eventFeed.Count);
                    for (int i = _eventFeed.Count - 1; i >= 0; i--) rev.Add(_eventFeed[i]);
                    _eventFeedLabel.text = string.Join("\n", rev);
                }
                else
                {
                    _eventFeedLabel.text = "暂无事件。";
                }
            }
        }

        private void AddSlider(VisualElement parent, string label, float min, float max, Func<float> getter, Action<float> setter)
        {
            var row = CreateRow(marginBottom: 3);
            row.style.alignItems = Align.Center;

            var valueLbl = new Label($"{label}: {getter():F2}");
            valueLbl.style.width = 148;
            valueLbl.style.fontSize = 11;
            valueLbl.style.color = TextMuted;
            row.Add(valueLbl);

            var slider = new Slider(min, max) { value = getter() };
            slider.style.flexGrow = 1;
            slider.RegisterValueChangedCallback(evt =>
            {
                setter(evt.newValue);
                valueLbl.text = $"{label}: {evt.newValue:F2}";
                ApplyLiveOverrides();
            });
            row.Add(slider);
            parent.Add(row);

            _sliderBindings.Add(new SliderBinding
            {
                Label = label,
                ValueLabel = valueLbl,
                Slider = slider,
                Getter = getter,
                Setter = setter
            });
        }

        private void SyncSlidersFromActiveStyle()
        {
            var s = _boot?.StyleDirector?.ActiveStyle;
            if (s == null) return;
            _sunElev = s.Lighting.SunElevationDeg;
            _sunAzim = s.Lighting.SunAzimuthDeg;
            _sunInt = s.Lighting.SunIntensity;
            _exposure = s.ColorGrading.PostExposure;
            _contrast = s.ColorGrading.Contrast;
            _saturation = s.ColorGrading.Saturation;
            _temp = s.ColorGrading.WhiteBalanceTemp;
            _terrainSat = s.Readability.TerrainSaturationMul;
            _unitSat = s.Readability.UnitSaturationMul;
            _unitRim = s.Readability.UnitRimHighlight;
            _cloudStrength = s.Atmosphere.CloudShadowStrength;

            for (int i = 0; i < _sliderBindings.Count; i++)
            {
                var b = _sliderBindings[i];
                float val = b.Getter();
                b.Slider.SetValueWithoutNotify(val);
                b.ValueLabel.text = $"{b.Label}: {val:F2}";
            }
        }

        private void FocusSpawn(int spawnIndex, Vector3 fallback)
        {
            var spawns = _boot?.World?.Map?.Spec?.GameplayAnchors?.SpawnPoints;
            if (spawns != null && spawnIndex >= 0 && spawnIndex < spawns.Count &&
                spawns[spawnIndex].PositionXZ != null && spawns[spawnIndex].PositionXZ.Length >= 2)
            {
                _boot.CameraController?.FocusOn(new Vector3(spawns[spawnIndex].PositionXZ[0], 0f, spawns[spawnIndex].PositionXZ[1]));
                return;
            }
            _boot?.CameraController?.FocusOn(fallback);
        }

        private Float3 GetFriendlySpawnAnchor(Float3 fallback)
        {
            var mainBase = _boot?.World?.GetPrimaryMainBase(1);
            if (mainBase != null)
            {
                return new Float3(mainBase.Position.X + 8f, 0f, mainBase.Position.Z + 8f);
            }
            var spawns = _boot?.World?.Map?.Spec?.GameplayAnchors?.SpawnPoints;
            if (spawns != null && spawns.Count > 0 && spawns[0].PositionXZ != null && spawns[0].PositionXZ.Length >= 2)
            {
                return new Float3(spawns[0].PositionXZ[0], 0f, spawns[0].PositionXZ[1]);
            }
            return fallback;
        }

        private string ResolveMapDisplayName(string mapDirPath, string mapId)
        {
            if (_mapDisplayNameCache.TryGetValue(mapId, out var cached)) return cached;
            string name = mapId;
            try
            {
                string jsonPath = Path.Combine(mapDirPath, "map.json");
                if (File.Exists(jsonPath))
                {
                    var obj = JObject.Parse(File.ReadAllText(jsonPath));
                    string dn = obj["displayName"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(dn)) name = dn;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[CNC-LOOKDEV] Failed to read map displayName for '{mapId}': {ex.Message}");
            }
            _mapDisplayNameCache[mapId] = name;
            return name;
        }

        private static string LocalizeUiThemeName(UiThemeSpec theme)
        {
            if (theme == null) return "默认";
            if (theme.Id.IndexOf("empire", StringComparison.OrdinalIgnoreCase) >= 0) return "帝国瓷金";
            if (theme.Id.IndexOf("allied", StringComparison.OrdinalIgnoreCase) >= 0) return "盟军蓝钢";
            if (theme.Id.IndexOf("soviet", StringComparison.OrdinalIgnoreCase) >= 0) return "苏联重铁";
            return string.IsNullOrWhiteSpace(theme.DisplayName) ? theme.Id : theme.DisplayName;
        }

        private async Task ApplyPresetAsync(string styleId, string displayLabel)
        {
            if (_boot == null) return;
            await _boot.ApplyStyleByIdAsync(styleId);
            SyncSlidersFromActiveStyle();
            SetStatus($"已切换光影预设 → {displayLabel}");
            RefreshLiveLabels();
        }

        private void ApplyLiveOverrides()
        {
            var cur = _boot?.StyleDirector?.ActiveStyle;
            if (cur == null) return;

            var patched = new StyleSpec
            {
                SchemaVersion = cur.SchemaVersion,
                Id = cur.Id,
                Extends = cur.Extends,
                DisplayName = cur.DisplayName,
                Lighting = new StyleLightingSpec
                {
                    SunAzimuthDeg = _sunAzim,
                    SunElevationDeg = _sunElev,
                    NormalizeGroundIrradiance = cur.Lighting.NormalizeGroundIrradiance,
                    SunColorHex = cur.Lighting.SunColorHex,
                    SunIntensity = _sunInt,
                    FillLight1 = cur.Lighting.FillLight1,
                    AmbientSkyHex = cur.Lighting.AmbientSkyHex,
                    AmbientEquatorHex = cur.Lighting.AmbientEquatorHex,
                    AmbientGroundHex = cur.Lighting.AmbientGroundHex,
                    IblIntensity = cur.Lighting.IblIntensity,
                    ShadowStrength = cur.Lighting.ShadowStrength
                },
                ColorGrading = new StyleColorGradingSpec
                {
                    Tonemapper = cur.ColorGrading.Tonemapper,
                    PostExposure = _exposure,
                    Contrast = _contrast,
                    Saturation = _saturation,
                    WhiteBalanceTemp = _temp
                },
                Readability = new StyleReadabilitySpec
                {
                    TerrainSaturationMul = _terrainSat,
                    TerrainLumaClamp = cur.Readability.TerrainLumaClamp,
                    PropSaturationMul = cur.Readability.PropSaturationMul,
                    UnitSaturationMul = _unitSat,
                    HouseColorSaturationMul = cur.Readability.HouseColorSaturationMul,
                    UnitRimHighlight = _unitRim
                },
                Atmosphere = new StyleAtmosphereSpec
                {
                    FogStartMeters = cur.Atmosphere.FogStartMeters,
                    FogEndMeters = cur.Atmosphere.FogEndMeters,
                    FogHeightFalloff = cur.Atmosphere.FogHeightFalloff,
                    FogColorHex = cur.Atmosphere.FogColorHex,
                    CloudShadowTexture = cur.Atmosphere.CloudShadowTexture,
                    CloudShadowScaleMeters = cur.Atmosphere.CloudShadowScaleMeters,
                    CloudShadowStrength = _cloudStrength,
                    CloudShadowVelocity = cur.Atmosphere.CloudShadowVelocity
                }
            };

            _boot.StyleDirector.ApplyStyleImmediate(patched);
        }

        private void WriteDeltaStyleToOverridePack()
        {
            var cur = _boot?.StyleDirector?.ActiveStyle;
            if (cur == null || _boot.FileSystem == null) return;

            string outDir = Path.Combine(_boot.FileSystem.RootDirectory, "10_hd_override", "styles");
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, $"{cur.Id}.style.json");

            var delta = new JObject
            {
                ["schemaVersion"] = 1,
                ["id"] = cur.Id,
                ["lighting"] = new JObject
                {
                    ["sunAzimuthDeg"] = Mathf.Round(_sunAzim * 10f) / 10f,
                    ["sunElevationDeg"] = Mathf.Round(_sunElev * 10f) / 10f,
                    ["sunIntensity"] = Mathf.Round(_sunInt * 100f) / 100f
                },
                ["colorGrading"] = new JObject
                {
                    ["postExposure"] = Mathf.Round(_exposure * 100f) / 100f,
                    ["contrast"] = Mathf.Round(_contrast * 10f) / 10f,
                    ["saturation"] = Mathf.Round(_saturation * 10f) / 10f,
                    ["whiteBalanceTemp"] = Mathf.Round(_temp * 10f) / 10f
                },
                ["readability"] = new JObject
                {
                    ["terrainSaturationMul"] = Mathf.Round(_terrainSat * 100f) / 100f,
                    ["unitSaturationMul"] = Mathf.Round(_unitSat * 100f) / 100f,
                    ["unitRimHighlight"] = Mathf.Round(_unitRim * 1000f) / 1000f
                },
                ["atmosphere"] = new JObject
                {
                    ["cloudShadowStrength"] = Mathf.Round(_cloudStrength * 100f) / 100f
                }
            };

            File.WriteAllText(outPath, delta.ToString(Formatting.Indented));
            SetStatus($"已保存调色差量 → 10_hd_override/styles/{cur.Id}.style.json");
        }

        private void SetStatus(string msg)
        {
            _status = msg;
            if (_statusLabel != null)
            {
                _statusLabel.text = _status;
            }
        }

        private void AddFeed(string msg)
        {
            _eventFeed.Add(msg);
            if (_eventFeed.Count > 24) _eventFeed.RemoveAt(0);
        }

        private static VisualElement CreateRow(float marginBottom = 0f)
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.marginBottom = marginBottom;
            return row;
        }

        private static Button CreateStyledButton(string text, Action onClick)
        {
            var btn = new Button(onClick) { text = text };
            btn.style.height = 26;
            btn.style.fontSize = 11;
            btn.style.color = TextPrimary;
            btn.style.backgroundColor = BgButton;
            btn.style.paddingLeft = 6;
            btn.style.paddingRight = 6;
            btn.style.paddingTop = 2;
            btn.style.paddingBottom = 2;
            SetBorder(btn, 1f, BorderSubtle, 4f);
            return btn;
        }

        private static Label CreateSectionHeader(string text)
        {
            var lbl = new Label(text);
            lbl.style.backgroundColor = BgCard;
            lbl.style.color = TextPrimary;
            lbl.style.fontSize = 11;
            lbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            lbl.style.paddingLeft = 6;
            lbl.style.paddingRight = 6;
            lbl.style.paddingTop = 4;
            lbl.style.paddingBottom = 4;
            lbl.style.marginTop = 2;
            lbl.style.marginBottom = 4;
            SetBorder(lbl, 1f, BorderSubtle, 3f);
            return lbl;
        }

        private static Label CreateInfoLabel(string text)
        {
            var lbl = new Label(text);
            lbl.style.color = TextMuted;
            lbl.style.fontSize = 11;
            lbl.style.whiteSpace = WhiteSpace.Normal;
            lbl.style.marginBottom = 4;
            return lbl;
        }

        private static void SetBorder(VisualElement el, float width, Color color, float radius)
        {
            el.style.borderTopWidth = width;
            el.style.borderBottomWidth = width;
            el.style.borderLeftWidth = width;
            el.style.borderRightWidth = width;
            el.style.borderTopColor = color;
            el.style.borderBottomColor = color;
            el.style.borderLeftColor = color;
            el.style.borderRightColor = color;
            el.style.borderTopLeftRadius = radius;
            el.style.borderTopRightRadius = radius;
            el.style.borderBottomLeftRadius = radius;
            el.style.borderBottomRightRadius = radius;
        }
    }
}
