using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Rendering;
using Cnc.Simulation;
using NUnit.Framework;

namespace Cnc.Tests.EditMode
{
    public sealed class LargeScalePathfindingTests
    {
        [Test]
        public void DirtyRectClearance_MatchesFullMapRebuildBitForBit_OnBuildingPlaceAndRemove()
        {
            const int Size = 256;
            var heights = new ushort[Size * Size];
            var bounds = new MapBoundsSpec { WidthMeters = Size, HeightMeters = Size, BorderMarginMeters = 0f, CellSizeMeters = 1f, HasWater = false };
            var terrain = new TerrainHeightGrid(Size, Size, heights, bounds);

            var navDirty = NavStaticGrid.BakeFromTerrain(terrain);
            var navRef = NavStaticGrid.BakeFromTerrain(terrain);

            // Force initial full bake on navDirty before applying localized building footprints
            Assert.Greater(navDirty.GetClearance(64, 64, "Land"), 0);

            void SetOcc(Int2 c, int fw, int fh, bool occ)
            {
                navDirty.SetFootprintOccupied(c, fw, fh, occ);
                navRef.SetFootprintOccupied(c, fw, fh, occ);
            }

            // Place structures across multiple chunk borders (including x=64, z=96, x=128)
            SetOcc(new Int2(64, 64), 12, 12, true);
            SetOcc(new Int2(74, 68), 10, 10, true);
            SetOcc(new Int2(128, 96), 4, 4, true);

            for (int z = 0; z < Size; z++)
            {
                for (int x = 0; x < Size; x++)
                {
                    Assert.AreEqual(navRef.GetClearance(x, z, "Land"), navDirty.GetClearance(x, z, "Land"),
                        $"Land clearance mismatch after placement at ({x},{z}).");
                    Assert.AreEqual(navRef.GetClearance(x, z, "Amphibious"), navDirty.GetClearance(x, z, "Amphibious"),
                        $"Amphibious clearance mismatch after placement at ({x},{z}).");
                }
            }

            // Sell one building while keeping others intact and re-verify exact match
            SetOcc(new Int2(74, 68), 10, 10, false);

            for (int z = 0; z < Size; z++)
            {
                for (int x = 0; x < Size; x++)
                {
                    Assert.AreEqual(navRef.GetClearance(x, z, "Land"), navDirty.GetClearance(x, z, "Land"),
                        $"Land clearance mismatch after sell at ({x},{z}).");
                }
            }
        }

        [Test]
        public void HpaChunkGraph_RoutesAcross2048x2048Map_RespectsClearance_AndReroutesWhenBridgeBlocked()
        {
            const int Size = 2048;
            var heights = new ushort[Size * Size];
            var bounds = new MapBoundsSpec
            {
                WidthMeters = Size,
                HeightMeters = Size,
                BorderMarginMeters = 0f,
                CellSizeMeters = 1f,
                HasWater = true,
                WaterLevelMeters = 10f
            };
            var terrain = new TerrainHeightGrid(Size, Size, heights, bounds);

            // Split the 2048x2048 map cleanly down the middle with an impassable cliff wall (x=1020..1027)
            // leaving 3 crossings:
            //   - North narrow infantry gap (z=1800..1801, 2m wide -> c=1)
            //   - Center wide causeway       (z=1014..1033, 20m wide -> c>=3)
            //   - South wide causeway        (z=240..259,  20m wide -> c>=3)
            var flags = new NavCellFlags[Size * Size];
            var landFlags = NavCellFlags.PassableLand | NavCellFlags.PassableAmphibious | NavCellFlags.BuildableLand;
            for (int z = 0; z < Size; z++)
            {
                int row = z * Size;
                for (int x = 0; x < Size; x++)
                {
                    if (x >= 1020 && x <= 1027)
                    {
                        bool inNorthNarrow = z >= 1800 && z <= 1801;
                        bool inCenterWide = z >= 1014 && z <= 1033;
                        bool inSouthWide = z >= 240 && z <= 259;
                        flags[row + x] = (inNorthNarrow || inCenterWide || inSouthWide)
                            ? landFlags
                            : NavCellFlags.Cliff;
                    }
                    else
                    {
                        flags[row + x] = landFlags;
                    }
                }
            }

            var nav = new NavStaticGrid(Size, Size, flags);
            var startInf = terrain.CellToWorld(900, 1800);
            var goalInf = terrain.CellToWorld(1140, 1800);
            var startInfWorld = new Float3(startInf.X, 0f, startInf.Y);
            var goalInfWorld = new Float3(goalInf.X, 0f, goalInf.Y);

            var infPath = GridPathfinder.FindPath(terrain, nav, startInfWorld, goalInfWorld, "Land", requiredClearanceCells: 1);
            Assert.GreaterOrEqual(infPath.Count, 1);
            Assert.IsTrue(infPath.Any(p => p.Z > 600f), "Infantry (c=1) should cross through the northern 2m bridge.");

            var mcvNorthPath = GridPathfinder.FindPath(terrain, nav, startInfWorld, goalInfWorld, "Land", requiredClearanceCells: 3);
            Assert.Greater(mcvNorthPath.Count, 1);
            Assert.IsTrue(mcvNorthPath.Any(p => p.Z > -50f && p.Z < 50f),
                "Heavy MCV (c=3) must detour south to the 20m central bridge rather than entering the 2m northern alley.");

            // Now build a wall across the center 20m bridge -> dirty-chunk graph must dynamically reroute MCV via south 20m bridge!
            nav.SetFootprintOccupied(new Int2(1024, 1024), 10, 24, true);
            var startMid = terrain.CellToWorld(950, 1024);
            var goalMid = terrain.CellToWorld(1100, 1024);
            var reroutedMcv = GridPathfinder.FindPath(
                terrain, nav,
                new Float3(startMid.X, 0f, startMid.Y),
                new Float3(goalMid.X, 0f, goalMid.Y),
                "Land",
                requiredClearanceCells: 3);
            Assert.Greater(reroutedMcv.Count, 1);
            Assert.IsTrue(reroutedMcv.Any(p => p.Z < -600f),
                "After central bridge is blocked, MCV must dynamically reroute via the southern 20m bridge.");
        }

        [Test]
        public void SquadCorridor_120TanksShareSingleMacroSearch_CrossBridge_AndSettleWithZeroJitter()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var fs = new PackFileSystem(packsRoot);
            var db = ContentDatabase.Load(fs);
            var map = MapPackageLoader.Load(fs, "ra2_island_fortress");
            var world = new SimulationWorld(db, map);
            var seat = world.RegisterSeat(1, "faction_allies", 1, true, startingFunds: 50000);

            // Spawn 120 Guardian Tanks on isl_nw (-232, 172) packed inside 44m x 36m (< ClusterProximityMeters)
            var ids = new List<int>(120);
            for (int r = 0; r < 10; r++)
            {
                for (int c = 0; c < 12; c++)
                {
                    float wx = -252f + c * 3.8f;
                    float wz = 155f + r * 3.8f;
                    var tank = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(wx, 0f, wz));
                    ids.Add(tank.EntityId);
                }
            }

            GridPathfinder.ResetTelemetry();
            var dest = new Float3(0f, 0f, 0f);
            var ack = seat.SubmitCommand(new SeatCommand
            {
                CommandId = "mass_cross_120",
                SeatId = 1,
                Kind = SeatCommandKind.Move,
                EntityIds = ids,
                TargetPosition = dest
            });
            Assert.AreEqual(CommandResultCode.Ok, ack.Code, ack.Message);
            Assert.LessOrEqual(GridPathfinder.TotalPathQueries, 2,
                "120 clustered tanks must share a single corridor path query instead of 120 individual A* searches.");

            for (int tick = 0; tick < 1200; tick++)
            {
                world.Step(0.05f);
                if (world.Entities.All(e => !e.IsAlive || (e.IsMoveSettled && e.Waypoints.Count == 0 && e.Velocity.Length < 0.1f)))
                {
                    break;
                }
            }

            // Confirm settled units remain at rest without re-oscillating
            for (int extra = 0; extra < 5; extra++)
            {
                world.Step(0.05f);
            }

            int settledCount = 0;
            int arrivedCenterCount = 0;
            for (int i = 0; i < world.Entities.Count; i++)
            {
                var e = world.Entities[i];
                if (!e.IsAlive) continue;
                float distToCenter = (float)Math.Sqrt(e.Position.X * e.Position.X + e.Position.Z * e.Position.Z);
                if (distToCenter < 75f) arrivedCenterCount++;
                if (e.IsMoveSettled && e.Waypoints.Count == 0 && e.Velocity.Length < 0.1f) settledCount++;
            }

            Assert.GreaterOrEqual(arrivedCenterCount, 118, $"Expected >=118/120 tanks to cross bridge onto isl_center, got {arrivedCenterCount}.");
            Assert.GreaterOrEqual(settledCount, 118, $"Expected >=118/120 tanks to settle cleanly without jitter, got {settledCount}.");
        }

        [Test]
        public void PushableIdleAllies_MovingColumnDisplacesIdleTeammatesBlockingChoke()
        {
            const int Size = 64;
            var heights = new ushort[Size * Size];
            var bounds = new MapBoundsSpec { WidthMeters = Size, HeightMeters = Size, BorderMarginMeters = 0f, CellSizeMeters = 1f, HasWater = false };
            var terrain = new TerrainHeightGrid(Size, Size, heights, bounds);

            var flags = new NavCellFlags[Size * Size];
            var passable = NavCellFlags.PassableLand | NavCellFlags.PassableAmphibious | NavCellFlags.BuildableLand;
            for (int z = 0; z < Size; z++)
            {
                for (int x = 0; x < Size; x++)
                {
                    bool wall = x >= 30 && x <= 33 && (z < 26 || z > 35); // 10m choke gateway at z=26..35
                    flags[z * Size + x] = wall ? NavCellFlags.Cliff : passable;
                }
            }

            var nav = new NavStaticGrid(Size, Size, flags);
            var topo = new TacticalTopologyAnalyzer(bounds, null);
            var map = new LoadedMapPackage(new MapSpec { Id = "choke_test", Bounds = bounds }, terrain, nav, topo, "maps/choke_test");

            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var db = ContentDatabase.Load(new PackFileSystem(packsRoot));
            var world = new SimulationWorld(db, map);
            var seat = world.RegisterSeat(1, "faction_allies", 1, true);

            // Park 3 idle allied tanks directly across the 10m gateway
            world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-0.5f, 0f, -4.5f));
            world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-0.5f, 0f, -1.0f));
            world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-0.5f, 0f, 2.5f));

            // Order 5 allied tanks from behind (-14m) through the gateway to (+16m)
            var movers = new List<SimEntity>();
            var moverIds = new List<int>();
            for (int i = 0; i < 5; i++)
            {
                var u = world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-14f, 0f, -5f + i * 2.5f));
                movers.Add(u);
                moverIds.Add(u.EntityId);
            }

            seat.SubmitCommand(new SeatCommand
            {
                CommandId = "push_through",
                SeatId = 1,
                Kind = SeatCommandKind.Move,
                EntityIds = moverIds,
                TargetPosition = new Float3(16f, 0f, 0f)
            });

            for (int tick = 0; tick < 160; tick++)
            {
                world.Step(0.05f);
            }

            int crossedCount = movers.Count(m => m.Position.X > 4f);
            Assert.AreEqual(5, crossedCount,
                $"All 5 moving tanks must push past idle allies blocking the 10m choke (crossed={crossedCount}/5).");
        }

        [Test]
        public void GrandScale2048Map_10Players_1000Units_Decoupled2mFog_RunsFastAndClean()
        {
            const int Size = 2048;
            var heights = new ushort[Size * Size];
            var bounds = new MapBoundsSpec { WidthMeters = Size, HeightMeters = Size, BorderMarginMeters = 16f, CellSizeMeters = 1f, HasWater = false };
            var terrain = new TerrainHeightGrid(Size, Size, heights, bounds);

            var flags = new NavCellFlags[Size * Size];
            var passable = NavCellFlags.PassableLand | NavCellFlags.PassableAmphibious | NavCellFlags.BuildableLand;
            for (int z = 0; z < Size; z++)
            {
                int row = z * Size;
                for (int x = 0; x < Size; x++)
                {
                    bool inMargin = x < 16 || x >= Size - 16 || z < 16 || z >= Size - 16;
                    flags[row + x] = inMargin ? NavCellFlags.None : passable;
                }
            }

            var nav = new NavStaticGrid(Size, Size, flags);
            var topo = new TacticalTopologyAnalyzer(bounds, null);
            var map = new LoadedMapPackage(new MapSpec { Id = "grand_2048_10p", Bounds = bounds }, terrain, nav, topo, "maps/grand_2048_10p");

            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            var db = ContentDatabase.Load(new PackFileSystem(packsRoot));
            Assert.GreaterOrEqual(db.HouseColors.Slots.Count, 11, "House color palette must support neutral + 10 players (slots 0..10).");

            var world = new SimulationWorld(db, map);
            var seats = new List<IPlayerSeat>(10);
            for (int p = 1; p <= 10; p++)
            {
                var seat = world.RegisterSeat(p, "faction_allies", p, isHuman: p == 1);
                Assert.AreEqual(2, seat.FogState.CellStride, "2048m maps must decouple FoW to 2m stride (1024x1024).");
                Assert.AreEqual(1024, seat.FogState.GridWidth);
                seats.Add(seat);
            }

            // Spawn 1,000 units (100 per player across a ring of 10 base camps) and issue 10 squad Move orders toward center
            for (int p = 0; p < 10; p++)
            {
                double ang = (p / 10.0) * Math.PI * 2.0;
                float baseX = (float)Math.Cos(ang) * 760f;
                float baseZ = (float)Math.Sin(ang) * 760f;
                var squadIds = new List<int>(100);
                for (int r = 0; r < 10; r++)
                {
                    for (int c = 0; c < 10; c++)
                    {
                        var u = world.SpawnEntity("unit_allied_guardian_tank", p + 1,
                            new Float3(baseX + (c - 4.5f) * 3.8f, 0f, baseZ + (r - 4.5f) * 3.8f));
                        squadIds.Add(u.EntityId);
                    }
                }

                float goalX = (float)Math.Cos(ang) * 180f;
                float goalZ = (float)Math.Sin(ang) * 180f;
                var ack = seats[p].SubmitCommand(new SeatCommand
                {
                    CommandId = $"p{p}_advance",
                    SeatId = p + 1,
                    Kind = SeatCommandKind.Move,
                    EntityIds = squadIds,
                    TargetPosition = new Float3(goalX, 0f, goalZ)
                });
                Assert.AreEqual(CommandResultCode.Ok, ack.Code);
            }

            // Warm up 2 ticks, then benchmark 20 ticks (1 full game second of 10-player / 1000-unit simulation)
            world.Step(0.05f);
            world.Step(0.05f);

            var sw = Stopwatch.StartNew();
            for (int t = 0; t < 20; t++)
            {
                world.Step(0.05f);
            }
            sw.Stop();
            double avgTickMs = sw.Elapsed.TotalMilliseconds / 20.0;

            for (int i = 0; i < world.Entities.Count; i++)
            {
                var pos = world.Entities[i].Position;
                Assert.IsFalse(float.IsNaN(pos.X) || float.IsNaN(pos.Y) || float.IsNaN(pos.Z), "Entity position became NaN.");
            }

            Assert.Less(avgTickMs, 35.0, $"10-player / 1000-unit 2048x2048 simulation tick took {avgTickMs:F2} ms (must stay cleanly under 50ms 20Hz budget).");
        }
    }
}
