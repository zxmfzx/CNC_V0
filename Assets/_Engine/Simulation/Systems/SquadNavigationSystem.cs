using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    /// <summary>
    /// Unified single-track squad navigation coordinator (Factorio Unit Groups + SC2 Corridor Ribbon &amp; Formation Slotting).
    /// - Clusters move orders by (domain, clearance, proximity) so hundreds of tanks share ONE HPA* search.
    /// - Builds variable-width ribbon waypoints + non-overlapping tactical formation slots at the destination.
    /// - Watches L3 NavChunkGraph versions and lazily reroutes an active group in 1 search if new buildings block its corridor.
    /// - Budgets per-tick autonomous repaths so AI fleets/harvesters never cause CPU spikes.
    /// </summary>
    internal sealed class SquadNavigationSystem
    {
        private const int MaxAutonomousPathsPerTick = 32;
        private const float ClusterProximityMeters = 56f;

        private sealed class SquadMoveGroup
        {
            public int GroupId;
            public string Domain;
            public int ClearanceCells;
            public Float3 Destination;
            public bool AttackMove;
            public float GroupArrivalRadius;
            public readonly List<int> MemberEntityIds = new List<int>(64);
            public readonly List<(int ChunkIdx, int Version)> WatchedChunks = new List<(int, int)>(32);
        }

        private sealed class UnitCluster
        {
            public string Domain;
            public int Clearance;
            public Float3 SeedPos;
            public readonly List<SimEntity> Members = new List<SimEntity>(64);
        }

        private readonly SimulationWorld _world;
        private readonly List<SquadMoveGroup> _activeGroups = new List<SquadMoveGroup>(32);
        private readonly List<UnitCluster> _clusterScratch = new List<UnitCluster>(8);
        private readonly List<Float3> _slotScratch = new List<Float3>(128);
        private readonly List<SimEntity> _rerouteMembers = new List<SimEntity>(64);
        private int _nextGroupId = 1;
        private int _autonomousPathsThisTick;

        public SquadNavigationSystem(SimulationWorld world)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
        }

        public bool TryConsumeAutonomousPathBudget()
        {
            if (_autonomousPathsThisTick >= MaxAutonomousPathsPerTick) return false;
            _autonomousPathsThisTick++;
            return true;
        }

        public void IssueGroupMove(IReadOnlyList<SimEntity> units, Float3 dest, bool attackMove)
        {
            if (units == null || units.Count == 0) return;

            if (units.Count == 1)
            {
                var u = units[0];
                u.MoveGroupId = 0;
                u.GroupArrivalRadius = 0f;
                u.IsMoveSettled = false;
                u.BlockedNearGoalTimerSec = 0f;
                u.LateralLaneRatio = 0f;
                _world.SetEntityMoveGoal(u, dest, attackMove);
                return;
            }

            float cellSize = _world.Map.Spec.Bounds?.CellSizeMeters ?? 1f;
            _clusterScratch.Clear();

            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive || u.IsStructure) continue;
                string dom = u.Spec.Locomotor?.Domain ?? "Land";
                int clr = NavStaticGrid.ComputeUnitClearanceCells(u.Spec.FootprintRadiusMeters, cellSize);

                UnitCluster targetCluster = null;
                float bestD2 = ClusterProximityMeters * ClusterProximityMeters;
                for (int c = 0; c < _clusterScratch.Count; c++)
                {
                    var cand = _clusterScratch[c];
                    if (cand.Clearance != clr || !string.Equals(cand.Domain, dom, StringComparison.OrdinalIgnoreCase))
                        continue;
                    float dx = u.Position.X - cand.SeedPos.X;
                    float dz = u.Position.Z - cand.SeedPos.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 <= bestD2)
                    {
                        bestD2 = d2;
                        targetCluster = cand;
                    }
                }

                if (targetCluster == null)
                {
                    targetCluster = new UnitCluster
                    {
                        Domain = dom,
                        Clearance = clr,
                        SeedPos = u.Position
                    };
                    _clusterScratch.Add(targetCluster);
                }
                targetCluster.Members.Add(u);
            }

            for (int c = 0; c < _clusterScratch.Count; c++)
            {
                var cluster = _clusterScratch[c];
                if (cluster.Members.Count == 1)
                {
                    var u = cluster.Members[0];
                    u.MoveGroupId = 0;
                    u.GroupArrivalRadius = 0f;
                    u.IsMoveSettled = false;
                    u.BlockedNearGoalTimerSec = 0f;
                    u.LateralLaneRatio = 0f;
                    _world.SetEntityMoveGoal(u, dest, attackMove);
                }
                else
                {
                    DispatchClusterCorridor(cluster.Members, cluster.Domain, cluster.Clearance, dest, attackMove);
                }
            }
        }

        public void Tick(IReadOnlyList<SimEntity> entities)
        {
            _autonomousPathsThisTick = 0;
            if (_activeGroups.Count == 0) return;

            var graph = _world.Map.Nav.ChunkGraph;
            for (int gIdx = _activeGroups.Count - 1; gIdx >= 0; gIdx--)
            {
                var group = _activeGroups[gIdx];
                _rerouteMembers.Clear();
                for (int m = 0; m < group.MemberEntityIds.Count; m++)
                {
                    if (_world.TryGetEntity(group.MemberEntityIds[m], out var ent) &&
                        ent.IsAlive &&
                        ent.MoveGroupId == group.GroupId &&
                        ent.HasActiveNavigation)
                    {
                        _rerouteMembers.Add(ent);
                    }
                }

                if (_rerouteMembers.Count == 0)
                {
                    _activeGroups.RemoveAt(gIdx);
                    continue;
                }

                bool topologyChanged = false;
                for (int w = 0; w < group.WatchedChunks.Count; w++)
                {
                    var (chunkIdx, ver) = group.WatchedChunks[w];
                    if (graph.GetChunkVersion(chunkIdx) != ver)
                    {
                        topologyChanged = true;
                        break;
                    }
                }

                if (topologyChanged)
                {
                    _activeGroups.RemoveAt(gIdx);
                    DispatchClusterCorridor(_rerouteMembers, group.Domain, group.ClearanceCells, group.Destination, group.AttackMove);
                }
            }
        }

        private void DispatchClusterCorridor(
            List<SimEntity> members,
            string domain,
            int clearance,
            Float3 dest,
            bool attackMove)
        {
            if (members.Count == 0) return;

            var terrain = _world.Map.Terrain;
            var nav = _world.Map.Nav;
            var graph = nav.ChunkGraph;

            // Compute cluster centroid and pick representative closest to centroid
            float sumX = 0f, sumZ = 0f, sumDiam = 0f;
            for (int i = 0; i < members.Count; i++)
            {
                sumX += members[i].Position.X;
                sumZ += members[i].Position.Z;
                sumDiam += Math.Max(1.4f, members[i].Spec.FootprintRadiusMeters * 2f);
            }
            float centX = sumX / members.Count;
            float centZ = sumZ / members.Count;
            float avgDiam = sumDiam / members.Count;

            SimEntity rep = members[0];
            float bestRepD2 = float.MaxValue;
            for (int i = 0; i < members.Count; i++)
            {
                float dx = members[i].Position.X - centX;
                float dz = members[i].Position.Z - centZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestRepD2)
                {
                    bestRepD2 = d2;
                    rep = members[i];
                }
            }

            int budget = Math.Max(65536, nav.Width * 96);
            var spine = GridPathfinder.FindCorridor(terrain, nav, rep.Position, dest, domain, budget, clearance);

            Float3 effectiveAnchor = dest;
            if (spine.Count > 0)
            {
                var tail = spine[spine.Count - 1].Position;
                if (SimulationWorld.DistanceXZ(tail, dest) > 22f)
                {
                    effectiveAnchor = tail;
                }
            }

            // Compute forward/right basis from cluster centroid to final anchor
            float fwdX = effectiveAnchor.X - centX;
            float fwdZ = effectiveAnchor.Z - centZ;
            float fwdLen = (float)Math.Sqrt(fwdX * fwdX + fwdZ * fwdZ);
            if (fwdLen < 0.1f)
            {
                fwdX = 0f;
                fwdZ = 1f;
            }
            else
            {
                fwdX /= fwdLen;
                fwdZ /= fwdLen;
            }
            float rightX = fwdZ;
            float rightZ = -fwdX;

            // Assign each member's lateral lane ratio in [-1..+1] by sorting along (pos - centroid) . right
            var lateralSorted = new List<SimEntity>(members);
            lateralSorted.Sort((a, b) =>
            {
                float pa = (a.Position.X - centX) * rightX + (a.Position.Z - centZ) * rightZ;
                float pb = (b.Position.X - centX) * rightX + (b.Position.Z - centZ) * rightZ;
                return pa.CompareTo(pb);
            });
            for (int i = 0; i < lateralSorted.Count; i++)
            {
                float ratio = lateralSorted.Count <= 1 ? 0f : (-1f + 2f * i / (lateralSorted.Count - 1));
                lateralSorted[i].LateralLaneRatio = ratio;
            }

            // Sort members front-to-back for tactical formation slotting (heaviest crush / HP forward)
            var slotOrder = new List<SimEntity>(members);
            slotOrder.Sort((a, b) =>
            {
                int ca = a.Spec.Locomotor?.CrushLevel ?? 0;
                int cb = b.Spec.Locomotor?.CrushLevel ?? 0;
                int cmp = cb.CompareTo(ca);
                if (cmp != 0) return cmp;
                cmp = b.MaxHp.CompareTo(a.MaxHp);
                return cmp != 0 ? cmp : a.EntityId.CompareTo(b.EntityId);
            });

            float slotSpacing = Math.Max(2.2f, avgDiam * 1.22f);
            BuildFormationSlots(terrain, nav, domain, clearance, effectiveAnchor, fwdX, fwdZ, rightX, rightZ, slotOrder.Count, slotSpacing, _slotScratch);
            float arrivalRadius = Math.Max(4.2f, slotSpacing * (float)Math.Sqrt(slotOrder.Count) * 0.65f + 2.5f);
            float clusterHalfWidth = Math.Min(14f, Math.Max(3.0f, (float)Math.Sqrt(slotOrder.Count) * slotSpacing * 0.55f));

            int groupId = _nextGroupId++;
            var group = new SquadMoveGroup
            {
                GroupId = groupId,
                Domain = domain,
                ClearanceCells = clearance,
                Destination = dest,
                AttackMove = attackMove,
                GroupArrivalRadius = arrivalRadius
            };

            for (int k = 0; k < spine.Count; k++)
            {
                int ch = spine[k].ChunkIndex;
                if (ch < 0) continue;
                bool dup = false;
                for (int w = 0; w < group.WatchedChunks.Count; w++)
                {
                    if (group.WatchedChunks[w].ChunkIdx == ch)
                    {
                        dup = true;
                        break;
                    }
                }
                if (!dup)
                {
                    group.WatchedChunks.Add((ch, graph.GetChunkVersion(ch)));
                }
            }

            bool isAir = string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase);

            // For large armies (>= 12 ground/amphibious/naval units), build a shared Sparse Corridor Flow Field
            // so 1,000-10,000 units steer in O(1) without duplicating per-unit waypoint lists!
            SparseFlowFieldCache.FlowFieldInstance sharedFlow = null;
            if (!isAir && slotOrder.Count >= 12 && spine.Count > 0)
            {
                sharedFlow = _world.FlowFields.GetOrBuildCorridorField(terrain, nav, spine, effectiveAnchor, domain, clearance);
            }

            for (int m = 0; m < slotOrder.Count; m++)
            {
                var u = slotOrder[m];
                u.Waypoints.Clear();
                u.WaypointIndex = 0;
                u.ActiveFlowFieldId = 0;
                u.TargetEntityId = -1;
                u.MoveGroupId = groupId;
                u.GroupArrivalRadius = arrivalRadius;
                u.IsMoveSettled = false;
                u.BlockedNearGoalTimerSec = 0f;
                u.AttackMoveActive = attackMove;

                Float3 slotPos = m < _slotScratch.Count ? _slotScratch[m] : effectiveAnchor;

                if (sharedFlow != null)
                {
                    u.ActiveFlowFieldId = sharedFlow.FieldId;
                    u.FlowGoalPosition = slotPos;
                    u.AttackMoveDestination = slotPos;
                    group.MemberEntityIds.Add(u.EntityId);
                    continue;
                }

                if (spine.Count > 1)
                {
                    for (int k = 0; k < spine.Count - 1; k++)
                    {
                        Float3 curP = spine[k].Position;
                        Float3 nextP = spine[k + 1].Position;
                        float sdx = nextP.X - curP.X;
                        float sdz = nextP.Z - curP.Z;
                        float slen = (float)Math.Sqrt(sdx * sdx + sdz * sdz);
                        float srX = slen > 0.01f ? sdz / slen : rightX;
                        float srZ = slen > 0.01f ? -sdx / slen : rightZ;

                        float maxSpread = Math.Min(Math.Max(0f, spine[k].HalfWidthMeters - 2.5f) * 0.85f, clusterHalfWidth);
                        if (maxSpread > 0.6f && Math.Abs(u.LateralLaneRatio) > 0.05f && !isAir)
                        {
                            float ox = curP.X + srX * (u.LateralLaneRatio * maxSpread);
                            float oz = curP.Z + srZ * (u.LateralLaneRatio * maxSpread);
                            var cell = terrain.WorldToCell(ox, oz);
                            if (nav.IsPassableWithClearance(cell.X, cell.Y, domain, clearance))
                            {
                                float oy = GridPathfinder.SampleDomainElevation(terrain, domain, ox, oz);
                                u.Waypoints.Add(new Float3(ox, oy, oz));
                                continue;
                            }
                        }
                        u.Waypoints.Add(curP);
                    }
                }

                u.Waypoints.Add(slotPos);
                u.AttackMoveDestination = slotPos;
                group.MemberEntityIds.Add(u.EntityId);
            }

            if (group.WatchedChunks.Count > 0)
            {
                _activeGroups.Add(group);
            }
        }

        private static void BuildFormationSlots(
            ITerrainSampler terrain,
            NavStaticGrid nav,
            string domain,
            int clearance,
            Float3 anchor,
            float fwdX,
            float fwdZ,
            float rightX,
            float rightZ,
            int count,
            float spacing,
            List<Float3> outSlots)
        {
            outSlots.Clear();
            bool isAir = string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase);
            var playable = terrain.PlayableBounds;

            int cols = Math.Max(2, (int)Math.Ceiling(Math.Sqrt(count) * 1.45));
            int totalRows = (count + cols - 1) / cols;
            const float GoldenAngle = 2.39996323f;

            for (int i = 0; i < count; i++)
            {
                int row = i / cols;
                int col = i % cols;
                int colsInRow = Math.Min(cols, count - row * cols);
                float colOffset = (col - (colsInRow - 1) * 0.5f) * spacing;
                float rowOffset = ((totalRows - 1) * 0.45f - row) * spacing;

                float candX = anchor.X + rightX * colOffset + fwdX * rowOffset;
                float candZ = anchor.Z + rightZ * colOffset + fwdZ * rowOffset;
                candX = Math.Max(playable.MinX + 1f, Math.Min(playable.MaxX - 1f, candX));
                candZ = Math.Max(playable.MinZ + 1f, Math.Min(playable.MaxZ - 1f, candZ));

                if (!isAir)
                {
                    var cell = terrain.WorldToCell(candX, candZ);
                    if (!nav.IsPassableWithClearance(cell.X, cell.Y, domain, clearance))
                    {
                        bool found = false;
                        // 1. Try pulling inward toward anchor
                        for (float pull = 0.7f; pull >= 0.15f; pull -= 0.25f)
                        {
                            float px = anchor.X + (candX - anchor.X) * pull;
                            float pz = anchor.Z + (candZ - anchor.Z) * pull;
                            var pc = terrain.WorldToCell(px, pz);
                            if (nav.IsPassableWithClearance(pc.X, pc.Y, domain, clearance))
                            {
                                candX = px;
                                candZ = pz;
                                found = true;
                                break;
                            }
                        }

                        // 2. Spiral around anchor for a clean standable slot
                        if (!found)
                        {
                            for (int ring = 1; ring <= 16; ring++)
                            {
                                float rr = spacing * (0.45f * (float)Math.Sqrt(ring + i * 0.35f));
                                float ang = (i + ring) * GoldenAngle;
                                float px = Math.Max(playable.MinX + 1f, Math.Min(playable.MaxX - 1f, anchor.X + (float)Math.Cos(ang) * rr));
                                float pz = Math.Max(playable.MinZ + 1f, Math.Min(playable.MaxZ - 1f, anchor.Z + (float)Math.Sin(ang) * rr));
                                var pc = terrain.WorldToCell(px, pz);
                                if (nav.IsPassableWithClearance(pc.X, pc.Y, domain, clearance))
                                {
                                    candX = px;
                                    candZ = pz;
                                    found = true;
                                    break;
                                }
                            }
                        }

                        if (!found)
                        {
                            candX = anchor.X;
                            candZ = anchor.Z;
                        }
                    }
                }

                float y = GridPathfinder.SampleDomainElevation(terrain, domain, candX, candZ);
                outSlots.Add(new Float3(candX, y, candZ));
            }
        }
    }
}
