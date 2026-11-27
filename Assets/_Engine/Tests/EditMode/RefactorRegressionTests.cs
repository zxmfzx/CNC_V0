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

            // Guardrail: roadbed micro-depression must NEVER deepen or block the northern shallow tank ford!
            var fordPos = map1.Spec.Generator.River.FordCenterXZ;
            float fordH = map1.Terrain.SampleHeight(fordPos[0], fordPos[1]);
            float fordDepth = waterY - fordH;
            Assert.LessOrEqual(fordDepth, map1.Spec.Bounds.FordMaxDepthMeters + 0.01f,
                $"Northern tank ford depth ({fordDepth:F3}m) exceeded fordMaxDepthMeters ({map1.Spec.Bounds.FordMaxDepthMeters:F2}m).");
            var fordCell = map1.Terrain.WorldToCell(fordPos[0], fordPos[1]);
            Assert.IsTrue((map1.Nav.GetFlags(fordCell.X, fordCell.Y) & NavCellFlags.PassableLand) != 0,
                "Northern tank ford center cell must remain passable for Land units.");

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
        public void ParametricMapSynthesizer_Ra2IslandFortress_HasFullBridgeLandConnectivityAndNavalChannels()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);

            var map = MapPackageLoader.Load(fs, "ra2_island_fortress", sink);
            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.IsFalse(sink.HasWarnings, string.Join("\n", sink.Snapshot()));
            Assert.IsNotNull(map);
            Assert.IsTrue(map.Spec.Generator.Enabled);
            Assert.AreEqual("ArchipelagoCauseways", map.Spec.Generator.Archetype);
            Assert.AreEqual(9, map.Spec.Generator.Islands.Count);
            Assert.AreEqual(9, map.Spec.GameplayAnchors.ResourceNodes.Count);

            // All 9 island centers must be buildable dry land well above water
            float waterY = map.Spec.Bounds.WaterLevelMeters;
            foreach (var isl in map.Spec.Generator.Islands)
            {
                float cx = isl.CenterXZ[0];
                float cz = isl.CenterXZ[1];
                Assert.Greater(map.Terrain.SampleHeight(cx, cz), waterY + 2.0f, $"Island '{isl.Id}' must rise above sea.");
                var cell = map.Terrain.WorldToCell(cx, cz);
                var flags = map.Nav.GetFlags(cell.X, cell.Y);
                Assert.IsTrue((flags & NavCellFlags.PassableLand) != 0, $"Island '{isl.Id}' center must be PassableLand.");
                Assert.IsTrue((flags & NavCellFlags.BuildableLand) != 0, $"Island '{isl.Id}' center must be BuildableLand.");
            }

            // Open ocean channels between islands and outer waters must remain PassableNaval
            float[][] navalSamples = { new[] { -188f, 0f }, new[] { 188f, 0f }, new[] { 0f, 188f }, new[] { 0f, -188f }, new[] { -420f, 380f }, new[] { 420f, -380f } };
            foreach (var pt in navalSamples)
            {
                var cell = map.Terrain.WorldToCell(pt[0], pt[1]);
                Assert.IsTrue((map.Nav.GetFlags(cell.X, cell.Y) & NavCellFlags.PassableNaval) != 0,
                    $"Water channel at ({pt[0]}, {pt[1]}) must be PassableNaval.");
            }

            // Land pathfinding on 1m grid across 20m causeway bridges with MCV clearance=3:
            // spawn_1 (-212, 174) -> center (0, 0) -> spawn_2 (212, -174), plus N (0, 376) -> S (0, -376)
            Assert.GreaterOrEqual(map.Nav.Width, 1024, "Grand 1024m battlefield must run 1m-cell navigation grid.");
            var sp1 = new Float3(-212f, 0f, 174f);
            var mid = new Float3(0f, 0f, 0f);
            var sp2 = new Float3(212f, 0f, -174f);
            var northIsl = new Float3(0f, 0f, 376f);
            var southIsl = new Float3(0f, 0f, -376f);

            var pathToCenter = GridPathfinder.FindPath(map.Terrain, map.Nav, sp1, mid, "Land", maxVisitedNodes: 98304, requiredClearanceCells: 3);
            Assert.GreaterOrEqual(pathToCenter.Count, 1, "Land units with MCV clearance must cross NW causeway onto center island.");
            var endToCenter = pathToCenter[pathToCenter.Count - 1];
            Assert.Less(Math.Sqrt(endToCenter.X * endToCenter.X + endToCenter.Z * endToCenter.Z), 4.0,
                "Path from spawn_1 must actually reach isl_center.");

            var pathCrossMap = GridPathfinder.FindPath(map.Terrain, map.Nav, sp1, sp2, "Land", maxVisitedNodes: 131072, requiredClearanceCells: 3);
            Assert.GreaterOrEqual(pathCrossMap.Count, 4, "Land units must traverse 20m bridges from spawn_1 to spawn_2.");
            var endCross = pathCrossMap[pathCrossMap.Count - 1];
            double distToSp2 = Math.Sqrt((endCross.X - sp2.X) * (endCross.X - sp2.X) + (endCross.Z - sp2.Z) * (endCross.Z - sp2.Z));
            Assert.Less(distToSp2, 4.0, "Cross-map path from spawn_1 must reach spawn_2 across causeways.");

            var pathNorthToSouth = GridPathfinder.FindPath(map.Terrain, map.Nav, northIsl, southIsl, "Land", maxVisitedNodes: 131072, requiredClearanceCells: 3);
            Assert.Greater(pathNorthToSouth.Count, 8, "Land units must traverse symmetric diamond from isl_n to isl_s.");
            var endSouth = pathNorthToSouth[pathNorthToSouth.Count - 1];
            double distToSouth = Math.Sqrt((endSouth.X - southIsl.X) * (endSouth.X - southIsl.X) + (endSouth.Z - southIsl.Z) * (endSouth.Z - southIsl.Z));
            Assert.Less(distToSouth, 4.0, "Path from isl_n must reach 9th island isl_s.");

            // Verify 2B Rich Gem central vein vs standard Gold outer veins in SimulationWorld
            var db = ContentDatabase.Load(fs, sink);
            var world = new SimulationWorld(db, map);
            var centerNode = world.ResourceNodes.FirstOrDefault(n => n.NodeId == "ore_center");
            var nwNode = world.ResourceNodes.FirstOrDefault(n => n.NodeId == "ore_nw");
            Assert.IsNotNull(centerNode);
            Assert.IsNotNull(nwNode);
            Assert.IsTrue(centerNode.IsGemVein, "Central hub node must be flagged as Rich Gem vein.");
            Assert.IsFalse(nwNode.IsGemVein, "Outer island node must be standard Gold Ore vein.");
            Assert.AreEqual(24000f, centerNode.InitialValue, 1e-2f, "Central Gem vein must have 2x valueMultiplier (24000).");
            Assert.AreEqual(12000f, nwNode.InitialValue, 1e-2f, "Outer Gold vein must have 1x default value (12000).");
            centerNode.RemainingValue = 12000f;
            Assert.AreEqual(0.5f, centerNode.RemainingRatio, 1e-4f);
        }

        [Test]
        public void AssetsMetaIntegrity_ZeroMissingOrOrphanMetaFiles()
        {
            string assetsRoot = Path.GetFullPath(Path.Combine(ContentPacksPathResolver.ResolveDefaultRoot(), "..", "Assets"));
            Assert.IsTrue(Directory.Exists(assetsRoot));

            var missing = new List<string>();
            var orphan = new List<string>();

            foreach (string dir in Directory.GetDirectories(assetsRoot, "*", SearchOption.AllDirectories))
            {
                if (!File.Exists(dir + ".meta")) missing.Add(dir);
            }
            foreach (string file in Directory.GetFiles(assetsRoot, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    string target = file.Substring(0, file.Length - 5);
                    if (!File.Exists(target) && !Directory.Exists(target)) orphan.Add(file);
                }
                else if (!File.Exists(file + ".meta"))
                {
                    missing.Add(file);
                }
            }

            Assert.IsEmpty(missing, "Missing .meta files: " + string.Join(", ", missing));
            Assert.IsEmpty(orphan, "Orphan .meta files: " + string.Join(", ", orphan));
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
