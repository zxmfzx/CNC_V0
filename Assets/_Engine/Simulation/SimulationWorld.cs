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
        private readonly List<DynamicSurfaceZone> _dynamicSurfaces = new List<DynamicSurfaceZone>(16);
        private readonly List<SimEvent> _tickEvents = new List<SimEvent>(64);

        private readonly SeatCommandProcessor _commandProcessor;
        private readonly ProductionSystem _productionSystem;
        private readonly HarvesterSystem _harvesterSystem;
        private readonly StructureOperationsSystem _structureOpsSystem;
        private readonly LocomotionCrushSystem _locomotionSystem;
        private readonly CombatBallisticsSystem _combatSystem;

        private int _nextEntityId = 1;
        private int _nextCreatedOrder = 1;
        private int _nextProjectileId = 1;
        private float _hazardAccumulator;

        public ContentDatabase Database => _db;
        public LoadedMapPackage Map => _map;
        public CombatRuleLookup Rules => _rules;
        public long WorldTick { get; private set; }
        public float MatchTimeSec { get; private set; }
        public IReadOnlyList<SimEntity> Entities => _entities;
        public IReadOnlyList<SimProjectile> Projectiles => _projectiles;
        public IReadOnlyList<SimResourceNode> ResourceNodes => _resourceNodes;
        public IReadOnlyList<SimEvent> LastTickEvents => _tickEvents;

        internal SpatialHashGrid SpatialHash => _spatialHash;
        internal List<SimEntity> QueryScratch => _queryScratch;

        public SimulationWorld(ContentDatabase db, LoadedMapPackage map)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _map = map ?? throw new ArgumentNullException(nameof(map));
            _rules = new CombatRuleLookup(_db.GlobalRules);

            _commandProcessor = new SeatCommandProcessor(this);
            _productionSystem = new ProductionSystem(this);
            _harvesterSystem = new HarvesterSystem(this);
            _structureOpsSystem = new StructureOperationsSystem(this);
            _locomotionSystem = new LocomotionCrushSystem(this);
            _combatSystem = new CombatBallisticsSystem(this);

            InitializeMapResourceNodes();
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
                _resourceNodes.Add(new SimResourceNode(n.Id, new Float3(x, y, z), val, isGem));
            }
        }

        public SimResourceNode AddResourceNode(string nodeId, Float3 position, float initialValue = 15000f)
        {
            var node = new SimResourceNode(nodeId, position, initialValue);
            _resourceNodes.Add(node);
            return node;
        }

        public IPlayerSeat RegisterSeat(int seatId, string factionId, int houseColorSlot, bool isHuman, int startingFunds = 5000)
        {
            var seat = new SeatRuntime(this, seatId, factionId, houseColorSlot, isHuman, startingFunds,
                _map.Terrain.GridWidth, _map.Terrain.GridHeight);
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
            if (snapToGround && !string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
            {
                float baseY = GridPathfinder.SampleDomainElevation(_map.Terrain, domain, position.X, position.Z);
                finalPos = new Float3(position.X, baseY, position.Z);
            }

            var entity = new SimEntity(_nextEntityId++, handle, spec, ownerSeatId, finalPos, yawDeg)
            {
                CreatedOrder = _nextCreatedOrder++
            };
            _entities.Add(entity);
            _entityById[entity.EntityId] = entity;

            if (entity.IsStructure)
            {
                GetStructureGridSize(spec, out int fw, out int fh);
                var cell = _map.Terrain.WorldToCell(finalPos.X, finalPos.Z);
                _map.Nav.SetFootprintOccupied(cell, fw, fh, occupied: true);
            }

            if (_seats.TryGetValue(ownerSeatId, out var seat))
            {
                seat.RecalculatePower(_entities);
            }

            EmitEvent(new SimEvent(SimEventKind.EntitySpawned, WorldTick, ownerSeatId, entity.EntityId, -1, defId, finalPos));
            RefreshAllSeatFog();
            return entity;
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
            _productionSystem.Tick(fixedDt, _seats, _entities);
            _structureOpsSystem.Tick(fixedDt, _seats, _entities);
            _harvesterSystem.Tick(fixedDt, _seats, _entities, _resourceNodes);
            TickTacticalReflexes();
            _locomotionSystem.Tick(fixedDt, _entities, _spatialHash, _queryScratch);
            TickTerrainHazards(fixedDt);
            _combatSystem.TickWeapons(fixedDt, _entities, _spatialHash, _queryScratch);
            _combatSystem.TickProjectiles(fixedDt, _projectiles, _spatialHash, _queryScratch);
            CleanupDeadEntities();
            RefreshAllSeatFog();
        }

        public bool IsEntityTargetableBySeat(int seatId, SimEntity target)
        {
            if (target == null || !target.IsAlive || target.OwnerSeatId == seatId || target.OwnerSeatId == 0)
            {
                return false;
            }

            if (_seats.TryGetValue(seatId, out var seat))
            {
                var cell = _map.Terrain.WorldToCell(target.Position.X, target.Position.Z);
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
            var path = GridPathfinder.FindPath(_map.Terrain, _map.Nav, ent.Position, dest, ent.Spec.Locomotor?.Domain ?? "Land");
            ent.Waypoints.Clear();
            bool hasPath = path.Count > 0;
            if (hasPath) ent.Waypoints.AddRange(path);
            else ent.Waypoints.Add(dest);
            ent.WaypointIndex = 0;
            ent.TargetEntityId = -1;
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
                GetStructureGridSize(ent.Spec, out int fw, out int fh);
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
                    var nextPrimary = GetPrimaryBuilding(ent.OwnerSeatId, primaryCat);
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
                seat.Fog.BeginVisionRefresh();
                for (int i = 0; i < _entities.Count; i++)
                {
                    var ent = _entities[i];
                    if (!ent.IsAlive || ent.OwnerSeatId != seat.SeatId) continue;
                    var cell = _map.Terrain.WorldToCell(ent.Position.X, ent.Position.Z);
                    int radiusCells = Math.Max(1, (int)Math.Ceiling(ent.Spec.VisionRadiusMeters / cellSize));
                    bool isAir = string.Equals(ent.Spec.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase);

                    seat.Fog.RevealWithLineOfSight(
                        _map.Terrain, _map.Nav, cell.X, cell.Y, radiusCells, ent.Position.Y, isAir, highGroundDelta);

                    if (ent.Spec.DetectStealthRadiusMeters > 0.1f)
                    {
                        int detCells = Math.Max(1, (int)Math.Ceiling(ent.Spec.DetectStealthRadiusMeters / cellSize));
                        seat.Fog.RevealDetectorCells(cell.X, cell.Y, detCells);
                    }
                }
            }
        }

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

        internal bool IsWithinBuildRadius(int seatId, Float3 targetPos)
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

        internal static void GetStructureGridSize(EntitySpec spec, out int fw, out int fh)
        {
            fw = spec.BuildingGridSize != null && spec.BuildingGridSize.Length >= 2 ? Math.Max(1, spec.BuildingGridSize[0]) : 2;
            fh = spec.BuildingGridSize != null && spec.BuildingGridSize.Length >= 2 ? Math.Max(1, spec.BuildingGridSize[1]) : 2;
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
            if (HasEntityTag(spec, "MCV")) return true;
            return !string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(spec.DeployIntoEntityId);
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

        internal SimEntity FindStrictProducerForSeat(int seatId, EntitySpec prodDef)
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
