using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Rendering;
using Cnc.Simulation;
using NUnit.Framework;

namespace Cnc.Tests.EditMode
{
    public sealed class RefactorRegressionTests
    {
        private static SimulationWorld CreateWorld(string mapId = "skirmish_sandbox")
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var db = ContentDatabase.Load(fs, sink);
            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            var map = MapPackageLoader.Load(fs, mapId, sink);
            Assert.IsNotNull(map, $"Map '{mapId}' failed to load.");
            return new SimulationWorld(db, map);
        }

        [Test]
        public void ParametricMapSynthesizer_SynthesizesCoastalMapDeterministicallyWithoutBinaryFiles()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);

            var map1 = MapPackageLoader.Load(fs, "coastal_beachhead", sink);
            var map2 = MapPackageLoader.Load(fs, "coastal_beachhead", sink);

            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.IsNotNull(map1);
            Assert.IsNotNull(map1.Spec.Generator);
            Assert.IsTrue(map1.Spec.Generator.Enabled);
            Assert.IsNotNull(map1.SynthesizedSplat, "Parametric map must synthesize RGBA splat mask in memory.");
            Assert.AreEqual(512, map1.SynthesizedSplat.Width);
            Assert.AreEqual(512, map1.SynthesizedSplat.Height);
            Assert.AreEqual(512 * 512 * 4, map1.SynthesizedSplat.Rgba32Bytes.Length);

            // Deterministic synthesis check
            Assert.AreEqual(map1.Terrain.SampleHeight(0f, 0f), map2.Terrain.SampleHeight(0f, 0f), 1e-4f);
            Assert.AreEqual(map1.Terrain.SampleHeight(-180f, -180f), map2.Terrain.SampleHeight(-180f, -180f), 1e-4f);
            Assert.AreEqual(map1.Terrain.SampleHeight(180f, 180f), map2.Terrain.SampleHeight(180f, 180f), 1e-4f);

            // SW ocean must be submerged below water level; NE alpine headland must rise well above water level
            float waterY = map1.Spec.Bounds.WaterLevelMeters;
            Assert.Less(map1.Terrain.SampleHeight(-200f, -200f), waterY - 1.5f, "SW ocean must be deep enough for naval.");
            Assert.Greater(map1.Terrain.SampleHeight(180f, 180f), waterY + 10.0f, "NE alpine mountains must rise above plateau.");

            // Road & ForestCover nav surface tags must be populated
            int roadCells = 0;
            int forestCells = 0;
            for (int z = 0; z < map1.Nav.Height; z++)
            {
                for (int x = 0; x < map1.Nav.Width; x++)
                {
                    string tag = map1.Nav.GetSurfaceTag(x, z);
                    if (string.Equals(tag, "Road", StringComparison.OrdinalIgnoreCase)) roadCells++;
                    if (string.Equals(tag, "ForestCover", StringComparison.OrdinalIgnoreCase)) forestCells++;
                }
            }
            Assert.Greater(roadCells, 50, "Convoy road splines must stamp 'Road' surface tag.");
            Assert.Greater(forestCells, 50, "Forest groves must stamp 'ForestCover' surface tag.");
        }

        [Test]
        public void StructureOperations_SellPowerAndRepair_WorkEndToEnd()
        {
            var world = CreateWorld();
            var seat = world.RegisterSeat(1, "faction_allies", 1, true, startingFunds: 2000);

            var powerPlant = world.SpawnEntity("struct_allied_powerplant", 1, new Float3(-50f, 0f, -50f));
            var turret = world.SpawnEntity("struct_allied_turret", 1, new Float3(-40f, 0f, -50f));
            world.Step(0.05f);

            // Initial power: plant supplies (+), turret consumes (-), and neither non-factory structure is misreported in IdleFactories!
            var stateBefore = seat.CaptureObservation().Economy;
            Assert.Greater(stateBefore.PowerProduced, 0);
            Assert.Greater(stateBefore.PowerConsumed, 0);
            CollectionAssert.DoesNotContain(stateBefore.IdleFactories, "struct_allied_powerplant");
            CollectionAssert.DoesNotContain(stateBefore.IdleFactories, "struct_allied_turret");

            // 1. X: Toggle Power OFF on turret -> consumption drops, turret disabled
            var powerOffAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "pow_off",
                SeatId = 1,
                Kind = SeatCommandKind.ToggleStructurePower,
                EntityIds = new List<int> { turret.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, powerOffAck.Code, powerOffAck.Message);
            Assert.IsTrue(turret.IsPowerDisabled);
            Assert.IsTrue(world.LastTickEvents.Any(e => e.Kind == SimEventKind.StructurePowerToggled));

            var stateOff = seat.CaptureObservation().Economy;
            Assert.Less(stateOff.PowerConsumed, stateBefore.PowerConsumed, "Disabling a consumer must lower PowerConsumed.");

            // 2. C: Damage turret and toggle continuous repair -> HP restores & funds deduct
            turret.Hp = turret.MaxHp * 0.5f;
            float damagedHp = turret.Hp;
            int fundsBeforeRepair = seat.CaptureObservation().Economy.Funds;

            var repairAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "rep_on",
                SeatId = 1,
                Kind = SeatCommandKind.ToggleStructureRepair,
                EntityIds = new List<int> { turret.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, repairAck.Code, repairAck.Message);
            Assert.IsTrue(turret.IsRepairing);

            for (int i = 0; i < 40; i++) world.Step(0.05f);
            Assert.Greater(turret.Hp, damagedHp + 10f, "Active C repair must continuously restore structure HP.");
            Assert.Less(seat.CaptureObservation().Economy.Funds, fundsBeforeRepair, "Repair must consume funds proportionally.");

            // 3. Z: Sell turret -> refund credited (scaled by current HP ratio), entity removed, cell occupancy freed
            int fundsBeforeSell = seat.CaptureObservation().Economy.Funds;
            float hpRatio = Math.Max(0.1f, Math.Min(1f, turret.Hp / Math.Max(1f, turret.MaxHp)));
            int expectedRefund = Math.Max(1, (int)Math.Round(turret.Spec.Cost * world.Database.GlobalRules.SellRefundRatio * hpRatio));

            var sellAck = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "sell_1",
                SeatId = 1,
                Kind = SeatCommandKind.SellStructure,
                EntityIds = new List<int> { turret.EntityId }
            });
            Assert.AreEqual(CommandResultCode.Ok, sellAck.Code, sellAck.Message);
            Assert.IsFalse(turret.IsAlive);
            Assert.AreEqual(fundsBeforeSell + expectedRefund, seat.CaptureObservation().Economy.Funds);
            Assert.IsTrue(world.LastTickEvents.Any(e => e.Kind == SimEventKind.StructureSold));
        }

        [Test]
        public void FogOfWar_BlocksExplicitAttackTargetAndTacticalReflexes()
        {
            var world = CreateWorld();
            var seat1 = world.RegisterSeat(1, "faction_allies", 1, true);
            world.RegisterSeat(2, "faction_soviet", 2, false);

            // Friendly tank at (-70, -70); enemy far away in unexplored fog at (+70, +70)
            var friendly = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-70f, 0f, -70f));
            var farEnemy = world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(70f, 0f, 70f));
            world.Step(0.05f);

            // Explicit AttackTarget on enemy hidden in Fog-of-War must NOT deal damage or pursue through fog
            seat1.SubmitCommand(new SeatCommand
            {
                CommandId = "fog_cheat_attempt",
                SeatId = 1,
                Kind = SeatCommandKind.AttackTarget,
                EntityIds = new List<int> { friendly.EntityId },
                TargetEntityId = farEnemy.EntityId
            });

            float initialEnemyHp = farEnemy.Hp;
            for (int i = 0; i < 10; i++) world.Step(0.05f);

            Assert.AreEqual(initialEnemyHp, farEnemy.Hp, "Enemy hidden in Fog-of-War must never be hit via explicit TargetEntityId.");
            Assert.AreEqual(-1, friendly.TargetEntityId, "Explicit target hidden in Fog-of-War must be cleared.");
        }

        [Test]
        public void NavalAndAmphibiousUnits_FloatOnWaterSurfaceWhileMoving()
        {
            var world = CreateWorld("coastal_beachhead");
            var seat1 = world.RegisterSeat(1, "faction_allies", 1, true);
            float waterY = world.Map.Spec.Bounds.WaterLevelMeters;

            // Spawn amphibious MCV or tank in deep SW ocean (-190, -190) -> verify height clamped to water surface
            var shipOrAmphib = world.SpawnEntity("unit_allied_mcv", 1, new Float3(-190f, 0f, -190f));
            if (!string.Equals(shipOrAmphib.Spec.Locomotor.Domain, "Amphibious", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(shipOrAmphib.Spec.Locomotor.Domain, "Naval", StringComparison.OrdinalIgnoreCase))
            {
                // Verify directly via GridPathfinder.SampleDomainElevation contract for Naval & Amphibious
                float groundY = world.Map.Terrain.SampleHeight(-190f, -190f);
                Assert.Less(groundY, waterY);
                float navalY = GridPathfinder.SampleDomainElevation(world.Map.Terrain, "Naval", -190f, -190f);
                float amphibY = GridPathfinder.SampleDomainElevation(world.Map.Terrain, "Amphibious", -190f, -190f);
                Assert.AreEqual(waterY, navalY, 1e-3f, "Naval units must float at WaterLevelMeters over deep water.");
                Assert.AreEqual(waterY, amphibY, 1e-3f, "Amphibious units must float at WaterLevelMeters over deep water.");
                return;
            }

            seat1.SubmitCommand(new SeatCommand
            {
                CommandId = "sail_1",
                SeatId = 1,
                Kind = SeatCommandKind.Move,
                EntityIds = new List<int> { shipOrAmphib.EntityId },
                TargetPosition = new Float3(-170f, 0f, -170f)
            });

            for (int i = 0; i < 20; i++) world.Step(0.05f);
            Assert.GreaterOrEqual(shipOrAmphib.Position.Y, waterY - 0.05f, "Amphibious/Naval unit must never sink to seafloor.");
        }

        [Test]
        public void PackFileSystem_RejectsPathTraversalAndRootedPaths()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);

            Assert.IsFalse(fs.TryResolvePhysicalPath("../Assets/Scenes/Battlefield.unity", out _));
            Assert.IsFalse(fs.TryResolvePhysicalPath("pack://../../Windows/win.ini", out _));
            Assert.IsFalse(fs.TryResolvePhysicalPath("C:\\Windows\\win.ini", out _));
            Assert.IsFalse(fs.TryResolvePhysicalPath("pack://C:/Windows/win.ini", out _));
            Assert.IsFalse(fs.TryResolvePhysicalPath("\\\\server\\share\\file.json", out _));
            Assert.IsFalse(fs.TryResolvePhysicalPath("configs/global_rules.json\0.txt", out _));

            // Valid relative pack URI still resolves cleanly
            Assert.IsTrue(fs.TryResolvePhysicalPath("pack://configs/keybindings.json", out var kbPath));
            Assert.IsTrue(File.Exists(kbPath));
        }

        [Test]
        public void HotReloadBus_ClassifiesKeybindingsAndMapCategories()
        {
            Assert.AreEqual(HotReloadCategory.Keybindings, HotReloadBus.ClassifyPath("00_base/configs/keybindings.json"));
            Assert.AreEqual(HotReloadCategory.GlobalRules, HotReloadBus.ClassifyPath("00_base/configs/global_rules.json"));
            Assert.AreEqual(HotReloadCategory.Map, HotReloadBus.ClassifyPath("00_base/maps/coastal_beachhead/map.json"));
            Assert.AreEqual(HotReloadCategory.UiTheme, HotReloadBus.ClassifyPath("00_base/ui/empire_ceramic.uitheme.json"));
        }

        [Test]
        public void ThreeFactions_LoadWithZeroWarningsAndHaveCompleteTechTrees()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var db = ContentDatabase.Load(fs, sink);

            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.IsFalse(sink.HasWarnings, string.Join("\n", sink.Snapshot()));
            Assert.IsNotNull(db.Keybindings);
            Assert.AreEqual("Z", db.Keybindings.GetBinding("SellMode", ""));
            Assert.AreEqual("X", db.Keybindings.GetBinding("TogglePowerMode", ""));
            Assert.AreEqual("C", db.Keybindings.GetBinding("RepairMode", ""));

            string[] factions = { "faction_allies", "faction_soviet", "faction_empire" };
            foreach (string fid in factions)
            {
                Assert.IsTrue(db.Factions.TryGetById(fid, out var fac), $"Missing faction '{fid}'.");
                Assert.IsTrue(db.Entities.TryGetById(fac.StartingEntityId, out var startEnt), $"Faction '{fid}' missing startingEntityId.");
                Assert.IsFalse(string.IsNullOrEmpty(startEnt.DeployIntoEntityId), $"Faction '{fid}' starter must be a deployable MCV.");

                var facEntities = db.Entities.Where(e => string.Equals(e.FactionId, fid, StringComparison.OrdinalIgnoreCase)).ToList();
                Assert.IsTrue(facEntities.Any(e => SimulationWorld.HasEntityTag(e, "ConstructionYard")), $"{fid} missing ConstructionYard.");
                Assert.IsTrue(facEntities.Any(e => e.PowerDelta > 0), $"{fid} missing Power generator.");
                Assert.IsTrue(facEntities.Any(e => e.IsRefinery), $"{fid} missing Refinery.");
                Assert.IsTrue(facEntities.Any(e => SimulationWorld.HasEntityTag(e, "InfantryFactory")), $"{fid} missing InfantryFactory.");
                Assert.IsTrue(facEntities.Any(e => SimulationWorld.HasEntityTag(e, "VehicleFactory")), $"{fid} missing VehicleFactory.");
                Assert.IsTrue(facEntities.Any(e => SimulationWorld.HasEntityTag(e, "Defense")), $"{fid} missing Defense structure.");
            }
        }

        [Test]
        public void ZeroOnGuiInRuntimeCodebase()
        {
            string engineRoot = Path.GetFullPath(Path.Combine(ContentPacksPathResolver.ResolveDefaultRoot(), "..", "Assets", "_Engine"));
            Assert.IsTrue(Directory.Exists(engineRoot));

            var rx = new Regex(@"\bvoid\s+OnGUI\s*\(|\bGUILayout\.|\bGUI\.(Button|Box|Label|DrawTexture|BeginGroup|Window)\b");
            var offenders = new List<string>();
            foreach (string cs in Directory.GetFiles(engineRoot, "*.cs", SearchOption.AllDirectories))
            {
                string norm = cs.Replace('\\', '/');
                if (norm.Contains("/Tests/") || norm.Contains("/Editor/")) continue;
                string text = File.ReadAllText(cs);
                if (rx.IsMatch(text))
                {
                    offenders.Add(norm);
                }
            }

            Assert.IsEmpty(offenders, "Runtime codebase must contain ZERO OnGUI/IMGUI calls: " + string.Join(", ", offenders));
        }

        [Test]
        public void GraphicsSettings_PreservesGpuInstancingVariantsForStandalone()
        {
            string graphicsSettingsPath = Path.GetFullPath(Path.Combine(
                ContentPacksPathResolver.ResolveDefaultRoot(), "..", "ProjectSettings", "GraphicsSettings.asset"));
            Assert.IsTrue(File.Exists(graphicsSettingsPath), "GraphicsSettings.asset must exist.");

            string yaml = File.ReadAllText(graphicsSettingsPath);
            StringAssert.Contains("m_InstancingStripping: 2", yaml,
                "GraphicsSettings.asset must keep GPU Instancing variants (m_InstancingStripping: 2) so runtime-instanced glTF props and world health bars never vanish in Standalone builds.");
        }
    }
}
