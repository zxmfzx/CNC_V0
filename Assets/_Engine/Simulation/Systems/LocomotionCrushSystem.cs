using System;
using System.Collections.Generic;
using Cnc.Core;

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
                Float2 sepVel = spatialHash.ComputeSeparationVelocity(ent, scratch);

                float moveVx = 0f;
                float moveVz = 0f;

                if (ent.WaypointIndex < ent.Waypoints.Count)
                {
                    Float3 wp = ent.Waypoints[ent.WaypointIndex];
                    float dx = wp.X - ent.Position.X;
                    float dz = wp.Z - ent.Position.Z;
                    float dist = (float)Math.Sqrt(dx * dx + dz * dz);

                    if (dist <= 0.75f)
                    {
                        ent.WaypointIndex++;
                        if (ent.WaypointIndex >= ent.Waypoints.Count)
                        {
                            ent.Waypoints.Clear();
                            ent.WaypointIndex = 0;
                            ent.AttackMoveActive = false;
                        }
                    }
                    else
                    {
                        string surfTag = _world.ResolveSurfaceTagAt(ent.Position);
                        var surfRule = _world.Rules.GetSurfaceRule(surfTag);
                        float surfMul = 1f;
                        if (surfRule.SpeedMulByDomain != null && surfRule.SpeedMulByDomain.TryGetValue(domain, out float m))
                        {
                            surfMul = m;
                        }

                        float maxSpeed = Math.Max(0.5f, (ent.Spec.Locomotor?.MaxSpeed ?? 6f) * surfMul);
                        moveVx = (dx / dist) * maxSpeed;
                        moveVz = (dz / dist) * maxSpeed;
                    }
                }

                float totalVx = moveVx + sepVel.X;
                float totalVz = moveVz + sepVel.Y;
                float totalSpeedSq = totalVx * totalVx + totalVz * totalVz;

                if (totalSpeedSq < 1e-4f)
                {
                    ent.Velocity = Float3.Zero;
                    continue;
                }

                float nx = Math.Max(playable.MinX, Math.Min(playable.MaxX, ent.Position.X + totalVx * dt));
                float nz = Math.Max(playable.MinZ, Math.Min(playable.MaxZ, ent.Position.Z + totalVz * dt));

                if (!string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    ResolveOreAndDrillCollision(ent, ref nx, ref nz, playable);
                    var nextCell = map.Terrain.WorldToCell(nx, nz);
                    if (!map.Nav.IsPassable(nextCell.X, nextCell.Y, domain))
                    {
                        ent.Velocity = Float3.Zero;
                        continue;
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
