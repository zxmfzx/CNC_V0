using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Simulation;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace Cnc.AgentBridge
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum TacticalPacketType
    {
        MATCH_INIT = 0,
        HEARTBEAT_DIGEST = 1,
        URGENT_EVENT = 2,
        LENS_REQUEST = 3,
        LENS_RESPONSE = 4,
        TACTICAL_INTENT = 5,
        COMMAND_ACK = 6
    }

    public sealed class MatchInitEntityCard
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("factionId")] public string FactionId { get; init; } = string.Empty;
        [JsonProperty("category")] public string Category { get; init; } = string.Empty;
        [JsonProperty("cost")] public int Cost { get; init; }
        [JsonProperty("powerDelta")] public int PowerDelta { get; init; }
        [JsonProperty("prerequisites")] public List<string> Prerequisites { get; init; } = new List<string>();
        [JsonProperty("aiCard")] public EntityAiCardSpec AiCard { get; init; } = new EntityAiCardSpec();
    }

    public sealed class MatchInitPayload
    {
        [JsonProperty("matchId")] public string MatchId { get; init; } = string.Empty;
        [JsonProperty("seatId")] public int SeatId { get; init; }
        [JsonProperty("factionId")] public string FactionId { get; init; } = string.Empty;
        [JsonProperty("mapId")] public string MapId { get; init; } = string.Empty;
        [JsonProperty("topology")] public TacticalTopologySpec Topology { get; init; } = new TacticalTopologySpec();
        [JsonProperty("entityCards")] public List<MatchInitEntityCard> EntityCards { get; init; } = new List<MatchInitEntityCard>();

        public static MatchInitPayload BuildFromContent(
            string matchId,
            int seatId,
            string factionId,
            MapSpec map,
            ContentDatabase db)
        {
            var cards = new List<MatchInitEntityCard>();
            if (db != null)
            {
                for (int i = 0; i < db.Entities.Count; i++)
                {
                    var e = db.Entities[i];
                    cards.Add(new MatchInitEntityCard
                    {
                        Id = e.Id,
                        DisplayName = e.DisplayName,
                        FactionId = e.FactionId,
                        Category = e.Category,
                        Cost = e.Cost,
                        PowerDelta = e.PowerDelta,
                        Prerequisites = e.Prerequisites ?? new List<string>(),
                        AiCard = e.AiCard ?? new EntityAiCardSpec()
                    });
                }
            }

            return new MatchInitPayload
            {
                MatchId = matchId,
                SeatId = seatId,
                FactionId = factionId,
                MapId = map?.Id ?? string.Empty,
                Topology = map?.TacticalTopology ?? new TacticalTopologySpec(),
                EntityCards = cards
            };
        }
    }

    public sealed class SectorForceSummary
    {
        [JsonProperty("sector")] public string Sector { get; init; } = string.Empty;
        [JsonProperty("ownCount")] public int OwnCount { get; init; }
        [JsonProperty("enemyVisibleCount")] public int EnemyVisibleCount { get; init; }
        [JsonProperty("enemyStaleStructures")] public int EnemyStaleStructures { get; init; }
    }

    public sealed class HeartbeatDigestPayload
    {
        [JsonProperty("economy")] public SeatEconomyState Economy { get; init; } = new SeatEconomyState();
        [JsonProperty("sectors")] public List<SectorForceSummary> Sectors { get; init; } = new List<SectorForceSummary>();
        [JsonProperty("observedEntities")] public List<ObservedEntity> ObservedEntities { get; init; } = new List<ObservedEntity>();
    }

    public sealed class UrgentEventPayload
    {
        [JsonProperty("eventKind")] public string EventKind { get; init; } = string.Empty;
        [JsonProperty("sector")] public string Sector { get; init; } = string.Empty;
        [JsonProperty("zoneId")] public string ZoneId { get; init; }
        [JsonProperty("summary")] public string Summary { get; init; } = string.Empty;
    }

    public sealed class LensRequestPayload
    {
        [JsonProperty("sector")] public string Sector { get; init; }
        [JsonProperty("zoneId")] public string ZoneId { get; init; }
        [JsonProperty("radiusMeters")] public float RadiusMeters { get; init; } = 45f;
    }

    public sealed class LensResponsePayload
    {
        [JsonProperty("sector")] public string Sector { get; init; } = string.Empty;
        [JsonProperty("zoneId")] public string ZoneId { get; init; } = string.Empty;
        [JsonProperty("centerXZ")] public float[] CenterXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("centerElevationMeters")] public float CenterElevationMeters { get; init; }
        [JsonProperty("waterZone")] public string WaterZone { get; init; } = "DryLand";
        [JsonProperty("entitiesInLens")] public List<ObservedEntity> EntitiesInLens { get; init; } = new List<ObservedEntity>();
    }

    public sealed class TacticalIntentPayload
    {
        [JsonProperty("thoughtSummary")] public string ThoughtSummary { get; init; } = string.Empty;
        [JsonProperty("commands")] public List<SeatCommand> Commands { get; init; } = new List<SeatCommand>();
    }

    public sealed class TacticalStreamEnvelope
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("seq")] public long Seq { get; init; }
        [JsonProperty("type")] public TacticalPacketType Type { get; init; }
        [JsonProperty("seatId")] public int SeatId { get; init; }
        [JsonProperty("worldTick")] public long WorldTick { get; init; }
        [JsonProperty("matchTimeSec")] public float MatchTimeSec { get; init; }
        [JsonProperty("payload")] public JObject Payload { get; init; } = new JObject();

        public static TacticalStreamEnvelope Create<TPayload>(
            long seq,
            TacticalPacketType type,
            int seatId,
            long worldTick,
            float matchTimeSec,
            TPayload payload)
        {
            return new TacticalStreamEnvelope
            {
                SchemaVersion = 1,
                Seq = seq,
                Type = type,
                SeatId = seatId,
                WorldTick = worldTick,
                MatchTimeSec = matchTimeSec,
                Payload = payload != null ? JObject.FromObject(payload) : new JObject()
            };
        }

        public TPayload ReadPayload<TPayload>() => Payload != null ? Payload.ToObject<TPayload>() : default;
    }

    public static class TacticalJsonlCodec
    {
        private static readonly JsonSerializerSettings WireSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.None,
            NullValueHandling = NullValueHandling.Ignore
        };

        public static string SerializeLine(TacticalStreamEnvelope envelope)
        {
            if (envelope == null) throw new ArgumentNullException(nameof(envelope));
            return JsonConvert.SerializeObject(envelope, WireSettings);
        }

        public static TacticalStreamEnvelope DeserializeLine(string jsonLine)
        {
            if (string.IsNullOrWhiteSpace(jsonLine)) return null;
            return JsonConvert.DeserializeObject<TacticalStreamEnvelope>(jsonLine, WireSettings);
        }
    }
}
