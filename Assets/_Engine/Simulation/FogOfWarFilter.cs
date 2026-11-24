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
    /// Per-seat authoritative Fog-of-War grid and last-seen structure memory.
    /// Guarantees 100% information fairness between human UI and LLM commanders:
    /// unexplored shroud hides everything; explored shadow retains only stale structure ghosts.
    /// </summary>
    public sealed class SeatFogOfWar
    {
        private readonly VisibilityState[] _cells;
        private readonly Dictionary<int, (SimEntitySnapshot Snapshot, float LastSeenSec)> _rememberedStructures =
            new Dictionary<int, (SimEntitySnapshot, float)>();

        public int SeatId { get; }
        public int GridWidth { get; }
        public int GridHeight { get; }

        public SeatFogOfWar(int seatId, int gridWidth, int gridHeight)
        {
            SeatId = seatId;
            GridWidth = Math.Max(1, gridWidth);
            GridHeight = Math.Max(1, gridHeight);
            _cells = new VisibilityState[GridWidth * GridHeight];
        }

        public VisibilityState GetCellVisibility(int x, int z)
        {
            if (x < 0 || x >= GridWidth || z < 0 || z >= GridHeight)
            {
                return VisibilityState.Unexplored;
            }
            return _cells[z * GridWidth + x];
        }

        public void BeginVisionRefresh()
        {
            for (int i = 0; i < _cells.Length; i++)
            {
                if (_cells[i] == VisibilityState.Visible)
                {
                    _cells[i] = VisibilityState.Explored;
                }
            }
        }

        public void RevealCircleCells(int centerX, int centerZ, int radiusCells)
        {
            int r2 = radiusCells * radiusCells;
            int minX = Math.Max(0, centerX - radiusCells);
            int maxX = Math.Min(GridWidth - 1, centerX + radiusCells);
            int minZ = Math.Max(0, centerZ - radiusCells);
            int maxZ = Math.Min(GridHeight - 1, centerZ + radiusCells);

            for (int z = minZ; z <= maxZ; z++)
            {
                int dz = z - centerZ;
                for (int x = minX; x <= maxX; x++)
                {
                    int dx = x - centerX;
                    if (dx * dx + dz * dz <= r2)
                    {
                        _cells[z * GridWidth + x] = VisibilityState.Visible;
                    }
                }
            }
        }

        public void SetCellState(int x, int z, VisibilityState state)
        {
            if (x >= 0 && x < GridWidth && z >= 0 && z < GridHeight)
            {
                _cells[z * GridWidth + x] = state;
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
                    observed.Add(ToLiveObserved(ent));
                    if (ent.IsStructure)
                    {
                        seatFog.RememberStructure(ent, currentTimeSec);
                    }
                }
                // Unexplored or Explored mobile units are strictly stripped.
                // Explored structures are emitted below exclusively from last-seen ghost memory.
            }

            // Emit stale ghosts for structures in Explored shadow; forget if cell is now Visible and structure is gone.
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
