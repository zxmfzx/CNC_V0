using System;
using System.Collections.Generic;
using Cnc.MapData;
using Cnc.Simulation;

namespace Cnc.AgentBridge
{
    /// <summary>
    /// Connects a symmetric IPlayerSeat to any pluggable ITacticalStreamChannel
    /// (Loopback, direct DeepSeek/Gemini LLM, or external TCP JSONL Python agent).
    /// Runs strictly on the main thread at frame start / sim tick boundaries.
    /// </summary>
    public sealed class AgentCommanderSession : IDisposable
    {
        private readonly SimulationWorld _world;
        private readonly IPlayerSeat _seat;
        private readonly ITacticalStreamChannel _channel;
        private readonly MatchBlackboxRecorder _blackbox;
        private readonly float _heartbeatIntervalSec;

        private long _seq;
        private float _lastHeartbeatSec = -999f;
        private readonly List<string> _recentThoughts = new List<string>(32);

        public int SeatId => _seat.SeatId;
        public string ChannelName => _channel.ChannelName;
        public IReadOnlyList<string> RecentThoughts => _recentThoughts;
        public int CommandsDispatched { get; private set; }
        public int HeartbeatsSent { get; private set; }
        public int UrgentEventsSent { get; private set; }
        public int LensResponsesSent { get; private set; }

        public AgentCommanderSession(
            SimulationWorld world,
            IPlayerSeat seat,
            ITacticalStreamChannel channel,
            MatchBlackboxRecorder blackbox = null,
            float heartbeatIntervalSec = 4.0f)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _seat = seat ?? throw new ArgumentNullException(nameof(seat));
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
            _blackbox = blackbox;
            _heartbeatIntervalSec = Math.Max(0.5f, heartbeatIntervalSec);
        }

        public void SendMatchInit(string matchId)
        {
            var payload = MatchInitPayload.BuildFromContent(
                matchId, _seat.SeatId, _seat.FactionId, _world.Map.Spec, _world.Database);
            SendOutbound(TacticalPacketType.MATCH_INIT, payload);
        }

        public void StepAfterSimTick()
        {
            // 1. Drain any incoming LLM / external intents or LENS_REQUEST queries queued from background threads.
            while (_channel.TryDequeueIntent(out var intentEnv))
            {
                _blackbox?.Record(intentEnv);
                if (intentEnv.Type == TacticalPacketType.LENS_REQUEST)
                {
                    HandleLensRequest(intentEnv.ReadPayload<LensRequestPayload>());
                    continue;
                }

                if (intentEnv.Type != TacticalPacketType.TACTICAL_INTENT) continue;

                var intent = intentEnv.ReadPayload<TacticalIntentPayload>();
                if (intent == null) continue;

                if (!string.IsNullOrWhiteSpace(intent.ThoughtSummary))
                {
                    _recentThoughts.Add($"[T={_world.MatchTimeSec:F1}s] {intent.ThoughtSummary}");
                    if (_recentThoughts.Count > 40) _recentThoughts.RemoveAt(0);
                }

                if (intent.Commands != null)
                {
                    for (int i = 0; i < intent.Commands.Count; i++)
                    {
                        var ack = _seat.SubmitCommand(intent.Commands[i]);
                        CommandsDispatched++;
                        SendOutbound(TacticalPacketType.COMMAND_ACK, ack);
                    }
                }
            }

            // 2. Push zero-latency URGENT_EVENT pulses for crises affecting this seat.
            var events = _world.LastTickEvents;
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev.Kind == SimEventKind.UrgentAlert && ev.SeatId == _seat.SeatId)
                {
                    string sector = _world.Map.Topology.GetSectorCode(ev.Position.X, ev.Position.Z);
                    var nearestZone = _world.Map.Topology.FindNearestZone(ev.Position.X, ev.Position.Z, out _);
                    SendOutbound(TacticalPacketType.URGENT_EVENT, new UrgentEventPayload
                    {
                        EventKind = ev.TagOrAssetId,
                        Sector = sector,
                        ZoneId = nearestZone?.Id,
                        Summary = $"{ev.TagOrAssetId} at sector {sector}"
                    });
                    UrgentEventsSent++;
                }
            }

            // 3. Emit low-frequency Fog-of-War filtered HEARTBEAT_DIGEST (~600 tokens).
            if (_world.MatchTimeSec - _lastHeartbeatSec >= _heartbeatIntervalSec)
            {
                _lastHeartbeatSec = _world.MatchTimeSec;
                SendHeartbeatDigest();
            }
        }

        public void SendHeartbeatDigest()
        {
            var obs = _seat.CaptureObservation();
            var sectorCounts = new Dictionary<string, (int Own, int EnemyVis, int EnemyStale)>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < obs.VisibleEntities.Count; i++)
            {
                var e = obs.VisibleEntities[i];
                string sec = _world.Map.Topology.GetSectorCode(e.Position.X, e.Position.Z);
                sectorCounts.TryGetValue(sec, out var cur);
                if (e.OwnerSeatId == _seat.SeatId) cur.Own++;
                else if (e.IsStaleGhost) cur.EnemyStale++;
                else cur.EnemyVis++;
                sectorCounts[sec] = cur;
            }

            var sectors = new List<SectorForceSummary>(sectorCounts.Count);
            foreach (var kvp in sectorCounts)
            {
                sectors.Add(new SectorForceSummary
                {
                    Sector = kvp.Key,
                    OwnCount = kvp.Value.Own,
                    EnemyVisibleCount = kvp.Value.EnemyVis,
                    EnemyStaleStructures = kvp.Value.EnemyStale
                });
            }

            SendOutbound(TacticalPacketType.HEARTBEAT_DIGEST, new HeartbeatDigestPayload
            {
                Economy = obs.Economy,
                Sectors = sectors,
                ObservedEntities = obs.VisibleEntities
            });
            HeartbeatsSent++;
        }

        private void HandleLensRequest(LensRequestPayload req)
        {
            if (req == null) return;
            float cx = 0f, cz = 0f;
            string resolvedZoneId = req.ZoneId ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(req.ZoneId))
            {
                var z = _world.Map.Topology.FindZoneById(req.ZoneId);
                if (z?.CenterXZ != null && z.CenterXZ.Length >= 2)
                {
                    cx = z.CenterXZ[0];
                    cz = z.CenterXZ[1];
                }
            }
            else if (!string.IsNullOrWhiteSpace(req.Sector))
            {
                _world.Map.Topology.TryGetSectorCenterWorld(req.Sector, out cx, out cz);
            }

            float radius = Math.Max(10f, req.RadiusMeters);
            float r2 = radius * radius;
            var obs = _seat.CaptureObservation(); // Strictly Fog-filtered!
            var inLens = new List<ObservedEntity>();

            for (int i = 0; i < obs.VisibleEntities.Count; i++)
            {
                var e = obs.VisibleEntities[i];
                if (!string.IsNullOrWhiteSpace(req.Sector) && string.IsNullOrWhiteSpace(req.ZoneId))
                {
                    string entSec = _world.Map.Topology.GetSectorCode(e.Position.X, e.Position.Z);
                    if (string.Equals(entSec, req.Sector, StringComparison.OrdinalIgnoreCase))
                    {
                        inLens.Add(e);
                    }
                    continue;
                }

                float dx = e.Position.X - cx;
                float dz = e.Position.Z - cz;
                if (dx * dx + dz * dz <= r2)
                {
                    inLens.Add(e);
                }
            }

            string sector = !string.IsNullOrWhiteSpace(req.Sector)
                ? req.Sector
                : _world.Map.Topology.GetSectorCode(cx, cz);

            SendOutbound(TacticalPacketType.LENS_RESPONSE, new LensResponsePayload
            {
                Sector = sector,
                ZoneId = resolvedZoneId,
                CenterXZ = new[] { cx, cz },
                CenterElevationMeters = _world.Map.Terrain.SampleHeight(cx, cz),
                WaterZone = _world.Map.Terrain.ClassifyWaterZone(cx, cz).ToString(),
                EntitiesInLens = inLens
            });
            LensResponsesSent++;
        }

        private void SendOutbound<TPayload>(TacticalPacketType type, TPayload payload)
        {
            var env = TacticalStreamEnvelope.Create(++_seq, type, _seat.SeatId, _world.WorldTick, _world.MatchTimeSec, payload);
            _blackbox?.Record(env);
            _channel.SendPerception(env);
        }

        public void Dispose()
        {
            _channel?.Dispose();
        }
    }
}
