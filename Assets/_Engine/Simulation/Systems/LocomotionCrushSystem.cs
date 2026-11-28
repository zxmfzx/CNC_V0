using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    internal sealed class LocomotionCrushSystem
    {
        private readonly SimulationWorld _world;

        // Reusable flat SoA per-tick locomotion scratch buffers (zero GC at 10,000+ units!)
        private Float2[] _desiredDirs = new Float2[256];
        private Float2[] _moveVels = new Float2[256];
        private Float2[] _sepVels = new Float2[256];
        private Float2[] _targetWpXZ = new Float2[256];
        private float[] _distToWp = new float[256];
        private float[] _maxSpeeds = new float[256];
        private bool[] _hasNav = new bool[256];
        private bool[] _isFinalWp = new bool[256];
        private bool[] _skipEntity = new bool[256];

        // Static 8m spatial bucket index over EnvObstacles so 10,000 moving units check O(1) obstacles instead of O(M)!
        private const float ObsBucketSize = 8.0f;
        private const float InvObsBucketSize = 1.0f / ObsBucketSize;
        private readonly Dictionary<long, List<SimEnvObstacle>> _obsBuckets = new Dictionary<long, List<SimEnvObstacle>>(128);
        private int _indexedObsCount;

        // Flat [surfaceId * 4 + domainCode] speed multiplier LUT eliminating 20,000 Dictionary string lookups/tick!
        private readonly float[] _surfaceSpeedLut = new float[256 * 4];
        private readonly bool[] _surfaceSpeedLutPopulated = new bool[256 * 4];

        public LocomotionCrushSystem(SimulationWorld world)
        {
            _world = world;
        }

        private void EnsureBuffers(int count)
        {
            if (_desiredDirs.Length >= count) return;
            int cap = Math.Max(count, _desiredDirs.Length * 2);
            _desiredDirs = new Float2[cap];
            _moveVels = new Float2[cap];
            _sepVels = new Float2[cap];
            _targetWpXZ = new Float2[cap];
            _distToWp = new float[cap];
            _maxSpeeds = new float[cap];
            _hasNav = new bool[cap];
            _isFinalWp = new bool[cap];
            _skipEntity = new bool[cap];
        }

        public void Tick(float dt, List<SimEntity> entities, SpatialHashGrid spatialHash, List<SimEntity> scratch)
        {
            var map = _world.Map;
            var playable = map.Terrain.PlayableBounds;
            var flowFields = _world.FlowFields;
            int topoVersion = map.Nav.TopologyVersion;
            int n = entities.Count;
            if (n == 0) return;

            EnsureBuffers(n);

            // Pass 1: snapshot prev poses and resolve desired velocity from either Waypoints or O(1) Sparse Flow Field
            for (int i = 0; i < n; i++)
            {
                var ent = entities[i];
                ent.PrevPosition = ent.Position;
                ent.PrevYawDeg = ent.YawDeg;
                ent.PrevTurretYawDeg = ent.TurretYawDeg;

                if (!ent.IsAlive || ent.IsStructure || ent.IsTransforming)
                {
                    if (ent.IsAlive) ent.Velocity = Float3.Zero;
                    _skipEntity[i] = true;
                    _hasNav[i] = false;
                    _desiredDirs[i] = Float2.Zero;
                    _moveVels[i] = Float2.Zero;
                    continue;
                }

                _skipEntity[i] = false;
                string domain = ent.Spec.Locomotor?.Domain ?? "Land";
                bool hasWaypoints = ent.WaypointIndex < ent.Waypoints.Count;
                bool hasFlow = !hasWaypoints && ent.ActiveFlowFieldId > 0;
                bool isFinal = hasFlow || (hasWaypoints && ent.WaypointIndex == ent.Waypoints.Count - 1);

                float moveVx = 0f;
                float moveVz = 0f;
                float distToWp = 0f;
                float maxSpeed = 0f;
                Float2 desiredDir = Float2.Zero;
                Float2 wpXZ = Float2.Zero;

                if (hasWaypoints)
                {
                    Float3 wp = ent.Waypoints[ent.WaypointIndex];
                    wpXZ = new Float2(wp.X, wp.Z);
                    float dx = wp.X - ent.Position.X;
                    float dz = wp.Z - ent.Position.Z;
                    distToWp = (float)Math.Sqrt(dx * dx + dz * dz);

                    float arriveR = isFinal
                        ? Math.Max(0.75f, ent.Spec.FootprintRadiusMeters * 0.42f)
                        : 1.85f;

                    bool cascadeSettled = isFinal && ent.MoveGroupId > 0 &&
                        distToWp <= ent.GroupArrivalRadius && distToWp > arriveR &&
                        spatialHash.HasTouchingSettledSquadmate(i);

                    if (distToWp <= arriveR || cascadeSettled)
                    {
                        if (cascadeSettled || isFinal)
                        {
                            ClearNavigationAndSettle(ent);
                            hasWaypoints = false;
                        }
                        else
                        {
                            ent.WaypointIndex++;
                        }
                    }
                    else if (distToWp > 1e-4f)
                    {
                        maxSpeed = ResolveEffectiveMaxSpeed(ent, domain);
                        float speedScale = isFinal && distToWp < 3.2f ? Math.Max(0.32f, distToWp / 3.2f) : 1.0f;
                        desiredDir = new Float2(dx / distToWp, dz / distToWp);
                        moveVx = desiredDir.X * maxSpeed * speedScale;
                        moveVz = desiredDir.Y * maxSpeed * speedScale;
                    }
                }
                else if (hasFlow)
                {
                    Float3 goalPos = ent.FlowGoalPosition;
                    wpXZ = new Float2(goalPos.X, goalPos.Z);
                    float gdx = goalPos.X - ent.Position.X;
                    float gdz = goalPos.Z - ent.Position.Z;
                    distToWp = (float)Math.Sqrt(gdx * gdx + gdz * gdz);
                    float arriveR = Math.Max(1.1f, ent.Spec.FootprintRadiusMeters * 0.55f);

                    bool cascadeSettled = ent.MoveGroupId > 0 &&
                        distToWp <= ent.GroupArrivalRadius && distToWp > arriveR &&
                        spatialHash.HasTouchingSettledSquadmate(i);

                    if (distToWp <= arriveR || cascadeSettled)
                    {
                        ClearNavigationAndSettle(ent);
                        hasFlow = false;
                    }
                    else
                    {
                        maxSpeed = ResolveEffectiveMaxSpeed(ent, domain);
                        float speedScale = distToWp < 3.6f ? Math.Max(0.35f, distToWp / 3.6f) : 1.0f;
                        if (distToWp > 3.5f &&
                            flowFields.TrySampleDirection(ent.ActiveFlowFieldId, map.Terrain, topoVersion, ent.Position.X, ent.Position.Z, out var fDir, out _))
                        {
                            desiredDir = fDir;
                        }
                        else if (distToWp > 1e-4f)
                        {
                            desiredDir = new Float2(gdx / distToWp, gdz / distToWp);
                        }
                        moveVx = desiredDir.X * maxSpeed * speedScale;
                        moveVz = desiredDir.Y * maxSpeed * speedScale;
                    }
                }

                _hasNav[i] = hasWaypoints || hasFlow;
                _isFinalWp[i] = isFinal;
                _targetWpXZ[i] = wpXZ;
                _distToWp[i] = distToWp;
                _maxSpeeds[i] = maxSpeed;
                _desiredDirs[i] = desiredDir;
                _moveVels[i] = new Float2(moveVx, moveVz);
            }

            // Pass 2: deterministic multi-threaded batch crowd steering over contiguous proxy array
            spatialHash.ComputeCrowdSteeringBatch(n, _desiredDirs, _hasNav, _skipEntity, _sepVels);

            // Pass 3: deterministic position integration, collision resolution, progress-based stagnation & crush
            for (int i = 0; i < n; i++)
            {
                if (_skipEntity[i]) continue;

                var ent = entities[i];
                string domain = ent.Spec.Locomotor?.Domain ?? "Land";
                bool hasNav = _hasNav[i];
                bool isFinal = _isFinalWp[i];
                float distToWp = _distToWp[i];
                float maxSpeed = _maxSpeeds[i];
                Float2 desiredDir = _desiredDirs[i];
                float moveVx = _moveVels[i].X;
                float moveVz = _moveVels[i].Y;
                Float2 sepVel = _sepVels[i];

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
                    ResolveEnvObstacleCollisionAndCrush(ent, ref nx, ref nz, totalVx, totalVz, playable);
                    var nextCell = map.Terrain.WorldToCell(nx, nz);
                    if (!IsPassableForEntity(map, ent, nextCell.X, nextCell.Y, domain))
                    {
                        var xOnlyCell = map.Terrain.WorldToCell(nx, oldZ);
                        var zOnlyCell = map.Terrain.WorldToCell(oldX, nz);
                        if (Math.Abs(nx - oldX) > 1e-4f && IsPassableForEntity(map, ent, xOnlyCell.X, xOnlyCell.Y, domain))
                        {
                            nz = oldZ;
                            totalVz = 0f;
                        }
                        else if (Math.Abs(nz - oldZ) > 1e-4f && IsPassableForEntity(map, ent, zOnlyCell.X, zOnlyCell.Y, domain))
                        {
                            nx = oldX;
                            totalVx = 0f;
                        }
                        else
                        {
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
                                if (hasNav)
                                {
                                    ent.BlockedNearGoalTimerSec += dt;
                                    float settleSec = isFinal
                                        ? ((ent.MoveGroupId > 0 && distToWp <= ent.GroupArrivalRadius * 1.25f) ? 0.35f : 0.40f)
                                        : 0.45f;
                                    if (ent.BlockedNearGoalTimerSec >= settleSec)
                                    {
                                        if (isFinal || !TryRecoverBlockedWaypoint(ent, map, domain))
                                        {
                                            ClearNavigationAndSettle(ent);
                                        }
                                        else
                                        {
                                            ent.BlockedNearGoalTimerSec = 0f;
                                        }
                                    }
                                }
                                continue;
                            }
                        }
                    }
                }

                // Progress-toward-goal stagnation detection: sliding sideways along a 45-deg seawall/cliff
                // makes zero forward progress toward targetWp and cleanly settles in <= 0.45s instead of grinding forever!
                if (hasNav && maxSpeed > 0.1f)
                {
                    Float2 wpXZ = _targetWpXZ[i];
                    float newDx = wpXZ.X - nx;
                    float newDz = wpXZ.Y - nz;
                    float newDistToWp = (float)Math.Sqrt(newDx * newDx + newDz * newDz);
                    float netProgress = distToWp - newDistToWp;

                    // For flow-field units moving around a corner, allow tangential motion along the flow vector itself
                    float flowProgress = (nx - oldX) * desiredDir.X + (nz - oldZ) * desiredDir.Y;
                    float effectiveProgress = ent.ActiveFlowFieldId > 0 ? Math.Max(netProgress, flowProgress) : netProgress;

                    float minStep = maxSpeed * dt * (isFinal ? 0.20f : 0.15f);
                    if (effectiveProgress < minStep)
                    {
                        ent.BlockedNearGoalTimerSec += dt;
                        float settleSec = isFinal
                            ? ((ent.MoveGroupId > 0 && distToWp <= ent.GroupArrivalRadius * 1.25f) ? 0.35f : 0.45f)
                            : 0.55f;
                        if (ent.BlockedNearGoalTimerSec >= settleSec)
                        {
                            if (isFinal || !TryRecoverBlockedWaypoint(ent, map, domain))
                            {
                                ClearNavigationAndSettle(ent);
                                ent.Velocity = Float3.Zero;
                                continue;
                            }
                            ent.BlockedNearGoalTimerSec = 0f;
                        }
                    }
                    else
                    {
                        ent.BlockedNearGoalTimerSec = Math.Max(0f, ent.BlockedNearGoalTimerSec - dt * 0.5f);
                    }
                }

                float ny;
                if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    float targetAirY = GridPathfinder.SampleDomainElevation(map.Terrain, "Amphibious", nx, nz)
                        + SimulationWorld.DefaultAirCruiseHeightMeters;
                    ny = ent.Position.Y + (targetAirY - ent.Position.Y) * Math.Min(1f, dt * 4.5f);
                }
                else
                {
                    ny = GridPathfinder.SampleDomainElevation(map.Terrain, domain, nx, nz);
                }

                ent.Velocity = new Float3(totalVx, 0f, totalVz);
                ent.Position = new Float3(nx, ny, nz);

                if (ent.ExitingFactoryEntityId > 0)
                {
                    UpdateFactoryExitExemption(ent);
                }

                if (moveVx * moveVx + moveVz * moveVz > 0.05f)
                {
                    float targetYaw = (float)(Math.Atan2(moveVx, moveVz) * (180.0 / Math.PI));
                    float turnRate = Math.Max(30f, ent.Spec.Locomotor?.TurnRateDeg ?? 180f);
                    ent.YawDeg = MoveTowardsAngleDeg(ent.YawDeg, targetYaw, turnRate * dt);
                }

                int myCrush = ent.Spec.Locomotor?.CrushLevel ?? 0;
                if (myCrush > 0 && !string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                {
                    float crushRadius = Math.Max(1.0f, ent.Spec.FootprintRadiusMeters);
                    spatialHash.QueryHostilesCircleXZ(ent.OwnerSeatId, ent.Position, crushRadius + 1.0f, scratch);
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

        private float ResolveEffectiveMaxSpeed(SimEntity ent, string domain)
        {
            float baseSpeed = ent.Spec.Locomotor?.MaxSpeed ?? 6f;
            if (!_world.HasDynamicSurfaces)
            {
                var cell = _world.Map.Terrain.WorldToCell(ent.Position.X, ent.Position.Z);
                byte surfId = _world.Map.Nav.GetSurfaceId(cell.X, cell.Y);
                byte domCode = SpatialHashGrid.ResolveDomainCode(domain);
                int lutIdx = (surfId << 2) | domCode;
                if (!_surfaceSpeedLutPopulated[lutIdx])
                {
                    string tag = _world.Map.Nav.GetSurfaceTag(cell.X, cell.Y);
                    var rule = _world.Rules.GetSurfaceRule(tag);
                    float m = 1f;
                    if (rule.SpeedMulByDomain != null && rule.SpeedMulByDomain.TryGetValue(domain, out float rm))
                    {
                        m = rm;
                    }
                    _surfaceSpeedLut[lutIdx] = m;
                    _surfaceSpeedLutPopulated[lutIdx] = true;
                }
                return Math.Max(0.5f, baseSpeed * _surfaceSpeedLut[lutIdx]);
            }

            string surfTag = _world.ResolveSurfaceTagAt(ent.Position);
            var surfRule = _world.Rules.GetSurfaceRule(surfTag);
            float surfMul = 1f;
            if (surfRule.SpeedMulByDomain != null && surfRule.SpeedMulByDomain.TryGetValue(domain, out float dm))
            {
                surfMul = dm;
            }
            return Math.Max(0.5f, baseSpeed * surfMul);
        }

        private static void ClearNavigationAndSettle(SimEntity ent)
        {
            ent.Waypoints.Clear();
            ent.WaypointIndex = 0;
            ent.ActiveFlowFieldId = 0;
            ent.AttackMoveActive = false;
            ent.IsMoveSettled = true;
            ent.BlockedNearGoalTimerSec = 0f;
        }

        private void ResolveOreAndDrillCollision(SimEntity ent, ref float nx, ref float nz, RectF playable)
        {
            var nodes = _world.ResourceNodes;
            if (nodes == null || nodes.Count == 0) return;

            float unitRadius = Math.Min(1.25f, Math.Max(0.45f, ent.Spec.FootprintRadiusMeters * 0.50f));
            const float DrillCollisionRadius = 1.45f;

            for (int n = 0; n < nodes.Count; n++)
            {
                var node = nodes[n];
                float dxDrill = nx - node.Position.X;
                float dzDrill = nz - node.Position.Z;
                float drillMin = unitRadius + DrillCollisionRadius;
                float dDrillSq = dxDrill * dxDrill + dzDrill * dzDrill;
                if (dDrillSq < drillMin * drillMin)
                {
                    if (dDrillSq < 1e-5f)
                    {
                        dxDrill = 0.1f;
                        dzDrill = 0.0f;
                        dDrillSq = 0.01f;
                    }
                    float dist = (float)Math.Sqrt(dDrillSq);
                    float push = drillMin - dist;
                    nx += (dxDrill / dist) * push;
                    nz += (dzDrill / dist) * push;
                }
            }

            nx = Math.Max(playable.MinX, Math.Min(playable.MaxX, nx));
            nz = Math.Max(playable.MinZ, Math.Min(playable.MaxZ, nz));
        }

        private static long EncodeObsBucket(int bx, int bz) => ((long)(uint)bx << 32) | (uint)bz;

        private void EnsureObstacleSpatialIndex(IReadOnlyList<SimEnvObstacle> obstacles)
        {
            while (_indexedObsCount < obstacles.Count)
            {
                var obs = obstacles[_indexedObsCount++];
                int bx = (int)Math.Floor(obs.Position.X * InvObsBucketSize);
                int bz = (int)Math.Floor(obs.Position.Z * InvObsBucketSize);
                long key = EncodeObsBucket(bx, bz);
                if (!_obsBuckets.TryGetValue(key, out var list))
                {
                    list = new List<SimEnvObstacle>(4);
                    _obsBuckets[key] = list;
                }
                list.Add(obs);
            }
        }

        private void ResolveEnvObstacleCollisionAndCrush(SimEntity ent, ref float nx, ref float nz, float moveVx, float moveVz, RectF playable)
        {
            var obstacles = _world.EnvObstacles;
            if (obstacles == null || obstacles.Count == 0) return;
            EnsureObstacleSpatialIndex(obstacles);

            bool isInfantry = string.Equals(ent.Spec.Category, "Infantry", StringComparison.OrdinalIgnoreCase);
            int myCrush = ent.Spec.Locomotor?.CrushLevel ?? 0;
            float unitRadius = Math.Min(2.4f, Math.Max(0.45f, ent.Spec.FootprintRadiusMeters * 0.72f));

            int cbX = (int)Math.Floor(nx * InvObsBucketSize);
            int cbZ = (int)Math.Floor(nz * InvObsBucketSize);

            for (int dzB = -1; dzB <= 1; dzB++)
            {
                for (int dxB = -1; dxB <= 1; dxB++)
                {
                    if (!_obsBuckets.TryGetValue(EncodeObsBucket(cbX + dxB, cbZ + dzB), out var bucket))
                    {
                        continue;
                    }
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        var obs = bucket[i];
                        if (!obs.IsAlive) continue;

                        if (isInfantry && obs.Tier == EnvPropLayerTier.SoftBlocker)
                        {
                            continue;
                        }

                        float dx = nx - obs.Position.X;
                        float dz = nz - obs.Position.Z;
                        float minDist = unitRadius + obs.FootprintRadiusMeters * 0.72f;
                        float dSq = dx * dx + dz * dz;
                        if (dSq >= minDist * minDist) continue;

                        if (obs.Tier == EnvPropLayerTier.SoftBlocker && myCrush >= obs.CrushableLevel)
                        {
                            Float3 pushDir = (moveVx * moveVx + moveVz * moveVz) > 0.04f
                                ? new Float3(moveVx, 0f, moveVz).Normalized()
                                : new Float3(-dx, 0f, -dz).Normalized();
                            _world.DestroyEnvObstacle(obs, pushDir, ent.EntityId, ent.OwnerSeatId, "Crush");
                            continue;
                        }

                        if (dSq < 1e-5f)
                        {
                            dx = 0.1f;
                            dz = 0.0f;
                            dSq = 0.01f;
                        }
                        float dist = (float)Math.Sqrt(dSq);
                        float push = minDist - dist;
                        nx += (dx / dist) * push;
                        nz += (dz / dist) * push;
                    }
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
                return true;
            }

            return false;
        }

        private bool IsPassableForEntity(LoadedMapPackage map, SimEntity ent, int cellX, int cellZ, string domain)
        {
            if (map.Nav.IsPassable(cellX, cellZ, domain)) return true;
            if (ent.ExitingFactoryEntityId <= 0) return false;
            if (!_world.TryGetEntity(ent.ExitingFactoryEntityId, out var factory) || !factory.IsAlive)
            {
                ent.ExitingFactoryEntityId = 0;
                return false;
            }

            var cellWorld = map.Terrain.CellToWorld(cellX, cellZ);
            SimulationWorld.GetRotatedStructureFootprintMeters(factory.Spec, factory.YawDeg, out float wm, out float hm);
            float halfW = wm * 0.5f + 1.5f;
            float halfH = hm * 0.5f + 1.5f;
            return Math.Abs(cellWorld.X - factory.Position.X) <= halfW &&
                   Math.Abs(cellWorld.Y - factory.Position.Z) <= halfH;
        }

        private void UpdateFactoryExitExemption(SimEntity ent)
        {
            if (!_world.TryGetEntity(ent.ExitingFactoryEntityId, out var factory) || !factory.IsAlive)
            {
                ent.ExitingFactoryEntityId = 0;
                return;
            }
            SimulationWorld.GetRotatedStructureFootprintMeters(factory.Spec, factory.YawDeg, out float wm, out float hm);
            float halfW = wm * 0.5f + 1.2f;
            float halfH = hm * 0.5f + 1.2f;
            if (Math.Abs(ent.Position.X - factory.Position.X) > halfW ||
                Math.Abs(ent.Position.Z - factory.Position.Z) > halfH)
            {
                ent.ExitingFactoryEntityId = 0;
            }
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
