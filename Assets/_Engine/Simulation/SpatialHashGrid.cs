using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.Simulation
{
    /// <summary>
    /// L2 zero-GC flat contiguous-array linked-list spatial grid (8m buckets by default, scaling cleanly to 2048x2048).
    /// Powers fast neighborhood queries, target acquisition, crush checks, and SC2-style crowd steering
    /// (idle ally yielding, parallel lane cohesion, oncoming right-hand peel, and settled sleep).
    /// </summary>
    public sealed class SpatialHashGrid
    {
        private readonly float _bucketSize;
        private readonly float _invCellSize;

        private float _halfW;
        private float _halfH;
        private int _gridW;
        private int _gridH;
        private int[] _bucketHeads = Array.Empty<int>();
        private int[] _dirtyBuckets = Array.Empty<int>();
        private int _dirtyCount;

        private SimEntity[] _entries = new SimEntity[256];
        private int[] _next = new int[256];
        private int _entryCount;

        public SpatialHashGrid(float cellSizeMeters = 8f)
        {
            _bucketSize = Math.Max(2f, cellSizeMeters);
            _invCellSize = 1f / _bucketSize;
            ConfigureBounds(2048f, 2048f);
        }

        public void ConfigureBounds(float worldWidthMeters, float worldHeightMeters)
        {
            float w = Math.Max(64f, worldWidthMeters);
            float h = Math.Max(64f, worldHeightMeters);
            _halfW = w * 0.5f;
            _halfH = h * 0.5f;
            int gw = Math.Max(1, (int)Math.Ceiling(w * _invCellSize));
            int gh = Math.Max(1, (int)Math.Ceiling(h * _invCellSize));
            if (gw == _gridW && gh == _gridH && _bucketHeads.Length == gw * gh) return;

            _gridW = gw;
            _gridH = gh;
            int total = _gridW * _gridH;
            _bucketHeads = new int[total];
            _dirtyBuckets = new int[total];
            for (int i = 0; i < total; i++) _bucketHeads[i] = -1;
            _dirtyCount = 0;
        }

        public void Rebuild(IReadOnlyList<SimEntity> entities)
        {
            for (int i = 0; i < _dirtyCount; i++)
            {
                _bucketHeads[_dirtyBuckets[i]] = -1;
            }
            _dirtyCount = 0;
            _entryCount = 0;

            if (entities == null || entities.Count == 0) return;
            if (_entries.Length < entities.Count)
            {
                int newCap = Math.Max(entities.Count, _entries.Length * 2);
                _entries = new SimEntity[newCap];
                _next = new int[newCap];
            }

            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive) continue;
                int bx = ToCellX(e.Position.X);
                int bz = ToCellZ(e.Position.Z);
                int bIdx = bz * _gridW + bx;

                int head = _bucketHeads[bIdx];
                if (head == -1)
                {
                    _dirtyBuckets[_dirtyCount++] = bIdx;
                }

                int slot = _entryCount++;
                _entries[slot] = e;
                _next[slot] = head;
                _bucketHeads[bIdx] = slot;
            }
        }

        public void QueryCircleXZ(Float3 center, float radiusMeters, List<SimEntity> results)
        {
            results.Clear();
            float r2 = radiusMeters * radiusMeters;
            int minCx = ToCellX(center.X - radiusMeters);
            int maxCx = ToCellX(center.X + radiusMeters);
            int minCz = ToCellZ(center.Z - radiusMeters);
            int maxCz = ToCellZ(center.Z + radiusMeters);

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                int row = cz * _gridW;
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    int slot = _bucketHeads[row + cx];
                    while (slot != -1)
                    {
                        var cand = _entries[slot];
                        float dx = cand.Position.X - center.X;
                        float dz = cand.Position.Z - center.Z;
                        if (dx * dx + dz * dz <= r2)
                        {
                            results.Add(cand);
                        }
                        slot = _next[slot];
                    }
                }
            }
        }

        public Float2 ComputeSeparationVelocity(SimEntity self, List<SimEntity> scratchBuffer)
        {
            bool moving = self.WaypointIndex < self.Waypoints.Count;
            Float2 desiredDir = Float2.Zero;
            if (moving)
            {
                var wp = self.Waypoints[self.WaypointIndex];
                float dx = wp.X - self.Position.X;
                float dz = wp.Z - self.Position.Z;
                float len = (float)Math.Sqrt(dx * dx + dz * dz);
                if (len > 1e-4f) desiredDir = new Float2(dx / len, dz / len);
            }
            return ComputeCrowdSteeringVelocity(self, desiredDir, moving, scratchBuffer);
        }

        /// <summary>
        /// Computes SC2-style continuous crowd steering:
        /// - Idle allies step aside when blocking moving teammates ("pushable idle allies")
        /// - Moving allies traveling parallel damp lateral push to cross bridges smoothly
        /// - Oncoming traffic applies a right-hand peel offset to avoid head-on gridlock
        /// - Parked settled units sleep cleanly to eliminate group jitter
        /// </summary>
        public Float2 ComputeCrowdSteeringVelocity(
            SimEntity self,
            Float2 desiredMoveDir,
            bool selfActivelyMoving,
            List<SimEntity> scratchBuffer)
        {
            float myRadius = Math.Max(0.8f, self.Spec.FootprintRadiusMeters);
            QueryCircleXZ(self.Position, myRadius * 2.8f, scratchBuffer);

            float pushX = 0f;
            float pushZ = 0f;
            string myDomain = self.Spec.Locomotor?.Domain ?? "Land";
            bool selfCanYield = !selfActivelyMoving && !self.ForceAttackActive &&
                self.ReflexStance != TacticalReflexStance.KiteAtMaxRange &&
                self.HarvesterState != HarvesterCycleState.Harvesting &&
                self.HarvesterState != HarvesterCycleState.Unloading;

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

                float otherRadius = Math.Max(0.8f, other.Spec.FootprintRadiusMeters);
                float minSep = myRadius + otherRadius;
                float dx = self.Position.X - other.Position.X;
                float dz = self.Position.Z - other.Position.Z;
                float distSq = dx * dx + dz * dz;

                bool sameTeam = other.OwnerSeatId == self.OwnerSeatId;
                bool otherMoving = other.WaypointIndex < other.Waypoints.Count;
                bool otherCanYield = !otherMoving && !other.ForceAttackActive &&
                    other.ReflexStance != TacticalReflexStance.KiteAtMaxRange &&
                    other.HarvesterState != HarvesterCycleState.Harvesting &&
                    other.HarvesterState != HarvesterCycleState.Unloading;

                // Idle allies proactively sidestep moving teammates (preventing factory/bridge blockades).
                if (sameTeam && selfCanYield && otherMoving)
                {
                    float triggerSep = minSep * 1.25f;
                    if (distSq >= triggerSep * triggerSep) continue;

                    float oSpd = (float)Math.Sqrt(other.Velocity.X * other.Velocity.X + other.Velocity.Z * other.Velocity.Z);
                    float oDirX = oSpd > 0.1f ? other.Velocity.X / oSpd : 0f;
                    float oDirZ = oSpd > 0.1f ? other.Velocity.Z / oSpd : 1f;
                    // Push sideways relative to the oncoming teammate's path
                    float sideX = -oDirZ;
                    float sideZ = oDirX;
                    float sign = (dx * sideX + dz * sideZ) >= 0f ? 1f : -1f;
                    float distYield = (float)Math.Sqrt(Math.Max(1e-4f, distSq));
                    float ratio = (triggerSep - distYield) / triggerSep;
                    pushX += (sideX * sign * 0.85f + (dx / distYield) * 0.45f) * ratio * 6.5f;
                    pushZ += (sideZ * sign * 0.85f + (dz / distYield) * 0.45f) * ratio * 6.5f;
                    continue;
                }

                float idleSleepRatio = (sameTeam && self.IsMoveSettled && other.IsMoveSettled) ? 0.85f : 0.92f;
                if (!selfActivelyMoving && !otherMoving && distSq >= (minSep * idleSleepRatio) * (minSep * idleSleepRatio))
                {
                    continue;
                }

                if (distSq >= minSep * minSep) continue;

                if (distSq < 1e-4f)
                {
                    float angle = (self.EntityId * 1.6180339f) * 6.2831853f;
                    dx = (float)Math.Cos(angle) * 0.1f;
                    dz = (float)Math.Sin(angle) * 0.1f;
                    distSq = dx * dx + dz * dz;
                }

                float dist = (float)Math.Sqrt(distSq);
                float nx = dx / dist;
                float nz = dz / dist;
                float overlapRatio = (minSep - dist) / minSep;
                float weight = 4.5f;

                if (sameTeam && selfActivelyMoving && otherCanYield)
                {
                    // Moving unit relies on idle blocker yielding; add light sidestep instead of stalling
                    float rightX = desiredMoveDir.Y;
                    float rightZ = -desiredMoveDir.X;
                    float sideSign = (nx * rightX + nz * rightZ) >= 0f ? 1f : -1f;
                    pushX += (nx * 0.25f + rightX * sideSign * 0.75f) * overlapRatio * 3.0f;
                    pushZ += (nz * 0.25f + rightZ * sideSign * 0.75f) * overlapRatio * 3.0f;
                    continue;
                }

                if (selfActivelyMoving && otherMoving)
                {
                    float oSpd = (float)Math.Sqrt(other.Velocity.X * other.Velocity.X + other.Velocity.Z * other.Velocity.Z);
                    if (oSpd > 0.1f && (desiredMoveDir.X * desiredMoveDir.X + desiredMoveDir.Y * desiredMoveDir.Y) > 0.5f)
                    {
                        float oDirX = other.Velocity.X / oSpd;
                        float oDirZ = other.Velocity.Z / oSpd;
                        float dotVel = desiredMoveDir.X * oDirX + desiredMoveDir.Y * oDirZ;
                        if (sameTeam && dotVel > 0.78f && dist >= minSep * 0.78f)
                        {
                            weight *= 0.35f;
                        }
                        else if (dotVel < -0.45f)
                        {
                            float rightX = desiredMoveDir.Y;
                            float rightZ = -desiredMoveDir.X;
                            pushX += rightX * overlapRatio * 2.4f;
                            pushZ += rightZ * overlapRatio * 2.4f;
                        }
                    }
                }

                pushX += nx * overlapRatio * weight;
                pushZ += nz * overlapRatio * weight;
            }

            return new Float2(pushX, pushZ);
        }

        private int ToCellX(float x)
        {
            int c = (int)Math.Floor((x + _halfW) * _invCellSize);
            return c < 0 ? 0 : (c >= _gridW ? _gridW - 1 : c);
        }

        private int ToCellZ(float z)
        {
            int c = (int)Math.Floor((z + _halfH) * _invCellSize);
            return c < 0 ? 0 : (c >= _gridH ? _gridH - 1 : c);
        }
    }
}
