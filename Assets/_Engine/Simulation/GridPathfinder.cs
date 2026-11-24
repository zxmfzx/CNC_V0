using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    /// <summary>
    /// Bounded 8-directional A* grid pathfinder operating on NavStaticGrid.
    /// Supports Land, Naval, Amphibious, and Air (direct flight) movement domains.
    /// </summary>
    public static class GridPathfinder
    {
        private static readonly int[] Dx = { 1, -1, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] Dz = { 0, 0, 1, -1, 1, -1, 1, -1 };
        private static readonly float[] StepCost = { 1f, 1f, 1f, 1f, 1.4142135f, 1.4142135f, 1.4142135f, 1.4142135f };

        public static List<Float3> FindPath(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            Float3 startWorld,
            Float3 goalWorld,
            string domain,
            int maxVisitedNodes = 2048)
        {
            var result = new List<Float3>();
            if (terrain == null || nav == null)
            {
                result.Add(goalWorld);
                return result;
            }

            if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(goalWorld);
                return result;
            }

            Int2 start = terrain.WorldToCell(startWorld.X, startWorld.Z);
            Int2 goal = terrain.WorldToCell(goalWorld.X, goalWorld.Z);

            if (start.Equals(goal))
            {
                result.Add(new Float3(goalWorld.X, terrain.SampleHeight(goalWorld.X, goalWorld.Z), goalWorld.Z));
                return result;
            }

            int width = nav.Width;
            int height = nav.Height;
            int total = width * height;
            int startIdx = start.Y * width + start.X;
            int goalIdx = goal.Y * width + goal.X;

            var gScore = new Dictionary<int, float>(256) { [startIdx] = 0f };
            var cameFrom = new Dictionary<int, int>(256);
            var closed = new HashSet<int>();
            var open = new List<(int Idx, float F)>(128) { (startIdx, Heuristic(start.X, start.Y, goal.X, goal.Y)) };

            int bestClosestIdx = startIdx;
            float bestClosestH = Heuristic(start.X, start.Y, goal.X, goal.Y);
            int visited = 0;

            while (open.Count > 0 && visited < maxVisitedNodes)
            {
                int bestOpenPos = 0;
                float bestF = open[0].F;
                for (int i = 1; i < open.Count; i++)
                {
                    if (open[i].F < bestF)
                    {
                        bestF = open[i].F;
                        bestOpenPos = i;
                    }
                }

                int current = open[bestOpenPos].Idx;
                open.RemoveAt(bestOpenPos);

                if (!closed.Add(current)) continue;
                visited++;

                if (current == goalIdx)
                {
                    bestClosestIdx = goalIdx;
                    break;
                }

                int cx = current % width;
                int cz = current / width;
                float curH = Heuristic(cx, cz, goal.X, goal.Y);
                if (curH < bestClosestH)
                {
                    bestClosestH = curH;
                    bestClosestIdx = current;
                }

                float curG = gScore[current];
                for (int dir = 0; dir < 8; dir++)
                {
                    int nx = cx + Dx[dir];
                    int nz = cz + Dz[dir];
                    if (nx < 0 || nx >= width || nz < 0 || nz >= height) continue;

                    int nIdx = nz * width + nx;
                    if (closed.Contains(nIdx)) continue;
                    if (!nav.IsPassable(nx, nz, domain)) continue;

                    // Prevent diagonal corner-cutting across impassable cells.
                    if (dir >= 4 && (!nav.IsPassable(cx + Dx[dir], cz, domain) || !nav.IsPassable(cx, cz + Dz[dir], domain)))
                    {
                        continue;
                    }

                    float tentativeG = curG + StepCost[dir];
                    if (!gScore.TryGetValue(nIdx, out float prevG) || tentativeG < prevG)
                    {
                        gScore[nIdx] = tentativeG;
                        cameFrom[nIdx] = current;
                        float f = tentativeG + Heuristic(nx, nz, goal.X, goal.Y);
                        open.Add((nIdx, f));
                    }
                }
            }

            if (bestClosestIdx == startIdx && bestClosestIdx != goalIdx)
            {
                return result;
            }

            var cellPath = new List<Int2>();
            int trace = bestClosestIdx;
            int safety = total;
            while (trace != startIdx && safety-- > 0)
            {
                cellPath.Add(new Int2(trace % width, trace / width));
                if (!cameFrom.TryGetValue(trace, out trace)) break;
            }

            cellPath.Reverse();
            for (int i = 0; i < cellPath.Count; i++)
            {
                var wp2 = terrain.CellToWorld(cellPath[i].X, cellPath[i].Y);
                result.Add(new Float3(wp2.X, terrain.SampleHeight(wp2.X, wp2.Y), wp2.Y));
            }

            return result;
        }

        private static float Heuristic(int x0, int z0, int x1, int z1)
        {
            int dx = Math.Abs(x1 - x0);
            int dz = Math.Abs(z1 - z0);
            int minD = Math.Min(dx, dz);
            int maxD = Math.Max(dx, dz);
            return minD * 1.4142135f + (maxD - minD);
        }
    }
}
