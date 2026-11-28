# CNC_V0 — 100% 参数驱动 3D RTS 引擎框架（Unity 6 URP · v2 重构版）

`CNC_V0` 是基于 **Unity 6 (`6000.6.9f1`) + Universal Render Pipeline (URP) + Unity 6 UI Toolkit** 构建的现代 3D 即时战略（RTS）底层引擎框架。项目坚持**单轨纯外部数据包驱动、零 `OnGUI`、纯 C# 参数化地图合成、仿真与表现物理隔离、确定性资源生命周期、人机对称席位协议**六大基石——后续新增阵营/单位/地图/生态皮肤/UI 换肤/键位映射均**无需修改 C# 代码**，也无需重新烘焙 Unity 场景资源。

---

## 1. 核心设计原则

1. **100% 单轨外部数据包驱动（零 `.meta` 污染、零 Prefab、零双轨 Unity Terrain）**
   所有阵营、单位、建筑、武器、全局法则、键位映射、参数化地图配方、生态群落、PBR 材质、CC0 真实多子网格 `.glb` 树木/单位模型、贴图、音效与 UI 皮肤均存放在工程根目录的 `ContentPacks/` 下，完全位于 `Assets/` 之外，支持按 `priority` 多包分层覆盖（Overlay）、`extends` 单亲深层继承与 `$mergeBy` 数组增量补丁。
2. **纯 C# 运行时参数化地图合成（`ParametricMapSynthesizer`）**
   地图只需一个轻量的 `map.json` 配方（`1m` 寻路精度、`1024m×1024m` 九岛对称群岛 `ArchipelagoCauseways`、海岸/河道/堤道/多级高地、B 样条地形平滑与 24+ 森林树林群），开局在纯 C# 中确定性合成 16-bit 高度网格、`512×512`~`1024×1024` 四通道地表 Splat（含矿区暗色矿化裂土底床）、多体型净空导航网格与森林腐殖土；替换 `biomeId` 即可秒级全图换肤，配合 `ScatterPoolInstancer` 多子网格真树与海岸砂岩巨石 GPU Instancing 渲染。
3. **零 `OnGUI` —— 全量 Unity 6 `UI Toolkit` + GPU Instanced 世界血条**
   独立 `Cnc.UI` 程序集彻底取代旧 IMGUI：移除雷达顶部四个工具按钮以大幅扩增小地图视野（默认 `296×296`，在 `*.uitheme.json` 参数化），通过 `Z / X / C` 快捷键执行建筑卖除/断电/修理；世界血条与选中底框采用单 DrawCall `CNC/WorldHealthBarInstanced` GPU Instancing 批渲染。
4. **编译期物理隔离（Simulation 零引擎引用）**
   `Cnc.Core`、`Cnc.MapData`、`Cnc.Simulation`、`Cnc.AgentBridge` 四个核心程序集均启用 `noEngineReferences: true`，可在纯 .NET 环境无头运行 20Hz 权威仿真与单元测试。
5. **确定性资源生命周期（`DisposableScope` + 异步代际屏障）**
   所有运行时创建的 GPU/Unity 对象全部托管至 `DisposableScope`（LIFO 栈式释放），切图与热重载前显式 `Unbind()` 并使用 `_bootGeneration` 防止并发切图竞态。
6. **人机完全对称席位（`IPlayerSeat`）与毫秒级热重载（`HotReloadBus`）**
   人类与 AI 指挥官（Loopback / TCP JSONL / OpenAI 兼容 LLM）共用同一 `IPlayerSeat` 端口，严格遵守战争迷雾与反隐规则；`HotReloadBus` 实时监听 `ContentPacks/` 文件修改与重命名并增量热更新。

---

## 2. 工程目录结构

```text
CNC_V0/
├── Assets/
│   ├── Scenes/
│   │   └── Battlefield.unity               # 唯一极简启动壳场景（~6KB，无静态堆砌资产）
│   ├── Settings/
│   │   ├── CNC_URP_Asset.asset             # URP 管线配置（Play 模式运行时克隆，绝不脏写磁盘资产）
│   │   └── CNC_URP_Renderer.asset          # URP Universal Renderer
│   └── _Engine/
│       ├── Core/                           # [纯 C#] 沙箱虚拟文件系统、Specs 拆分模型、深合并、递归 Schema 校验、热重载总线
│       ├── MapData/                        # [纯 C#] 纯参数化地图合成器（最高 2048×2048）、16-bit 高度网、Dirty-Rect 净空与 32×32 HPA* 门户图、A1..H8 拓扑分析器
│       ├── Simulation/                     # [纯 C#] 20Hz 权威仿真内核（HPA* 共享丝带走廊、SC2 群体礼让转向/传染停驻、L2 8m 连续链表网、L1 2m 十人迷雾、矿石生长清矿）
│       ├── AgentBridge/                    # [纯 C#] AI 指挥官会话、双向 JSONL 协议、黑匣子回放、严格交替轮次 LLM/TCP 通道
│       ├── Rendering/                      # [Unity URP] GLB/贴图异步去重加载器、SRP 材质池、矿区晶簇/水面波纹/真树实例化、Legacy 骨骼/变形动画驱动、IBattlefieldHud 契约
│       │   └── Shaders/                    # 9 个核心 URP HLSL Shader（单位/地形/水体/水面波纹/双面风摆实例化真树/贴花/容错/UI 进度蒙版/GPU 实例化血条与战术底环）
│       ├── UI/                             # [Unity UI Toolkit] 零 OnGUI 侧边栏大雷达、Vector 进度蒙版、水雷风阵营色 SDF 选中环与血条批渲染器、主题绑定器
│       ├── LookDev/                        # [Unity UI Toolkit] AI 绑定器 & F1 零 OnGUI 一体化测试/实时调色写回面板
│       ├── Editor/                         # [Editor] 顶部 CNC 菜单、Shader 自动注册、CLI 离屏多视角 LookDev 截图、构建后同步外部 ContentPacks
│       └── Tests/EditMode/                 # NUnit 单元测试、端到端集成测试与架构回归守卫（含零 OnGUI 自动断言）
├── ContentPacks/
│   ├── _schemas/                           # 全部 14 类完整嵌套 Draft 2020-12 JSON Schema（含 keybindings.schema.json）
│   ├── 00_base/                            # 基础内容包（priority = 0：含 3 阵营完整科技树、CC0 真实多子网格树 GLB、参数化地图与 3 套 UI 皮肤）
│   └── 10_hd_override/                     # 增量覆盖包（priority = 10：保存 F1 LookDev 调优差量或高清替换）
├── Docs/
│   ├── ARCHITECTURE.md                     # 9 程序集拓扑、参数化地图、模块化仿真、UI Toolkit 与 AI 协议详解
│   └── DATA_SPEC_REFERENCE.md              # 全部 14 类 JSON 配置文件与嵌套字段完整字典
└── Tools/
    ├── generate_schemas.py                 # 从 C# Spec 类自动同步全部 14 份嵌套 JSON Schema
    ├── validate_packs.py                   # 离线深度校验器（深合并 + 递归嵌套 Schema + 全注册表交叉引用 + 孤立资产扫描）
    ├── import_ra3_empire_roster.py         # RA3 旭日帝国全套实体、武器、多槽 PBR 材质、切线烘焙 GLB 与无框图标导入管线
    ├── sync_empire_animations.py           # RA3 帝国 35 模型全状态骨骼动画（Build/Idle/Move/FirePrimary/Die）同步与切线烘焙
    ├── build_empire_transforms_and_cores.py# RA3 定时机械变形骨架（MCV/超级要塞）与 10 种两栖纳米核心生成管线
    ├── generate_ra3_hud_skins.py           # 三阵营 2x HiDPI 9-Slice HUD 皮肤与矢量技能图标生成器
    ├── fetch_cc0_biomes.py                 # CC0 航拍地表贴图拉取与 ORM 打包工具
    ├── fetch_diorama_hardscape_pbr.py      # CC0 微缩沙盘硬景贴图拉取与 ORM 标定打包工具
    ├── generate_diorama_kit_glb.py         # Blender 通用砌石护岸、跨海桥梁与绿篱 GLB 生成器
    ├── requirements.txt                    # Python 工具链依赖声明
    └── ai_commander/
        └── commander_bot.py                # 外部 Python AI 指挥官客户端
```

---

## 3. 快速上手与常用操作

### 3.1 在 Unity 编辑器中运行
打开 Unity `6000.6.9f1`，使用顶部菜单栏 **`CNC`**：
- **`CNC -> Play in Editor`**：一键打开 `Battlefield.unity` 并进入运行模式。
- **`CNC -> Run Game (Borderless Fullscreen)`**：自动注册全部 9 个运行时 Shader、编译 Windows 64 位无边框全屏独立包至 `Builds/CNC_V0_Win64/`，并将外部 `ContentPacks/` 同步到可执行文件同级目录后自动启动。
- **`CNC -> Validate ContentPacks`**：执行全量外部数据包加载、Schema 未知字段审计与跨表引用检查。

### 3.2 局内键鼠与 HUD 操作速查（全部可在 `configs/keybindings.json` 热改）

| 操作 / 默认快捷键 | 动作键 (`keybindings.json`) | 功能说明 |
| :--- | :--- | :--- |
| **左键点选 / 框选** | — | 选中己方单位或建筑；选中生产建筑自动展开对应页签 |
| **右键地面 / 敌军** | — | 移动指令 / 锁定攻击目标 |
| **`Z` + 左键点击己方建筑** | `SellMode` | **变卖建筑**（连续卖除模式，按当前血量比例与 `sellRefundRatio` 退还资金并释放占格；右键或 `Esc` 退出） |
| **`X` + 左键点击己方建筑** | `TogglePowerMode` | **断电 / 恢复供电**（离线建筑立即停止耗电，防塔停火/工厂停产，头顶显示 `[断电]` 徽章） |
| **`C` + 左键点击己方建筑** | `RepairMode` | **开关持续修理**（按 `repairHpPerSec` 与 `repairCostPerHpRatio` 持续回血扣费，头顶显示 `[修理]` 徽章） |
| **`Q` / `W` / `E` / `R`** | `TabBuildings` / `TabDefenses` / `TabInfantry` / `TabVehicles` | 切换动态配置的 `productionTabs[]` 建造栏，自动聚焦并选中主建筑；右键卡片取消并全额退款 |
| **`A` + 右键**（或 `Shift`+右键） | `AttackMove` | 攻击移动（Attack-Move） |
| **`Ctrl` + 左键 / 右键** | — | 强制攻击（Force-Attack）地面、单位或矿石晶簇（可轰击清矿以腾出建筑空间） |
| **`S`** | `Stop` | 停止当前移动与攻击 |
| **`F`** | `Deploy` | 主动变形 / 展开（MCV ↔ 建造厂定时变形、帝国纳米核心展开建房、超级要塞海空切换） |
| **`Space`（空格）** | `FocusHome` | 视角回主基地 / 双击工厂或按空格设为 `[主要]` 建筑 |
| **`Esc`** | `PauseMenu` | 优先取消工具/摆放/攻击移动状态；否则开关暂停系统菜单（继续 / 重开当前地图 / 退出） |
| **`F1`** | `ToggleLookDev` | 展开/收起左上角 `UI Toolkit` **测试与画面调优面板**（参数化地图/光影/UI 皮肤实时切换、机制测试、AI 思维流） |
| **`F9`** | `ToggleFog` | 一键开关战争迷雾 |

### 3.3 命令行校验与外部 AI 联调

```powershell
# 1. 从 C# Spec 类重新同步全部 14 份嵌套 JSON Schema
python Tools/generate_schemas.py

# 2. 离线严格校验全部 ContentPacks（深合并 + 嵌套 Schema + 全量跨表引用 + 孤立资源）
python Tools/validate_packs.py

# 3. 运行外部 AI 指挥官自检
python Tools/ai_commander/commander_bot.py --self-test

# 4. 连接局内 TCP JSONL 服务器（将 BattlefieldAgentBinder 设为 TcpJsonlServer，端口 19790）
python Tools/ai_commander/commander_bot.py --mode heuristic

# 5. Unity CLI 离屏 GPU 多视角 LookDev 截图
Unity.exe -batchmode -projectPath d:\Project\CNC_V0 -executeMethod Cnc.Editor.CncEditorMenu.CaptureBattlefieldLookDevCli -cncOutDir <输出目录> -logFile <日志路径>
```

---

## 4. 详细文档索引

- **[系统架构与核心机制说明 (Docs/ARCHITECTURE.md)](file:///d:/Project/CNC_V0/Docs/ARCHITECTURE.md)**：9 程序集无环拓扑、参数化地图引擎、模块化 20Hz 仿真、真树 GPU Instancing 渲染、零 `OnGUI` `UI Toolkit` HUD 及 AI 双向协议详解。
- **[全量数据配置与参数手册 (Docs/DATA_SPEC_REFERENCE.md)](file:///d:/Project/CNC_V0/Docs/DATA_SPEC_REFERENCE.md)**：涵盖全部 14 类 JSON 配置文件（含 `keybindings.json`、`global_rules.json` 扩展参数与 `map.json` `generator` 参数化配方）的完整字段字典。
