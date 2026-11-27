using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    internal sealed class LocomotionCrushSystem
    {
        private readonly SimulationWorld _world;

        public LocomotionCrushSystem(SimulationWorld world)
        {
            _world = world;
        }

        public void Tick(float dt, List<SimEntity> entities, SpatialHashGrid spatialHash, List<SimEntity> scratch)
        {
            var map = _world.Map;
            var playable = map.Terrain.PlayableBounds;

            for (int i = 0; i < entities.Count; i++)
            {
                var ent = entities[i];
                ent.PrevPosition = ent.Position;
                ent.PrevYawDeg = ent.YawDeg;
                ent.PrevTurretYawDeg = ent.TurretYawDeg;

                if (!ent.IsAlive) continue;

                if (ent.IsStructure)
                {
                    ent.Velocity = Float3.Zero;
                    continue;
                }

                string domain = ent.Spec.Locomotor?.Domain ?? "Land";
                bool hasWaypoints = ent.WaypointIndex < ent.Waypoints.Count;
                bool isFinalWaypoint = hasWaypoints && ent.WaypointIndex == ent.Waypoints.Count - 1;

                float moveVx = 0f;
                float moveVz = 0f;
                float distToWp = 0f;
                float maxSpeed = 0f;
                Float2 desiredDir = Float2.Zero;

                if (hasWaypoints)
                {
                    Float3 wp = ent.Waypoints[ent.WaypointIndex];
                    float dx = wp.X - ent.Position.X;
                    float dz = wp.Z - ent.Position.Z;
                    distToWp = (float)Math.Sqrt(dx * dx + dz * dz);

                    float arriveR = isFinalWaypoint
                        ? Math.Max(0.75f, ent.Spec.FootprintRadiusMeters * 0.42f)
                        : 1.85f;

                    bool cascadeSettled = false;
                    if (isFinalWaypoint && ent.MoveGroupId > 0 && distToWp <= ent.GroupArrivalRadius && distToWp > arriveR)
                    {
                        float probeR = Math.Max(1.0f, ent.Spec.FootprintRadiusMeters) * 2.4f;
                        spatialHash.QueryCircleXZ(ent.Position, probeR, scratch);
                        for (int n = 0; n < scratch.Count; n++)
                        {
                            var nb = scratch[n];
                            if (!nb.IsAlive || nb.EntityId == ent.EntityId || nb.OwnerSeatId != ent.OwnerSeatId) continue;
                            if (nb.MoveGroupId == ent.MoveGroupId && nb.IsMoveSettled)
                            {
                                float touchR = (ent.Spec.FootprintRadiusMeters + nb.Spec.FootprintRadiusMeters) * 1.18f;
                                if (SimulationWorld.DistanceXZ(ent.Position, nb.Position) <= touchR)
                                {
                                    cascadeSettled = true;
                                    break;
                                }
                            }
                        }
                    }

                    if (distToWp <= arriveR || cascadeSettled)
                    {
                        if (cascadeSettled || isFinalWaypoint)
                        {
                            ent.Waypoints.Clear();
                            ent.WaypointIndex = 0;
                            ent.AttackMoveActive = false;
                            ent.IsMoveSettled = true;
                            ent.BlockedNearGoalTimerSec = 0f;
                            hasWaypoints = false;
                        }
                        else
                        {
                            ent.WaypointIndex++;
                        }
                    }
                    else if (distToWp > 1e-4f)
                    {
                        string surfTag = _world.ResolveSurfaceTagAt(ent.Position);
                        var surfRule = _world.Rules.GetSurfaceRule(surfTag);
                        float surfMul = 1f;
                        if (surfRule.SpeedMulByDomain != null && surfRule.SpeedMulByDomain.TryGetValue(domain, out float m))
                        {
                            surfMul = m;
                        }

                        maxSpeed = Math.Max(0.5f, (ent.Spec.Locomotor?.MaxSpeed ?? 6f) * surfMul);
                        float speedScale = isFinalWaypoint && distToWp < 3.2f ? Math.Max(0.32f, distToWp / 3.2f) : 1.0f;
                        desiredDir = new Float2(dx / distToWp, dz / distToWp);
                        moveVx = desiredDir.X * maxSpeed * speedScale;
                        moveVz = desiredDir.Y * maxSpeed * speedScale;
                    }
                }

                Float2 sepVel = spatialHash.ComputeCrowdSteeringVelocity(ent, desiredDir, hasWaypoints, scratch);
                float totalVx = moveVx + sepVel.X;
                float totalVz = moveVz + sepVel.Y;
                float totalSpeedSq = totalVx * totalVx + totalVz * totalVz;

                if (totalSpeedSq < 1e-4f)
                {
                    ent.Velocity = Float3.Zero;
                    continue;
                }

                float oldX = ent.Position.X;
                float oldZ = ent.Position.Z;
                float nx = Math.Max(playable.MinX, Math.Min(playable.MaxX, oldX + totalVx * dt));
                float nz = Math.Max(playable.MinZ, Math.Min(playable.MaxZ, oldZ + totalVz * dt));

                if (!string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    ResolveOreAndDrillCollision(ent, ref nx, ref nz, playable);
                    var nextCell = map.Terrain.WorldToCell(nx, nz);
                    if (!map.Nav.IsPassable(nextCell.X, nextCell.Y, domain))
                    {
                        // Tangential wall-sliding around cliffs, shores, and buildings instead of stalling
                        var xOnlyCell = map.Terrain.WorldToCell(nx, oldZ);
                        var zOnlyCell = map.Terrain.WorldToCell(oldX, nz);
                        if (Math.Abs(nx - oldX) > 1e-4f && map.Nav.IsPassable(xOnlyCell.X, xOnlyCell.Y, domain))
                        {
                            nz = oldZ;
                            totalVz = 0f;
                        }
                        else if (Math.Abs(nz - oldZ) > 1e-4f && map.Nav.IsPassable(zOnlyCell.X, zOnlyCell.Y, domain))
                        {
                            nx = oldX;
                            totalVx = 0f;
                        }
                        else
                        {
                            // Clearance-gradient tangent slide + corner escape (handles 45-deg island cliffs & bridge lips)
                            var curCell = map.Terrain.WorldToCell(oldX, oldZ);
                            int gx = map.Nav.GetClearance(curCell.X + 1, curCell.Y, domain) - map.Nav.GetClearance(curCell.X - 1, curCell.Y, domain);
                            int gz = map.Nav.GetClearance(curCell.X, curCell.Y + 1, domain) - map.Nav.GetClearance(curCell.X, curCell.Y - 1, domain);
                            float glen = (float)Math.Sqrt(gx * gx + gz * gz);
                            bool escaped = false;
                            if (glen > 0.1f)
                            {
                                float ngX = gx / glen;
                                float ngZ = gz / glen;
                                float tX = -ngZ;
                                float tZ = ngX;
                                if (tX * desiredDir.X + tZ * desiredDir.Y < 0f)
                                {
                                    tX = -tX;
                                    tZ = -tZ;
                                }

                                float slideSpeed = Math.Max(2.0f, maxSpeed) * 0.85f * dt;
                                float tanX = tX * 0.85f + ngX * 0.25f;
                                float tanZ = tZ * 0.85f + ngZ * 0.25f;
                                float tLen = (float)Math.Sqrt(tanX * tanX + tanZ * tanZ);
                                float sx = Math.Max(playable.MinX, Math.Min(playable.MaxX, oldX + (tanX / tLen) * slideSpeed));
                                float sz = Math.Max(playable.MinZ, Math.Min(playable.MaxZ, oldZ + (tanZ / tLen) * slideSpeed));
                                var sc = map.Terrain.WorldToCell(sx, sz);
                                if (map.Nav.IsPassable(sc.X, sc.Y, domain))
                                {
                                    nx = sx;
                                    nz = sz;
                                    totalVx = (sx - oldX) / Math.Max(1e-3f, dt);
                                    totalVz = (sz - oldZ) / Math.Max(1e-3f, dt);
                                    escaped = true;
                                }
                                else
                                {
                                    float nudge = Math.Max(1.5f, maxSpeed) * 0.45f * dt;
                                    float ex = Math.Max(playable.MinX, Math.Min(playable.MaxX, oldX + ngX * nudge));
                                    float ez = Math.Max(playable.MinZ, Math.Min(playable.MaxZ, oldZ + ngZ * nudge));
                                    var ec = map.Terrain.WorldToCell(ex, ez);
                                    if (map.Nav.IsPassable(ec.X, ec.Y, domain))
                                    {
                                        nx = ex;
                                        nz = ez;
                                        totalVx = (ex - oldX) / Math.Max(1e-3f, dt);
                                        totalVz = (ez - oldZ) / Math.Max(1e-3f, dt);
                                        escaped = true;
                                    }
                                }
                            }

                            if (!escaped)
                            {
                                ent.Velocity = Float3.Zero;
                                if (isFinalWaypoint && ent.MoveGroupId > 0 && distToWp <= ent.GroupArrivalRadius * 1.25f)
                                {
                                    ent.BlockedNearGoalTimerSec += dt;
                                    if (ent.BlockedNearGoalTimerSec >= 0.35f)
                                    {
                                        ent.Waypoints.Clear();
                                        ent.WaypointIndex = 0;
                                        ent.AttackMoveActive = false;
                                        ent.IsMoveSettled = true;
                                        ent.BlockedNearGoalTimerSec = 0f;
                                    }
                                }
                                else if (hasWaypoints)
                                {
                                    ent.BlockedNearGoalTimerSec += dt;
                                    if (ent.BlockedNearGoalTimerSec >= 0.45f && TryRecoverBlockedWaypoint(ent, map, domain))
                                    {
                                        ent.BlockedNearGoalTimerSec = 0f;
                                    }
                                }
                                continue;
                            }
                        }
                    }
                }

                // Track near-goal stagnation so crowded outer tanks settle cleanly instead of orbiting forever,
                // and recover units snagged along curved shorelines before an intermediate corridor waypoint
                if (hasWaypoints)
                {
                    float moved = (float)Math.Sqrt((nx - oldX) * (nx - oldX) + (nz - oldZ) * (nz - oldZ));
                    if (isFinalWaypoint && ent.MoveGroupId > 0 && distToWp <= ent.GroupArrivalRadius * 1.25f)
                    {
                        if (moved < maxSpeed * dt * 0.25f)
                        {
                            ent.BlockedNearGoalTimerSec += dt;
                            if (ent.BlockedNearGoalTimerSec >= 0.35f)
                            {
                                ent.Waypoints.Clear();
                                ent.WaypointIndex = 0;
                                ent.AttackMoveActive = false;
                                ent.IsMoveSettled = true;
                                ent.BlockedNearGoalTimerSec = 0f;
                                ent.Velocity = Float3.Zero;
                                continue;
                            }
                        }
                        else
                        {
                            ent.BlockedNearGoalTimerSec = Math.Max(0f, ent.BlockedNearGoalTimerSec - dt * 0.5f);
                        }
                    }
                    else
                    {
                        if (moved < maxSpeed * dt * 0.15f)
                        {
                            ent.BlockedNearGoalTimerSec += dt;
                            if (ent.BlockedNearGoalTimerSec >= 0.55f && TryRecoverBlockedWaypoint(ent, map, domain))
                            {
                                ent.BlockedNearGoalTimerSec = 0f;
                            }
                        }
                        else
                        {
                            ent.BlockedNearGoalTimerSec = Math.Max(0f, ent.BlockedNearGoalTimerSec - dt * 0.5f);
                        }
                    }
                }

                // Naval and Amphibious units float cleanly on Math.Max(groundY, waterY)!
                float ny = string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase)
                    ? ent.Position.Y
                    : GridPathfinder.SampleDomainElevation(map.Terrain, domain, nx, nz);

                ent.Velocity = new Float3(totalVx, 0f, totalVz);
                ent.Position = new Float3(nx, ny, nz);

                if (moveVx * moveVx + moveVz * moveVz > 0.05f)
                {
                    float targetYaw = (float)(Math.Atan2(moveVx, moveVz) * (180.0 / Math.PI));
                    float turnRate = Math.Max(30f, ent.Spec.Locomotor?.TurnRateDeg ?? 180f);
                    ent.YawDeg = MoveTowardsAngleDeg(ent.YawDeg, targetYaw, turnRate * dt);
                }

                // C&C vehicle crush
                int myCrush = ent.Spec.Locomotor?.CrushLevel ?? 0;
                if (myCrush > 0 && !string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    float crushRadius = Math.Max(1.0f, ent.Spec.FootprintRadiusMeters);
                    spatialHash.QueryCircleXZ(ent.Position, crushRadius + 1.0f, scratch);
                    for (int c = 0; c < scratch.Count; c++)
                    {
                        var victim = scratch[c];
                        if (!victim.IsAlive || victim.OwnerSeatId == ent.OwnerSeatId || victim.IsStructure) continue;
                        int crushable = victim.Spec.Locomotor?.CrushableLevel ?? 0;
                        if (crushable > 0 && myCrush >= crushable &&
                            SimulationWorld.DistanceXZ(ent.Position, victim.Position) <= crushRadius + victim.Spec.FootprintRadiusMeters * 0.6f)
                        {
                            victim.Hp = 0f;
                            _world.EmitEvent(new SimEvent(SimEventKind.EntityCrushed, _world.WorldTick, ent.OwnerSeatId,
                                ent.EntityId, victim.EntityId, victim.Spec.Id, victim.Position));
                        }
                    }
                }
            }
        }

        private void ResolveOreAndDrillCollision(SimEntity ent, ref float nx, ref float nz, RectF playable)
        {
            var nodes = _world.ResourceNodes;
            if (nodes == null || nodes.Count == 0) return;

            bool isHarvester = ent.Spec.Harvester != null;
            float unitRadius = Math.Min(1.25f, Math.Max(0.45f, ent.Spec.FootprintRadiusMeters * 0.50f));
            const float DrillCollisionRadius = 1.45f;

            for (int n = 0; n < nodes.Count; n++)
            {
                var node = nodes[n];
                float dxDrill = nx - node.Position.X;
                float dzDrill = nz - node.Position.Z;
                float maxRange = node.MaxSpreadRadiusMeters + unitRadius + 2f;
                if (dxDrill * dxDrill + dzDrill * dzDrill > maxRange * maxRange) continue;

                // All ground units physically avoid the central steel ore drill rig.
                float drillMin = unitRadius + DrillCollisionRadius;
                float dDrillSq = dxDrill * dxDrill + dzDrill * dzDrill;
                if (dDrillSq < drillMin * drillMin)
                {
                    float dist = (float)Math.Sqrt(Math.Max(1e-5f, dDrillSq));
                    float push = drillMin - dist;
                    nx += (dxDrill / dist) * push;
                    nz += (dzDrill / dist) * push;
                }

                // Non-harvester combat units collide and slide around active 3D mineral crystal outcrops.
                if (isHarvester) continue;
                for (int p = 0; p < node.Patches.Count; p++)
                {
                    var patch = node.Patches[p];
                    if (!patch.IsActive) continue;
                    float dx = nx - patch.Position.X;
                    float dz = nz - patch.Position.Z;
                    float minSep = unitRadius + patch.CollisionRadius;
                    float distSq = dx * dx + dz * dz;
                    if (distSq >= minSep * minSep) continue;

                    if (distSq < 1e-4f)
                    {
                        dx = 0.1f;
                        dz = 0.1f;
                        distSq = 0.02f;
                    }
                    float dist = (float)Math.Sqrt(distSq);
                    float push = (minSep - dist) * 0.85f;
                    nx += (dx / dist) * push;
                    nz += (dz / dist) * push;
                }
            }

            nx = Math.Max(playable.MinX, Math.Min(playable.MaxX, nx));
            nz = Math.Max(playable.MinZ, Math.Min(playable.MaxZ, nz));
        }

        private bool TryRecoverBlockedWaypoint(SimEntity ent, LoadedMapPackage map, string domain)
        {
            if (ent.WaypointIndex >= ent.Waypoints.Count) return false;
            if (!_world.SquadNav.TryConsumeAutonomousPathBudget()) return false;

            Float3 targetWp = ent.Waypoints[ent.WaypointIndex];
            float cellSize = map.Spec.Bounds?.CellSizeMeters ?? 1f;
            int clearance = NavStaticGrid.ComputeUnitClearanceCells(ent.Spec.FootprintRadiusMeters, cellSize);
            var localPath = GridPathfinder.FindPath(map.Terrain, map.Nav, ent.Position, targetWp, domain, 8192, clearance);
            if (localPath.Count > 1)
            {
                var remaining = new List<Float3>(ent.Waypoints.Count - ent.WaypointIndex + localPath.Count);
                for (int k = 0; k < localPath.Count; k++) remaining.Add(localPath[k]);
                for (int k = ent.WaypointIndex + 1; k < ent.Waypoints.Count; k++) remaining.Add(ent.Waypoints[k]);
                ent.Waypoints.Clear();
                ent.Waypoints.AddRange(remaining);
                ent.WaypointIndex = 0;
            }

            return true;
        }

        private static float MoveTowardsAngleDeg(float current, float target, float maxDelta)
        {
            float diff = (target - current) % 360f;
            if (diff > 180f) diff -= 360f;
            else if (diff < -180f) diff += 360f;
            if (Math.Abs(diff) <= maxDelta) return target;
            return current + Math.Sign(diff) * maxDelta;
        }
    }
}
