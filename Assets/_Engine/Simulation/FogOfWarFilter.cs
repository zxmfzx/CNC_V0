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
    /// </summary>
    public sealed class SeatFogOfWar
    {
        private readonly VisibilityState[] _cells;
        private readonly bool[] _stealthDetectedCells;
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
        public int Revision { get; private set; }

        public SeatFogOfWar(int seatId, int gridWidth, int gridHeight)
        {
            SeatId = seatId;
            GridWidth = Math.Max(1, gridWidth);
            GridHeight = Math.Max(1, gridHeight);
            _cells = new VisibilityState[GridWidth * GridHeight];
            _stealthDetectedCells = new bool[GridWidth * GridHeight];
        }

        public VisibilityState GetCellVisibility(int x, int z)
        {
            if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight)
            {
                return VisibilityState.Unexplored;
            }
            return _cells[z * GridWidth + x];
        }

        public bool IsStealthDetectedAt(int x, int z)
        {
            if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight) return false;
            return _stealthDetectedCells[z * GridWidth + x];
        }

        public void CopyVisibilityBytes(byte[] destination)
        {
            if (destination == null || destination.Length < _cells.Length) return;
            for (int i = 0; i < _cells.Length; i++)
            {
                destination[i] = (byte)_cells[i];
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
                        if (_cells[idx] == VisibilityState.Visible)
                        {
                            _cells[idx] = VisibilityState.Explored;
                        }
                        _stealthDetectedCells[idx] = false;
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
                        _cells[row + x] = VisibilityState.Visible;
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
                        _stealthDetectedCells[row + x] = true;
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
                    if (_cells[row + x] == VisibilityState.Visible) continue;
                    int dx = x - centerX;
                    if (dx * dx + dz * dz > r2) continue;

                    if (HasLineOfSight(terrain, nav, centerX, centerZ, x, z, observerElevationMeters + cliffBlockDeltaMeters))
                    {
                        _cells[row + x] = VisibilityState.Visible;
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
            float maxVisibleHeight)
        {
            int dx = Math.Abs(x1 - x0);
            int dz = Math.Abs(z1 - z0);
            int sx = x0 < x1 ? 1 : -1;
            int sz = z0 < z1 ? 1 : -1;
            int err = dx - dz;
            int cx = x0;
            int cz = z0;

            while (true)
            {
                if (cx != x0 || cz != z0)
                {
                    float cellH = terrain.GetGridHeight(cx, cz);
                    if (cellH > maxVisibleHeight)
                    {
                        return false;
                    }

                    if (nav != null && (cx != x1 || cz != z1))
                    {
                        var flags = nav.GetFlags(cx, cz);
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
                _cells[z * GridWidth + x] = state;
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

                var cell = terrain.WorldToCell(ent.Position.X, ent.Position.Z);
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
                var cell = terrain.WorldToCell(ghost.Position.X, ghost.Position.Z);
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
