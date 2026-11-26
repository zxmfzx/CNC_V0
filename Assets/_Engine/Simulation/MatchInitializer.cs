using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;

namespace Cnc.Simulation
{
    /// <summary>
    /// Authoritative match initializer in Cnc.Simulation (eliminates gameplay rules leaking into Cnc.Rendering).
    /// </summary>
    public static class MatchInitializer
    {
        public sealed class MatchSeatConfig
        {
            public int SeatId { get; init; }
            public string FactionId { get; init; }
            public int HouseColorSlot { get; init; }
            public bool IsHuman { get; init; }
            public int? StartingFundsOverride { get; init; }
            public string OverrideStartingEntityId { get; init; }
        }

        public static List<IPlayerSeat> InitializeSkirmish(
            SimulationWorld world,
            IReadOnlyList<MatchSeatConfig> seatConfigs)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            var db = world.Database;
            var map = world.Map;
            var rules = db.GlobalRules;
            int defaultFunds = rules != null && rules.StartingFunds > 0 ? rules.StartingFunds : 5000;

            var registeredSeats = new List<IPlayerSeat>();
            var spawns = map.Spec.GameplayAnchors?.SpawnPoints;

            for (int i = 0; i < seatConfigs.Count; i++)
            {
                var cfg = seatConfigs[i];
                int funds = cfg.StartingFundsOverride ?? defaultFunds;
                var seat = world.RegisterSeat(cfg.SeatId, cfg.FactionId, cfg.HouseColorSlot, cfg.IsHuman, funds);
                registeredSeats.Add(seat);

                // Resolve spawn coordinate from map anchors
                Float3 spawnPos = new Float3(cfg.SeatId == 1 ? -64f : 64f, 0f, cfg.SeatId == 1 ? -64f : 64f);
                float spawnYaw = cfg.SeatId == 1 ? 45f : 225f;
                string anchorEntityId = null;

                if (spawns != null)
                {
                    for (int s = 0; s < spawns.Count; s++)
                    {
                        var sp = spawns[s];
                        if (sp.SeatIndex == cfg.SeatId && sp.PositionXZ != null && sp.PositionXZ.Length >= 2)
                        {
                            spawnPos = new Float3(sp.PositionXZ[0], 0f, sp.PositionXZ[1]);
                            spawnYaw = sp.YawDeg;
                            anchorEntityId = sp.EntityId;
                            break;
                        }
                    }
                }

                string startDefId = ResolveStartingEntityId(db, cfg, anchorEntityId);
                if (!string.IsNullOrEmpty(startDefId))
                {
                    world.SpawnEntity(startDefId, cfg.SeatId, spawnPos, spawnYaw);
                }
            }

            return registeredSeats;
        }

        private static string ResolveStartingEntityId(ContentDatabase db, MatchSeatConfig cfg, string anchorEntityId)
        {
            if (!string.IsNullOrEmpty(cfg.OverrideStartingEntityId) && db.Entities.ContainsId(cfg.OverrideStartingEntityId))
            {
                return cfg.OverrideStartingEntityId;
            }

            // Prefer faction's deployable MCV so every seat begins with a genuine MCV -> ConYard loop.
            for (int i = 0; i < db.Entities.Count; i++)
            {
                var ent = db.Entities[i];
                if (string.Equals(ent.FactionId, cfg.FactionId, StringComparison.OrdinalIgnoreCase) &&
                    SimulationWorld.IsMcv(ent))
                {
                    return ent.Id;
                }
            }

            if (db.Factions.TryGetById(cfg.FactionId, out var fac) &&
                !string.IsNullOrEmpty(fac.StartingEntityId) &&
                db.Entities.ContainsId(fac.StartingEntityId))
            {
                return fac.StartingEntityId;
            }

            if (!string.IsNullOrEmpty(anchorEntityId) && db.Entities.ContainsId(anchorEntityId))
            {
                return anchorEntityId;
            }

            return null;
        }
    }
}
