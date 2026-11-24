using System.Collections.Generic;
using Cnc.Core;
using Newtonsoft.Json;

namespace Cnc.MapData
{
    public sealed class MapBoundsSpec
    {
        [JsonProperty("widthMeters")] public float WidthMeters { get; init; } = 580f;
        [JsonProperty("heightMeters")] public float HeightMeters { get; init; } = 580f;
        [JsonProperty("borderMarginMeters")] public float BorderMarginMeters { get; init; } = 20f;
        [JsonProperty("cellSizeMeters")] public float CellSizeMeters { get; init; } = 1f;
        [JsonProperty("minElevationMeters")] public float MinElevationMeters { get; init; } = 0f;
        [JsonProperty("maxElevationMeters")] public float MaxElevationMeters { get; init; } = 48f;
        [JsonProperty("waterLevelMeters")] public float WaterLevelMeters { get; init; } = 12f;
        [JsonProperty("hasWater")] public bool HasWater { get; init; } = true;
        [JsonProperty("fordMaxDepthMeters")] public float FordMaxDepthMeters { get; init; } = 0.6f;
        [JsonProperty("minNavalDraftMeters")] public float MinNavalDraftMeters { get; init; } = 2.0f;
        [JsonProperty("chunkSizeMeters")] public float ChunkSizeMeters { get; init; } = 64f;

        public RectF ComputePlayableRect()
        {
            float halfW = WidthMeters * 0.5f;
            float halfH = HeightMeters * 0.5f;
            float margin = BorderMarginMeters;
            return new RectF(-halfW + margin, -halfH + margin, halfW - margin, halfH - margin);
        }
    }

    public sealed class MapWaterBodySpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("kind")] public string Kind { get; init; } = "Lake";
        [JsonProperty("bounds")] public RectF Bounds { get; init; }
        [JsonProperty("waterLevelMeters")] public float WaterLevelMeters { get; init; } = 12f;
        [JsonProperty("flowDirectionXZ")] public float[] FlowDirectionXZ { get; init; } = new[] { 0f, 0f };
    }

    public sealed class MapDataFilesSpec
    {
        [JsonProperty("heightmap")] public string Heightmap { get; init; } = "heightmap.bytes";
        [JsonProperty("splatMask")] public string SplatMask { get; init; } = "splat_biomes.png";
        [JsonProperty("cliffWaterMask")] public string CliffWaterMask { get; init; } = "mask_cliff_water.png";
        [JsonProperty("navGrid")] public string NavGrid { get; init; } = "nav_static.bytes";
    }

    public sealed class MapRoadSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("fxId")] public string FxId { get; init; } = string.Empty;
        [JsonProperty("widthMeters")] public float WidthMeters { get; init; } = 8f;
        [JsonProperty("pointsXZ")] public List<float[]> PointsXZ { get; init; } = new List<float[]>();
    }

    public sealed class MapPlacedPropSpec
    {
        [JsonProperty("modelId")] public string ModelId { get; init; } = string.Empty;
        [JsonProperty("position")] public float[] Position { get; init; } = new[] { 0f, 0f, 0f };
        [JsonProperty("yawDeg")] public float YawDeg { get; init; } = 0f;
        [JsonProperty("scale")] public float Scale { get; init; } = 1f;
        [JsonProperty("destructible")] public bool Destructible { get; init; } = false;
    }

    public sealed class MapAnchorSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("entityId")] public string EntityId { get; init; } = string.Empty;
        [JsonProperty("positionXZ")] public float[] PositionXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("yawDeg")] public float YawDeg { get; init; } = 0f;
        [JsonProperty("domain")] public string Domain { get; init; } = "Land";
        [JsonProperty("seatIndex")] public int SeatIndex { get; init; } = -1;
    }

    public sealed class MapGameplayAnchorsSpec
    {
        [JsonProperty("spawnPoints")] public List<MapAnchorSpec> SpawnPoints { get; init; } = new List<MapAnchorSpec>();
        [JsonProperty("resourceNodes")] public List<MapAnchorSpec> ResourceNodes { get; init; } = new List<MapAnchorSpec>();
        [JsonProperty("techStructures")] public List<MapAnchorSpec> TechStructures { get; init; } = new List<MapAnchorSpec>();
    }

    public sealed class TacticalZoneSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("label")] public string Label { get; init; } = string.Empty;
        [JsonProperty("centerXZ")] public float[] CenterXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("radius")] public float Radius { get; init; } = 30f;
        [JsonProperty("elevationTag")] public string ElevationTag { get; init; } = "MidGround";
    }

    public sealed class TacticalLaneSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("nodes")] public List<string> Nodes { get; init; } = new List<string>();
        [JsonProperty("domain")] public string Domain { get; init; } = "Land";
    }

    public sealed class TacticalTopologySpec
    {
        [JsonProperty("sectorGrid")] public string SectorGrid { get; init; } = "8x8";
        [JsonProperty("namedZones")] public List<TacticalZoneSpec> NamedZones { get; init; } = new List<TacticalZoneSpec>();
        [JsonProperty("lanes")] public List<TacticalLaneSpec> Lanes { get; init; } = new List<TacticalLaneSpec>();
    }

    public sealed class MapSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("biomeId")] public string BiomeId { get; init; } = string.Empty;
        [JsonProperty("styleOverrideId")] public string StyleOverrideId { get; init; }
        [JsonProperty("bounds")] public MapBoundsSpec Bounds { get; init; } = new MapBoundsSpec();
        [JsonProperty("waterBodies")] public List<MapWaterBodySpec> WaterBodies { get; init; } = new List<MapWaterBodySpec>();
        [JsonProperty("dataFiles")] public MapDataFilesSpec DataFiles { get; init; } = new MapDataFilesSpec();
        [JsonProperty("roads")] public List<MapRoadSpec> Roads { get; init; } = new List<MapRoadSpec>();
        [JsonProperty("placedProps")] public List<MapPlacedPropSpec> PlacedProps { get; init; } = new List<MapPlacedPropSpec>();
        [JsonProperty("gameplayAnchors")] public MapGameplayAnchorsSpec GameplayAnchors { get; init; } = new MapGameplayAnchorsSpec();
        [JsonProperty("tacticalTopology")] public TacticalTopologySpec TacticalTopology { get; init; } = new TacticalTopologySpec();
    }
}
