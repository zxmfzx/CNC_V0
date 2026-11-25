# CNC_V0 — 纯数据驱动 3D RTS 引擎框架（Unity 6 URP · v1）

`CNC_V0` 是基于 **Unity 6 (`6000.6.9f1`) + Universal Render Pipeline (URP)** 从零构建的第一版现代 3D 即时战略（RTS）底层引擎框架。项目无历史兼容包袱，围绕**外部数据包驱动、仿真与表现严格隔离、确定性资源生命周期、人机对称席位协议、毫秒级热重载**五大基石构建。

---

## 1. 核心设计原则

1. **100% 外部数据包驱动（零 `.meta` 污染、零 Prefab 依赖）**
   所有阵营、单位、建筑、武器、全局法则、地形群落、PBR 材质、`.glb` 模型、贴图、音效与 UI 皮肤均存放在工程根目录的 `ContentPacks/` 下，完全位于 `Assets/` 之外，不产生任何 `.meta` 文件，支持按 `priority` 多包分层覆盖（Overlay）、`extends` 单亲深层继承与 `$mergeBy` 数组增量补丁。
2. **编译期物理隔离（Simulation 零引擎引用）**
   `Cnc.Core`、`Cnc.MapData`、`Cnc.Simulation`、`Cnc.AgentBridge` 四个核心程序集均启用 `noEngineReferences: true`，不引用 `UnityEngine`，可在纯 .NET 环境或无头服务器独立运行 20Hz 权威仿真。
3. **确定性资源生命周期（`DisposableScope`）**
   所有运行时动态创建的 `Mesh`、`Material`、`Texture2D`、`Font`、`AudioClip`、`GltfImport`、`GameObject` 均注册到 `DisposableScope`（LIFO 栈式释放），切图、重开或退出时零 GPU/VRAM 泄漏。
4. **人机完全对称席位（`IPlayerSeat`）**
   人类玩家（`HumanInputSeat` + `CncClassicSidebar`）与 AI 指挥官（`AgentCommanderSession`：支持本地 Loopback、TCP JSONL 外部多智能体、DeepSeek/Gemini OpenAI 兼容流式接口）共享同一个 `IPlayerSeat` 端口，严格遵守战争迷雾（Fog of War）信息公平性，绝无作弊透视。
5. **全链路实时热重载（`HotReloadBus`）**
   内置 20ms 防抖文件监听器，外部修改 `ContentPacks/` 中的任意 `*.style.json`、`*.mat.json`、`*.entity.json`、`*.uitheme.json` 等配置后自动在主线程热更新，保持对局不中断（单位按当前生命百分比平滑重算属性，材质标量原位刷新以保持 100% URP SRP Batcher 合批）。

---

## 2. 工程目录结构

```text
CNC_V0/
├── Assets/
│   ├── Scenes/
│   │   └── Battlefield.unity               # 唯一轻量级启动壳场景（<10KB，无静态堆砌资产）
│   ├── Settings/
│   │   ├── CNC_URP_Asset.asset             # URP 管线配置（SRP Batcher / HDR / Soft Shadows）
│   │   └── CNC_URP_Renderer.asset          # URP Universal Renderer
│   └── _Engine/
│       ├── Core/                           # [纯 C#] 虚拟文件系统、JSON 深合并、Schema 校验、冻结注册表、热重载总线
│       ├── MapData/                        # [纯 C#] 16-bit 高度网格、静态导航/建筑占格网格、A1..H8 战术拓扑分析器
│       ├── Simulation/                     # [纯 C#] 20Hz 权威 RTS 仿真内核、空间哈希、寻路、迷雾、采矿、50ms 战术反射
│       ├── AgentBridge/                    # [纯 C#] AI 指挥官会话、双向 JSONL 协议、黑匣子回放记录器、TCP/LLM 通道
│       ├── Rendering/                      # [Unity URP] GLB/KTX2/PNG 加载器、SRP 材质池、地图装配、插值同步、经典侧边栏 UI
│       │   └── Shaders/                    # 全部 7 个核心 Shader（单位建筑/地形/水体/实例化植被/贴花/容错棋盘/UI 进度蒙版）
│       ├── LookDev/                        # [Unity] 对局 AI 绑定器 & F1 一体化测试/美术调优写入面板
│       ├── Editor/                         # [Editor] 顶部 CNC 菜单、Shader 自动注册、构建后自动同步外部 ContentPacks
│       └── Tests/EditMode/                 # NUnit 单元与端到端集成测试套件
├── ContentPacks/
│   ├── _schemas/                           # 全部 13 类 JSON Schema（2020-12 规范，严格校验）
│   ├── 00_base/                            # 基础内容包（priority = 0：规则、阵营、地图、PBR 材质、GLB 模型、UI 皮肤）
│   └── 10_hd_override/                     # 增量覆盖包（priority = 10：用于保存 F1 LookDev 调优差量或高清替换）
├── Docs/
│   ├── ARCHITECTURE.md                     # 系统架构、模块依赖、仿真流水线、渲染与 AI 协议深度说明
│   └── DATA_SPEC_REFERENCE.md              # 全部 JSON 配置文件与字段参数的逐项完整字典
└── Tools/
    ├── validate_packs.py                   # 离线 ContentPacks 完整性、Schema、交叉引用与孤立资源扫描工具
    └── ai_commander/
        └── commander_bot.py                # 外部 Python AI 指挥官客户端（支持零密钥启发式与 LLM 两种模式）
```

---

## 3. 快速上手与常用操作

### 3.1 在 Unity 编辑器中运行
打开 Unity `6000.6.9f1`，使用顶部菜单栏 **`CNC`**：
- **`CNC -> Play in Editor`**：一键打开 `Battlefield.unity` 并进入运行模式。
- **`CNC -> Run Game (Borderless Fullscreen)`**：自动注册运行时 Shader、编译 Windows 64 位无边框全屏独立包至 `Builds/CNC_V0_Win64/`，并将外部 `ContentPacks/` 同步到可执行文件同级目录后自动启动。
- **`CNC -> Validate ContentPacks`**：在编辑器控制台执行全量数据包加载、Schema 未知字段审计与跨表引用检查。

### 3.2 局内键鼠与 HUD 操作速查

| 操作 / 快捷键 | 功能说明 |
| :--- | :--- |
| **左键点选 / 框选** | 选中己方单位或建筑；选中生产建筑自动展开对应 `Q/W/E/R` 建造页签；选中 ≥2 个单位自动在侧边栏展开编队卡片 |
| **点击空地** | 清空当前选区，同时自动收起右侧 M2 建造网格与 M3 详情面板，释放右侧战场视野 |
| **右键地面 / 敌军** | 移动指令 / 锁定攻击目标 |
| **`A` + 右键**（或 `Shift` + 右键） | 攻击移动（Attack-Move）：向目标点推进并自动迎击沿途敌军 |
| **`Ctrl` + 右键** | 强制攻击（Force-Attack）：强制轰击地面坐标或任意单位（含溅射友伤判定） |
| **`S`** | 立即停止当前移动与攻击动作 |
| **`F`** | 触发选中单位/建筑的主动变形技能（如 MCV 展开为建造厂 / 建造厂收纳回 MCV） |
| **`Q` / `W` / `E` / `R`** | 红警 2 风格统一选中主建造建筑并展开对应建造栏（与左键点击建造建筑一致，再次按下不隐藏，双击聚焦镜头；无对应建造建筑时该栏不生效）：<br>• **`Q`**：有基地时选中**主基地**并展开建筑栏（就绪时自动拿起摆放）；无基地时建筑栏不生效，自动选中**主基地车（MCV）**以便立刻按 `F` 展开<br>• **`W`**：选中主基地并切防御栏（取消建筑摆放，就绪时拿起防御塔）<br>• **`E` / `R`**：取消摆放并分别选中**主兵营 / 主重工**展开步兵 / 重工栏；右键建造中或就绪卡片可取消并全额退款 |
| **`Space`（空格）/ 双击建筑** | 将选中的己方**基地 / 基地车 / 兵营 / 重工**设为该类单序列的 **主要建筑**（头顶显示金色 `主要` 标识并接管出兵队列；未手动指定时，默认首座放下的工厂与初始基地车即为对应主建筑，被毁后按建造时间自动顺延下一座） |
| **方向键 / 屏幕边缘** | 平移镜头（屏幕外侧 16px 平移；鼠标悬停在右侧 UI 上时仅最外侧 3px 物理边缘触发平移，防误触卡片） |
| **滚轮 / `Alt` + 滚轮** | 缩放镜头高度 / 调整镜头俯仰角（Pitch） |
| **`Alt` + 中键拖拽** | 自由旋转镜头朝向（Yaw） |
| **`Esc`** | 若处于建筑放置或攻击移动准备态则优先取消该指令；否则打开/关闭系统菜单（继续 / 重开 / 退出） |
| **`F1`** | 展开/隐藏左上角 **All-in-One 测试与 LookDev 调优面板**（一键迷雾开关、机制测试、光照/ACES 实时拉杆与差量写回 `10_hd_override`、AI 思维流监控） |

### 3.3 命令行校验与外部 AI 联调

```powershell
# 1. 离线校验全部 ContentPacks（零 .meta、JSON 语法、Schema 版本、继承环、URI 断链、跨表引用与无引用资产）
python Tools/validate_packs.py

# 2. 运行外部 AI 指挥官自检
python Tools/ai_commander/commander_bot.py --self-test

# 3. 连接局内 TCP JSONL 服务器（将 BattlefieldAgentBinder 设为 TcpJsonlServer，端口 19790）
python Tools/ai_commander/commander_bot.py --mode heuristic
```

---

## 4. 详细文档索引

- **[系统架构与核心机制说明 (Docs/ARCHITECTURE.md)](file:///d:/Project/CNC_V0/Docs/ARCHITECTURE.md)**：分层程序集拓扑、数据覆盖与合并算法、20Hz 权威仿真流水线、URP 渲染管线、316→260 阶梯式侧边栏 UI 骨架及 AI 双向流式协议详解。
- **[全量数据配置与参数手册 (Docs/DATA_SPEC_REFERENCE.md)](file:///d:/Project/CNC_V0/Docs/DATA_SPEC_REFERENCE.md)**：涵盖全部 13 类 JSON 配置文件与地图二进制文件的每一个字段类型、默认值、约束及对应运行时行为说明。
