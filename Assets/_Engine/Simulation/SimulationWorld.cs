using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    /// <summary>
    /// Complete 20Hz authoritative RTS simulation kernel (zero UnityEngine / Rendering coupling).
    /// Includes SpatialHashGrid separation &amp; O(1) targeting, C&amp;C vehicle crush, dynamic building
    /// nav occupancy, build-radius checks, MCV deploy transforms, automatic Harvester ore loops,
    /// static + dynamic surface rules, Bresenham high-ground LoS &amp; stealth fog, 50ms TacticalReflex micro,
    /// unified ballistic projectiles / falling wrecks, and live ContentDatabase hot-reload.
    /// </summary>
    public sealed class SimulationWorld
    {
        public const float DefaultFixedDeltaSec = 0.05f;
        private const float GravityMetersPerSecSq = 9.81f;

        private ContentDatabase _db;
        private readonly LoadedMapPackage _map;
        private CombatRuleLookup _rules;
        private readonly SpatialHashGrid _spatialHash = new SpatialHashGrid(10f);
        private readonly List<SimEntity> _queryScratch = new List<SimEntity>(32);

        private readonly Dictionary<int, SeatRuntime> _seats = new Dictionary<int, SeatRuntime>();
        private readonly List<SimEntity> _entities = new List<SimEntity>(256);
        private readonly Dictionary<int, SimEntity> _entityById = new Dictionary<int, SimEntity>(256);
        private readonly List<SimProjectile> _projectiles = new List<SimProjectile>(128);
        private readonly List<SimResourceNode> _resourceNodes = new List<SimResourceNode>(16);
        private readonly List<DynamicSurfaceZone> _dynamicSurfaces = new List<DynamicSurfaceZone>(16);
        private readonly List<SimEvent> _tickEvents = new List<SimEvent>(64);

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

        public SimulationWorld(ContentDatabase db, LoadedMapPackage map)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _map = map ?? throw new ArgumentNullException(nameof(map));
            _rules = new CombatRuleLookup(_db.GlobalRules);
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
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.PositionXZ == null || n.PositionXZ.Length < 2) continue;
                float x = n.PositionXZ[0];
                float z = n.PositionXZ[1];
                float y = _map.Terrain.SampleHeight(x, z);
                _resourceNodes.Add(new SimResourceNode(n.Id, new Float3(x, y, z), 15000f));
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

        public SimEntity SpawnEntity(string defId, int ownerSeatId, Float3 position, float yawDeg = 0f, bool snapToGround = true)
        {
            if (!_db.Entities.TryGetHandle(defId, out var handle))
            {
                return null;
            }

            var spec = _db.Entities[handle];
            Float3 finalPos = position;
            if (snapToGround && !string.Equals(spec.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase))
            {
                float groundY = _map.Terrain.SampleHeight(position.X, position.Z);
                float waterY = _map.Terrain.SampleWaterLevel(position.X, position.Z);
                float baseY = string.Equals(spec.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase) && !float.IsNegativeInfinity(waterY)
                    ? Math.Max(groundY, waterY)
                    : groundY;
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

            _tickEvents.Add(new SimEvent(SimEventKind.EntitySpawned, WorldTick, ownerSeatId, entity.EntityId, -1, defId, finalPos));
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

            var proj = new SimProjectile(
                _nextProjectileId++,
                ownerSeatId,
                sourceEntityId: -1,
                weapon: wpn,
                visualModelId: visualModelId,
                startPos: startPos,
                initialVelocity: initialVelocity,
                targetEntityId: -1);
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
            TickProductionQueues(fixedDt);
            TickHarvesters(fixedDt);
            TickTacticalReflexes();
            TickEntityMovementAndCrush(fixedDt);
            TickTerrainHazards(fixedDt);
            TickWeapons(fixedDt);
            TickProjectiles(fixedDt);
            CleanupDeadEntities();
            RefreshAllSeatFog();
        }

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

        internal CommandAck ValidateCommandForSeat(SeatRuntime seat, SeatCommand cmd)
        {
            if (cmd == null)
            {
                return MakeAck(string.Empty, seat.SeatId, CommandResultCode.InvalidTarget, "Command is null.");
            }

            if (cmd.SeatId != seat.SeatId)
            {
                return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.UnauthorizedSeat, "SeatId mismatch.");
            }

            switch (cmd.Kind)
            {
                case SeatCommandKind.ProduceEntity:
                    if (!_db.Entities.TryGetById(cmd.DefId, out var prodDefCheck))
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"Unknown entity '{cmd.DefId}'.");
                    }
                    bool isStructProd = string.Equals(prodDefCheck.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                    if (isStructProd)
                    {
                        if (IsConstructionYard(prodDefCheck))
                        {
                            return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit,
                                $"Construction Yard '{prodDefCheck.Id}' cannot be built directly; deploy an MCV instead.");
                        }
                        if (CountBuildHubs(seat.SeatId) <= 0)
                        {
                            return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.TechLocked,
                                "Deploy an MCV into a Construction Yard before constructing structures.");
                        }
                        bool isDefense = IsDefenseStructure(prodDefCheck);
                        var activeSlot = seat.GetStructureSlot(isDefense);
                        if (activeSlot != null)
                        {
                            return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.CooldownActive,
                                activeSlot.IsReady
                                    ? $"Structure '{activeSlot.DefId}' is ready to place."
                                    : $"Already constructing '{activeSlot.DefId}'.");
                        }
                    }
                    if (seat.Funds < prodDefCheck.Cost)
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InsufficientFunds, $"Need {prodDefCheck.Cost}, have {seat.Funds}.");
                    }
                    if (!HasPrerequisites(seat.SeatId, prodDefCheck.Prerequisites))
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.TechLocked, $"Missing prerequisite for '{prodDefCheck.Id}'.");
                    }
                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.PlaceStructure:
                    if (!_db.Entities.TryGetById(cmd.DefId, out var def))
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"Unknown entity '{cmd.DefId}'.");
                    }
                    if (!string.Equals(def.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"Entity '{def.Id}' is not a Structure.");
                    }
                    bool placeIsDefense = IsDefenseStructure(def);
                    var readySlot = seat.GetStructureSlot(placeIsDefense);
                    bool consumingReadySlot = readySlot != null && readySlot.IsReady &&
                        string.Equals(readySlot.DefId, def.Id, StringComparison.OrdinalIgnoreCase);
                    if (!consumingReadySlot)
                    {
                        if (seat.Funds < def.Cost)
                        {
                            return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InsufficientFunds, $"Need {def.Cost}, have {seat.Funds}.");
                        }
                        if (!HasPrerequisites(seat.SeatId, def.Prerequisites))
                        {
                            return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.TechLocked, $"Missing prerequisite for '{def.Id}'.");
                        }
                    }
                    {
                        GetStructureGridSize(def, out int fw, out int fh);
                        bool onWater = string.Equals(def.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
                        Float3 placePos = cmd.TargetPosition;

                        if (!string.IsNullOrWhiteSpace(cmd.SemanticZoneId))
                        {
                            if (!TacticalReflexExecutor.TrySolveSemanticPlacement(_map.Terrain, _map.Nav, _map.Topology, cmd.SemanticZoneId, fw, fh, onWater, 8, out placePos))
                            {
                                return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.BlockedFootprint, $"No legal placement in zone '{cmd.SemanticZoneId}'.");
                            }
                        }
                        else
                        {
                            var cell = _map.Terrain.WorldToCell(placePos.X, placePos.Z);
                            if (!_map.Nav.CanPlaceFootprint(cell, fw, fh, onWater))
                            {
                                return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.BlockedFootprint, "Target footprint is occupied, steep, or unbuildable.");
                            }
                        }

                        if (!IsWithinBuildRadius(seat.SeatId, placePos))
                        {
                            return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.OutOfBuildRadius, "Target location is outside friendly Construction Yard build radius.");
                        }
                    }
                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.CancelProduction:
                    if (!_db.Entities.TryGetById(cmd.DefId, out var cancelDef))
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"Unknown entity '{cmd.DefId}'.");
                    }
                    if (string.Equals(cancelDef.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                    {
                        var slot = seat.GetStructureSlot(IsDefenseStructure(cancelDef));
                        if (slot == null || !string.Equals(slot.DefId, cancelDef.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"No active build for '{cancelDef.Id}'.");
                        }
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");
                    }
                    if (!HasQueuedUnit(seat.SeatId, cancelDef.Id))
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"No queued unit for '{cancelDef.Id}'.");
                    }
                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.Deploy:
                case SeatCommandKind.UseAbility:
                    if (cmd.EntityIds == null || cmd.EntityIds.Count == 0)
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "No unit or structure selected.");
                    }
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_entityById.TryGetValue(cmd.EntityIds[i], out var actor) || !actor.IsAlive || actor.OwnerSeatId != seat.SeatId)
                            continue;
                        if (!string.IsNullOrWhiteSpace(actor.Spec.DeployIntoEntityId) &&
                            _db.Entities.TryGetById(actor.Spec.DeployIntoEntityId, out var targetDef))
                        {
                            bool targetIsStruct = string.Equals(targetDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                            if (targetIsStruct)
                            {
                                GetStructureGridSize(targetDef, out int fw, out int fh);
                                bool onWater = string.Equals(targetDef.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
                                var cell = _map.Terrain.WorldToCell(actor.Position.X, actor.Position.Z);
                                if (!_map.Nav.CanPlaceFootprint(cell, fw, fh, onWater))
                                {
                                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.BlockedFootprint, "Cannot deploy here: ground blocked or uneven.");
                                }
                            }
                            return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, targetIsStruct ? "Deploy OK" : "Pack OK");
                        }
                    }
                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "Selected entity has no active ability or deploy/pack form.");

                case SeatCommandKind.Move:
                case SeatCommandKind.AttackMove:
                case SeatCommandKind.AttackTarget:
                case SeatCommandKind.ForceAttack:
                case SeatCommandKind.Stop:
                    if (cmd.EntityIds == null || cmd.EntityIds.Count == 0)
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "No entities selected.");
                    }
                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.SetReflexStance:
                    if (cmd.EntityIds == null || cmd.EntityIds.Count == 0)
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "No entities selected.");
                    }
                    if (string.IsNullOrWhiteSpace(cmd.StanceTag) ||
                        !Enum.TryParse<TacticalReflexStance>(cmd.StanceTag, ignoreCase: true, out _))
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget, $"Unknown reflex stance '{cmd.StanceTag}'.");
                    }
                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.SetPrimaryBuilding:
                    int primaryId = cmd.TargetEntityId > 0
                        ? cmd.TargetEntityId
                        : (cmd.EntityIds != null && cmd.EntityIds.Count > 0 ? cmd.EntityIds[0] : -1);
                    if (!_entityById.TryGetValue(primaryId, out var primaryCand) || !primaryCand.IsAlive || primaryCand.OwnerSeatId != seat.SeatId)
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "Target building or MCV not found.");
                    }
                    if (!CanBePrimaryBuilding(primaryCand.Spec))
                    {
                        return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"'{primaryCand.Spec.DisplayName}' cannot be set as Primary Building.");
                    }
                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                default:
                    return MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");
            }
        }

        internal CommandAck ExecuteCommandForSeat(SeatRuntime seat, SeatCommand cmd)
        {
            var ack = ValidateCommandForSeat(seat, cmd);
            if (ack.Code != CommandResultCode.Ok)
            {
                return ack;
            }

            switch (cmd.Kind)
            {
                case SeatCommandKind.Move:
                case SeatCommandKind.AttackMove:
                    Float3 dest = ResolveDestination(cmd);
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_entityById.TryGetValue(cmd.EntityIds[i], out var ent) || !ent.IsAlive || ent.OwnerSeatId != seat.SeatId || ent.IsStructure)
                            continue;

                        ent.ForceAttackActive = false;
                        ent.ForceAttackGroundActive = false;
                        SetEntityMoveGoal(ent, dest, cmd.Kind == SeatCommandKind.AttackMove);
                    }
                    break;

                case SeatCommandKind.AttackTarget:
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_entityById.TryGetValue(cmd.EntityIds[i], out var ent) || !ent.IsAlive || ent.OwnerSeatId != seat.SeatId)
                            continue;
                        ent.TargetEntityId = cmd.TargetEntityId;
                        ent.ForceAttackActive = false;
                        ent.ForceAttackGroundActive = false;
                        ent.AttackMoveActive = false;
                    }
                    break;

                case SeatCommandKind.ForceAttack:
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_entityById.TryGetValue(cmd.EntityIds[i], out var ent) || !ent.IsAlive || ent.OwnerSeatId != seat.SeatId)
                            continue;
                        ent.Waypoints.Clear();
                        ent.AttackMoveActive = false;
                        ent.ForceAttackActive = true;
                        if (cmd.TargetEntityId > 0 && cmd.TargetEntityId != ent.EntityId)
                        {
                            ent.TargetEntityId = cmd.TargetEntityId;
                            ent.ForceAttackGroundActive = false;
                        }
                        else
                        {
                            ent.TargetEntityId = -1;
                            ent.ForceAttackGroundActive = true;
                            ent.ForceAttackGroundPosition = cmd.TargetPosition;
                        }
                    }
                    break;

                case SeatCommandKind.Stop:
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_entityById.TryGetValue(cmd.EntityIds[i], out var ent) || !ent.IsAlive || ent.OwnerSeatId != seat.SeatId)
                            continue;
                        ent.Waypoints.Clear();
                        ent.TargetEntityId = -1;
                        ent.ForceAttackActive = false;
                        ent.ForceAttackGroundActive = false;
                        ent.AttackMoveActive = false;
                    }
                    break;

                case SeatCommandKind.ProduceEntity:
                    if (_db.Entities.TryGetById(cmd.DefId, out var prodDef))
                    {
                        seat.Funds -= prodDef.Cost;
                        if (string.Equals(prodDef.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                        {
                            bool isDef = IsDefenseStructure(prodDef);
                            seat.SetStructureSlot(isDef, new StructureBuildSlot(prodDef.Id, prodDef.BuildTimeSec, prodDef.Cost));
                        }
                        else
                        {
                            SimEntity factory = FindProducerForSeat(seat.SeatId, prodDef);
                            if (factory != null)
                            {
                                factory.ProductionQueue.Enqueue(new ProductionQueueItem(prodDef.Id, prodDef.BuildTimeSec));
                            }
                            else
                            {
                                Float3 spawnPos = FindSeatAnchorPosition(seat.SeatId);
                                SpawnEntity(prodDef.Id, seat.SeatId, spawnPos);
                            }
                        }
                    }
                    break;

                case SeatCommandKind.PlaceStructure:
                    if (_db.Entities.TryGetById(cmd.DefId, out var structDef))
                    {
                        Float3 pos = cmd.TargetPosition;
                        if (!string.IsNullOrWhiteSpace(cmd.SemanticZoneId))
                        {
                            GetStructureGridSize(structDef, out int fw, out int fh);
                            bool onWater = string.Equals(structDef.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
                            TacticalReflexExecutor.TrySolveSemanticPlacement(_map.Terrain, _map.Nav, _map.Topology, cmd.SemanticZoneId, fw, fh, onWater, 8, out pos);
                        }
                        bool isDef = IsDefenseStructure(structDef);
                        var ready = seat.GetStructureSlot(isDef);
                        if (ready != null && ready.IsReady && string.Equals(ready.DefId, structDef.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            seat.SetStructureSlot(isDef, null);
                        }
                        else
                        {
                            seat.Funds -= structDef.Cost;
                        }
                        SpawnEntity(structDef.Id, seat.SeatId, pos);
                    }
                    break;

                case SeatCommandKind.CancelProduction:
                    if (_db.Entities.TryGetById(cmd.DefId, out var cancelDef))
                    {
                        if (string.Equals(cancelDef.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                        {
                            bool isDef = IsDefenseStructure(cancelDef);
                            var slot = seat.GetStructureSlot(isDef);
                            if (slot != null && string.Equals(slot.DefId, cancelDef.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                seat.Funds += slot.PaidCost;
                                seat.SetStructureSlot(isDef, null);
                            }
                        }
                        else if (CancelLastQueuedUnit(seat.SeatId, cancelDef.Id))
                        {
                            seat.Funds += cancelDef.Cost;
                        }
                    }
                    break;

                case SeatCommandKind.Deploy:
                case SeatCommandKind.UseAbility:
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_entityById.TryGetValue(cmd.EntityIds[i], out var deployer) || !deployer.IsAlive || deployer.OwnerSeatId != seat.SeatId)
                            continue;
                        if (string.IsNullOrWhiteSpace(deployer.Spec.DeployIntoEntityId)) continue;

                        float hpRatio = deployer.MaxHp > 0f ? deployer.Hp / deployer.MaxHp : 1f;
                        string targetId = deployer.Spec.DeployIntoEntityId;
                        Float3 deployPos = deployer.Position;
                        float yaw = deployer.YawDeg;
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
                            _tickEvents.Add(new SimEvent(SimEventKind.EntityDeployed, WorldTick, seat.SeatId, spawned.EntityId, -1, targetId, deployPos));
                        }
                    }
                    break;

                case SeatCommandKind.SetPrimaryBuilding:
                    int setPrimaryId = cmd.TargetEntityId > 0
                        ? cmd.TargetEntityId
                        : (cmd.EntityIds != null && cmd.EntityIds.Count > 0 ? cmd.EntityIds[0] : -1);
                    if (_entityById.TryGetValue(setPrimaryId, out var newPrimary) && newPrimary.IsAlive && newPrimary.OwnerSeatId == seat.SeatId)
                    {
                        var cat = ResolvePrimaryCategory(newPrimary.Spec);
                        if (cat != PrimaryBuildingCategory.None)
                        {
                            var oldPrimary = GetPrimaryBuilding(seat.SeatId, cat);
                            seat.SetPrimaryEntityId(cat, newPrimary.EntityId);
                            seat.MarkExplicitPrimary(cat);

                            // Single-queue RA2 transfer: keep active production queue unified on the new Primary factory.
                            if (oldPrimary != null && oldPrimary.EntityId != newPrimary.EntityId && oldPrimary.ProductionQueue.Count > 0)
                            {
                                while (oldPrimary.ProductionQueue.Count > 0)
                                {
                                    newPrimary.ProductionQueue.Enqueue(oldPrimary.ProductionQueue.Dequeue());
                                }
                            }
                        }
                    }
                    break;

                case SeatCommandKind.SetReflexStance:
                    if (Enum.TryParse<TacticalReflexStance>(cmd.StanceTag, ignoreCase: true, out var stance))
                    {
                        for (int i = 0; i < cmd.EntityIds.Count; i++)
                        {
                            if (_entityById.TryGetValue(cmd.EntityIds[i], out var ent) && ent.OwnerSeatId == seat.SeatId)
                            {
                                ent.ReflexStance = stance;
                            }
                        }
                    }
                    break;
            }

            return ack;
        }

        private void SetEntityMoveGoal(SimEntity ent, Float3 dest, bool attackMove)
        {
            var path = GridPathfinder.FindPath(_map.Terrain, _map.Nav, ent.Position, dest, ent.Spec.Locomotor?.Domain ?? "Land");
            ent.Waypoints.Clear();
            if (path.Count > 0) ent.Waypoints.AddRange(path);
            else ent.Waypoints.Add(dest);
            ent.WaypointIndex = 0;
            ent.TargetEntityId = -1;
            ent.AttackMoveActive = attackMove;
            ent.AttackMoveDestination = dest;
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

        private void TickProductionQueues(float dt)
        {
            float bonusPerExtra = Math.Max(0f, _db.GlobalRules.ExtraFactorySpeedBonus);

            // 1. RA2-style per-seat timed structure construction slots (Buildings Q & Defenses W)
            foreach (var seat in _seats.Values)
            {
                TickStructureSlot(seat, isDefense: false, dt, bonusPerExtra);
                TickStructureSlot(seat, isDefense: true, dt, bonusPerExtra);
            }

            // 2. Unit production queues on live factories
            for (int i = 0; i < _entities.Count; i++)
            {
                var factory = _entities[i];
                if (!factory.IsAlive || factory.ProductionQueue.Count == 0) continue;

                // Single-queue RA2 rule: multiple factories of the same type accelerate the single queue!
                int sameTypeCount = 0;
                for (int j = 0; j < _entities.Count; j++)
                {
                    var other = _entities[j];
                    if (other.IsAlive && other.OwnerSeatId == factory.OwnerSeatId &&
                        string.Equals(other.Spec.Id, factory.Spec.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        sameTypeCount++;
                    }
                }
                float factoryMul = 1f + Math.Max(0, sameTypeCount - 1) * bonusPerExtra;
                float powerMul = _seats.TryGetValue(factory.OwnerSeatId, out var seat) && seat.IsLowPower ? 0.5f : 1.0f;

                var current = factory.ProductionQueue.Peek();
                current.RemainingSec -= dt * powerMul * factoryMul;
                if (current.RemainingSec <= 0f)
                {
                    factory.ProductionQueue.Dequeue();
                    GetStructureGridSize(factory.Spec, out int fw, out int fh);
                    float exitOffset = Math.Max(fw, fh) * (_map.Spec.Bounds?.CellSizeMeters ?? 2f) + 2f;
                    Float3 rallyPos = new Float3(factory.Position.X + exitOffset, factory.Position.Y, factory.Position.Z);
                    SpawnEntity(current.DefId, factory.OwnerSeatId, rallyPos);
                }
            }
        }

        private void TickStructureSlot(SeatRuntime seat, bool isDefense, float dt, float bonusPerExtra)
        {
            var slot = seat.GetStructureSlot(isDefense);
            if (slot == null) return;

            int hubCount = CountBuildHubs(seat.SeatId);
            if (hubCount <= 0)
            {
                // Last Construction Yard was packed or destroyed: cancel & refund like RA2.
                seat.Funds += slot.PaidCost;
                seat.SetStructureSlot(isDefense, null);
                return;
            }

            if (!slot.IsReady)
            {
                if (_db.Entities.TryGetById(slot.DefId, out var slotSpec) &&
                    !HasPrerequisites(seat.SeatId, slotSpec.Prerequisites))
                {
                    seat.Funds += slot.PaidCost;
                    seat.SetStructureSlot(isDefense, null);
                    return;
                }

                float conYardMul = 1f + Math.Max(0, hubCount - 1) * bonusPerExtra;
                float powerMul = seat.IsLowPower ? 0.5f : 1.0f;
                slot.RemainingSec = Math.Max(0f, slot.RemainingSec - dt * powerMul * conYardMul);
            }
        }

        private void TickHarvesters(float dt)
        {
            for (int i = 0; i < _entities.Count; i++)
            {
                var harv = _entities[i];
                var hSpec = harv.Spec.Harvester;
                if (!harv.IsAlive || hSpec == null) continue;

                switch (harv.HarvesterState)
                {
                    case HarvesterCycleState.MovingToOre:
                        int oreIdx = FindNearestOreNode(harv.Position);
                        if (oreIdx < 0) break;
                        harv.AssignedOreNodeIndex = oreIdx;
                        var node = _resourceNodes[oreIdx];
                        if (DistanceXZ(harv.Position, node.Position) <= 5.5f)
                        {
                            harv.Waypoints.Clear();
                            harv.HarvesterState = HarvesterCycleState.Harvesting;
                        }
                        else if (harv.WaypointIndex >= harv.Waypoints.Count)
                        {
                            SetEntityMoveGoal(harv, node.Position, attackMove: false);
                        }
                        break;

                    case HarvesterCycleState.Harvesting:
                        if (harv.AssignedOreNodeIndex < 0 || harv.AssignedOreNodeIndex >= _resourceNodes.Count)
                        {
                            harv.HarvesterState = HarvesterCycleState.MovingToOre;
                            break;
                        }
                        var activeNode = _resourceNodes[harv.AssignedOreNodeIndex];
                        if (activeNode.RemainingValue <= 0f)
                        {
                            harv.HarvesterState = harv.CarriedResources > 0f
                                ? HarvesterCycleState.ReturningToRefinery
                                : HarvesterCycleState.MovingToOre;
                            break;
                        }
                        float mined = Math.Min(activeNode.RemainingValue, Math.Min(hSpec.HarvestRatePerSec * dt, hSpec.CarryCapacity - harv.CarriedResources));
                        activeNode.RemainingValue -= mined;
                        harv.CarriedResources += mined;
                        if (harv.CarriedResources >= hSpec.CarryCapacity - 0.01f || activeNode.RemainingValue <= 0f)
                        {
                            harv.HarvesterState = HarvesterCycleState.ReturningToRefinery;
                        }
                        break;

                    case HarvesterCycleState.ReturningToRefinery:
                        SimEntity refinery = FindNearestRefinery(harv.OwnerSeatId, harv.Position);
                        if (refinery == null) break;
                        if (DistanceXZ(harv.Position, refinery.Position) <= 7.5f)
                        {
                            harv.Waypoints.Clear();
                            harv.HarvesterState = HarvesterCycleState.Unloading;
                        }
                        else if (harv.WaypointIndex >= harv.Waypoints.Count)
                        {
                            SetEntityMoveGoal(harv, refinery.Position, attackMove: false);
                        }
                        break;

                    case HarvesterCycleState.Unloading:
                        float unloaded = Math.Min(harv.CarriedResources, hSpec.UnloadRatePerSec * dt);
                        harv.CarriedResources -= unloaded;
                        if (_seats.TryGetValue(harv.OwnerSeatId, out var ownerSeat))
                        {
                            ownerSeat.Funds += (int)Math.Round(unloaded);
                        }
                        if (harv.CarriedResources <= 0.01f)
                        {
                            harv.CarriedResources = 0f;
                            harv.HarvesterState = HarvesterCycleState.MovingToOre;
                        }
                        break;
                }
            }
        }

        private void TickTacticalReflexes()
        {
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
                Float3 retreatAnchor = FindSeatAnchorPosition(unit.OwnerSeatId);
                TacticalReflexExecutor.ExecuteEntityMicro(unit, primaryWpn, _queryScratch, retreatAnchor, _map.Terrain);
            }
        }

        private void TickEntityMovementAndCrush(float dt)
        {
            var playable = _map.Terrain.PlayableBounds;

            for (int i = 0; i < _entities.Count; i++)
            {
                var ent = _entities[i];
                ent.PrevPosition = ent.Position;
                ent.PrevYawDeg = ent.YawDeg;
                ent.PrevTurretYawDeg = ent.TurretYawDeg;

                if (!ent.IsAlive)
                {
                    // Preserve velocity at moment of death so spawnOnDeath wrecks inherit momentum.
                    continue;
                }

                if (ent.IsStructure)
                {
                    ent.Velocity = Float3.Zero;
                    continue;
                }

                string domain = ent.Spec.Locomotor?.Domain ?? "Land";
                Float2 sepVel = _spatialHash.ComputeSeparationVelocity(ent, _queryScratch);

                float moveVx = 0f;
                float moveVz = 0f;

                if (ent.WaypointIndex < ent.Waypoints.Count)
                {
                    Float3 wp = ent.Waypoints[ent.WaypointIndex];
                    float dx = wp.X - ent.Position.X;
                    float dz = wp.Z - ent.Position.Z;
                    float dist = (float)Math.Sqrt(dx * dx + dz * dz);

                    if (dist <= 0.75f)
                    {
                        ent.WaypointIndex++;
                        if (ent.WaypointIndex >= ent.Waypoints.Count)
                        {
                            ent.Waypoints.Clear();
                            ent.WaypointIndex = 0;
                            ent.AttackMoveActive = false;
                        }
                    }
                    else
                    {
                        string surfTag = ResolveSurfaceTagAt(ent.Position);
                        var surfRule = _rules.GetSurfaceRule(surfTag);
                        float surfMul = 1f;
                        if (surfRule.SpeedMulByDomain != null && surfRule.SpeedMulByDomain.TryGetValue(domain, out float m))
                        {
                            surfMul = m;
                        }

                        float maxSpeed = Math.Max(0.5f, (ent.Spec.Locomotor?.MaxSpeed ?? 6f) * surfMul);
                        moveVx = (dx / dist) * maxSpeed;
                        moveVz = (dz / dist) * maxSpeed;
                    }
                }

                float totalVx = moveVx + sepVel.X;
                float totalVz = moveVz + sepVel.Y;
                float totalSpeedSq = totalVx * totalVx + totalVz * totalVz;

                if (totalSpeedSq < 1e-4f)
                {
                    ent.Velocity = Float3.Zero;
                    continue;
                }

                float nx = Math.Max(playable.MinX, Math.Min(playable.MaxX, ent.Position.X + totalVx * dt));
                float nz = Math.Max(playable.MinZ, Math.Min(playable.MaxZ, ent.Position.Z + totalVz * dt));

                // Respect building occupancy & impassable cliffs for non-air units.
                if (!string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    var nextCell = _map.Terrain.WorldToCell(nx, nz);
                    if (!_map.Nav.IsPassable(nextCell.X, nextCell.Y, domain))
                    {
                        ent.Velocity = Float3.Zero;
                        continue;
                    }
                }

                float ny = string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase)
                    ? ent.Position.Y
                    : _map.Terrain.SampleHeight(nx, nz);

                ent.Velocity = new Float3(totalVx, 0f, totalVz);
                ent.Position = new Float3(nx, ny, nz);

                if (moveVx * moveVx + moveVz * moveVz > 0.05f)
                {
                    float targetYaw = (float)(Math.Atan2(moveVx, moveVz) * (180.0 / Math.PI));
                    float turnRate = Math.Max(30f, ent.Spec.Locomotor?.TurnRateDeg ?? 180f);
                    ent.YawDeg = MoveTowardsAngleDeg(ent.YawDeg, targetYaw, turnRate * dt);
                }

                // C&C Crush check: heavy tanks run over enemy infantry / sandbags.
                int myCrush = ent.Spec.Locomotor?.CrushLevel ?? 0;
                if (myCrush > 0 && !string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    float crushRadius = Math.Max(1.0f, ent.Spec.FootprintRadiusMeters);
                    _spatialHash.QueryCircleXZ(ent.Position, crushRadius + 1.0f, _queryScratch);
                    for (int c = 0; c < _queryScratch.Count; c++)
                    {
                        var victim = _queryScratch[c];
                        if (!victim.IsAlive || victim.OwnerSeatId == ent.OwnerSeatId || victim.IsStructure) continue;
                        int crushable = victim.Spec.Locomotor?.CrushableLevel ?? 0;
                        if (crushable > 0 && myCrush >= crushable &&
                            DistanceXZ(ent.Position, victim.Position) <= crushRadius + victim.Spec.FootprintRadiusMeters * 0.6f)
                        {
                            victim.Hp = 0f;
                            _tickEvents.Add(new SimEvent(SimEventKind.EntityCrushed, WorldTick, ent.OwnerSeatId,
                                ent.EntityId, victim.EntityId, victim.Spec.Id, victim.Position));
                        }
                    }
                }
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

        private void TickWeapons(float dt)
        {
            for (int i = 0; i < _entities.Count; i++)
            {
                var attacker = _entities[i];
                if (!attacker.IsAlive || attacker.WeaponCooldowns.Length == 0) continue;

                for (int w = 0; w < attacker.WeaponCooldowns.Length; w++)
                {
                    if (attacker.WeaponCooldowns[w] > 0f)
                    {
                        attacker.WeaponCooldowns[w] = Math.Max(0f, attacker.WeaponCooldowns[w] - dt);
                    }
                }

                int wCount = Math.Min(attacker.WeaponCooldowns.Length, attacker.Spec.WeaponIds?.Count ?? 0);
                if (wCount == 0) continue;

                bool aimedTurret = false;
                bool isMoving = attacker.Velocity.LengthSquared > 0.04f;

                for (int w = 0; w < wCount; w++)
                {
                    if (!_db.Weapons.TryGetById(attacker.Spec.WeaponIds[w], out var wpn)) continue;

                    SimEntity target = ResolveTargetSpatial(attacker, wpn);
                    bool firingAtGround = false;
                    Float3 aimTargetPos = default;

                    if (target != null)
                    {
                        aimTargetPos = new Float3(target.Position.X, target.Position.Y + 1.0f, target.Position.Z);
                    }
                    else if (attacker.ForceAttackGroundActive)
                    {
                        float dGround = DistanceXZ(attacker.Position, attacker.ForceAttackGroundPosition);
                        if (dGround <= wpn.MaxRangeMeters && dGround >= wpn.MinRangeMeters)
                        {
                            firingAtGround = true;
                            aimTargetPos = attacker.ForceAttackGroundPosition;
                        }
                    }

                    if (!aimedTurret && (target != null || firingAtGround))
                    {
                        float dx = aimTargetPos.X - attacker.Position.X;
                        float dz = aimTargetPos.Z - attacker.Position.Z;
                        attacker.TurretYawDeg = (float)(Math.Atan2(dx, dz) * (180.0 / Math.PI));
                        aimedTurret = true;
                    }

                    if (target == null && !firingAtGround) continue;
                    if (attacker.WeaponCooldowns[w] > 0f) continue;
                    if (isMoving && !wpn.CanFireWhileMoving) continue;

                    attacker.WeaponCooldowns[w] = Math.Max(0.1f, wpn.ReloadSec);
                    attacker.LastFiredSec = MatchTimeSec;
                    if (target != null)
                    {
                        FireWeapon(attacker, target, wpn);
                    }
                    else
                    {
                        FireWeaponAtPoint(attacker, aimTargetPos, wpn);
                    }
                }

                if (!aimedTurret)
                {
                    attacker.TurretYawDeg = attacker.YawDeg;
                }
            }
        }

        private SimEntity ResolveTargetSpatial(SimEntity attacker, WeaponSpec wpn)
        {
            float baseMaxRange = wpn.MaxRangeMeters;
            float highBonus = Math.Max(0f, _db.GlobalRules.ElevationRules?.HighGroundRangeBonusMeters ?? 0f);
            float elevThreshold = Math.Max(0.5f, _db.GlobalRules.ElevationRules?.ElevationThresholdMeters ?? 3.0f);
            float searchRadius = baseMaxRange + highBonus;

            if (attacker.TargetEntityId > 0 && _entityById.TryGetValue(attacker.TargetEntityId, out var explicitTarget) && explicitTarget.IsAlive)
            {
                float effRange = baseMaxRange + ((attacker.Position.Y - explicitTarget.Position.Y >= elevThreshold) ? highBonus : 0f);
                float d = DistanceXZ(attacker.Position, explicitTarget.Position);
                if (d <= effRange && CanWeaponTargetDomain(wpn, explicitTarget.Spec.Locomotor?.Domain))
                {
                    return explicitTarget;
                }
            }

            _spatialHash.QueryCircleXZ(attacker.Position, searchRadius, _queryScratch);
            SimEntity best = null;
            float bestDist = searchRadius;

            for (int i = 0; i < _queryScratch.Count; i++)
            {
                var cand = _queryScratch[i];
                if (!cand.IsAlive || cand.OwnerSeatId == attacker.OwnerSeatId || cand.OwnerSeatId == 0) continue;
                if (!CanWeaponTargetDomain(wpn, cand.Spec.Locomotor?.Domain)) continue;

                // Respect stealth: cannot auto-target stealthed enemy unless detected by our seat!
                if (cand.Spec.IsStealth && _seats.TryGetValue(attacker.OwnerSeatId, out var seat))
                {
                    var cell = _map.Terrain.WorldToCell(cand.Position.X, cand.Position.Z);
                    if (!seat.Fog.IsStealthDetectedAt(cell.X, cell.Y)) continue;
                }

                float effRange = baseMaxRange + ((attacker.Position.Y - cand.Position.Y >= elevThreshold) ? highBonus : 0f);
                float d = DistanceXZ(attacker.Position, cand.Position);
                if (d <= effRange && d <= bestDist && d >= wpn.MinRangeMeters)
                {
                    bestDist = d;
                    best = cand;
                }
            }
            return best;
        }

        private void FireWeapon(SimEntity attacker, SimEntity target, WeaponSpec wpn)
        {
            Float3 muzzle = new Float3(attacker.Position.X, attacker.Position.Y + 1.6f, attacker.Position.Z);
            Float3 aimPoint = new Float3(target.Position.X, target.Position.Y + 1.0f, target.Position.Z);

            _tickEvents.Add(new SimEvent(SimEventKind.WeaponFired, WorldTick, attacker.OwnerSeatId,
                attacker.EntityId, target.EntityId, wpn.Id, muzzle, aimPoint));

            if (string.Equals(wpn.DeliveryType, "Instant", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(wpn.DeliveryType, "Beam", StringComparison.OrdinalIgnoreCase) ||
                wpn.ProjectileSpeed <= 0.1f)
            {
                ApplyWeaponImpact(attacker.OwnerSeatId, attacker.EntityId, wpn, aimPoint, (aimPoint - muzzle).Normalized(), target);
                return;
            }

            float dist = Math.Max(0.5f, (aimPoint - muzzle).Length);
            float flightTime = dist / wpn.ProjectileSpeed;
            float g = GravityMetersPerSecSq * Math.Max(0f, wpn.GravityMul);
            float vx = (aimPoint.X - muzzle.X) / flightTime;
            float vz = (aimPoint.Z - muzzle.Z) / flightTime;
            float vy = (aimPoint.Y - muzzle.Y + 0.5f * g * flightTime * flightTime) / flightTime;

            var proj = new SimProjectile(
                _nextProjectileId++,
                attacker.OwnerSeatId,
                attacker.EntityId,
                wpn,
                visualModelId: string.Empty,
                startPos: muzzle,
                initialVelocity: new Float3(vx, vy, vz),
                targetEntityId: target.EntityId);
            _projectiles.Add(proj);
        }

        private void FireWeaponAtPoint(SimEntity attacker, Float3 aimPoint, WeaponSpec wpn)
        {
            Float3 muzzle = new Float3(attacker.Position.X, attacker.Position.Y + 1.6f, attacker.Position.Z);

            _tickEvents.Add(new SimEvent(SimEventKind.WeaponFired, WorldTick, attacker.OwnerSeatId,
                attacker.EntityId, -1, wpn.Id, muzzle, aimPoint));

            if (string.Equals(wpn.DeliveryType, "Instant", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(wpn.DeliveryType, "Beam", StringComparison.OrdinalIgnoreCase) ||
                wpn.ProjectileSpeed <= 0.1f)
            {
                ApplyWeaponImpact(attacker.OwnerSeatId, attacker.EntityId, wpn, aimPoint, (aimPoint - muzzle).Normalized(), null);
                return;
            }

            float dist = Math.Max(0.5f, (aimPoint - muzzle).Length);
            float flightTime = dist / wpn.ProjectileSpeed;
            float g = GravityMetersPerSecSq * Math.Max(0f, wpn.GravityMul);
            float vx = (aimPoint.X - muzzle.X) / flightTime;
            float vz = (aimPoint.Z - muzzle.Z) / flightTime;
            float vy = (aimPoint.Y - muzzle.Y + 0.5f * g * flightTime * flightTime) / flightTime;

            var proj = new SimProjectile(
                _nextProjectileId++,
                attacker.OwnerSeatId,
                attacker.EntityId,
                wpn,
                visualModelId: string.Empty,
                startPos: muzzle,
                initialVelocity: new Float3(vx, vy, vz),
                targetEntityId: -1);
            _projectiles.Add(proj);
        }

        private void TickProjectiles(float dt)
        {
            for (int i = _projectiles.Count - 1; i >= 0; i--)
            {
                var p = _projectiles[i];
                if (!p.IsActive)
                {
                    _projectiles.RemoveAt(i);
                    continue;
                }

                p.PrevPosition = p.Position;
                p.AgeSec += dt;

                float g = GravityMetersPerSecSq * Math.Max(0f, p.Weapon.GravityMul);
                p.Velocity = new Float3(p.Velocity.X, p.Velocity.Y - g * dt, p.Velocity.Z);
                p.Position = new Float3(
                    p.Position.X + p.Velocity.X * dt,
                    p.Position.Y + p.Velocity.Y * dt,
                    p.Position.Z + p.Velocity.Z * dt);

                bool hit = false;
                SimEntity directTarget = null;

                if (p.TargetEntityId > 0 && _entityById.TryGetValue(p.TargetEntityId, out var tgt) && tgt.IsAlive)
                {
                    float hitR = Math.Max(1.5f, tgt.Spec.FootprintRadiusMeters + 0.5f);
                    if ((p.Position - new Float3(tgt.Position.X, tgt.Position.Y + 1.0f, tgt.Position.Z)).Length <= hitR)
                    {
                        hit = true;
                        directTarget = tgt;
                    }
                }

                float groundY = _map.Terrain.SampleHeight(p.Position.X, p.Position.Z);
                float waterY = _map.Terrain.SampleWaterLevel(p.Position.X, p.Position.Z);
                float impactSurfaceY = float.IsNegativeInfinity(waterY) ? groundY : Math.Max(groundY, waterY);

                if (!hit && (p.Position.Y <= impactSurfaceY || p.AgeSec >= p.MaxLifetimeSec))
                {
                    p.Position = new Float3(p.Position.X, impactSurfaceY, p.Position.Z);
                    hit = true;
                }

                if (hit)
                {
                    p.IsActive = false;
                    ApplyWeaponImpact(p.OwnerSeatId, p.SourceEntityId, p.Weapon, p.Position, p.Velocity.Normalized(), directTarget);
                    _projectiles.RemoveAt(i);
                }
            }
        }

        private void ApplyWeaponImpact(
            int ownerSeatId,
            int sourceEntityId,
            WeaponSpec wpn,
            Float3 impactPos,
            Float3 hitDir,
            SimEntity directTarget)
        {
            _tickEvents.Add(new SimEvent(SimEventKind.ProjectileImpacted, WorldTick, ownerSeatId,
                sourceEntityId, directTarget?.EntityId ?? -1, wpn.ImpactFxId ?? wpn.Id, impactPos));

            // Optional weapon-spawned temporary surface zone (radiation / fire / crater cover).
            if (!string.IsNullOrEmpty(wpn.ImpactFxId) && _db.Fx.TryGetById(wpn.ImpactFxId, out var fxSpec) &&
                !string.IsNullOrEmpty(fxSpec.TemporarySurfaceTag) && fxSpec.TemporarySurfaceDurationSec > 0f)
            {
                AddDynamicSurfaceZone(fxSpec.TemporarySurfaceTag, new Float2(impactPos.X, impactPos.Z),
                    Math.Max(2f, fxSpec.TemporarySurfaceRadiusMeters), fxSpec.TemporarySurfaceDurationSec);
            }

            float attackerHeight = _entityById.TryGetValue(sourceEntityId, out var src) ? src.Position.Y : impactPos.Y;
            bool isExplicitForceAttack = src != null && src.ForceAttackActive;

            if (wpn.SplashRadiusMeters > 0.05f)
            {
                float r = wpn.SplashRadiusMeters;
                _spatialHash.QueryCircleXZ(impactPos, r + 5f, _queryScratch);
                for (int i = 0; i < _queryScratch.Count; i++)
                {
                    var victim = _queryScratch[i];
                    if (!victim.IsAlive) continue;
                    bool isFriendly = victim.OwnerSeatId == ownerSeatId;
                    float ffMul = isFriendly
                        ? (wpn.FriendlyFireMul > 0f ? wpn.FriendlyFireMul : (isExplicitForceAttack && victim.EntityId != sourceEntityId ? 1f : 0f))
                        : 1f;
                    if (ffMul <= 0f) continue;

                    float dist = DistanceXZ(impactPos, victim.Position);
                    if (dist > r + victim.Spec.FootprintRadiusMeters) continue;

                    float falloff = Math.Max(0.25f, 1f - dist / Math.Max(0.5f, r + victim.Spec.FootprintRadiusMeters));
                    ApplyDamageToEntity(victim, wpn, attackerHeight, hitDir, falloff * ffMul);
                }
            }
            else if (directTarget != null && directTarget.IsAlive)
            {
                bool isFriendly = directTarget.OwnerSeatId == ownerSeatId;
                float ffMul = isFriendly
                    ? (wpn.FriendlyFireMul > 0f ? wpn.FriendlyFireMul : (isExplicitForceAttack ? 1f : 0f))
                    : 1f;
                if (ffMul > 0f)
                {
                    ApplyDamageToEntity(directTarget, wpn, attackerHeight, hitDir, ffMul);
                }
            }
        }

        private void ApplyDamageToEntity(SimEntity victim, WeaponSpec wpn, float attackerHeight, Float3 hitDir, float extraMul)
        {
            float armorMul = _rules.GetDamageMultiplier(wpn.DamageType, victim.Spec.ArmorType);
            float elevMul = _rules.GetElevationDamageMultiplier(attackerHeight, victim.Position.Y);

            float rad = victim.YawDeg * (float)(Math.PI / 180.0);
            var victimFwd = new Float3((float)Math.Sin(rad), 0f, (float)Math.Cos(rad));
            float dirMul = CombatRuleLookup.GetDirectionalArmorMultiplier(victimFwd, hitDir, victim.Spec.DirectionalArmor);

            var surfaceRule = _rules.GetSurfaceRule(ResolveSurfaceTagAt(victim.Position));
            float coverMul = string.Equals(victim.Spec.Category, "Infantry", StringComparison.OrdinalIgnoreCase)
                ? surfaceRule.CoverDamageMul
                : 1f;

            float finalDamage = wpn.Damage * armorMul * elevMul * dirMul * coverMul * extraMul;
            if (finalDamage <= 0f) return;

            victim.Hp -= finalDamage;
            victim.LastDamagedSec = MatchTimeSec;

            if (victim.IsStructure || victim.Spec.Harvester != null)
            {
                string alertTag = victim.IsStructure ? "BASE_UNDER_ATTACK" : "HARVESTER_UNDER_ATTACK";
                _tickEvents.Add(new SimEvent(SimEventKind.UrgentAlert, WorldTick, victim.OwnerSeatId,
                    victim.EntityId, -1, alertTag, victim.Position));
            }
        }

        private void CleanupDeadEntities()
        {
            for (int i = _entities.Count - 1; i >= 0; i--)
            {
                var ent = _entities[i];
                if (ent.IsAlive) continue;

                _tickEvents.Add(new SimEvent(SimEventKind.EntityDestroyed, WorldTick, ent.OwnerSeatId,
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
                                _projectiles.Add(new SimProjectile(
                                    _nextProjectileId++,
                                    ent.OwnerSeatId,
                                    ent.EntityId,
                                    deathWpn,
                                    visualModelId: spawn.EntityOrProjectileId,
                                    startPos: ent.Position,
                                    initialVelocity: vel,
                                    targetEntityId: -1));
                            }
                            else
                            {
                                ApplyWeaponImpact(ent.OwnerSeatId, ent.EntityId, deathWpn, ent.Position, Float3.Up, null);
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

        private void RemoveEntityImmediate(SimEntity ent)
        {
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
                }
            }
        }

        private void RefreshAllSeatFog()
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

        private bool IsWithinBuildRadius(int seatId, Float3 targetPos)
        {
            bool hasAnyBuildHub = false;
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId) continue;
                if (e.Spec.ProvidesBuildRadiusMeters > 0.1f)
                {
                    hasAnyBuildHub = true;
                    if (DistanceXZ(e.Position, targetPos) <= e.Spec.ProvidesBuildRadiusMeters)
                    {
                        return true;
                    }
                }
            }

            // If seat has no hub structure yet (e.g. sandbox test), allow placement; otherwise enforce radius!
            return !hasAnyBuildHub;
        }

        private static void GetStructureGridSize(EntitySpec spec, out int fw, out int fh)
        {
            fw = spec.BuildingGridSize != null && spec.BuildingGridSize.Length >= 2 ? Math.Max(1, spec.BuildingGridSize[0]) : 2;
            fh = spec.BuildingGridSize != null && spec.BuildingGridSize.Length >= 2 ? Math.Max(1, spec.BuildingGridSize[1]) : 2;
        }

        private int FindNearestOreNode(Float3 fromPos)
        {
            int bestIdx = -1;
            float bestDist = float.MaxValue;
            for (int i = 0; i < _resourceNodes.Count; i++)
            {
                if (_resourceNodes[i].RemainingValue <= 0f) continue;
                float d = DistanceXZ(fromPos, _resourceNodes[i].Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private SimEntity FindNearestRefinery(int seatId, Float3 fromPos)
        {
            SimEntity best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId || !e.Spec.IsRefinery) continue;
                float d = DistanceXZ(fromPos, e.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = e;
                }
            }
            return best;
        }

        public bool SeatHasPrerequisites(int seatId, List<string> prereqs) => HasPrerequisites(seatId, prereqs);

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

        /// <summary>
        /// Returns the seat's active Primary Main Base (Construction Yard or MCV).
        /// Defaults to earliest creation order; if #1 is destroyed, automatically falls back to #2, #3, etc.
        /// </summary>
        public SimEntity GetPrimaryMainBase(int seatId) =>
            GetPrimaryBuilding(seatId, PrimaryBuildingCategory.MainBase);

        /// <summary>
        /// Returns the seat's Primary deployed Construction Yard (ordered by creation time, or player-designated Primary).
        /// Returns null when the seat has no deployed Construction Yard.
        /// </summary>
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

        /// <summary>
        /// Returns the seat's Primary undeployed MCV (ordered by creation time, or player-designated Primary).
        /// </summary>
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

        /// <summary>
        /// Returns the single Primary Building for the given category (MainBase / InfantryFactory / VehicleFactory / etc.),
        /// respecting player designation (double-click / Ctrl+Space) and falling back by creation order when destroyed.
        /// </summary>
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
                if (earliest == null || e.CreatedOrder < earliest.CreatedOrder)
                {
                    earliest = e;
                }
            }

            if (earliest != null)
            {
                seat.SetPrimaryEntityId(category, earliest.EntityId);
            }
            else
            {
                seat.ClearPrimaryEntityId(category);
            }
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
                if (slot != null && slot.IsReady)
                {
                    return slot.DefId;
                }
            }
            return null;
        }

        private int CountBuildHubs(int seatId)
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

        private bool HasQueuedUnit(int seatId, string defId)
        {
            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId || e.ProductionQueue.Count == 0) continue;
                foreach (var item in e.ProductionQueue)
                {
                    if (string.Equals(item.DefId, defId, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private bool CancelLastQueuedUnit(int seatId, string defId)
        {
            for (int i = _entities.Count - 1; i >= 0; i--)
            {
                var e = _entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId || e.ProductionQueue.Count == 0) continue;
                var items = new List<ProductionQueueItem>(e.ProductionQueue);
                for (int k = items.Count - 1; k >= 0; k--)
                {
                    if (string.Equals(items[k].DefId, defId, StringComparison.OrdinalIgnoreCase))
                    {
                        items.RemoveAt(k);
                        e.ProductionQueue.Clear();
                        for (int m = 0; m < items.Count; m++) e.ProductionQueue.Enqueue(items[m]);
                        return true;
                    }
                }
            }
            return false;
        }

        private bool HasPrerequisites(int seatId, List<string> prereqs)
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

        private Float3 ResolveDestination(SeatCommand cmd)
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

        private SimEntity FindProducerForSeat(int seatId, EntitySpec prodDef)
        {
            var primaryCat = ResolveFactoryPrimaryCategory(prodDef?.Category);
            var primary = GetPrimaryBuilding(seatId, primaryCat);
            if (primary != null) return primary;

            for (int i = 0; i < _entities.Count; i++)
            {
                var e = _entities[i];
                if (e.IsAlive && e.OwnerSeatId == seatId && e.IsStructure)
                {
                    return e;
                }
            }
            return null;
        }

        private static PrimaryBuildingCategory ResolveFactoryPrimaryCategory(string category)
        {
            if (string.Equals(category, "Infantry", StringComparison.OrdinalIgnoreCase)) return PrimaryBuildingCategory.InfantryFactory;
            if (string.Equals(category, "Aircraft", StringComparison.OrdinalIgnoreCase)) return PrimaryBuildingCategory.AircraftFactory;
            if (string.Equals(category, "Ship", StringComparison.OrdinalIgnoreCase)) return PrimaryBuildingCategory.NavalFactory;
            return PrimaryBuildingCategory.VehicleFactory;
        }

        private static bool HasEntityTag(EntitySpec spec, string tag)
        {
            if (spec?.Tags == null || string.IsNullOrEmpty(tag)) return false;
            for (int i = 0; i < spec.Tags.Count; i++)
            {
                if (string.Equals(spec.Tags[i], tag, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static float MoveTowardsAngleDeg(float current, float target, float maxDelta)
        {
            float diff = (target - current) % 360f;
            if (diff > 180f) diff -= 360f;
            else if (diff < -180f) diff += 360f;
            if (Math.Abs(diff) <= maxDelta) return target;
            return current + Math.Sign(diff) * maxDelta;
        }

        private Float3 FindSeatAnchorPosition(int seatId)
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

        private static bool CanWeaponTargetDomain(WeaponSpec wpn, string targetDomain)
        {
            if (wpn.TargetDomains == null || wpn.TargetDomains.Count == 0) return true;
            string dom = string.IsNullOrEmpty(targetDomain) ? "Land" : targetDomain;
            for (int i = 0; i < wpn.TargetDomains.Count; i++)
            {
                if (string.Equals(wpn.TargetDomains[i], dom, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static float DistanceXZ(Float3 a, Float3 b)
        {
            float dx = a.X - b.X;
            float dz = a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        private CommandAck MakeAck(string cmdId, int seatId, CommandResultCode code, string msg)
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

        internal sealed class SeatRuntime : IPlayerSeat
        {
            private readonly SimulationWorld _world;
            public int SeatId { get; }
            public string FactionId { get; }
            public int HouseColorSlot { get; }
            public bool IsHuman { get; }
            public int Funds { get; set; }
            public int PowerProduced { get; private set; }
            public int PowerConsumed { get; private set; }
            public bool IsLowPower => PowerConsumed > PowerProduced;
            public SeatFogOfWar Fog { get; }
            public SeatFogOfWar FogState => Fog;
            private StructureBuildSlot _buildingSlot;
            private StructureBuildSlot _defenseSlot;
            private readonly Dictionary<PrimaryBuildingCategory, int> _primaryByCategory = new Dictionary<PrimaryBuildingCategory, int>(6);
            private readonly HashSet<PrimaryBuildingCategory> _explicitPrimaryCategories = new HashSet<PrimaryBuildingCategory>();

            public StructureBuildSlot GetStructureSlot(bool isDefense) => isDefense ? _defenseSlot : _buildingSlot;

            public void SetStructureSlot(bool isDefense, StructureBuildSlot slot)
            {
                if (isDefense) _defenseSlot = slot;
                else _buildingSlot = slot;
            }

            public int GetPrimaryEntityId(PrimaryBuildingCategory category) =>
                _primaryByCategory.TryGetValue(category, out int id) ? id : -1;

            public void SetPrimaryEntityId(PrimaryBuildingCategory category, int entityId) =>
                _primaryByCategory[category] = entityId;

            public void ClearPrimaryEntityId(PrimaryBuildingCategory category) =>
                _primaryByCategory.Remove(category);

            public void MarkExplicitPrimary(PrimaryBuildingCategory category) =>
                _explicitPrimaryCategories.Add(category);

            public bool IsExplicitPrimary(PrimaryBuildingCategory category) =>
                _explicitPrimaryCategories.Contains(category);

            public SeatRuntime(SimulationWorld world, int seatId, string factionId, int houseColorSlot, bool isHuman, int startingFunds, int gridW, int gridH)
            {
                _world = world;
                SeatId = seatId;
                FactionId = factionId ?? string.Empty;
                HouseColorSlot = houseColorSlot;
                IsHuman = isHuman;
                Funds = startingFunds;
                Fog = new SeatFogOfWar(seatId, gridW, gridH);
            }

            public void RecalculatePower(IReadOnlyList<SimEntity> entities)
            {
                int prod = 0;
                int cons = 0;
                for (int i = 0; i < entities.Count; i++)
                {
                    var e = entities[i];
                    if (!e.IsAlive || e.OwnerSeatId != SeatId) continue;
                    if (e.Spec.PowerDelta > 0) prod += e.Spec.PowerDelta;
                    else if (e.Spec.PowerDelta < 0) cons += -e.Spec.PowerDelta;
                }
                PowerProduced = prod;
                PowerConsumed = cons;
            }

            public SeatEconomyState BuildEconomyState(IReadOnlyList<SimEntity> entities)
            {
                var idleFactories = new List<string>();
                int harvesters = 0;
                for (int i = 0; i < entities.Count; i++)
                {
                    var e = entities[i];
                    if (!e.IsAlive || e.OwnerSeatId != SeatId) continue;
                    if (e.IsStructure && e.ProductionQueue.Count == 0 && !e.Spec.IsRefinery) idleFactories.Add(e.Spec.Id);
                    if (e.Spec.Harvester != null || (e.Spec.Tags != null && e.Spec.Tags.Contains("Harvester"))) harvesters++;
                }

                return new SeatEconomyState
                {
                    Funds = Funds,
                    PowerProduced = PowerProduced,
                    PowerConsumed = PowerConsumed,
                    HarvesterCount = harvesters,
                    IdleFactories = idleFactories
                };
            }

            public SeatObservationSnapshot CaptureObservation() => _world.CaptureObservationForSeat(this);
            public CommandAck ValidateCommand(SeatCommand command) => _world.ValidateCommandForSeat(this, command);
            public CommandAck SubmitCommand(SeatCommand command) => _world.ExecuteCommandForSeat(this, command);
        }
    }
}
