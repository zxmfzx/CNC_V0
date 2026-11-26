using System;
using System.Collections.Generic;

namespace Cnc.Simulation
{
    /// <summary>
    /// Ticks continuous structure repair (C key) with fractional fund deduction and automatic completion.
    /// </summary>
    internal sealed class StructureOperationsSystem
    {
        private readonly SimulationWorld _world;

        public StructureOperationsSystem(SimulationWorld world)
        {
            _world = world;
        }

        public void Tick(float dt, Dictionary<int, SeatRuntime> seats, List<SimEntity> entities)
        {
            var rules = _world.Database.GlobalRules;
            float hpPerSec = Math.Max(1f, rules?.RepairHpPerSec ?? 45f);
            float costRatio = Math.Max(0f, rules?.RepairCostPerHpRatio ?? 0.50f);

            for (int i = 0; i < entities.Count; i++)
            {
                var ent = entities[i];
                if (!ent.IsAlive || !ent.IsStructure || !ent.IsRepairing) continue;

                if (ent.Hp >= ent.MaxHp - 0.05f)
                {
                    ent.Hp = ent.MaxHp;
                    ent.IsRepairing = false;
                    ent.RepairCostRemainder = 0f;
                    continue;
                }

                if (!seats.TryGetValue(ent.OwnerSeatId, out var seat))
                {
                    ent.IsRepairing = false;
                    continue;
                }

                float desiredHeal = Math.Min(ent.MaxHp - ent.Hp, hpPerSec * dt);
                float costPerHp = ent.Spec.Cost > 0 && ent.MaxHp > 0f
                    ? (ent.Spec.Cost / ent.MaxHp) * costRatio
                    : 0f;
                float desiredCost = desiredHeal * costPerHp;

                if (costPerHp > 0f && seat.Funds <= 0 && ent.RepairCostRemainder + desiredCost >= 1f)
                {
                    ent.IsRepairing = false;
                    continue;
                }

                ent.RepairCostRemainder += desiredCost;
                int wholeCost = (int)Math.Floor(ent.RepairCostRemainder);
                if (wholeCost > 0)
                {
                    if (seat.Funds < wholeCost)
                    {
                        ent.IsRepairing = false;
                        ent.RepairCostRemainder = 0f;
                        continue;
                    }
                    seat.Funds -= wholeCost;
                    ent.RepairCostRemainder -= wholeCost;
                }

                ent.Hp = Math.Min(ent.MaxHp, ent.Hp + desiredHeal);
                if (ent.Hp >= ent.MaxHp - 0.05f)
                {
                    ent.Hp = ent.MaxHp;
                    ent.IsRepairing = false;
                    ent.RepairCostRemainder = 0f;
                }
            }
        }
    }
}
