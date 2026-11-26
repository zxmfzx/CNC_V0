using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.Simulation
{
    internal sealed class ProductionSystem
    {
        private readonly SimulationWorld _world;

        public ProductionSystem(SimulationWorld world)
        {
            _world = world;
        }

        public void Tick(float dt, Dictionary<int, SeatRuntime> seats, List<SimEntity> entities)
        {
            var rules = _world.Database.GlobalRules;
            float bonusPerExtra = Math.Max(0f, rules?.ExtraFactorySpeedBonus ?? 0.35f);
            float lowPowerMul = Math.Max(0.1f, Math.Min(1f, rules?.LowPowerSpeedMul ?? 0.50f));

            foreach (var seat in seats.Values)
            {
                TickStructureSlot(seat, isDefense: false, dt, bonusPerExtra, lowPowerMul);
                TickStructureSlot(seat, isDefense: true, dt, bonusPerExtra, lowPowerMul);
            }

            for (int i = 0; i < entities.Count; i++)
            {
                var factory = entities[i];
                if (!factory.IsAlive || factory.IsPowerDisabled || factory.ProductionQueue.Count == 0) continue;

                int sameTypeCount = 0;
                for (int j = 0; j < entities.Count; j++)
                {
                    var other = entities[j];
                    if (other.IsAlive && !other.IsPowerDisabled && other.OwnerSeatId == factory.OwnerSeatId &&
                        string.Equals(other.Spec.Id, factory.Spec.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        sameTypeCount++;
                    }
                }
                float factoryMul = 1f + Math.Max(0, sameTypeCount - 1) * bonusPerExtra;
                float powerMul = seats.TryGetValue(factory.OwnerSeatId, out var seat) && seat.IsLowPower ? lowPowerMul : 1.0f;

                var current = factory.ProductionQueue.Peek();
                current.RemainingSec -= dt * powerMul * factoryMul;
                if (current.RemainingSec <= 0f)
                {
                    factory.ProductionQueue.Dequeue();
                    SimulationWorld.GetStructureGridSize(factory.Spec, out int fw, out int fh);
                    float exitOffset = Math.Max(fw, fh) * (_world.Map.Spec.Bounds?.CellSizeMeters ?? 2f) + 2f;
                    Float3 rallyPos = new Float3(factory.Position.X + exitOffset, factory.Position.Y, factory.Position.Z);
                    _world.SpawnEntity(current.DefId, factory.OwnerSeatId, rallyPos);
                }
            }
        }

        private void TickStructureSlot(SeatRuntime seat, bool isDefense, float dt, float bonusPerExtra, float lowPowerMul)
        {
            var slot = seat.GetStructureSlot(isDefense);
            if (slot == null) return;

            int hubCount = _world.CountBuildHubs(seat.SeatId);
            if (hubCount <= 0)
            {
                seat.Funds += slot.PaidCost;
                seat.SetStructureSlot(isDefense, null);
                return;
            }

            if (!slot.IsReady)
            {
                if (_world.Database.Entities.TryGetById(slot.DefId, out var slotSpec) &&
                    !_world.SeatHasPrerequisites(seat.SeatId, slotSpec.Prerequisites))
                {
                    seat.Funds += slot.PaidCost;
                    seat.SetStructureSlot(isDefense, null);
                    return;
                }

                float conYardMul = 1f + Math.Max(0, hubCount - 1) * bonusPerExtra;
                float powerMul = seat.IsLowPower ? lowPowerMul : 1.0f;
                slot.RemainingSec = Math.Max(0f, slot.RemainingSec - dt * powerMul * conYardMul);
            }
        }
    }
}
