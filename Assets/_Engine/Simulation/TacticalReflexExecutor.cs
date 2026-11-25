using System;
using System.Collections.Generic;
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
        Aggressive = 1,
        FocusAntiArmor = 2,
        KiteAtMaxRange = 3,
        HarassHarvesters = 4,
        RetreatBelowHp = 5
    }

    /// <summary>
    /// Local 50ms tactical adjutant bridging high-level human/AI stance intent
    /// to legal per-tick micro commands (aggressive pursuit, anti-armor focus-fire,
    /// max-range kiting, harvester raiding, low-HP retreat) and semantic building placement.
    /// </summary>
    public static class TacticalReflexExecutor
    {
        public static void ExecuteEntityMicro(
            SimEntity unit,
            WeaponSpec primaryWeapon,
            IReadOnlyList<SimEntity> nearbyEntities,
            Float3 friendlyRetreatAnchor,
            ITerrainSampler terrain)
        {
            if (unit == null || !unit.IsAlive || unit.IsStructure || unit.ReflexStance == TacticalReflexStance.Default)
            {
                return;
            }

            // 1. Low-HP automatic disengagement
            if (unit.ReflexStance == TacticalReflexStance.RetreatBelowHp && unit.Hp / unit.MaxHp <= 0.30f)
            {
                unit.TargetEntityId = -1;
                unit.Waypoints.Clear();
                unit.Waypoints.Add(friendlyRetreatAnchor);
                unit.WaypointIndex = 0;
                return;
            }

            if (primaryWeapon == null || nearbyEntities == null || nearbyEntities.Count == 0)
            {
                return;
            }

            float maxRange = primaryWeapon.MaxRangeMeters;
            SimEntity bestFocusTarget = null;
            float bestFocusScore = float.MinValue;
            SimEntity closestThreat = null;
            float closestThreatDist = float.MaxValue;

            for (int i = 0; i < nearbyEntities.Count; i++)
            {
                var cand = nearbyEntities[i];
                if (!cand.IsAlive || cand.OwnerSeatId == unit.OwnerSeatId || cand.OwnerSeatId == 0) continue;

                float dx = cand.Position.X - unit.Position.X;
                float dz = cand.Position.Z - unit.Position.Z;
                float dist = (float)Math.Sqrt(dx * dx + dz * dz);

                if (dist < closestThreatDist)
                {
                    closestThreatDist = dist;
                    closestThreat = cand;
                }

                if (dist > maxRange) continue;

                float score = 100f - dist;
                if (unit.ReflexStance == TacticalReflexStance.Aggressive)
                {
                    // Prioritize wounded targets within weapon range to secure kills rapidly.
                    score += (1f - cand.Hp / cand.MaxHp) * 60f;
                }
                else if (unit.ReflexStance == TacticalReflexStance.FocusAntiArmor)
                {
                    if (string.Equals(cand.Spec.Category, "Vehicle", StringComparison.OrdinalIgnoreCase) ||
                        cand.Spec.ArmorType.Contains("Armor", StringComparison.OrdinalIgnoreCase))
                    {
                        score += 200f;
                    }
                    score += (1f - cand.Hp / cand.MaxHp) * 80f;
                }
                else if (unit.ReflexStance == TacticalReflexStance.HarassHarvesters)
                {
                    if (cand.Spec.Harvester != null || (cand.Spec.Tags != null && cand.Spec.Tags.Contains("Harvester")))
                    {
                        score += 300f;
                    }
                }

                if (score > bestFocusScore)
                {
                    bestFocusScore = score;
                    bestFocusTarget = cand;
                }
            }

            if (bestFocusTarget != null)
            {
                unit.TargetEntityId = bestFocusTarget.EntityId;
            }
            else if (unit.ReflexStance == TacticalReflexStance.Aggressive &&
                     closestThreat != null &&
                     closestThreatDist > maxRange * 0.90f &&
                     unit.WaypointIndex >= unit.Waypoints.Count)
            {
                // Aggressive pursuit: close distance automatically toward nearby spotted enemy outside weapon range.
                unit.TargetEntityId = closestThreat.EntityId;
                unit.Waypoints.Clear();
                unit.Waypoints.Add(closestThreat.Position);
                unit.WaypointIndex = 0;
            }

            // 2. Max-range kiting: back away when hostile closes inside 65% of our weapon range.
            if (unit.ReflexStance == TacticalReflexStance.KiteAtMaxRange &&
                primaryWeapon.CanFireWhileMoving &&
                closestThreat != null &&
                closestThreatDist < maxRange * 0.65f &&
                closestThreatDist > 0.05f)
            {
                float awayX = (unit.Position.X - closestThreat.Position.X) / closestThreatDist;
                float awayZ = (unit.Position.Z - closestThreat.Position.Z) / closestThreatDist;
                float kiteX = unit.Position.X + awayX * 6.0f;
                float kiteZ = unit.Position.Z + awayZ * 6.0f;

                if (terrain != null)
                {
                    var rect = terrain.PlayableBounds;
                    kiteX = Math.Max(rect.MinX, Math.Min(rect.MaxX, kiteX));
                    kiteZ = Math.Max(rect.MinZ, Math.Min(rect.MaxZ, kiteZ));
                }

                float kiteY = terrain != null ? terrain.SampleHeight(kiteX, kiteZ) : unit.Position.Y;
                unit.Waypoints.Clear();
                unit.Waypoints.Add(new Float3(kiteX, kiteY, kiteZ));
                unit.WaypointIndex = 0;
            }
        }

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
