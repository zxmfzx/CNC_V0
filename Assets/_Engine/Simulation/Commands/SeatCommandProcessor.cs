using System;
using Cnc.Core;

namespace Cnc.Simulation
{
    internal sealed class SeatCommandProcessor
    {
        private readonly SimulationWorld _world;
        private readonly System.Collections.Generic.List<SimEntity> _moveGroupScratch =
            new System.Collections.Generic.List<SimEntity>(64);

        public SeatCommandProcessor(SimulationWorld world)
        {
            _world = world;
        }

        public CommandAck Validate(SeatRuntime seat, SeatCommand cmd)
        {
            if (cmd == null)
            {
                return _world.MakeAck(string.Empty, seat.SeatId, CommandResultCode.InvalidTarget, "Command is null.");
            }

            if (cmd.SeatId != seat.SeatId)
            {
                return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.UnauthorizedSeat, "SeatId mismatch.");
            }

            var db = _world.Database;
            var map = _world.Map;

            switch (cmd.Kind)
            {
                case SeatCommandKind.ProduceEntity:
                    if (!db.Entities.TryGetById(cmd.DefId, out var prodDef))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"Unknown entity '{cmd.DefId}'.");
                    }
                    if (!IsFactionCompatible(seat.FactionId, prodDef.FactionId))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.UnauthorizedSeat,
                            $"Entity '{prodDef.Id}' belongs to faction '{prodDef.FactionId}', not '{seat.FactionId}'.");
                    }
                    if (SimulationWorld.HasEntityTag(prodDef, "TransformOnly"))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit,
                            $"Entity '{prodDef.Id}' can only be entered via transformation.");
                    }
                    bool isStructProd = string.Equals(prodDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                    bool isNanoCoreProd = isStructProd && !string.IsNullOrWhiteSpace(prodDef.NanoCoreEntityId);
                    if (isStructProd)
                    {
                        if (SimulationWorld.IsConstructionYard(prodDef))
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit,
                                $"Construction Yard '{prodDef.Id}' cannot be built directly; deploy an MCV instead.");
                        }
                        if (_world.CountBuildHubs(seat.SeatId) <= 0)
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.TechLocked,
                                "Deploy an MCV into a Construction Yard before constructing structures.");
                        }
                        if (isNanoCoreProd)
                        {
                            if (!db.Entities.ContainsId(prodDef.NanoCoreEntityId))
                            {
                                return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit,
                                    $"Missing Nano-Core entity '{prodDef.NanoCoreEntityId}'.");
                            }
                            if (_world.GetPrimaryConstructionYard(seat.SeatId) == null)
                            {
                                return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.TechLocked,
                                    "Requires a deployed Construction Yard to manufacture Nano-Cores.");
                            }
                        }
                        else
                        {
                            bool isDefense = SimulationWorld.IsDefenseStructure(prodDef);
                            var activeSlot = seat.GetStructureSlot(isDefense);
                            if (activeSlot != null)
                            {
                                return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.CooldownActive,
                                    activeSlot.IsReady
                                        ? $"Structure '{activeSlot.DefId}' is ready to place."
                                        : $"Already constructing '{activeSlot.DefId}'.");
                            }
                        }
                    }
                    if (seat.Funds < prodDef.Cost)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InsufficientFunds,
                            $"Need {prodDef.Cost}, have {seat.Funds}.");
                    }
                    if (!_world.SeatHasPrerequisites(seat.SeatId, prodDef.Prerequisites))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.TechLocked,
                            $"Missing prerequisite for '{prodDef.Id}'.");
                    }
                    if (!isStructProd && _world.FindStrictProducerForSeat(seat.SeatId, prodDef) == null)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.TechLocked,
                            $"No production facility available for '{prodDef.Id}'.");
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.PlaceStructure:
                    if (!db.Entities.TryGetById(cmd.DefId, out var def))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"Unknown entity '{cmd.DefId}'.");
                    }
                    if (!string.Equals(def.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"Entity '{def.Id}' is not a Structure.");
                    }
                    if (SimulationWorld.IsConstructionYard(def))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit,
                            $"Construction Yard '{def.Id}' must be deployed from an MCV.");
                    }
                    if (!IsFactionCompatible(seat.FactionId, def.FactionId))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.UnauthorizedSeat,
                            $"Structure '{def.Id}' does not belong to faction '{seat.FactionId}'.");
                    }
                    bool placeIsDefense = SimulationWorld.IsDefenseStructure(def);
                    var readySlot = seat.GetStructureSlot(placeIsDefense);
                    bool consumingReadySlot = readySlot != null && readySlot.IsReady &&
                        string.Equals(readySlot.DefId, def.Id, StringComparison.OrdinalIgnoreCase);
                    if (!consumingReadySlot)
                    {
                        if (seat.Funds < def.Cost)
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InsufficientFunds,
                                $"Need {def.Cost}, have {seat.Funds}.");
                        }
                        if (!_world.SeatHasPrerequisites(seat.SeatId, def.Prerequisites))
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.TechLocked,
                                $"Missing prerequisite for '{def.Id}'.");
                        }
                    }
                    {
                        float cellSize = map.Spec.Bounds?.CellSizeMeters ?? 1f;
                        float cardinalYaw = SimulationWorld.NormalizeCardinalYawDeg(cmd.PlacementYawDeg);
                        SimulationWorld.GetRotatedStructureGridSize(def, cardinalYaw, cellSize, out int fw, out int fh);
                        bool onWater = string.Equals(def.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
                        var snapped = _world.SnapStructurePlacementXZ(cmd.TargetPosition.X, cmd.TargetPosition.Z);
                        Float3 placePos = new Float3(snapped.X, cmd.TargetPosition.Y, snapped.Y);

                        if (!string.IsNullOrWhiteSpace(cmd.SemanticZoneId))
                        {
                            if (!TacticalReflexExecutor.TrySolveSemanticPlacement(map.Terrain, map.Nav, map.Topology, cmd.SemanticZoneId, fw, fh, onWater, 8, out placePos))
                            {
                                return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.BlockedFootprint,
                                    $"No legal placement in zone '{cmd.SemanticZoneId}'.");
                            }
                        }
                        else
                        {
                            var cell = map.Terrain.WorldToCell(placePos.X, placePos.Z);
                            if (!map.Nav.CanPlaceFootprint(cell, fw, fh, onWater))
                            {
                                bool oreBlocked = !onWater && map.Nav.HasOreInFootprint(cell, fw, fh);
                                bool obsBlocked = !onWater && map.Nav.HasObstacleInFootprint(cell, fw, fh);
                                return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.BlockedFootprint,
                                    oreBlocked
                                        ? "矿石阻挡建造：请先派矿车采集或按 Ctrl+左键/右键 强制攻击清除矿石。"
                                        : (obsBlocked
                                            ? "树木或巨石阻挡建造：请派重型坦克推倒或炮火轰碎清除后再建。"
                                            : "Target footprint is occupied, steep, or unbuildable."));
                            }
                        }

                        if (!_world.IsWithinBuildRadius(seat.SeatId, placePos))
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.OutOfBuildRadius,
                                "Target location is outside friendly Construction Yard build radius.");
                        }
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.CancelProduction:
                    if (!db.Entities.TryGetById(cmd.DefId, out var cancelDef))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"Unknown entity '{cmd.DefId}'.");
                    }
                    if (string.Equals(cancelDef.Category, "Structure", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(cancelDef.NanoCoreEntityId))
                    {
                        var slot = seat.GetStructureSlot(SimulationWorld.IsDefenseStructure(cancelDef));
                        if (slot == null || !string.Equals(slot.DefId, cancelDef.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"No active build for '{cancelDef.Id}'.");
                        }
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");
                    }
                    string cancelQueueId = !string.IsNullOrWhiteSpace(cancelDef.NanoCoreEntityId) ? cancelDef.NanoCoreEntityId : cancelDef.Id;
                    if (!_world.HasQueuedUnit(seat.SeatId, cancelQueueId))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, $"No queued unit for '{cancelDef.Id}'.");
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.Deploy:
                case SeatCommandKind.UseAbility:
                    if (cmd.EntityIds == null || cmd.EntityIds.Count == 0)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "No unit or structure selected.");
                    }
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_world.TryGetEntity(cmd.EntityIds[i], out var actor) || !actor.IsAlive || actor.OwnerSeatId != seat.SeatId)
                            continue;
                        if (actor.IsTransforming)
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.CooldownActive, "正在变形中，请稍候。");
                        }
                        if (!string.IsNullOrWhiteSpace(actor.Spec.DeployIntoEntityId) &&
                            db.Entities.TryGetById(actor.Spec.DeployIntoEntityId, out var targetDef))
                        {
                            bool targetIsStruct = string.Equals(targetDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                            if (targetIsStruct && !actor.IsStructure)
                            {
                                float cardinalYaw = SimulationWorld.NormalizeCardinalYawDeg(cmd.HasTargetPosition ? cmd.PlacementYawDeg : actor.YawDeg);
                                SimulationWorld.GetRotatedStructureGridSize(targetDef, cardinalYaw, map.Spec.Bounds?.CellSizeMeters ?? 1f, out int fw, out int fh);
                                bool onWater = string.Equals(targetDef.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
                                Float3 rawTarget = cmd.HasTargetPosition ? cmd.TargetPosition : actor.Position;
                                var snapped = _world.SnapStructurePlacementXZ(rawTarget.X, rawTarget.Z);
                                var cell = map.Terrain.WorldToCell(snapped.X, snapped.Y);
                                if (!map.Nav.CanPlaceFootprint(cell, fw, fh, onWater))
                                {
                                    bool oreBlocked = !onWater && map.Nav.HasOreInFootprint(cell, fw, fh);
                                    bool obsBlocked = !onWater && map.Nav.HasObstacleInFootprint(cell, fw, fh);
                                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.BlockedFootprint,
                                        oreBlocked
                                            ? "矿石阻挡展开：请先采集或清除下方矿石。"
                                            : (obsBlocked
                                                ? "树木或巨石阻挡展开：请先推倒或清除障碍。"
                                                : (onWater
                                                    ? "无法在此展开船坞：目标位置不是可建造深水区域。"
                                                    : "无法在此展开：地形被占用或不平整。")));
                                }
                            }
                            else if (!actor.IsStructure &&
                                string.Equals(actor.Spec.Locomotor?.Domain, "Air", StringComparison.OrdinalIgnoreCase))
                            {
                                // Only Air -> Land/Naval landing transforms (e.g. Giga-Fortress Head -> Ship) need destination terrain passability;
                                // packing a Structure back into its mobile vehicle (ConYard -> MCV) is ALWAYS legal on its own footprint!
                                string targetDomain = targetDef.Locomotor?.Domain ?? "Land";
                                if (!string.Equals(targetDomain, "Air", StringComparison.OrdinalIgnoreCase))
                                {
                                    var cell = map.Terrain.WorldToCell(actor.Position.X, actor.Position.Z);
                                    if (!map.Nav.IsPassable(cell.X, cell.Y, targetDomain))
                                    {
                                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.BlockedFootprint,
                                            string.Equals(targetDomain, "Naval", StringComparison.OrdinalIgnoreCase)
                                                ? "无法降落变形：下方不是可通航深水区域。"
                                                : "无法变形：下方地形不可通行。");
                                    }
                                }
                            }
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, targetIsStruct ? "Deploy OK" : "Pack OK");
                        }
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit,
                        "Selected entity has no active ability or deploy/pack form.");

                case SeatCommandKind.Move:
                case SeatCommandKind.AttackMove:
                case SeatCommandKind.AttackTarget:
                case SeatCommandKind.ForceAttack:
                case SeatCommandKind.Stop:
                    if (cmd.EntityIds == null || cmd.EntityIds.Count == 0)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "No entities selected.");
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.SetReflexStance:
                    if (cmd.EntityIds == null || cmd.EntityIds.Count == 0)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "No entities selected.");
                    }
                    if (string.IsNullOrWhiteSpace(cmd.StanceTag) ||
                        !Enum.TryParse<TacticalReflexStance>(cmd.StanceTag, ignoreCase: true, out _))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget, $"Unknown reflex stance '{cmd.StanceTag}'.");
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.SetPrimaryBuilding:
                    int primaryId = ResolveSingleTargetId(cmd);
                    if (!_world.TryGetEntity(primaryId, out var primaryCand) || !primaryCand.IsAlive || primaryCand.OwnerSeatId != seat.SeatId)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit, "Target building or MCV not found.");
                    }
                    if (!SimulationWorld.CanBePrimaryBuilding(primaryCand.Spec))
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidUnit,
                            $"'{primaryCand.Spec.DisplayName}' cannot be set as Primary Building.");
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.SellStructure:
                    int sellId = ResolveSingleTargetId(cmd);
                    if (!_world.TryGetEntity(sellId, out var sellTarget) || !sellTarget.IsAlive ||
                        sellTarget.OwnerSeatId != seat.SeatId || !sellTarget.IsStructure)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget,
                            "Target must be an owned living structure to sell.");
                    }
                    if (sellTarget.IsTransforming)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.CooldownActive,
                            "建筑正在收起变形中，无法变卖。");
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.ToggleStructurePower:
                    int pwrId = ResolveSingleTargetId(cmd);
                    if (!_world.TryGetEntity(pwrId, out var pwrTarget) || !pwrTarget.IsAlive ||
                        pwrTarget.OwnerSeatId != seat.SeatId || !pwrTarget.IsStructure)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget,
                            "Target must be an owned living structure to toggle power.");
                    }
                    if (pwrTarget.Spec.PowerDelta >= 0)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget,
                            $"'{pwrTarget.Spec.DisplayName}' does not consume power and cannot be powered down.");
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.ToggleStructureRepair:
                    int repId = ResolveSingleTargetId(cmd);
                    if (!_world.TryGetEntity(repId, out var repTarget) || !repTarget.IsAlive ||
                        repTarget.OwnerSeatId != seat.SeatId || !repTarget.IsStructure)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget,
                            "Target must be an owned living structure to repair.");
                    }
                    if (!repTarget.IsRepairing && repTarget.Hp >= repTarget.MaxHp - 0.1f)
                    {
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget,
                            $"'{repTarget.Spec.DisplayName}' is already at full health.");
                    }
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");

                case SeatCommandKind.RepairBridge:
                    {
                        SimBridgeSegment bridge = null;
                        if (cmd.TargetEntityId > 0)
                        {
                            _world.TryGetBridgeSegment(cmd.TargetEntityId, out bridge);
                        }
                        if (bridge == null)
                        {
                            bridge = _world.FindBridgeAt(cmd.TargetPosition, extraMargin: 4.0f);
                        }
                        if (bridge == null)
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget, "未找到目标桥梁段。");
                        }
                        if (!bridge.IsDestroyed && bridge.Hp >= bridge.MaxHp - 0.5f)
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget, "该桥段已完好无损。");
                        }
                        int needCost = bridge.IsDestroyed
                            ? bridge.RepairCost
                            : Math.Max(25, (int)Math.Round(bridge.RepairCost * (1f - bridge.Hp / Math.Max(1f, bridge.MaxHp))));
                        if (seat.Funds < needCost)
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InsufficientFunds,
                                $"资金不足：修复桥段需要 ${needCost}，当前仅有 ${seat.Funds}。");
                        }
                        return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, "OK");
                    }

                default:
                    return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.InvalidTarget, $"Unsupported command '{cmd.Kind}'.");
            }
        }

        public CommandAck Execute(SeatRuntime seat, SeatCommand cmd)
        {
            var ack = Validate(seat, cmd);
            if (ack.Code != CommandResultCode.Ok)
            {
                return ack;
            }

            var db = _world.Database;
            var map = _world.Map;

            switch (cmd.Kind)
            {
                case SeatCommandKind.Move:
                case SeatCommandKind.AttackMove:
                    Float3 dest = _world.ResolveDestination(cmd);
                    _moveGroupScratch.Clear();
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_world.TryGetEntity(cmd.EntityIds[i], out var ent) || !ent.IsAlive || ent.OwnerSeatId != seat.SeatId || ent.IsStructure)
                            continue;
                        ent.ForceAttackActive = false;
                        ent.ForceAttackGroundActive = false;
                        ent.ForceAttackClearingOre = false;
                        ent.PendingDeployActive = false;
                        _moveGroupScratch.Add(ent);
                    }
                    _world.SquadNav.IssueGroupMove(_moveGroupScratch, dest, cmd.Kind == SeatCommandKind.AttackMove);
                    break;

                case SeatCommandKind.AttackTarget:
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_world.TryGetEntity(cmd.EntityIds[i], out var ent) || !ent.IsAlive || ent.OwnerSeatId != seat.SeatId)
                            continue;
                        ent.TargetEntityId = cmd.TargetEntityId;
                        ent.ForceAttackActive = false;
                        ent.ForceAttackGroundActive = false;
                        ent.ForceAttackClearingOre = false;
                        ent.PendingDeployActive = false;
                        ent.AttackMoveActive = false;
                        ent.MoveGroupId = 0;
                        ent.IsMoveSettled = false;
                        ent.BlockedNearGoalTimerSec = 0f;
                    }
                    break;

                case SeatCommandKind.ForceAttack:
                    Float3 resolvedGroundPos = new Float3(
                        cmd.TargetPosition.X,
                        map.Terrain.SampleHeight(cmd.TargetPosition.X, cmd.TargetPosition.Z),
                        cmd.TargetPosition.Z);
                    bool groundHasOre = cmd.TargetEntityId <= 0 &&
                        _world.FindNearestActiveOrePatch(resolvedGroundPos, 3.8f) != null;
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_world.TryGetEntity(cmd.EntityIds[i], out var ent) || !ent.IsAlive || ent.OwnerSeatId != seat.SeatId)
                            continue;
                        SimEntity fTgt = null;
                        bool validTargetEntity = cmd.TargetEntityId > 0 &&
                            cmd.TargetEntityId != ent.EntityId &&
                            _world.TryGetEntity(cmd.TargetEntityId, out fTgt) &&
                            fTgt.IsAlive &&
                            (fTgt.OwnerSeatId == seat.SeatId || _world.IsEntityTargetableBySeat(seat.SeatId, fTgt));
                        Float3 aimTarget = validTargetEntity ? fTgt.Position : resolvedGroundPos;
                        WeaponSpec primaryWpn = (ent.Spec.WeaponIds != null && ent.Spec.WeaponIds.Count > 0 &&
                            db.Weapons.TryGetById(ent.Spec.WeaponIds[0], out var w)) ? w : null;
                        float distToAim = SimulationWorld.DistanceXZ(ent.Position, aimTarget);

                        if (!ent.IsStructure && primaryWpn != null && distToAim > primaryWpn.MaxRangeMeters * 0.80f)
                        {
                            float standOff = Math.Max(primaryWpn.MinRangeMeters + 1.0f, primaryWpn.MaxRangeMeters * 0.68f);
                            float dx = ent.Position.X - aimTarget.X;
                            float dz = ent.Position.Z - aimTarget.Z;
                            float len = Math.Max(0.01f, (float)Math.Sqrt(dx * dx + dz * dz));
                            Float3 approachPos = new Float3(
                                aimTarget.X + (dx / len) * standOff,
                                aimTarget.Y,
                                aimTarget.Z + (dz / len) * standOff);
                            _world.SetEntityMoveGoal(ent, approachPos, attackMove: false);
                        }
                        else
                        {
                            ent.Waypoints.Clear();
                            ent.WaypointIndex = 0;
                            ent.ActiveFlowFieldId = 0;
                            ent.AttackMoveActive = false;
                        }

                        ent.ForceAttackActive = true;
                        ent.PendingDeployActive = false;
                        ent.MoveGroupId = 0;
                        ent.IsMoveSettled = false;
                        ent.BlockedNearGoalTimerSec = 0f;
                        if (cmd.TargetEntityId > 0 && cmd.TargetEntityId != ent.EntityId)
                        {
                            ent.TargetEntityId = cmd.TargetEntityId;
                            ent.ForceAttackGroundActive = false;
                            ent.ForceAttackClearingOre = false;
                        }
                        else
                        {
                            ent.TargetEntityId = -1;
                            ent.ForceAttackGroundActive = true;
                            ent.ForceAttackClearingOre = groundHasOre;
                            ent.ForceAttackOriginPosition = resolvedGroundPos;
                            ent.ForceAttackGroundPosition = resolvedGroundPos;
                        }
                    }
                    break;

                case SeatCommandKind.Stop:
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_world.TryGetEntity(cmd.EntityIds[i], out var ent) || !ent.IsAlive || ent.OwnerSeatId != seat.SeatId)
                            continue;
                        ent.Waypoints.Clear();
                        ent.ActiveFlowFieldId = 0;
                        ent.PendingDeployActive = false;
                        ent.TargetEntityId = -1;
                        ent.ForceAttackActive = false;
                        ent.ForceAttackGroundActive = false;
                        ent.ForceAttackClearingOre = false;
                        ent.PendingDeployActive = false;
                        ent.AttackMoveActive = false;
                        ent.MoveGroupId = 0;
                        ent.IsMoveSettled = false;
                        ent.BlockedNearGoalTimerSec = 0f;
                    }
                    break;

                case SeatCommandKind.ProduceEntity:
                    if (db.Entities.TryGetById(cmd.DefId, out var prodDef))
                    {
                        seat.Funds -= prodDef.Cost;
                        if (string.Equals(prodDef.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrWhiteSpace(prodDef.NanoCoreEntityId) &&
                                db.Entities.TryGetById(prodDef.NanoCoreEntityId, out var coreDef))
                            {
                                // Authentic RA3 Empire Nano-Core construction: ConYard manufactures & rolls out mobile amphibious Nano-Core!
                                var conYard = _world.GetPrimaryConstructionYard(seat.SeatId);
                                if (conYard != null)
                                {
                                    float coreTime = coreDef.BuildTimeSec > 0.1f ? coreDef.BuildTimeSec : prodDef.BuildTimeSec;
                                    conYard.ProductionQueue.Enqueue(new ProductionQueueItem(coreDef.Id, coreTime, prodDef.Cost));
                                }
                            }
                            else
                            {
                                bool isDef = SimulationWorld.IsDefenseStructure(prodDef);
                                seat.SetStructureSlot(isDef, new StructureBuildSlot(prodDef.Id, prodDef.BuildTimeSec, prodDef.Cost));
                            }
                        }
                        else
                        {
                            SimEntity factory = _world.FindStrictProducerForSeat(seat.SeatId, prodDef);
                            if (factory != null)
                            {
                                factory.ProductionQueue.Enqueue(new ProductionQueueItem(prodDef.Id, prodDef.BuildTimeSec, prodDef.Cost));
                            }
                        }
                    }
                    break;

                case SeatCommandKind.PlaceStructure:
                    if (db.Entities.TryGetById(cmd.DefId, out var structDef))
                    {
                        float cellSize = map.Spec.Bounds?.CellSizeMeters ?? 1f;
                        float cardinalYaw = SimulationWorld.NormalizeCardinalYawDeg(cmd.PlacementYawDeg);
                        var snappedXZ = _world.SnapStructurePlacementXZ(cmd.TargetPosition.X, cmd.TargetPosition.Z);
                        Float3 pos = new Float3(snappedXZ.X, cmd.TargetPosition.Y, snappedXZ.Y);
                        if (!string.IsNullOrWhiteSpace(cmd.SemanticZoneId))
                        {
                            SimulationWorld.GetRotatedStructureGridSize(structDef, cardinalYaw, cellSize, out int fw, out int fh);
                            bool onWater = string.Equals(structDef.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
                            TacticalReflexExecutor.TrySolveSemanticPlacement(map.Terrain, map.Nav, map.Topology, cmd.SemanticZoneId, fw, fh, onWater, 8, out pos);
                        }
                        bool isDef = SimulationWorld.IsDefenseStructure(structDef);
                        var ready = seat.GetStructureSlot(isDef);
                        if (ready != null && ready.IsReady && string.Equals(ready.DefId, structDef.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            seat.SetStructureSlot(isDef, null);
                        }
                        else
                        {
                            seat.Funds -= structDef.Cost;
                        }
                        _world.SpawnEntity(structDef.Id, seat.SeatId, pos, yawDeg: cardinalYaw);
                    }
                    break;

                case SeatCommandKind.CancelProduction:
                    if (db.Entities.TryGetById(cmd.DefId, out var cancelDef))
                    {
                        if (string.Equals(cancelDef.Category, "Structure", StringComparison.OrdinalIgnoreCase) &&
                            string.IsNullOrWhiteSpace(cancelDef.NanoCoreEntityId))
                        {
                            bool isDef = SimulationWorld.IsDefenseStructure(cancelDef);
                            var slot = seat.GetStructureSlot(isDef);
                            if (slot != null && string.Equals(slot.DefId, cancelDef.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                seat.Funds += slot.PaidCost;
                                seat.SetStructureSlot(isDef, null);
                            }
                        }
                        else
                        {
                            string cancelId = !string.IsNullOrWhiteSpace(cancelDef.NanoCoreEntityId) ? cancelDef.NanoCoreEntityId : cancelDef.Id;
                            if (_world.CancelLastQueuedUnit(seat.SeatId, cancelId, out int refundedCost))
                            {
                                seat.Funds += refundedCost > 0 ? refundedCost : cancelDef.Cost;
                            }
                        }
                    }
                    break;

                case SeatCommandKind.Deploy:
                case SeatCommandKind.UseAbility:
                    for (int i = 0; i < cmd.EntityIds.Count; i++)
                    {
                        if (!_world.TryGetEntity(cmd.EntityIds[i], out var deployer) || !deployer.IsAlive || deployer.OwnerSeatId != seat.SeatId)
                            continue;
                        if (deployer.IsTransforming || string.IsNullOrWhiteSpace(deployer.Spec.DeployIntoEntityId)) continue;
                        if (!db.Entities.TryGetById(deployer.Spec.DeployIntoEntityId, out var deployTargetDef)) continue;

                        bool targetIsStruct = string.Equals(deployTargetDef.Category, "Structure", StringComparison.OrdinalIgnoreCase);
                        if (targetIsStruct && !deployer.IsStructure)
                        {
                            float cardinalYaw = SimulationWorld.NormalizeCardinalYawDeg(cmd.HasTargetPosition ? cmd.PlacementYawDeg : deployer.YawDeg);
                            Float3 rawTarget = cmd.HasTargetPosition ? cmd.TargetPosition : deployer.Position;
                            var snapped = _world.SnapStructurePlacementXZ(rawTarget.X, rawTarget.Z);
                            bool onWater = string.Equals(deployTargetDef.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
                            float surfY = GridPathfinder.SampleDomainElevation(map.Terrain, onWater ? "Naval" : "Land", snapped.X, snapped.Y);
                            Float3 deployPos = new Float3(snapped.X, surfY, snapped.Y);

                            float reach = Math.Max(3.4f, deployer.Spec.FootprintRadiusMeters + 1.85f);
                            if (cmd.HasTargetPosition && SimulationWorld.DistanceXZ(deployer.Position, deployPos) > reach)
                            {
                                // Authentic RA3 remote deploy: auto-drive to target spot and unpack cleanly at chosen 4-way yaw!
                                if (_world.SetEntityMoveGoal(deployer, deployPos, attackMove: false))
                                {
                                    deployer.PendingDeployActive = true;
                                    deployer.PendingDeployTargetPos = deployPos;
                                    deployer.PendingDeployYawDeg = cardinalYaw;
                                }
                            }
                            else
                            {
                                _world.BeginOrCompleteDeployAt(deployer, deployTargetDef, deployPos, cardinalYaw);
                            }
                            continue;
                        }

                        _world.BeginOrCompleteDeployAt(deployer, deployTargetDef, deployer.Position, deployer.YawDeg);
                    }
                    break;

                case SeatCommandKind.SetPrimaryBuilding:
                    int setPrimaryId = ResolveSingleTargetId(cmd);
                    if (_world.TryGetEntity(setPrimaryId, out var newPrimary) && newPrimary.IsAlive && newPrimary.OwnerSeatId == seat.SeatId)
                    {
                        var cat = SimulationWorld.ResolvePrimaryCategory(newPrimary.Spec);
                        if (cat != PrimaryBuildingCategory.None)
                        {
                            var oldPrimary = _world.GetPrimaryBuilding(seat.SeatId, cat);
                            seat.SetPrimaryEntityId(cat, newPrimary.EntityId);
                            seat.MarkExplicitPrimary(cat);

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
                            if (_world.TryGetEntity(cmd.EntityIds[i], out var ent) && ent.OwnerSeatId == seat.SeatId)
                            {
                                ent.ReflexStance = stance;
                            }
                        }
                    }
                    break;

                case SeatCommandKind.SellStructure:
                    int sellId = ResolveSingleTargetId(cmd);
                    if (_world.TryGetEntity(sellId, out var sellEnt) && sellEnt.IsAlive &&
                        sellEnt.OwnerSeatId == seat.SeatId && sellEnt.IsStructure && !sellEnt.IsTransforming)
                    {
                        float refundRatio = Math.Max(0f, Math.Min(1f, db.GlobalRules?.SellRefundRatio ?? 0.50f));
                        float hpRatio = Math.Max(0.1f, Math.Min(1f, sellEnt.Hp / Math.Max(1f, sellEnt.MaxHp)));
                        int refund = sellEnt.Spec.Cost > 0 ? Math.Max(1, (int)Math.Round(sellEnt.Spec.Cost * refundRatio * hpRatio)) : 0;
                        Float3 soldPos = sellEnt.Position;
                        string soldDefId = sellEnt.Spec.Id;
                        seat.Funds += refund;
                        _world.RemoveEntityImmediate(sellEnt);
                        _world.EmitEvent(new SimEvent(SimEventKind.StructureSold, _world.WorldTick, seat.SeatId, sellId, -1, soldDefId, soldPos));
                        _world.RefreshAllSeatFog();
                    }
                    break;

                case SeatCommandKind.ToggleStructurePower:
                    int pwrId = ResolveSingleTargetId(cmd);
                    if (_world.TryGetEntity(pwrId, out var pwrEnt) && pwrEnt.IsAlive && pwrEnt.OwnerSeatId == seat.SeatId && pwrEnt.IsStructure)
                    {
                        pwrEnt.IsPowerDisabled = !pwrEnt.IsPowerDisabled;
                        seat.RecalculatePower(_world.Entities);
                        _world.EmitEvent(new SimEvent(SimEventKind.StructurePowerToggled, _world.WorldTick, seat.SeatId, pwrEnt.EntityId, -1,
                            pwrEnt.IsPowerDisabled ? "OFF" : "ON", pwrEnt.Position));
                    }
                    break;

                case SeatCommandKind.ToggleStructureRepair:
                    int repId = ResolveSingleTargetId(cmd);
                    if (_world.TryGetEntity(repId, out var repEnt) && repEnt.IsAlive && repEnt.OwnerSeatId == seat.SeatId && repEnt.IsStructure)
                    {
                        repEnt.IsRepairing = !repEnt.IsRepairing;
                        _world.EmitEvent(new SimEvent(SimEventKind.StructureRepairToggled, _world.WorldTick, seat.SeatId, repEnt.EntityId, -1,
                            repEnt.IsRepairing ? "ON" : "OFF", repEnt.Position));
                    }
                    break;

                case SeatCommandKind.RepairBridge:
                    {
                        SimBridgeSegment bridge = null;
                        if (cmd.TargetEntityId > 0) _world.TryGetBridgeSegment(cmd.TargetEntityId, out bridge);
                        if (bridge == null) bridge = _world.FindBridgeAt(cmd.TargetPosition, extraMargin: 4.0f);
                        if (bridge != null && _world.TryRepairBridge(bridge.BridgeId, seat.SeatId, out string repMsg))
                        {
                            return _world.MakeAck(cmd.CommandId, seat.SeatId, CommandResultCode.Ok, repMsg);
                        }
                        break;
                    }
            }

            return ack;
        }

        private static int ResolveSingleTargetId(SeatCommand cmd)
        {
            if (cmd.TargetEntityId > 0) return cmd.TargetEntityId;
            return cmd.EntityIds != null && cmd.EntityIds.Count > 0 ? cmd.EntityIds[0] : -1;
        }

        private static bool IsFactionCompatible(string seatFactionId, string entityFactionId)
        {
            if (string.IsNullOrWhiteSpace(seatFactionId) || string.IsNullOrWhiteSpace(entityFactionId))
            {
                return true;
            }
            return string.Equals(seatFactionId, entityFactionId, StringComparison.OrdinalIgnoreCase);
        }
    }
}
