using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cnc.AgentBridge;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Rendering;
using Cnc.Simulation;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Cnc.Tests.EditMode
{
    public sealed class FullFrameworkIntegrationTests
    {
        [Test]
        public void MapPackageLoader_LoadsSandboxMapWithHeightNavAndTopology()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var map = MapPackageLoader.Load(fs, "skirmish_sandbox", sink);

            Assert.IsNotNull(map, string.Join("\n", sink.Snapshot()));
            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.AreEqual(64, map.Terrain.GridWidth);
            Assert.AreEqual(64, map.Terrain.GridHeight);

            // SW base plateau should be higher than center pass and SE water cove.
            float swH = map.Terrain.SampleHeight(-76f, -72f);
            float centerH = map.Terrain.SampleHeight(0f, 0f);
            float seaH = map.Terrain.SampleHeight(68f, -68f);

            Assert.Greater(swH, centerH + 3f);
            Assert.Less(seaH, map.Spec.Bounds.WaterLevelMeters - 2f);
            Assert.AreEqual(WaterDepthZone.DeepNaval, map.Terrain.ClassifyWaterZone(68f, -68f));
            Assert.AreEqual(WaterDepthZone.DryLand, map.Terrain.ClassifyWaterZone(-76f, -72f));
            Assert.IsNotNull(map.Topology.FindZoneById("center_pass"));
        }

        [Test]
        public void SimulationWorld_PathfindingMove_AndDynamicTerrainRadiationDamage()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var db = ContentDatabase.Load(fs, sink);
            var map = MapPackageLoader.Load(fs, "skirmish_sandbox", sink);

            var world = new SimulationWorld(db, map);
            var seat1 = world.RegisterSeat(1, "faction_allies", 1, isHuman: true, startingFunds: 5000);
            var tank = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-10f, 0f, 0f));
            Assert.IsNotNull(tank);

            var ack = seat1.SubmitCommand(new SeatCommand
            {
                CommandId = "m1",
                SeatId = 1,
                Kind = SeatCommandKind.Move,
                EntityIds = new List<int> { tank.EntityId },
                TargetPosition = new Float3(10f, 0f, 0f)
            });
            Assert.AreEqual(CommandResultCode.Ok, ack.Code);

            // Drop radiation zone along the tank's path: MediumArmor has 0% radiation vulnerability!
            world.AddDynamicSurfaceZone("RadiationZone", new Float2(0f, 0f), radiusMeters: 30f, durationSec: 10f);

            for (int i = 0; i < 40; i++)
            {
                world.Step(0.05f);
            }

            Assert.Greater(tank.Position.X, -2f, "Tank should have moved toward target along path.");
            Assert.AreEqual(tank.MaxHp, tank.Hp, 1e-3f, "MediumArmor tank must take 0 radiation terrain damage.");
        }

        [Test]
        public void SimulationWorld_UnifiedFallingAircraftWreck_InheritsVelocityAndDealsFriendlyFire()
        {
            string tempPacks = Path.Combine(Path.GetTempPath(), "cnc_wreck_test_" + Guid.NewGuid().ToString("N"));
            try
            {
                WritePackFile(tempPacks, "00_base/pack.json", @"{ ""schemaVersion"": 1, ""id"": ""base"", ""priority"": 0 }");
                WritePackFile(tempPacks, "00_base/configs/global_rules.json", @"{
                  ""schemaVersion"": 1, ""id"": ""global_rules"",
                  ""damageArmorMatrix"": { ""HighExplosive"": { ""MediumArmor"": 1.0, ""Aircraft"": 1.0 } }
                }");
                WritePackFile(tempPacks, "00_base/weapons/wpn_crash.weapon.json", @"{
                  ""schemaVersion"": 1, ""id"": ""wpn_crash"",
                  ""damage"": 150.0, ""damageType"": ""HighExplosive"",
                  ""deliveryType"": ""Ballistic"", ""gravityMul"": 1.0,
                  ""splashRadiusMeters"": 12.0, ""friendlyFireMul"": 1.0
                }");
                WritePackFile(tempPacks, "00_base/entities/jet.entity.json", @"{
                  ""schemaVersion"": 1, ""id"": ""jet"", ""category"": ""Aircraft"",
                  ""maxHp"": 100.0, ""armorType"": ""Aircraft"",
                  ""locomotor"": { ""domain"": ""Air"", ""maxSpeed"": 10.0 },
                  ""spawnOnDeath"": [ { ""entityOrProjectileId"": ""wreck_jet"", ""weaponId"": ""wpn_crash"", ""inheritVelocity"": true } ]
                }");
                WritePackFile(tempPacks, "00_base/entities/ground_tank.entity.json", @"{
                  ""schemaVersion"": 1, ""id"": ""ground_tank"", ""category"": ""Vehicle"",
                  ""maxHp"": 400.0, ""armorType"": ""MediumArmor"",
                  ""locomotor"": { ""domain"": ""Land"", ""maxSpeed"": 6.0 }
                }");

                var fs = new PackFileSystem(tempPacks);
                var db = ContentDatabase.Load(fs);
                var bounds = new MapBoundsSpec { WidthMeters = 120f, HeightMeters = 120f, HasWater = false, MinElevationMeters = 0f, MaxElevationMeters = 10f };
                var terrain = new TerrainHeightGrid(16, 16, new ushort[256], bounds);
                var map = new LoadedMapPackage(new MapSpec { Id = "flat", Bounds = bounds }, terrain, NavStaticGrid.BakeFromTerrain(terrain), new TacticalTopologyAnalyzer(bounds, null), "maps/flat");

                var world = new SimulationWorld(db, map);
                world.RegisterSeat(1, "allies", 1, true);
                world.RegisterSeat(2, "soviet", 2, false);

                // Aircraft at altitude 19.62m (~2.0s fall under g=9.81) flying at vx=10 m/s -> lands near x=+20m!
                var jet = world.SpawnEntity("jet", ownerSeatId: 1, new Float3(0f, 19.62f, 0f), snapToGround: false);
                jet.Velocity = new Float3(10f, 0f, 0f);

                // Place BOTH a friendly tank (Seat 1) and an enemy tank (Seat 2) near predicted crash site x=20m!
                var friendlyTank = world.SpawnEntity("ground_tank", ownerSeatId: 1, new Float3(20f, 0f, 0f));
                var enemyTank = world.SpawnEntity("ground_tank", ownerSeatId: 2, new Float3(21f, 0f, 0f));

                // Shoot down the jet in mid-air.
                jet.Hp = 0f;
                world.Step(0.05f); // Cleans up jet and spawns unified ballistic wreck projectile!
                Assert.AreEqual(1, world.Projectiles.Count, "Dead aircraft must spawn a unified ballistic wreck projectile.");
                Assert.Greater(world.Projectiles[0].Velocity.X, 9.0f, "Wreck projectile must inherit aircraft forward velocity.");

                // Advance 2.5 seconds (50 ticks) so wreck arcs forward and impacts ground near x=20m.
                for (int i = 0; i < 50; i++)
                {
                    world.Step(0.05f);
                }

                Assert.AreEqual(0, world.Projectiles.Count, "Wreck projectile should have impacted and detonated.");
                Assert.Less(friendlyTank.Hp, friendlyTank.MaxHp, "FriendlyFireMul=1.0 wreck crash must damage friendly unit below.");
                Assert.Less(enemyTank.Hp, enemyTank.MaxHp, "Wreck crash must damage enemy unit below.");
            }
            finally
            {
                if (Directory.Exists(tempPacks)) Directory.Delete(tempPacks, true);
            }
        }

        [Test]
        public void AgentCommanderSession_EndToEndBidirectionalFlow_DispatchesIntentAndAcks()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            string logDir = Path.Combine(Path.GetTempPath(), "cnc_agent_e2e_" + Guid.NewGuid().ToString("N"));
            try
            {
                var fs = new PackFileSystem(packsRoot);
                var db = ContentDatabase.Load(fs);
                var map = MapPackageLoader.Load(fs, "skirmish_sandbox");
                var world = new SimulationWorld(db, map);
                var aiSeat = world.RegisterSeat(2, "faction_soviet", 2, isHuman: false, startingFunds: 500);
                var hammer = world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(40f, 0f, 40f));

                using var channel = new LoopbackTacticalChannel("DeepSeek_E2E");
                using var recorder = new MatchBlackboxRecorder(logDir, "e2e_test");
                using var session = new AgentCommanderSession(world, aiSeat, channel, recorder, heartbeatIntervalSec: 1.0f);

                session.SendMatchInit("e2e_test");
                Assert.AreEqual(1, channel.SentJsonlHistory.Count);
                Assert.IsTrue(channel.SentJsonlHistory[0].Contains("MATCH_INIT"));

                // AI sends one valid Move intent AND one unaffordable Produce intent (cost 1000 > funds 500).
                channel.EnqueueIncomingIntent(TacticalStreamEnvelope.Create(
                    seq: 1,
                    type: TacticalPacketType.TACTICAL_INTENT,
                    seatId: 2,
                    worldTick: 1,
                    matchTimeSec: 0.05f,
                    payload: new TacticalIntentPayload
                    {
                        ThoughtSummary = "Advance Hammer to center pass and attempt to queue another tank.",
                        Commands = new List<SeatCommand>
                        {
                            new SeatCommand { CommandId = "ai_1", SeatId = 2, Kind = SeatCommandKind.Move, EntityIds = new List<int> { hammer.EntityId }, SemanticZoneId = "center_pass" },
                            new SeatCommand { CommandId = "ai_2", SeatId = 2, Kind = SeatCommandKind.ProduceEntity, DefId = "unit_soviet_hammer_tank" }
                        }
                    }));

                world.Step(0.05f);
                session.StepAfterSimTick();

                Assert.AreEqual(2, session.CommandsDispatched);
                Assert.AreEqual(1, session.HeartbeatsSent);
                Assert.IsTrue(channel.SentJsonlHistory.Any(l => l.Contains("\"ai_1\"") && l.Contains("Ok")));
                Assert.IsTrue(channel.SentJsonlHistory.Any(l => l.Contains("\"ai_2\"") && l.Contains("InsufficientFunds")));
                Assert.GreaterOrEqual(recorder.RecordedCount, 4);
            }
            finally
            {
                if (Directory.Exists(logDir)) Directory.Delete(logDir, true);
            }
        }

        [UnityTest]
        public IEnumerator MapViewAssembler_BuildsChunkedTerrainWaterAndRoads_AndDisposesCleanly()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            using var scope = new DisposableScope("MapViewTest");
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var db = ContentDatabase.Load(fs, sink);
            var map = MapPackageLoader.Load(fs, "skirmish_sandbox", sink);
            var assets = new AssetProvider(fs, scope, sink);
            var pool = new MaterialPool(db, assets, scope, sink);

            var assembleTask = MapViewAssembler.AssembleAsync(map, db, assets, pool, null, scope);
            while (!assembleTask.IsCompleted)
            {
                yield return null;
            }
            Assert.IsFalse(assembleTask.IsFaulted, assembleTask.Exception?.ToString());
            var assembled = assembleTask.Result;

            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.IsNotNull(assembled.Root);
            Assert.AreEqual(16, assembled.TerrainChunkCount, "256x256 map with 64m chunks must build 4x4=16 terrain chunks.");
            Assert.AreEqual(1, assembled.RoadRibbonCount);
            Assert.IsNotNull(assembled.TerrainMaterial);
            Assert.IsNotNull(assembled.WaterMaterial);

            var rootRef = assembled.Root;
            scope.Dispose();
            Assert.IsTrue(rootRef == null, "Assembled map hierarchy must be 100% released when DisposableScope disposes.");
        }

        private static void WritePackFile(string root, string rel, string content)
        {
            string full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, content);
        }
    }
}
