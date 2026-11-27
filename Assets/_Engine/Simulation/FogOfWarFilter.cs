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
        private readonly Dictionary<int, (SimEntitySnapshot Snapshot, float LastSeenSec)> _rememberedStructures =
            new Dictionary<int, (SimEntitySnapshot, float)>();
        private bool _hasActiveBounds;
        private int _activeMinX;
        private int _activeMaxX;
        private int _activeMinZ;
        private int _activeMaxZ;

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
