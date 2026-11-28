using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    /// <summary>
    /// BAR / Supreme-Commander-style Sparse Corridor Flow Field cache for 1,000-10,000 unit armies.
    /// Instead of allocating per-unit waypoint lists or running 2,000 A* queries, allocates 32x32 chunk vector tiles
    /// strictly along the active HPA* chunk corridor + 1-chunk margin and integrates a single Dijkstra distance field
    /// outward from the goal cell. Units sample smooth flow directions in O(1) time with zero GC allocations!
    /// </summary>
    internal sealed class SparseFlowFieldCache
    {
        private const int ChunkSize = 32;
        private const int ChunkArea = ChunkSize * ChunkSize;
        private const int MaxCacheEntries = 16;
        private const int MaxIntegratedCells = 28672;

        private static readonly int[] Dx = { 1, -1, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] Dz = { 0, 0, 1, -1, 1, -1, 1, -1 };
        private static readonly float[] StepCost = { 1f, 1f, 1f, 1f, 1.4142135f, 1.4142135f, 1.4142135f, 1.4142135f };

        internal sealed class FlowFieldInstance
        {
            public int FieldId;
            public long CacheKey;
            public int TopologyVersion;
            public int DomainCode;
            public int Clearance;
            public Int2 GoalCell;
            public Float3 GoalWorld;
            public int GridWidth;
            public int GridHeight;
            public int ChunksX;
            public int ChunksZ;
            public long LastUsedSeq;
            // Sparse map: chunkIdx -> quantized direction vectors (sbyte[1024] X, sbyte[1024] Z)
            public readonly Dictionary<int, (sbyte[] DirX, sbyte[] DirZ)> Tiles =
                new Dictionary<int, (sbyte[], sbyte[])>(24);
        }

        private readonly Dictionary<int, FlowFieldInstance> _byId = new Dictionary<int, FlowFieldInstance>(MaxCacheEntries + 4);
        private readonly List<FlowFieldInstance> _lru = new List<FlowFieldInstance>(MaxCacheEntries + 4);
        private int _nextFieldId = 1;
        private long _lruSeq;

        // Reusable Dijkstra scratch buffers (zero GC per query!)
        private float[] _dist = Array.Empty<float>();
        private int[] _seenGen = Array.Empty<int>();
        private int _gen;
        private int[] _heapIdx = new int[4096];
        private float[] _heapDist = new float[4096];
        private int _heapCount;
        private readonly HashSet<int> _activeChunkSet = new HashSet<int>();
        private readonly List<int> _visitedGlobalCells = new List<int>(4096);

        public int ActiveCachedFieldCount => _lru.Count;

        public FlowFieldInstance GetOrBuildCorridorField(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            List<CorridorNode> spine,
            Float3 goalWorld,
            string domain,
            int clearance)
        {
            if (terrain == null || nav == null || spine == null || spine.Count == 0) return null;

            int width = nav.Width;
            int height = nav.Height;
            int chunksX = (width + ChunkSize - 1) / ChunkSize;
            int chunksZ = (height + ChunkSize - 1) / ChunkSize;
            int domainCode = NavChunkGraph.ResolveDomainIndex(domain);
            int effClear = Math.Max(1, Math.Min(NavStaticGrid.MaxClearance, clearance));

            Int2 goalCell = terrain.WorldToCell(goalWorld.X, goalWorld.Z);
            if (nav.GetClearance(goalCell.X, goalCell.Y, domain) < 1)
            {
                var tail = spine[spine.Count - 1].Position;
                goalCell = terrain.WorldToCell(tail.X, tail.Y);
                goalWorld = tail;
            }

            long key = BuildKey(domainCode, effClear, goalCell.X, goalCell.Y);
            int topoVer = nav.TopologyVersion;

            // Check LRU cache hit
            for (int i = 0; i < _lru.Count; i++)
            {
                var f = _lru[i];
                if (f.CacheKey == key && f.TopologyVersion == topoVer && f.DomainCode == domainCode && f.Clearance == effClear)
                {
                    f.LastUsedSeq = ++_lruSeq;
                    return f;
                }
            }

            // Collect active 32x32 chunks along spine + 1-chunk margin
            _activeChunkSet.Clear();
            void MarkChunkWithMargin(int wxCell, int wzCell)
            {
                int cx = wxCell / ChunkSize;
                int cz = wzCell / ChunkSize;
                for (int dz = -1; dz <= 1; dz++)
                {
                    int ncz = cz + dz;
                    if (ncz < 0 || ncz >= chunksZ) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int ncx = cx + dx;
                        if (ncx < 0 || ncx >= chunksX) continue;
                        _activeChunkSet.Add(ncz * chunksX + ncx);
                    }
                }
            }

            MarkChunkWithMargin(goalCell.X, goalCell.Y);
            for (int i = 0; i < spine.Count; i++)
            {
                var c = terrain.WorldToCell(spine[i].Position.X, spine[i].Position.Z);
                MarkChunkWithMargin(c.X, c.Y);
                if (i > 0)
                {
                    var prev = terrain.WorldToCell(spine[i - 1].Position.X, spine[i - 1].Position.Z);
                    int steps = Math.Max(1, (Math.Abs(c.X - prev.X) + Math.Abs(c.Y - prev.Y)) / 16);
                    for (int s = 1; s < steps; s++)
                    {
                        float t = (float)s / steps;
                        int ix = prev.X + (int)((c.X - prev.X) * t);
                        int iz = prev.Y + (int)((c.Y - prev.Y) * t);
                        MarkChunkWithMargin(ix, iz);
                    }
                }
            }

            int totalCells = width * height;
            EnsureScratchCapacity(totalCells);

            int goalIdx = goalCell.Y * width + goalCell.X;
            _seenGen[goalIdx] = _gen;
            _dist[goalIdx] = 0f;
            _visitedGlobalCells.Clear();
            HeapPush(goalIdx, 0f);

            int popped = 0;
            while (_heapCount > 0 && popped < MaxIntegratedCells)
            {
                int curIdx = HeapPop(out float curD);
                if (curD > _dist[curIdx] + 1e-4f) continue;

                popped++;
                _visitedGlobalCells.Add(curIdx);

                int cx = curIdx % width;
                int cz = curIdx / width;

                for (int dir = 0; dir < 8; dir++)
                {
                    int nx = cx + Dx[dir];
                    int nz = cz + Dz[dir];
                    if (nx < 0 || nx >= width || nz < 0 || nz >= height) continue;

                    int nChunkIdx = (nz / ChunkSize) * chunksX + (nx / ChunkSize);
                    if (!_activeChunkSet.Contains(nChunkIdx)) continue;

                    int nClear = nav.GetClearance(nx, nz, domain);
                    if (nClear <= 0) continue;

                    if (dir >= 4)
                    {
                        if (nav.GetClearance(cx + Dx[dir], cz, domain) <= 0 ||
                            nav.GetClearance(cx, cz + Dz[dir], domain) <= 0)
                        {
                            continue;
                        }
                    }

                    // Soft wall-avoidance penalty when clearance < effClear so crowds naturally center in wide channels & slipways
                    float wallPenalty = nClear < effClear ? 2.4f : 1.0f;
                    float nd = curD + StepCost[dir] * nav.GetMovementCostFactor(nx, nz) * wallPenalty;
                    int nIdx = nz * width + nx;
                    if (_seenGen[nIdx] != _gen || nd < _dist[nIdx])
                    {
                        _seenGen[nIdx] = _gen;
                        _dist[nIdx] = nd;
                        HeapPush(nIdx, nd);
                    }
                }
            }

            // Evict oldest LRU entry if full
            if (_lru.Count >= MaxCacheEntries)
            {
                int oldestIdx = 0;
                long oldestSeq = long.MaxValue;
                for (int i = 0; i < _lru.Count; i++)
                {
                    if (_lru[i].LastUsedSeq < oldestSeq)
                    {
                        oldestSeq = _lru[i].LastUsedSeq;
                        oldestIdx = i;
                    }
                }
                var victim = _lru[oldestIdx];
                _byId.Remove(victim.FieldId);
                _lru.RemoveAt(oldestIdx);
            }

            var field = new FlowFieldInstance
            {
                FieldId = _nextFieldId++,
                CacheKey = key,
                TopologyVersion = topoVer,
                DomainCode = domainCode,
                Clearance = effClear,
                GoalCell = goalCell,
                GoalWorld = goalWorld,
                GridWidth = width,
                GridHeight = height,
                ChunksX = chunksX,
                ChunksZ = chunksZ,
                LastUsedSeq = ++_lruSeq
            };

            // Compute smooth gradient vector per visited cell into sparse 32x32 tiles
            for (int i = 0; i < _visitedGlobalCells.Count; i++)
            {
                int idx = _visitedGlobalCells[i];
                int cx = idx % width;
                int cz = idx / width;

                float bestD = _dist[idx];
                float vx = 0f;
                float vz = 0f;

                // Blend best neighbor descent with central gradient for smooth non-gridlocked diagonals
                int bestDir = -1;
                for (int dir = 0; dir < 8; dir++)
                {
                    int nx = cx + Dx[dir];
                    int nz = cz + Dz[dir];
                    if (nx < 0 || nx >= width || nz < 0 || nz >= height) continue;
                    int nIdx = nz * width + nx;
                    if (_seenGen[nIdx] != _gen) continue;
                    if (_dist[nIdx] < bestD)
                    {
                        bestD = _dist[nIdx];
                        bestDir = dir;
                    }
                }

                if (bestDir >= 0)
                {
                    vx = Dx[bestDir];
                    vz = Dz[bestDir];
                    // Add gentle 4-neighbor gradient smoothing if neighbors are valid
                    float dL = (cx > 0 && _seenGen[idx - 1] == _gen) ? _dist[idx - 1] : _dist[idx];
                    float dR = (cx + 1 < width && _seenGen[idx + 1] == _gen) ? _dist[idx + 1] : _dist[idx];
                    float dD = (cz > 0 && _seenGen[idx - width] == _gen) ? _dist[idx - width] : _dist[idx];
                    float dU = (cz + 1 < height && _seenGen[idx + width] == _gen) ? _dist[idx + width] : _dist[idx];
                    float gx = dL - dR;
                    float gz = dD - dU;
                    float gLen = (float)Math.Sqrt(gx * gx + gz * gz);
                    if (gLen > 0.05f)
                    {
                        vx = vx * 0.45f + (gx / gLen) * 0.55f;
                        vz = vz * 0.45f + (gz / gLen) * 0.55f;
                    }
                    float len = (float)Math.Sqrt(vx * vx + vz * vz);
                    if (len > 1e-4f)
                    {
                        vx /= len;
                        vz /= len;
                    }
                }

                int chunkIdx = (cz / ChunkSize) * chunksX + (cx / ChunkSize);
                if (!field.Tiles.TryGetValue(chunkIdx, out var tile))
                {
                    tile = (new sbyte[ChunkArea], new sbyte[ChunkArea]);
                    field.Tiles[chunkIdx] = tile;
                }
                int localIdx = (cz % ChunkSize) * ChunkSize + (cx % ChunkSize);
                tile.DirX[localIdx] = (sbyte)Math.Max(-127, Math.Min(127, (int)Math.Round(vx * 127f)));
                tile.DirZ[localIdx] = (sbyte)Math.Max(-127, Math.Min(127, (int)Math.Round(vz * 127f)));
            }

            _byId[field.FieldId] = field;
            _lru.Add(field);
            return field;
        }

        public bool TrySampleDirection(
            int fieldId,
            ITerrainSampler terrain,
            int currentTopoVersion,
            float worldX,
            float worldZ,
            out Float2 dir,
            out Float3 goalWorld)
        {
            dir = Float2.Zero;
            goalWorld = default;
            if (!_byId.TryGetValue(fieldId, out var field) || field.TopologyVersion != currentTopoVersion)
            {
                return false;
            }

            goalWorld = field.GoalWorld;
            var cell = terrain.WorldToCell(worldX, worldZ);
            if (cell.X < 0 || cell.X >= field.GridWidth || cell.Y < 0 || cell.Y >= field.GridHeight)
            {
                return false;
            }

            if (cell.Equals(field.GoalCell))
            {
                float dx = field.GoalWorld.X - worldX;
                float dz = field.GoalWorld.Z - worldZ;
                float len = (float)Math.Sqrt(dx * dx + dz * dz);
                if (len > 1e-3f) dir = new Float2(dx / len, dz / len);
                return true;
            }

            int chunkIdx = (cell.Y / ChunkSize) * field.ChunksX + (cell.X / ChunkSize);
            if (!field.Tiles.TryGetValue(chunkIdx, out var tile))
            {
                return false;
            }

            int localIdx = (cell.Y % ChunkSize) * ChunkSize + (cell.X % ChunkSize);
            sbyte qx = tile.DirX[localIdx];
            sbyte qz = tile.DirZ[localIdx];
            if (qx == 0 && qz == 0)
            {
                return false;
            }

            float fx = qx * (1f / 127f);
            float fz = qz * (1f / 127f);
            float fl = (float)Math.Sqrt(fx * fx + fz * fz);
            if (fl > 1e-4f)
            {
                dir = new Float2(fx / fl, fz / fl);
                return true;
            }
            return false;
        }

        private void EnsureScratchCapacity(int totalCells)
        {
            if (_dist.Length < totalCells)
            {
                _dist = new float[totalCells];
                _seenGen = new int[totalCells];
                _gen = 0;
            }
            _gen++;
            if (_gen == int.MaxValue)
            {
                Array.Clear(_seenGen, 0, _seenGen.Length);
                _gen = 1;
            }
            _heapCount = 0;
        }

        private void HeapPush(int nodeIdx, float d)
        {
            if (_heapCount >= _heapIdx.Length)
            {
                int newLen = _heapIdx.Length * 2;
                Array.Resize(ref _heapIdx, newLen);
                Array.Resize(ref _heapDist, newLen);
            }
            int i = _heapCount++;
            _heapIdx[i] = nodeIdx;
            _heapDist[i] = d;
            while (i > 0)
            {
                int p = (i - 1) >> 1;
                if (_heapDist[p] <= _heapDist[i]) break;
                (_heapIdx[p], _heapIdx[i]) = (_heapIdx[i], _heapIdx[p]);
                (_heapDist[p], _heapDist[i]) = (_heapDist[i], _heapDist[p]);
                i = p;
            }
        }

        private int HeapPop(out float dist)
        {
            int root = _heapIdx[0];
            dist = _heapDist[0];
            _heapCount--;
            if (_heapCount > 0)
            {
                _heapIdx[0] = _heapIdx[_heapCount];
                _heapDist[0] = _heapDist[_heapCount];
                int i = 0;
                while (true)
                {
                    int left = (i << 1) + 1;
                    if (left >= _heapCount) break;
                    int right = left + 1;
                    int smallest = (right < _heapCount && _heapDist[right] < _heapDist[left]) ? right : left;
                    if (_heapDist[i] <= _heapDist[smallest]) break;
                    (_heapIdx[i], _heapIdx[smallest]) = (_heapIdx[smallest], _heapIdx[i]);
                    (_heapDist[i], _heapDist[smallest]) = (_heapDist[smallest], _heapDist[i]);
                    i = smallest;
                }
            }
            return root;
        }

        private static long BuildKey(int domainCode, int clearance, int gx, int gz)
        {
            unchecked
            {
                long h = 17;
                h = h * 31 + domainCode;
                h = h * 31 + clearance;
                h = h * 31 + gx;
                h = h * 31 + gz;
                return h;
            }
        }
    }
}
