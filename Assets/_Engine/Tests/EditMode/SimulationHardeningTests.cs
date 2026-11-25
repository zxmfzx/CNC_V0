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
            var seat = world.RegisterSeat(1, "faction_empire", 3, true, startingFunds: 5000);

            // 0. RA2 rule: Construction Yard cannot be built directly from Q, and no structures can be built before MCV deploys!
            var directCyAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "build_cy_forbidden",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_empire_conyard"
            });
            Assert.AreEqual(CommandResultCode.InvalidUnit, directCyAck.Code, "Construction Yard must be deployed from MCV, never built in Q.");

            var noHubPpAck = seat.ValidateCommand(new SeatCommand
            {
                CommandId = "build_pp_no_mcv",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_empire_powerplant"
            });
            Assert.AreEqual(CommandResultCode.TechLocked, noHubPpAck.Code, "Cannot build structures before deploying MCV.");

            // Deploy starting MCV -> spawns struct_empire_conyard!
            var mcv = world.SpawnEntity("unit_empire_mcv", 1, new Float3(-76f, 0f, -72f));
            var deployAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "deploy_mcv",
                SeatId = 1,
                Kind = SeatCommandKind.Deploy,
                EntityIds = new List<int> { mcv.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, deployAck.Code, deployAck.Message);

            Assert.IsTrue(world.Database.Entities.TryGetById("struct_empire_powerplant", out var powerSpec));
            int cost = powerSpec.Cost;

            // 1. Start timed construction of Power Plant in Buildings (Q) slot.
            var startAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "build_pp",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_empire_powerplant"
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
                DefId = "struct_empire_refinery"
            });
            Assert.AreEqual(CommandResultCode.CooldownActive, dupAck.Code);

            // 3. Tick until build finishes -> enters Ready state without auto-spawning.
            int steps = (int)System.Math.Ceiling((powerSpec.BuildTimeSec + 0.5f) / 0.05f);
            for (int i = 0; i < steps; i++) world.Step(0.05f);

            slot = world.GetStructureBuildSlot(1, isDefense: false);
            Assert.IsTrue(slot.HasActive && slot.IsReady, "Power Plant must transition to Ready when countdown finishes.");
            Assert.AreEqual("struct_empire_powerplant", world.GetReadyStructureDefId(1, isDefense: false));
            Assert.AreEqual(0, world.Entities.Count(e => e.Spec.Id == "struct_empire_powerplant"), "Ready structure must wait for player placement.");

            // 4. Placing the Ready Power Plant consumes the Ready slot WITHOUT charging funds a second time.
            int fundsBeforePlace = seat.CaptureObservation().Economy.Funds;
            var placeAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "place_pp",
                SeatId = 1,
                Kind = SeatCommandKind.PlaceStructure,
                DefId = "struct_empire_powerplant",
                TargetPosition = new Float3(-62f, 0f, -72f)
            });
            Assert.AreEqual(CommandResultCode.Ok, placeAck.Code, placeAck.Message);
            Assert.AreEqual(fundsBeforePlace, seat.CaptureObservation().Economy.Funds, "Placing a Ready structure must not double-charge funds.");
            Assert.IsFalse(world.GetStructureBuildSlot(1, isDefense: false).HasActive);
            Assert.AreEqual(1, world.Entities.Count(e => e.Spec.Id == "struct_empire_powerplant"));

            // 5. CancelProduction refunds 100% of PaidCost.
            var startAgain = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "build_pp_2",
                SeatId = 1,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = "struct_empire_powerplant"
            });
            Assert.AreEqual(CommandResultCode.Ok, startAgain.Code);
            Assert.AreEqual(fundsBeforePlace - cost, seat.CaptureObservation().Economy.Funds);

            var cancelAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "cancel_pp_2",
                SeatId = 1,
                Kind = SeatCommandKind.CancelProduction,
                DefId = "struct_empire_powerplant"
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
