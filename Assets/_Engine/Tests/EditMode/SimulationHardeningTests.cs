using System.Collections.Generic;
using System.Linq;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Rendering;
using Cnc.Simulation;
using NUnit.Framework;

namespace Cnc.Tests.EditMode
{
    public sealed class SimulationHardeningTests
    {
        [Test]
        public void SpatialSeparation_PreventsOverlappingUnitsAtSameCoordinate()
        {
            var world = CreateSandboxWorld();
            world.RegisterSeat(1, "faction_allies", 1, true);

            var t1 = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(0f, 0f, 0f));
            var t2 = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(0f, 0f, 0f));
            var t3 = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(0f, 0f, 0f));

            for (int i = 0; i < 30; i++)
            {
                world.Step(0.05f);
            }

            float d12 = (t1.Position - t2.Position).Length;
            float d23 = (t2.Position - t3.Position).Length;
            Assert.Greater(d12, 2.0f, "Overlapping tanks must separate via SpatialHashGrid steering.");
            Assert.Greater(d23, 2.0f, "Overlapping tanks must separate via SpatialHashGrid steering.");
        }

        [Test]
        public void VehicleCrush_TankRunsOverHostileCrushableInfantry()
        {
            var world = CreateSandboxWorld();
            var s1 = world.RegisterSeat(1, "faction_allies", 1, true);
            world.RegisterSeat(2, "faction_soviet", 2, false);

            var tank = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-5f, 0f, 0f));
            var conscript = world.SpawnEntity("unit_soviet_conscript", 2, new Float3(-2f, 0f, 0f));
            // Keep tank gun on cooldown so kill happens strictly via vehicle crush!
            tank.WeaponCooldowns[0] = 99f;

            s1.SubmitCommand(new SeatCommand
            {
                CommandId = "crush_move",
                SeatId = 1,
                Kind = SeatCommandKind.Move,
                EntityIds = new List<int> { tank.EntityId },
                TargetPosition = new Float3(5f, 0f, 0f)
            });

            bool crushedEventSeen = false;
            for (int i = 0; i < 30; i++)
            {
                world.Step(0.05f);
                if (world.LastTickEvents.Any(e => e.Kind == SimEventKind.EntityCrushed))
                {
                    crushedEventSeen = true;
                    break;
                }
            }

            Assert.IsTrue(crushedEventSeen, "Tank (crushLevel=2) must crush hostile Conscript (crushableLevel=1).");
            Assert.IsFalse(conscript.IsAlive);
        }

        [Test]
        public void McvDeploy_DynamicOccupancy_AndOutOfBuildRadiusValidation()
        {
            var world = CreateSandboxWorld();
            var seat = world.RegisterSeat(1, "faction_allies", 1, true, startingFunds: 10000);

            var mcv = world.SpawnEntity("unit_allied_mcv", 1, new Float3(-76f, 0f, -72f));
            var deployAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "dep_1",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new List<int> { mcv.EntityId }
            });

            Assert.AreEqual(CommandResultCode.Ok, deployAck.Code, deployAck.Message);
            Assert.IsTrue(world.Entities.Any(e => e.Spec.Id == "struct_allied_conyard"));

            // Attempting to place a Refinery directly on top of the deployed ConYard must fail with BlockedFootprint!
            var overlapAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "overlap",
                SeatId = 1,
                Kind = SeatCommandKind.PlaceStructure,
                DefId = "struct_allied_refinery",
                TargetPosition = new Float3(-76f, 0f, -72f)
            });
            Assert.AreEqual(CommandResultCode.BlockedFootprint, overlapAck.Code);

            // Attempting to place across the map (+76, +72) > 65m away must fail with OutOfBuildRadius!
            var farAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "too_far",
                SeatId = 1,
                Kind = SeatCommandKind.PlaceStructure,
                DefId = "struct_allied_refinery",
                TargetPosition = new Float3(76f, 0f, 72f)
            });
            Assert.AreEqual(CommandResultCode.OutOfBuildRadius, farAck.Code);

            // Placing adjacent (-60, -72) within 65m radius succeeds!
            var legalAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "legal_ref",
                SeatId = 1,
                Kind = SeatCommandKind.PlaceStructure,
                DefId = "struct_allied_refinery",
                TargetPosition = new Float3(-60f, 0f, -72f)
            });
            Assert.AreEqual(CommandResultCode.Ok, legalAck.Code, legalAck.Message);
        }

        [Test]
        public void HarvesterLoop_GathersOreAndDepositsFundsAtRefinery()
        {
            var world = CreateSandboxWorld();
            var seat = world.RegisterSeat(1, "faction_allies", 1, true, startingFunds: 1000);

            world.SpawnEntity("struct_allied_conyard", 1, new Float3(-76f, 0f, -72f));
            world.SpawnEntity("struct_allied_refinery", 1, new Float3(-86f, 0f, -54f));
            world.SpawnEntity("unit_allied_harvester", 1, new Float3(-89f, 0f, -50f));

            int initialFunds = seat.CaptureObservation().Economy.Funds;
            // Run ~12 seconds (240 ticks) for 1 full gather + short return + unload cycle near ore_sw (-92, -48).
            for (int i = 0; i < 240; i++)
            {
                world.Step(0.05f);
            }

            int finalFunds = seat.CaptureObservation().Economy.Funds;
            Assert.Greater(finalFunds, initialFunds + 200, "Harvester must automatically gather ore and deposit funds into seat economy.");
        }

        [Test]
        public void HighGroundLineOfSight_BlocksLowGroundUnitFromSeeingPlateauTop()
        {
            var world = CreateSandboxWorld();
            var lowSeat = world.RegisterSeat(1, "faction_allies", 1, true);
            world.RegisterSeat(2, "faction_soviet", 2, false);

            // Enemy sits high on SW plateau (-76, -72, elev ~13m).
            var highEnemy = world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(-76f, 0f, -72f));
            // Low-ground scout sits at (-36, -72, elev ~7m) within 46m vision radius, 6m below plateau!
            world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-36f, 0f, -72f));
            world.Step(0.05f);

            var obs = lowSeat.CaptureObservation();
            Assert.IsFalse(obs.VisibleEntities.Any(e => e.EntityId == highEnemy.EntityId),
                "Low-ground observer (~7m) must NOT see enemy atop high plateau (~13m) across cliff rim.");
        }

        [Test]
        public void TacticalReflexExecutor_KiteAtMaxRange_BacksAwayFromCloseHostile()
        {
            var world = CreateSandboxWorld();
            var s1 = world.RegisterSeat(1, "faction_allies", 1, true);
            world.RegisterSeat(2, "faction_soviet", 2, false);

            var kiter = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(0f, 0f, 0f));
            world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(10f, 0f, 0f)); // 10m < 65% of 34m maxRange!

            s1.SubmitCommand(new SeatCommand
            {
                CommandId = "stance_kite",
                SeatId = 1,
                Kind = SeatCommandKind.SetReflexStance,
                EntityIds = new List<int> { kiter.EntityId },
                StanceTag = "KiteAtMaxRange"
            });

            for (int i = 0; i < 15; i++)
            {
                world.Step(0.05f);
            }

            Assert.Less(kiter.Position.X, -1.5f, "KiteAtMaxRange reflex must automatically back unit away from close threat.");
        }

        [Test]
        public void ProductionFactoryRouting_AndReflexValidation_EnforceContracts()
        {
            var world = CreateSandboxWorld();
            var seat = world.RegisterSeat(1, "faction_empire", 3, true, startingFunds: 10000);

            var conyard = world.SpawnEntity("struct_empire_conyard", 1, new Float3(-76f, 0f, -72f));
            var power = world.SpawnEntity("struct_empire_powerplant", 1, new Float3(-64f, 0f, -72f));
            var barracks = world.SpawnEntity("struct_empire_barracks", 1, new Float3(-54f, 0f, -72f));

            // Infantry production must route to Barracks (InfantryFactory), never ConYard or PowerPlant!
            var prodAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "prod_inf",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "unit_empire_imperial_warrior"
            });
            Assert.AreEqual(CommandResultCode.Ok, prodAck.Code);
            Assert.AreEqual(0, conyard.ProductionQueue.Count);
            Assert.AreEqual(0, power.ProductionQueue.Count);
            Assert.AreEqual(1, barracks.ProductionQueue.Count);

            // Tech-locked Tsunami Tank (requires WarFactory) must return TechLocked!
            var lockedAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "prod_tank_locked",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "unit_empire_tsunami_tank"
            });
            Assert.AreEqual(CommandResultCode.TechLocked, lockedAck.Code);

            // Invalid reflex stance name must be rejected with InvalidTarget!
            var warrior = world.SpawnEntity("unit_empire_imperial_warrior", 1, new Float3(-50f, 0f, -70f));
            var badStance = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "bad_stance",
                SeatId = 1,
                Kind = SeatCommandKind.SetReflexStance,
                EntityIds = new List<int> { warrior.EntityId },
                StanceTag = "NonExistentStance"
            });
            Assert.AreEqual(CommandResultCode.InvalidTarget, badStance.Code);

            var goodStance = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "good_stance",
                SeatId = 1,
                Kind = SeatCommandKind.SetReflexStance,
                EntityIds = new List<int> { warrior.EntityId },
                StanceTag = "Aggressive"
            });
            Assert.AreEqual(CommandResultCode.Ok, goodStance.Code);
            Assert.AreEqual(TacticalReflexStance.Aggressive, warrior.ReflexStance);
        }

        [Test]
        public void StructureTimedConstruction_ReadyToPlace_AndCancelRefund_FollowsRa2Rules()
        {
            var world = CreateSandboxWorld();
            var seat = world.RegisterSeat(1, "faction_allies", 1, true, startingFunds: 5000);

            // 0. Classic Allied/Soviet rule: Construction Yard cannot be built directly from Q, and no structures can be built before MCV deploys!
            var directCyAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "build_cy_forbidden",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_allied_conyard"
            });
            Assert.AreEqual(CommandResultCode.InvalidUnit, directCyAck.Code, "Construction Yard must be deployed from MCV, never built in Q.");

            var noHubPpAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "build_pp_no_mcv",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_allied_powerplant"
            });
            Assert.AreEqual(CommandResultCode.TechLocked, noHubPpAck.Code, "Cannot build structures before deploying MCV.");

            // Deploy starting MCV -> spawns struct_allied_conyard!
            var mcv = world.SpawnEntity("unit_allied_mcv", 1, new Float3(-76f, 0f, -72f));
            var deployAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "deploy_mcv",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new List<int> { mcv.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, deployAck.Code, deployAck.Message);

            Assert.IsTrue(world.Database.Entities.TryGetById("struct_allied_powerplant", out var powerSpec));
            int cost = powerSpec.Cost;

            // 1. Start timed construction of Power Plant in Buildings (Q) slot.
            var startAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "build_pp",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_allied_powerplant"
            });
            Assert.AreEqual(CommandResultCode.Ok, startAck.Code, startAck.Message);
            Assert.AreEqual(5000 - cost, seat.CaptureObservation().Economy.Funds, "Funds must be deducted when build starts.");

            var slot = world.GetStructureBuildSlot(1, isDefense: false);
            Assert.IsTrue(slot.HasActive);
            Assert.IsFalse(slot.IsReady);
            Assert.IsNull(world.GetReadyStructureDefId(1, isDefense: false));

            // 2. Second structure in the same Q slot must be rejected with CooldownActive while first is busy.
            var dupAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "build_ref_busy",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_allied_refinery"
            });
            Assert.AreEqual(CommandResultCode.CooldownActive, dupAck.Code);

            // 3. Tick until build finishes -> enters Ready state without auto-spawning.
            int steps = (int)System.Math.Ceiling((powerSpec.BuildTimeSec + 0.5f) / 0.05f);
            for (int i = 0; i < steps; i++) world.Step(0.05f);

            slot = world.GetStructureBuildSlot(1, isDefense: false);
            Assert.IsTrue(slot.HasActive && slot.IsReady, "Power Plant must transition to Ready when countdown finishes.");
            Assert.AreEqual("struct_allied_powerplant", world.GetReadyStructureDefId(1, isDefense: false));
            Assert.AreEqual(0, world.Entities.Count(e => e.Spec.Id == "struct_allied_powerplant"), "Ready structure must wait for player placement.");

            // 4. Placing the Ready Power Plant consumes the Ready slot WITHOUT charging funds a second time.
            int fundsBeforePlace = seat.CaptureObservation().Economy.Funds;
            var placeAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "place_pp",
                SeatId = 1,
                Kind = SeatCommandKind.PlaceStructure,
                DefId = "struct_allied_powerplant",
                TargetPosition = new Float3(-62f, 0f, -72f)
            });
            Assert.AreEqual(CommandResultCode.Ok, placeAck.Code, placeAck.Message);
            Assert.AreEqual(fundsBeforePlace, seat.CaptureObservation().Economy.Funds, "Placing a Ready structure must not double-charge funds.");
            Assert.IsFalse(world.GetStructureBuildSlot(1, isDefense: false).HasActive);
            Assert.AreEqual(1, world.Entities.Count(e => e.Spec.Id == "struct_allied_powerplant"));

            // 5. CancelProduction refunds 100% of PaidCost.
            var startAgain = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "build_pp_2",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_allied_powerplant"
            });
            Assert.AreEqual(CommandResultCode.Ok, startAgain.Code);
            Assert.AreEqual(fundsBeforePlace - cost, seat.CaptureObservation().Economy.Funds);

            var cancelAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "cancel_pp_2",
                SeatId = 1,
                Kind = SeatCommandKind.CancelProduction,
                DefId = "struct_allied_powerplant"
            });
            Assert.AreEqual(CommandResultCode.Ok, cancelAck.Code);
            Assert.AreEqual(fundsBeforePlace, seat.CaptureObservation().Economy.Funds, "Cancelling a structure build must refund 100% cost.");
            Assert.IsFalse(world.GetStructureBuildSlot(1, isDefense: false).HasActive);
        }

        [Test]
        public void PrimaryBuilding_CreationOrderFallback_SetPrimaryAndSingleQueueTransfer()
        {
            var world = CreateSandboxWorld();
            var seat = world.RegisterSeat(1, "faction_empire", 3, true, startingFunds: 15000);

            // 1. Main Base ordering by creation time: MCV #1 -> deploys into ConYard #1 (keeps order #1), MCV #2 spawns later (order #2).
            var mcv1 = world.SpawnEntity("unit_empire_mcv", 1, new Float3(-76f, 0f, -72f));
            var mcv2 = world.SpawnEntity("unit_empire_mcv", 1, new Float3(-58f, 0f, -72f));
            Assert.IsNull(world.GetPrimaryConstructionYard(1), "Before MCV deploys, no Construction Yard exists (Q selects MCV).");
            Assert.AreEqual(mcv1.EntityId, world.GetPrimaryMcv(1).EntityId, "Earliest MCV must be Primary MCV.");
            Assert.AreEqual(mcv1.EntityId, world.GetPrimaryMainBase(1).EntityId, "Earliest MCV must be Primary Main Base.");

            var deploy1 = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "dep_mcv1",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new List<int> { mcv1.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, deploy1.Code);
            Assert.IsTrue(mcv1.IsTransforming, "Empire MCV must play timed 2.37s RA3 JUMCV_TRANS unfold animation.");
            for (int t = 0; t < 55; t++) world.Step(0.05f);
            var cy1 = world.Entities.First(e => e.Spec.Id == "struct_empire_conyard");
            Assert.AreEqual(cy1.EntityId, world.GetPrimaryConstructionYard(1).EntityId);
            Assert.AreEqual(cy1.EntityId, world.GetPrimaryMainBase(1).EntityId, "Deployed ConYard #1 must preserve #1 Primary Main Base rank over later MCV #2.");

            // Destroying ConYard #1 must leave GetPrimaryConstructionYard == null and fall back Primary MCV / Main Base to #2 (mcv2)!
            cy1.Hp = 0f;
            world.Step(0.05f);
            Assert.IsNull(world.GetPrimaryConstructionYard(1));
            Assert.AreEqual(mcv2.EntityId, world.GetPrimaryMcv(1).EntityId);
            Assert.AreEqual(mcv2.EntityId, world.GetPrimaryMainBase(1).EntityId, "When #1 Main Base is destroyed, #2 must become Primary Main Base.");

            // 2. Single-queue Primary Production Building: 2 Barracks -> #1 default Primary -> SetPrimaryBuilding(#2) transfers queue!
            world.SpawnEntity("struct_empire_powerplant", 1, new Float3(-44f, 0f, -72f));
            var b1 = world.SpawnEntity("struct_empire_barracks", 1, new Float3(-34f, 0f, -72f));
            var b2 = world.SpawnEntity("struct_empire_barracks", 1, new Float3(-24f, 0f, -72f));
            Assert.AreEqual(b1.EntityId, world.GetPrimaryBuilding(1, PrimaryBuildingCategory.InfantryFactory).EntityId);

            // Queue 2 warriors -> both go to Primary Barracks #1 (single queue!)
            seat.SubmitCommand(new SeatCommand { CommandId = "inf1", SeatId = 1, Kind = SeatCommandKind.ProduceEntity, DefId = "unit_empire_imperial_warrior" });
            seat.SubmitCommand(new SeatCommand { CommandId = "inf2", SeatId = 1, Kind = SeatCommandKind.ProduceEntity, DefId = "unit_empire_imperial_warrior" });
            Assert.AreEqual(2, b1.ProductionQueue.Count);
            Assert.AreEqual(0, b2.ProductionQueue.Count);

            // Set Barracks #2 as Primary (double-click / Ctrl+Space) -> single queue seamlessly moves to b2!
            var setPrimAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "set_prim_b2",
                SeatId = 1,
                Kind = SeatCommandKind.SetPrimaryBuilding,
                TargetEntityId = b2.EntityId
            });
            Assert.AreEqual(CommandResultCode.Ok, setPrimAck.Code);
            Assert.AreEqual(b2.EntityId, world.GetPrimaryBuilding(1, PrimaryBuildingCategory.InfantryFactory).EntityId);
            Assert.AreEqual(0, b1.ProductionQueue.Count);
            Assert.AreEqual(2, b2.ProductionQueue.Count);

            // Destroying Primary Barracks #2 automatically falls back to surviving Barracks #1 and preserves the queue!
            b2.Hp = 0f;
            world.Step(0.05f);
            Assert.AreEqual(b1.EntityId, world.GetPrimaryBuilding(1, PrimaryBuildingCategory.InfantryFactory).EntityId);
            Assert.AreEqual(2, b1.ProductionQueue.Count);
        }

        [Test]
        // 验证矿区自然生长、仅阻挡建筑放置、不阻拦作战单位自由通行及强攻清矿后允许建房
        public void OreField_GrowsOverTime_BlocksStructurePlacement_AllowsUnitTraversal_AndClearsUnderWeaponFire()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "ra2_island_fortress");
            var world = new SimulationWorld(db, map);
            var seat = world.RegisterSeat(1, "faction_empire", 3, true, startingFunds: 15000);

            var centerVein = world.ResourceNodes.First(n => n.NodeId == "ore_center");
            var nwVein = world.ResourceNodes.First(n => n.NodeId == "ore_nw");
            Assert.Greater(centerVein.MaxSpreadRadiusMeters, 20f, "Grand battlefield ore fields must spread across ~43m diameter.");

            // Pick an active ore patch near the outer edge of ore_nw (-162, 224)
            static float DistXZ(Float3 a, Float3 b)
            {
                float dx = a.X - b.X;
                float dz = a.Z - b.Z;
                return (float)System.Math.Sqrt(dx * dx + dz * dz);
            }

            var conyardOrigin = new Float3(-212f, 0f, 174f);
            var edgePatch = world.OrePatches
                .Where(p => p.IsActive && DistXZ(p.Position, nwVein.Position) > 10f && DistXZ(p.Position, nwVein.Position) < 18f)
                .OrderBy(p => DistXZ(p.Position, conyardOrigin))
                .FirstOrDefault();
            Assert.IsNotNull(edgePatch, "ore_nw must spawn outer ore patches >10m from drill.");

            // Deploy ConYard on isl_nw (-212, 174) so we have build radius over ore_nw
            var mcv = world.SpawnEntity("unit_empire_mcv", 1, conyardOrigin);
            var deployAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "dep_nw",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new List<int> { mcv.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, deployAck.Code, deployAck.Message);
            for (int t = 0; t < 55; t++) world.Step(0.05f);
            world.SpawnEntity("struct_empire_powerplant", 1, new Float3(-212f, 0f, 152f));

            // 1. Building over active ore must be blocked with BlockedFootprint!
            var blockedAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "build_on_ore",
                SeatId = 1,
                Kind = SeatCommandKind.PlaceStructure,
                DefId = "struct_empire_defender_vx",
                TargetPosition = edgePatch.Position
            });
            Assert.AreEqual(CommandResultCode.BlockedFootprint, blockedAck.Code, "Live ore crystals must block structure placement.");

            // 2. Active ore regrows & spreads over time!
            float beforeValue = nwVein.RemainingValue;
            int beforeActive = nwVein.ActivePatchCount;
            for (int i = 0; i < 80; i++) world.Step(0.05f); // 4.0s > 3.5s oreGrowthIntervalSec
            Assert.Greater(nwVein.RemainingValue, beforeValue, "Ore drill must regrow mineral wealth over time.");
            Assert.GreaterOrEqual(nwVein.ActivePatchCount, beforeActive);

            // 3. 验证作战单位可无阻挡直接驶过活跃矿石晶簇（矿石仅阻挡建筑摆放而非通行障碍）
            var tank = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(edgePatch.Position.X - 4f, 0f, edgePatch.Position.Z));
            tank.Waypoints.Add(edgePatch.Position);
            tank.WaypointIndex = 0;
            for (int i = 0; i < 40; i++) world.Step(0.05f);
            // 断言坦克顺利抵达矿石晶簇中心（落在终点到达半径 arriveR=0.924m 内且已停稳）而不被矿石弹开
            Assert.IsTrue(tank.IsMoveSettled, "Tank must settle cleanly at the ore patch center.");
            Assert.Less(DistXZ(tank.Position, edgePatch.Position), 1.0f,
                "Active ore crystals must not block unit movement (only block structure placement).");

            // 4. Out-of-range ForceAttack (Ctrl+Left/RightClick) moves tank into range, halts, blasts & clears all ore crystals!
            var snap = world.SnapStructurePlacementXZ(edgePatch.Position.X, edgePatch.Position.Z);
            var clearPos = new Float3(snap.X, 0f, snap.Y);
            tank.Waypoints.Clear();
            tank.WaypointIndex = 0;
            tank.Position = new Float3(conyardOrigin.X + 12f, map.Terrain.SampleHeight(conyardOrigin.X + 12f, conyardOrigin.Z), conyardOrigin.Z);
            var forceAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "blast_ore",
                SeatId = 1,
                Kind = SeatCommandKind.ForceAttack,
                EntityIds = new List<int> { tank.EntityId },
                TargetPosition = clearPos
            });
            Assert.AreEqual(CommandResultCode.Ok, forceAck.Code);
            Assert.IsTrue(tank.ForceAttackClearingOre);

            for (int i = 0; i < 260; i++) world.Step(0.05f); // Move into range + blast pocket clear
            Assert.IsNull(world.FindNearestActiveOrePatch(clearPos, 2.5f),
                "ForceAttack cannon fire must destroy and clear ore patches in the target pocket.");

            // Ensure tank also auto-stopped ForceAttack once the 3.8m pocket was completely cleared
            Assert.IsFalse(tank.ForceAttackGroundActive, "Tank must stop shooting once ore pocket is cleared.");

            var placeClearedAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "place_after_clear",
                SeatId = 1,
                Kind = SeatCommandKind.PlaceStructure,
                DefId = "struct_empire_defender_vx",
                TargetPosition = clearPos
            });
            Assert.AreEqual(CommandResultCode.Ok, placeClearedAck.Code, placeClearedAck.Message);
        }

        [Test]
        public void EnvObstacles_InfantryPassesTrees_LightVehicleDeflects_HeavyTankCrushesAndLeavesStump()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "ra2_island_fortress");
            var world = new SimulationWorld(db, map);
            world.RegisterSeat(1, "faction_empire", 3, true, 5000);

            SimEnvObstacle tree = null;
            for (int i = 0; i < world.EnvObstacles.Count; i++)
            {
                if (world.EnvObstacles[i].Tier == EnvPropLayerTier.SoftBlocker && world.EnvObstacles[i].IsAlive)
                {
                    tree = world.EnvObstacles[i];
                    break;
                }
            }
            Assert.IsNotNull(tree, "Expected SoftBlocker trees to be spawned on ra2_island_fortress.");
            Assert.IsFalse(string.IsNullOrEmpty(tree.StumpModelId), "SoftBlocker trees must carry a permanent stump model ID.");
            var treeCell = map.Terrain.WorldToCell(tree.Position.X, tree.Position.Z);
            Assert.IsTrue(map.Nav.IsBlockedBySoftObstacle(treeCell.X, treeCell.Y), "Alive tree must block structure footprint.");

            // 1. 步兵可穿过树林且不摧毁大树
            var infantry = world.SpawnEntity("unit_empire_imperial_warrior", 1, new Float3(tree.Position.X - 3.5f, 0f, tree.Position.Z));
            infantry.Waypoints.Add(new Float3(tree.Position.X + 3.5f, 0f, tree.Position.Z));
            infantry.WaypointIndex = 0;
            for (int i = 0; i < 45; i++) world.Step(0.05f);
            Assert.IsTrue(tree.IsAlive, "Infantry walking through forest must not destroy trees.");
            Assert.Greater(infantry.Position.X, tree.Position.X + 0.5f, "Infantry must pass cleanly through SoftBlocker trees.");

            // 2. 轻型载具（CrushLevel=1）被树干阻挡绕偏，无法碾倒大树
            var lightVeh = world.SpawnEntity("unit_empire_striker_vx", 1, new Float3(tree.Position.X - 3.5f, 0f, tree.Position.Z));
            lightVeh.Waypoints.Add(tree.Position);
            lightVeh.WaypointIndex = 0;
            for (int i = 0; i < 30; i++) world.Step(0.05f);
            Assert.IsTrue(tree.IsAlive, "Light vehicle (CrushLevel=1) must not crush SoftBlocker tree (CrushableLevel=2).");
            float lightDist = (float)System.Math.Sqrt(
                (lightVeh.Position.X - tree.Position.X) * (lightVeh.Position.X - tree.Position.X) +
                (lightVeh.Position.Z - tree.Position.Z) * (lightVeh.Position.Z - tree.Position.Z));
            Assert.GreaterOrEqual(lightDist, tree.FootprintRadiusMeters * 0.65f,
                "Light vehicle must stay deflected outside tree trunk collision envelope.");

            // 3. 重型坦克/基地车（CrushLevel>=2）直接撞倒开路并永久移除阻挡
            var heavyTank = world.SpawnEntity("unit_empire_tsunami_tank", 1, new Float3(tree.Position.X - 4.0f, 0f, tree.Position.Z));
            heavyTank.Waypoints.Add(new Float3(tree.Position.X + 4.0f, 0f, tree.Position.Z));
            heavyTank.WaypointIndex = 0;
            bool sawDestroyEvent = false;
            for (int i = 0; i < 40; i++)
            {
                world.Step(0.05f);
                for (int e = 0; e < world.LastTickEvents.Count; e++)
                {
                    if (world.LastTickEvents[e].Kind == SimEventKind.EnvObstacleDestroyed &&
                        world.LastTickEvents[e].TargetEntityId == tree.ObstacleId)
                    {
                        sawDestroyEvent = true;
                    }
                }
            }
            Assert.IsFalse(tree.IsAlive, "Heavy tank (CrushLevel=2) must permanently crush SoftBlocker tree.");
            Assert.IsTrue(sawDestroyEvent, "Crushing tree must emit EnvObstacleDestroyed event for permanent stump & topple.");
            Assert.IsFalse(map.Nav.IsBlockedBySoftObstacle(treeCell.X, treeCell.Y), "Crushed tree must release soft-obstacle footprint block.");
        }

        [Test]
        public void DestructibleBridge_BlowsUpDropsLandUnitsBlocksNav_AndRepairBridgeRestoresPassage()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "ra2_island_fortress");
            var world = new SimulationWorld(db, map);
            var seat = world.RegisterSeat(1, "faction_allies", 1, true, 5000);

            Assert.Greater(world.BridgeSegments.Count, 0, "Archipelago map must initialize deterministic destructible bridge segments.");
            SimBridgeSegment bridge = null;
            for (int i = 0; i < world.BridgeSegments.Count; i++)
            {
                var c = map.Terrain.WorldToCell(world.BridgeSegments[i].Center.X, world.BridgeSegments[i].Center.Z);
                if (map.Nav.IsPassable(c.X, c.Y, "Land"))
                {
                    bridge = world.BridgeSegments[i];
                    break;
                }
            }
            Assert.IsNotNull(bridge, "Expected at least one passable bridge segment.");
            var bridgeCell = map.Terrain.WorldToCell(bridge.Center.X, bridge.Center.Z);
            Assert.IsTrue(map.Nav.IsPassable(bridgeCell.X, bridgeCell.Y, "Land"));

            // 在桥面上放置一辆纯陆地坦克，炸断桥梁时应随桥坠海销毁
            var landTank = world.SpawnEntity("unit_allied_guardian_tank", 1, bridge.Center);
            Assert.IsTrue(landTank.IsAlive);

            int hitCount = world.DamageBridgesAt(bridge.Center, 4.0f, bridge.MaxHp + 200f, -1, 2);
            Assert.Greater(hitCount, 0);
            Assert.IsTrue(bridge.IsDestroyed, "Bridge segment must transition to destroyed when HP reaches 0.");
            Assert.IsFalse(map.Nav.IsPassable(bridgeCell.X, bridgeCell.Y, "Land"), "Destroyed bridge must block Land pathfinding.");
            Assert.IsFalse(landTank.IsAlive, "Land unit standing on destroyed bridge span must plunge and die.");

            // 通过标准 RepairBridge 指挥指令修复断裂桥段并恢复通行
            int fundsBefore = seat.CaptureObservation().Economy.Funds;
            var repairAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "repair_bridge_1",
                SeatId = 1,
                Kind = SeatCommandKind.RepairBridge,
                TargetEntityId = bridge.BridgeId,
                TargetPosition = bridge.Center
            });
            Assert.AreEqual(CommandResultCode.Ok, repairAck.Code, repairAck.Message);
            Assert.IsFalse(bridge.IsDestroyed, "Repaired bridge must be intact again.");
            Assert.AreEqual(bridge.MaxHp, bridge.Hp, 0.01f);
            Assert.IsTrue(map.Nav.IsPassable(bridgeCell.X, bridgeCell.Y, "Land"), "Repaired bridge must reopen Land pathfinding.");
            Assert.Less(seat.CaptureObservation().Economy.Funds, fundsBefore, "Repairing blown bridge must deduct repair cost.");
        }

        [Test]
        public void EmpireFullRoster_NavalDockWaterSpawn_AirCruise_AndGigaFortressTransform()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "ra2_island_fortress");
            var world = new SimulationWorld(db, map);
            var seat = world.RegisterSeat(1, "faction_empire", 3, true, 50000);

            // 1. Place ConYard + Power + Barracks + WarFactory + TechCenter on center island (0,0; halfSize 82m) near coast
            var conYard = world.SpawnEntity("struct_empire_conyard", 1, new Float3(36f, 0f, 36f));
            world.SpawnEntity("struct_empire_powerplant", 1, new Float3(20f, 0f, 36f));
            world.SpawnEntity("struct_empire_barracks", 1, new Float3(36f, 0f, 18f));
            world.SpawnEntity("struct_empire_warfactory", 1, new Float3(16f, 0f, 16f));
            world.SpawnEntity("struct_empire_tech_center", 1, new Float3(0f, 0f, 16f));
            Assert.IsNotNull(conYard);

            // 2. Find a legal deep-water cell within ConYard build radius and place Imperial Docks on water
            Float3 dockPos = default;
            bool foundWaterSpot = false;
            float cellSize = map.Spec.Bounds?.CellSizeMeters ?? 1f;
            Assert.IsTrue(db.Entities.TryGetById("struct_empire_navalyard", out var dockSpec), "Missing struct_empire_navalyard spec.");
            SimulationWorld.GetStructureGridSize(dockSpec, cellSize, out int fw, out int fh);
            for (float r = 20f; r <= 95f && !foundWaterSpot; r += 4f)
            {
                for (int a = 0; a < 36 && !foundWaterSpot; a++)
                {
                    double rad = a * (System.Math.PI * 2.0 / 36.0);
                    var snapped = world.SnapStructurePlacementXZ(
                        conYard.Position.X + (float)System.Math.Cos(rad) * r,
                        conYard.Position.Z + (float)System.Math.Sin(rad) * r);
                    var cell = map.Terrain.WorldToCell(snapped.X, snapped.Y);
                    if (map.Nav.CanPlaceFootprint(cell, fw, fh, onWater: true))
                    {
                        dockPos = new Float3(snapped.X, 0f, snapped.Y);
                        foundWaterSpot = true;
                    }
                }
            }
            Assert.IsTrue(foundWaterSpot, "Expected legal BuildableWater spot for Imperial Docks within ConYard radius.");

            var placeDockAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "place_empire_dock",
                SeatId = 1,
                Kind = SeatCommandKind.PlaceStructure,
                DefId = "struct_empire_navalyard",
                TargetPosition = dockPos
            });
            Assert.AreEqual(CommandResultCode.Ok, placeDockAck.Code, placeDockAck.Message);

            // 3. Produce Shogun Battleship from Imperial Docks and verify it spawns in passable Naval water
            var prodShipAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "prod_shogun",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "unit_empire_shogun_battleship"
            });
            Assert.AreEqual(CommandResultCode.Ok, prodShipAck.Code, prodShipAck.Message);

            // 4. Reject direct production of TransformOnly Giga-Fortress Head
            var badHeadAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "prod_giga_head_blocked",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "unit_empire_giga_fortress_head"
            });
            Assert.AreEqual(CommandResultCode.InvalidUnit, badHeadAck.Code, "TransformOnly form must not be directly buildable.");

            // 5. Produce Air infantry (Burst Drone) from Barracks and verify cruise altitude
            var prodDroneAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "prod_drone",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "unit_empire_burst_drone"
            });
            Assert.AreEqual(CommandResultCode.Ok, prodDroneAck.Code, prodDroneAck.Message);

            for (int t = 0; t < 420; t++) world.Step(0.05f);

            SimEntity shogun = null;
            SimEntity drone = null;
            for (int i = 0; i < world.Entities.Count; i++)
            {
                var e = world.Entities[i];
                if (e.Spec.Id == "unit_empire_shogun_battleship") shogun = e;
                else if (e.Spec.Id == "unit_empire_burst_drone") drone = e;
            }
            Assert.IsNotNull(shogun, "Shogun Battleship must finish training from Imperial Docks.");
            var shogunCell = map.Terrain.WorldToCell(shogun.Position.X, shogun.Position.Z);
            Assert.IsTrue(map.Nav.IsPassable(shogunCell.X, shogunCell.Y, "Naval"), "Produced naval ship must spawn in passable Naval water.");

            Assert.IsNotNull(drone, "Burst Drone must finish training from Barracks.");
            float groundUnderDrone = GridPathfinder.SampleDomainElevation(map.Terrain, "Amphibious", drone.Position.X, drone.Position.Z);
            Assert.Greater(drone.Position.Y, groundUnderDrone + SimulationWorld.DefaultAirCruiseHeightMeters * 0.7f,
                "Air unit must spawn and hover at air cruise altitude above terrain/water.");

            // 6. Giga-Fortress (Naval) <-> Giga-Fortress Head (Air) transform via Deploy without hijacking MainBase
            var giga = world.SpawnEntity("unit_empire_giga_fortress", 1, shogun.Position);
            Assert.IsFalse(SimulationWorld.IsMcv(giga.Spec), "Transformable Giga-Fortress must not be classified as MCV.");
            Assert.AreEqual(conYard.EntityId, world.GetPrimaryMainBase(1).EntityId);

            var toHeadAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "giga_to_head",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { giga.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, toHeadAck.Code, toHeadAck.Message);
            Assert.IsTrue(giga.IsTransforming, "Giga-Fortress Sea -> Head must run timed 3.53s RA3 JUFORTRESSSHIP_TRANS transform.");
            for (int t = 0; t < 75; t++) world.Step(0.05f);

            SimEntity gigaHead = null;
            for (int i = 0; i < world.Entities.Count; i++)
            {
                if (world.Entities[i].Spec.Id == "unit_empire_giga_fortress_head")
                {
                    gigaHead = world.Entities[i];
                    break;
                }
            }
            Assert.IsNotNull(gigaHead, "Deploying Giga-Fortress must transform it into floating Giga-Fortress Head.");
            Assert.Greater(gigaHead.Position.Y, groundUnderDrone + 4f, "Transformed Giga-Fortress Head must rise to air cruise altitude.");

            var toShipAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "giga_to_ship",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { gigaHead.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, toShipAck.Code, toShipAck.Message);
            Assert.IsTrue(gigaHead.IsTransforming, "Giga-Fortress Head -> Sea must play reverse timed transform.");
            for (int t = 0; t < 75; t++) world.Step(0.05f);

            // 7. Authentic RA3 Empire Nano-Core construction: Q/W cards roll out amphibious Nano-Cores from ConYard that unpack anywhere!
            var coreBuildAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "empire_nanocore_pp",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_empire_powerplant"
            });
            Assert.AreEqual(CommandResultCode.Ok, coreBuildAck.Code, coreBuildAck.Message);
            Assert.AreEqual(1, conYard.ProductionQueue.Count, "Empire building cards must enqueue Nano-Cores in Construction Yard.");
            Assert.AreEqual("unit_empire_core_powerplant", conYard.ProductionQueue.Peek().DefId);
            for (int t = 0; t < 110; t++) world.Step(0.05f);

            SimEntity powerCore = world.Entities.FirstOrDefault(e => e.Spec.Id == "unit_empire_core_powerplant");
            Assert.IsNotNull(powerCore, "Construction Yard must roll out an amphibious Power Plant Nano-Core.");
            // Move Nano-Core to clear flat land outside normal build radius (e.g. NW island) and unpack directly via Deploy!
            powerCore.Position = new Float3(-212f, map.Terrain.SampleHeight(-212f, 174f), 174f);
            int ppBefore = world.Entities.Count(e => e.Spec.Id == "struct_empire_powerplant");
            var unpackCoreAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "unpack_power_core",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { powerCore.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, unpackCoreAck.Code, unpackCoreAck.Message);
            Assert.AreEqual(ppBefore + 1, world.Entities.Count(e => e.Spec.Id == "struct_empire_powerplant"),
                "Deploying an Empire Nano-Core must unpack it into the target structure anywhere on legal ground.");

            // 8. Regression: packing Construction Yard back into MCV must refund any queued Nano-Cores, reject mid-transform Sell, and always succeed!
            int fundsBeforeQueue = seat.CaptureObservation().Economy.Funds;
            var queuedCoreAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "empire_nanocore_refund_on_pack",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_empire_powerplant"
            });
            Assert.AreEqual(CommandResultCode.Ok, queuedCoreAck.Code);
            Assert.Less(seat.CaptureObservation().Economy.Funds, fundsBeforeQueue);

            var packConYardAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "pack_conyard_to_mcv",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { conYard.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, packConYardAck.Code, packConYardAck.Message);
            Assert.IsTrue(conYard.IsTransforming, "Packing Empire ConYard -> MCV must play reverse 2.0s transform.");

            var sellMidPackAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "sell_mid_pack_blocked",
                SeatId = 1,
                Kind = SeatCommandKind.SellStructure,
                TargetEntityId = conYard.EntityId
            });
            Assert.AreEqual(CommandResultCode.CooldownActive, sellMidPackAck.Code, "Cannot sell a structure while it is mid-transformation.");

            for (int t = 0; t < 55; t++) world.Step(0.05f);
            var packedMcv = world.Entities.FirstOrDefault(e => e.Spec.Id == "unit_empire_mcv");
            Assert.IsNotNull(packedMcv, "ConYard must finish packing into Empire MCV.");
            Assert.AreEqual(0, packedMcv.ProductionQueue.Count, "Orphaned Nano-Core queue must never transfer onto a mobile MCV.");
            Assert.AreEqual(fundsBeforeQueue, seat.CaptureObservation().Economy.Funds, "Packing last ConYard must refund queued Nano-Cores 100%.");
        }

        [Test]
        public void ArchipelagoSlipways_UnreachableSettle_FactoryExit_And_EmpireDualModeTransforms()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "ra2_island_fortress");
            var world = new SimulationWorld(db, map);
            var seat = world.RegisterSeat(1, "faction_empire", 3, true, 50000);

            // 1. Archipelago amphibious slipway: an Amphibious Nano-Core on NW island must find a valid path into open ocean!
            var core = world.SpawnEntity("unit_empire_core_powerplant", 1, new Float3(-190f, 0f, 150f));
            var seaGoal = new Float3(-105f, 0f, 95f);
            var ampPath = GridPathfinder.FindPath(map.Terrain, map.Nav, core.Position, seaGoal, "Amphibious");
            Assert.IsTrue(ampPath.Count >= 2, "Amphibious unit on NW island must pathfind down its carved slipway into open ocean.");
            float ampDx = ampPath[ampPath.Count - 1].X - seaGoal.X;
            float ampDz = ampPath[ampPath.Count - 1].Z - seaGoal.Z;
            Assert.Less((float)System.Math.Sqrt(ampDx * ampDx + ampDz * ampDz), 6f, "Amphibious path must reach open ocean goal.");

            // 2. Unreachable land goal must converge & settle cleanly instead of grinding infinitely against cliffs!
            var landTank = world.SpawnEntity("unit_empire_tsunami_tank", 1, new Float3(-190f, 0f, 150f));
            // Force a strictly Land vehicle (Striker-VX) on NW island ordered into deep ocean
            var landWalker = world.SpawnEntity("unit_empire_striker_vx", 1, new Float3(-190f, 0f, 150f));
            seat.SubmitCommand(new SeatCommand
            {
                CommandId = "land_to_ocean_unreachable",
                SeatId = 1,
                Kind = SeatCommandKind.Move,
                EntityIds = new System.Collections.Generic.List<int> { landWalker.EntityId },
                TargetPosition = seaGoal
            });
            for (int t = 0; t < 240; t++) world.Step(0.05f);
            Assert.IsTrue(landWalker.IsMoveSettled || landWalker.Waypoints.Count == 0,
                "Single land unit commanded to unreachable deep ocean must converge and settle without infinite cliff grinding.");

            // 3. Factory internal bay spawn + unidirectional exit exemption + WarFactory door trigger!
            var wf = world.SpawnEntity("struct_empire_warfactory", 1, new Float3(-178f, 0f, 154f));
            Assert.IsNotNull(wf);
            wf.ProductionQueue.Enqueue(new ProductionQueueItem("unit_empire_mecha_tengu", 1.0f, 800));
            bool sawDoorOpen = false;
            SimEntity spawnedTengu = null;
            for (int t = 0; t < 60; t++)
            {
                world.Step(0.05f);
                if (wf.IsFactoryDoorOpen) sawDoorOpen = true;
                if (spawnedTengu == null)
                {
                    spawnedTengu = world.Entities.FirstOrDefault(e => e.Spec.Id == "unit_empire_mecha_tengu");
                }
            }
            Assert.IsTrue(sawDoorOpen, "WarFactory must open its hangar door before/during unit rollout.");
            Assert.IsNotNull(spawnedTengu, "WarFactory must spawn Mecha Tengu.");
            // Roll out cleanly past parent WarFactory footprint
            for (int t = 0; t < 60; t++) world.Step(0.05f);
            Assert.AreEqual(0, spawnedTengu.ExitingFactoryEntityId, "Unit must clear parent factory exit exemption after rolling out.");
            float wfDx = spawnedTengu.Position.X - wf.Position.X;
            float wfDz = spawnedTengu.Position.Z - wf.Position.Z;
            Assert.Greater((float)System.Math.Sqrt(wfDx * wfDx + wfDz * wfDz), 6.0f, "Unit must roll out to factory rally point.");

            // 4. All 4 iconic Empire F-key dual-mode transforms (Tengu, Striker-VX, Sea-Wing, Defender-VX)!
            // 4a. Mecha Tengu -> Jet Tengu
            var tenguAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "tengu_to_jet",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { spawnedTengu.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, tenguAck.Code, tenguAck.Message);
            Assert.IsTrue(spawnedTengu.IsTransforming);
            for (int t = 0; t < 35; t++) world.Step(0.05f);
            var jetTengu = world.Entities.FirstOrDefault(e => e.Spec.Id == "unit_empire_jet_tengu");
            Assert.IsNotNull(jetTengu, "Mecha Tengu must transform into Jet Tengu.");

            // 4b. Striker-VX -> Chopper-VX
            var vxAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "striker_to_chopper",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { landWalker.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, vxAck.Code, vxAck.Message);
            for (int t = 0; t < 40; t++) world.Step(0.05f);
            Assert.IsNotNull(world.Entities.FirstOrDefault(e => e.Spec.Id == "unit_empire_chopper_vx"),
                "Striker-VX must transform into Chopper-VX.");

            // 4c. Sea-Wing (Naval) -> Sky-Wing (Air)
            var seaWing = world.SpawnEntity("unit_empire_sea_wing", 1, seaGoal);
            var swAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "seawing_to_skywing",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { seaWing.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, swAck.Code, swAck.Message);
            for (int t = 0; t < 45; t++) world.Step(0.05f);
            Assert.IsNotNull(world.Entities.FirstOrDefault(e => e.Spec.Id == "unit_empire_sky_wing"),
                "Sea-Wing must transform into Sky-Wing.");

            // 4d. Defender-VX (Ground Turret) <-> Defender-VX AA (Air Turret) in-place structure toggle!
            var defVx = world.SpawnEntity("struct_empire_defender_vx", 1, new Float3(-208f, 0f, 168f));
            var defAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "defender_to_aa",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { defVx.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, defAck.Code, defAck.Message);
            for (int t = 0; t < 25; t++) world.Step(0.05f);
            var defAa = world.Entities.FirstOrDefault(e => e.Spec.Id == "struct_empire_defender_vx_aa");
            Assert.IsNotNull(defAa, "Defender-VX must toggle in-place into Defender-VX AA.");
            Assert.IsNotNull(landTank);
        }

        [Test]
        public void StressBenchmark_10000Units_FlowField_ParallelSteering_And_IncrementalFog()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "ra2_island_fortress");
            var world = new SimulationWorld(db, map);
            var seat1 = world.RegisterSeat(1, "faction_empire", 3, true, 100000);
            var seat2 = world.RegisterSeat(2, "faction_allies", 0, false, 100000);

            string[] p1Roster = { "unit_empire_tsunami_tank", "unit_empire_mecha_tengu", "unit_empire_imperial_warrior" };
            string[] p2Roster = { "unit_allied_guardian_tank", "unit_allied_ifv", "unit_allied_peacekeeper" };

            var p1Ids = new System.Collections.Generic.List<int>(5000);
            var p2Ids = new System.Collections.Generic.List<int>(5000);

            // Spawn 5,000 Seat-1 units across NW/Center islands & 5,000 Seat-2 units across SE/Center islands (10,000 total!)
            int spawned = 0;
            var playable = map.Terrain.PlayableBounds;
            for (int i = 0; i < 10000; i++)
            {
                bool isP1 = (i & 1) == 0;
                int halfIdx = i >> 1;
                int row = halfIdx / 100;
                int col = halfIdx % 100;
                float cx = isP1 ? -190f + (col - 50) * 1.15f : 185f + (col - 50) * 1.15f;
                float cz = isP1 ? 150f + (row - 25) * 1.15f : -155f + (row - 25) * 1.15f;
                cx = System.Math.Max(playable.MinX + 4f, System.Math.Min(playable.MaxX - 4f, cx));
                cz = System.Math.Max(playable.MinZ + 4f, System.Math.Min(playable.MaxZ - 4f, cz));
                string defId = isP1 ? p1Roster[halfIdx % p1Roster.Length] : p2Roster[halfIdx % p2Roster.Length];
                var e = world.SpawnEntity(defId, isP1 ? 1 : 2, new Float3(cx, 0f, cz));
                if (e != null)
                {
                    spawned++;
                    if (isP1) p1Ids.Add(e.EntityId);
                    else p2Ids.Add(e.EntityId);
                }
            }

            Assert.AreEqual(10000, spawned, "Must spawn full 10,000-unit stress army.");

            // Issue mass Flow-Field attack-move orders to center island (0,0) for both 5,000-unit armies!
            var swOrder = System.Diagnostics.Stopwatch.StartNew();
            seat1.SubmitCommand(new SeatCommand
            {
                CommandId = "stress_10k_p1_march",
                SeatId = 1,
                Kind = SeatCommandKind.AttackMove,
                EntityIds = p1Ids,
                TargetPosition = new Float3(-10f, 0f, 10f)
            });
            seat2.SubmitCommand(new SeatCommand
            {
                CommandId = "stress_10k_p2_march",
                SeatId = 2,
                Kind = SeatCommandKind.AttackMove,
                EntityIds = p2Ids,
                TargetPosition = new Float3(10f, 0f, -10f)
            });
            swOrder.Stop();

            int flowBound = world.Entities.Count(e => e.ActiveFlowFieldId > 0);
            Assert.Greater(flowBound, 8000, "Massive armies must bind to shared Sparse Corridor Flow Fields instead of per-unit waypoint lists.");

            // Warm up 2 ticks, then benchmark 20 full 20Hz ticks (1 full second of 10,000-unit live marching & fog!)
            world.Step(0.05f);
            world.Step(0.05f);

            var swSim = System.Diagnostics.Stopwatch.StartNew();
            const int BenchTicks = 20;
            for (int t = 0; t < BenchTicks; t++)
            {
                world.Step(0.05f);
            }
            swSim.Stop();

            double avgTickMs = swSim.Elapsed.TotalMilliseconds / BenchTicks;
            UnityEngine.Debug.Log($"[STRESS-10K] OrderDispatch={swOrder.Elapsed.TotalMilliseconds:F1}ms | FlowBound={flowBound} | AvgStep={avgTickMs:F2}ms/tick (budget=50.0ms)");
            Assert.Less(avgTickMs, 48.0, $"10,000-unit 20Hz simulation step must stay under real-time 50ms budget (actual {avgTickMs:F2}ms).");
        }

        [Test]
        public void CardinalFourWayPlacement_RemoteNanoCoreDeploy_And_HpaPrewarm_WorkCleanly()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "ra2_island_fortress");

            // 1. Prewarm all 3 HPA* domain graphs (Land / Naval / Amphibious)
            map.Nav.ChunkGraph.PrewarmAllDomains();

            var world = new SimulationWorld(db, map);
            var seat = world.RegisterSeat(1, "faction_empire", 3, true, 50000);

            // 2. Verify strict 4-way cardinal yaw normalization & rotated non-square NavalYard footprint (10x14 -> 14x10 at 90 deg)
            Assert.AreEqual(0f, SimulationWorld.NormalizeCardinalYawDeg(12f));
            Assert.AreEqual(90f, SimulationWorld.NormalizeCardinalYawDeg(95f));
            Assert.AreEqual(180f, SimulationWorld.NormalizeCardinalYawDeg(-178f));
            Assert.AreEqual(270f, SimulationWorld.NormalizeCardinalYawDeg(-90f));

            Assert.IsTrue(db.Entities.TryGetById("struct_empire_navalyard", out var dockSpec));
            SimulationWorld.GetRotatedStructureFootprintMeters(dockSpec, 0f, out float w0, out float h0);
            SimulationWorld.GetRotatedStructureFootprintMeters(dockSpec, 90f, out float w90, out float h90);
            Assert.AreEqual(w0, h90, 0.01f);
            Assert.AreEqual(h0, w90, 0.01f);

            // 3. Remote Nano-Core Deploy with explicit 4-way cardinal yaw (90 deg East): core must auto-drive and unpack at exact 90 deg!
            var core = world.SpawnEntity("unit_empire_core_powerplant", 1, new Float3(-190f, 0f, 150f));
            var remoteSpot = new Float3(-174f, 0f, 150f);
            var remoteAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "remote_core_deploy_east",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new System.Collections.Generic.List<int> { core.EntityId },
                TargetPosition = remoteSpot,
                HasTargetPosition = true,
                PlacementYawDeg = 90f
            });
            Assert.AreEqual(CommandResultCode.Ok, remoteAck.Code, remoteAck.Message);
            Assert.IsTrue(core.PendingDeployActive, "Remote deploy must arm auto-drive pending deploy.");

            for (int t = 0; t < 100; t++) world.Step(0.05f);
            var unpackedPp = world.Entities.FirstOrDefault(e => e.Spec.Id == "struct_empire_powerplant");
            Assert.IsNotNull(unpackedPp, "Nano-Core must auto-drive to remote target and unpack into Power Plant.");
            Assert.AreEqual(90f, unpackedPp.YawDeg, 0.01f, "Unpacked structure must honor selected 4-way cardinal yaw (90 deg East).");
        }

        private static SimulationWorld CreateSandboxWorld()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "skirmish_sandbox");
            return new SimulationWorld(db, map);
        }
    }
}
