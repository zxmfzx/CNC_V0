using System.Collections.Generic;
using Cnc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Cnc.Simulation
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum CommandResultCode
    {
        Ok = 0,
        InsufficientFunds = 1,
        InsufficientPower = 2,
        TechLocked = 3,
        OutOfBuildRadius = 4,
        BlockedFootprint = 5,
        InvalidTarget = 6,
        InvalidUnit = 7,
        CooldownActive = 8,
        UnauthorizedSeat = 9
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum SeatCommandKind
    {
        Move = 0,
        AttackMove = 1,
        AttackTarget = 2,
        Stop = 3,
        ProduceEntity = 4,
        PlaceStructure = 5,
        UseAbility = 6,
        SetReflexStance = 7,
        Deploy = 8,
        ForceAttack = 9,
        CancelProduction = 10,
        SetPrimaryBuilding = 11,
        SellStructure = 12,
        ToggleStructurePower = 13,
        ToggleStructureRepair = 14,
        RepairBridge = 15
    }

    public sealed class SeatCommand
    {
        [JsonProperty("commandId")] public string CommandId { get; init; } = string.Empty;
        [JsonProperty("seatId")] public int SeatId { get; init; }
        [JsonProperty("kind")] public SeatCommandKind Kind { get; init; }
        [JsonProperty("entityIds")] public List<int> EntityIds { get; init; } = new List<int>();
        [JsonProperty("defId")] public string DefId { get; init; }
        [JsonProperty("targetEntityId")] public int TargetEntityId { get; init; } = -1;
        [JsonProperty("targetPosition")] public Float3 TargetPosition { get; init; }
        [JsonProperty("hasTargetPosition")] public bool HasTargetPosition { get; init; }
        [JsonProperty("placementYawDeg")] public float PlacementYawDeg { get; init; }
        [JsonProperty("semanticZoneId")] public string SemanticZoneId { get; init; }
        [JsonProperty("stanceTag")] public string StanceTag { get; init; }
    }

    public sealed class CommandAck
    {
        [JsonProperty("commandId")] public string CommandId { get; init; } = string.Empty;
        [JsonProperty("seatId")] public int SeatId { get; init; }
        [JsonProperty("code")] public CommandResultCode Code { get; init; }
        [JsonProperty("message")] public string Message { get; init; } = string.Empty;
        [JsonProperty("worldTick")] public long WorldTick { get; init; }
    }

    public sealed class SeatEconomyState
    {
        [JsonProperty("funds")] public int Funds { get; init; }
        [JsonProperty("powerProduced")] public int PowerProduced { get; init; }
        [JsonProperty("powerConsumed")] public int PowerConsumed { get; init; }
        [JsonProperty("harvesterCount")] public int HarvesterCount { get; init; }
        [JsonProperty("idleFactories")] public List<string> IdleFactories { get; init; } = new List<string>();
        public bool IsLowPower => PowerConsumed > PowerProduced;
    }

    public sealed class SeatObservationSnapshot
    {
        [JsonProperty("seatId")] public int SeatId { get; init; }
        [JsonProperty("worldTick")] public long WorldTick { get; init; }
        [JsonProperty("matchTimeSec")] public float MatchTimeSec { get; init; }
        [JsonProperty("economy")] public SeatEconomyState Economy { get; init; } = new SeatEconomyState();
        [JsonProperty("visibleEntities")] public List<ObservedEntity> VisibleEntities { get; init; } = new List<ObservedEntity>();
    }

    public interface IPlayerSeat
    {
        int SeatId { get; }
        string FactionId { get; }
        int HouseColorSlot { get; }
        bool IsHuman { get; }
        SeatFogOfWar FogState { get; }

        SeatObservationSnapshot CaptureObservation();
        CommandAck ValidateCommand(SeatCommand command);
        CommandAck SubmitCommand(SeatCommand command);
    }
}
