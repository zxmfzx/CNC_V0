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
                if (!factory.IsAlive) continue;
                if (factory.DoorOpenRemainingSec > 0f)
                {
                    factory.DoorOpenRemainingSec = Math.Max(0f, factory.DoorOpenRemainingSec - dt);
                }
                if (factory.IsPowerDisabled || factory.ProductionQueue.Count == 0) continue;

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
                if (current.RemainingSec <= 0.66f && current.RemainingSec > 0f)
                {
                    // Pre-open factory door 0.66s before roll-out (matching RA3 DoorOpeningTime="0.66s")
                    if (factory.DoorOpenRemainingSec < 3.6f) factory.DoorOpenRemainingSec = 3.6f;
                }
                if (current.RemainingSec <= 0f)
                {
                    factory.ProductionQueue.Dequeue();
                    factory.DoorOpenRemainingSec = Math.Max(factory.DoorOpenRemainingSec, 3.0f);
                    _world.Database.Entities.TryGetById(current.DefId, out var spawnedSpec);
                    Float3 rallyPos = ResolveFactoryRallyPosition(factory, spawnedSpec);
                    string domain = spawnedSpec?.Locomotor?.Domain ?? "Land";
                    bool isAir = string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase);

                    if (isAir)
                    {
                        Float3 airSpawn = new Float3(factory.Position.X, factory.Position.Y, factory.Position.Z);
                        float airYaw = ComputeYawToward(airSpawn, rallyPos, factory.YawDeg);
                        var spawnedAir = _world.SpawnEntity(current.DefId, factory.OwnerSeatId, airSpawn, airYaw);
                        if (spawnedAir != null)
                        {
                            spawnedAir.Waypoints.Add(rallyPos);
                            spawnedAir.WaypointIndex = 0;
                        }
                    }
                    else
                    {
                        Float3 bayPos = ResolveFactoryInternalSpawnPosition(factory, spawnedSpec, rallyPos);
                        float exitYaw = ComputeYawToward(bayPos, rallyPos, factory.YawDeg);
                        var spawned = _world.SpawnEntity(current.DefId, factory.OwnerSeatId, bayPos, exitYaw);
                        if (spawned != null)
                        {
                            spawned.ExitingFactoryEntityId = factory.EntityId;
                            spawned.Waypoints.Add(rallyPos);
                            spawned.WaypointIndex = 0;
                            spawned.IsMoveSettled = false;
                        }
                    }
                }
            }
        }

        private Float3 ResolveFactoryInternalSpawnPosition(SimEntity factory, EntitySpec prodSpec, Float3 rallyPos)
        {
            string domain = prodSpec?.Locomotor?.Domain ?? "Land";
            float sx = factory.Position.X;
            float sz = factory.Position.Z;

            if (factory.Spec.FactoryExitStartOffset != null && factory.Spec.FactoryExitStartOffset.Length >= 2)
            {
                RotateLocalOffset(factory.YawDeg, factory.Spec.FactoryExitStartOffset[0], factory.Spec.FactoryExitStartOffset[1], out float ox, out float oz);
                sx += ox;
                sz += oz;
            }
            else
            {
                // Spawn slightly inside the exit side of the bay so the unit visibly rolls down the ramp / out the door
                float dx = rallyPos.X - factory.Position.X;
                float dz = rallyPos.Z - factory.Position.Z;
                float len = (float)Math.Sqrt(dx * dx + dz * dz);
                if (len > 0.1f)
                {
                    SimulationWorld.GetStructureFootprintMeters(factory.Spec, out float wm, out float hm);
                    float bayLead = Math.Min(2.0f, Math.Max(wm, hm) * 0.15f);
                    sx += (dx / len) * bayLead;
                    sz += (dz / len) * bayLead;
                }
            }

            float sy = GridPathfinder.SampleDomainElevation(_world.Map.Terrain, domain, sx, sz);
            return new Float3(sx, sy, sz);
        }

        private Float3 ResolveFactoryRallyPosition(SimEntity factory, EntitySpec prodSpec)
        {
            SimulationWorld.GetStructureFootprintMeters(factory.Spec, out float wm, out float hm);
            float baseOffset = Math.Max(wm, hm) * 0.5f + 3.8f;
            string domain = prodSpec?.Locomotor?.Domain ?? "Land";
            var map = _world.Map;
            var playable = map.Terrain.PlayableBounds;

            // Preferred exit direction: explicit factoryRallyOffset or building forward (+Z rotated by YawDeg)
            float prefX, prefZ;
            if (factory.Spec.FactoryRallyOffset != null && factory.Spec.FactoryRallyOffset.Length >= 2)
            {
                RotateLocalOffset(factory.YawDeg, factory.Spec.FactoryRallyOffset[0], factory.Spec.FactoryRallyOffset[1], out float rx, out float rz);
                prefX = factory.Position.X + rx;
                prefZ = factory.Position.Z + rz;
            }
            else
            {
                RotateLocalOffset(factory.YawDeg, 0f, baseOffset, out float rx, out float rz);
                prefX = factory.Position.X + rx;
                prefZ = factory.Position.Z + rz;
            }

            if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
            {
                float sx = Math.Max(playable.MinX + 2f, Math.Min(playable.MaxX - 2f, prefX));
                float sz = Math.Max(playable.MinZ + 2f, Math.Min(playable.MaxZ - 2f, prefZ));
                float sy = GridPathfinder.SampleDomainElevation(map.Terrain, "Amphibious", sx, sz) + SimulationWorld.DefaultAirCruiseHeightMeters;
                return new Float3(sx, sy, sz);
            }

            // 1. Try preferred front ramp/door rally point first (authentic RA3 NaturalRallyPoint!)
            if (prefX >= playable.MinX + 1f && prefX <= playable.MaxX - 1f &&
                prefZ >= playable.MinZ + 1f && prefZ <= playable.MaxZ - 1f)
            {
                var prefCell = map.Terrain.WorldToCell(prefX, prefZ);
                if (map.Nav.IsPassable(prefCell.X, prefCell.Y, domain))
                {
                    float y = GridPathfinder.SampleDomainElevation(map.Terrain, domain, prefX, prefZ);
                    return new Float3(prefX, y, prefZ);
                }
            }

            // 2. Fallback: probe 8 directions starting from factory forward so Naval docks & cramped bases always find a passable exit
            double baseRad = factory.YawDeg * (Math.PI / 180.0);
            float[] ringOffsets = { baseOffset, baseOffset + 3.0f, baseOffset + 6.5f };
            for (int r = 0; r < ringOffsets.Length; r++)
            {
                float dist = ringOffsets[r];
                for (int dir = 0; dir < 8; dir++)
                {
                    double ang = baseRad + dir * (Math.PI * 0.25);
                    float cx = factory.Position.X + (float)Math.Sin(ang) * dist;
                    float cz = factory.Position.Z + (float)Math.Cos(ang) * dist;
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

            return new Float3(
                Math.Max(playable.MinX + 1f, Math.Min(playable.MaxX - 1f, prefX)),
                factory.Position.Y,
                Math.Max(playable.MinZ + 1f, Math.Min(playable.MaxZ - 1f, prefZ)));
        }

        private static void RotateLocalOffset(float yawDeg, float localX, float localZ, out float worldX, out float worldZ)
        {
            double rad = yawDeg * (Math.PI / 180.0);
            float s = (float)Math.Sin(rad);
            float c = (float)Math.Cos(rad);
            worldX = localX * c + localZ * s;
            worldZ = -localX * s + localZ * c;
        }

        private static float ComputeYawToward(Float3 from, Float3 to, float fallbackYaw)
        {
            float dx = to.X - from.X;
            float dz = to.Z - from.Z;
            if (dx * dx + dz * dz < 1e-4f) return fallbackYaw;
            return (float)(Math.Atan2(dx, dz) * (180.0 / Math.PI));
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
