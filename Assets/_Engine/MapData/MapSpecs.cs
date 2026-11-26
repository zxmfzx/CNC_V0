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
    }

    public sealed class MapDataFilesSpec
    {
        [JsonProperty("heightmap")] public string Heightmap { get; init; } = "heightmap.bytes";
        [JsonProperty("splatMask")] public string SplatMask { get; init; } = "splat_biomes.png";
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
    }

    public sealed class MapAnchorSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("entityId")] public string EntityId { get; init; } = string.Empty;
        [JsonProperty("positionXZ")] public float[] PositionXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("yawDeg")] public float YawDeg { get; init; } = 0f;
        [JsonProperty("seatIndex")] public int SeatIndex { get; init; } = -1;
        [JsonProperty("oreKind")] public string OreKind { get; init; }
        [JsonProperty("valueMultiplier")] public float ValueMultiplier { get; init; } = 1.0f;
    }

    public sealed class MapGameplayAnchorsSpec
    {
        [JsonProperty("spawnPoints")] public List<MapAnchorSpec> SpawnPoints { get; init; } = new List<MapAnchorSpec>();
        [JsonProperty("resourceNodes")] public List<MapAnchorSpec> ResourceNodes { get; init; } = new List<MapAnchorSpec>();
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

    #region Parametric Map Generator Specs

    public sealed class MapGeneratorCoastSpec
    {
        [JsonProperty("enabled")] public bool Enabled { get; init; } = false;
        [JsonProperty("seaFloorMeters")] public float SeaFloorMeters { get; init; } = 0.8f;
        [JsonProperty("beachElevationDelta")] public float BeachElevationDelta { get; init; } = 4.8f;
        [JsonProperty("inlandBluffDelta")] public float InlandBluffDelta { get; init; } = 4.6f;
        [JsonProperty("coastlineOffsetMeters")] public float CoastlineOffsetMeters { get; init; } = -115f;
        [JsonProperty("coastWarpMeters")] public float CoastWarpMeters { get; init; } = 40f;
    }

    public sealed class MapGeneratorRiverSpec
    {
        [JsonProperty("enabled")] public bool Enabled { get; init; } = false;
        [JsonProperty("centerOffsetX")] public float CenterOffsetX { get; init; } = -16f;
        [JsonProperty("slopeXPerZ")] public float SlopeXPerZ { get; init; } = 0.46f;
        [JsonProperty("meanderAmpMeters")] public float MeanderAmpMeters { get; init; } = 26f;
        [JsonProperty("meanderFreq")] public float MeanderFreq { get; init; } = 0.019f;
        [JsonProperty("bankInnerMeters")] public float BankInnerMeters { get; init; } = 10f;
        [JsonProperty("bankOuterMeters")] public float BankOuterMeters { get; init; } = 30f;
        [JsonProperty("riverBedMeters")] public float RiverBedMeters { get; init; } = 1.6f;
        [JsonProperty("causewayStartXZ")] public float[] CausewayStartXZ { get; init; }
        [JsonProperty("causewayEndXZ")] public float[] CausewayEndXZ { get; init; }
        [JsonProperty("causewayWidthMeters")] public float CausewayWidthMeters { get; init; } = 9.0f;
        [JsonProperty("causewayHeightMeters")] public float CausewayHeightMeters { get; init; } = 8.9f;
        [JsonProperty("fordCenterXZ")] public float[] FordCenterXZ { get; init; }
        [JsonProperty("fordRadiusMeters")] public float FordRadiusMeters { get; init; } = 22f;
        [JsonProperty("fordBedMeters")] public float FordBedMeters { get; init; } = 4.22f;
    }

    public sealed class MapGeneratorPlateauSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("centerXZ")] public float[] CenterXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("radiusMeters")] public float RadiusMeters { get; init; } = 34f;
        [JsonProperty("falloffMeters")] public float FalloffMeters { get; init; } = 24f;
        [JsonProperty("heightMeters")] public float HeightMeters { get; init; } = 13.0f;
        [JsonProperty("blendWeight")] public float BlendWeight { get; init; } = 1.0f;
        [JsonProperty("warpMeters")] public float WarpMeters { get; init; } = 24f;
        [JsonProperty("scaleX")] public float ScaleX { get; init; } = 1.0f;
        [JsonProperty("scaleZ")] public float ScaleZ { get; init; } = 1.0f;
    }

    public sealed class MapGeneratorGroveSpec
    {
        [JsonProperty("centerXZ")] public float[] CenterXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("radiusMeters")] public float RadiusMeters { get; init; } = 28f;
        [JsonProperty("density")] public float Density { get; init; } = 1.0f;
    }

    public sealed class MapGeneratorIslandSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("centerXZ")] public float[] CenterXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("halfSizeXZ")] public float[] HalfSizeXZ { get; init; } = new[] { 35f, 35f };
        [JsonProperty("rotationDeg")] public float RotationDeg { get; init; } = 45f;
        [JsonProperty("cornerRadiusMeters")] public float CornerRadiusMeters { get; init; } = 5.5f;
        [JsonProperty("falloffMeters")] public float FalloffMeters { get; init; } = 9.5f;
        [JsonProperty("heightMeters")] public float HeightMeters { get; init; } = 7.6f;
        [JsonProperty("innerGrassRatio")] public float InnerGrassRatio { get; init; } = 0.62f;
    }

    public sealed class MapGeneratorCausewaySpec
    {
        [JsonProperty("startXZ")] public float[] StartXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("endXZ")] public float[] EndXZ { get; init; } = new[] { 0f, 0f };
        [JsonProperty("widthMeters")] public float WidthMeters { get; init; } = 12.0f;
        [JsonProperty("heightMeters")] public float HeightMeters { get; init; } = 6.8f;
    }

    public sealed class MapGeneratorSpec
    {
        [JsonProperty("enabled")] public bool Enabled { get; init; } = true;
        // "CoastalRiverMountain" | "ArchipelagoCauseways" | "SymmetricValley" | "AridBasin" | "FrozenFront"
        [JsonProperty("archetype")] public string Archetype { get; init; } = "CoastalRiverMountain";
        [JsonProperty("seed")] public int Seed { get; init; } = 20261126;
        [JsonProperty("heightmapResolution")] public int HeightmapResolution { get; init; } = 257;
        [JsonProperty("splatResolution")] public int SplatResolution { get; init; } = 512;
        [JsonProperty("baseElevationMeters")] public float BaseElevationMeters { get; init; } = 9.5f;
        [JsonProperty("macroNoiseAmpMeters")] public float MacroNoiseAmpMeters { get; init; } = 2.6f;
        [JsonProperty("mountainStartInlandMeters")] public float MountainStartInlandMeters { get; init; } = 68f;
        [JsonProperty("mountainPeakBoostMeters")] public float MountainPeakBoostMeters { get; init; } = 22.0f;
        [JsonProperty("coast")] public MapGeneratorCoastSpec Coast { get; init; } = new MapGeneratorCoastSpec();
        [JsonProperty("river")] public MapGeneratorRiverSpec River { get; init; } = new MapGeneratorRiverSpec();
        [JsonProperty("plateaus")] public List<MapGeneratorPlateauSpec> Plateaus { get; init; } = new List<MapGeneratorPlateauSpec>();
        [JsonProperty("islands")] public List<MapGeneratorIslandSpec> Islands { get; init; } = new List<MapGeneratorIslandSpec>();
        [JsonProperty("causeways")] public List<MapGeneratorCausewaySpec> Causeways { get; init; } = new List<MapGeneratorCausewaySpec>();
        [JsonProperty("forestGroves")] public List<MapGeneratorGroveSpec> ForestGroves { get; init; } = new List<MapGeneratorGroveSpec>();
        [JsonProperty("convoyRoadSplines")] public List<List<float[]>> ConvoyRoadSplines { get; init; } = new List<List<float[]>>();
        [JsonProperty("clearSiteRadiusMeters")] public float ClearSiteRadiusMeters { get; init; } = 30f;
    }

    #endregion

    public sealed class MapSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("biomeId")] public string BiomeId { get; init; } = string.Empty;
        [JsonProperty("styleOverrideId")] public string StyleOverrideId { get; init; }
        [JsonProperty("bounds")] public MapBoundsSpec Bounds { get; init; } = new MapBoundsSpec();
        [JsonProperty("generator")] public MapGeneratorSpec Generator { get; init; }
        [JsonProperty("waterBodies")] public List<MapWaterBodySpec> WaterBodies { get; init; } = new List<MapWaterBodySpec>();
        [JsonProperty("dataFiles")] public MapDataFilesSpec DataFiles { get; init; } = new MapDataFilesSpec();
        [JsonProperty("roads")] public List<MapRoadSpec> Roads { get; init; } = new List<MapRoadSpec>();
        [JsonProperty("placedProps")] public List<MapPlacedPropSpec> PlacedProps { get; init; } = new List<MapPlacedPropSpec>();
        [JsonProperty("gameplayAnchors")] public MapGameplayAnchorsSpec GameplayAnchors { get; init; } = new MapGameplayAnchorsSpec();
        [JsonProperty("tacticalTopology")] public TacticalTopologySpec TacticalTopology { get; init; } = new TacticalTopologySpec();
    }
}
