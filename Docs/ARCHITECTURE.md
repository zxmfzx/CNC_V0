# CNC_V0 系统架构与核心机制详解

本文档详细说明 `CNC_V0` 第一版引擎的模块边界、数据加载管线、20Hz 权威仿真内核、URP 渲染系统、经典 RTS 侧边栏 UI 框架与对称式 AI 桥接协议。

---

## 1. 模块分层与程序集依赖架构

整个引擎划分为 7 个运行时/编辑器程序集与 1 个测试程序集。底层四大程序集（`Core`、`MapData`、`Simulation`、`AgentBridge`）均开启 `noEngineReferences: true`，从编译器层面杜绝仿真逻辑耦合任何 `UnityEngine` 或渲染 API。

```mermaid
flowchart TD
    Core["Cnc.Core\n(纯 C# · PackFileSystem / Merger / Schema / FrozenRegistry / HotReloadBus)"]
    MapData["Cnc.MapData\n(纯 C# · TerrainHeightGrid / NavStaticGrid / TacticalTopology)"]
    Sim["Cnc.Simulation\n(纯 C# · 20Hz SimulationWorld / SpatialHash / Pathfinder / FogOfWar / Reflex)"]
    Agent["Cnc.AgentBridge\n(纯 C# · AgentCommanderSession / JSONL Protocol / TCP & OpenAI Channels)"]
    Render["Cnc.Rendering\n(Unity URP · AssetProvider / MaterialPool / MapViewAssembler / EntityViewSync / CncClassicSidebar)"]
    LookDev["Cnc.LookDev\n(Unity · BattlefieldAgentBinder / BattlefieldAllInOnePanel)"]
    Editor["Cnc.Editor\n(Editor · CncProjectSetup / ContentPacksBuildPostprocessor)"]

    Core --> MapData
    Core --> Sim
    MapData --> Sim
    Core --> Agent
    MapData --> Agent
    Sim --> Agent
    Core --> Render
    MapData --> Render
    Sim --> Render
    Agent --> LookDev
    Render --> LookDev
    LookDev --> Editor
```

### 各程序集核心职责
| 程序集 | `noEngineReferences` | 关键类型 | 设计边界 |
| :--- | :---: | :--- | :--- |
| **`Cnc.Core`** | `true` | `PackFileSystem`, `JObjectDeepMerger`, `SchemaValidator`, `ContentSpecs`, `ContentDatabase`, `FrozenRegistry<T>`, `DisposableScope`, `HotReloadBus`, `MainThreadChannel<T>`, `DiagnosticSink` | 外部资源虚拟挂载、JSON 覆盖合并、v1 Schema 严格校验、不可变 `DefHandle<T>` O(1) 注册表、无锁跨线程投递与确定性析构容器 |
| **`Cnc.MapData`** | `true` | `MapPackageLoader`, `TerrainHeightGrid`, `NavStaticGrid`, `TacticalTopologyAnalyzer`, `MapSpecs` | 双线性 16-bit 高度采样、四档水深分类、静态寻路与建筑占格网格、`A1..H8` 扇区与命名战略区拓扑解析 |
| **`Cnc.Simulation`** | `true` | `SimulationWorld`, `SimEntity`, `SimProjectile`, `SpatialHashGrid`, `GridPathfinder`, `CombatRuleLookup`, `SeatFogOfWar`, `TacticalReflexExecutor`, `IPlayerSeat` | 20Hz（50ms/tick）权威 RTS 仿真内核，向人类与 AI 暴露完全一致的 `IPlayerSeat` 接口 |
| **`Cnc.AgentBridge`** | `true` | `AgentCommanderSession`, `TacticalStreamProtocol`, `LoopbackTacticalChannel`, `TcpJsonlStreamChannel`, `OpenAiCompatibleStreamChannel`, `MatchBlackboxRecorder` | 将 `IPlayerSeat` 桥接至本地/TCP/LLM 智能体，输出迷雾过滤后的感知摘要与 `Logs/Matches/*.jsonl` 对局黑匣子 |
| **`Cnc.Rendering`** | `false` | `BattlefieldBootstrap`, `AssetProvider`, `MaterialPool`, `StyleDirector`, `MapViewAssembler`, `ScatterPoolInstancer`, `EntityViewSync`, `UnitRigDriver`, `FogOfWarOverlay`, `RtsCameraController`, `HumanInputSeat`, `CncClassicSidebar` | 异步加载 `.glb`/`.ktx2`/`.png`/`.ttf`/`.ogg`，100% SRP Batcher 材质池，20Hz→120FPS 插值表现同步，战争迷雾全局贴图，经典右侧阶梯式 HUD |
| **`Cnc.LookDev`** | `false` | `BattlefieldAgentBinder`, `BattlefieldAllInOnePanel` | 在不破坏 `Cnc.Rendering` 与 `Cnc.AgentBridge` 解耦的前提下绑定 AI 席位，并提供 `F1` 综合测试与实时美术调优写回面板 |
| **`Cnc.Editor`** | `false` | `CncProjectSetup`, `CncEditorMenu`, `ContentPacksBuildPostprocessor` | 菜单快捷启动、URP 与常驻 Shader 自动配置、独立打包后自动将外部 `ContentPacks/` 同步至可执行目录 |

---

## 2. 外部数据包与三阶段合并校验管线

`ContentDatabase.Load(PackFileSystem, DiagnosticSink)` 按以下确定性流水线构建只读运行时数据库：

```mermaid
flowchart LR
    P0["00_base\n(priority=0)"] --> Overlay["1. 跨包同 ID 按优先级深合并\n(PackFileSystem + JObjectDeepMerger)"]
    P1["10_hd_override\n(priority=10)"] --> Overlay
    Overlay --> Extends["2. 单亲 extends 继承链展开\n(16 层深度上限 + 环检测)"]
    Extends --> Validate["3. SchemaVersion==1 严格校验\n+ 递归未知字段告警 + 反序列化"]
    Validate --> Freeze["4. 排序冻结为 FrozenRegistry&lt;T&gt;\n+ 全表交叉引用与 pack:// URI 校验"]
```

1. **虚拟路径安全解析（`PackFileSystem`）**：
   扫描 `ContentPacks/` 下所有不以 `_` 开头且含有效 `pack.json` 的目录，按 `(priority, folderName)` 升序挂载。`pack://` URI 查询时从最高优先级向低优先级倒序命中；严禁 `..` 路径穿越。
2. **DOM 级深合并与 `$mergeBy` 数组补丁（`JObjectDeepMerger`）**：
   - 对象字段递归深合并；标量与普通数组直接替换；显式 `null` 覆盖旧值。
   - 支持两种数组按键增量补丁语法（例如仅修改群落中 `"channel": "R"` 的图层而不重写整个数组）：
     - 包装器形式：`{ "$mergeBy": "channel", "$items": [ { "channel": "R", "materialId": "..." } ] }`
     - 内联首元素形式：`[ { "$mergeBy": "id" }, { "id": "item_a", "$remove": true } ]`
3. **零反射开销运行时访问（`FrozenRegistry<T>` & `DefHandle<T>`）**：
   加载完成后，所有记录按 `Id` 字典序冻结为连续数组，`DefHandle<T>` 仅为 4 字节整数索引，局内仿真与渲染实现 O(1) 零 GC 查找。

---

## 3. 20Hz 权威仿真内核（`SimulationWorld`）

`SimulationWorld.Step(0.05f)` 严格以 20Hz 固定步长推进以下 10 个阶段：

1. **空间哈希重建（`SpatialHashGrid.Rebuild`）**：以 `10m` 网格桶重建存活实体索引（复用对象池 `Stack<List<SimEntity>>`，零 GC），支撑后续分离转向、索敌与碾压检测。
2. **动态地表衰减（`TickDynamicSurfaces`）**：更新弹坑、辐射区（`RadiationZone`）等临时地表区域的剩余持续时间。
3. **单队列多工厂生产（`TickProductionQueues`）**：
   - `ProduceEntity` 按单位类别自动路由至对应标签且队列最短的生产建筑（`Infantry` → `InfantryFactory`，`Vehicle` → `VehicleFactory`，`Aircraft` → `AircraftFactory`，`Ship` → `NavalFactory`）。
   - 多座同 ID 工厂自动提供生产速度加成：$v = (1 + (N - 1) \times \text{extraFactorySpeedBonus}) \times \text{powerMul}$（低电状态 `powerMul = 0.5`）。
4. **全自动矿车经济循环（`TickHarvesters`）**：驱动 `MovingToOre -> Harvesting -> ReturningToRefinery -> Unloading` 四态闭环，自动寻找最近未枯竭矿点与己方 `isRefinery` 精炼厂并结算资金。
5. **50ms 战术反射微操（`TickTacticalReflexes`）**：对非 `Default` 姿态的移动单位执行每 Tick 局部微操：
   - `Aggressive`：射程内优先集火残血敌军；射程外无移动任务时自动向最近暴露敌军追击。
   - `FocusAntiArmor`：大幅提高敌方载具/重甲及残血装甲目标权重，实现自动集火点杀。
   - `KiteAtMaxRange`：当敌军逼近至最大射程 65% 以内且武器允许移动开火时，自动向反方向后撤拉扯。
   - `HarassHarvesters`：高优先级锁定敌方采矿车。
   - `RetreatBelowHp`：生命值 $\le 30\%$ 时清空攻击目标并自动退回己方出生锚点。
6. **移动、软体分离、转向角速度与载具碾压（`TickEntityMovementAndCrush`）**：
   - 8 向有界 A* 寻路（`GridPathfinder`，禁止斜穿阻挡拐角）结合 `SpatialHashGrid.ComputeSeparationVelocity` 软体排斥力，避免大量单位重叠成一点。
   - 车体朝向严格按 `locomotor.turnRateDeg` 平滑转向。
   - 重型坦克（`crushLevel > 0`）对敌方低等级单位（`myCrush >= victim.crushableLevel`）执行经典 C&C 碾压秒杀并派发 `EntityCrushed` 事件（分离力对可碾压敌军自动放行，确保坦克能直接碾过步兵）。
7. **地形与动态地表持续伤害（`TickTerrainHazards`）**：每 `0.5s` 聚合结算脚下地表 `hazardDps`，完全复用全局 `damageArmorMatrix`（例如辐射区对步兵 100% 伤害，对坦克装甲 0% 伤害）。
8. **多武器独立索敌与开火（`TickWeapons`）**：
   - 遍历实体挂载的全部 `weaponIds`，支持地面强攻（`Ctrl + 右键` `ForceAttack`）、反隐检测（未进入己方 `detectStealthRadiusMeters` 的隐身敌军无法被自动锁定）以及相对高地射程加成（高于目标 $\ge \text{elevationThresholdMeters}$ 时获得 `highGroundRangeBonusMeters`）。
9. **统一弹道与坠落残骸物理（`TickProjectiles`）**：
   - 炮弹与空中被击毁单位生成的坠落残骸（`spawnOnDeath` 继承死亡瞬间水平速度 `Velocity`）共享同一套重力抛物线积分与碰撞引爆逻辑，支持溅射衰减与 `friendlyFireMul` 无差别友伤。
10. **死亡清理与战争迷雾刷新（`CleanupDeadEntities` & `RefreshAllSeatFog`）**：
    - 建筑销毁/收纳时立即释放 `NavStaticGrid` 占格并重算席位电力。
    - 基于 Bresenham 网格射线投射计算高地视线遮挡（低地单位无法越过悬崖看到高地平台内部，空军无视地形遮挡），并在已探索阴影中保留敌方建筑的“最后目击残影（Stale Ghost）”，绝不泄露阴影中的实时血量变化或敌方移动兵力。

---

## 4. URP 渲染与材质系统

1. **100% SRP Batcher 材质池（`MaterialPool`）**：
   - 单位与建筑材质按 `(MaterialId, HouseColorSlot)` 二元组池化，彻底摒弃打断 URP SRP Batcher 的 `MaterialPropertyBlock`。
   - 全局风格参数（饱和度乘数、地形亮度钳制、单位轮廓光、高度距离雾、流动云影、战争迷雾贴图）全部通过 `CncPbrCommon.hlsl` 中的全局 Uniform（位于 `UnityPerMaterial` 之外）注入，确保全屏单次热更新 <1ms 且不破坏合批。
   - 支持两种标准 PBR 贴图工作流：
     - `StandardOrm`：`orm` 贴图通道为 `R = AO, G = Roughness, B = Metallic`。
     - `SpecRemap`：`specular` 贴图通道为 `R = Specular/Metallic, G = Glossiness, B = AO`，自动开启 `_WORKFLOW_SPEC_REMAP` 宏并结合 `HouseMask` 叠加阵营主副色（`primaryHex` / `accentHex`）。
2. **4 层高度混合 + 三平面悬崖 + 湿润岸线地形（`CncTerrainPbr.shader`）**：
   - 使用 `UNITY_BRANCH` 动态跳过权重为 0 的图层采样（节省约 70% 像素采样带宽），内置双采样旋转防平铺（Anti-Tiling）、基于微高度图的锐利缝隙混合（Height Blend）、陡坡法线自动切换三平面花岗岩投影（Triplanar Cliff）及水线以上湿润变暗与高光增强。
3. **零开销 GPU 战争迷雾（`FogOfWarOverlay`）**：
   - 仅在 `SeatFogOfWar.Revision` 变化时将可见度网格上传至双线性过滤贴图 `_CncFogOfWarTex`，由地表、水面、建筑、植被 Shader 统一采样，0 额外 DrawCall。

---

## 5. 经典 RTS 阶梯式侧边栏 UI 架构（`CncClassicSidebar`）

UI 采用 **“固定透明逻辑骨架 + 自由出血视觉画布（Transparent Logic Skeleton + Loose Bleed Visual Canvas）”** 双层解耦设计，以 `1920x1080` 为基准分辨率按屏幕高度等比 HiDPI 缩放：

- **M1 右上阶梯式大雷达与指令头**：
  - 上半部逻辑区 `316×338`：顶部三工具键（变卖/断电/修理）与系统菜单键、左侧 `20×272` 36 刻度三态（绿/黄/红）电力管与金属耗电游标环、右侧 `272×272` 实时高程阴影小地图（含矿点、迷雾、敌我光点与梯形相机视锥框）、底部 `244×22` 资金液晶窗。
  - 下半部页签带 `260×54`（开启 `showCollapseButton` 时左侧台阶位放置 `48×46` 独立折叠锁扣）：对齐下方三列卡片的 **建筑(Q) / 防御(W) / 步兵(E) / 重工(R)** 四个方形页签，采用红警 2 交互范式——按键或点击页签始终展开面板、再次按下不折叠；建筑/防御栏有独立计时建造槽位，建造完成进入 **就绪** 后页签亮金脉冲提示，按下 `Q`/`W` 自动选中就绪建筑进入摆放，切至其他页签自动取消摆放幽灵并保留就绪态。
- **M2 右中动态 3×5（15 槽）网格面板（`260 × 0..348`）**：
  - 建造态：固定展示 15 槽（未满槽位渲染安静暗色快门底座），建造厂由开局默认基地车（MCV）按 `F` 部署获得、不直接出现在 `Q` 建造栏；卡片采用 `CNC/UiCardVeil` Shader 绘制 4 模式抗锯齿磨砂扫描进度蒙版与边缘金光；建筑完成计时后显示“就绪/摆放中”高亮标，左键点击即可摆放、右键点击可取消建造并全额退款；未满足前置科技或资金不足时自动灰暗染色并在悬浮窗提示缺失前置建筑。
  - 多选编队态：同兵种多选（≤15）展示独立个体卡片与独立血条（左键单选/双击定位/右键剔除）；混编或 >15 单位自动聚合为兵种组卡片与大号数量角标（左键筛选该兵种/右键剔除该兵种）。
  - 背景底板采用垂直三宫格（Top/Bottom Cap 固定、横向 `296px` 1:1 不拉伸），保证 1~5 行动态高度切换时铆钉与倒角永不变形。
- **M3 右下选中详情与主动技能面板（`260×236`）**：无选中单位时完全隐藏并释放输入阻挡；选中时展示融合血条标题栏（若为主要建筑自动追加 `[主要]` 标记）、编队计数槽、`F` 键主动变形大图标、高清肖像/阵营徽章窗及底部三扩展槽。支持红警 2 风格单建造序列主要建筑管理：左键点击任意建造建筑或按 `Q/W/E/R` 均会选中对应主要建造建筑（主基地 / 主兵营 / 主重工）并展开对应建造栏（无对应建筑时该栏不生效，无基地按 `Q` 自动选中主基地车）；默认首座放下的工厂及开局初始基地车即为对应主建筑，选中后按 `Space`（空格）或双击即可切换主要建筑（头顶显示金色 `主要` 标并接管队列出兵）。
- **M4 左下常驻微操与姿态条（`484×42`）**：左侧 5 个战术指令键（攻击移动 `A`、强攻 `Ctrl+右键`、停止 `S`、部署 `F`、阵型）+ 右侧 4 个实时战术姿态键（侵略 `Aggressive` / 警戒 `Default` / 风筝 `KiteAtMaxRange` / 规避 `RetreatBelowHp`）。
- **M5 全局悬浮提示窗与 `Esc` 模态系统菜单**。

---

## 6. AI 指挥官双向 JSONL 战术流协议（`Cnc.AgentBridge`）

所有人机交互数据包统一封装于单行 JSON（JSON-Lines）信封 `TacticalStreamEnvelope`：

```json
{
  "schemaVersion": 1,
  "seq": 12,
  "type": "HEARTBEAT_DIGEST",
  "seatId": 2,
  "worldTick": 160,
  "matchTimeSec": 8.0,
  "payload": { ... }
}
```

| 方向 | 包类型 (`type`) | 触发频率 / 条件 | 核心作用 |
| :---: | :--- | :--- | :--- |
| 引擎 → AI | `MATCH_INIT` | 开局 1 次 | 下发本局 `seatId`、`factionId`、`mapId`、`A1..H8` 战术拓扑区与全量单位 `aiCard`（克制关系、造价、前置） |
| 引擎 → AI | `HEARTBEAT_DIGEST` | 默认每 `4.0s` | 下发当前经济电力状态、各扇区兵力统计及**严格经战争迷雾过滤后**的可见实体与建筑残影列表 |
| 引擎 → AI | `URGENT_EVENT` | 危机发生当帧（零延迟） | 基地或矿车遇袭时立即推送（含事件类型、扇区号与最近战略区 ID） |
| AI → 引擎 | `LENS_REQUEST` | AI 按需查询 | 请求放大侦察指定 `zoneId` 或 `sector` 半径内的地形高程、水深分区与迷雾内可见单位 |
| 引擎 → AI | `LENS_RESPONSE` | 收到请求当帧 | 返回该区域高程、水体类型及公平迷雾过滤后的局部实体详情 |
| AI → 引擎 | `TACTICAL_INTENT` | AI 决策完成时 | 包含 `thoughtSummary`（记录至黑匣子与 F1 面板）及一组 `SeatCommand` 指令（支持 `semanticZoneId` 语义化非阻塞选址建房） |
| 引擎 → AI | `COMMAND_ACK` | 每条指令执行后 | 返回权威校验结果码（`Ok` / `InsufficientFunds` / `TechLocked` / `BlockedFootprint` / `OutOfBuildRadius` 等） |
