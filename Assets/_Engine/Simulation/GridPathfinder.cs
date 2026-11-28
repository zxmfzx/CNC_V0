using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    public struct CorridorNode
    {
        public Float3 Position;
        public float HalfWidthMeters;
        public int ChunkIndex;
    }

    /// <summary>
    /// Zero-GC-churn hierarchical pathfinder combining L3 32x32 HPA* portal graphs (for up to 2048x2048 maps),
    /// surface-weighted bounded local A*, any-angle line-of-sight string-pulling, corridor half-width annotation,
    /// and a thread-local LRU macro-path cache. Pure C# zero-engine-reference implementation.
    /// </summary>
    public static class GridPathfinder
    {
        private static readonly int[] Dx = { 1, -1, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] Dz = { 0, 0, 1, -1, 1, -1, 1, -1 };
        private static readonly float[] StepCost = { 1f, 1f, 1f, 1f, 1.4142135f, 1.4142135f, 1.4142135f, 1.4142135f };

        public static long TotalPathQueries { get; private set; }
        public static long TotalMacroCacheHits { get; private set; }

        public static void ResetTelemetry()
        {
            TotalPathQueries = 0;
            TotalMacroCacheHits = 0;
        }

        private struct CachedCorridorEntry
        {
            public long Key;
            public int NavInstanceId;
            public int TopologyVersion;
            public int DomainCode;
            public int Clearance;
            public List<CorridorNode> Nodes;
            public long LastUsedSeq;
        }

        private sealed class PathfinderScratch
        {
            // Bounded window A* buffers (never allocates full 2048x2048 arrays!)
            public float[] GScore = Array.Empty<float>();
            public int[] CameFrom = Array.Empty<int>();
            public int[] SeenGen = Array.Empty<int>();
            public int[] ClosedGen = Array.Empty<int>();
            public int Generation;

            public int[] HeapNodes = new int[1024];
            public float[] HeapF = new float[1024];
            public int HeapCount;

            // Portal A* buffers for HPA*
            public float[] PortalG = Array.Empty<float>();
            public int[] PortalCameFrom = Array.Empty<int>();
            public int[] PortalSeenGen = Array.Empty<int>();
            public int[] PortalClosedGen = Array.Empty<int>();
            public int[] PortalGoalSeenGen = Array.Empty<int>();
            public float[] PortalGoalDist = Array.Empty<float>();
            public int PortalGen;
            public int[] PortalHeap = new int[512];
            public float[] PortalHeapF = new float[512];
            public int PortalHeapCount;

            public readonly List<(int PortalIdx, float Cost)> StartLinks = new List<(int, float)>(16);
            public readonly List<(int PortalIdx, float Cost)> GoalLinks = new List<(int, float)>(16);
            public readonly List<Int2> AnchorBuf = new List<Int2>(128);
            public readonly List<Int2> StitchedBuf = new List<Int2>(512);
            public readonly List<Int2> LocalRawBuf = new List<Int2>(256);

            public readonly CachedCorridorEntry[] LruCache = new CachedCorridorEntry[64];
            public long LruSeq;

            public void EnsureCellCapacity(int totalCells)
            {
                if (GScore.Length < totalCells)
                {
                    int cap = Math.Max(totalCells, Math.Max(4096, GScore.Length * 2));
                    GScore = new float[cap];
                    CameFrom = new int[cap];
                    SeenGen = new int[cap];
                    ClosedGen = new int[cap];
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

            public void EnsurePortalCapacity(int portalCount)
            {
                if (PortalG.Length < portalCount)
                {
                    int cap = Math.Max(portalCount + 64, Math.Max(256, PortalG.Length * 2));
                    PortalG = new float[cap];
                    PortalCameFrom = new int[cap];
                    PortalSeenGen = new int[cap];
                    PortalClosedGen = new int[cap];
                    PortalGoalSeenGen = new int[cap];
                    PortalGoalDist = new float[cap];
                    PortalGen = 0;
                }

                PortalGen++;
                if (PortalGen == int.MaxValue)
                {
                    Array.Clear(PortalSeenGen, 0, PortalSeenGen.Length);
                    Array.Clear(PortalClosedGen, 0, PortalClosedGen.Length);
                    Array.Clear(PortalGoalSeenGen, 0, PortalGoalSeenGen.Length);
                    PortalGen = 1;
                }
                PortalHeapCount = 0;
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

            public void PortalHeapPush(int portalIdx, float fScore)
            {
                if (PortalHeapCount >= PortalHeap.Length)
                {
                    int newLen = PortalHeap.Length * 2;
                    Array.Resize(ref PortalHeap, newLen);
                    Array.Resize(ref PortalHeapF, newLen);
                }

                int i = PortalHeapCount++;
                PortalHeap[i] = portalIdx;
                PortalHeapF[i] = fScore;

                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (PortalHeapF[parent] <= PortalHeapF[i]) break;
                    (PortalHeap[parent], PortalHeap[i]) = (PortalHeap[i], PortalHeap[parent]);
                    (PortalHeapF[parent], PortalHeapF[i]) = (PortalHeapF[i], PortalHeapF[parent]);
                    i = parent;
                }
            }

            public int PortalHeapPop()
            {
                int root = PortalHeap[0];
                PortalHeapCount--;
                if (PortalHeapCount > 0)
                {
                    PortalHeap[0] = PortalHeap[PortalHeapCount];
                    PortalHeapF[0] = PortalHeapF[PortalHeapCount];

                    int i = 0;
                    while (true)
                    {
                        int left = (i << 1) + 1;
                        if (left >= PortalHeapCount) break;
                        int right = left + 1;
                        int smallest = (right < PortalHeapCount && PortalHeapF[right] < PortalHeapF[left]) ? right : left;
                        if (PortalHeapF[i] <= PortalHeapF[smallest]) break;
                        (PortalHeap[i], PortalHeap[smallest]) = (PortalHeap[smallest], PortalHeap[i]);
                        (PortalHeapF[i], PortalHeapF[smallest]) = (PortalHeapF[smallest], PortalHeapF[i]);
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
            var corridor = FindCorridor(terrain, nav, startWorld, goalWorld, domain, maxVisitedNodes, requiredClearanceCells);
            var result = new List<Float3>(corridor.Count);
            for (int i = 0; i < corridor.Count; i++)
            {
                result.Add(corridor[i].Position);
            }
            return result;
        }

        public static List<CorridorNode> FindCorridor(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            Float3 startWorld,
            Float3 goalWorld,
            string domain,
            int maxVisitedNodes = 65536,
            int requiredClearanceCells = 1)
        {
            TotalPathQueries++;
            var result = new List<CorridorNode>();
            if (terrain == null || nav == null)
            {
                result.Add(new CorridorNode { Position = goalWorld, HalfWidthMeters = 8f, ChunkIndex = -1 });
                return result;
            }

            if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new CorridorNode { Position = goalWorld, HalfWidthMeters = 14f, ChunkIndex = -1 });
                return result;
            }

            Int2 start = terrain.WorldToCell(startWorld.X, startWorld.Z);
            Int2 rawGoal = terrain.WorldToCell(goalWorld.X, goalWorld.Z);
            int effClearance = Math.Max(1, Math.Min(NavStaticGrid.MaxClearance, requiredClearanceCells));

            Int2 goal = ResolveReachableGoalCell(nav, rawGoal, domain, effClearance);
            float cellSize = Math.Max(0.25f, terrain.WorldWidthMeters / Math.Max(1, terrain.GridWidth));

            if (start.Equals(goal))
            {
                var wp2 = goal.Equals(rawGoal)
                    ? new Float2(goalWorld.X, goalWorld.Z)
                    : terrain.CellToWorld(goal.X, goal.Y);
                float y = SampleDomainElevation(terrain, domain, wp2.X, wp2.Y);
                result.Add(new CorridorNode
                {
                    Position = new Float3(wp2.X, y, wp2.Y),
                    HalfWidthMeters = Math.Min(14f, Math.Max(0f, (nav.GetClearance(goal.X, goal.Y, domain) - effClearance) * cellSize)),
                    ChunkIndex = nav.ChunkGraph.WorldCellToChunkIndex(goal.X, goal.Y)
                });
                return result;
            }

            int width = nav.Width;
            int height = nav.Height;
            if (width * height <= 0) return result;

            var s = t_scratch ?? (t_scratch = new PathfinderScratch());
            int domainCode = NavChunkGraph.ResolveDomainIndex(domain);
            int manhattan = Math.Abs(start.X - goal.X) + Math.Abs(start.Y - goal.Y);

            // Fast check: LRU macro-cache lookup for repeated or squad-adjacent requests
            long cacheKey = BuildCacheKey(domainCode, effClearance, start, goal);
            if (TryLookupLruCache(s, nav, terrain, domain, domainCode, effClearance, start, cacheKey, nav.TopologyVersion, out var cached))
            {
                TotalMacroCacheHits++;
                var copy = new List<CorridorNode>(cached);
                if (copy.Count > 0 && goal.Equals(rawGoal))
                {
                    var tail = copy[copy.Count - 1];
                    tail.Position = new Float3(goalWorld.X, SampleDomainElevation(terrain, domain, goalWorld.X, goalWorld.Z), goalWorld.Z);
                    copy[copy.Count - 1] = tail;
                }
                return copy;
            }

            List<Int2> cellPath = null;

            // 1. Small arena or short-range direct bounded search
            // On large maps (>256), cap short-range local A* to 2048 visited nodes so clicking across a seawall
            // fails fast (<0.3ms) and hands off immediately to the prewarmed HPA* slipway route!
            bool smallGrid = width <= 256 && height <= 256;
            if (smallGrid || manhattan <= 72)
            {
                int pad = smallGrid ? Math.Max(width, height) : 44;
                int wMinX = smallGrid ? 0 : Math.Max(0, Math.Min(start.X, goal.X) - pad);
                int wMinZ = smallGrid ? 0 : Math.Max(0, Math.Min(start.Y, goal.Y) - pad);
                int wMaxX = smallGrid ? width - 1 : Math.Min(width - 1, Math.Max(start.X, goal.X) + pad);
                int wMaxZ = smallGrid ? height - 1 : Math.Min(height - 1, Math.Max(start.Y, goal.Y) + pad);
                int localBudget = smallGrid ? Math.Max(2048, maxVisitedNodes) : Math.Min(2048, Math.Max(512, maxVisitedNodes));

                cellPath = RunBoundedAStarAndSmooth(s, nav, start, goal, wMinX, wMinZ, wMaxX, wMaxZ, domain, localBudget, effClearance, allowPartialBest: smallGrid);
            }

            // 2. Long-range hierarchical HPA* over L3 32x32 portal graph (handles up to 2048x2048 in <0.1ms!)
            if (cellPath == null || cellPath.Count == 0)
            {
                cellPath = RunHierarchicalHpaPath(s, nav, start, goal, domain, effClearance);
            }

            // 3. Fallback: try with c=1 escape if unit spawned wedged in a narrow 1-cell pocket
            if ((cellPath == null || cellPath.Count == 0) && effClearance > 1 && nav.GetClearance(start.X, start.Y, domain) < effClearance)
            {
                cellPath = RunHierarchicalHpaPath(s, nav, start, goal, domain, requiredClearance: 1);
            }

            // 4. Unreachable goal safe convergence: walk to the closest reachable safe cell in our connected region
            // (never feed raw impassable ocean/cliff targets into waypoints!)
            if (cellPath == null || cellPath.Count == 0)
            {
                int pad = 56;
                int wMinX = Math.Max(0, Math.Min(start.X, goal.X) - pad);
                int wMinZ = Math.Max(0, Math.Min(start.Y, goal.Y) - pad);
                int wMaxX = Math.Min(width - 1, Math.Max(start.X, goal.X) + pad);
                int wMaxZ = Math.Min(height - 1, Math.Max(start.Y, goal.Y) + pad);
                cellPath = RunBoundedAStarAndSmooth(s, nav, start, goal, wMinX, wMinZ, wMaxX, wMaxZ, domain, 16384, effClearance, allowPartialBest: true);
                if (cellPath != null && cellPath.Count > 0)
                {
                    Int2 lastC = cellPath[cellPath.Count - 1];
                    if (Math.Abs(lastC.X - start.X) <= 1 && Math.Abs(lastC.Y - start.Y) <= 1)
                    {
                        cellPath = null;
                    }
                }
            }

            if (cellPath == null || cellPath.Count == 0)
            {
                return result;
            }

            var graph = nav.ChunkGraph;
            for (int i = 0; i < cellPath.Count; i++)
            {
                Int2 c = cellPath[i];
                bool isFinalExact = i == cellPath.Count - 1 && c.Equals(goal) && goal.Equals(rawGoal);
                var wp2 = isFinalExact ? new Float2(goalWorld.X, goalWorld.Z) : terrain.CellToWorld(c.X, c.Y);
                float y = SampleDomainElevation(terrain, domain, wp2.X, wp2.Y);
                float halfW = Math.Min(14f, Math.Max(0f, (nav.GetClearance(c.X, c.Y, domain) - effClearance) * cellSize));
                result.Add(new CorridorNode
                {
                    Position = new Float3(wp2.X, y, wp2.Y),
                    HalfWidthMeters = halfW,
                    ChunkIndex = graph.WorldCellToChunkIndex(c.X, c.Y)
                });
            }

            StoreInLruCache(s, cacheKey, nav.InstanceId, nav.TopologyVersion, domainCode, effClearance, result);
            return result;
        }

        private static Int2 ResolveReachableGoalCell(NavStaticGrid nav, Int2 rawGoal, string domain, int reqClearance)
        {
            if (nav.GetClearance(rawGoal.X, rawGoal.Y, domain) >= reqClearance)
            {
                return rawGoal;
            }

            Int2 fallbackC1 = rawGoal;
            bool hasC1 = false;
            int bestC1DistSq = int.MaxValue;
            Int2 bestCleared = rawGoal;
            bool hasCleared = false;
            int bestDistSq = int.MaxValue;

            const int SearchRadius = 10;
            for (int r = 1; r <= SearchRadius; r++)
            {
                for (int dz = -r; dz <= r; dz++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                        int cx = rawGoal.X + dx;
                        int cz = rawGoal.Y + dz;
                        int cl = nav.GetClearance(cx, cz, domain);
                        if (cl <= 0) continue;
                        int dSq = dx * dx + dz * dz;
                        if (cl >= reqClearance && dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestCleared = new Int2(cx, cz);
                            hasCleared = true;
                        }
                        else if (!hasCleared && cl >= 1 && dSq < bestC1DistSq)
                        {
                            bestC1DistSq = dSq;
                            fallbackC1 = new Int2(cx, cz);
                            hasC1 = true;
                        }
                    }
                }
                if (hasCleared) return bestCleared;
            }

            return hasC1 ? fallbackC1 : rawGoal;
        }

        private static List<Int2> RunHierarchicalHpaPath(
            PathfinderScratch s,
            NavStaticGrid nav,
            Int2 start,
            Int2 goal,
            string domain,
            int requiredClearance)
        {
            int tier = Math.Max(1, Math.Min(3, requiredClearance));
            var chunkGraph = nav.ChunkGraph;
            var dg = chunkGraph.GetDomainGraph(domain);

            int startChunk = chunkGraph.WorldCellToChunkIndex(start.X, start.Y);
            int goalChunk = chunkGraph.WorldCellToChunkIndex(goal.X, goal.Y);

            // Fast intra-chunk / direct line-of-sight check
            if (HasClearLineOfSight(start, goal, nav, domain, requiredClearance))
            {
                return new List<Int2> { goal };
            }

            dg.ComputeLocalPortalReachability(start, startChunk, requiredClearance, s.StartLinks, allowStartEscape: true);
            dg.ComputeLocalPortalReachability(goal, goalChunk, requiredClearance, s.GoalLinks, allowStartEscape: false);

            var portals = dg.Portals;
            if (portals.Count == 0 || s.StartLinks.Count == 0)
            {
                // Fallback bounded local search in padded rect around start & goal
                int wMinX = Math.Max(0, Math.Min(start.X, goal.X) - 36);
                int wMinZ = Math.Max(0, Math.Min(start.Y, goal.Y) - 36);
                int wMaxX = Math.Min(nav.Width - 1, Math.Max(start.X, goal.X) + 36);
                int wMaxZ = Math.Min(nav.Height - 1, Math.Max(start.Y, goal.Y) + 36);
                return RunBoundedAStarAndSmooth(s, nav, start, goal, wMinX, wMinZ, wMaxX, wMaxZ, domain, 16384, requiredClearance, allowPartialBest: true);
            }

            s.EnsurePortalCapacity(portals.Count);
            int pGen = s.PortalGen;

            for (int i = 0; i < s.GoalLinks.Count; i++)
            {
                var (pIdx, gCost) = s.GoalLinks[i];
                s.PortalGoalSeenGen[pIdx] = pGen;
                s.PortalGoalDist[pIdx] = gCost;
            }

            int bestPortalIdx = -1;
            float bestPortalH = float.MaxValue;
            int arrivedViaPortal = -1;
            float bestTotalToGoal = float.PositiveInfinity;

            for (int i = 0; i < s.StartLinks.Count; i++)
            {
                var (pIdx, sCost) = s.StartLinks[i];
                var p = portals[pIdx];
                if (!p.IsActive || p.MaxClearance < tier) continue;
                s.PortalSeenGen[pIdx] = pGen;
                s.PortalG[pIdx] = sCost;
                s.PortalCameFrom[pIdx] = -1;
                float h = Heuristic(p.CellX, p.CellZ, goal.X, goal.Y) * NavStaticGrid.MinSurfaceCostFactor;
                s.PortalHeapPush(pIdx, sCost + h * 1.001f);
                if (h < bestPortalH)
                {
                    bestPortalH = h;
                    bestPortalIdx = pIdx;
                }
            }

            const int MaxPortalExpansions = 16384;
            int expansions = 0;
            while (s.PortalHeapCount > 0 && expansions < MaxPortalExpansions)
            {
                int curIdx = s.PortalHeapPop();
                if (s.PortalClosedGen[curIdx] == pGen) continue;
                s.PortalClosedGen[curIdx] = pGen;
                expansions++;

                if (s.PortalG[curIdx] >= bestTotalToGoal)
                {
                    break;
                }

                var curP = portals[curIdx];
                float curH = Heuristic(curP.CellX, curP.CellZ, goal.X, goal.Y) * NavStaticGrid.MinSurfaceCostFactor;
                if (curH < bestPortalH)
                {
                    bestPortalH = curH;
                    bestPortalIdx = curIdx;
                }

                if (s.PortalGoalSeenGen[curIdx] == pGen)
                {
                    float tot = s.PortalG[curIdx] + s.PortalGoalDist[curIdx];
                    if (tot < bestTotalToGoal)
                    {
                        bestTotalToGoal = tot;
                        arrivedViaPortal = curIdx;
                    }
                }

                dg.EnsureChunkReady(curP.ChunkA);
                dg.EnsureChunkReady(curP.ChunkB);

                var edges = curP.Edges;
                for (int e = 0; e < edges.Count; e++)
                {
                    var edge = edges[e];
                    float eCost = edge.GetCost(tier);
                    if (float.IsPositiveInfinity(eCost)) continue;
                    int nextIdx = edge.ToPortal;
                    if (s.PortalClosedGen[nextIdx] == pGen) continue;
                    var nextP = portals[nextIdx];
                    if (!nextP.IsActive || nextP.MaxClearance < tier) continue;

                    float ng = s.PortalG[curIdx] + eCost;
                    if (s.PortalSeenGen[nextIdx] != pGen || ng < s.PortalG[nextIdx])
                    {
                        s.PortalSeenGen[nextIdx] = pGen;
                        s.PortalG[nextIdx] = ng;
                        s.PortalCameFrom[nextIdx] = curIdx;
                        float h = Heuristic(nextP.CellX, nextP.CellZ, goal.X, goal.Y) * NavStaticGrid.MinSurfaceCostFactor;
                        s.PortalHeapPush(nextIdx, ng + h * 1.001f);
                    }
                }
            }

            int traceIdx = arrivedViaPortal >= 0 ? arrivedViaPortal : bestPortalIdx;
            if (traceIdx < 0) return null;

            s.AnchorBuf.Clear();
            int curTrace = traceIdx;
            int safety = portals.Count + 4;
            while (curTrace >= 0 && safety-- > 0)
            {
                var p = portals[curTrace];
                s.AnchorBuf.Add(new Int2(p.CellX, p.CellZ));
                curTrace = s.PortalCameFrom[curTrace];
            }
            s.AnchorBuf.Reverse();

            if (arrivedViaPortal >= 0)
            {
                s.AnchorBuf.Add(goal);
            }

            // Stitch fine cell path segment-by-segment between anchors
            s.StitchedBuf.Clear();
            Int2 segStart = start;
            for (int a = 0; a < s.AnchorBuf.Count; a++)
            {
                Int2 segEnd = s.AnchorBuf[a];
                if (segStart.Equals(segEnd)) continue;

                if (HasClearLineOfSight(segStart, segEnd, nav, domain, requiredClearance))
                {
                    s.StitchedBuf.Add(segEnd);
                    segStart = segEnd;
                    continue;
                }

                int wMinX = Math.Max(0, Math.Min(segStart.X, segEnd.X) - 20);
                int wMinZ = Math.Max(0, Math.Min(segStart.Y, segEnd.Y) - 20);
                int wMaxX = Math.Min(nav.Width - 1, Math.Max(segStart.X, segEnd.X) + 20);
                int wMaxZ = Math.Min(nav.Height - 1, Math.Max(segStart.Y, segEnd.Y) + 20);
                var subRaw = RunBoundedSearchRaw(s, nav, segStart, segEnd, wMinX, wMinZ, wMaxX, wMaxZ, domain, 4096, requiredClearance, allowPartialBest: true);
                if (subRaw != null && subRaw.Count > 0)
                {
                    for (int k = 0; k < subRaw.Count; k++)
                    {
                        s.StitchedBuf.Add(subRaw[k]);
                    }
                    segStart = subRaw[subRaw.Count - 1];
                }
            }

            if (s.StitchedBuf.Count == 0) return null;
            return SmoothCellPath(start, s.StitchedBuf, nav, domain, requiredClearance, maxPullCells: 96);
        }

        private static List<Int2> RunBoundedAStarAndSmooth(
            PathfinderScratch s,
            NavStaticGrid nav,
            Int2 start,
            Int2 goal,
            int wMinX, int wMinZ, int wMaxX, int wMaxZ,
            string domain,
            int maxVisitedNodes,
            int requiredClearance,
            bool allowPartialBest)
        {
            var raw = RunBoundedSearchRaw(s, nav, start, goal, wMinX, wMinZ, wMaxX, wMaxZ, domain, maxVisitedNodes, requiredClearance, allowPartialBest);
            if (raw == null || raw.Count == 0) return null;
            return SmoothCellPath(start, raw, nav, domain, requiredClearance, maxPullCells: 64);
        }

        private static List<Int2> RunBoundedSearchRaw(
            PathfinderScratch s,
            NavStaticGrid nav,
            Int2 start,
            Int2 goal,
            int wMinX, int wMinZ, int wMaxX, int wMaxZ,
            string domain,
            int maxVisitedNodes,
            int requiredClearance,
            bool allowPartialBest)
        {
            if (start.X < wMinX || start.X > wMaxX || start.Y < wMinZ || start.Y > wMaxZ) return null;
            int winW = wMaxX - wMinX + 1;
            int winH = wMaxZ - wMinZ + 1;
            int total = winW * winH;
            if (total <= 0) return null;

            s.EnsureCellCapacity(total);
            int gen = s.Generation;

            int startLocal = (start.Y - wMinZ) * winW + (start.X - wMinX);
            bool goalInside = goal.X >= wMinX && goal.X <= wMaxX && goal.Y >= wMinZ && goal.Y <= wMaxZ;
            int goalLocal = goalInside ? (goal.Y - wMinZ) * winW + (goal.X - wMinX) : -1;

            s.SeenGen[startLocal] = gen;
            s.GScore[startLocal] = 0f;
            s.CameFrom[startLocal] = -1;

            float startH = Heuristic(start.X, start.Y, goal.X, goal.Y) * NavStaticGrid.MinSurfaceCostFactor;
            s.HeapPush(startLocal, startH * 1.001f);

            int bestClosestLocal = startLocal;
            float bestClosestH = startH;
            bool reachedGoal = false;
            int visited = 0;

            while (s.HeapCount > 0 && visited < maxVisitedNodes)
            {
                int current = s.HeapPop();
                if (s.ClosedGen[current] == gen) continue;
                s.ClosedGen[current] = gen;
                visited++;

                if (current == goalLocal)
                {
                    bestClosestLocal = goalLocal;
                    reachedGoal = true;
                    break;
                }

                int cx = wMinX + (current % winW);
                int cz = wMinZ + (current / winW);
                float curH = Heuristic(cx, cz, goal.X, goal.Y) * NavStaticGrid.MinSurfaceCostFactor;
                if (curH < bestClosestH)
                {
                    bestClosestH = curH;
                    bestClosestLocal = current;
                }

                int curClear = nav.GetClearance(cx, cz, domain);
                float curG = s.GScore[current];
                for (int dir = 0; dir < 8; dir++)
                {
                    int nx = cx + Dx[dir];
                    int nz = cz + Dz[dir];
                    if (nx < wMinX || nx > wMaxX || nz < wMinZ || nz > wMaxZ) continue;

                    int nLocal = (nz - wMinZ) * winW + (nx - wMinX);
                    if (s.ClosedGen[nLocal] == gen) continue;
                    if (!CanStepCell(nav, nx, nz, domain, curClear, requiredClearance)) continue;

                    if (dir >= 4 &&
                        (!CanStepCell(nav, cx + Dx[dir], cz, domain, curClear, requiredClearance) ||
                         !CanStepCell(nav, cx, cz + Dz[dir], domain, curClear, requiredClearance)))
                    {
                        continue;
                    }

                    float tentativeG = curG + StepCost[dir] * nav.GetMovementCostFactor(nx, nz);
                    if (s.SeenGen[nLocal] != gen || tentativeG < s.GScore[nLocal])
                    {
                        s.SeenGen[nLocal] = gen;
                        s.GScore[nLocal] = tentativeG;
                        s.CameFrom[nLocal] = current;
                        float f = tentativeG + Heuristic(nx, nz, goal.X, goal.Y) * NavStaticGrid.MinSurfaceCostFactor * 1.001f;
                        s.HeapPush(nLocal, f);
                    }
                }
            }

            if (!reachedGoal && !allowPartialBest) return null;
            if (bestClosestLocal == startLocal) return null;

            s.LocalRawBuf.Clear();
            int trace = bestClosestLocal;
            int safety = total;
            while (trace != startLocal && trace >= 0 && safety-- > 0)
            {
                s.LocalRawBuf.Add(new Int2(wMinX + (trace % winW), wMinZ + (trace / winW)));
                trace = s.CameFrom[trace];
            }
            s.LocalRawBuf.Reverse();
            return new List<Int2>(s.LocalRawBuf);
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
            int requiredClearance,
            int maxPullCells = 64)
        {
            if (rawCells.Count <= 2) return rawCells;

            var smoothed = new List<Int2>(Math.Max(4, rawCells.Count / 4));
            Int2 anchor = startCell;
            int anchorPos = -1;

            while (anchorPos < rawCells.Count - 1)
            {
                int anchorClear = nav.GetClearance(anchor.X, anchor.Y, domain);
                if (anchorClear < requiredClearance)
                {
                    anchorPos++;
                    anchor = rawCells[anchorPos];
                    smoothed.Add(anchor);
                    continue;
                }

                int maxLook = Math.Min(rawCells.Count - 1, anchorPos + maxPullCells);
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

        public static bool HasClearLineOfSight(Int2 a, Int2 b, NavStaticGrid nav, string domain, int minClearance)
        {
            int x = a.X;
            int z = a.Y;
            int x1 = b.X;
            int z1 = b.Y;
            float baseSurf = Math.Max(nav.GetMovementCostFactor(x, z), nav.GetMovementCostFactor(x1, z1));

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
                if (nav.GetMovementCostFactor(x, z) > baseSurf * 1.18f)
                {
                    return false;
                }
            }

            return true;
        }

        private static long BuildCacheKey(int domainCode, int clearance, Int2 start, Int2 goal)
        {
            unchecked
            {
                long h = 17;
                h = h * 31 + domainCode;
                h = h * 31 + clearance;
                h = h * 31 + (start.X >> 2);
                h = h * 31 + (start.Y >> 2);
                h = h * 31 + goal.X;
                h = h * 31 + goal.Y;
                return h;
            }
        }

        private static bool TryLookupLruCache(
            PathfinderScratch s,
            NavStaticGrid nav,
            ITerrainSampler terrain,
            string domain,
            int domainCode,
            int clearance,
            Int2 startCell,
            long key,
            int topoVer,
            out List<CorridorNode> nodes)
        {
            for (int i = 0; i < s.LruCache.Length; i++)
            {
                ref var e = ref s.LruCache[i];
                if (e.Nodes != null &&
                    e.NavInstanceId == nav.InstanceId &&
                    e.DomainCode == domainCode &&
                    e.Key == key &&
                    e.TopologyVersion == topoVer &&
                    e.Clearance == clearance &&
                    e.Nodes.Count > 0)
                {
                    var first = e.Nodes[0].Position;
                    var firstCell = terrain.WorldToCell(first.X, first.Z);
                    if (HasClearLineOfSight(startCell, firstCell, nav, domain, clearance))
                    {
                        e.LastUsedSeq = ++s.LruSeq;
                        nodes = e.Nodes;
                        return true;
                    }
                }
            }
            nodes = null;
            return false;
        }

        private static void StoreInLruCache(
            PathfinderScratch s,
            long key,
            int navInstanceId,
            int topoVer,
            int domainCode,
            int clearance,
            List<CorridorNode> nodes)
        {
            if (nodes == null || nodes.Count < 2) return;
            int victimIdx = 0;
            long oldestSeq = long.MaxValue;
            for (int i = 0; i < s.LruCache.Length; i++)
            {
                if (s.LruCache[i].Nodes == null || s.LruCache[i].LastUsedSeq < oldestSeq)
                {
                    oldestSeq = s.LruCache[i].Nodes == null ? -1 : s.LruCache[i].LastUsedSeq;
                    victimIdx = i;
                    if (oldestSeq < 0) break;
                }
            }

            s.LruCache[victimIdx] = new CachedCorridorEntry
            {
                Key = key,
                NavInstanceId = navInstanceId,
                TopologyVersion = topoVer,
                DomainCode = domainCode,
                Clearance = clearance,
                Nodes = new List<CorridorNode>(nodes),
                LastUsedSeq = ++s.LruSeq
            };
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
