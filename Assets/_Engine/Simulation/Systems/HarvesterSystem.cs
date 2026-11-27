using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.Simulation
{
    internal sealed class HarvesterSystem
    {
        private readonly SimulationWorld _world;

        public HarvesterSystem(SimulationWorld world)
        {
            _world = world;
        }

        public void Tick(float dt, Dictionary<int, SeatRuntime> seats, List<SimEntity> entities, List<SimResourceNode> nodes)
        {
            for (int i = 0; i < entities.Count; i++)
            {
                var harv = entities[i];
                var hSpec = harv.Spec.Harvester;
                if (!harv.IsAlive || hSpec == null) continue;

                if (harv.HarvesterRepathCooldownSec > 0f)
                {
                    harv.HarvesterRepathCooldownSec = Math.Max(0f, harv.HarvesterRepathCooldownSec - dt);
                }

                switch (harv.HarvesterState)
                {
                    case HarvesterCycleState.MovingToOre:
                        int oreIdx = FindNearestOreNode(harv.Position, nodes);
                        if (oreIdx < 0) break;
                        harv.AssignedOreNodeIndex = oreIdx;
                        var node = nodes[oreIdx];
                        var targetPatch = _world.FindNearestActiveOrePatch(harv.Position, node.MaxSpreadRadiusMeters + 60f);
                        Float3 harvestSpot = targetPatch != null ? targetPatch.Position : node.Position;
                        if (SimulationWorld.DistanceXZ(harv.Position, harvestSpot) <= 4.2f)
                        {
                            harv.Waypoints.Clear();
                            harv.HarvesterState = HarvesterCycleState.Harvesting;
                        }
                        else if (harv.WaypointIndex >= harv.Waypoints.Count && harv.HarvesterRepathCooldownSec <= 0f)
                        {
                            if (_world.SquadNav.TryConsumeAutonomousPathBudget())
                            {
                                bool found = _world.SetEntityMoveGoal(harv, harvestSpot, attackMove: false);
                                if (!found) harv.HarvesterRepathCooldownSec = 1.0f;
                            }
                        }
                        break;

                    case HarvesterCycleState.Harvesting:
                        if (harv.AssignedOreNodeIndex < 0 || harv.AssignedOreNodeIndex >= nodes.Count)
                        {
                            harv.HarvesterState = HarvesterCycleState.MovingToOre;
                            break;
                        }
                        var activeNode = nodes[harv.AssignedOreNodeIndex];
                        if (activeNode.RemainingValue <= 0f)
                        {
                            harv.HarvesterState = harv.CarriedResources > 0f
                                ? HarvesterCycleState.ReturningToRefinery
                                : HarvesterCycleState.MovingToOre;
                            break;
                        }
                        float wanted = Math.Min(hSpec.HarvestRatePerSec * dt, hSpec.CarryCapacity - harv.CarriedResources);
                        var minePatch = _world.FindNearestActiveOrePatch(harv.Position, 7.5f);
                        float mined;
                        if (minePatch != null)
                        {
                            mined = _world.HarvestOreFromPatch(minePatch, wanted);
                        }
                        else
                        {
                            mined = Math.Min(activeNode.RemainingValue, wanted);
                            activeNode.RemainingValue -= mined;
                        }
                        harv.CarriedResources += mined;
                        if (harv.CarriedResources >= hSpec.CarryCapacity - 0.01f || activeNode.RemainingValue <= 0f)
                        {
                            harv.HarvesterState = HarvesterCycleState.ReturningToRefinery;
                        }
                        else if (minePatch == null)
                        {
                            // Finished this edge crystal; advance smoothly to the next patch!
                            harv.HarvesterState = HarvesterCycleState.MovingToOre;
                        }
                        break;

                    case HarvesterCycleState.ReturningToRefinery:
                        SimEntity refinery = FindNearestRefinery(harv.OwnerSeatId, harv.Position, entities);
                        if (refinery == null) break;
                        if (SimulationWorld.DistanceXZ(harv.Position, refinery.Position) <= 7.5f)
                        {
                            harv.Waypoints.Clear();
                            harv.HarvesterState = HarvesterCycleState.Unloading;
                        }
                        else if (harv.WaypointIndex >= harv.Waypoints.Count && harv.HarvesterRepathCooldownSec <= 0f)
                        {
                            if (_world.SquadNav.TryConsumeAutonomousPathBudget())
                            {
                                bool found = _world.SetEntityMoveGoal(harv, refinery.Position, attackMove: false);
                                if (!found) harv.HarvesterRepathCooldownSec = 1.0f;
                            }
                        }
                        break;

                    case HarvesterCycleState.Unloading:
                        // If the nearby refinery was destroyed or powered down, wait or reroute.
                        SimEntity activeRef = FindNearestRefinery(harv.OwnerSeatId, harv.Position, entities);
                        if (activeRef == null || SimulationWorld.DistanceXZ(harv.Position, activeRef.Position) > 9.5f)
                        {
                            harv.HarvesterState = HarvesterCycleState.ReturningToRefinery;
                            break;
                        }

                        float unloaded = Math.Min(harv.CarriedResources, hSpec.UnloadRatePerSec * dt);
                        harv.CarriedResources -= unloaded;
                        harv.UnloadFundsRemainder += unloaded;
                        int wholeFunds = (int)Math.Floor(harv.UnloadFundsRemainder);
                        if (wholeFunds > 0 && seats.TryGetValue(harv.OwnerSeatId, out var ownerSeat))
                        {
                            ownerSeat.Funds += wholeFunds;
                            harv.UnloadFundsRemainder -= wholeFunds;
                        }

                        if (harv.CarriedResources <= 0.01f)
                        {
                            // Flush any residual fractional ore when load completes
                            if (harv.UnloadFundsRemainder >= 0.5f && seats.TryGetValue(harv.OwnerSeatId, out var s))
                            {
                                s.Funds += 1;
                            }
                            harv.UnloadFundsRemainder = 0f;
                            harv.CarriedResources = 0f;
                            harv.HarvesterState = HarvesterCycleState.MovingToOre;
                        }
                        break;
                }
            }
        }

        private static int FindNearestOreNode(Float3 fromPos, List<SimResourceNode> nodes)
        {
            int bestIdx = -1;
            float bestDist = float.MaxValue;
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].RemainingValue <= 0f) continue;
                float d = SimulationWorld.DistanceXZ(fromPos, nodes[i].Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private static SimEntity FindNearestRefinery(int seatId, Float3 fromPos, List<SimEntity> entities)
        {
            SimEntity best = null;
            float bestDist = float.MaxValue;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive || e.OwnerSeatId != seatId || !e.Spec.IsRefinery || e.IsPowerDisabled) continue;
                float d = SimulationWorld.DistanceXZ(fromPos, e.Position);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = e;
                }
            }
            return best;
        }
    }
}
