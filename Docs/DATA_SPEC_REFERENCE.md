# CNC_V0 数据配置与参数完整手册（v2）

本文档与 `Assets/_Engine/Core/Specs/*.cs`、`Assets/_Engine/MapData/MapSpecs.cs` 及 `ContentPacks/_schemas/*.schema.json`（全部 14 份完整嵌套 Draft 2020-12 Schema）严格一一对应。修改 C# Spec 字段后可运行 `python Tools/generate_schemas.py` 自动同步全部 Schema，并运行 `python Tools/validate_packs.py` 执行深合并 + 嵌套字段 + 全注册表交叉引用离线校验。

---

## 1. 通用规范与增量覆盖语法

### 1.1 必填元字段与 URI 规则
- 除 `pack.json` 外，所有数据 JSON 均实现 `IIdentifiableSpec`：
  - `schemaVersion` (`int`, **必填**): 固定为 `1`（报错 `CNC-SCHEMA-001`）。
  - `id` (`string`, **必填**): 全局唯一逻辑标识符（报错 `CNC-SCHEMA-002`）。
  - `extends` (`string | null`, 可选): 同类别父记录 `id`，支持跨包单亲深层继承（上限 16 层，循环检测 `CNC-MERGE-CYCLE`）。
- 所有外部二进制/贴图/模型/字体/音频路径统一使用 `pack://` 相对虚拟路径，由最高优先级的挂载包优先解析；严禁 `..`、Windows 盘符、UNC 路径或 NUL 字节。
- 未知或拼写错误的字段名（包含嵌套对象与数组元素内字段）会在加载与离线校验时触发 `CNC-JSON-UNKNOWN`。

### 1.2 数组增量补丁指令（`$mergeBy` / `$remove`）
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

位于 `ContentPacks/<pack_folder>/pack.json`（以 `_` 开头的目录如 `_schemas` 自动忽略）。
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `schemaVersion` | `int` | `1` | 固定为 `1` |
| `id` | `string` | **必填** | 内容包唯一标识 |
| `displayName` | `string` | 同 `id` | 显示名称 |
| `priority` | `int` | `0` | 挂载优先级；数值越大优先级越高 |

---

## 3. 全局法则与键位配置：`configs/global_rules.json` & `configs/keybindings.json`

### 3.1 `configs/global_rules.json` (`GlobalRulesSpec`)
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `simTickHz` | `int` | `20` | 权威仿真步进频率（`20` = `50ms/tick`） |
| `startingFunds` | `int` | `5000` | 对局默认初始资金（取代原硬编码） |
| `defaultOreNodeValue` | `float` | `12000.0` | 地图矿脉节点默认初始矿石储量 |
| `extraFactorySpeedBonus` | `float` | `0.35` | 每多一座同类型工厂的单队列建造加速倍率 |
| `lowPowerSpeedMul` | `float` | `0.50` | 低电状态下生产建造速度倍率 |
| `sellRefundRatio` | `float` | `0.50` | `Z` 键卖除建筑基础返款比例（最终返款按当前血量比缩放） |
| `repairHpPerSec` | `float` | `45.0` | `C` 键持续修理每秒恢复生命值 |
| `repairCostPerHpRatio` | `float` | `0.50` | 修理从 0%→100% 血量总计消耗原造价的比例 |
| `retreatHpRatio` | `float` | `0.28` | `RetreatBelowHp` 战术姿态触发自动撤退的血量阈值 |
| `oreGrowthIntervalSec` | `float` | `3.5` | 矿石周期性生长与扩边触发间隔（秒） |
| `oreGrowthPerPulse` | `float` | `180.0` | 单次脉冲为活跃矿脉恢复与萌发的矿石储量 |
| `oreMaxCapacityMul` | `float` | `1.65` | 矿脉再生最高储量相对初始值的倍率上限 |
| `oreDamageToValueMul` | `float` | `3.2` | 武器轰击矿簇时伤害值折算扣减矿石储量的系数 |
| `alwaysShowPrimaryBadge` | `bool` | `true` | 是否在建造厂/主要生产建筑上常驻 `[主要]` 徽章 |
| `defaultDeathFxId` | `string` | `"fx_cannon_explosion"` | 实体被毁时默认播放的粒子特效 ID（必须在 `fx/` 中存在） |
| `productionTabs` | `ProductionTabSpec[]` | `[]` | 侧边栏动态建造页签定义：`id`, `displayName`, `hotkeyAction`, `isStructureTab`, `entityCategories[]`, `requiredTags[]`, `excludedTags[]`, `producerTags[]` |
| `damageArmorMatrix` | `Dict<string, Dict<string, float>>` | `{}` | 伤害类型 × 护甲类型伤害倍率矩阵 |
| `surfaceRules` | `SurfaceRuleSpec[]` | `[]` | 静态/动态地表规则（`surfaceTag`, `speedMulByDomain`, `hazardDps`, `hazardDamageType`, `coverDamageMul`） |
| `elevationRules` | `ElevationCombatRulesSpec` | — | 高地压制参数（`elevationThresholdMeters`, `highGroundRangeBonusMeters`, `highGroundDamageMul`, `lowToHighDamageMul`） |
| `cameraControls` | `CameraControlRulesSpec` | — | RTS 镜头参数（`minHeightMeters`: `24`, `maxHeightMeters`: `420`, `defaultHeightMeters`: `95`, `minPitchDeg`: `32`, `maxPitchDeg`: `62`, `fieldOfViewDeg`: `26`, `defaultYawDeg`: `0`, `defaultPitchDeg`: `48`, `panSpeedMetersPerSec`: `135`, `zoomSpeed`: `24`） |

### 3.2 `configs/keybindings.json` (`KeybindingsSpec`)
全部局内热键外部参数化，热重载即刻生效：
| 字段名 | 类型 | 默认值 | 说明 |
| :--- | :--- | :--- | :--- |
| `toolModeBehavior` | `string` | `"CursorToggle"` | `"CursorToggle"`（经典 RA3 光标连续点击模式，右键/Esc 退出）或 `"InstantOnSelected"`（立即作用于已选建筑，无选中时切光标模式） |
| `bindings` | `Dict<string, string>` | 见下表 | 逻辑动作名到 `UnityEngine.InputSystem.Key` 名称的映射 |

内置标准动作键：`SellMode` (`Z`), `TogglePowerMode` (`X`), `RepairMode` (`C`), `TabBuildings` (`Q`), `TabDefenses` (`W`), `TabInfantry` (`E`), `TabVehicles` (`R`), `AttackMove` (`A`), `Stop` (`S`), `Deploy` (`F`), `FocusHome` (`Space`), `PauseMenu` (`Escape`), `ToggleLookDev` (`F1`), `ToggleFog` (`F9`)。

---

## 4. 阵营、配色与视觉风格：`factions/` · `palettes/` · `styles/`

- **`palettes/house_colors.json` (`HouseColorPaletteSpec`)**：`slots[]` 定义 `slot`, `id`, `primaryHex`, `accentHex`。
- **`factions/*.faction.json` (`FactionSpec`)**：`displayName`, `uiThemeId`, `startingEntityId`（三阵营现均以可展开 MCV 开局）, `defaultColorSlot`。
- **`styles/*.style.json` (`StyleSpec`)**：
  - `lighting`: `sunAzimuthDeg`, `sunElevationDeg`, `normalizeGroundIrradiance`（按正午太阳高度角自动维持水平照度恒定）, `sunColorHex`, `sunIntensity`, `fillLight1` (`azimuthDeg`, `elevationDeg`, `colorHex`, `intensity`), `ambientSkyHex`, `ambientEquatorHex`, `ambientGroundHex`, `iblIntensity`, `shadowStrength`。
  - `colorGrading`: `tonemapper` (`ACES`/`Neutral`/`None`), `postExposure`, `contrast`, `saturation`, `whiteBalanceTemp`。
  - `readability`: `terrainSaturationMul`, `terrainLumaClamp`, `propSaturationMul`, `unitSaturationMul`, `houseColorSaturationMul`, `unitRimHighlight`。
  - `atmosphere`: `fogStartMeters`, `fogEndMeters`, `fogHeightFalloff`, `fogColorHex`, `cloudShadowTexture`, `cloudShadowScaleMeters`, `cloudShadowStrength`, `cloudShadowVelocity`。

---

## 5. 材质与纯视觉模型：`materials/*.mat.json` & `models/*.model.json`

- **`MaterialSpec`**：`shaderProfile` (`UnitBuilding`/`TerrainLayer`/`PropInstanced`/`Decal`), `workflow` (`StandardOrm`/`SpecRemap`), `textures` (`albedo`, `normal`, `orm`, `height`, `specular`, `houseMask`, `emissive`), `pbr` (`albedoTintHex`, `targetAlbedoHex` WYSIWYG 线性目标反照率校准, `emissiveTintHex`, `emissiveIntensity`, `normalScale`, `roughnessRemap`, `metallicRemap`, `aoStrength`, `wetnessSmoothness`, `alphaCutoff`), `mapping` (`tileMeters`, `antiTilingRotateDeg`, `antiTilingBlend`, `heightBlendSharpness`)。
  - 注：当 `shaderProfile == "PropInstanced"` 且 `alphaCutoff > 0.001` 时，`MaterialPool` 自动为树叶开启双面渲染（`Cull = Off`）与风摆参数，并保留树干背向剔除与静态锚定。
- **`ModelSpec`**：`category` (`Unit`/`Structure`/`Prop`/`Projectile`), `meshUri` (`pack://*.glb`), `transform` (`uniformScale`, `yawOffsetDeg`, `pivotOffset`), `rendering` (`castShadows`, `receiveShadows`), `materialSlots`（支持多子网格材质名精确映射或 `"*"` 通配）, `sockets` (`turretYawBone`, `muzzlePrimary[]`, `damageSmoke[]`), `animations`（由 Unity `Playables` 驱动）。

---

## 6. 生态群落与参数化地图：`biomes/*.biome.json` & `maps/<map_id>/map.json`

### 6.1 `biomes/*.biome.json` (`BiomeSpec`)
- `defaultStyleId`、`terrainLayers[]`（4 通道 `R/G/B/A` → `materialId`）、`cliff`（`materialId`, `slopeStartDeg`, `slopeFullDeg`, `triplanarTileMeters`）、`water`（深浅水色、吸收深度、折射、焦散、三带白浪泡沫、波浪参数、湿润岸线高度）、`scatterPools[]`（`id`, `modelIds[]` 现全部引用 `model_nature_*` 真实 CC0 多子网格树木/灌木/蕨类/岩石 `.glb`, `maxSlopeDeg`, `minAboveWaterMeters`, `densityPer100Sqm`, `scaleRange`, `alignToSlope`）。

### 6.2 `maps/<map_id>/map.json` (`MapSpec`)
- **基础字段**：`displayName`, `biomeId`（改此项即可一键全图换肤）, `styleOverrideId`, `bounds` (`MapBoundsSpec`：含 `widthMeters`, `heightMeters`, `cellSizeMeters` 默认 `1.0`, `waterLevelMeters`, `hasWater` 等), `waterBodies[]`, `roads[]`, `placedProps[]`, `gameplayAnchors` (`spawnPoints[]`, `resourceNodes[]` 含 `oreKind`: `"Gold"`/`"Gem"` 与 `valueMultiplier`), `tacticalTopology` (`sectorGrid`, `namedZones[]`, `lanes[]`)。
- **纯 C# 参数化合成配方 `generator` (`MapGeneratorSpec`)**：
  当 `generator.enabled == true` 时无需任何预烘焙二进制文件，运行期纯 C# 合成全部地貌/Splat/导航：
  - 顶层：`enabled`, `archetype`（`CoastalRiverMountain` / `ArchipelagoCauseways` / `SymmetricValley` / `AridBasin` / `FrozenFront`）, `seed`, `heightmapResolution`（默认 `257`，支持高精 `513`/`1025`）, `splatResolution`（默认 `512`，支持 `1024`）, `baseElevationMeters`, `macroNoiseAmpMeters`, `mountainStartInlandMeters`, `mountainPeakBoostMeters`, `clearSiteRadiusMeters`。
  - `coast` (`MapGeneratorCoastSpec`)：`enabled`, `seaFloorMeters`, `beachElevationDelta`, `inlandBluffDelta`, `coastlineOffsetMeters`, `coastWarpMeters`。
  - `river` (`MapGeneratorRiverSpec`)：`enabled`, `centerOffsetX`, `slopeXPerZ`, `meanderAmpMeters`, `meanderFreq`, `bankInnerMeters`, `bankOuterMeters`, `riverBedMeters`, `causewayStartXZ`, `causewayEndXZ`, `causewayWidthMeters`, `causewayHeightMeters`, `fordCenterXZ`, `fordRadiusMeters`, `fordBedMeters`。
  - `plateaus[]` (`MapGeneratorPlateauSpec`)：`id`, `centerXZ`, `radiusMeters`, `falloffMeters`, `heightMeters`, `blendWeight`, `warpMeters`, `scaleX`, `scaleZ`。
  - `islands[]` (`MapGeneratorIslandSpec`)：`id`, `centerXZ`, `halfSizeXZ`, `rotationDeg`, `cornerRadiusMeters`, `falloffMeters`, `heightMeters`, `innerGrassRatio`（用于 `ArchipelagoCauseways` 多岛屿群岛布局）。
  - `causeways[]` (`MapGeneratorCausewaySpec`)：`startXZ`, `endXZ`, `widthMeters`, `heightMeters`（连接各岛屿的陆军堤道桥）。
  - `forestGroves[]` (`MapGeneratorGroveSpec`)：`centerXZ`, `radiusMeters`, `density`（同时驱动腐殖林地 Splat、`ForestCover` 地表标签与真树林密集群落）。
  - `convoyRoadSplines[]`：`List<List<float[]>>`（Catmull-Rom 车队主干道，自动刷出砂石路 Splat 与 `"Road"` 加速带）。
- **传统二进制模式（可选）**：当 `generator` 为空或 `enabled == false` 时读取 `dataFiles.heightmap`（`uint16 LE`）、`dataFiles.splatMask` 与可选 `dataFiles.navGrid`（支持新 3 字节完整 16-bit `NavCellFlags` + `surfaceId` 及旧 2 字节格式兼容）。

---

## 7. 武器、实体、特效与音效：`weapons/` · `entities/` · `fx/` · `audio/`

- **`WeaponSpec`**：`minRangeMeters`, `maxRangeMeters`, `reloadSec`, `damage`, `damageType`, `targetDomains[]`, `deliveryType` (`Instant`/`Ballistic`/`Hitscan`/`Beam`/`Missile`), `projectileSpeed`, `gravityMul`, `splashRadiusMeters`, `friendlyFireMul`, `canFireWhileMoving`, `fireFxId`, `impactFxId`, `fireAudioId`。
- **`EntitySpec`**：`displayName`, `factionId`, `category` (`Infantry`/`Vehicle`/`Aircraft`/`Ship`/`Naval`/`Structure`), `tags[]`, `modelId`, `iconUri`, `portraitUri`, `cost`, `buildTimeSec`, `powerDelta`, `providesBuildRadiusMeters`, `isRefinery`, `deployIntoEntityId`, `harvester`, `prerequisites[]`, `maxHp`, `armorType`, `directionalArmor`, `footprintRadiusMeters`, `buildingGridSize`, `visionRadiusMeters`, `detectStealthRadiusMeters`, `isStealth`, `locomotor` (`domain`, `maxSpeed`, `turnRateDeg`, `crushLevel`, `crushableLevel`), `weaponIds[]`, `spawnOnDeath[]`, `aiCard`。
- **`FxSpec`**：`kind` (`ParticleBurst`/`Decal`/`SplineRoadDecal`/`Trail`/`Beam`), `materialId`, `durationSec`, `burstCount`, `startSizeRange`, `colorStartHex`, `colorEndHex`, `temporarySurfaceTag`, `temporarySurfaceRadiusMeters`, `temporarySurfaceDurationSec`。
- **`AudioSpec`**：`clips[]`, `volumeRange`, `pitchRange`, `minDistanceMeters`, `maxDistanceMeters`, `maxConcurrent`（按 `audioId` 独立限流，绝不抢占正在播放的其他音效声道）。

---

## 8. UI Toolkit 皮肤主题：`ui/*.uitheme.json` (`UiThemeSpec`)

由 `Cnc.UI.UiThemeBinder` 热绑定到 Unity 6 `UI Toolkit` 面板，包含 6 大配置块：
1. **`colors`**：面板/仪器/卡片/按钮/电力管/血条/进度蒙版/雷达配色与透明度。
2. **`typography`**：`fontUri`, `numericFontUri`, 各级字号、加粗与阴影偏移。
3. **`cardOverlay`**：`progressMode` (`RadialClockwise`/`VerticalTopDown`/`VerticalBottomUp`), `progressBarHeightPx`。
4. **`powerMeter`**：`tickCount`, `tickFillRatio`, `tickOffAlpha`, `tightThreshold`, `sliderWidthPx`, `sliderHeightPx`, `barInsetX`, `barInsetY`。
5. **`layout`**：`uiScale`, `sidebarWidthPx`（默认 `260` / M1 顶部悬挑 `316`）, `radarSizePx`（默认 `272`，具体主题可在 JSON 覆盖）, `showTopToolBar`（默认 `false`，顶部按钮已由 `Z/X/C` 热键取代）, `cardCols`, `cardRows`, `cardWidthPx`, `cardHeightPx`, `cardGapPx`, `powerBarWidthPx`, `sliceBorderPx`, `m2VerticalCapPx`, `radarFrameBleedPx`, `powerFrameBleedPx`, `instrumentFrameBleedPx`, `fundsTextLeftPadPx`, `showCollapseButton`, `showTabHotkeyBadge`, `hideCostWhenConstructing`, `tabIconPaddingPx`, `commandIconPaddingPx`。
6. **`labels`**（`UiThemeLabelsSpec`）：完全外部化的 HUD 与菜单中文文本字典（`readyBadge`, `primarySuffix`, `powerOfflineSuffix`, `repairingSuffix`, `pauseMenuTitle`, `commandTexts` 等）。
7. **`textures`**：面板/边框/按钮/仪表贴图 URI、`cursorSellUri` / `cursorPowerUri` / `cursorRepairUri`（`Z/X/C` 模式自定义光标），以及各类图标字典。
