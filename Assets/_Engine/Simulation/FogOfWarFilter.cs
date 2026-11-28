using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;
using Newtonsoft.Json;

namespace Cnc.Simulation
{
    public enum VisibilityState : byte
    {
        Unexplored = 0,
        Explored = 1,
        Visible = 2
    }

    public sealed class SimEntitySnapshot
    {
        [JsonProperty("entityId")] public int EntityId { get; init; }
        [JsonProperty("defId")] public string DefId { get; init; } = string.Empty;
        [JsonProperty("ownerSeatId")] public int OwnerSeatId { get; init; }
        [JsonProperty("category")] public string Category { get; init; } = "Vehicle";
        [JsonProperty("isStructure")] public bool IsStructure { get; init; }
        [JsonProperty("isStealth")] public bool IsStealth { get; init; }
        [JsonProperty("position")] public Float3 Position { get; init; }
        [JsonProperty("hp")] public float Hp { get; init; }
        [JsonProperty("maxHp")] public float MaxHp { get; init; }
        [JsonProperty("isUnderAttack")] public bool IsUnderAttack { get; init; }
    }

    public sealed class ObservedEntity
    {
        [JsonProperty("entityId")] public int EntityId { get; init; }
        [JsonProperty("defId")] public string DefId { get; init; } = string.Empty;
        [JsonProperty("ownerSeatId")] public int OwnerSeatId { get; init; }
        [JsonProperty("category")] public string Category { get; init; } = "Vehicle";
        [JsonProperty("isStructure")] public bool IsStructure { get; init; }
        [JsonProperty("position")] public Float3 Position { get; init; }
        [JsonProperty("hp")] public float Hp { get; init; }
        [JsonProperty("maxHp")] public float MaxHp { get; init; }
        [JsonProperty("isStaleGhost")] public bool IsStaleGhost { get; init; }
        [JsonProperty("staleSec")] public float StaleSec { get; init; }
    }

    /// <summary>
    /// Per-seat authoritative Fog-of-War grid, high-ground Line-of-Sight raycaster,
    /// stealth detector grid, and last-seen structure ghost memory.
    /// Packs VisibilityState (2 bits) and StealthDetected (bit 2) into 1 byte per cell,
    /// with optional CellStride (>= 2 on 2048m grand maps) to decouple FoW resolution from 1m pathfinding.
    /// </summary>
    public sealed class SeatFogOfWar
    {
        private const byte VisMask = 0x03;
        private const byte StealthBit = 0x04;

        private readonly byte[] _packedCells;
        private readonly ushort[] _visRefCounts;
        private readonly ushort[] _detRefCounts;
        // BAR-style observer-cell deduplication: keyed by (fogCellIdx, radiusCells, isAir) so 50 units on the same cell stamp vision ONCE!
        private readonly Dictionary<long, ObserverCellStamp> _cellStamps = new Dictionary<long, ObserverCellStamp>(256);
        private readonly Dictionary<long, ObserverDetStamp> _detStamps = new Dictionary<long, ObserverDetStamp>(64);
        private readonly List<long> _staleKeys = new List<long>(64);
        private readonly Dictionary<int, (SimEntitySnapshot Snapshot, float LastSeenSec)> _rememberedStructures =
            new Dictionary<int, (SimEntitySnapshot, float)>();
        private static readonly Dictionary<int, Int2[]> s_circleOffsetCache = new Dictionary<int, Int2[]>(32);
        private bool _hasActiveBounds;
        private int _activeMinX;
        private int _activeMaxX;
        private int _activeMinZ;
        private int _activeMaxZ;
        private int _incrementalStampToken;

        private sealed class ObserverCellStamp
        {
            public int CellX;
            public int CellZ;
            public int RadiusCells;
            public bool UsedCircleFastPath;
            public int LastToken;
            public readonly List<int> CustomVisCells = new List<int>(64);
        }

        private sealed class ObserverDetStamp
        {
            public int CellX;
            public int CellZ;
            public int DetRadiusCells;
            public int LastToken;
        }

        public int SeatId { get; }
        public int GridWidth { get; }
        public int GridHeight { get; }
        public int CellStride { get; }
        public int Revision { get; private set; }

        public SeatFogOfWar(int seatId, int gridWidth, int gridHeight, int cellStride = 1)
        {
            SeatId = seatId;
            GridWidth = Math.Max(1, gridWidth);
            GridHeight = Math.Max(1, gridHeight);
            CellStride = Math.Max(1, cellStride);
            _packedCells = new byte[GridWidth * GridHeight];
            _visRefCounts = new ushort[GridWidth * GridHeight];
            _detRefCounts = new ushort[GridWidth * GridHeight];
        }

        public Int2 TerrainToFogCell(int terrainX, int terrainZ)
        {
            int fx = CellStride == 1 ? terrainX : terrainX / CellStride;
            int fz = CellStride == 1 ? terrainZ : terrainZ / CellStride;
            fx = Math.Max(0, Math.Min(GridWidth - 1, fx));
            fz = Math.Max(0, Math.Min(GridHeight - 1, fz));
            return new Int2(fx, fz);
        }

        public VisibilityState GetCellVisibility(int x, int z)
        {
            if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight)
            {
                return VisibilityState.Unexplored;
            }
            return (VisibilityState)(_packedCells[z * GridWidth + x] & VisMask);
        }

        public bool IsStealthDetectedAt(int x, int z)
        {
            if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight) return false;
            return (_packedCells[z * GridWidth + x] & StealthBit) != 0;
        }

        public void CopyVisibilityBytes(byte[] destination)
        {
            if (destination == null || destination.Length < _packedCells.Length) return;
            for (int i = 0; i < _packedCells.Length; i++)
            {
                destination[i] = (byte)(_packedCells[i] & VisMask);
            }
        }

        public void BeginVisionRefresh()
        {
            if (_cellStamps.Count > 0 || _detStamps.Count > 0)
            {
                _cellStamps.Clear();
                _detStamps.Clear();
                Array.Clear(_visRefCounts, 0, _visRefCounts.Length);
                Array.Clear(_detRefCounts, 0, _detRefCounts.Length);
            }
            if (_hasActiveBounds)
            {
                for (int z = _activeMinZ; z <= _activeMaxZ; z++)
                {
                    int row = z * GridWidth;
                    for (int x = _activeMinX; x <= _activeMaxX; x++)
                    {
                        int idx = row + x;
                        byte v = (byte)(_packedCells[idx] & VisMask);
                        if (v == (byte)VisibilityState.Visible)
                        {
                            v = (byte)VisibilityState.Explored;
                        }
                        _packedCells[idx] = v;
                    }
                }
                _hasActiveBounds = false;
            }
            Revision++;
        }

        /// <summary>
        /// BAR-style observer-cell deduplicated incremental FoW update:
        /// multiple units sharing a fog cell (or stationary units) hit a single O(1) dictionary lookup (~15ns);
        /// only frontier cells entering/leaving occupied state touch the visibility grid!
        /// </summary>
        public void BeginIncrementalVisionUpdate()
        {
            _incrementalStampToken++;
        }

        public void SyncEntityVisionIncremental(
            int entityId,
            ITerrainSampler terrain,
            NavStaticGrid nav,
            int centerX,
            int centerZ,
            int radiusCells,
            int detRadiusCells,
            float observerElevationMeters,
            bool ignoreTerrainOcclusion,
            float cliffBlockDeltaMeters = 2.8f)
        {
            radiusCells = Math.Max(1, Math.Min(128, radiusCells));
            detRadiusCells = Math.Max(0, Math.Min(128, detRadiusCells));
            int cellIdx = centerZ * GridWidth + centerX;
            long visKey = ((long)cellIdx << 16) | ((uint)radiusCells << 1) | (ignoreTerrainOcclusion ? 1u : 0u);

            bool changedAny = false;
            if (_cellStamps.TryGetValue(visKey, out var existingStamp))
            {
                existingStamp.LastToken = _incrementalStampToken;
            }
            else
            {
                var stamp = new ObserverCellStamp
                {
                    CellX = centerX,
                    CellZ = centerZ,
                    RadiusCells = radiusCells,
                    LastToken = _incrementalStampToken
                };

                bool needLos = terrain != null && !ignoreTerrainOcclusion &&
                    CircleMayHaveOcclusion(terrain, nav, centerX, centerZ, radiusCells, observerElevationMeters + cliffBlockDeltaMeters);
                stamp.UsedCircleFastPath = !needLos;

                int minX = Math.Max(0, centerX - radiusCells);
                int maxX = Math.Min(GridWidth - 1, centerX + radiusCells);
                int minZ = Math.Max(0, centerZ - radiusCells);
                int maxZ = Math.Min(GridHeight - 1, centerZ + radiusCells);
                ExpandActiveBounds(minX, maxX, minZ, maxZ);

                if (!needLos)
                {
                    var offsets = GetCircleOffsets(radiusCells);
                    for (int i = 0; i < offsets.Length; i++)
                    {
                        int x = centerX + offsets[i].X;
                        int z = centerZ + offsets[i].Y;
                        if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight) continue;
                        int idx = z * GridWidth + x;
                        if (_visRefCounts[idx] == 0)
                        {
                            _packedCells[idx] = (byte)((_packedCells[idx] & ~VisMask) | (byte)VisibilityState.Visible);
                            changedAny = true;
                        }
                        if (_visRefCounts[idx] < ushort.MaxValue) _visRefCounts[idx]++;
                    }
                }
                else
                {
                    int r2 = radiusCells * radiusCells;
                    float maxVisH = observerElevationMeters + cliffBlockDeltaMeters;
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        int dz = z - centerZ;
                        int row = z * GridWidth;
                        for (int x = minX; x <= maxX; x++)
                        {
                            int dx = x - centerX;
                            if (dx * dx + dz * dz > r2) continue;
                            if (HasLineOfSight(terrain, nav, centerX, centerZ, x, z, maxVisH, CellStride))
                            {
                                int idx = row + x;
                                stamp.CustomVisCells.Add(idx);
                                if (_visRefCounts[idx] == 0)
                                {
                                    _packedCells[idx] = (byte)((_packedCells[idx] & ~VisMask) | (byte)VisibilityState.Visible);
                                    changedAny = true;
                                }
                                if (_visRefCounts[idx] < ushort.MaxValue) _visRefCounts[idx]++;
                            }
                        }
                    }
                }

                _cellStamps[visKey] = stamp;
            }

            if (detRadiusCells > 0)
            {
                long detKey = ((long)cellIdx << 16) | (uint)detRadiusCells;
                if (_detStamps.TryGetValue(detKey, out var detStamp))
                {
                    detStamp.LastToken = _incrementalStampToken;
                }
                else
                {
                    _detStamps[detKey] = new ObserverDetStamp
                    {
                        CellX = centerX,
                        CellZ = centerZ,
                        DetRadiusCells = detRadiusCells,
                        LastToken = _incrementalStampToken
                    };
                    var detOffsets = GetCircleOffsets(detRadiusCells);
                    for (int i = 0; i < detOffsets.Length; i++)
                    {
                        int x = centerX + detOffsets[i].X;
                        int z = centerZ + detOffsets[i].Y;
                        if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight) continue;
                        int idx = z * GridWidth + x;
                        if (_detRefCounts[idx] == 0) _packedCells[idx] |= StealthBit;
                        if (_detRefCounts[idx] < ushort.MaxValue) _detRefCounts[idx]++;
                    }
                }
            }

            if (changedAny) Revision++;
        }

        public void EndIncrementalVisionUpdate()
        {
            bool changedAny = false;

            if (_cellStamps.Count > 0)
            {
                _staleKeys.Clear();
                foreach (var kvp in _cellStamps)
                {
                    if (kvp.Value.LastToken != _incrementalStampToken)
                    {
                        _staleKeys.Add(kvp.Key);
                    }
                }
                for (int i = 0; i < _staleKeys.Count; i++)
                {
                    long k = _staleKeys[i];
                    if (_cellStamps.TryGetValue(k, out var stamp))
                    {
                        if (RemoveVisStampFromGrid(stamp)) changedAny = true;
                        _cellStamps.Remove(k);
                    }
                }
            }

            if (_detStamps.Count > 0)
            {
                _staleKeys.Clear();
                foreach (var kvp in _detStamps)
                {
                    if (kvp.Value.LastToken != _incrementalStampToken)
                    {
                        _staleKeys.Add(kvp.Key);
                    }
                }
                for (int i = 0; i < _staleKeys.Count; i++)
                {
                    long k = _staleKeys[i];
                    if (_detStamps.TryGetValue(k, out var det))
                    {
                        var detOffsets = GetCircleOffsets(det.DetRadiusCells);
                        for (int j = 0; j < detOffsets.Length; j++)
                        {
                            int x = det.CellX + detOffsets[j].X;
                            int z = det.CellZ + detOffsets[j].Y;
                            if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight) continue;
                            int idx = z * GridWidth + x;
                            if (_detRefCounts[idx] > 0)
                            {
                                _detRefCounts[idx]--;
                                if (_detRefCounts[idx] == 0) _packedCells[idx] = (byte)(_packedCells[idx] & ~StealthBit);
                            }
                        }
                        _detStamps.Remove(k);
                    }
                }
            }

            if (changedAny) Revision++;
        }

        private bool RemoveVisStampFromGrid(ObserverCellStamp stamp)
        {
            bool changedAny = false;
            if (stamp.UsedCircleFastPath)
            {
                var offsets = GetCircleOffsets(stamp.RadiusCells);
                for (int i = 0; i < offsets.Length; i++)
                {
                    int x = stamp.CellX + offsets[i].X;
                    int z = stamp.CellZ + offsets[i].Y;
                    if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight) continue;
                    int idx = z * GridWidth + x;
                    if (_visRefCounts[idx] > 0)
                    {
                        _visRefCounts[idx]--;
                        if (_visRefCounts[idx] == 0 && (_packedCells[idx] & VisMask) == (byte)VisibilityState.Visible)
                        {
                            _packedCells[idx] = (byte)((_packedCells[idx] & ~VisMask) | (byte)VisibilityState.Explored);
                            changedAny = true;
                        }
                    }
                }
            }
            else
            {
                var list = stamp.CustomVisCells;
                for (int i = 0; i < list.Count; i++)
                {
                    int idx = list[i];
                    if (_visRefCounts[idx] > 0)
                    {
                        _visRefCounts[idx]--;
                        if (_visRefCounts[idx] == 0 && (_packedCells[idx] & VisMask) == (byte)VisibilityState.Visible)
                        {
                            _packedCells[idx] = (byte)((_packedCells[idx] & ~VisMask) | (byte)VisibilityState.Explored);
                            changedAny = true;
                        }
                    }
                }
            }
            return changedAny;
        }

        private bool CircleMayHaveOcclusion(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            int centerX,
            int centerZ,
            int radiusCells,
            float maxVisibleHeight)
        {
            int stride = Math.Max(1, CellStride);
            int step = Math.Max(1, radiusCells / 6);
            int minX = Math.Max(0, centerX - radiusCells);
            int maxX = Math.Min(GridWidth - 1, centerX + radiusCells);
            int minZ = Math.Max(0, centerZ - radiusCells);
            int maxZ = Math.Min(GridHeight - 1, centerZ + radiusCells);
            for (int z = minZ; z <= maxZ; z += step)
            {
                int tz = Math.Min(terrain.GridHeight - 1, z * stride);
                for (int x = minX; x <= maxX; x += step)
                {
                    int tx = Math.Min(terrain.GridWidth - 1, x * stride);
                    if (nav != null && (nav.GetFlags(tx, tz) & NavCellFlags.VisionBlocker) != 0) return true;
                    var w = terrain.CellToWorld(tx, tz);
                    if (terrain.SampleHeight(w.X, w.Y) > maxVisibleHeight) return true;
                }
            }
            return false;
        }

        private static Int2[] GetCircleOffsets(int radius)
        {
            int r = Math.Max(1, Math.Min(128, radius));
            lock (s_circleOffsetCache)
            {
                if (s_circleOffsetCache.TryGetValue(r, out var cached)) return cached;
                int r2 = r * r;
                var list = new List<Int2>(r * r * 3 + 8);
                for (int dz = -r; dz <= r; dz++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (dx * dx + dz * dz <= r2) list.Add(new Int2(dx, dz));
                    }
                }
                var arr = list.ToArray();
                s_circleOffsetCache[r] = arr;
                return arr;
            }
        }

        private void ExpandActiveBounds(int minX, int maxX, int minZ, int maxZ)
        {
            if (minX > maxX || minZ > maxZ) return;
            if (!_hasActiveBounds)
            {
                _activeMinX = minX;
                _activeMaxX = maxX;
                _activeMinZ = minZ;
                _activeMaxZ = maxZ;
                _hasActiveBounds = true;
            }
            else
            {
                if (minX < _activeMinX) _activeMinX = minX;
                if (maxX > _activeMaxX) _activeMaxX = maxX;
                if (minZ < _activeMinZ) _activeMinZ = minZ;
                if (maxZ > _activeMaxZ) _activeMaxZ = maxZ;
            }
        }

        public void RevealCircleCells(int centerX, int centerZ, int radiusCells)
        {
            int r2 = radiusCells * radiusCells;
            int minX = Math.Max(0, centerX - radiusCells);
            int maxX = Math.Min(GridWidth - 1, centerX + radiusCells);
            int minZ = Math.Max(0, centerZ - radiusCells);
            int maxZ = Math.Min(GridHeight - 1, centerZ + radiusCells);
            ExpandActiveBounds(minX, maxX, minZ, maxZ);

            for (int z = minZ; z <= maxZ; z++)
            {
                int dz = z - centerZ;
                int row = z * GridWidth;
                for (int x = minX; x <= maxX; x++)
                {
                    int dx = x - centerX;
                    if (dx * dx + dz * dz <= r2)
                    {
                        _packedCells[row + x] = (byte)((_packedCells[row + x] & ~VisMask) | (byte)VisibilityState.Visible);
                    }
                }
            }
            Revision++;
        }

        public void RevealDetectorCells(int centerX, int centerZ, int radiusCells)
        {
            if (radiusCells <= 0) return;
            int r2 = radiusCells * radiusCells;
            int minX = Math.Max(0, centerX - radiusCells);
            int maxX = Math.Min(GridWidth - 1, centerX + radiusCells);
            int minZ = Math.Max(0, centerZ - radiusCells);
            int maxZ = Math.Min(GridHeight - 1, centerZ + radiusCells);
            ExpandActiveBounds(minX, maxX, minZ, maxZ);

            for (int z = minZ; z <= maxZ; z++)
            {
                int dz = z - centerZ;
                int row = z * GridWidth;
                for (int x = minX; x <= maxX; x++)
                {
                    int dx = x - centerX;
                    if (dx * dx + dz * dz <= r2)
                    {
                        _packedCells[row + x] |= StealthBit;
                    }
                }
            }
        }

        /// <summary>
        /// Reveals vision with Bresenham high-ground Line-of-Sight occlusion:
        /// low-ground observers cannot see onto high-ground plateaus or past VisionBlocker cliffs,
        /// whereas airborne observers have unobstructed aerial sight.
        /// </summary>
        public void RevealWithLineOfSight(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            int centerX,
            int centerZ,
            int radiusCells,
            float observerElevationMeters,
            bool ignoreTerrainOcclusion,
            float cliffBlockDeltaMeters = 2.8f)
        {
            if (terrain == null || ignoreTerrainOcclusion)
            {
                RevealCircleCells(centerX, centerZ, radiusCells);
                return;
            }

            int r2 = radiusCells * radiusCells;
            int minX = Math.Max(0, centerX - radiusCells);
            int maxX = Math.Min(GridWidth - 1, centerX + radiusCells);
            int minZ = Math.Max(0, centerZ - radiusCells);
            int maxZ = Math.Min(GridHeight - 1, centerZ + radiusCells);
            ExpandActiveBounds(minX, maxX, minZ, maxZ);

            for (int z = minZ; z <= maxZ; z++)
            {
                int dz = z - centerZ;
                int row = z * GridWidth;
                for (int x = minX; x <= maxX; x++)
                {
                    if ((_packedCells[row + x] & VisMask) == (byte)VisibilityState.Visible) continue;
                    int dx = x - centerX;
                    if (dx * dx + dz * dz > r2) continue;

                    if (HasLineOfSight(terrain, nav, centerX, centerZ, x, z, observerElevationMeters + cliffBlockDeltaMeters, CellStride))
                    {
                        _packedCells[row + x] = (byte)((_packedCells[row + x] & ~VisMask) | (byte)VisibilityState.Visible);
                    }
                }
            }
            Revision++;
        }

        private static bool HasLineOfSight(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            int x0,
            int z0,
            int x1,
            int z1,
            float maxVisibleHeight,
            int cellStride)
        {
            int dx = Math.Abs(x1 - x0);
            int dz = Math.Abs(z1 - z0);
            int sx = x0 < x1 ? 1 : -1;
            int sz = z0 < z1 ? 1 : -1;
            int err = dx - dz;
            int cx = x0;
            int cz = z0;
            int maxTx = terrain.GridWidth - 1;
            int maxTz = terrain.GridHeight - 1;
            int halfStride = cellStride >> 1;

            while (true)
            {
                if (cx != x0 || cz != z0)
                {
                    int tx = cellStride == 1 ? cx : Math.Min(maxTx, cx * cellStride + halfStride);
                    int tz = cellStride == 1 ? cz : Math.Min(maxTz, cz * cellStride + halfStride);
                    float cellH = terrain.GetGridHeight(tx, tz);
                    if (cellH > maxVisibleHeight)
                    {
                        return false;
                    }

                    if (nav != null && (cx != x1 || cz != z1))
                    {
                        var flags = nav.GetFlags(tx, tz);
                        if ((flags & NavCellFlags.VisionBlocker) != 0 && cellH > maxVisibleHeight - 1.5f)
                        {
                            return false;
                        }
                    }
                }

                if (cx == x1 && cz == z1) break;
                int e2 = 2 * err;
                if (e2 > -dz) { err -= dz; cx += sx; }
                if (e2 < dx) { err += dx; cz += sz; }
            }

            return true;
        }

        public void SetCellState(int x, int z, VisibilityState state)
        {
            if (x >= 0 && x < GridWidth && z >= 0 && z < GridHeight)
            {
                int idx = z * GridWidth + x;
                _packedCells[idx] = (byte)((_packedCells[idx] & ~VisMask) | (byte)state);
                if (state == VisibilityState.Visible)
                {
                    ExpandActiveBounds(x, x, z, z);
                }
                Revision++;
            }
        }

        internal void RememberStructure(SimEntitySnapshot snapshot, float currentTimeSec)
        {
            _rememberedStructures[snapshot.EntityId] = (snapshot, currentTimeSec);
        }

        internal void ForgetStructure(int entityId)
        {
            _rememberedStructures.Remove(entityId);
        }

        internal IReadOnlyDictionary<int, (SimEntitySnapshot Snapshot, float LastSeenSec)> RememberedStructures =>
            _rememberedStructures;
    }

    public static class FogOfWarFilter
    {
        public static List<ObservedEntity> FilterEntitiesForSeat(
            SeatFogOfWar seatFog,
            ITerrainSampler terrain,
            IReadOnlyList<SimEntitySnapshot> authoritativeEntities,
            float currentTimeSec)
        {
            var observed = new List<ObservedEntity>();
            var liveIds = new HashSet<int>();

            for (int i = 0; i < authoritativeEntities.Count; i++)
            {
                var ent = authoritativeEntities[i];
                liveIds.Add(ent.EntityId);

                if (ent.OwnerSeatId == seatFog.SeatId)
                {
                    observed.Add(ToLiveObserved(ent));
                    continue;
                }

                var tCell = terrain.WorldToCell(ent.Position.X, ent.Position.Z);
                var cell = seatFog.TerrainToFogCell(tCell.X, tCell.Y);
                var vis = seatFog.GetCellVisibility(cell.X, cell.Y);

                if (vis == VisibilityState.Visible)
                {
                    if (ent.IsStealth && !seatFog.IsStealthDetectedAt(cell.X, cell.Y))
                    {
                        continue;
                    }

                    observed.Add(ToLiveObserved(ent));
                    if (ent.IsStructure)
                    {
                        seatFog.RememberStructure(ent, currentTimeSec);
                    }
                }
            }

            var toForget = new List<int>();
            foreach (var kvp in seatFog.RememberedStructures)
            {
                var ghost = kvp.Value.Snapshot;
                var tCell = terrain.WorldToCell(ghost.Position.X, ghost.Position.Z);
                var cell = seatFog.TerrainToFogCell(tCell.X, tCell.Y);
                var vis = seatFog.GetCellVisibility(cell.X, cell.Y);

                if (vis == VisibilityState.Visible)
                {
                    if (!liveIds.Contains(ghost.EntityId))
                    {
                        toForget.Add(ghost.EntityId);
                    }
                    continue;
                }

                if (vis == VisibilityState.Explored)
                {
                    observed.Add(new ObservedEntity
                    {
                        EntityId = ghost.EntityId,
                        DefId = ghost.DefId,
                        OwnerSeatId = ghost.OwnerSeatId,
                        Category = ghost.Category,
                        IsStructure = true,
                        Position = ghost.Position,
                        Hp = ghost.Hp,
                        MaxHp = ghost.MaxHp,
                        IsStaleGhost = true,
                        StaleSec = Math.Max(0f, currentTimeSec - kvp.Value.LastSeenSec)
                    });
                }
            }

            for (int i = 0; i < toForget.Count; i++)
            {
                seatFog.ForgetStructure(toForget[i]);
            }

            return observed;
        }

        private static ObservedEntity ToLiveObserved(SimEntitySnapshot ent)
        {
            return new ObservedEntity
            {
                EntityId = ent.EntityId,
                DefId = ent.DefId,
                OwnerSeatId = ent.OwnerSeatId,
                Category = ent.Category,
                IsStructure = ent.IsStructure,
                Position = ent.Position,
                Hp = ent.Hp,
                MaxHp = ent.MaxHp,
                IsStaleGhost = false,
                StaleSec = 0f
            };
        }
    }
}
