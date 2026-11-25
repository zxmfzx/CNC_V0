# CNC_V0 数据配置与参数完整手册（v1）

本文档与 `Assets/_Engine/Core/ContentSpecs.cs`、`Assets/_Engine/MapData/MapSpecs.cs` 及 `ContentPacks/_schemas/*.schema.json` 严格一一对应，列出全部外部数据文件的目录规范、通用合并语法及**每一个有效字段的类型、默认值与作用说明**。

---

## 1. 通用规范与增量覆盖语法

### 1.1 必填元字段与 URI 规则
- 除 `pack.json` 外，所有数据 JSON 均实现 `IIdentifiableSpec`：
  - `schemaVersion` (`int`, **必填**): 固定为 `1`（非 `1` 将被 `SchemaValidator` 拒绝并报错 `CNC-SCHEMA-001`）。
  - `id` (`string`, **必填**): 全局唯一逻辑标识符（缺失或空白报错 `CNC-SCHEMA-002`）。
  - `extends` (`string | null`, 可选): 同类别父记录 `id`，支持跨包单亲深层继承（上限 16 层，自动检测循环继承 `CNC-MERGE-CYCLE`）。
- 所有外部二进制/贴图/模型/字体/音频路径统一使用 `pack://` 相对虚拟路径（例如 `"pack://textures/terrain/snow_alb.png"`），由最高优先级的挂载包优先解析。
- 未知或拼写错误的字段名会在加载时触发结构化警告 `CNC-JSON-UNKNOWN`。

### 1.2 数组增量补丁指令（`$mergeBy`）
在高优先级覆盖包（如 `10_hd_override`）或子记录 `extends` 中局部修改对象数组时，无需复制整个数组：
```json
"terrainLayers": {
  "$mergeBy": "channel",
  "$items": [
    { "channel": "R", "materialId": "terrain_snow_hd" },
    { "channel": "A", "$remove": true }
  ]
}
```

---

## 2. 内容包清单：`pack.json` (`PackManifest`)

位于 `ContentPacks/<pack_folder>/pack.json`（以 `_` 开头的目录如 `_schemas` 会被自动忽略）。

| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `schemaVersion` | `int` | `1` | 清单协议版本，固定为 `1` |
| `id` | `string` | **必填** | 内容包唯一标识（如 `"base"`, `"hd_override"`） |
| `displayName` | `string` | 同 `id` | 内容包可读名称 |
| `priority` | `int` | `0` | 挂载优先级；数值越大优先级越高（高优先级覆盖低优先级同名文件与同 `id` JSON 字段） |

---

## 3. 全局法则：`configs/global_rules.json` (`GlobalRulesSpec`)

定义全游戏共享的仿真频率、多工厂加速系数、伤害护甲克制矩阵、地表规则、高地修正与镜头控制边界。

### 3.1 顶层字段
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `simTickHz` | `int` | `20` | 权威仿真每秒步进频率（`20` 即 `50ms/tick`） |
| `extraFactorySpeedBonus` | `float` | `0.35` | 每多拥有一座同类型生产建筑提供的单队列建造加速倍率（如 2 座兵营为 `1.35x`） |
| `damageArmorMatrix` | `Dict<string, Dict<string, float>>` | `{}` | 外层键为 `damageType`（如 `SmallArms`/`ArmorPiercing`/`HighExplosive`/`Radiation`），内层键为 `armorType`（如 `Infantry`/`LightArmor`/`MediumArmor`/`HeavyArmor`/`Structure`/`Aircraft`），值为伤害倍率（未配置组合默认为 `1.0`） |
| `surfaceRules` | `SurfaceRuleSpec[]` | `[]` | 静态或动态地表（如 `Default`, `Road`, `Mud`, `RadiationZone`）的移速、掩体与持续伤害规则 |
| `elevationRules` | `ElevationCombatRulesSpec` | 见下表 | 高地压制与仰攻衰减参数 |
| `cameraControls` | `CameraControlRulesSpec` | 见下表 | RTS 顶视角相机高度、俯仰角与平移缩放速度参数 |

### 3.2 `surfaceRules[]` (`SurfaceRuleSpec`)
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `surfaceTag` | `string` | `"Default"` | 地表标签名（与道路印章 `"Road"` 或动态地表区域匹配） |
| `speedMulByDomain` | `Dict<string, float>` | `{}` | 按移动域（`Land` / `Amphibious` 等）的最高移速乘数（如公路 `1.2`，泥地 `0.75`） |
| `hazardDps` | `float` | `0.0` | 每秒环境持续伤害（`>0` 时每 `0.5s` 对非空军单位结算一次） |
| `hazardDamageType` | `string` | `null` | 环境伤害对应的 `damageType`，自动查 `damageArmorMatrix` 计算护甲减免/免疫 |
| `coverDamageMul` | `float` | `1.0` | 步兵（`Category == "Infantry"`）处于该地表时受到的武器伤害乘数（如掩体 `0.65`） |

### 3.3 `elevationRules` (`ElevationCombatRulesSpec`)
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `elevationThresholdMeters` | `float` | `3.0` | 触发高低地判定与视线遮挡的最小相对高度差（米） |
| `highGroundRangeBonusMeters` | `float` | `2.0` | 攻击者高于目标达阈值时获得的额外最大射程加成（米） |
| `highGroundDamageMul` | `float` | `1.05` | 高打低伤害倍率 |
| `lowToHighDamageMul` | `float` | `0.90` | 低打高伤害衰减倍率 |

### 3.4 `cameraControls` (`CameraControlRulesSpec`)
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `minHeightMeters` / `maxHeightMeters` | `float` | `18.0` / `110.0` | 相机距地面焦点高度的最小/最大范围（米） |
| `minPitchDeg` / `maxPitchDeg` | `float` | `36.0` / `64.0` | 随高度插值及 `Alt+滚轮` 允许调节的俯仰角范围（度） |
| `panSpeedMetersPerSec` | `float` | `55.0` | 基准键盘/边缘平移速度（米/秒，随镜头拉高自动按比例放大） |
| `zoomSpeed` | `float` | `18.0` | 鼠标滚轮每格对应的高度变化量 |

---

## 4. 阵营与队伍配色：`factions/*.faction.json` & `palettes/house_colors.json`

### 4.1 `palettes/house_colors.json` (`HouseColorPaletteSpec`)
`slots[]` 数组中每项（`HouseColorEntrySpec`）定义队伍槽位颜色，供 3D 材质 `HouseMask` 着色与侧边栏主题强调色使用：
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `slot` | `int` | `0` | 颜色槽编号（`0` 中立灰，`1` 盟军蓝，`2` 苏联红，`3` 帝国金等） |
| `id` | `string` | `""` | 颜色语义名（如 `"blue"`, `"red"`, `"gold"`） |
| `primaryHex` | `string` | `"#2D7FF9"` | 队伍主色（用于单位亮部涂装、雷达友军光点） |
| `accentHex` | `string` | `"#153D7A"` | 队伍暗部辅色（在 `CNC/UnitBuildingPbr` 中按基底明度与主色平滑过渡，增强涂装立体感） |

### 4.2 `factions/*.faction.json` (`FactionSpec`)
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `displayName` | `string` | `""` | 阵营显示名称 |
| `uiThemeId` | `string` | `null` | 绑定的侧边栏皮肤 ID（引用 `ui/*.uitheme.json`） |
| `startingEntityId` | `string` | `""` | 当地图出生点未显式指定 `entityId` 时的默认初始单位 ID |
| `defaultColorSlot` | `int` | `0` | 该阵营默认使用的 `house_colors` 颜色槽编号 |

---

## 5. 全局视觉风格：`styles/*.style.json` (`StyleSpec`)

由 `StyleDirector` 执行，控制太阳光/补光灯、三色环境光、URP ACES 调色、战场可读性分离参数与大气雾效/云影。

| 分组 | 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- | :--- |
| **`lighting`** | `sunAzimuthDeg` / `sunElevationDeg` | `float` | `38` / `48` | 主方向光水平方位角 / 仰角（度） |
| | `sunColorHex` / `sunIntensity` | `string` / `float` | `"#FFF5E4"` / `2.4` | 主阳光颜色与强度 |
| | `fillLight1` | `FillLightSpec` | `210°,32°,#8CB2DE,0.35` | 暗部冷色补光方向灯（无阴影，避免背光死黑） |
| | `ambientSkyHex` / `ambientEquatorHex` / `ambientGroundHex` | `string` | 三色 Hex | Unity Trilight 天空/地平线/地面三色环境光 |
| | `iblIntensity` | `float` | `0.95` | 环境反射强度 `[0..2]` |
| | `shadowStrength` | `float` | `0.82` | 主光阴影浓度 `[0..1]` |
| **`colorGrading`** | `tonemapper` | `string` | `"ACES"` | 色调映射模式：`"ACES"` / `"Neutral"` / `"None"` |
| | `postExposure` | `float` | `0.15` | 曝光补偿（EV） |
| | `contrast` / `saturation` / `whiteBalanceTemp` | `float` | `12` / `4` / `3` | URP `ColorAdjustments` 对比度、饱和度与 `WhiteBalance` 色温 |
| **`readability`** | `terrainSaturationMul` | `float` | `0.88` | 地表与贴花饱和度乘数（适当压低地表饱和度以突出单位） |
| | `terrainLumaClamp` | `float[2]` | `[0.12, 0.78]` | 地表反照率明度上下限钳制（防雪地过曝刺眼或泥地死黑） |
| | `propSaturationMul` | `float` | `0.92` | 散射植被/岩石饱和度乘数 |
| | `unitSaturationMul` | `float` | `1.04` | 单位与建筑饱和度乘数 |
| | `houseColorSaturationMul` | `float` | `0.94` | 队伍色涂装饱和度乘数 |
| | `unitRimHighlight` | `float` | `0.10` | 单位菲涅尔轮廓提亮强度，增强俯视角单位与地形分离度 |
| **`atmosphere`** | `fogStartMeters` / `fogEndMeters` | `float` | `140` / `460` | 距离雾起始/完全雾化距离（`fogEnd <= fogStart + 1` 时自动关闭雾效） |
| | `fogHeightFalloff` / `fogColorHex` | `float` / `string` | `0.04` / `"#B9CDE0"` | 高度衰减系数与雾颜色 |
| | `cloudShadowTexture` | `string` | `null` | 可选自定义云影贴图 `pack://` URI（为空时使用内置柔和程序化云影） |
| | `cloudShadowScaleMeters` / `cloudShadowStrength` | `float` | `220` / `0.22` | 云影世界空间尺寸（米）与投影暗化强度 |
| | `cloudShadowVelocity` | `float[2]` | `[0.012, 0.008]` | 云影 UV 漂移速度 `[vx, vz]` |

---

## 6. PBR 材质与纯视觉模型：`materials/*.mat.json` & `models/*.model.json`

### 6.1 `materials/*.mat.json` (`MaterialSpec`)
| 分组 | 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- | :--- |
| **顶层** | `shaderProfile` | `string` | `"UnitBuilding"` | 枚举：`"UnitBuilding"` / `"TerrainLayer"` / `"PropInstanced"` / `"Decal"` |
| | `workflow` | `string` | `"StandardOrm"` | 枚举：`"StandardOrm"`（使用 `orm` 贴图）或 `"SpecRemap"`（使用 `specular` 贴图重映射粗糙度/金属度/AO） |
| **`textures`** | `albedo` / `normal` / `orm` / `height` / `specular` / `houseMask` / `emissive` | `TextureSlotSpec` | `null` | 每项格式为 `{ "uri": "pack://...", "srgb": true/false }`（颜色图 `srgb: true`，法线/ORM/高光/遮罩/高度图必须 `srgb: false`） |
| **`pbr`** | `albedoTintHex` | `string` | `"#FFFFFF"` | 基础色乘数（无 `houseMask` 的白盒材质会自动按队伍色柔和混色） |
| | `emissiveTintHex` / `emissiveIntensity` | `string` / `float` | `"#000000"` / `0` | 自发光颜色与倍增强度 |
| | `normalScale` | `float` | `1.0` | 法线凹凸强度 |
| | `roughnessRemap` | `float[2]` | `[0.15, 0.90]` | 粗糙度线性重映射区间 `[min, max]`（`Decal` 模式取 `[0]` 作为粗糙度） |
| | `metallicRemap` | `float[2]` | `[0.0, 1.0]` | 金属度线性重映射区间 `[min, max]` |
| | `aoStrength` | `float` | `0.85` | 环境光遮蔽（AO）混合强度 `[0..1]` |
| | `wetnessSmoothness` | `float` | `0.78` | 地形图层在水岸浸润带的光滑度（第 0 层生效） |
| | `alphaCutoff` | `float` | `0.0` | `>0.001` 时自动开启 `_ALPHATEST_ON` 镂空裁剪 |
| **`mapping`** | `tileMeters` | `float` | `12.0` | 地形图层单次平铺覆盖的世界米数 |
| *(仅地形)* | `antiTilingRotateDeg` / `antiTilingBlend` | `float` | `37.0` / `0.45` | 地形双采样去平铺旋转角与混合权重（第 0 层控制全局） |
| | `heightBlendSharpness` | `float` | `0.20` | 四层高度图混合边缘锐度（第 0 层控制全局） |

### 6.2 `models/*.model.json` (`ModelSpec`)
模型规格仅包含纯视觉与骨骼挂点信息，严禁写入生命值或射程等游戏逻辑属性。
| 分组 | 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- | :--- |
| **顶层** | `category` | `string` | `"Unit"` | `"Unit"` / `"Structure"` / `"Prop"` / `"Projectile"` |
| | `meshUri` | `string` | **必填** | `pack://` `.glb` 模型路径（由 `glTFast` 异步解码并缓存原型） |
| **`transform`** | `uniformScale` | `float` | `1.0` | 视觉根节点等比缩放系数 |
| | `yawOffsetDeg` | `float` | `0.0` | 模型初始朝向修正角（度） |
| | `pivotOffset` | `float[3]` | `[0, 0, 0]` | 局部坐标偏移 `[x, y, z]` |
| **`rendering`** | `castShadows` / `receiveShadows` | `bool` | `true` / `true` | 是否投射 / 接收实时阴影 |
| **`materialSlots`** | `<slotName>` | `Dict<string, string>` | `{}` | 子网格/原始材质名到 `MaterialSpec.id` 的映射；`"*"` 或 `"Default"` 表示通配默认材质槽 |
| **`sockets`** | `turretYawBone` | `string` | `null` | 炮塔水平旋转骨骼名（由 `UnitRigDriver` 按仿真 `TurretYawDeg` 独立驱动） |
| | `muzzlePrimary` | `string[]` | `[]` | 主武器枪口骨骼节点名列表 |
| | `damageSmoke` | `string[]` | `[]` | 半血以下（`HP < 50%`）自动激活的冒烟子节点名列表 |
| **`animations`** | `<StateName>` | `Dict<string, Spec>` | `{}` | 逻辑状态（`"Idle"` / `"Move"` / `"FirePrimary"`）到 `{ "clip": "...", "loop": true }` 的映射 |

---

## 7. 生态群落与地图包：`biomes/*.biome.json` & `maps/<map_id>/`

### 7.1 `biomes/*.biome.json` (`BiomeSpec`)
- `defaultStyleId` (`string`): 地图未指定 `styleOverrideId` 时默认启用的 `StyleSpec` ID。
- `terrainLayers` (`BiomeTerrainLayerSpec[]`): 最多 4 层（对应 `splat_biomes.png` 的 `R`/`G`/`B`/`A` 通道），每项含 `channel` 与 `materialId`。
- `cliff` (`BiomeCliffSpec`): 陡坡三平面岩石配置：`materialId`、`slopeStartDeg`（默认 `26°` 开始混合）、`slopeFullDeg`（默认 `36°` 完全覆盖）、`triplanarTileMeters`（默认 `10m`）。
- `water` (`BiomeWaterSpec`): 水体光学与波浪参数：`shallowColorHex`、`deepColorHex`、`absorptionDepthMeters`、`refractionStrength`、`causticsStrength`、`foamIntensity`、`waveHeight`、`waveScale`、`waveSpeed`、`shoreWetHeightMeters`。
- `scatterPools` (`BiomeScatterPoolSpec[]`): GPU 视锥剔除实例化散射池，每项含 `id`、`modelIds`、`maxSlopeDeg`、`minAboveWaterMeters`、`densityPer100Sqm`（每百平米密度，单池上限 4096 实例）、`scaleRange`、`alignToSlope`（自动避开 `"Road"` 地表与水下区域）。

### 7.2 `maps/<map_id>/map.json` (`MapSpec`) 及二进制文件规范
| 字段 / 文件 | 类型 / 格式 | 说明 |
| :--- | :--- | :--- |
| `biomeId` / `styleOverrideId` | `string` | 关联的群落 ID 与可选风格覆盖 ID |
| `bounds` (`MapBoundsSpec`) | `object` | `widthMeters`, `heightMeters`（地图总宽高），`borderMarginMeters`（四周不可通行边界宽），`cellSizeMeters`（寻路/迷雾单格米数），`minElevationMeters`, `maxElevationMeters`（高度图 0..65535 对应的海拔范围），`hasWater`, `waterLevelMeters`（全局海平面），`fordMaxDepthMeters`（陆军可涉水最大水深，默认 `0.6m`），`minNavalDraftMeters`（海军最小吃水深度，默认 `2.0m`），`chunkSizeMeters`（地形分块网格尺寸，默认 `64m`） |
| `waterBodies[]` | `MapWaterBodySpec[]` | 局部湖泊水体：`id`, `kind`, `bounds` (`minX, minZ, maxX, maxZ`), `waterLevelMeters` |
| `dataFiles.heightmap` | `heightmap.bytes` | **16-bit 无符号小端序（`uint16 LE`）**原始高度数组，字节长度 = `gridW * gridH * 2` |
| `dataFiles.splatMask` | `splat_biomes.png` | 线性 RGBA 四通道权重贴图 |
| `dataFiles.navGrid` | `nav_static.bytes` | 可选静态导航文件（每格 2 字节：低字节 `NavCellFlags`，高字节 `surfaceId`）；若不存在则由 `NavStaticGrid.BakeFromTerrain` 根据坡度与水深自动烘焙 |
| `roads[]` | `MapRoadSpec[]` | 贴地样条公路：`id`, `fxId`（关联 `SplineRoadDecal`），`widthMeters`, `pointsXZ`（折线控制点序列，同时自动在导航网格印上 `"Road"` 加速带） |
| `placedProps[]` | `MapPlacedPropSpec[]` | 固定摆放景物：`modelId`, `position` (`[x,y,z]`), `yawDeg`, `scale` |
| `gameplayAnchors` | `object` | `spawnPoints[]`（各席位出生点：`id`, `seatIndex`, `entityId`, `positionXZ`, `yawDeg`）与 `resourceNodes[]`（矿脉坐标：`id`, `entityId`, `positionXZ`，初始储量 `15000`） |
| `tacticalTopology` | `object` | `sectorGrid`（如 `"8x8"` 对应 `A1..H8`）、`namedZones[]`（`id`, `label`, `centerXZ`, `radius`, `elevationTag`）与 `lanes[]`（战线连通图，供人类与 AI 语义寻路/选址共用） |

---

## 8. 武器、实体与特效音效：`weapons/` · `entities/` · `fx/` · `audio/`

### 8.1 `weapons/*.weapon.json` (`WeaponSpec`)
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `minRangeMeters` / `maxRangeMeters` | `float` | `0` / `32` | 最小盲区射程与最大基础射程（米） |
| `reloadSec` | `float` | `1.8` | 装填冷却时间（秒，下限 `0.1s`） |
| `damage` / `damageType` | `float` / `string` | `50` / `"ArmorPiercing"` | 单发基础伤害与伤害类型（查 `damageArmorMatrix`） |
| `targetDomains` | `string[]` | `["Land", "Naval"]` | 允许锁定的目标移动域（对空武器需包含 `"Air"`） |
| `deliveryType` | `string` | `"Ballistic"` | `"Instant"` / `"Beam"`（命中即结算）或 `"Ballistic"` / `"Guided"`（生成抛物线弹体） |
| `projectileSpeed` / `gravityMul` | `float` | `65` / `1.0` | 弹体初速（米/秒）与重力加速度倍率（基准 $g = 9.81\text{ m/s}^2$） |
| `splashRadiusMeters` | `float` | `0.0` | `>0.05` 时启用范围溅射（按中心距离线性衰减，保底 `25%`） |
| `friendlyFireMul` | `float` | `0.0` | 友军误伤倍率（`0` 无友伤；按住 `Ctrl+右键` 强制攻击或残骸坠落 `1.0` 时对友军生效） |
| `canFireWhileMoving` | `bool` | `true` | 是否允许移动中开火（`false` 时单位需停稳方可射击） |
| `fireFxId` / `impactFxId` / `fireAudioId` | `string` | `null` | 开火粒子、命中爆炸粒子（可顺带生成临时辐射/燃烧地表）与开火 3D 音效 ID |

### 8.2 `entities/*.entity.json` (`EntitySpec`)
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `displayName` / `factionId` | `string` | `""` | 单位中文/英文显示名及所属阵营 ID |
| `category` | `string` | `"Vehicle"` | 枚举：`"Infantry"` / `"Vehicle"` / `"Aircraft"` / `"Ship"` / `"Structure"` |
| `tags` | `string[]` | `[]` | 功能与建筑路由标签：`"ConstructionYard"` / `"Hub"` / `"Defense"` / `"Turret"` / `"InfantryFactory"` / `"VehicleFactory"` / `"AircraftFactory"` / `"NavalFactory"` / `"Refinery"` / `"Harvester"` |
| `modelId` | `string` | `""` | 关联的 `ModelSpec` ID |
| `iconUri` / `portraitUri` | `string` | `null` | 侧边栏 `78×64` 建造卡片图标与 M3 `161×140` 选中肖像 `pack://` 路径 |
| `cost` / `buildTimeSec` / `powerDelta` | `int`/`float`/`int` | `800`/`8`/`0` | 资金造价、基准建造耗时（秒）与电力增减（发电厂为正，耗电建筑为负） |
| `providesBuildRadiusMeters` | `float` | `0.0` | 建筑提供的己方合法建造半径（米，如建造厂 `65~70m`） |
| `isRefinery` | `bool` | `false` | 标记为矿石精炼厂，供己方采矿车返航卸矿 |
| `deployIntoEntityId` | `string` | `null` | 按 `F` 键变形的目标实体 ID（如 MCV ↔ 建造厂双向互转，保留生命百分比） |
| `harvester` (`EntityHarvesterSpec`) | `object` | `null` | 非空即启用自动采矿循环：`carryCapacity`（载矿量）、`harvestRatePerSec`、`unloadRatePerSec` |
| `prerequisites` | `string[]` | `[]` | 解锁建造所需的己方存活建筑 `id` 列表 |
| `maxHp` / `armorType` | `float` / `string` | `400` / `"MediumArmor"` | 最大生命值与护甲类型 |
| `directionalArmor` | `object` | `1.0 / 1.0 / 1.0` | 装甲朝向受伤倍率：`frontMul`（正面 $\pm 60^\circ$）、`sideMul`（侧面）、`rearMul`（背面受击增伤） |
| `footprintRadiusMeters` | `float` | `2.0` | 软体碰撞分离半径、碾压判定与弹体命中半径（米） |
| `buildingGridSize` | `int[2]` | `[2, 2]` | 建筑占用的导航网格宽高格数 `[w, h]` |
| `visionRadiusMeters` | `float` | `45.0` | 视野揭示半径（米） |
| `isStealth` / `detectStealthRadiusMeters` | `bool` / `float` | `false` / `0.0` | 常驻隐身标记（未暴露时不显示在敌方视野与雷达）与反隐探测半径（米） |
| `locomotor` (`EntityLocomotorSpec`) | `object` | 见说明 | `domain`（`"Land"`/`"Naval"`/`"Amphibious"`/`"Air"`）、`maxSpeed`（米/秒）、`turnRateDeg`（度/秒）、`crushLevel`（碾压攻击等级）、`crushableLevel`（被碾压脆弱等级，`0` 不可被碾压） |
| `weaponIds` | `string[]` | `[]` | 挂载的武器 ID 列表（支持多武器独立冷却与同时开火） |
| `spawnOnDeath` | `Spec[]` | `[]` | 死亡衍生项：`entityOrProjectileId`（残骸模型或衍生单位 ID）、`weaponId`（坠落爆炸武器 ID）、`inheritVelocity`（空中坠落是否继承水平动量） |
| `aiCard` (`EntityAiCardSpec`) | `object` | `{}` | 随 `MATCH_INIT` 发送给 AI 指挥官的战术说明书：`role`, `counters[]`, `weakTo[]`, `aiUsageHint` |

### 8.3 `fx/*.fx.json` (`FxSpec`) & `audio/*.audio.json` (`AudioSpec`)
- **`FxSpec`**：`kind`（`"ParticleBurst"` / `"SplineRoadDecal"` / `"GroundDecal"` / `"Beam"`）、`materialId`（贴花材质）、`durationSec`、`burstCount`、`startSizeRange` (`[min, max]`)、`colorStartHex`、`colorEndHex`，以及武器命中后生成临时地表的 `temporarySurfaceTag`、`temporarySurfaceRadiusMeters`、`temporarySurfaceDurationSec`。
- **`AudioSpec`**：`clips[]`（`.ogg` / `.wav` `pack://` 列表，随机抽样播放）、`volumeRange` (`[min, max]`)、`pitchRange` (`[min, max]`)、`minDistanceMeters`、`maxDistanceMeters`、`maxConcurrent`（最大并发声源上限）。

---

## 9. 侧边栏 UI 皮肤主题：`ui/*.uitheme.json` (`UiThemeSpec`)

支持阵营差异化皮肤与运行期热重载切换，由 6 大配置块组成：

1. **`colors` (`UiThemeColorsSpec`)**：
   - 面板与卡片底色：`panelBgHex`, `panelBgAlpha`, `panelTextureOpacity`, `instrumentBgHex`, `instrumentBgAlpha`, `cardBgHex`, `cardBgAlpha`, `cardDisabledBgHex`, `cardDisabledBgAlpha`, `borderHex`, `accentHex`。
   - 交互高亮与字体色：`buttonHighlightHex`, `buttonHighlightBorderHex`, `selectionCardBorderHex`, `stanceActiveBgHex`, `stanceActiveBorderHex`, `fundsTextHex`, `textHex`, `mutedTextHex`, `textShadowHex`, `textShadowAlpha`, `hotkeyTextHex`。
   - 仪表、血条与进度蒙版色：`powerSupplyHex`, `powerWarningHex`, `powerDemandHex`, `powerSliderHex`, `hpHighHex`, `hpMidHex`, `hpLowHex`, `progressVeilHex`, `progressVeilAlpha`, `progressEdgeGlowHex`, `progressEdgeGlowAlpha`, `progressBarHex`, `disabledCardTintHex`, `disabledDimAlpha`。
   - 雷达配色：`radarFrustumHex`, `radarFrustumFillAlpha`, `radarOreHex`, `radarEnemyHex`, `radarUnexploredHex`, `radarWaterHex`, `radarLandLowHex`, `radarLandHighHex`, `radarExploredDimMul`。
2. **`typography` (`UiThemeTypographySpec`)**：
   `fontUri`, `numericFontUri`（支持独立数字液晶/金属字体 `.ttf`），`fundsFontSize`, `headerFontSize`, `countFontSize`, `hotkeyFontSize`, `tooltipFontSize`, `fundsBold`, `headerBold`, `hotkeyBold`, `shadowOffsetPx`。
3. **`cardOverlay` (`UiThemeCardOverlaySpec`)**：
   `progressMode`（`"RadialClockwise"` / `"RadialCounterClockwise"` / `"VerticalTopDown"` / `"VerticalBottomUp"`）与可选底部附加进度条高度 `progressBarHeightPx`（`0..8`）。
4. **`powerMeter` (`UiThemePowerMeterSpec`)**：
   `tickCount`（`0` 为连续光柱，`>0` 如 `36` 为分段 LED 刻度）、`tickFillRatio`、`tickOffAlpha`、`tightThreshold`（余电低于该值变黄告警）、`sliderWidthPx`、`sliderHeightPx`、`barInsetX`、`barInsetY`。
5. **`layout` (`UiThemeLayoutSpec`)**：
   `sliceBorderPx`（通用九宫格边距）、`m2VerticalCapPx`（M2 垂直三宫格上下端帽高度）、`radarFrameBleedPx`、`powerFrameBleedPx`、`instrumentFrameBleedPx`（仪表外框出血像素）、`fundsTextLeftPadPx`（避让资金槽左侧货币浮雕的内边距）、`showCollapseButton`（是否启用 M1 左下台阶折叠按钮）。
6. **`textures` (`UiThemeTexturesSpec`)**：
   - 模块底板与弹窗框：`m1PanelBgUri`, `m2PanelBgUri`, `m3PanelBgUri`, `m4PanelBgUri`, `windowFrameUri`, `tooltipFrameUri`, `modalFrameUri`。
   - 四态按钮底座：`buttonNormalUri`, `buttonAvailableUri`, `buttonHoverUri`, `buttonActiveUri`。
   - 仪表与卡片框：`radarBgUri`, `radarFrameUri`, `fundsBgUri`, `powerBarFrameUri`, `powerBarFillUri`, `powerSliderUri`, `titleBarFrameUri`, `hpBarFillUri`, `portraitFrameUri`, `emptySlotUri`, `cardFrameUri`, `cardHoverFrameUri`, `cardSelectedFrameUri`, `progressVeilUri`, `factionEmblemUri`, `collapseIconUri`, `collapseIconOnUri`。
   - 图标字典：
     - `categoryIconUris` / `categoryIconOnUris`：键为 `"Buildings"`, `"Defenses"`, `"Infantry"`, `"Vehicles"`。
     - `toolIconUris`：键为 `"Sell"`, `"Power"`, `"Repair"`, `"Menu"`。
     - `skillIconUris`（M3 主动技能）：键为 `"Deploy"`, `"Pack"`。
     - `auxButtonUris`（M4 战术与姿态栏）：键为 `"AttackMove"`, `"Planning"`, `"Stop"`, `"Formation"`, `"Aggressive"`, `"Guard"`, `"HoldGround"`, `"HoldFire"`。
