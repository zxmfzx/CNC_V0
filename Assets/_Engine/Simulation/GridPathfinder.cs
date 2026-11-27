using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    /// <summary>
    /// Zero-GC-churn 8-directional A* grid pathfinder using a binary min-heap and generation-stamped flat buffers.
    /// </summary>
    public static class GridPathfinder
    {
        private static readonly int[] Dx = { 1, -1, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] Dz = { 0, 0, 1, -1, 1, -1, 1, -1 };
        private static readonly float[] StepCost = { 1f, 1f, 1f, 1f, 1.4142135f, 1.4142135f, 1.4142135f, 1.4142135f };

        private sealed class PathfinderScratch
        {
            public float[] GScore = Array.Empty<float>();
            public int[] CameFrom = Array.Empty<int>();
            public int[] SeenGen = Array.Empty<int>();
            public int[] ClosedGen = Array.Empty<int>();
            public int Generation;

            public int[] HeapNodes = new int[256];
            public float[] HeapF = new float[256];
            public int HeapCount;

            public void EnsureCapacity(int totalCells)
            {
                if (GScore.Length < totalCells)
                {
                    GScore = new float[totalCells];
                    CameFrom = new int[totalCells];
                    SeenGen = new int[totalCells];
                    ClosedGen = new int[totalCells];
                    Generation = 0;
                }

                Generation++;
                if (Generation == int.MaxValue)
                {
                    Array.Clear(SeenGen, 0, SeenGen.Length);
                    Array.Clear(ClosedGen, 0, ClosedGen.Length);
                    Generation = 1;
                }
                HeapCount = 0;
            }

            public void HeapPush(int nodeIdx, float fScore)
            {
                if (HeapCount >= HeapNodes.Length)
                {
                    int newLen = HeapNodes.Length * 2;
                    Array.Resize(ref HeapNodes, newLen);
                    Array.Resize(ref HeapF, newLen);
                }

                int i = HeapCount++;
                HeapNodes[i] = nodeIdx;
                HeapF[i] = fScore;

                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (HeapF[parent] <= HeapF[i]) break;
                    (HeapNodes[parent], HeapNodes[i]) = (HeapNodes[i], HeapNodes[parent]);
                    (HeapF[parent], HeapF[i]) = (HeapF[i], HeapF[parent]);
                    i = parent;
                }
            }

            public int HeapPop()
            {
                int root = HeapNodes[0];
                HeapCount--;
                if (HeapCount > 0)
                {
                    HeapNodes[0] = HeapNodes[HeapCount];
                    HeapF[0] = HeapF[HeapCount];

                    int i = 0;
                    while (true)
                    {
                        int left = (i << 1) + 1;
                        if (left >= HeapCount) break;
                        int right = left + 1;
                        int smallest = (right < HeapCount && HeapF[right] < HeapF[left]) ? right : left;
                        if (HeapF[i] <= HeapF[smallest]) break;
                        (HeapNodes[i], HeapNodes[smallest]) = (HeapNodes[smallest], HeapNodes[i]);
                        (HeapF[i], HeapF[smallest]) = (HeapF[smallest], HeapF[i]);
                        i = smallest;
                    }
                }
                return root;
            }
        }

        [ThreadStatic]
        private static PathfinderScratch t_scratch;

        public static List<Float3> FindPath(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            Float3 startWorld,
            Float3 goalWorld,
            string domain,
            int maxVisitedNodes = 65536,
            int requiredClearanceCells = 1)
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
                float y = SampleDomainElevation(terrain, domain, goalWorld.X, goalWorld.Z);
                result.Add(new Float3(goalWorld.X, y, goalWorld.Z));
                return result;
            }

            int width = nav.Width;
            int height = nav.Height;
            int total = width * height;
            if (total <= 0) return result;

            int startIdx = start.Y * width + start.X;
            int goalIdx = goal.Y * width + goal.X;

            var s = t_scratch ?? (t_scratch = new PathfinderScratch());
            int effClearance = Math.Max(1, Math.Min(NavStaticGrid.MaxClearance, requiredClearanceCells));
            int budget = Math.Max(1024, maxVisitedNodes);

            int bestClosestIdx = TryRunSearch(s, nav, width, height, total, start, goal, startIdx, goalIdx, domain, budget, effClearance);
            if (bestClosestIdx == startIdx && bestClosestIdx != goalIdx && effClearance > 1)
            {
                // Fallback if unit spawned wedged in a tight c=1 pocket with no higher-clearance exit.
                effClearance = 1;
                bestClosestIdx = TryRunSearch(s, nav, width, height, total, start, goal, startIdx, goalIdx, domain, budget, effClearance);
            }

            if (bestClosestIdx == startIdx && bestClosestIdx != goalIdx)
            {
                return result;
            }

            var rawCellPath = new List<Int2>();
            int trace = bestClosestIdx;
            int safety = total;
            while (trace != startIdx && trace >= 0 && safety-- > 0)
            {
                rawCellPath.Add(new Int2(trace % width, trace / width));
                trace = s.CameFrom[trace];
            }

            rawCellPath.Reverse();
            var cellPath = SmoothCellPath(start, rawCellPath, nav, domain, effClearance);

            for (int i = 0; i < cellPath.Count; i++)
            {
                var wp2 = terrain.CellToWorld(cellPath[i].X, cellPath[i].Y);
                float y = SampleDomainElevation(terrain, domain, wp2.X, wp2.Y);
                result.Add(new Float3(wp2.X, y, wp2.Y));
            }

            return result;
        }

        private static int TryRunSearch(
            PathfinderScratch s,
            NavStaticGrid nav,
            int width,
            int height,
            int total,
            Int2 start,
            Int2 goal,
            int startIdx,
            int goalIdx,
            string domain,
            int maxVisitedNodes,
            int requiredClearance)
        {
            s.EnsureCapacity(total);
            int gen = s.Generation;

            s.SeenGen[startIdx] = gen;
            s.GScore[startIdx] = 0f;
            s.CameFrom[startIdx] = -1;

            float startH = Heuristic(start.X, start.Y, goal.X, goal.Y);
            s.HeapPush(startIdx, startH * 1.001f);

            int bestClosestIdx = startIdx;
            float bestClosestH = startH;
            int visited = 0;

            while (s.HeapCount > 0 && visited < maxVisitedNodes)
            {
                int current = s.HeapPop();
                if (s.ClosedGen[current] == gen) continue;
                s.ClosedGen[current] = gen;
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

                int curClear = nav.GetClearance(cx, cz, domain);
                float curG = s.GScore[current];
                for (int dir = 0; dir < 8; dir++)
                {
                    int nx = cx + Dx[dir];
                    int nz = cz + Dz[dir];
                    if (nx < 0 || nx >= width || nz < 0 || nz >= height) continue;

                    int nIdx = nz * width + nx;
                    if (s.ClosedGen[nIdx] == gen) continue;
                    if (!CanStepCell(nav, nx, nz, domain, curClear, requiredClearance)) continue;

                    if (dir >= 4 &&
                        (!CanStepCell(nav, cx + Dx[dir], cz, domain, curClear, requiredClearance) ||
                         !CanStepCell(nav, cx, cz + Dz[dir], domain, curClear, requiredClearance)))
                    {
                        continue;
                    }

                    float tentativeG = curG + StepCost[dir];
                    if (s.SeenGen[nIdx] != gen || tentativeG < s.GScore[nIdx])
                    {
                        s.SeenGen[nIdx] = gen;
                        s.GScore[nIdx] = tentativeG;
                        s.CameFrom[nIdx] = current;
                        float f = tentativeG + Heuristic(nx, nz, goal.X, goal.Y) * 1.001f;
                        s.HeapPush(nIdx, f);
                    }
                }
            }

            return bestClosestIdx;
        }

        private static bool CanStepCell(NavStaticGrid nav, int nx, int nz, string domain, int curClearance, int requiredClearance)
        {
            int nClear = nav.GetClearance(nx, nz, domain);
            if (nClear <= 0) return false;
            return nClear >= requiredClearance || (curClearance < requiredClearance && nClear > curClearance);
        }

        private static List<Int2> SmoothCellPath(
            Int2 startCell,
            List<Int2> rawCells,
            NavStaticGrid nav,
            string domain,
            int requiredClearance)
        {
            if (rawCells.Count <= 2) return rawCells;

            const int MaxPullSegmentCells = 18;
            var smoothed = new List<Int2>(Math.Max(4, rawCells.Count / 4));
            Int2 anchor = startCell;
            int anchorPos = -1; // -1 == startCell, otherwise index in rawCells

            while (anchorPos < rawCells.Count - 1)
            {
                int anchorClear = nav.GetClearance(anchor.X, anchor.Y, domain);
                if (anchorClear < requiredClearance)
                {
                    // Do not string-pull out of tight spawn pockets; advance step-by-step until clear.
                    anchorPos++;
                    anchor = rawCells[anchorPos];
                    smoothed.Add(anchor);
                    continue;
                }

                int maxLook = Math.Min(rawCells.Count - 1, anchorPos + MaxPullSegmentCells);
                int chosen = anchorPos + 1;
                for (int j = maxLook; j > anchorPos + 1; j--)
                {
                    if (HasClearLineOfSight(anchor, rawCells[j], nav, domain, requiredClearance))
                    {
                        chosen = j;
                        break;
                    }
                }

                anchorPos = chosen;
                anchor = rawCells[anchorPos];
                smoothed.Add(anchor);
            }

            return smoothed;
        }

        private static bool HasClearLineOfSight(Int2 a, Int2 b, NavStaticGrid nav, string domain, int minClearance)
        {
            int x = a.X;
            int z = a.Y;
            int x1 = b.X;
            int z1 = b.Y;

            int dx = Math.Abs(x1 - x);
            int dz = Math.Abs(z1 - z);
            int sx = x < x1 ? 1 : -1;
            int sz = z < z1 ? 1 : -1;
            int err = dx - dz;

            while (x != x1 || z != z1)
            {
                int e2 = 2 * err;
                bool stepX = e2 > -dz;
                bool stepZ = e2 < dx;

                if (stepX && stepZ)
                {
                    if (nav.GetClearance(x + sx, z, domain) < minClearance ||
                        nav.GetClearance(x, z + sz, domain) < minClearance)
                    {
                        return false;
                    }
                }

                if (stepX) { err -= dz; x += sx; }
                if (stepZ) { err += dx; z += sz; }

                if (nav.GetClearance(x, z, domain) < minClearance)
                {
                    return false;
                }
            }

            return true;
        }

        public static float SampleDomainElevation(ITerrainSampler terrain, string domain, float wx, float wz)
        {
            float groundY = terrain.SampleHeight(wx, wz);
            if (string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(domain, "Amphibious", StringComparison.OrdinalIgnoreCase))
            {
                float waterY = terrain.SampleWaterLevel(wx, wz);
                if (!float.IsNegativeInfinity(waterY))
                {
                    return Math.Max(groundY, waterY);
                }
            }
            return groundY;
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
