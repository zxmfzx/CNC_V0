using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    /// <summary>
    /// Authoritative 20Hz RTS simulation kernel orchestrating modular subsystems:
    /// SeatCommandProcessor, ProductionSystem, HarvesterSystem, StructureOperationsSystem,
    /// LocomotionCrushSystem, CombatBallisticsSystem, and Fog-of-War.
    /// Zero UnityEngine / Rendering coupling.
    /// </summary>
    public sealed class SimulationWorld
    {
        public const float DefaultFixedDeltaSec = 0.05f;
        public const float DefaultAirCruiseHeightMeters = 9.5f;

        private ContentDatabase _db;
        private readonly LoadedMapPackage _map;
        private CombatRuleLookup _rules;
        private readonly SpatialHashGrid _spatialHash = new SpatialHashGrid(10f);
        private readonly List<SimEntity> _queryScratch = new List<SimEntity>(32);
        private readonly List<SimEntity> _visibleReflexScratch = new List<SimEntity>(32);

        private readonly Dictionary<int, SeatRuntime> _seats = new Dictionary<int, SeatRuntime>();
        private readonly List<SimEntity> _entities = new List<SimEntity>(256);
        private readonly Dictionary<int, SimEntity> _entityById = new Dictionary<int, SimEntity>(256);
        private readonly List<SimProjectile> _projectiles = new List<SimProjectile>(128);
        private readonly List<SimResourceNode> _resourceNodes = new List<SimResourceNode>(16);
        private readonly List<SimOrePatch> _orePatches = new List<SimOrePatch>(1536);
        private readonly List<SimEnvObstacle> _envObstacles = new List<SimEnvObstacle>(256);
        private readonly Dictionary<int, SimEnvObstacle> _envObstacleById = new Dictionary<int, SimEnvObstacle>(256);
        private readonly List<SimBridgeSegment> _bridgeSegments = new List<SimBridgeSegment>(64);
        private readonly Dictionary<int, SimBridgeSegment> _bridgeById = new Dictionary<int, SimBridgeSegment>(64);
        private readonly List<DynamicSurfaceZone> _dynamicSurfaces = new List<DynamicSurfaceZone>(16);
        private readonly List<SimEvent> _tickEvents = new List<SimEvent>(64);

        private readonly SeatCommandProcessor _commandProcessor;
        private readonly ProductionSystem _productionSystem;
        private readonly HarvesterSystem _harvesterSystem;
        private readonly StructureOperationsSystem _structureOpsSystem;
        private readonly LocomotionCrushSystem _locomotionSystem;
        private readonly CombatBallisticsSystem _combatSystem;
        private readonly SquadNavigationSystem _squadNavSystem;

        private int _nextEntityId = 1;
        private int _nextCreatedOrder = 1;
        private int _nextProjectileId = 1;
        private float _hazardAccumulator;
        private float _oreGrowthAccumulator;

        public ContentDatabase Database => _db;
        public LoadedMapPackage Map => _map;
        public CombatRuleLookup Rules => _rules;
        public long WorldTick { get; private set; }
        public float MatchTimeSec { get; private set; }
        public IReadOnlyList<SimEntity> Entities => _entities;
        public IReadOnlyList<SimProjectile> Projectiles => _projectiles;
        public IReadOnlyList<SimResourceNode> ResourceNodes => _resourceNodes;
        public IReadOnlyList<SimOrePatch> OrePatches => _orePatches;
        public IReadOnlyList<SimEnvObstacle> EnvObstacles => _envObstacles;
        public IReadOnlyList<SimBridgeSegment> BridgeSegments => _bridgeSegments;
        public IReadOnlyList<SimEvent> LastTickEvents => _tickEvents;
        public SpatialHashGrid SpatialGrid => _spatialHash;

        internal SpatialHashGrid SpatialHash => _spatialHash;
        internal SparseFlowFieldCache FlowFields { get; } = new SparseFlowFieldCache();
        internal List<SimEntity> QueryScratch => _queryScratch;
        internal SquadNavigationSystem SquadNav => _squadNavSystem;

        public SimulationWorld(ContentDatabase db, LoadedMapPackage map)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _map = map ?? throw new ArgumentNullException(nameof(map));
            _rules = new CombatRuleLookup(_db.GlobalRules);

            _spatialHash.ConfigureBounds(_map.Terrain.WorldWidthMeters, _map.Terrain.WorldHeightMeters);

            _commandProcessor = new SeatCommandProcessor(this);
            _productionSystem = new ProductionSystem(this);
            _harvesterSystem = new HarvesterSystem(this);
            _structureOpsSystem = new StructureOperationsSystem(this);
            _locomotionSystem = new LocomotionCrushSystem(this);
            _combatSystem = new CombatBallisticsSystem(this);
            _squadNavSystem = new SquadNavigationSystem(this);

            InitializeMapResourceNodes();
            InitializeMapEnvironmentObstacles();
            InitializeMapBridgeSegments();
        }

        public void ReloadDatabase(ContentDatabase newDb)
        {
            if (newDb == null) return;
            _db = newDb;
            _rules = new CombatRuleLookup(_db.GlobalRules);

            for (int i = 0; i < _entities.Count; i++)
            {
                var ent = _entities[i];
                if (_db.Entities.TryGetHandle(ent.Spec.Id, out var newHandle))
                {
                    float hpRatio = ent.MaxHp > 0f ? ent.Hp / ent.MaxHp : 1f;
                    var updatedSpec = _db.Entities[newHandle];
                    ent.Handle = newHandle;
                    ent.Spec = updatedSpec;
                    ent.MaxHp = Math.Max(1f, updatedSpec.MaxHp);
                    ent.Hp = Math.Min(ent.MaxHp, ent.MaxHp * hpRatio);
                    int wCount = updatedSpec.WeaponIds?.Count ?? 0;
                    if (ent.WeaponCooldowns.Length != wCount)
                    {
                        ent.WeaponCooldowns = new float[wCount];
                    }
                }
            }
        }

        private void InitializeMapEnvironmentObstacles()
        {
            _envObstacles.Clear();
            _envObstacleById.Clear();

            BiomeSpec biome = null;
            if (!string.IsNullOrEmpty(_map.Spec.BiomeId))
            {
                _db.Biomes.TryGetById(_map.Spec.BiomeId, out biome);
            }
            if (biome == null && _db.Biomes.Count > 0) biome = _db.Biomes[0];
            if (biome == null) return;

            var placements = EnvironmentLayoutSolver.SolveBiomeScatter(biome, _map);
            for (int i = 0; i < placements.Count; i++)
            {
                var p = placements[i];
                if (p.ObstacleId <= 0) continue;
                var obs = new SimEnvObstacle(
                    p.ObstacleId,
                    p.PoolId,
                    p.Tier,
                    p.Position,
                    p.YawDeg,
                    p.Scale,
                    p.FootprintRadiusMeters,
                    p.MaxHp,
                    p.CrushableLevel,
                    p.StumpModelId);
                _envObstacles.Add(obs);
                _envObstacleById[obs.ObstacleId] = obs;
                SyncEnvObstacleNavBlock(obs);
            }
        }

        private void InitializeMapBridgeSegments()
        {
            _bridgeSegments.Clear();
            _bridgeById.Clear();

            EnvironmentLayoutSolver.SolveBridgeLayout(_map.Spec, out var segments, out _);
            for (int i = 0; i < segments.Count; i++)
            {
                var s = segments[i];
                var seg = new SimBridgeSegment(
                    s.BridgeId,
                    s.CausewayIndex,
                    s.Center,
                    s.DirectionXZ,
                    s.HalfLengthMeters,
                    s.HalfWidthMeters,
                    s.WidthScale,
                    s.LengthScale);
                _bridgeSegments.Add(seg);
                _bridgeById[seg.BridgeId] = seg;
            }
        }

        public bool TryGetEnvObstacle(int obstacleId, out SimEnvObstacle obstacle) =>
            _envObstacleById.TryGetValue(obstacleId, out obstacle);

        public bool TryGetBridgeSegment(int bridgeId, out SimBridgeSegment segment) =>
            _bridgeById.TryGetValue(bridgeId, out segment);

        public SimBridgeSegment FindBridgeAt(Float3 worldPos, float extraMargin = 1.5f)
        {
            SimBridgeSegment best = null;
            float bestDistSq = float.MaxValue;
            for (int i = 0; i < _bridgeSegments.Count; i++)
            {
                var seg = _bridgeSegments[i];
                if (!seg.ContainsXZ(worldPos.X, worldPos.Z, extraMargin)) continue;
                float dx = seg.Center.X - worldPos.X;
                float dz = seg.Center.Z - worldPos.Z;
                float dSq = dx * dx + dz * dz;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = seg;
                }
            }
            return best;
        }

        public SimEnvObstacle FindNearestAliveObstacle(Float3 worldPos, float maxRadiusMeters)
        {
            SimEnvObstacle best = null;
            float bestDistSq = maxRadiusMeters * maxRadiusMeters;
            for (int i = 0; i < _envObstacles.Count; i++)
            {
                var obs = _envObstacles[i];
                if (!obs.IsAlive) continue;
                float dx = obs.Position.X - worldPos.X;
                float dz = obs.Position.Z - worldPos.Z;
                float dSq = dx * dx + dz * dz;
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    best = obs;
                }
            }
            return best;
        }

        internal void SyncEnvObstacleNavBlock(SimEnvObstacle obs)
        {
            if (obs == null) return;
            bool shouldBlock = obs.IsAlive;
            if (obs.IsRegisteredBlocking == shouldBlock) return;

            float cellSize = Math.Max(0.25f, _map.Spec.Bounds?.CellSizeMeters ?? 1f);
            int cells = Math.Max(1, (int)Math.Round((obs.FootprintRadiusMeters * 1.65f) / cellSize, MidpointRounding.AwayFromZero));
            var cell = _map.Terrain.WorldToCell(obs.Position.X, obs.Position.Z);
            int delta = shouldBlock ? 1 : -1;

            if (obs.Tier == EnvPropLayerTier.HardBlocker)
            {
                _map.Nav.AddHardObstacleBlock(cell, cells, cells, delta);
            }
            else if (obs.Tier == EnvPropLayerTier.SoftBlocker)
            {
                _map.Nav.AddSoftObstacleBlock(cell, cells, cells, delta);
            }
            obs.IsRegisteredBlocking = shouldBlock;
        }

        public bool DestroyEnvObstacle(SimEnvObstacle obs, Float3 hitDir, int sourceEntityId = -1, int ownerSeatId = 0, string reasonTag = "Blast")
        {
            if (obs == null || !obs.IsAlive) return false;
            obs.Hp = 0f;
            obs.LastHitDirection = hitDir.LengthSquared > 1e-4f ? hitDir.Normalized() : new Float3(1f, 0f, 0f);
            SyncEnvObstacleNavBlock(obs);
            EmitEvent(new SimEvent(
                SimEventKind.EnvObstacleDestroyed,
                WorldTick,
                ownerSeatId,
                sourceEntityId,
                obs.ObstacleId,
                reasonTag,
                obs.Position,
                obs.LastHitDirection));
            return true;
        }

        public int DamageEnvObstaclesAt(Float3 impactPos, float radiusMeters, float rawDamage, Float3 hitDir, int sourceEntityId = -1, int ownerSeatId = 0)
        {
            if (rawDamage <= 0f || radiusMeters <= 0f || _envObstacles.Count == 0) return 0;
            int affected = 0;
            for (int i = 0; i < _envObstacles.Count; i++)
            {
                var obs = _envObstacles[i];
                if (!obs.IsAlive) continue;
                float dx = obs.Position.X - impactPos.X;
                float dz = obs.Position.Z - impactPos.Z;
                float effR = radiusMeters + obs.FootprintRadiusMeters;
                float dSq = dx * dx + dz * dz;
                if (dSq > effR * effR) continue;

                float dist = (float)Math.Sqrt(dSq);
                float falloff = Math.Max(0.35f, 1f - dist / Math.Max(0.5f, effR));
                obs.Hp = Math.Max(0f, obs.Hp - rawDamage * falloff);
                affected++;
                if (!obs.IsAlive)
                {
                    Float3 pushDir = dist > 0.05f ? new Float3(dx / dist, 0f, dz / dist) : hitDir;
                    obs.Hp = 0.1f; // allow DestroyEnvObstacle transition
                    DestroyEnvObstacle(obs, pushDir, sourceEntityId, ownerSeatId, "Blast");
                }
            }
            return affected;
        }

        public int DamageBridgesAt(Float3 impactPos, float radiusMeters, float rawDamage, int sourceEntityId = -1, int ownerSeatId = 0)
        {
            if (rawDamage <= 0f || radiusMeters <= 0f || _bridgeSegments.Count == 0) return 0;
            int affected = 0;
            for (int i = 0; i < _bridgeSegments.Count; i++)
            {
                var seg = _bridgeSegments[i];
                if (seg.IsDestroyed) continue;
                if (!seg.ContainsXZ(impactPos.X, impactPos.Z, radiusMeters)) continue;

                seg.Hp = Math.Max(0f, seg.Hp - rawDamage);
                affected++;
                if (seg.Hp <= 0.01f)
                {
                    DestroyBridgeSegment(seg, sourceEntityId, ownerSeatId);
                }
            }
            return affected;
        }

        public bool DestroyBridgeSegment(SimBridgeSegment seg, int sourceEntityId = -1, int ownerSeatId = 0)
        {
            if (seg == null || seg.IsDestroyed) return false;
            seg.Hp = 0f;
            seg.IsDestroyed = true;
            ApplyBridgeNavState(seg, destroyed: true);

            // 桥梁炸断瞬间，桥面上所有纯陆地单位随坍塌坠海销毁（两栖与空军幸存）
            for (int i = 0; i < _entities.Count; i++)
            {
                var ent = _entities[i];
                if (!ent.IsAlive) continue;
                string dom = ent.Spec.Locomotor?.Domain ?? "Land";
                if (!string.Equals(dom, "Land", StringComparison.OrdinalIgnoreCase)) continue;
                if (seg.ContainsXZ(ent.Position.X, ent.Position.Z, extraMargin: 0.25f))
                {
                    ent.Hp = 0f;
                }
            }

            EmitEvent(new SimEvent(
                SimEventKind.BridgeDestroyed,
                WorldTick,
                ownerSeatId,
                sourceEntityId,
                seg.BridgeId,
                "BridgeDestroyed",
                seg.Center));
            return true;
        }

        public bool TryRepairBridge(int bridgeId, int seatId, out string message)
        {
            message = "未找到目标桥梁段。";
            if (!_bridgeById.TryGetValue(bridgeId, out var seg)) return false;
            if (!seg.IsDestroyed && seg.Hp >= seg.MaxHp - 0.5f)
            {
                message = "该桥段完好无损，无需维修。";
                return false;
            }

            int cost = seg.IsDestroyed
                ? seg.RepairCost
                : Math.Max(25, (int)Math.Round(seg.RepairCost * (1f - seg.Hp / Math.Max(1f, seg.MaxHp))));

            SeatRuntime seat = null;
            if (seatId > 0 && _seats.TryGetValue(seatId, out seat))
            {
                if (seat.Funds < cost)
                {
                    message = $"资金不足：修复桥段需要 ${cost}，当前仅有 ${seat.Funds}。";
                    return false;
                }
                seat.Funds -= cost;
            }

            bool wasDestroyed = seg.IsDestroyed;
            seg.IsDestroyed = false;
            seg.Hp = seg.MaxHp;
            if (wasDestroyed)
            {
                ApplyBridgeNavState(seg, destroyed: false);
            }

            EmitEvent(new SimEvent(
                SimEventKind.BridgeRepaired,
                WorldTick,
                seatId,
                -1,
                seg.BridgeId,
                "BridgeRepaired",
                seg.Center));
            message = wasDestroyed ? $"已修复断裂桥段 #{seg.BridgeId}（花费 ${cost}）" : $"已加固受损桥段 #{seg.BridgeId}（花费 ${cost}）";
            return true;
        }

        private void ApplyBridgeNavState(SimBridgeSegment seg, bool destroyed)
        {
            float extent = (float)Math.Sqrt(seg.HalfLengthMeters * seg.HalfLengthMeters + seg.HalfWidthMeters * seg.HalfWidthMeters) + 1.5f;
            var minCell = _map.Terrain.WorldToCell(seg.Center.X - extent, seg.Center.Z - extent);
            var maxCell = _map.Terrain.WorldToCell(seg.Center.X + extent, seg.Center.Z + extent);
            int x0 = Math.Min(minCell.X, maxCell.X);
            int x1 = Math.Max(minCell.X, maxCell.X);
            int z0 = Math.Min(minCell.Y, maxCell.Y);
            int z1 = Math.Max(minCell.Y, maxCell.Y);

            _map.Nav.SetBridgeCellsDestroyed(x0, z0, x1, z1, (cx, cz) =>
            {
                var wp = _map.Terrain.CellToWorld(cx, cz);
                return seg.ContainsXZ(wp.X, wp.Y, extraMargin: 0.35f);
            }, destroyed);
        }

        private void InitializeMapResourceNodes()
        {
            var nodes = _map.Spec.GameplayAnchors?.ResourceNodes;
            if (nodes == null) return;
            float defaultOre = _db.GlobalRules != null && _db.GlobalRules.DefaultOreNodeValue > 0f
                ? _db.GlobalRules.DefaultOreNodeValue
                : 15000f;

            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.PositionXZ == null || n.PositionXZ.Length < 2) continue;
                float x = n.PositionXZ[0];
                float z = n.PositionXZ[1];
                float y = _map.Terrain.SampleHeight(x, z);
                float val = defaultOre * Math.Max(0.1f, n.ValueMultiplier);
                bool isGem = string.Equals(n.OreKind, "Gems", StringComparison.OrdinalIgnoreCase);
                var simNode = new SimResourceNode(n.Id, new Float3(x, y, z), val, isGem);
                int nodeIndex = _resourceNodes.Count;
                _resourceNodes.Add(simNode);
                PopulateResourceNodePatches(simNode, nodeIndex);
            }
        }

        public SimResourceNode AddResourceNode(string nodeId, Float3 position, float initialValue = 15000f)
        {
            var node = new SimResourceNode(nodeId, position, initialValue);
            int nodeIndex = _resourceNodes.Count;
            _resourceNodes.Add(node);
            PopulateResourceNodePatches(node, nodeIndex);
            return node;
        }

        private void PopulateResourceNodePatches(SimResourceNode node, int veinIndex)
        {
            bool isGrandMap = Math.Min(_map.Terrain.WorldWidthMeters, _map.Terrain.WorldHeightMeters) >= 750f;
            float maxSpreadR = isGrandMap ? 21.5f : 10.2f;
            float minInnerR = 2.6f;
            int totalSlots = isGrandMap ? 180 : 64;
            int initialActiveTarget = isGrandMap ? 112 : 42;
            const float goldenAngle = 2.39996323f;

            node.MaxSpreadRadiusMeters = maxSpreadR + 0.5f;
            node.OnPatchAmountChanged = SyncOrePatchBlock;

            int seed = StableStringHash(node.NodeId) ^ (veinIndex * 7919 + 131);
            var rng = new Random(seed);
            var candidates = new List<(float Dist, float X, float Z, Float3 Scale, float Yaw, int Variant)>(totalSlots);

            for (int idx = 0; idx < totalSlots; idx++)
            {
                float frac = (idx + 0.35f) / totalSlots;
                float theta = idx * goldenAngle + (float)(rng.NextDouble() * 2.0 - 1.0) * 0.24f;
                float organicEdge = 0.90f + 0.14f * (float)Math.Sin(theta * 3f + veinIndex * 1.7f);
                float rawR = minInnerR + (maxSpreadR * organicEdge - minInnerR) * (float)Math.Sqrt(frac) +
                             (float)(rng.NextDouble() * 2.0 - 1.0) * 0.38f;
                float radius = Math.Max(minInnerR, Math.Min(maxSpreadR + 0.4f, rawR));

                float wx = node.Position.X + (float)Math.Cos(theta) * radius;
                float wz = node.Position.Z + (float)Math.Sin(theta) * radius;

                var cell = _map.Terrain.WorldToCell(wx, wz);
                var flags = _map.Nav.GetFlags(cell.X, cell.Y);
                if ((flags & NavCellFlags.PassableLand) == 0 || (flags & NavCellFlags.Cliff) != 0)
                {
                    continue;
                }

                float sBase = isGrandMap ? 1.18f : 0.92f;
                float radialFrac = radius / Math.Max(1f, maxSpreadR);
                float sizeTier = radialFrac < 0.38f
                    ? LerpF(1.22f, 1.52f, (float)rng.NextDouble())
                    : (radialFrac < 0.72f ? LerpF(0.95f, 1.24f, (float)rng.NextDouble()) : LerpF(0.72f, 0.96f, (float)rng.NextDouble()));
                float sx = sBase * sizeTier * LerpF(0.86f, 1.16f, (float)rng.NextDouble());
                float sy = sBase * sizeTier * LerpF(0.82f, 1.32f, (float)rng.NextDouble());
                float sz = sBase * sizeTier * LerpF(0.86f, 1.16f, (float)rng.NextDouble());

                int variant = 0;
                if (node.IsGemVein)
                {
                    double roll = rng.NextDouble();
                    if (roll < 0.50) variant = 1;
                    else if (roll < 0.80) variant = 2;
                }

                candidates.Add((radius, wx, wz, new Float3(sx, sy, sz), (float)rng.NextDouble() * 360f, variant));
            }

            candidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));
            if (candidates.Count == 0) return;

            int activeCount = Math.Min(candidates.Count, Math.Max(1, initialActiveTarget));
            float weightSum = 0f;
            var weights = new float[activeCount];
            for (int k = 0; k < activeCount; k++)
            {
                float t = (float)k / Math.Max(1, activeCount - 1);
                weights[k] = 1.35f - 0.65f * t;
                weightSum += weights[k];
            }

            float avgSlotCap = Math.Max(160f, (node.InitialValue / activeCount) * 1.45f);
            for (int k = 0; k < candidates.Count; k++)
            {
                var c = candidates[k];
                float wy = _map.Terrain.SampleHeight(c.X, c.Z);
                float initAmt = k < activeCount ? node.InitialValue * (weights[k] / Math.Max(1e-3f, weightSum)) : 0f;
                float maxAmt = Math.Max(avgSlotCap, initAmt * 1.25f);

                var patch = new SimOrePatch(
                    _orePatches.Count,
                    veinIndex,
                    node.IsGemVein,
                    c.Variant,
                    new Float3(c.X, wy, c.Z),
                    c.Yaw,
                    c.Scale,
                    maxAmt,
                    initAmt);
                _orePatches.Add(patch);
                node.Patches.Add(patch);
                SyncOrePatchBlock(patch);
            }
        }

        internal void SyncOrePatchBlock(SimOrePatch patch)
        {
            if (patch == null) return;
            bool shouldBlock = patch.IsActive;
            if (patch.IsRegisteredBlocking == shouldBlock) return;

            float cellSize = Math.Max(0.25f, _map.Spec.Bounds?.CellSizeMeters ?? 1f);
            int blockCells = Math.Max(1, (int)Math.Round(2.0f / cellSize, MidpointRounding.AwayFromZero));
            var cell = _map.Terrain.WorldToCell(patch.Position.X, patch.Position.Z);
            _map.Nav.AddOreFootprintBlock(cell, blockCells, blockCells, shouldBlock ? 1 : -1);
            patch.IsRegisteredBlocking = shouldBlock;
        }

        public void ClearOreInFootprint(Float3 centerPos, float widthMeters, float heightMeters, float suppressSec = 30f)
        {
            float halfW = widthMeters * 0.5f + 0.6f;
            float halfH = heightMeters * 0.5f + 0.6f;

            for (int n = 0; n < _resourceNodes.Count; n++)
            {
                var node = _resourceNodes[n];
                float maxSpan = node.MaxSpreadRadiusMeters + Math.Max(halfW, halfH) + 2f;
                if (DistanceXZ(centerPos, node.Position) > maxSpan) continue;

                for (int i = 0; i < node.Patches.Count; i++)
                {
                    var p = node.Patches[i];
                    if (Math.Abs(p.Position.X - centerPos.X) <= halfW &&
                        Math.Abs(p.Position.Z - centerPos.Z) <= halfH)
                    {
                        p.SuppressRegrowUntilSec = Math.Max(p.SuppressRegrowUntilSec, MatchTimeSec + suppressSec);
                        if (p.IsActive)
                        {
                            p.Amount = 0f;
                            SyncOrePatchBlock(p);
                        }
                    }
                }
            }
        }

        public SimOrePatch FindNearestActiveOrePatch(Float3 worldPos, float maxRadiusMeters)
        {
            SimOrePatch best = null;
            float bestDistSq = maxRadiusMeters * maxRadiusMeters;

            for (int n = 0; n < _resourceNodes.Count; n++)
            {
                var node = _resourceNodes[n];
                float maxCheck = node.MaxSpreadRadiusMeters + maxRadiusMeters + 2f;
                if (DistanceXZ(worldPos, node.Position) > maxCheck) continue;

                for (int i = 0; i < node.Patches.Count; i++)
                {
                    var p = node.Patches[i];
                    if (!p.IsActive) continue;
                    float dx = p.Position.X - worldPos.X;
                    float dz = p.Position.Z - worldPos.Z;
                    float dSq = dx * dx + dz * dz;
                    if (dSq <= bestDistSq)
                    {
                        bestDistSq = dSq;
                        best = p;
                    }
                }
            }
            return best;
        }

        public int DamageOreAt(Float3 impactPos, float radiusMeters, float rawWeaponDamage, float suppressSec = 18.0f)
        {
            if (rawWeaponDamage <= 0f || radiusMeters <= 0f) return 0;
            float dmgToVal = Math.Max(0.5f, _db.GlobalRules?.OreDamageToValueMul ?? 3.2f);
            float baseValueDamage = rawWeaponDamage * dmgToVal;
            int affected = 0;

            for (int n = 0; n < _resourceNodes.Count; n++)
            {
                var node = _resourceNodes[n];
                if (DistanceXZ(impactPos, node.Position) > node.MaxSpreadRadiusMeters + radiusMeters + 2f) continue;

                for (int i = 0; i < node.Patches.Count; i++)
                {
                    var p = node.Patches[i];
                    if (!p.IsActive) continue;
                    float dx = p.Position.X - impactPos.X;
                    float dz = p.Position.Z - impactPos.Z;
                    float d = (float)Math.Sqrt(dx * dx + dz * dz);
                    float effR = radiusMeters + p.CollisionRadius;
                    if (d > effR) continue;

                    float falloff = Math.Max(0.35f, 1f - d / Math.Max(0.5f, effR));
                    p.Amount = Math.Max(0f, p.Amount - baseValueDamage * falloff);
                    p.SuppressRegrowUntilSec = Math.Max(p.SuppressRegrowUntilSec, MatchTimeSec + suppressSec);
                    SyncOrePatchBlock(p);
                    affected++;
                }
            }
            return affected;
        }

        internal float HarvestOreFromPatch(SimOrePatch patch, float requestedAmount)
        {
            if (patch == null || !patch.IsActive || requestedAmount <= 0f) return 0f;
            float mined = Math.Min(patch.Amount, requestedAmount);
            patch.Amount -= mined;
            if (patch.Amount <= 0.5f) patch.Amount = 0f;
            SyncOrePatchBlock(patch);
            return mined;
        }

        private void TickOreGrowth(float dt)
        {
            float interval = Math.Max(0.5f, _db.GlobalRules?.OreGrowthIntervalSec ?? 3.5f);
            _oreGrowthAccumulator += dt;
            if (_oreGrowthAccumulator < interval) return;
            _oreGrowthAccumulator -= interval;

            float pulseBudget = Math.Max(10f, _db.GlobalRules?.OreGrowthPerPulse ?? 180f);
            float maxCapMul = Math.Max(1.0f, _db.GlobalRules?.OreMaxCapacityMul ?? 1.65f);
            float cellSize = Math.Max(0.25f, _map.Spec.Bounds?.CellSizeMeters ?? 1f);
            int blockCells = Math.Max(1, (int)Math.Round(2.0f / cellSize, MidpointRounding.AwayFromZero));

            for (int n = 0; n < _resourceNodes.Count; n++)
            {
                var node = _resourceNodes[n];
                if (node.Patches.Count == 0) continue;
                float cap = node.InitialValue * maxCapMul;
                if (node.RemainingValue >= cap - 1f) continue;

                // RA2 ore drill rule: central ore drill slowly enriches existing clusters and spreads outward!
                float remainingPulse = Math.Min(pulseBudget, cap - node.RemainingValue);
                float enrichBudget = remainingPulse * 0.65f;
                for (int i = 0; i < node.Patches.Count && enrichBudget > 1f; i++)
                {
                    var p = node.Patches[i];
                    if (!p.IsActive || p.Amount >= p.MaxAmount - 0.5f) continue;
                    float add = Math.Min(Math.Min(p.MaxAmount - p.Amount, 45f), enrichBudget);
                    p.Amount += add;
                    enrichBudget -= add;
                    remainingPulse -= add;
                }

                int sprouted = 0;
                for (int i = 0; i < node.Patches.Count && remainingPulse > 15f && sprouted < 2; i++)
                {
                    var p = node.Patches[i];
                    if (p.IsActive || MatchTimeSec < p.SuppressRegrowUntilSec) continue;

                    var cell = _map.Terrain.WorldToCell(p.Position.X, p.Position.Z);
                    if (_map.Nav.IsOccupiedByBuilding(cell.X, cell.Y) || !CanSproutClearOfStructures(cell, blockCells))
                    {
                        continue;
                    }

                    float seedAmt = Math.Min(p.MaxAmount * 0.40f, remainingPulse);
                    p.Amount = seedAmt;
                    SyncOrePatchBlock(p);
                    remainingPulse -= seedAmt;
                    sprouted++;
                }
            }
        }

        private bool CanSproutClearOfStructures(Int2 centerCell, int footprintCells)
        {
            int half = footprintCells / 2;
            for (int dz = -half; dz <= half; dz++)
            {
                for (int dx = -half; dx <= half; dx++)
                {
                    int cx = centerCell.X + dx;
                    int cz = centerCell.Y + dz;
                    if (!_map.Nav.InBounds(cx, cz) || _map.Nav.IsOccupiedByBuilding(cx, cz))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static float LerpF(float a, float b, float t) => a + (b - a) * t;

        private static int StableStringHash(string s)
        {
            if (string.IsNullOrEmpty(s)) return 19;
            unchecked
            {
                int h = 23;
                for (int i = 0; i < s.Length; i++) h = h * 31 + s[i];
                return h;
            }
        }

        public IPlayerSeat RegisterSeat(int seatId, string factionId, int houseColorSlot, bool isHuman, int startingFunds = 5000)
        {
            int tw = _map.Terrain.GridWidth;
            int th = _map.Terrain.GridHeight;
            // Keep FoW grid capped at ~256x256 (e.g. 4m/cell on 1024m grand maps, matching RA3/SC2/BAR LOS grids -> 15-60x faster!)
            int fogStride = Math.Max(1, (int)Math.Ceiling(Math.Max(tw, th) / 256.0));
            int fogW = (tw + fogStride - 1) / fogStride;
            int fogH = (th + fogStride - 1) / fogStride;
            var seat = new SeatRuntime(this, seatId, factionId, houseColorSlot, isHuman, startingFunds,
                fogW, fogH, fogStride);
            _seats[seatId] = seat;
            return seat;
        }

        public bool TryGetSeat(int seatId, out IPlayerSeat seat)
        {
            if (_seats.TryGetValue(seatId, out var runtime))
            {
                seat = runtime;
                return true;
            }
            seat = null;
            return false;
        }

        public bool TryGetEntity(int entityId, out SimEntity entity) => _entityById.TryGetValue(entityId, out entity);

        public SimEntity SpawnEntity(string defId, int ownerSeatId, Float3 position, float yawDeg = 0f, bool snapToGround = true)
        {
            if (!_db.Entities.TryGetHandle(defId, out var handle))
            {
                return null;
            }

            var spec = _db.Entities[handle];
            Float3 finalPos = position;
            string domain = spec.Locomotor?.Domain ?? "Land";
            if (snapToGround)
            {
                if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    float surfaceY = GridPathfinder.SampleDomainElevation(_map.Terrain, "Amphibious", position.X, position.Z);
                    finalPos = new Float3(position.X, Math.Max(position.Y, surfaceY + DefaultAirCruiseHeightMeters), position.Z);
                }
                else
                {
                    float baseY = GridPathfinder.SampleDomainElevation(_map.Terrain, domain, position.X, position.Z);
                    finalPos = new Float3(position.X, baseY, position.Z);
                }
            }

            if (string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase))
            {
                yawDeg = NormalizeCardinalYawDeg(yawDeg);
            }

            var entity = new SimEntity(_nextEntityId++, handle, spec, ownerSeatId, finalPos, yawDeg)
            {
                CreatedOrder = _nextCreatedOrder++
            };
            _entities.Add(entity);
            _entityById[entity.EntityId] = entity;

            if (entity.IsStructure)
            {
                float cellSize = _map.Spec.Bounds?.CellSizeMeters ?? 1f;
                GetRotatedStructureFootprintMeters(spec, yawDeg, out float wm, out float hm);
                GetRotatedStructureGridSize(spec, yawDeg, cellSize, out int fw, out int fh);
                var cell = _map.Terrain.WorldToCell(finalPos.X, finalPos.Z);
                _map.Nav.SetFootprintOccupied(cell, fw, fh, occupied: true);
                ClearOreInFootprint(finalPos, wm, hm, suppressSec: 30f);
            }

            if ((entity.IsStructure || spec.PowerDelta != 0) && _seats.TryGetValue(ownerSeatId, out var seat))
            {
                seat.RecalculatePower(_entities);
            }

            EmitEvent(new SimEvent(SimEventKind.EntitySpawned, WorldTick, ownerSeatId, entity.EntityId, -1, defId, finalPos));
            SyncSingleEntityFog(entity);
            return entity;
        }

        private void SyncSingleEntityFog(SimEntity ent)
        {
            if (ent == null || !ent.IsAlive || !_seats.TryGetValue(ent.OwnerSeatId, out var seat)) return;
            float cellSize = Math.Max(0.5f, _map.Spec.Bounds?.CellSizeMeters ?? 1f);
            float highGroundDelta = _db.GlobalRules.ElevationRules?.ElevationThresholdMeters ?? 2.8f;
            float effCellSize = cellSize * seat.Fog.CellStride;
            var tCell = _map.Terrain.WorldToCell(ent.Position.X, ent.Position.Z);
            var cell = seat.Fog.TerrainToFogCell(tCell.X, tCell.Y);
            int radiusCells = Math.Max(1, (int)Math.Ceiling(ent.Spec.VisionRadiusMeters / effCellSize));
            int detCells = ent.Spec.DetectStealthRadiusMeters > 0.1f
                ? Math.Max(1, (int)Math.Ceiling(ent.Spec.DetectStealthRadiusMeters / effCellSize))
                : 0;
            bool isAir = string.Equals(ent.Spec.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase);
            seat.Fog.SyncEntityVisionIncremental(
                ent.EntityId, _map.Terrain, _map.Nav, cell.X, cell.Y,
                radiusCells, detCells, ent.Position.Y, isAir, highGroundDelta);
        }

        public void AddDynamicSurfaceZone(string surfaceTag, Float2 centerXZ, float radiusMeters, float durationSec)
        {
            if (string.IsNullOrWhiteSpace(surfaceTag) || radiusMeters <= 0f || durationSec <= 0f) return;
            _dynamicSurfaces.Add(new DynamicSurfaceZone(surfaceTag, centerXZ, radiusMeters, durationSec));
        }

        public SimProjectile SpawnBallisticProjectile(
            int ownerSeatId,
            string weaponId,
            string visualModelId,
            Float3 startPos,
            Float3 initialVelocity)
        {
            if (!_db.Weapons.TryGetById(weaponId, out var wpn))
            {
                return null;
            }

            return AddInternalProjectile(ownerSeatId, -1, wpn, visualModelId, startPos, initialVelocity, -1);
        }

        internal SimProjectile AddInternalProjectile(
            int ownerSeatId,
            int sourceEntityId,
            WeaponSpec wpn,
            string visualModelId,
            Float3 startPos,
            Float3 initialVelocity,
            int targetEntityId)
        {
            var proj = new SimProjectile(
                _nextProjectileId++,
                ownerSeatId,
                sourceEntityId,
                wpn,
                visualModelId,
                startPos,
                initialVelocity,
                targetEntityId);
            _projectiles.Add(proj);
            return proj;
        }

        public void Step(float fixedDt = DefaultFixedDeltaSec)
        {
            _tickEvents.Clear();
            WorldTick++;
            MatchTimeSec += fixedDt;

            _spatialHash.Rebuild(_entities);

            TickDynamicSurfaces(fixedDt);
            TickPendingDeploys();
            TickTransformations(fixedDt);
            _productionSystem.Tick(fixedDt, _seats, _entities);
            _structureOpsSystem.Tick(fixedDt, _seats, _entities);
            _harvesterSystem.Tick(fixedDt, _seats, _entities, _resourceNodes);
            TickTacticalReflexes();
            _squadNavSystem.Tick(_entities);
            _locomotionSystem.Tick(fixedDt, _entities, _spatialHash, _queryScratch);
            TickTerrainHazards(fixedDt);
            TickOreGrowth(fixedDt);
            _combatSystem.TickWeapons(fixedDt, _entities, _spatialHash, _queryScratch);
            _combatSystem.TickProjectiles(fixedDt, _projectiles, _spatialHash, _queryScratch);
            CleanupDeadEntities();
            // In massive battles (>400 units), refresh incremental FoW at 5Hz (every 4th tick = 200ms latency, 4x faster!)
            if (_entities.Count <= 400 || (WorldTick & 3L) == 0L)
            {
                RefreshAllSeatFog();
            }
        }

        public bool IsEntityTargetableBySeat(int seatId, SimEntity target)
        {
            if (target == null || !target.IsAlive || target.OwnerSeatId == seatId || target.OwnerSeatId == 0)
            {
                return false;
            }

            if (_seats.TryGetValue(seatId, out var seat))
            {
                var tCell = _map.Terrain.WorldToCell(target.Position.X, target.Position.Z);
                var cell = seat.Fog.TerrainToFogCell(tCell.X, tCell.Y);
                if (seat.Fog.GetCellVisibility(cell.X, cell.Y) != VisibilityState.Visible)
                {
                    return false;
                }
                if (target.Spec.IsStealth && !seat.Fog.IsStealthDetectedAt(cell.X, cell.Y))
                {
                    return false;
                }
            }
            return true;
        }

        internal void EmitEvent(SimEvent ev) => _tickEvents.Add(ev);

        internal SeatObservationSnapshot CaptureObservationForSeat(SeatRuntime seat)
        {
            var authoritative = new List<SimEntitySnapshot>(_entities.Count);
            for (int i = 0; i < _entities.Count; i++)
            {
                if (_entities[i].IsAlive)
                {
                    authoritative.Add(_entities[i].ToSnapshot(MatchTimeSec));
                }
            }

            var filtered = FogOfWarFilter.FilterEntitiesForSeat(seat.Fog, _map.Terrain, authoritative, MatchTimeSec);
            return new SeatObservationSnapshot
            {
                SeatId = seat.SeatId,
                WorldTick = WorldTick,
                MatchTimeSec = MatchTimeSec,
                Economy = seat.BuildEconomyState(_entities),
                VisibleEntities = filtered
            };
        }

        internal CommandAck ValidateCommandForSeat(SeatRuntime seat, SeatCommand cmd) =>
            _commandProcessor.Validate(seat, cmd);

        internal CommandAck ExecuteCommandForSeat(SeatRuntime seat, SeatCommand cmd) =>
            _commandProcessor.Execute(seat, cmd);

        internal bool SetEntityMoveGoal(SimEntity ent, Float3 dest, bool attackMove)
        {
            float cellSize = _map.Spec.Bounds?.CellSizeMeters ?? 1f;
            int reqClearance = NavStaticGrid.ComputeUnitClearanceCells(ent.Spec.FootprintRadiusMeters, cellSize);
            int budget = Math.Max(65536, _map.Nav.Width * 96);
            var path = GridPathfinder.FindPath(
                _map.Terrain, _map.Nav, ent.Position, dest,
                ent.Spec.Locomotor?.Domain ?? "Land", budget, reqClearance);
            ent.Waypoints.Clear();
            ent.ActiveFlowFieldId = 0;
            bool hasPath = path.Count > 0;
            if (hasPath)
            {
                ent.Waypoints.AddRange(path);
                ent.IsMoveSettled = false;
            }
            else
            {
                // Unreachable destination (e.g. across cliff/ocean with no legal route): settle cleanly instead of ramming edge
                ent.IsMoveSettled = true;
            }
            ent.WaypointIndex = 0;
            ent.TargetEntityId = -1;
            ent.MoveGroupId = 0;
            ent.GroupArrivalRadius = 0f;
            ent.BlockedNearGoalTimerSec = 0f;
            ent.AttackMoveActive = attackMove;
            ent.AttackMoveDestination = dest;
            return hasPath;
        }

        private void TickDynamicSurfaces(float dt)
        {
            for (int i = _dynamicSurfaces.Count - 1; i >= 0; i--)
            {
                _dynamicSurfaces[i].RemainingSec -= dt;
                if (_dynamicSurfaces[i].RemainingSec <= 0f)
                {
                    _dynamicSurfaces.RemoveAt(i);
                }
            }
        }

        private void TickTacticalReflexes()
        {
            float retreatRatio = Math.Max(0.05f, Math.Min(0.95f, _db.GlobalRules?.RetreatHpRatio ?? 0.28f));

            for (int i = 0; i < _entities.Count; i++)
            {
                var unit = _entities[i];
                if (!unit.IsAlive || unit.IsStructure || unit.ReflexStance == TacticalReflexStance.Default)
                    continue;

                WeaponSpec primaryWpn = null;
                if (unit.Spec.WeaponIds != null && unit.Spec.WeaponIds.Count > 0)
                {
                    _db.Weapons.TryGetById(unit.Spec.WeaponIds[0], out primaryWpn);
                }

                float queryR = Math.Max(unit.Spec.VisionRadiusMeters, primaryWpn?.MaxRangeMeters ?? 30f);
                _spatialHash.QueryCircleXZ(unit.Position, queryR, _queryScratch);

                // Strictly filter out enemies concealed in Fog-of-War or undetected stealth!
                _visibleReflexScratch.Clear();
                for (int q = 0; q < _queryScratch.Count; q++)
                {
                    var cand = _queryScratch[q];
                    if (IsEntityTargetableBySeat(unit.OwnerSeatId, cand))
                    {
                        _visibleReflexScratch.Add(cand);
                    }
                }

                Float3 retreatAnchor = FindSeatAnchorPosition(unit.OwnerSeatId);
                TacticalReflexExecutor.ExecuteEntityMicro(unit, primaryWpn, _visibleReflexScratch, retreatAnchor, _map.Terrain, retreatRatio);
            }
        }

        private void TickPendingDeploys()
        {
            for (int i = _entities.Count - 1; i >= 0; i--)
            {
                var ent = _entities[i];
                if (!ent.IsAlive || !ent.PendingDeployActive || ent.IsTransforming) continue;

                string targetId = ent.Spec.DeployIntoEntityId;
                if (string.IsNullOrWhiteSpace(targetId) || !_db.Entities.TryGetById(targetId, out var targetDef))
                {
                    ent.PendingDeployActive = false;
                    continue;
                }

                float reach = Math.Max(3.4f, ent.Spec.FootprintRadiusMeters + 1.85f);
                float dist = DistanceXZ(ent.Position, ent.PendingDeployTargetPos);
                if (dist <= reach)
                {
                    float cellSize = _map.Spec.Bounds?.CellSizeMeters ?? 1f;
                    float cardinalYaw = NormalizeCardinalYawDeg(ent.PendingDeployYawDeg);
                    GetRotatedStructureGridSize(targetDef, cardinalYaw, cellSize, out int fw, out int fh);
                    bool onWater = string.Equals(targetDef.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
                    var snapped = SnapStructurePlacementXZ(ent.PendingDeployTargetPos.X, ent.PendingDeployTargetPos.Z);
                    var cell = _map.Terrain.WorldToCell(snapped.X, snapped.Y);
                    ent.PendingDeployActive = false;

                    if (_map.Nav.CanPlaceFootprint(cell, fw, fh, onWater))
                    {
                        float surfaceY = GridPathfinder.SampleDomainElevation(_map.Terrain, onWater ? "Naval" : "Land", snapped.X, snapped.Y);
                        Float3 finalDeployPos = new Float3(snapped.X, surfaceY, snapped.Y);
                        BeginOrCompleteDeployAt(ent, targetDef, finalDeployPos, cardinalYaw);
                    }
                    else
                    {
                        ent.Waypoints.Clear();
                        ent.WaypointIndex = 0;
                        ent.ActiveFlowFieldId = 0;
                        ent.IsMoveSettled = true;
                    }
                }
                else if (!ent.HasActiveNavigation)
                {
                    // Unit gave up / blocked before reaching remote deploy target
                    ent.PendingDeployActive = false;
                }
            }
        }

        internal void BeginOrCompleteDeployAt(SimEntity deployer, EntitySpec targetDef, Float3 deployPos, float cardinalYaw)
        {
            if (deployer == null || !deployer.IsAlive || targetDef == null) return;
            bool targetIsStruct = string.Equals(targetDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
            float resolvedYaw = targetIsStruct ? NormalizeCardinalYawDeg(cardinalYaw) : deployer.YawDeg;

            deployer.PendingDeployActive = false;
            deployer.Waypoints.Clear();
            deployer.WaypointIndex = 0;
            deployer.ActiveFlowFieldId = 0;
            deployer.TargetEntityId = -1;
            deployer.ForceAttackActive = false;
            deployer.ForceAttackGroundActive = false;
            deployer.Position = new Float3(deployPos.X, deployer.Position.Y, deployPos.Z);
            deployer.PrevPosition = deployer.Position;
            deployer.YawDeg = resolvedYaw;
            deployer.PrevYawDeg = resolvedYaw;

            if (deployer.Spec.DeployTransitionDurationSec > 0.05f &&
                !string.IsNullOrWhiteSpace(deployer.Spec.DeployTransitionModelId))
            {
                deployer.TransformTargetDefId = targetDef.Id;
                deployer.TransformModelId = deployer.Spec.DeployTransitionModelId;
                deployer.TransformElapsedSec = 0f;
                deployer.TransformDurationSec = deployer.Spec.DeployTransitionDurationSec;
                deployer.TransformReverse = deployer.Spec.DeployTransitionReverse;
            }
            else
            {
                CompleteEntityTransformImmediate(deployer, targetDef.Id);
            }
        }

        private void TickTransformations(float dt)
        {
            for (int i = _entities.Count - 1; i >= 0; i--)
            {
                var ent = _entities[i];
                if (!ent.IsAlive || !ent.IsTransforming) continue;

                ent.TransformElapsedSec += dt;
                if (ent.TransformElapsedSec >= ent.TransformDurationSec)
                {
                    CompleteEntityTransformImmediate(ent, ent.TransformTargetDefId);
                }
            }
        }

        internal void CompleteEntityTransformImmediate(SimEntity deployer, string targetId)
        {
            if (deployer == null || !deployer.IsAlive || string.IsNullOrWhiteSpace(targetId)) return;
            if (!_seats.TryGetValue(deployer.OwnerSeatId, out var seat)) return;

            float hpRatio = deployer.MaxHp > 0f ? deployer.Hp / deployer.MaxHp : 1f;
            Float3 deployPos = deployer.Position;
            float yaw = deployer.YawDeg;
            if (_db.Entities.TryGetById(targetId, out var targetSpec) &&
                string.Equals(targetSpec.Category, "Structure", StringComparison.OrdinalIgnoreCase))
            {
                var snapped = SnapStructurePlacementXZ(deployPos.X, deployPos.Z);
                deployPos = new Float3(snapped.X, deployPos.Y, snapped.Y);
                yaw = NormalizeCardinalYawDeg(yaw);
            }
            int preservedOrder = deployer.CreatedOrder;
            var oldPrimaryCat = ResolvePrimaryCategory(deployer.Spec);
            bool wasPrimary = oldPrimaryCat != PrimaryBuildingCategory.None &&
                seat.GetPrimaryEntityId(oldPrimaryCat) == deployer.EntityId;

            RemoveEntityImmediate(deployer);
            var spawned = SpawnEntity(targetId, seat.SeatId, deployPos, yaw);
            if (spawned != null)
            {
                spawned.Hp = Math.Max(1f, spawned.MaxHp * hpRatio);
                spawned.CreatedOrder = preservedOrder;
                if (wasPrimary && ResolvePrimaryCategory(spawned.Spec) == oldPrimaryCat)
                {
                    seat.SetPrimaryEntityId(oldPrimaryCat, spawned.EntityId);
                }
                EmitEvent(new SimEvent(SimEventKind.EntityDeployed, WorldTick, seat.SeatId, spawned.EntityId, deployer.EntityId, targetId, deployPos));
            }
        }

        private void TickTerrainHazards(float dt)
        {
            _hazardAccumulator += dt;
            if (_hazardAccumulator < 0.5f) return;
            float hazardStep = _hazardAccumulator;
            _hazardAccumulator = 0f;

            for (int i = 0; i < _entities.Count; i++)
            {
                var ent = _entities[i];
                if (!ent.IsAlive) continue;
                if (string.Equals(ent.Spec.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase)) continue;

                string surfaceTag = ResolveSurfaceTagAt(ent.Position);
                float dmg = _rules.ComputeTerrainHazardDamage(surfaceTag, ent.Spec.ArmorType, hazardStep);
                if (dmg > 0f)
                {
                    ent.Hp -= dmg;
                    ent.LastDamagedSec = MatchTimeSec;
                }
            }
        }

        private void CleanupDeadEntities()
        {
            for (int i = _entities.Count - 1; i >= 0; i--)
            {
                var ent = _entities[i];
                if (ent.IsAlive) continue;

                EmitEvent(new SimEvent(SimEventKind.EntityDestroyed, WorldTick, ent.OwnerSeatId,
                    ent.EntityId, -1, ent.Spec.Id, ent.Position));

                if (ent.Spec.SpawnOnDeath != null)
                {
                    for (int s = 0; s < ent.Spec.SpawnOnDeath.Count; s++)
                    {
                        var spawn = ent.Spec.SpawnOnDeath[s];
                        if (!string.IsNullOrEmpty(spawn.WeaponId) && _db.Weapons.TryGetById(spawn.WeaponId, out var deathWpn))
                        {
                            float groundY = _map.Terrain.SampleHeight(ent.Position.X, ent.Position.Z);
                            bool isAirborne = ent.Position.Y > groundY + 1.0f && deathWpn.GravityMul > 0.01f;
                            if (isAirborne)
                            {
                                Float3 vel = spawn.InheritVelocity ? ent.Velocity : Float3.Zero;
                                AddInternalProjectile(ent.OwnerSeatId, ent.EntityId, deathWpn, spawn.EntityOrProjectileId,
                                    ent.Position, vel, -1);
                            }
                            else
                            {
                                _combatSystem.ApplyWeaponImpact(ent.OwnerSeatId, ent.EntityId, deathWpn, ent.Position,
                                    Float3.Up, null, _spatialHash, _queryScratch);
                            }
                        }
                        else if (!string.IsNullOrEmpty(spawn.EntityOrProjectileId) && _db.Entities.ContainsId(spawn.EntityOrProjectileId))
                        {
                            SpawnEntity(spawn.EntityOrProjectileId, ent.OwnerSeatId, ent.Position, ent.YawDeg);
                        }
                    }
                }

                RemoveEntityAtIndex(i);
            }
        }

        internal void RemoveEntityImmediate(SimEntity ent)
        {
            if (ent == null) return;
            ent.Hp = 0f;
            int idx = _entities.IndexOf(ent);
            if (idx >= 0) RemoveEntityAtIndex(idx);
        }

        private void RemoveEntityAtIndex(int index)
        {
            var ent = _entities[index];
            var primaryCat = ResolvePrimaryCategory(ent.Spec);
            List<ProductionQueueItem> orphanedQueue = null;
            if (ent.ProductionQueue.Count > 0)
            {
                orphanedQueue = new List<ProductionQueueItem>(ent.ProductionQueue);
                ent.ProductionQueue.Clear();
            }

            if (ent.IsStructure)
            {
                float cellSize = _map.Spec.Bounds?.CellSizeMeters ?? 1f;
                GetRotatedStructureGridSize(ent.Spec, ent.YawDeg, cellSize, out int fw, out int fh);
                var cell = _map.Terrain.WorldToCell(ent.Position.X, ent.Position.Z);
                _map.Nav.SetFootprintOccupied(cell, fw, fh, occupied: false);
            }

            _entityById.Remove(ent.EntityId);
            _entities.RemoveAt(index);

            if (_seats.TryGetValue(ent.OwnerSeatId, out var seat))
            {
                seat.RecalculatePower(_entities);
                if (primaryCat != PrimaryBuildingCategory.None && seat.GetPrimaryEntityId(primaryCat) == ent.EntityId)
                {
                    seat.ClearPrimaryEntityId(primaryCat);
                }
                if (orphanedQueue != null && primaryCat != PrimaryBuildingCategory.None)
                {
                    var nextPrimary = primaryCat == PrimaryBuildingCategory.MainBase
                        ? GetPrimaryConstructionYard(ent.OwnerSeatId)
                        : GetPrimaryBuilding(ent.OwnerSeatId, primaryCat);
                    if (nextPrimary != null)
                    {
                        for (int q = 0; q < orphanedQueue.Count; q++)
                        {
                            nextPrimary.ProductionQueue.Enqueue(orphanedQueue[q]);
                        }
                    }
                    else
                    {
                        // Last factory of this category was destroyed/sold: refund queued items so funds never vanish!
                        for (int q = 0; q < orphanedQueue.Count; q++)
                        {
                            int refund = orphanedQueue[q].PaidCost;
                            if (refund <= 0 && _db.Entities.TryGetById(orphanedQueue[q].DefId, out var qDef))
                            {
                                refund = qDef.Cost;
                            }
                            seat.Funds += refund;
                        }
                    }
                }
            }
        }

        internal void RefreshAllSeatFog()
        {
            float cellSize = Math.Max(0.5f, _map.Spec.Bounds?.CellSizeMeters ?? 1f);
            float highGroundDelta = _db.GlobalRules.ElevationRules?.ElevationThresholdMeters ?? 2.8f;

            foreach (var seat in _seats.Values)
            {
                seat.Fog.BeginIncrementalVisionUpdate();
            }

            for (int i = 0; i < _entities.Count; i++)
            {
                var ent = _entities[i];
                if (!ent.IsAlive) continue;
                if (!_seats.TryGetValue(ent.OwnerSeatId, out var seat)) continue;

                float effCellSize = cellSize * seat.Fog.CellStride;
                var tCell = _map.Terrain.WorldToCell(ent.Position.X, ent.Position.Z);
                var cell = seat.Fog.TerrainToFogCell(tCell.X, tCell.Y);
                int radiusCells = Math.Max(1, (int)Math.Ceiling(ent.Spec.VisionRadiusMeters / effCellSize));
                int detCells = ent.Spec.DetectStealthRadiusMeters > 0.1f
                    ? Math.Max(1, (int)Math.Ceiling(ent.Spec.DetectStealthRadiusMeters / effCellSize))
                    : 0;
                bool isAir = string.Equals(ent.Spec.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase);

                seat.Fog.SyncEntityVisionIncremental(
                    ent.EntityId, _map.Terrain, _map.Nav, cell.X, cell.Y,
                    radiusCells, detCells, ent.Position.Y, isAir, highGroundDelta);
            }

            foreach (var seat in _seats.Values)
            {
                seat.Fog.EndIncrementalVisionUpdate();
            }
        }

        /// <summary>
        /// Zero-allocation visibility filter directly populating dest with all entity IDs visible to seatId.
        /// Eliminates per-tick SimEntitySnapshot list allocations at 10,000+ units!
        /// </summary>
        public void CollectVisibleEntityIds(int seatId, HashSet<int> dest)
        {
            dest.Clear();
            if (!_seats.TryGetValue(seatId, out var seat)) return;
            var fog = seat.Fog;
            var terrain = _map.Terrain;
            for (int i = 0; i < _entities.Count; i++)
            {
                var ent = _entities[i];
                if (!ent.IsAlive) continue;
                if (ent.OwnerSeatId == seatId)
                {
                    dest.Add(ent.EntityId);
                    continue;
                }
                var tCell = terrain.WorldToCell(ent.Position.X, ent.Position.Z);
                var fCell = fog.TerrainToFogCell(tCell.X, tCell.Y);
                if (fog.GetCellVisibility(fCell.X, fCell.Y) != VisibilityState.Visible) continue;
                if (ent.Spec.IsStealth && !fog.IsStealthDetectedAt(fCell.X, fCell.Y)) continue;
                dest.Add(ent.EntityId);
            }
        }

        internal bool HasDynamicSurfaces => _dynamicSurfaces.Count > 0;

        public string ResolveSurfaceTagAt(Float3 pos)
        {
            for (int i = _dynamicSurfaces.Count - 1; i >= 0; i--)
            {
                var z = _dynamicSurfaces[i];
                float dx = pos.X - z.CenterXZ.X;
                float dz = pos.Z - z.CenterXZ.Y;
                if (dx * dx + dz * dz <= z.RadiusMeters * z.RadiusMeters)
                {
                    return z.SurfaceTag;
                }
            }

            var cell = _map.Terrain.WorldToCell(pos.X, pos.Z);
            return _map.Nav.GetSurfaceTag(cell.X, cell.Y);
        }

        public bool IsWithinBuildRadius(int seatId, Float3 targetPos)
        {
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId) continue;
                if (e.Spec.ProvidesBuildRadiusMeters > 0.1f && DistanceXZ(e.Position, targetPos) <= e.Spec.ProvidesBuildRadiusMeters)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Snaps any angle strictly onto the 4 cardinal directions (0=North, 90=East, 180=South, 270=West)
        /// so all structures align cleanly with the pathfinding grid.
        /// </summary>
        public static float NormalizeCardinalYawDeg(float yawDeg)
        {
            float wrapped = ((yawDeg % 360f) + 360f) % 360f;
            int quadrant = (int)Math.Round(wrapped / 90f, MidpointRounding.AwayFromZero) & 3;
            return quadrant * 90f;
        }

        public static void GetRotatedStructureFootprintMeters(EntitySpec spec, float yawDeg, out float widthMeters, out float heightMeters)
        {
            GetStructureFootprintMeters(spec, out widthMeters, out heightMeters);
            float norm = NormalizeCardinalYawDeg(yawDeg);
            if (norm == 90f || norm == 270f)
            {
                (widthMeters, heightMeters) = (heightMeters, widthMeters);
            }
        }

        public static void GetRotatedStructureGridSize(EntitySpec spec, float yawDeg, float cellSizeMeters, out int fw, out int fh)
        {
            GetRotatedStructureFootprintMeters(spec, yawDeg, out float wm, out float hm);
            float cs = Math.Max(0.25f, cellSizeMeters);
            fw = Math.Max(1, (int)Math.Round(wm / cs, MidpointRounding.AwayFromZero));
            fh = Math.Max(1, (int)Math.Round(hm / cs, MidpointRounding.AwayFromZero));
        }

        /// <summary>
        /// Reads BuildingGridSize in canonical 1-meter physical grid units (even integers align with 2m placement snap).
        /// </summary>
        public static void GetStructureFootprintMeters(EntitySpec spec, out float widthMeters, out float heightMeters)
        {
            if (spec?.BuildingGridSize != null && spec.BuildingGridSize.Length >= 2)
            {
                widthMeters = Math.Max(2f, spec.BuildingGridSize[0]);
                heightMeters = Math.Max(2f, spec.BuildingGridSize[1]);
                return;
            }
            widthMeters = 8f;
            heightMeters = 8f;
        }

        public static void GetStructureGridSize(EntitySpec spec, float cellSizeMeters, out int fw, out int fh)
        {
            GetStructureFootprintMeters(spec, out float wm, out float hm);
            float cs = Math.Max(0.25f, cellSizeMeters);
            fw = Math.Max(1, (int)Math.Round(wm / cs, MidpointRounding.AwayFromZero));
            fh = Math.Max(1, (int)Math.Round(hm / cs, MidpointRounding.AwayFromZero));
        }

        public Float2 SnapStructurePlacementXZ(float worldX, float worldZ)
        {
            float cellSize = _map.Spec.Bounds?.CellSizeMeters ?? 1f;
            float snapStep = Math.Max(2f, cellSize);
            float sx = (float)Math.Round(worldX / snapStep, MidpointRounding.AwayFromZero) * snapStep;
            float sz = (float)Math.Round(worldZ / snapStep, MidpointRounding.AwayFromZero) * snapStep;
            var rect = _map.Terrain.PlayableBounds;
            sx = Math.Max(rect.MinX, Math.Min(rect.MaxX, sx));
            sz = Math.Max(rect.MinZ, Math.Min(rect.MaxZ, sz));
            return new Float2(sx, sz);
        }

        public bool SeatHasPrerequisites(int seatId, List<string> prereqs)
        {
            if (prereqs == null || prereqs.Count == 0) return true;
            for (int p = 0; p < prereqs.Count; p++)
            {
                bool found = false;
                for (int i = 0; i < _entities.Count; i++)
                {
                    var e = _entities[i];
                    if (e.IsAlive && e.OwnerSeatId == seatId && string.Equals(e.Spec.Id, prereqs[p], StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) return false;
            }
            return true;
        }

        public static bool IsConstructionYard(EntitySpec spec)
        {
            if (spec == null || !string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                return false;
            return HasEntityTag(spec, "ConstructionYard");
        }

        public static bool IsMcv(EntitySpec spec)
        {
            if (spec == null) return false;
            return HasEntityTag(spec, "MCV");
        }

        public static PrimaryBuildingCategory ResolvePrimaryCategory(EntitySpec spec)
        {
            if (spec == null) return PrimaryBuildingCategory.None;
            if (IsConstructionYard(spec) || IsMcv(spec)) return PrimaryBuildingCategory.MainBase;
            if (!string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                return PrimaryBuildingCategory.None;
            if (HasEntityTag(spec, "InfantryFactory")) return PrimaryBuildingCategory.InfantryFactory;
            if (HasEntityTag(spec, "VehicleFactory")) return PrimaryBuildingCategory.VehicleFactory;
            if (HasEntityTag(spec, "AircraftFactory")) return PrimaryBuildingCategory.AircraftFactory;
            if (HasEntityTag(spec, "NavalFactory")) return PrimaryBuildingCategory.NavalFactory;
            return PrimaryBuildingCategory.None;
        }

        public static bool CanBePrimaryBuilding(EntitySpec spec) =>
            ResolvePrimaryCategory(spec) != PrimaryBuildingCategory.None;

        public SimEntity GetPrimaryMainBase(int seatId) => GetPrimaryBuilding(seatId, PrimaryBuildingCategory.MainBase);

        public SimEntity GetPrimaryConstructionYard(int seatId)
        {
            if (!_seats.TryGetValue(seatId, out var seat)) return null;

            int designatedId = seat.GetPrimaryEntityId(PrimaryBuildingCategory.MainBase);
            if (designatedId > 0 && _entityById.TryGetValue(designatedId, out var designated) &&
                designated.IsAlive && designated.OwnerSeatId == seatId && IsConstructionYard(designated.Spec))
            {
                return designated;
            }

            SimEntity earliest = null;
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (e.IsAlive && e.OwnerSeatId == seatId && IsConstructionYard(e.Spec))
                {
                    if (earliest == null || e.CreatedOrder < earliest.CreatedOrder) earliest = e;
                }
            }
            return earliest;
        }

        public SimEntity GetPrimaryMcv(int seatId)
        {
            if (!_seats.TryGetValue(seatId, out var seat)) return null;

            int designatedId = seat.GetPrimaryEntityId(PrimaryBuildingCategory.MainBase);
            if (designatedId > 0 && _entityById.TryGetValue(designatedId, out var designated) &&
                designated.IsAlive && designated.OwnerSeatId == seatId && IsMcv(designated.Spec))
            {
                return designated;
            }

            SimEntity earliest = null;
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (e.IsAlive && e.OwnerSeatId == seatId && IsMcv(e.Spec))
                {
                    if (earliest == null || e.CreatedOrder < earliest.CreatedOrder) earliest = e;
                }
            }
            return earliest;
        }

        public SimEntity GetPrimaryBuilding(int seatId, PrimaryBuildingCategory category)
        {
            if (category == PrimaryBuildingCategory.None || !_seats.TryGetValue(seatId, out var seat))
                return null;

            int designatedId = seat.GetPrimaryEntityId(category);
            if (designatedId > 0 && _entityById.TryGetValue(designatedId, out var designated) &&
                designated.IsAlive && designated.OwnerSeatId == seatId &&
                ResolvePrimaryCategory(designated.Spec) == category)
            {
                return designated;
            }

            SimEntity earliest = null;
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId) continue;
                if (ResolvePrimaryCategory(e.Spec) != category) continue;
                if (earliest == null || e.CreatedOrder < earliest.CreatedOrder) earliest = e;
            }

            if (earliest != null) seat.SetPrimaryEntityId(category, earliest.EntityId);
            else seat.ClearPrimaryEntityId(category);
            return earliest;
        }

        public bool IsPrimaryBuilding(SimEntity entity)
        {
            if (entity == null || !entity.IsAlive) return false;
            var cat = ResolvePrimaryCategory(entity.Spec);
            if (cat == PrimaryBuildingCategory.None) return false;
            var primary = GetPrimaryBuilding(entity.OwnerSeatId, cat);
            return primary != null && primary.EntityId == entity.EntityId;
        }

        public bool ShouldShowPrimaryBadge(SimEntity entity)
        {
            if (entity == null || !entity.IsAlive) return false;
            var cat = ResolvePrimaryCategory(entity.Spec);
            if (cat == PrimaryBuildingCategory.None) return false;
            if (!_seats.TryGetValue(entity.OwnerSeatId, out var seat)) return false;

            var primary = GetPrimaryBuilding(entity.OwnerSeatId, cat);
            if (primary == null || primary.EntityId != entity.EntityId) return false;
            if (Database?.GlobalRules == null || Database.GlobalRules.AlwaysShowPrimaryBadge) return true;
            if (seat.IsExplicitPrimary(cat)) return true;

            int sameCatCount = 0;
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (e.IsAlive && e.OwnerSeatId == entity.OwnerSeatId && ResolvePrimaryCategory(e.Spec) == cat)
                {
                    sameCatCount++;
                    if (sameCatCount >= 2) return true;
                }
            }
            return false;
        }

        public static bool IsDefenseStructure(EntitySpec spec)
        {
            if (spec == null || !string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                return false;
            return HasEntityTag(spec, "Defense") || HasEntityTag(spec, "Turret");
        }

        public StructureBuildSlotView GetStructureBuildSlot(int seatId, bool isDefense)
        {
            if (_seats.TryGetValue(seatId, out var seat))
            {
                var slot = seat.GetStructureSlot(isDefense);
                if (slot != null)
                {
                    return new StructureBuildSlotView(true, slot.DefId, slot.Progress, slot.RemainingSec, slot.TotalSec, slot.IsReady);
                }
            }
            return default;
        }

        public string GetReadyStructureDefId(int seatId, bool isDefense)
        {
            if (_seats.TryGetValue(seatId, out var seat))
            {
                var slot = seat.GetStructureSlot(isDefense);
                if (slot != null && slot.IsReady) return slot.DefId;
            }
            return null;
        }

        internal int CountBuildHubs(int seatId)
        {
            int count = 0;
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (e.IsAlive && e.OwnerSeatId == seatId && e.Spec.ProvidesBuildRadiusMeters > 0.1f)
                {
                    count++;
                }
            }
            return count;
        }

        internal bool HasQueuedUnit(int seatId, string defId)
        {
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId || e.ProductionQueue.Count == 0) continue;
                foreach (var item in e.ProductionQueue)
                {
                    if (string.Equals(item.DefId, defId, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        internal bool CancelLastQueuedUnit(int seatId, string defId, out int refundedCost)
        {
            refundedCost = 0;
            for (int i = _entities.Count - 1; i >= 0; i--)
            {
                var e = _entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId || e.ProductionQueue.Count == 0) continue;
                var items = new List<ProductionQueueItem>(e.ProductionQueue);
                for (int k = items.Count - 1; k >= 0; k--)
                {
                    if (string.Equals(items[k].DefId, defId, StringComparison.OrdinalIgnoreCase))
                    {
                        refundedCost = items[k].PaidCost;
                        items.RemoveAt(k);
                        e.ProductionQueue.Clear();
                        for (int m = 0; m < items.Count; m++) e.ProductionQueue.Enqueue(items[m]);
                        return true;
                    }
                }
            }
            return false;
        }

        internal Float3 ResolveDestination(SeatCommand cmd)
        {
            if (!string.IsNullOrWhiteSpace(cmd.SemanticZoneId))
            {
                var zone = _map.Topology.FindZoneById(cmd.SemanticZoneId);
                if (zone?.CenterXZ != null && zone.CenterXZ.Length >= 2)
                {
                    float y = _map.Terrain.SampleHeight(zone.CenterXZ[0], zone.CenterXZ[1]);
                    return new Float3(zone.CenterXZ[0], y, zone.CenterXZ[1]);
                }
            }
            return cmd.TargetPosition;
        }

        public SimEntity FindStrictProducerForSeat(int seatId, EntitySpec prodDef)
        {
            var primaryCat = ResolveFactoryPrimaryCategory(prodDef?.Category);
            return GetPrimaryBuilding(seatId, primaryCat);
        }

        private static PrimaryBuildingCategory ResolveFactoryPrimaryCategory(string category)
        {
            if (string.Equals(category, "Infantry", StringComparison.OrdinalIgnoreCase)) return PrimaryBuildingCategory.InfantryFactory;
            if (string.Equals(category, "Aircraft", StringComparison.OrdinalIgnoreCase)) return PrimaryBuildingCategory.AircraftFactory;
            if (string.Equals(category, "Ship", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(category, "Naval", StringComparison.OrdinalIgnoreCase)) return PrimaryBuildingCategory.NavalFactory;
            return PrimaryBuildingCategory.VehicleFactory;
        }

        public static bool HasEntityTag(EntitySpec spec, string tag)
        {
            if (spec?.Tags == null || string.IsNullOrEmpty(tag)) return false;
            for (int i = 0; i < spec.Tags.Count; i++)
            {
                if (string.Equals(spec.Tags[i], tag, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        internal Float3 FindSeatAnchorPosition(int seatId)
        {
            var spawns = _map.Spec.GameplayAnchors?.SpawnPoints;
            if (spawns != null)
            {
                for (int i = 0; i < spawns.Count; i++)
                {
                    if (spawns[i].SeatIndex == seatId && spawns[i].PositionXZ != null && spawns[i].PositionXZ.Length >= 2)
                    {
                        float x = spawns[i].PositionXZ[0];
                        float z = spawns[i].PositionXZ[1];
                        return new Float3(x, _map.Terrain.SampleHeight(x, z), z);
                    }
                }
            }
            return Float3.Zero;
        }

        internal static float DistanceXZ(Float3 a, Float3 b)
        {
            float dx = a.X - b.X;
            float dz = a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        internal CommandAck MakeAck(string cmdId, int seatId, CommandResultCode code, string msg)
        {
            return new CommandAck
            {
                CommandId = cmdId ?? string.Empty,
                SeatId = seatId,
                Code = code,
                Message = msg,
                WorldTick = WorldTick
            };
        }
    }
}
