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
