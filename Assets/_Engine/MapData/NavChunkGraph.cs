using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.MapData
{
    /// <summary>
    /// Hierarchical L3 32x32-cell chunk portal graph over NavStaticGrid.
    /// Extracts border portals with per-tier (Land / Naval / Amphibious) clearance capacities,
    /// computes lazy surface-weighted intra-chunk edges, and performs localized dirty-chunk refreshes
    /// when structures or terrain change. Pure C# zero-engine-reference implementation.
    /// </summary>
    public sealed class NavChunkGraph
    {
        public const int ChunkSize = 32;
        private const int MaxPortalSpanCells = 16;

        public struct PortalEdge
        {
            public int ToPortal;
            public int ViaChunk;
            public float CostC1;
            public float CostC2;
            public float CostC3;

            public float GetCost(int clearanceTier)
            {
                if (clearanceTier <= 1) return CostC1;
                if (clearanceTier == 2) return CostC2;
                return CostC3;
            }
        }

        public sealed class PortalNode
        {
            public int Index;
            public int CellX;
            public int CellZ;
            public int ChunkA;
            public int ChunkB;
            public byte MaxClearance;
            public float HalfWidthCells;
            public bool IsActive = true;
            public readonly List<PortalEdge> Edges = new List<PortalEdge>(8);
        }

        public sealed class DomainGraph
        {
            private readonly NavChunkGraph _owner;
            private readonly string _domain;
            private readonly List<PortalNode> _portals = new List<PortalNode>(256);
            private readonly Stack<int> _freePortalIds = new Stack<int>(32);
            private readonly List<int>[] _portalsInChunk;
            private readonly List<int>[] _verticalBorderPortals;
            private readonly List<int>[] _horizontalBorderPortals;
            private readonly bool[] _dirtyIntraChunk;
            private readonly bool[] _dirtyVBorder;
            private readonly bool[] _dirtyHBorder;
            private bool _hasDirtyBorders;
            private bool _initialized;

            // Reusable bounded local Dijkstra buffers (box <= 36x36 = 1296 cells)
            private const int BoxPad = 2;
            private const int MaxBoxSide = ChunkSize + BoxPad * 2;
            private const int MaxBoxCells = MaxBoxSide * MaxBoxSide;
            private readonly float[] _dist = new float[MaxBoxCells];
            private readonly int[] _seenGen = new int[MaxBoxCells];
            private readonly bool[] _closed = new bool[MaxBoxCells];
            private float[] _heapF = new float[MaxBoxCells * 2];
            private int[] _heapNodes = new int[MaxBoxCells * 2];
            private int _heapCount;
            private int _localGen;

            public string Domain => _domain;
            public IReadOnlyList<PortalNode> Portals => _portals;

            internal DomainGraph(NavChunkGraph owner, string domain)
            {
                _owner = owner;
                _domain = domain;
                int totalChunks = owner.ChunksX * owner.ChunksZ;
                _portalsInChunk = new List<int>[totalChunks];
                _dirtyIntraChunk = new bool[totalChunks];
                for (int i = 0; i < totalChunks; i++)
                {
                    _portalsInChunk[i] = new List<int>(6);
                    _dirtyIntraChunk[i] = true;
                }

                int vCount = Math.Max(0, owner.ChunksX - 1) * owner.ChunksZ;
                int hCount = owner.ChunksX * Math.Max(0, owner.ChunksZ - 1);
                _verticalBorderPortals = new List<int>[vCount];
                _dirtyVBorder = new bool[vCount];
                for (int i = 0; i < vCount; i++) _verticalBorderPortals[i] = new List<int>(4);

                _horizontalBorderPortals = new List<int>[hCount];
                _dirtyHBorder = new bool[hCount];
                for (int i = 0; i < hCount; i++) _horizontalBorderPortals[i] = new List<int>(4);
            }

            public void EnsureInitialized()
            {
                if (_initialized)
                {
                    EnsureBordersFresh();
                    return;
                }

                _initialized = true;
                _owner._nav.EnsureClearanceBuilt();
                int cxCount = _owner.ChunksX;
                int czCount = _owner.ChunksZ;

                for (int cz = 0; cz < czCount; cz++)
                {
                    for (int bx = 0; bx < cxCount - 1; bx++)
                    {
                        BuildVerticalBorder(bx, cz);
                    }
                }
                for (int bz = 0; bz < czCount - 1; bz++)
                {
                    for (int cx = 0; cx < cxCount; cx++)
                    {
                        BuildHorizontalBorder(cx, bz);
                    }
                }
            }

            internal void MarkRegionDirty(int cMinX, int cMinZ, int cMaxX, int cMaxZ)
            {
                if (!_initialized) return;

                int cxCount = _owner.ChunksX;
                int czCount = _owner.ChunksZ;

                for (int cz = cMinZ; cz <= cMaxZ; cz++)
                {
                    for (int cx = cMinX; cx <= cMaxX; cx++)
                    {
                        _dirtyIntraChunk[cz * cxCount + cx] = true;
                    }
                }

                int bx0 = Math.Max(0, cMinX - 1);
                int bx1 = Math.Min(cxCount - 2, cMaxX);
                for (int cz = cMinZ; cz <= cMaxZ; cz++)
                {
                    for (int bx = bx0; bx <= bx1; bx++)
                    {
                        _dirtyVBorder[cz * (cxCount - 1) + bx] = true;
                        _hasDirtyBorders = true;
                    }
                }

                int bz0 = Math.Max(0, cMinZ - 1);
                int bz1 = Math.Min(czCount - 2, cMaxZ);
                for (int bz = bz0; bz <= bz1; bz++)
                {
                    for (int cx = cMinX; cx <= cMaxX; cx++)
                    {
                        _dirtyHBorder[bz * cxCount + cx] = true;
                        _hasDirtyBorders = true;
                    }
                }
            }

            public void EnsureBordersFresh()
            {
                if (!_hasDirtyBorders) return;
                _owner._nav.EnsureClearanceBuilt();
                int cxCount = _owner.ChunksX;

                for (int i = 0; i < _dirtyVBorder.Length; i++)
                {
                    if (!_dirtyVBorder[i]) continue;
                    _dirtyVBorder[i] = false;
                    int cz = i / (cxCount - 1);
                    int bx = i % (cxCount - 1);
                    ClearBorderPortals(_verticalBorderPortals[i]);
                    BuildVerticalBorder(bx, cz);
                }

                for (int i = 0; i < _dirtyHBorder.Length; i++)
                {
                    if (!_dirtyHBorder[i]) continue;
                    _dirtyHBorder[i] = false;
                    int bz = i / cxCount;
                    int cx = i % cxCount;
                    ClearBorderPortals(_horizontalBorderPortals[i]);
                    BuildHorizontalBorder(cx, bz);
                }

                _hasDirtyBorders = false;
            }

            public void EnsureChunkReady(int chunkIdx)
            {
                EnsureInitialized();
                if (chunkIdx < 0 || chunkIdx >= _dirtyIntraChunk.Length) return;
                if (!_dirtyIntraChunk[chunkIdx]) return;
                _dirtyIntraChunk[chunkIdx] = false;

                var chunkPortals = _portalsInChunk[chunkIdx];
                for (int i = 0; i < chunkPortals.Count; i++)
                {
                    var p = _portals[chunkPortals[i]];
                    for (int e = p.Edges.Count - 1; e >= 0; e--)
                    {
                        if (p.Edges[e].ViaChunk == chunkIdx) p.Edges.RemoveAt(e);
                    }
                }

                if (chunkPortals.Count <= 1) return;

                int cx = chunkIdx % _owner.ChunksX;
                int cz = chunkIdx / _owner.ChunksX;
                int x0 = cx * ChunkSize;
                int z0 = cz * ChunkSize;
                int x1 = Math.Min(_owner._nav.Width - 1, x0 + ChunkSize - 1);
                int z1 = Math.Min(_owner._nav.Height - 1, z0 + ChunkSize - 1);

                if (IsChunkUniformOpen(x0, z0, x1, z1, out float uniformSurfFactor))
                {
                    for (int i = 0; i < chunkPortals.Count; i++)
                    {
                        var pa = _portals[chunkPortals[i]];
                        if (!pa.IsActive) continue;
                        for (int j = i + 1; j < chunkPortals.Count; j++)
                        {
                            var pb = _portals[chunkPortals[j]];
                            if (!pb.IsActive) continue;
                            float cost = OctileDistance(pa.CellX, pa.CellZ, pb.CellX, pb.CellZ) * uniformSurfFactor;
                            pa.Edges.Add(new PortalEdge { ToPortal = pb.Index, ViaChunk = chunkIdx, CostC1 = cost, CostC2 = cost, CostC3 = cost });
                            pb.Edges.Add(new PortalEdge { ToPortal = pa.Index, ViaChunk = chunkIdx, CostC1 = cost, CostC2 = cost, CostC3 = cost });
                        }
                    }
                    return;
                }

                // Compute exact intra-chunk distances for tiers 1, 2, 3
                var nav = _owner._nav;
                int bMinX = Math.Max(0, x0 - BoxPad);
                int bMinZ = Math.Max(0, z0 - BoxPad);
                int bMaxX = Math.Min(nav.Width - 1, x1 + BoxPad);
                int bMaxZ = Math.Min(nav.Height - 1, z1 + BoxPad);

                int pCount = chunkPortals.Count;
                float[,] costT1 = new float[pCount, pCount];
                float[,] costT2 = new float[pCount, pCount];
                float[,] costT3 = new float[pCount, pCount];
                for (int a = 0; a < pCount; a++)
                {
                    for (int b = 0; b < pCount; b++)
                    {
                        costT1[a, b] = float.PositiveInfinity;
                        costT2[a, b] = float.PositiveInfinity;
                        costT3[a, b] = float.PositiveInfinity;
                    }
                }

                for (int i = 0; i < pCount; i++)
                {
                    var pa = _portals[chunkPortals[i]];
                    if (!pa.IsActive) continue;

                    for (int tier = 1; tier <= 3; tier++)
                    {
                        if (pa.MaxClearance < tier) continue;
                        RunBoundedDijkstra(pa.CellX, pa.CellZ, bMinX, bMinZ, bMaxX, bMaxZ, tier, allowStartEscape: false);
                        int bw = bMaxX - bMinX + 1;
                        var table = tier == 1 ? costT1 : (tier == 2 ? costT2 : costT3);
                        for (int j = i + 1; j < pCount; j++)
                        {
                            var pb = _portals[chunkPortals[j]];
                            if (!pb.IsActive || pb.MaxClearance < tier) continue;
                            if (pb.CellX < bMinX || pb.CellX > bMaxX || pb.CellZ < bMinZ || pb.CellZ > bMaxZ) continue;
                            int bIdx = (pb.CellZ - bMinZ) * bw + (pb.CellX - bMinX);
                            if (_seenGen[bIdx] == _localGen && !float.IsPositiveInfinity(_dist[bIdx]))
                            {
                                table[i, j] = _dist[bIdx];
                                table[j, i] = _dist[bIdx];
                            }
                        }
                    }
                }

                for (int i = 0; i < pCount; i++)
                {
                    var pa = _portals[chunkPortals[i]];
                    if (!pa.IsActive) continue;
                    for (int j = i + 1; j < pCount; j++)
                    {
                        var pb = _portals[chunkPortals[j]];
                        if (!pb.IsActive) continue;
                        float c1 = costT1[i, j];
                        float c2 = costT2[i, j];
                        float c3 = costT3[i, j];
                        if (float.IsPositiveInfinity(c1) && float.IsPositiveInfinity(c2) && float.IsPositiveInfinity(c3))
                        {
                            continue;
                        }
                        pa.Edges.Add(new PortalEdge { ToPortal = pb.Index, ViaChunk = chunkIdx, CostC1 = c1, CostC2 = c2, CostC3 = c3 });
                        pb.Edges.Add(new PortalEdge { ToPortal = pa.Index, ViaChunk = chunkIdx, CostC1 = c1, CostC2 = c2, CostC3 = c3 });
                    }
                }
            }

            public void ComputeLocalPortalReachability(
                Int2 cell,
                int chunkIdx,
                int reqClearance,
                List<(int PortalIdx, float Cost)> outLinks,
                bool allowStartEscape = true)
            {
                outLinks.Clear();
                EnsureInitialized();
                if (chunkIdx < 0 || chunkIdx >= _portalsInChunk.Length) return;

                var portals = _portalsInChunk[chunkIdx];
                if (portals.Count == 0) return;

                var nav = _owner._nav;
                int cx = chunkIdx % _owner.ChunksX;
                int cz = chunkIdx / _owner.ChunksX;
                int x0 = cx * ChunkSize;
                int z0 = cz * ChunkSize;
                int x1 = Math.Min(nav.Width - 1, x0 + ChunkSize - 1);
                int z1 = Math.Min(nav.Height - 1, z0 + ChunkSize - 1);

                if (nav.GetClearance(cell.X, cell.Y, _domain) >= reqClearance &&
                    IsChunkUniformOpen(x0, z0, x1, z1, out float uniformSurfFactor))
                {
                    for (int i = 0; i < portals.Count; i++)
                    {
                        var p = _portals[portals[i]];
                        if (!p.IsActive || p.MaxClearance < reqClearance) continue;
                        outLinks.Add((p.Index, OctileDistance(cell.X, cell.Y, p.CellX, p.CellZ) * uniformSurfFactor));
                    }
                    return;
                }

                int bMinX = Math.Max(0, x0 - BoxPad);
                int bMinZ = Math.Max(0, z0 - BoxPad);
                int bMaxX = Math.Min(nav.Width - 1, x1 + BoxPad);
                int bMaxZ = Math.Min(nav.Height - 1, z1 + BoxPad);
                RunBoundedDijkstra(cell.X, cell.Y, bMinX, bMinZ, bMaxX, bMaxZ, reqClearance, allowStartEscape);

                int bw = bMaxX - bMinX + 1;
                for (int i = 0; i < portals.Count; i++)
                {
                    var p = _portals[portals[i]];
                    if (!p.IsActive || p.MaxClearance < reqClearance) continue;
                    if (p.CellX < bMinX || p.CellX > bMaxX || p.CellZ < bMinZ || p.CellZ > bMaxZ) continue;
                    int bIdx = (p.CellZ - bMinZ) * bw + (p.CellX - bMinX);
                    if (_seenGen[bIdx] == _localGen && !float.IsPositiveInfinity(_dist[bIdx]))
                    {
                        outLinks.Add((p.Index, _dist[bIdx]));
                    }
                }
            }

            private void ClearBorderPortals(List<int> borderList)
            {
                for (int i = 0; i < borderList.Count; i++)
                {
                    int pid = borderList[i];
                    var p = _portals[pid];
                    p.IsActive = false;
                    p.Edges.Clear();
                    if (p.ChunkA >= 0 && p.ChunkA < _portalsInChunk.Length)
                    {
                        _portalsInChunk[p.ChunkA].Remove(pid);
                        _dirtyIntraChunk[p.ChunkA] = true;
                    }
                    if (p.ChunkB >= 0 && p.ChunkB < _portalsInChunk.Length)
                    {
                        _portalsInChunk[p.ChunkB].Remove(pid);
                        _dirtyIntraChunk[p.ChunkB] = true;
                    }
                    _freePortalIds.Push(pid);
                }
                borderList.Clear();
            }

            private void BuildVerticalBorder(int bx, int cz)
            {
                var nav = _owner._nav;
                int xRight = (bx + 1) * ChunkSize;
                int xLeft = xRight - 1;
                if (xRight >= nav.Width) return;

                int zStart = cz * ChunkSize;
                int zEnd = Math.Min(nav.Height - 1, zStart + ChunkSize - 1);
                int chunkA = cz * _owner.ChunksX + bx;
                int chunkB = chunkA + 1;
                var borderList = _verticalBorderPortals[cz * (_owner.ChunksX - 1) + bx];
                _dirtyIntraChunk[chunkA] = true;
                _dirtyIntraChunk[chunkB] = true;

                int z = zStart;
                while (z <= zEnd)
                {
                    int c = Math.Min(nav.GetClearance(xLeft, z, _domain), nav.GetClearance(xRight, z, _domain));
                    if (c <= 0)
                    {
                        z++;
                        continue;
                    }

                    int runStart = z;
                    int runEnd = z;
                    while (runEnd + 1 <= zEnd && (runEnd - runStart + 1) < MaxPortalSpanCells)
                    {
                        int nc = Math.Min(nav.GetClearance(xLeft, runEnd + 1, _domain), nav.GetClearance(xRight, runEnd + 1, _domain));
                        if (nc <= 0) break;
                        runEnd++;
                    }

                    int bestClear = 0;
                    int bestSum = 0;
                    int bestCount = 0;
                    for (int k = runStart; k <= runEnd; k++)
                    {
                        int kc = Math.Min(nav.GetClearance(xLeft, k, _domain), nav.GetClearance(xRight, k, _domain));
                        if (kc > bestClear)
                        {
                            bestClear = kc;
                            bestSum = k;
                            bestCount = 1;
                        }
                        else if (kc == bestClear)
                        {
                            bestSum += k;
                            bestCount++;
                        }
                    }

                    int portalZ = bestCount > 0 ? bestSum / bestCount : (runStart + runEnd) / 2;
                    int pLeft = nav.GetClearance(xLeft, portalZ, _domain);
                    int pRight = nav.GetClearance(xRight, portalZ, _domain);
                    int portalX = pRight >= pLeft ? xRight : xLeft;
                    float halfW = (runEnd - runStart + 1) * 0.5f;
                    AddPortal(portalX, portalZ, chunkA, chunkB, (byte)Math.Min(255, bestClear), halfW, borderList);
                    z = runEnd + 1;
                }
            }

            private void BuildHorizontalBorder(int cx, int bz)
            {
                var nav = _owner._nav;
                int zTop = (bz + 1) * ChunkSize;
                int zBot = zTop - 1;
                if (zTop >= nav.Height) return;

                int xStart = cx * ChunkSize;
                int xEnd = Math.Min(nav.Width - 1, xStart + ChunkSize - 1);
                int chunkA = bz * _owner.ChunksX + cx;
                int chunkB = chunkA + _owner.ChunksX;
                var borderList = _horizontalBorderPortals[bz * _owner.ChunksX + cx];
                _dirtyIntraChunk[chunkA] = true;
                _dirtyIntraChunk[chunkB] = true;

                int x = xStart;
                while (x <= xEnd)
                {
                    int c = Math.Min(nav.GetClearance(x, zBot, _domain), nav.GetClearance(x, zTop, _domain));
                    if (c <= 0)
                    {
                        x++;
                        continue;
                    }

                    int runStart = x;
                    int runEnd = x;
                    while (runEnd + 1 <= xEnd && (runEnd - runStart + 1) < MaxPortalSpanCells)
                    {
                        int nc = Math.Min(nav.GetClearance(runEnd + 1, zBot, _domain), nav.GetClearance(runEnd + 1, zTop, _domain));
                        if (nc <= 0) break;
                        runEnd++;
                    }

                    int bestClear = 0;
                    int bestSum = 0;
                    int bestCount = 0;
                    for (int k = runStart; k <= runEnd; k++)
                    {
                        int kc = Math.Min(nav.GetClearance(k, zBot, _domain), nav.GetClearance(k, zTop, _domain));
                        if (kc > bestClear)
                        {
                            bestClear = kc;
                            bestSum = k;
                            bestCount = 1;
                        }
                        else if (kc == bestClear)
                        {
                            bestSum += k;
                            bestCount++;
                        }
                    }

                    int portalX = bestCount > 0 ? bestSum / bestCount : (runStart + runEnd) / 2;
                    int pBot = nav.GetClearance(portalX, zBot, _domain);
                    int pTop = nav.GetClearance(portalX, zTop, _domain);
                    int portalZ = pTop >= pBot ? zTop : zBot;
                    float halfW = (runEnd - runStart + 1) * 0.5f;
                    AddPortal(portalX, portalZ, chunkA, chunkB, (byte)Math.Min(255, bestClear), halfW, borderList);
                    x = runEnd + 1;
                }
            }

            private void AddPortal(int cellX, int cellZ, int chunkA, int chunkB, byte maxClearance, float halfW, List<int> borderList)
            {
                PortalNode node;
                if (_freePortalIds.Count > 0)
                {
                    int reuseId = _freePortalIds.Pop();
                    node = _portals[reuseId];
                    node.IsActive = true;
                    node.Edges.Clear();
                }
                else
                {
                    node = new PortalNode { Index = _portals.Count };
                    _portals.Add(node);
                }

                node.CellX = cellX;
                node.CellZ = cellZ;
                node.ChunkA = chunkA;
                node.ChunkB = chunkB;
                node.MaxClearance = maxClearance;
                node.HalfWidthCells = halfW;

                borderList.Add(node.Index);
                _portalsInChunk[chunkA].Add(node.Index);
                _portalsInChunk[chunkB].Add(node.Index);
            }

            private bool IsChunkUniformOpen(int x0, int z0, int x1, int z1, out float uniformSurfFactor)
            {
                var nav = _owner._nav;
                uniformSurfFactor = nav.GetMovementCostFactor(x0, z0);
                for (int z = z0; z <= z1; z++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        if (nav.GetClearance(x, z, _domain) < 3) return false;
                        if (Math.Abs(nav.GetMovementCostFactor(x, z) - uniformSurfFactor) > 0.01f) return false;
                    }
                }
                return true;
            }

            private static readonly int[] Dx = { 1, -1, 0, 0, 1, 1, -1, -1 };
            private static readonly int[] Dz = { 0, 0, 1, -1, 1, -1, 1, -1 };
            private static readonly float[] StepLen = { 1f, 1f, 1f, 1f, 1.4142135f, 1.4142135f, 1.4142135f, 1.4142135f };

            private void RunBoundedDijkstra(
                int sx, int sz,
                int bMinX, int bMinZ, int bMaxX, int bMaxZ,
                int reqClearance,
                bool allowStartEscape)
            {
                if (sx < bMinX || sx > bMaxX || sz < bMinZ || sz > bMaxZ) return;
                int bw = bMaxX - bMinX + 1;
                int bh = bMaxZ - bMinZ + 1;
                int total = bw * bh;
                if (total <= 0 || total > MaxBoxCells) return;

                _localGen++;
                if (_localGen == int.MaxValue)
                {
                    Array.Clear(_seenGen, 0, _seenGen.Length);
                    _localGen = 1;
                }
                _heapCount = 0;

                int startLocal = (sz - bMinZ) * bw + (sx - bMinX);
                _seenGen[startLocal] = _localGen;
                _closed[startLocal] = false;
                _dist[startLocal] = 0f;
                PushHeap(startLocal, 0f);

                var nav = _owner._nav;
                while (_heapCount > 0)
                {
                    int cur = PopHeap();
                    if (_closed[cur]) continue;
                    _closed[cur] = true;

                    int lx = cur % bw;
                    int lz = cur / bw;
                    int wx = bMinX + lx;
                    int wz = bMinZ + lz;
                    int curClear = nav.GetClearance(wx, wz, _domain);
                    float curDist = _dist[cur];

                    for (int d = 0; d < 8; d++)
                    {
                        int nwx = wx + Dx[d];
                        int nwz = wz + Dz[d];
                        if (nwx < bMinX || nwx > bMaxX || nwz < bMinZ || nwz > bMaxZ) continue;

                        int nlx = nwx - bMinX;
                        int nlz = nwz - bMinZ;
                        int nLocal = nlz * bw + nlx;
                        if (_seenGen[nLocal] == _localGen && _closed[nLocal]) continue;

                        int nc = nav.GetClearance(nwx, nwz, _domain);
                        if (nc <= 0) continue;
                        if (nc < reqClearance && !(allowStartEscape && curClear < reqClearance && nc > curClear)) continue;

                        if (d >= 4)
                        {
                            int c1 = nav.GetClearance(wx + Dx[d], wz, _domain);
                            int c2 = nav.GetClearance(wx, wz + Dz[d], _domain);
                            if (c1 <= 0 || c2 <= 0) continue;
                            if ((c1 < reqClearance && !(allowStartEscape && curClear < reqClearance && c1 > curClear)) ||
                                (c2 < reqClearance && !(allowStartEscape && curClear < reqClearance && c2 > curClear)))
                            {
                                continue;
                            }
                        }

                        float nd = curDist + StepLen[d] * nav.GetMovementCostFactor(nwx, nwz);
                        if (_seenGen[nLocal] != _localGen || nd < _dist[nLocal])
                        {
                            _seenGen[nLocal] = _localGen;
                            _closed[nLocal] = false;
                            _dist[nLocal] = nd;
                            PushHeap(nLocal, nd);
                        }
                    }
                }
            }

            private void PushHeap(int node, float f)
            {
                if (_heapCount >= _heapNodes.Length)
                {
                    int newLen = Math.Max(64, _heapNodes.Length * 2);
                    Array.Resize(ref _heapNodes, newLen);
                    Array.Resize(ref _heapF, newLen);
                }
                int i = _heapCount++;
                _heapNodes[i] = node;
                _heapF[i] = f;
                while (i > 0)
                {
                    int p = (i - 1) >> 1;
                    if (_heapF[p] <= _heapF[i]) break;
                    (_heapNodes[p], _heapNodes[i]) = (_heapNodes[i], _heapNodes[p]);
                    (_heapF[p], _heapF[i]) = (_heapF[i], _heapF[p]);
                    i = p;
                }
            }

            private int PopHeap()
            {
                int top = _heapNodes[0];
                _heapCount--;
                if (_heapCount > 0)
                {
                    _heapNodes[0] = _heapNodes[_heapCount];
                    _heapF[0] = _heapF[_heapCount];
                    int i = 0;
                    while (true)
                    {
                        int l = (i << 1) + 1;
                        if (l >= _heapCount) break;
                        int r = l + 1;
                        int sm = (r < _heapCount && _heapF[r] < _heapF[l]) ? r : l;
                        if (_heapF[i] <= _heapF[sm]) break;
                        (_heapNodes[i], _heapNodes[sm]) = (_heapNodes[sm], _heapNodes[i]);
                        (_heapF[i], _heapF[sm]) = (_heapF[sm], _heapF[i]);
                        i = sm;
                    }
                }
                return top;
            }
        }

        private readonly NavStaticGrid _nav;
        private readonly int[] _chunkVersions;
        private readonly DomainGraph[] _domains = new DomainGraph[3];

        public int ChunksX { get; }
        public int ChunksZ { get; }
        public int GraphRevision { get; private set; } = 1;

        public NavChunkGraph(NavStaticGrid nav)
        {
            _nav = nav ?? throw new ArgumentNullException(nameof(nav));
            ChunksX = Math.Max(1, (nav.Width + ChunkSize - 1) / ChunkSize);
            ChunksZ = Math.Max(1, (nav.Height + ChunkSize - 1) / ChunkSize);
            _chunkVersions = new int[ChunksX * ChunksZ];
            for (int i = 0; i < _chunkVersions.Length; i++) _chunkVersions[i] = 1;
        }

        public int WorldCellToChunkIndex(int cx, int cz)
        {
            int ccx = Math.Max(0, Math.Min(ChunksX - 1, cx / ChunkSize));
            int ccz = Math.Max(0, Math.Min(ChunksZ - 1, cz / ChunkSize));
            return ccz * ChunksX + ccx;
        }

        public int GetChunkVersion(int chunkIdx)
        {
            return chunkIdx >= 0 && chunkIdx < _chunkVersions.Length ? _chunkVersions[chunkIdx] : 0;
        }

        public DomainGraph GetDomainGraph(string domain)
        {
            int idx = ResolveDomainIndex(domain);
            string canonical = idx == 1 ? "Naval" : (idx == 2 ? "Amphibious" : "Land");
            var dg = _domains[idx] ?? (_domains[idx] = new DomainGraph(this, canonical));
            dg.EnsureInitialized();
            return dg;
        }

        private int _prewarmDomainCursor;
        private int _prewarmChunkCursor;
        private static readonly int[] PrewarmDomainOrder = { 2, 0, 1 }; // Amphibious -> Land -> Naval

        public bool IsFullPrewarmComplete => _prewarmDomainCursor >= PrewarmDomainOrder.Length;

        /// <summary>
        /// Pre-initializes all 3 domain portal graphs (Land / Naval / Amphibious) in parallel off the main thread
        /// during map loading (~79ms on 1025x1025), then lets TickIncrementalPrewarm finish intra-chunk edges
        /// in tiny 1.5ms frame slices during early gameplay with zero load stall and zero first-water hitch!
        /// </summary>
        public void PrewarmAllDomains()
        {
            _nav.EnsureClearanceBuilt();
            string[] domains = { "Land", "Naval", "Amphibious" };
            for (int d = 0; d < domains.Length; d++)
            {
                int idx = ResolveDomainIndex(domains[d]);
                _domains[idx] ??= new DomainGraph(this, domains[d]);
            }

            System.Threading.Tasks.Parallel.For(0, 3, idx =>
            {
                _domains[idx].EnsureInitialized();
            });
            _prewarmDomainCursor = 0;
            _prewarmChunkCursor = 0;
        }

        public void TickIncrementalPrewarm(double maxBudgetMs = 1.5)
        {
            if (_prewarmDomainCursor >= PrewarmDomainOrder.Length) return;
            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            long maxTicks = (long)(maxBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            int totalChunks = ChunksX * ChunksZ;

            while (_prewarmDomainCursor < PrewarmDomainOrder.Length)
            {
                int domIdx = PrewarmDomainOrder[_prewarmDomainCursor];
                var dg = _domains[domIdx];
                if (dg == null)
                {
                    string canonical = domIdx == 1 ? "Naval" : (domIdx == 2 ? "Amphibious" : "Land");
                    dg = _domains[domIdx] = new DomainGraph(this, canonical);
                    dg.EnsureInitialized();
                }

                while (_prewarmChunkCursor < totalChunks)
                {
                    dg.EnsureChunkReady(_prewarmChunkCursor++);
                    if ((System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) >= maxTicks)
                    {
                        return;
                    }
                }

                _prewarmDomainCursor++;
                _prewarmChunkCursor = 0;
            }
        }

        internal void InvalidateCellRect(int minX, int minZ, int maxX, int maxZ)
        {
            int cMinX = Math.Max(0, Math.Min(ChunksX - 1, minX / ChunkSize));
            int cMaxX = Math.Max(0, Math.Min(ChunksX - 1, maxX / ChunkSize));
            int cMinZ = Math.Max(0, Math.Min(ChunksZ - 1, minZ / ChunkSize));
            int cMaxZ = Math.Max(0, Math.Min(ChunksZ - 1, maxZ / ChunkSize));

            for (int cz = cMinZ; cz <= cMaxZ; cz++)
            {
                int row = cz * ChunksX;
                for (int cx = cMinX; cx <= cMaxX; cx++)
                {
                    _chunkVersions[row + cx]++;
                }
            }

            GraphRevision++;
            for (int i = 0; i < _domains.Length; i++)
            {
                _domains[i]?.MarkRegionDirty(cMinX, cMinZ, cMaxX, cMaxZ);
            }
        }

        public static float OctileDistance(int x0, int z0, int x1, int z1)
        {
            int dx = Math.Abs(x1 - x0);
            int dz = Math.Abs(z1 - z0);
            int minD = Math.Min(dx, dz);
            int maxD = Math.Max(dx, dz);
            return minD * 1.4142135f + (maxD - minD);
        }

        public static int ResolveDomainIndex(string domain)
        {
            if (string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(domain, "Amphibious", StringComparison.OrdinalIgnoreCase)) return 2;
            return 0;
        }
    }
}
