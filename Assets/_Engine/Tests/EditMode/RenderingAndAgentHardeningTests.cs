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
    public sealed class RenderingAndAgentHardeningTests
    {
        [Test]
        public void FogOfWarOverlay_UploadsVisibilityTexture_AndClearsOnDispose()
        {
            using var scope = new DisposableScope("FogOverlayTest");
            var bounds = new MapBoundsSpec { WidthMeters = 64f, HeightMeters = 64f, HasWater = false };
            var terrain = new TerrainHeightGrid(16, 16, new ushort[256], bounds);
            var fog = new SeatFogOfWar(1, 16, 16);
            fog.RevealCircleCells(8, 8, 3);

            var overlay = new FogOfWarOverlay(fog, terrain, scope);
            overlay.SyncIfDirty();

            Assert.IsNotNull(overlay.FogTexture);
            Assert.AreEqual(1f, Shader.GetGlobalVector(CncShaderIds.GlobalFogOfWarParams).x, 1e-3f);

            scope.Dispose();
            Assert.AreEqual(0f, Shader.GetGlobalVector(CncShaderIds.GlobalFogOfWarParams).x, 1e-3f);
        }

        [Test]
        public void UnitRigDriver_RotatesTurretBoneIndependently_AndTogglesDamageSmoke()
        {
            using var scope = new DisposableScope("RigDriverTest");
            var root = new GameObject("TankRoot");
            scope.Track(root, UnityObjectReleaser.Release);

            var turret = new GameObject("Turret");
            turret.transform.SetParent(root.transform, false);
            var smoke = new GameObject("FX_Damage_01");
            smoke.transform.SetParent(root.transform, false);
            smoke.SetActive(false);

            var spec = new ModelSpec
            {
                Id = "test_tank_model",
                Sockets = new ModelSocketsSpec
                {
                    TurretYawBone = "Turret",
                    DamageSmoke = new List<string> { "FX_Damage_01" }
                }
            };

            var rig = root.AddComponent<UnitRigDriver>();
            rig.Bind(spec);

            // Body faces North (0 deg), Turret aims East (+90 deg), HP at 35% (<50% damaged).
            rig.ApplyVisualState(worldBodyYawDeg: 0f, worldTurretYawDeg: 90f, isMoving: true, recentlyFired: false, hpRatio01: 0.35f);

            Assert.AreEqual(90f, turret.transform.localEulerAngles.y, 0.5f);
            Assert.IsTrue(smoke.activeSelf, "Damage smoke socket must activate below 50% HP.");
            Assert.AreEqual("Move", rig.ActiveLogicalState);
        }

        [UnityTest]
        public IEnumerator ScatterPoolInstancer_GeneratesDeterministicInstances_InMapViewAssembler()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            using var scope = new DisposableScope("ScatterTest");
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
            var view = assembleTask.Result;
            Assert.IsNotNull(view.ScatterInstancer);
            Assert.Greater(view.ScatteredInstanceCount, 20, "alpine_boulders scatterPool must generate instanced props.");
        }

        [Test]
        public void AgentCommanderSession_LensRequest_ReturnsFogFairEntitiesAndTerrainInfo()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "skirmish_sandbox");
            var world = new SimulationWorld(db, map);

            world.RegisterSeat(1, "faction_allies", 1, true);
            var aiSeat = world.RegisterSeat(2, "faction_soviet", 2, false);

            // Allied tank hidden in unexplored SW corner (-76, -72); Soviet tank visible at center_pass (0, 0).
            var hiddenAllied = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-76f, 0f, -72f));
            var ownCenter = world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(0f, 0f, 0f));
            world.Step(0.05f);

            using var channel = new LoopbackTacticalChannel("LensTestAI");
            using var session = new AgentCommanderSession(world, aiSeat, channel);

            // Request LENS at unexplored SW base -> must NOT leak hiddenAllied!
            channel.EnqueueIncomingIntent(TacticalStreamEnvelope.Create(
                1, TacticalPacketType.LENS_REQUEST, 2, world.WorldTick, world.MatchTimeSec,
                new LensRequestPayload { ZoneId = "base_sw", RadiusMeters = 40f }));

            // Request LENS at scouted center_pass -> must include ownCenter!
            channel.EnqueueIncomingIntent(TacticalStreamEnvelope.Create(
                2, TacticalPacketType.LENS_REQUEST, 2, world.WorldTick, world.MatchTimeSec,
                new LensRequestPayload { ZoneId = "center_pass", RadiusMeters = 40f }));

            session.StepAfterSimTick();

            Assert.AreEqual(2, session.LensResponsesSent);
            var responses = channel.SentJsonlHistory
                .Select(TacticalJsonlCodec.DeserializeLine)
                .Where(e => e.Type == TacticalPacketType.LENS_RESPONSE)
                .Select(e => e.ReadPayload<LensResponsePayload>())
                .ToList();

            Assert.AreEqual(0, responses[0].EntitiesInLens.Count(e => e.EntityId == hiddenAllied.EntityId),
                "LENS_RESPONSE must never leak unexplored enemy units.");
            Assert.AreEqual(1, responses[1].EntitiesInLens.Count(e => e.EntityId == ownCenter.EntityId));
        }

        [Test]
        public void SimulationWorld_ReloadDatabase_HotReloadsEntityStatsPreservingHpRatio()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "skirmish_sandbox");
            var world = new SimulationWorld(db, map);
            world.RegisterSeat(1, "faction_allies", 1, true);

            var tank = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(0f, 0f, 0f));
            tank.Hp = tank.MaxHp * 0.5f; // 50% HP

            world.ReloadDatabase(db);
            Assert.AreEqual(tank.MaxHp * 0.5f, tank.Hp, 1e-3f);
        }

        [Test]
        public void ContentPacksSchemas_AllThirteenStandardJsonSchemasExist()
        {
            string schemasDir = Path.Combine(ContentPacksPathResolver.ResolveDefaultRoot(), "_schemas");
            string[] expected =
            {
                "style.schema.json", "material.schema.json", "model.schema.json", "biome.schema.json",
                "map.schema.json", "entity.schema.json", "weapon.schema.json", "fx.schema.json",
                "audio.schema.json", "global_rules.schema.json", "uitheme.schema.json",
                "faction.schema.json", "house_colors.schema.json"
            };

            foreach (string file in expected)
            {
                Assert.IsTrue(File.Exists(Path.Combine(schemasDir, file)), $"Missing JSON Schema: {file}");
            }
        }

        [Test]
        public void SchemaValidator_FlagsUnknownFieldsInsideArrayElements()
        {
            var sink = new DiagnosticSink();
            var doc = Newtonsoft.Json.Linq.JObject.Parse(@"{
              ""schemaVersion"": 1,
              ""id"": ""biome_array_typo"",
              ""terrainLayers"": [
                { ""channel"": ""R"", ""matrialId_typo"": ""terrain_snow_alpine"" }
              ]
            }");

            var parsed = SchemaValidator.ValidateAndDeserialize<BiomeSpec>(doc, "biome_array_typo.json", sink);
            Assert.IsNotNull(parsed);
            Assert.IsTrue(sink.Snapshot().Any(d => d.Code == CncErrorCodes.UnknownJsonField && d.Message.Contains("matrialId_typo")),
                "SchemaValidator must flag misspelled keys inside array elements.");
        }
    }
}
