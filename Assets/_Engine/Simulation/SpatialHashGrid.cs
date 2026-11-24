using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.Simulation
{
    /// <summary>
    /// Flat-bucket spatial hash rebuilt once per 20Hz simulation tick.
    /// Eliminates O(N^2) neighborhood scans and powers unit separation steering,
    /// fast weapon target acquisition, stealth detection, and C&amp;C vehicle-vs-infantry crush checks.
    /// </summary>
    public sealed class SpatialHashGrid
    {
        private readonly float _invCellSize;
        private readonly Dictionary<long, List<SimEntity>> _buckets = new Dictionary<long, List<SimEntity>>(128);
        private readonly Stack<List<SimEntity>> _listPool = new Stack<List<SimEntity>>(128);

        public SpatialHashGrid(float cellSizeMeters = 10f)
        {
            _invCellSize = 1f / Math.Max(2f, cellSizeMeters);
        }

        public void Rebuild(IReadOnlyList<SimEntity> entities)
        {
            foreach (var kvp in _buckets)
            {
                kvp.Value.Clear();
                _listPool.Push(kvp.Value);
            }
            _buckets.Clear();

            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive) continue;
                long key = HashCell(ToCell(e.Position.X), ToCell(e.Position.Z));
                if (!_buckets.TryGetValue(key, out var bucket))
                {
                    bucket = _listPool.Count > 0 ? _listPool.Pop() : new List<SimEntity>(8);
                    _buckets[key] = bucket;
                }
                bucket.Add(e);
            }
        }

        public void QueryCircleXZ(Float3 center, float radiusMeters, List<SimEntity> results)
        {
            results.Clear();
            float r2 = radiusMeters * radiusMeters;
            int minCx = ToCell(center.X - radiusMeters);
            int maxCx = ToCell(center.X + radiusMeters);
            int minCz = ToCell(center.Z - radiusMeters);
            int maxCz = ToCell(center.Z + radiusMeters);

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (!_buckets.TryGetValue(HashCell(cx, cz), out var bucket)) continue;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        var cand = bucket[i];
                        float dx = cand.Position.X - center.X;
                        float dz = cand.Position.Z - center.Z;
                        if (dx * dx + dz * dz <= r2)
                        {
                            results.Add(cand);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Computes smooth soft-body separation velocity XZ so units sharing a destination
        /// naturally fan out without overlapping into a single point.
        /// </summary>
        public Float2 ComputeSeparationVelocity(SimEntity self, List<SimEntity> scratchBuffer)
        {
            float myRadius = Math.Max(0.8f, self.Spec.FootprintRadiusMeters);
            QueryCircleXZ(self.Position, myRadius * 2.6f, scratchBuffer);

            float pushX = 0f;
            float pushZ = 0f;
            string myDomain = self.Spec.Locomotor?.Domain ?? "Land";

            for (int i = 0; i < scratchBuffer.Count; i++)
            {
                var other = scratchBuffer[i];
                if (other.EntityId == self.EntityId || other.IsStructure) continue;
                string otherDomain = other.Spec.Locomotor?.Domain ?? "Land";
                bool selfAir = string.Equals(myDomain, "Air", StringComparison.OrdinalIgnoreCase);
                bool otherAir = string.Equals(otherDomain, "Air", StringComparison.OrdinalIgnoreCase);
                if (selfAir != otherAir) continue;

                // Allow crusher to drive directly over crushable hostile targets instead of pushing away!
                int myCrush = self.Spec.Locomotor?.CrushLevel ?? 0;
                int otherCrushable = other.Spec.Locomotor?.CrushableLevel ?? 0;
                if (other.OwnerSeatId != self.OwnerSeatId && myCrush > 0 && otherCrushable > 0 && myCrush >= otherCrushable)
                {
                    continue;
                }

                float minSep = myRadius + Math.Max(0.8f, other.Spec.FootprintRadiusMeters);
                float dx = self.Position.X - other.Position.X;
                float dz = self.Position.Z - other.Position.Z;
                float distSq = dx * dx + dz * dz;

                if (distSq >= minSep * minSep) continue;

                if (distSq < 1e-4f)
                {
                    // Deterministic tie-breaker when two units spawn on the exact same spot.
                    float angle = (self.EntityId * 1.6180339f) * 6.2831853f;
                    dx = (float)Math.Cos(angle) * 0.1f;
                    dz = (float)Math.Sin(angle) * 0.1f;
                    distSq = dx * dx + dz * dz;
                }

                float dist = (float)Math.Sqrt(distSq);
                float overlapRatio = (minSep - dist) / minSep;
                pushX += (dx / dist) * overlapRatio * 4.5f;
                pushZ += (dz / dist) * overlapRatio * 4.5f;
            }

            return new Float2(pushX, pushZ);
        }

        private int ToCell(float coord) => (int)Math.Floor(coord * _invCellSize);

        private static long HashCell(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;
    }
}
