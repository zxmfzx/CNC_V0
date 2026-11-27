using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.Simulation
{
    internal sealed class SeatRuntime : IPlayerSeat
    {
        private readonly SimulationWorld _world;
        public int SeatId { get; }
        public string FactionId { get; }
        public int HouseColorSlot { get; }
        public bool IsHuman { get; }
        public int Funds { get; set; }
        public int PowerProduced { get; private set; }
        public int PowerConsumed { get; private set; }
        public bool IsLowPower => PowerConsumed > PowerProduced;
        public SeatFogOfWar Fog { get; }
        public SeatFogOfWar FogState => Fog;

        private StructureBuildSlot _buildingSlot;
        private StructureBuildSlot _defenseSlot;
        private readonly Dictionary<PrimaryBuildingCategory, int> _primaryByCategory =
            new Dictionary<PrimaryBuildingCategory, int>(6);
        private readonly HashSet<PrimaryBuildingCategory> _explicitPrimaryCategories =
            new HashSet<PrimaryBuildingCategory>();

        public SeatRuntime(
            SimulationWorld world,
            int seatId,
            string factionId,
            int houseColorSlot,
            bool isHuman,
            int startingFunds,
            int fogGridW,
            int fogGridH,
            int fogStride = 1)
        {
            _world = world;
            SeatId = seatId;
            FactionId = factionId ?? string.Empty;
            HouseColorSlot = houseColorSlot;
            IsHuman = isHuman;
            Funds = startingFunds;
            Fog = new SeatFogOfWar(seatId, fogGridW, fogGridH, fogStride);
        }

        public StructureBuildSlot GetStructureSlot(bool isDefense) => isDefense ? _defenseSlot : _buildingSlot;

        public void SetStructureSlot(bool isDefense, StructureBuildSlot slot)
        {
            if (isDefense) _defenseSlot = slot;
            else _buildingSlot = slot;
        }

        public int GetPrimaryEntityId(PrimaryBuildingCategory category) =>
            _primaryByCategory.TryGetValue(category, out int id) ? id : -1;

        public void SetPrimaryEntityId(PrimaryBuildingCategory category, int entityId) =>
            _primaryByCategory[category] = entityId;

        public void ClearPrimaryEntityId(PrimaryBuildingCategory category) =>
            _primaryByCategory.Remove(category);

        public void MarkExplicitPrimary(PrimaryBuildingCategory category) =>
            _explicitPrimaryCategories.Add(category);

        public bool IsExplicitPrimary(PrimaryBuildingCategory category) =>
            _explicitPrimaryCategories.Contains(category);

        public void RecalculatePower(IReadOnlyList<SimEntity> entities)
        {
            int prod = 0;
            int cons = 0;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive || e.OwnerSeatId != SeatId) continue;
                if (e.Spec.PowerDelta > 0)
                {
                    prod += e.Spec.PowerDelta;
                }
                else if (e.Spec.PowerDelta < 0 && !e.IsPowerDisabled)
                {
                    cons += -e.Spec.PowerDelta;
                }
            }
            PowerProduced = prod;
            PowerConsumed = cons;
        }

        public SeatEconomyState BuildEconomyState(IReadOnlyList<SimEntity> entities)
        {
            var idleFactories = new List<string>();
            int harvesters = 0;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive || e.OwnerSeatId != SeatId) continue;
                if (e.IsStructure && !e.IsPowerDisabled)
                {
                    var cat = SimulationWorld.ResolvePrimaryCategory(e.Spec);
                    bool isUnitFactory = cat == PrimaryBuildingCategory.InfantryFactory ||
                                         cat == PrimaryBuildingCategory.VehicleFactory ||
                                         cat == PrimaryBuildingCategory.AircraftFactory ||
                                         cat == PrimaryBuildingCategory.NavalFactory;
                    if (isUnitFactory && e.ProductionQueue.Count == 0)
                    {
                        idleFactories.Add(e.Spec.Id);
                    }
                    else if (SimulationWorld.IsConstructionYard(e.Spec) && _buildingSlot == null)
                    {
                        idleFactories.Add(e.Spec.Id);
                    }
                }
                if (e.Spec.Harvester != null || (e.Spec.Tags != null && e.Spec.Tags.Contains("Harvester")))
                {
                    harvesters++;
                }
            }

            return new SeatEconomyState
            {
                Funds = Funds,
                PowerProduced = PowerProduced,
                PowerConsumed = PowerConsumed,
                HarvesterCount = harvesters,
                IdleFactories = idleFactories
            };
        }

        public SeatObservationSnapshot CaptureObservation() => _world.CaptureObservationForSeat(this);
        public CommandAck ValidateCommand(SeatCommand command) => _world.ValidateCommandForSeat(this, command);
        public CommandAck SubmitCommand(SeatCommand command) => _world.ExecuteCommandForSeat(this, command);
    }
}
