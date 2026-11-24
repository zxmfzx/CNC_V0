using System;
using Cnc.Core;
using Cnc.MapData;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Cnc.Simulation
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum TacticalReflexStance
    {
        Default = 0,
        FocusAntiArmor = 1,
        KiteAtMaxRange = 2,
        HarassHarvesters = 3,
        RetreatBelowHp = 4,
        HoldHighGround = 5
    }

    public sealed class ReflexSquadDirective
    {
        public int SquadId { get; init; }
        public TacticalReflexStance Stance { get; init; } = TacticalReflexStance.Default;
        public float RetreatHpRatio { get; init; } = 0.25f;
        public string PriorityTargetCategory { get; init; }
    }

    /// <summary>
    /// Local 50ms tactical adjutant bridging LLM high-level strategic intent (1-4s latency)
    /// to legal per-tick micro commands and semantic non-blocking building placement.
    /// </summary>
    public sealed class TacticalReflexExecutor
    {
        /// <summary>
        /// Resolves a semantic placement request (e.g. "south expansion safe side") into a legal,
        /// non-blocking grid cell and world coordinate using NavStaticGrid.
        /// </summary>
        public static bool TrySolveSemanticPlacement(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            TacticalTopologyAnalyzer topology,
            string semanticZoneId,
            int footprintW,
            int footprintH,
            bool onWater,
            int maxSearchRadiusCells,
            out Float3 worldPosition)
        {
            worldPosition = Float3.Zero;
            if (terrain == null || nav == null || topology == null)
            {
                return false;
            }

            var zone = topology.FindZoneById(semanticZoneId);
            if (zone == null || zone.CenterXZ == null || zone.CenterXZ.Length < 2)
            {
                return false;
            }

            var originCell = terrain.WorldToCell(zone.CenterXZ[0], zone.CenterXZ[1]);
            if (nav.CanPlaceFootprint(originCell, footprintW, footprintH, onWater))
            {
                var w = terrain.CellToWorld(originCell.X, originCell.Y);
                worldPosition = new Float3(w.X, terrain.SampleHeight(w.X, w.Y), w.Y);
                return true;
            }

            // Expanding ring search for closest legal build cell without blocking ramps/cliffs.
            for (int r = 1; r <= maxSearchRadiusCells; r++)
            {
                for (int dz = -r; dz <= r; dz++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                        var candidate = new Int2(originCell.X + dx, originCell.Y + dz);
                        if (nav.CanPlaceFootprint(candidate, footprintW, footprintH, onWater))
                        {
                            var w = terrain.CellToWorld(candidate.X, candidate.Y);
                            worldPosition = new Float3(w.X, terrain.SampleHeight(w.X, w.Y), w.Y);
                            return true;
                        }
                    }
                }
            }

            return false;
        }
    }
}
