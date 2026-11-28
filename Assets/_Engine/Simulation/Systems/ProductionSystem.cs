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
                    _world.Database.Entities.TryGetById(current.DefId, out var spawnedSpec);
                    Float3 rallyPos = ResolveFactorySpawnPosition(factory, spawnedSpec);
                    _world.SpawnEntity(current.DefId, factory.OwnerSeatId, rallyPos);
                }
            }
        }

        private Float3 ResolveFactorySpawnPosition(SimEntity factory, EntitySpec prodSpec)
        {
            SimulationWorld.GetStructureFootprintMeters(factory.Spec, out float wm, out float hm);
            float baseOffset = Math.Max(wm, hm) * 0.5f + 3.5f;
            string domain = prodSpec?.Locomotor?.Domain ?? "Land";
            var map = _world.Map;
            var playable = map.Terrain.PlayableBounds;

            if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
            {
                float sx = Math.Max(playable.MinX, Math.Min(playable.MaxX, factory.Position.X + baseOffset));
                float sz = Math.Max(playable.MinZ, Math.Min(playable.MaxZ, factory.Position.Z));
                return new Float3(sx, factory.Position.Y, sz);
            }

            // Probe 8 compass directions across expanding rings so Naval docks always spawn ships in passable water
            // and land factories avoid spawning units into adjacent cliffs/seawalls.
            float[] ringOffsets = { baseOffset, baseOffset + 3.0f, baseOffset + 6.5f };
            for (int r = 0; r < ringOffsets.Length; r++)
            {
                float dist = ringOffsets[r];
                for (int dir = 0; dir < 8; dir++)
                {
                    double ang = dir * (Math.PI * 0.25);
                    float cx = factory.Position.X + (float)Math.Cos(ang) * dist;
                    float cz = factory.Position.Z + (float)Math.Sin(ang) * dist;
                    if (cx < playable.MinX + 1f || cx > playable.MaxX - 1f || cz < playable.MinZ + 1f || cz > playable.MaxZ - 1f)
                        continue;
                    var cell = map.Terrain.WorldToCell(cx, cz);
                    if (map.Nav.IsPassable(cell.X, cell.Y, domain))
                    {
                        float y = GridPathfinder.SampleDomainElevation(map.Terrain, domain, cx, cz);
                        return new Float3(cx, y, cz);
                    }
                }
            }

            return new Float3(factory.Position.X + baseOffset, factory.Position.Y, factory.Position.Z);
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
