# CNC_V0 系统架构与核心机制详解（v2）

本文档详细说明 `CNC_V0` 重构后的 9 程序集无环分层边界、外部数据管线、纯 C# 参数化地图引擎、模块化 20Hz 权威仿真内核、URP 渲染与真树实例化管线、零 `OnGUI` Unity 6 `UI Toolkit` HUD 架构以及对称式 AI 桥接协议。

---

## 1. 模块分层与 9 程序集无环依赖拓扑

整个引擎严格划分为 **9 个单向无环程序集**。底层四大程序集（`Core`、`MapData`、`Simulation`、`AgentBridge`）均开启 `noEngineReferences: true`，在编译器层面彻底阻断仿真核心对 `UnityEngine` 的任何引用；表现层拆分为 `Cnc.Rendering`（3D/输入/HUD 契约）与 `Cnc.UI`（纯 `UI Toolkit` HUD 实现），彻底杜绝双向耦合。

```mermaid
flowchart TD
    Core["Cnc.Core\n(纯 C# · 沙箱 PackFS / 拆分 Specs / 深合并 / 递归 Schema / HotReloadBus)"]
    MapData["Cnc.MapData\n(纯 C# · ParametricMapSynthesizer / TerrainHeightGrid / NavStaticGrid / Topology)"]
    Sim["Cnc.Simulation\n(纯 C# · SimulationWorld 协调器 + Commands / Seats / 5 大 Systems + 零 GC 二叉堆 A*)"]
    Agent["Cnc.AgentBridge\n(纯 C# · AgentCommanderSession / JSONL / 严格交替轮次 LLM & TCP 通道)"]
    Render["Cnc.Rendering\n(Unity URP · 异步去重 AssetProvider / MaterialPool / 多子网格真树 Instancer / IBattlefieldHud)"]
    UI["Cnc.UI\n(Unity 6 UI Toolkit · CncHudController / 296px 大雷达 / Vector 蒙版 / GPU 实例化血条)"]
    LookDev["Cnc.LookDev\n(Unity UI Toolkit · BattlefieldAgentBinder / F1 调优测试面板)"]
    Editor["Cnc.Editor\n(Editor · CncProjectSetup / CncEditorMenu / ContentPacksBuildPostprocessor)"]

    Core --> MapData
    Core --> Sim
    MapData --> Sim
    Core --> Agent
    MapData --> Agent
    Sim --> Agent
    Core --> Render
    MapData --> Render
    Sim --> Render
    Core --> UI
    MapData --> UI
    Sim --> UI
    Render --> UI
    Agent --> LookDev
    Render --> LookDev
    Render --> Editor
    LookDev --> Editor
```

### 各程序集核心职责
| 程序集 | `noEngineReferences` | 关键类型 | 设计边界 |
| :--- | :---: | :--- | :--- |
| **`Cnc.Core`** | `true` | `PackFileSystem`, `JObjectDeepMerger`, `SchemaValidator`, `Specs/*` (`SimulationSpecs`, `KeybindingsSpec`, `PresentationSpecs`, `UiThemeSpecs`), `ContentDatabase`, `FrozenRegistry<T>`, `DisposableScope`, `HotReloadBus` | 严格沙箱路径校验（防盘符/UNC/穿越）、64 层 JSON 深度封顶、按优先级深合并与 16 层单亲继承、O(1) 冻结注册表、支持重命名与溢出恢复的文件热重载总线 |
| **`Cnc.MapData`** | `true` | `MapPackageLoader`, `ParametricMapSynthesizer`, `TerrainHeightGrid`, `NavStaticGrid`, `TacticalTopologyAnalyzer`, `MapSpecs` | 纯 C# 参数化地形/海湾/河流/堤道/浅滩/树林/Splat 合成；双线性 16-bit 高度采样；16-bit `NavCellFlags` 静态导航网；`A1..H8` 扇区与战略区拓扑 |
| **`Cnc.Simulation`** | `true` | `SimulationWorld`, `MatchInitializer`, `SeatRuntime`, `SeatCommandProcessor`, `ProductionSystem`, `HarvesterSystem`, `StructureOperationsSystem`, `LocomotionCrushSystem`, `CombatBallisticsSystem`, `GridPathfinder`, `SeatFogOfWar`, `TacticalReflexExecutor` | 20Hz（50ms/tick）权威仿真内核；按职责拆解为 5 大独立系统 + 命令校验器 + 席位状态；`[ThreadStatic]` 二叉堆零 GC A*；完整 `Z/X/C` 建筑操作闭环 |
| **`Cnc.AgentBridge`** | `true` | `AgentCommanderSession`, `TacticalStreamProtocol`, `LoopbackTacticalChannel`, `TcpJsonlStreamChannel`, `OpenAiCompatibleStreamChannel`, `MatchBlackboxRecorder` | 桥接 `IPlayerSeat` 至本地/TCP/LLM；`MATCH_INIT` 折叠进系统提示词以严格保证 `user/assistant` 交替轮次；仅在 HTTP 200 且解析成功后原子提交对话历史 |
| **`Cnc.Rendering`** | `false` | `BattlefieldBootstrap`, `IBattlefieldHud`, `AssetProvider`, `MaterialPool`, `StyleDirector`, `MapViewAssembler`, `ScatterPoolInstancer`, `EntityViewSync`, `UnitRigDriver`, `DataDrivenFxAndAudioSystem`, `FogOfWarOverlay`, `RtsCameraController`, `HumanInputSeat` | 异步并发去重加载 `.glb`/贴图/音效、100% SRP Batcher 材质池、多子网格真树 GPU Instancing、Unity `Playables` 骨骼驱动、`_bootGeneration` 异步切图屏障、`Z/X/C` 光标工具输入 |
| **`Cnc.UI`** | `false` | `CncHudController`, `RadarMinimapView`, `PowerMeterElement`, `CardProgressVeilElement`, `UiThemeBinder`, `WorldHealthBarBatchRenderer`, `PanelSettingsFactory`, `CncUiBootstrapRegistration` | 100% Unity 6 `UI Toolkit` 实现 `IBattlefieldHud`（零 `OnGUI`）；296×296+ 大雷达、无顶部工具栏、`Painter2D` 矢量进度蒙版、单 DrawCall GPU Instancing 世界血条 |
| **`Cnc.LookDev`** | `false` | `BattlefieldAgentBinder`, `BattlefieldAllInOnePanel` | 挂载 AI 席位并提供零 `OnGUI` `UI Toolkit` `F1` 综合测试/调色差量写回面板 |
| **`Cnc.Editor`** | `false` | `CncProjectSetup`, `CncEditorMenu`, `ContentPacksBuildPostprocessor` | 菜单命令、全部 8 个运行时 Shader 自动注册、独立打包后自动同步外部 `ContentPacks/` |

---

## 2. 外部数据包与单轨参数化地图引擎

### 2.1 三阶段合并校验管线
`ContentDatabase.Load(PackFileSystem, DiagnosticSink)` 依次执行：
1. **沙箱挂载与跨包深合并**：`PackFileSystem` 拒绝任何 `..` 穿越、盘符（`C:`）、UNC（`\\`）或 NUL 字节，解析结果必须位于挂载包根目录内；按 `(priority, folderName)` 升序合并，支持 `$mergeBy` 数组增量补丁与 `$remove`。
2. **单亲 `extends` 展开与 64 层递归校验**：展开上限 16 层并检测循环继承（`CNC-MERGE-CYCLE`），反序列化前做深度封顶递归未知字段审计（`CNC-JSON-UNKNOWN`）。
3. **冻结与全量交叉引用**：冻结为连续数组 `FrozenRegistry<T>`，同时校验全部 `pack://` URI、`defaultDeathFxId`、三阵营科技树及 UI 光标贴图。

### 2.2 纯 C# 参数化地图合成（`ParametricMapSynthesizer`）
当 `map.json` 中 `generator.enabled == true` 时，`MapPackageLoader` 直接在纯 C# 中确定性合成完整地图（无需任何预烘焙 `.bytes` / `.png`）：
- **确定性地貌**：按 `seed` 驱动 Perlin FBM + 山脊噪声，组合 `coast`（海床/沙滩/内陆崖）、`river`（蜿蜒河道 + `causeway` 陆军堤道 + `ford` 浅滩）、`plateaus[]`（有机扭曲多级高地）与 `clearSiteRadiusMeters`（基地出生点与矿区自动削平）。
- **四通道 Splat 与森林腐殖土**：同步在内存中生成 `512×512` RGBA Splat（`R`=草地、`G`=腐殖林地、`B`=河滩/砂土、`A`=高山雪岩）以及逐像素 `ForestFloorDensity` 密度场，直接上传至 `MapViewAssembler` 线性 `Texture2D`。
- **道路与植被联动**：根据 `convoyRoadSplines[]` 与 `forestGroves[]` 自动在 `NavStaticGrid` 印上 `"Road"` 加速地表与 `"ForestCover"` 步兵掩体，并引导 `ScatterPoolInstancer` 在林区按多子网格真实 `.glb` 树木模型（杉树/阔叶树/灌木/蕨类/苔岩）执行视锥剔除 GPU Instancing 渲染。
- **零代码换肤**：仅修改 `map.json` 的 `biomeId` 与 `styleOverrideId` 即可秒级将整张地图在海岸、温带、雪原、荒漠等生态间无损切换。

---

## 3. 模块化 20Hz 权威仿真内核（`SimulationWorld`）

`SimulationWorld.Step(0.05f)` 作为精简协调器，将权威逻辑拆分为高内聚子系统按固定顺序步进：

1. **`SpatialHashGrid.Rebuild`**：`10m` 网格桶复用对象池零 GC 重建。
2. **`TickDynamicSurfaces`**：衰减辐射区/弹坑等临时地表。
3. **`ProductionSystem.Tick`**：推进建筑槽位与工厂队列，遵守低电系数 `lowPowerSpeedMul`（默认 `0.5`）与 `IsPowerDisabled`（断电工厂暂停）；最后一座同类工厂被毁或卖除时自动退还全部在排资金。
4. **`StructureOperationsSystem.Tick`**：驱动 `C` 键激活的持续建筑修理（按 `repairHpPerSec` 与 `repairCostPerHpRatio` 含小数余数精确扣费，满血自动停止）。
5. **`HarvesterSystem.Tick`**：驱动 `MovingToOre -> Harvesting -> ReturningToRefinery -> Unloading` 四态闭环，使用 `UnloadFundsRemainder` 零精度丢失累计资金，自动跳过已断电精炼厂并对不可达矿点施加 1 秒寻路冷却。
6. **`TacticalReflexExecutor.Tick`**：仅接收经 `IsEntityTargetableBySeat` 迷雾+反隐过滤后的可见敌军，依据参数化 `retreatHpRatio` 与姿态标签执行 50ms 局部微操。
7. **`LocomotionCrushSystem.Tick`**：结合零 GC 二叉堆 `GridPathfinder` 与软体分离转向推进单位；海军/两栖单位使用 `GridPathfinder.SampleDomainElevation` 浮于 `Math.Max(groundY, waterY)` 水面绝不沉底；执行经典 C&C 载具碾压。
8. **`TickTerrainHazards`**：每 `0.5s` 查 `damageArmorMatrix` 结算地表持续伤害。
9. **`CombatBallisticsSystem.TickWeapons` & `TickProjectiles`**：
   - 自动索敌与显式 `TargetEntityId` 统一受 `IsEntityTargetableBySeat`（战争迷雾 + 反隐 + 最小/最大射程）约束，目标进入迷雾或隐身后立即清除锁定；已断电防御建筑无法瞄准开火。
   - 统一处理抛物线炮弹、坠机残骸与溅射友伤。
10. **`CleanupDeadEntities` & `RefreshAllSeatFog`**：清理死亡实体、释放占格并基于 Bresenham 高地视线遮挡刷新全席位战争迷雾。

### 建筑操作命令闭环（`SeatCommandProcessor`）
- **`SellStructure` (`Z`)**：校验归属权与存活建筑 → 按 `cost * sellRefundRatio * hpRatio` 退还资金 → 立即将 `Hp = 0`、移除实体、释放占格、重算电力与迷雾并派发 `StructureSold` 事件。
- **`ToggleStructurePower` (`X`)**：切换 `IsPowerDisabled` → 立即重算席位耗电/发电 → 派发 `StructurePowerToggled` 事件。
- **`ToggleStructureRepair` (`C`)**：切换 `IsRepairing`（满血拒绝开启）→ 由 `StructureOperationsSystem` 逐帧持续回血扣费 → 派发 `StructureRepairToggled` 事件。

---

## 4. URP 渲染、真树实例化与零 `OnGUI` UI Toolkit HUD

1. **异步去重与 SRP Batcher 材质池**：
   - `AssetProvider` 与 `MaterialPool` 对同 URI / 同 `(MatId, HouseSlot, Instanced)` 的并发异步加载执行 `Task` 去重，杜绝首帧重复解码。
   - `ScatterPoolInstancer` 通过 `AssetProvider.LoadInstancedModelPartsAsync` 提取外部 `.glb` 的全部多子网格（如树干 + 双面风摆树叶），搭配 `CNC/PropInstancedPbr`（支持 `Cull [_Cull]`、`VFACE` 背面法线翻转及阴影同步风摆）实现高密度真实森林的极低 DrawCall 渲染。
   - `RtsCameraController` 在 Play 模式运行时克隆 `UniversalRenderPipelineAsset`，彻底避免修改磁盘上的 `CNC_URP_Asset.asset`；`UnitRigDriver` 全面迁移至 Unity `Playables API`。
2. **零 `OnGUI` Unity 6 `UI Toolkit` HUD（`Cnc.UI`）**：
   - **大雷达优先**：移除雷达顶部 4 个工具按钮，默认 `sidebarWidthPx = 316`、`radarSizePx = 296`，顶部仅保留紧凑资金条与 `Z/X/C` 状态指示徽章。
   - **全参数化生产栏**：直接读取 `global_rules.json` 的 `productionTabs[]` 与 `keybindings.json` 动态构建页签，使用 `CardProgressVeilElement`（`Painter2D` 矢量扇形/垂直扫描）绘制零锯齿建造遮罩。
   - **GPU Instanced 世界血条（`WorldHealthBarBatchRenderer`）**：单次 `Graphics.DrawMeshInstanced` 渲染所有单位与建筑的 3D 血条与选中高亮底框，仅对 `[主要]`/`[断电]`/`[修理]` 特殊状态复用轻量 UI Toolkit 标签池。
   - **零 `OnGUI` `F1` 调优面板（`Cnc.LookDev`）**：使用独立 `sortingOrder = 20` 的 `UIDocument` 与 `RuntimePanelUtils.ScreenToPanel` 精确指针拦截，彻底不阻挡战场点击。

---

## 5. AI 指挥官双向 JSONL 战术流协议（`Cnc.AgentBridge`）

所有交互封装于单行 JSONL `TacticalStreamEnvelope`：
- **引擎 → AI**：`MATCH_INIT`（开局 1 次，在 `OpenAiCompatibleStreamChannel` 中自动折叠进 `system` 上下文避免连续双 `user` 触发 HTTP 400）、`HEARTBEAT_DIGEST`（默认 `4.0s`）、`URGENT_EVENT`（遇袭零延迟推送）、`LENS_RESPONSE`（同时支持 `zoneId` 与纯 `sector` 如 `"D4"` 中心坐标解析）、`COMMAND_ACK`。
- **AI → 引擎**：`LENS_REQUEST`、`TACTICAL_INTENT`（含 `thoughtSummary` 与权威校验 `SeatCommand[]`，LLM 通道自动剥离 Markdown 代码块并仅在解析成功后原子写入历史轮次）。
