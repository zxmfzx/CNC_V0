using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cnc.AgentBridge;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Rendering;
using Cnc.Simulation;
using NUnit.Framework;

namespace Cnc.Tests.EditMode
{
    public sealed class MapAndSimulationContractTests
    {
        [Test]
        public void TerrainHeightGrid_InterpolatesBilinear_AndClassifiesThreeWaterDepthTiers()
        {
            // 4x4 grid over 40x40m, elevation 0..20m, sea level at 10m.
            // Row z=0: 0m (depth 10m -> DeepNaval)
            // Row z=1: 9.0m (depth 1.0m -> AmphibiousShore)
            // Row z=2: 9.7m (depth 0.3m -> FordWading)
            // Row z=3: 15.0m (depth 0m -> DryLand)
            var heights = new ushort[16];
            float[] rowMeters = { 0f, 9.0f, 9.7f, 15.0f };
            for (int z = 0; z < 4; z++)
            {
                ushort encoded = (ushort)Math.Round((rowMeters[z] / 20f) * 65535f);
                for (int x = 0; x < 4; x++)
                {
                    heights[z * 4 + x] = encoded;
                }
            }

            var bounds = new MapBoundsSpec
            {
                WidthMeters = 40f,
                HeightMeters = 40f,
                BorderMarginMeters = 2f,
                MinElevationMeters = 0f,
                MaxElevationMeters = 20f,
                WaterLevelMeters = 10f,
                HasWater = true,
                FordMaxDepthMeters = 0.6f,
                MinNavalDraftMeters = 2.0f
            };

            var grid = new TerrainHeightGrid(4, 4, heights, bounds);
            Assert.AreEqual(0f, grid.SampleHeight(0f, -20f), 0.05f);
            Assert.AreEqual(15f, grid.SampleHeight(0f, 20f), 0.05f);
            Assert.AreEqual(WaterDepthZone.DeepNaval, grid.ClassifyWaterZone(0f, -18f));
            Assert.AreEqual(WaterDepthZone.AmphibiousShore, grid.ClassifyWaterZone(0f, -6.66f));
            Assert.AreEqual(WaterDepthZone.FordWading, grid.ClassifyWaterZone(0f, 6.66f));
            Assert.AreEqual(WaterDepthZone.DryLand, grid.ClassifyWaterZone(0f, 18f));
        }

        [Test]
        public void CombatRuleLookup_TerrainHazardReusesDamageArmorMatrix()
        {
            var rules = new GlobalRulesSpec
            {
                DamageArmorMatrix = new Dictionary<string, Dictionary<string, float>>
                {
                    ["Radiation"] = new Dictionary<string, float>
                    {
                        ["Infantry"] = 1.0f,
                        ["HeavyArmor"] = 0.0f
                    }
                },
                SurfaceRules = new List<SurfaceRuleSpec>
                {
                    new SurfaceRuleSpec
                    {
                        SurfaceTag = "RadiationZone",
                        HazardDps = 20f,
                        HazardDamageType = "Radiation"
                    }
                }
            };

            var lookup = new CombatRuleLookup(rules);
            Assert.AreEqual(10f, lookup.ComputeTerrainHazardDamage("RadiationZone", "Infantry", 0.5f), 1e-4f);
            Assert.AreEqual(0f, lookup.ComputeTerrainHazardDamage("RadiationZone", "HeavyArmor", 0.5f), 1e-4f);
        }

        [Test]
        public void FogOfWarFilter_EnforcesStrictInformationFairness_AndStaleStructureGhosts()
        {
            var heights = new ushort[16 * 16];
            var bounds = new MapBoundsSpec { WidthMeters = 160f, HeightMeters = 160f, HasWater = false };
            var terrain = new TerrainHeightGrid(16, 16, heights, bounds);

            var fog = new SeatFogOfWar(seatId: 1, gridWidth: 16, gridHeight: 16);
            // Seat 1 has vision only around (-50, -50).
            var ownCell = terrain.WorldToCell(-50f, -50f);
            fog.RevealCircleCells(ownCell.X, ownCell.Y, 3);

            var enemyStructureCell = terrain.WorldToCell(40f, 40f);
            // First tick at t=10s: seat 1 scouts enemy base at (40, 40).
            fog.RevealCircleCells(enemyStructureCell.X, enemyStructureCell.Y, 2);

            var entitiesT10 = new List<SimEntitySnapshot>
            {
                new SimEntitySnapshot { EntityId = 1, DefId = "tank", OwnerSeatId = 1, IsStructure = false, Position = new Float3(-50f, 0f, -50f), Hp = 400, MaxHp = 400 },
                new SimEntitySnapshot { EntityId = 2, DefId = "enemy_tank_unexplored", OwnerSeatId = 2, IsStructure = false, Position = new Float3(70f, 0f, -70f), Hp = 400, MaxHp = 400 },
                new SimEntitySnapshot { EntityId = 3, DefId = "enemy_factory", OwnerSeatId = 2, IsStructure = true, Position = new Float3(40f, 0f, 40f), Hp = 1000, MaxHp = 1000 },
                new SimEntitySnapshot { EntityId = 4, DefId = "enemy_tank_near_base", OwnerSeatId = 2, IsStructure = false, Position = new Float3(42f, 0f, 42f), Hp = 300, MaxHp = 300 }
            };

            var obs10 = FogOfWarFilter.FilterEntitiesForSeat(fog, terrain, entitiesT10, currentTimeSec: 10f);
            Assert.IsTrue(obs10.Any(e => e.EntityId == 1));
            Assert.IsFalse(obs10.Any(e => e.EntityId == 2), "Unexplored enemy tank must never leak.");
            Assert.IsTrue(obs10.Any(e => e.EntityId == 3 && !e.IsStaleGhost));
            Assert.IsTrue(obs10.Any(e => e.EntityId == 4 && !e.IsStaleGhost));

            // Next tick at t=25s: scout leaves enemy base (cell becomes Explored shadow).
            // Enemy structure gets damaged to 500 HP in shadow; enemy mobile unit stays in shadow.
            fog.BeginVisionRefresh();
            fog.RevealCircleCells(ownCell.X, ownCell.Y, 3);

            var entitiesT25 = new List<SimEntitySnapshot>
            {
                entitiesT10[0],
                entitiesT10[1],
                new SimEntitySnapshot { EntityId = 3, DefId = "enemy_factory", OwnerSeatId = 2, IsStructure = true, Position = new Float3(40f, 0f, 40f), Hp = 500, MaxHp = 1000 },
                entitiesT10[3]
            };

            var obs25 = FogOfWarFilter.FilterEntitiesForSeat(fog, terrain, entitiesT25, currentTimeSec: 25f);
            Assert.IsFalse(obs25.Any(e => e.EntityId == 4), "Enemy mobile unit in Explored shadow must not leak.");
            var ghost = obs25.FirstOrDefault(e => e.EntityId == 3);
            Assert.IsNotNull(ghost, "Previously scouted structure should remain as stale ghost in Explored shadow.");
            Assert.IsTrue(ghost.IsStaleGhost);
            Assert.AreEqual(15f, ghost.StaleSec, 1e-3f);
            Assert.AreEqual(1000f, ghost.Hp, 1e-3f, "Stale ghost must NOT leak live HP changes in fog.");
        }

        [Test]
        public void SemanticPlacementSolver_FindsLegalNonBlockingCell()
        {
            var heights = new ushort[16 * 16];
            var bounds = new MapBoundsSpec { WidthMeters = 160f, HeightMeters = 160f, BorderMarginMeters = 10f, HasWater = false };
            var terrain = new TerrainHeightGrid(16, 16, heights, bounds);
            var nav = NavStaticGrid.BakeFromTerrain(terrain);
            // Block exact center cell of zone to force ring search.
            var center = terrain.WorldToCell(0f, 0f);
            nav.SetFlags(center.X, center.Y, NavCellFlags.PassableLand | NavCellFlags.Ramp);

            var topo = new TacticalTopologyAnalyzer(bounds, new TacticalTopologySpec
            {
                SectorGrid = "8x8",
                NamedZones = new List<TacticalZoneSpec>
                {
                    new TacticalZoneSpec { Id = "exp_south", Label = "South Expansion", CenterXZ = new[] { 0f, 0f }, Radius = 25f }
                }
            });

            bool solved = TacticalReflexExecutor.TrySolveSemanticPlacement(
                terrain, nav, topo, "exp_south", footprintW: 2, footprintH: 2, onWater: false, maxSearchRadiusCells: 5, out var worldPos);

            Assert.IsTrue(solved);
            var placedCell = terrain.WorldToCell(worldPos.X, worldPos.Z);
            Assert.IsTrue(nav.CanPlaceFootprint(placedCell, 2, 2, onWater: false));
        }

        [Test]
        public void ClearancePathfinder_RoutesInfantryThrough2mAlley_WhileHeavyMcvDetoursViaWideRoad()
        {
            // 64m x 64m 1m-cell arena split horizontally by a cliff wall at x=30..33.
            // North gap (z=50..51) is a 2m narrow alley (clearance=1).
            // South gap (z=10..15) is a 6m wide road (clearance=3 at center z=12..13).
            var heights = new ushort[64 * 64];
            var bounds = new MapBoundsSpec
            {
                WidthMeters = 64f,
                HeightMeters = 64f,
                BorderMarginMeters = 0f,
                CellSizeMeters = 1.0f,
                HasWater = false
            };
            var terrain = new TerrainHeightGrid(64, 64, heights, bounds);
            var nav = NavStaticGrid.BakeFromTerrain(terrain);

            for (int z = 0; z < 64; z++)
            {
                bool inNarrowAlley = z >= 50 && z <= 51; // 2 cells wide
                bool inWideRoad = z >= 10 && z <= 15;    // 6 cells wide
                if (inNarrowAlley || inWideRoad) continue;
                for (int x = 30; x <= 33; x++)
                {
                    nav.SetFlags(x, z, NavCellFlags.Cliff | NavCellFlags.VisionBlocker);
                }
            }

            var start = new Float3(-16f, 0f, 18f); // cell (16, 50) -> aligned right at 2m alley
            var goal = new Float3(16f, 0f, 18f);   // cell (48, 50)

            int infClear = NavStaticGrid.ComputeUnitClearanceCells(0.8f, 1.0f);
            int mcvClear = NavStaticGrid.ComputeUnitClearanceCells(2.8f, 1.0f);
            Assert.AreEqual(1, infClear);
            Assert.AreEqual(3, mcvClear);

            var infPath = GridPathfinder.FindPath(terrain, nav, start, goal, "Land", 8192, infClear);
            Assert.GreaterOrEqual(infPath.Count, 1);
            Assert.IsTrue(infPath.All(p => p.Z > 12f), "Infantry should take the direct 2m narrow alley without detouring south.");
            var infEnd = infPath[infPath.Count - 1];
            Assert.Less(Math.Abs(infEnd.X - goal.X) + Math.Abs(infEnd.Z - goal.Z), 2.5f);

            var mcvPath = GridPathfinder.FindPath(terrain, nav, start, goal, "Land", 16384, mcvClear);
            Assert.GreaterOrEqual(mcvPath.Count, 2);
            Assert.IsTrue(mcvPath.Any(p => p.Z < -14f), "Heavy MCV (clearance=3) must automatically detour via the 6m wide southern road.");
            var mcvEnd = mcvPath[mcvPath.Count - 1];
            Assert.Less(Math.Abs(mcvEnd.X - goal.X) + Math.Abs(mcvEnd.Z - goal.Z), 2.5f);
        }

        [Test]
        public void TacticalStreamProtocol_SerializesJsonlAndRecordsBlackbox()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "cnc_blackbox_" + Guid.NewGuid().ToString("N"));
            try
            {
                using var channel = new LoopbackTacticalChannel("DeepSeek_Test");
                using var recorder = new MatchBlackboxRecorder(tempDir, "unit_test_match");

                var initEnv = TacticalStreamEnvelope.Create(
                    seq: 1,
                    type: TacticalPacketType.MATCH_INIT,
                    seatId: 2,
                    worldTick: 0,
                    matchTimeSec: 0f,
                    payload: new MatchInitPayload { MatchId = "unit_test_match", SeatId = 2, FactionId = "faction_soviet", MapId = "snow_plow" });

                channel.SendPerception(initEnv);
                recorder.Record(initEnv);

                var intentEnv = TacticalStreamEnvelope.Create(
                    seq: 2,
                    type: TacticalPacketType.TACTICAL_INTENT,
                    seatId: 2,
                    worldTick: 40,
                    matchTimeSec: 2.0f,
                    payload: new TacticalIntentPayload
                    {
                        ThoughtSummary = "Build refinery at south expansion and scout center pass.",
                        Commands = new List<SeatCommand>
                        {
                            new SeatCommand { CommandId = "cmd_1", SeatId = 2, Kind = SeatCommandKind.PlaceStructure, DefId = "soviet_refinery", SemanticZoneId = "exp_south" }
                        }
                    });

                channel.EnqueueIncomingIntent(intentEnv);
                Assert.IsTrue(channel.TryDequeueIntent(out var dequeued));
                recorder.Record(dequeued);

                string line = TacticalJsonlCodec.SerializeLine(dequeued);
                Assert.IsFalse(line.Contains("\n"), "JSONL wire format must be single-line.");
                var roundTrip = TacticalJsonlCodec.DeserializeLine(line);
                var parsedIntent = roundTrip.ReadPayload<TacticalIntentPayload>();
                Assert.AreEqual(TacticalPacketType.TACTICAL_INTENT, roundTrip.Type);
                Assert.AreEqual("exp_south", parsedIntent.Commands[0].SemanticZoneId);
                Assert.AreEqual(2, recorder.RecordedCount);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Test]
        public void HarborThemePlugins_AreOrthogonalCompleteAndDeterministicallySolvable()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var db = ContentDatabase.Load(fs, sink);
            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.IsFalse(sink.HasWarnings, string.Join("\n", sink.Snapshot()));

            var map = MapPackageLoader.Load(fs, "ra2_island_fortress", sink);
            Assert.IsNotNull(map);

            string[] harborThemes =
            {
                "biome_ra2_archipelago",
                "biome_ra2_arctic_harbor",
                "biome_ra2_urban_harbor"
            };

            foreach (string biomeId in harborThemes)
            {
                Assert.IsTrue(db.Biomes.TryGetById(biomeId, out var biome), $"Missing harbor theme plugin '{biomeId}'.");
                Assert.IsFalse(string.IsNullOrEmpty(biome.DefaultStyleId), $"Theme '{biomeId}' must declare defaultStyleId.");
                Assert.IsTrue(db.Styles.ContainsId(biome.DefaultStyleId), $"Theme '{biomeId}' defaultStyleId '{biome.DefaultStyleId}' not found.");
                Assert.IsNotNull(biome.TerrainLayers);
                Assert.AreEqual(4, biome.TerrainLayers.Count, $"Theme '{biomeId}' must define all 4 R/G/B/A terrain layers.");
                foreach (var layer in biome.TerrainLayers)
                {
                    Assert.IsTrue(db.Materials.ContainsId(layer.MaterialId), $"Theme '{biomeId}' layer '{layer.Channel}' missing material '{layer.MaterialId}'.");
                }
                Assert.IsNotNull(biome.Cliff);
                Assert.IsTrue(db.Materials.ContainsId(biome.Cliff.MaterialId), $"Theme '{biomeId}' missing cliff material '{biome.Cliff.MaterialId}'.");

                Assert.IsNotNull(biome.HardscapeKit, $"Theme '{biomeId}' must define hardscapeKit for seawalls & destructible bridges.");
                string[] kitModels =
                {
                    biome.HardscapeKit.SeawallStraightModelId,
                    biome.HardscapeKit.SeawallCornerModelId,
                    biome.HardscapeKit.BridgeDeckModelId,
                    biome.HardscapeKit.BridgeDestroyedModelId,
                    biome.HardscapeKit.BridgeTJunctionModelId,
                    biome.HardscapeKit.BridgeCrossModelId,
                    biome.HardscapeKit.PromenadeLampModelId,
                    biome.HardscapeKit.BuildingPadModelId
                };
                foreach (string mid in kitModels)
                {
                    Assert.IsFalse(string.IsNullOrEmpty(mid), $"Theme '{biomeId}' has an empty hardscapeKit model slot.");
                    Assert.IsTrue(db.Models.ContainsId(mid), $"Theme '{biomeId}' hardscapeKit model '{mid}' not found.");
                }

                // Applying any theme plugin onto the same terrain must deterministically solve Tier-2 blockers & Tier-3 clutter
                var solvedA = EnvironmentLayoutSolver.SolveBiomeScatter(biome, map);
                var solvedB = EnvironmentLayoutSolver.SolveBiomeScatter(biome, map);
                Assert.AreEqual(solvedA.Count, solvedB.Count, $"Theme '{biomeId}' scatter placement must be 100% deterministic.");
                Assert.Greater(solvedA.Count(p => p.Tier == EnvPropLayerTier.SoftBlocker), 10, $"Theme '{biomeId}' must produce SoftBlocker trees.");
                Assert.Greater(solvedA.Count(p => p.Tier == EnvPropLayerTier.VisualTopple), 10, $"Theme '{biomeId}' must produce VisualTopple bushes/hedges.");
                foreach (var pool in biome.ScatterPools)
                {
                    foreach (string mid in pool.ModelIds)
                    {
                        Assert.IsTrue(db.Models.ContainsId(mid), $"Theme '{biomeId}' pool '{pool.Id}' missing model '{mid}'.");
                    }
                    if (!string.IsNullOrEmpty(pool.StumpModelId))
                    {
                        Assert.IsTrue(db.Models.ContainsId(pool.StumpModelId), $"Theme '{biomeId}' pool '{pool.Id}' missing stump '{pool.StumpModelId}'.");
                    }
                }
            }
        }
    }
}
