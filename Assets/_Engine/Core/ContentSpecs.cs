using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Cnc.Core
{
    #region Style

    public sealed class FillLightSpec
    {
        [JsonProperty("azimuthDeg")] public float AzimuthDeg { get; init; } = 210f;
        [JsonProperty("elevationDeg")] public float ElevationDeg { get; init; } = 32f;
        [JsonProperty("colorHex")] public string ColorHex { get; init; } = "#8CB2DE";
        [JsonProperty("intensity")] public float Intensity { get; init; } = 0.35f;
    }

    public sealed class StyleLightingSpec
    {
        [JsonProperty("sunAzimuthDeg")] public float SunAzimuthDeg { get; init; } = 38f;
        [JsonProperty("sunElevationDeg")] public float SunElevationDeg { get; init; } = 48f;
        [JsonProperty("sunColorHex")] public string SunColorHex { get; init; } = "#FFF5E4";
        [JsonProperty("sunIntensity")] public float SunIntensity { get; init; } = 2.4f;
        [JsonProperty("fillLight1")] public FillLightSpec FillLight1 { get; init; } = new FillLightSpec();
        [JsonProperty("ambientSkyHex")] public string AmbientSkyHex { get; init; } = "#7FA6D6";
        [JsonProperty("ambientEquatorHex")] public string AmbientEquatorHex { get; init; } = "#A6B0BA";
        [JsonProperty("ambientGroundHex")] public string AmbientGroundHex { get; init; } = "#4B4843";
        [JsonProperty("environmentMapUri")] public string EnvironmentMapUri { get; init; }
        [JsonProperty("iblIntensity")] public float IblIntensity { get; init; } = 0.95f;
        [JsonProperty("shadowStrength")] public float ShadowStrength { get; init; } = 0.82f;
        [JsonProperty("shadowMaxDistanceMeters")] public float ShadowMaxDistanceMeters { get; init; } = 180f;
    }

    public sealed class StyleColorGradingSpec
    {
        [JsonProperty("tonemapper")] public string Tonemapper { get; init; } = "ACES";
        [JsonProperty("postExposure")] public float PostExposure { get; init; } = 0.15f;
        [JsonProperty("contrast")] public float Contrast { get; init; } = 12f;
        [JsonProperty("saturation")] public float Saturation { get; init; } = 4f;
        [JsonProperty("whiteBalanceTemp")] public float WhiteBalanceTemp { get; init; } = 3f;
    }

    public sealed class StyleReadabilitySpec
    {
        [JsonProperty("terrainSaturationMul")] public float TerrainSaturationMul { get; init; } = 0.88f;
        [JsonProperty("terrainLumaClamp")] public float[] TerrainLumaClamp { get; init; } = new[] { 0.12f, 0.78f };
        [JsonProperty("propSaturationMul")] public float PropSaturationMul { get; init; } = 0.92f;
        [JsonProperty("unitSaturationMul")] public float UnitSaturationMul { get; init; } = 1.04f;
        [JsonProperty("houseColorSaturationMul")] public float HouseColorSaturationMul { get; init; } = 0.94f;
        [JsonProperty("contactAoStrength")] public float ContactAoStrength { get; init; } = 0.55f;
        [JsonProperty("unitRimHighlight")] public float UnitRimHighlight { get; init; } = 0.10f;
    }

    public sealed class StyleAtmosphereSpec
    {
        [JsonProperty("fogStartMeters")] public float FogStartMeters { get; init; } = 140f;
        [JsonProperty("fogEndMeters")] public float FogEndMeters { get; init; } = 460f;
        [JsonProperty("fogHeightFalloff")] public float FogHeightFalloff { get; init; } = 0.04f;
        [JsonProperty("fogColorHex")] public string FogColorHex { get; init; } = "#B9CDE0";
        [JsonProperty("cloudShadowTexture")] public string CloudShadowTexture { get; init; }
        [JsonProperty("cloudShadowScaleMeters")] public float CloudShadowScaleMeters { get; init; } = 220f;
        [JsonProperty("cloudShadowStrength")] public float CloudShadowStrength { get; init; } = 0.22f;
        [JsonProperty("cloudShadowVelocity")] public float[] CloudShadowVelocity { get; init; } = new[] { 0.012f, 0.008f };
    }

    public sealed class StyleSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("lighting")] public StyleLightingSpec Lighting { get; init; } = new StyleLightingSpec();
        [JsonProperty("colorGrading")] public StyleColorGradingSpec ColorGrading { get; init; } = new StyleColorGradingSpec();
        [JsonProperty("readability")] public StyleReadabilitySpec Readability { get; init; } = new StyleReadabilitySpec();
        [JsonProperty("atmosphere")] public StyleAtmosphereSpec Atmosphere { get; init; } = new StyleAtmosphereSpec();
    }

    #endregion

    #region Material

    public sealed class TextureSlotSpec
    {
        [JsonProperty("uri")] public string Uri { get; init; } = string.Empty;
        [JsonProperty("srgb")] public bool Srgb { get; init; } = true;
    }

    public sealed class MaterialTexturesSpec
    {
        [JsonProperty("albedo")] public TextureSlotSpec Albedo { get; init; }
        [JsonProperty("normal")] public TextureSlotSpec Normal { get; init; }
        [JsonProperty("orm")] public TextureSlotSpec Orm { get; init; }
        [JsonProperty("height")] public TextureSlotSpec Height { get; init; }
        [JsonProperty("specular")] public TextureSlotSpec Specular { get; init; }
        [JsonProperty("houseMask")] public TextureSlotSpec HouseMask { get; init; }
        [JsonProperty("emissive")] public TextureSlotSpec Emissive { get; init; }
    }

    public sealed class MaterialPbrSpec
    {
        [JsonProperty("albedoTintHex")] public string AlbedoTintHex { get; init; } = "#FFFFFF";
        [JsonProperty("emissiveTintHex")] public string EmissiveTintHex { get; init; } = "#000000";
        [JsonProperty("emissiveIntensity")] public float EmissiveIntensity { get; init; } = 0f;
        [JsonProperty("normalScale")] public float NormalScale { get; init; } = 1f;
        [JsonProperty("roughnessRemap")] public float[] RoughnessRemap { get; init; } = new[] { 0.15f, 0.90f };
        [JsonProperty("metallicRemap")] public float[] MetallicRemap { get; init; } = new[] { 0.0f, 1.0f };
        [JsonProperty("aoStrength")] public float AoStrength { get; init; } = 0.85f;
        [JsonProperty("wetnessSmoothness")] public float WetnessSmoothness { get; init; } = 0.78f;
        [JsonProperty("alphaCutoff")] public float AlphaCutoff { get; init; } = 0f;
    }

    public sealed class MaterialMappingSpec
    {
        [JsonProperty("tileMeters")] public float TileMeters { get; init; } = 12f;
        [JsonProperty("antiTilingRotateDeg")] public float AntiTilingRotateDeg { get; init; } = 37f;
        [JsonProperty("antiTilingBlend")] public float AntiTilingBlend { get; init; } = 0.45f;
        [JsonProperty("heightBlendSharpness")] public float HeightBlendSharpness { get; init; } = 0.20f;
    }

    public sealed class SurfaceInteractionSpec
    {
        [JsonProperty("surfaceTag")] public string SurfaceTag { get; init; } = "Default";
        [JsonProperty("infantryFootprintDecalId")] public string InfantryFootprintDecalId { get; init; }
        [JsonProperty("vehicleTrackDecalId")] public string VehicleTrackDecalId { get; init; }
        [JsonProperty("moveWheelFxId")] public string MoveWheelFxId { get; init; }
    }

    public sealed class MaterialSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("shaderProfile")] public string ShaderProfile { get; init; } = "UnitBuilding";
        [JsonProperty("workflow")] public string Workflow { get; init; } = "StandardOrm";
        [JsonProperty("textures")] public MaterialTexturesSpec Textures { get; init; } = new MaterialTexturesSpec();
        [JsonProperty("pbr")] public MaterialPbrSpec Pbr { get; init; } = new MaterialPbrSpec();
        [JsonProperty("mapping")] public MaterialMappingSpec Mapping { get; init; } = new MaterialMappingSpec();
        [JsonProperty("surfaceInteraction")] public SurfaceInteractionSpec SurfaceInteraction { get; init; } = new SurfaceInteractionSpec();
    }

    #endregion

    #region Model (Pure Visual)

    public sealed class ModelTransformSpec
    {
        [JsonProperty("uniformScale")] public float UniformScale { get; init; } = 1f;
        [JsonProperty("yawOffsetDeg")] public float YawOffsetDeg { get; init; } = 0f;
        [JsonProperty("pivotOffset")] public float[] PivotOffset { get; init; } = new[] { 0f, 0f, 0f };
    }

    public sealed class ModelRenderingSpec
    {
        [JsonProperty("castShadows")] public bool CastShadows { get; init; } = true;
        [JsonProperty("receiveShadows")] public bool ReceiveShadows { get; init; } = true;
        [JsonProperty("lodScreenHeights")] public float[] LodScreenHeights { get; init; } = new[] { 0.35f, 0.12f, 0.03f };
        [JsonProperty("visualBoundsRadius")] public float VisualBoundsRadius { get; init; } = 3f;
    }

    public sealed class ModelSocketsSpec
    {
        [JsonProperty("turretYawBone")] public string TurretYawBone { get; init; }
        [JsonProperty("barrelPitchBone")] public string BarrelPitchBone { get; init; }
        [JsonProperty("muzzlePrimary")] public List<string> MuzzlePrimary { get; init; } = new List<string>();
        [JsonProperty("muzzleSecondary")] public List<string> MuzzleSecondary { get; init; } = new List<string>();
        [JsonProperty("damageSmoke")] public List<string> DamageSmoke { get; init; } = new List<string>();
    }

    public sealed class ModelAnimationBindingSpec
    {
        [JsonProperty("clip")] public string Clip { get; init; } = string.Empty;
        [JsonProperty("loop")] public bool Loop { get; init; } = true;
        [JsonProperty("treadScrollSpeed")] public float TreadScrollSpeed { get; init; } = 0f;
    }

    public sealed class ModelConditionSwapsSpec
    {
        [JsonProperty("damagedSubmeshesHide")] public List<string> DamagedSubmeshesHide { get; init; } = new List<string>();
        [JsonProperty("wreckModelId")] public string WreckModelId { get; init; }
    }

    public sealed class ModelSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("category")] public string Category { get; init; } = "Unit";
        [JsonProperty("meshUri")] public string MeshUri { get; init; } = string.Empty;
        [JsonProperty("transform")] public ModelTransformSpec Transform { get; init; } = new ModelTransformSpec();
        [JsonProperty("rendering")] public ModelRenderingSpec Rendering { get; init; } = new ModelRenderingSpec();
        [JsonProperty("materialSlots")] public Dictionary<string, string> MaterialSlots { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("sockets")] public ModelSocketsSpec Sockets { get; init; } = new ModelSocketsSpec();
        [JsonProperty("animations")] public Dictionary<string, ModelAnimationBindingSpec> Animations { get; init; } = new Dictionary<string, ModelAnimationBindingSpec>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("conditionSwaps")] public ModelConditionSwapsSpec ConditionSwaps { get; init; } = new ModelConditionSwapsSpec();
    }

    #endregion

    #region Fx & Audio

    public sealed class FxSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("kind")] public string Kind { get; init; } = "ParticleBurst";
        [JsonProperty("materialId")] public string MaterialId { get; init; }
        [JsonProperty("textureUri")] public string TextureUri { get; init; }
        [JsonProperty("defaultWidthMeters")] public float DefaultWidthMeters { get; init; } = 4f;
        [JsonProperty("edgeFeatherMeters")] public float EdgeFeatherMeters { get; init; } = 0.5f;
        [JsonProperty("normalBlendStrength")] public float NormalBlendStrength { get; init; } = 0.85f;
        [JsonProperty("durationSec")] public float DurationSec { get; init; } = 1.0f;
        [JsonProperty("emitRate")] public float EmitRate { get; init; } = 0f;
        [JsonProperty("burstCount")] public int BurstCount { get; init; } = 0;
        [JsonProperty("startSizeRange")] public float[] StartSizeRange { get; init; } = new[] { 0.5f, 1.5f };
        [JsonProperty("colorStartHex")] public string ColorStartHex { get; init; } = "#FFFFFF";
        [JsonProperty("colorEndHex")] public string ColorEndHex { get; init; } = "#000000";
        [JsonProperty("sortPriority")] public int SortPriority { get; init; } = 0;
        [JsonProperty("temporarySurfaceTag")] public string TemporarySurfaceTag { get; init; }
        [JsonProperty("temporarySurfaceRadiusMeters")] public float TemporarySurfaceRadiusMeters { get; init; } = 0f;
        [JsonProperty("temporarySurfaceDurationSec")] public float TemporarySurfaceDurationSec { get; init; } = 0f;
    }

    public sealed class AudioSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("bus")] public string Bus { get; init; } = "SFX_Weapon";
        [JsonProperty("clips")] public List<string> Clips { get; init; } = new List<string>();
        [JsonProperty("volumeRange")] public float[] VolumeRange { get; init; } = new[] { 0.9f, 1.0f };
        [JsonProperty("pitchRange")] public float[] PitchRange { get; init; } = new[] { 0.95f, 1.05f };
        [JsonProperty("minDistanceMeters")] public float MinDistanceMeters { get; init; } = 12f;
        [JsonProperty("maxDistanceMeters")] public float MaxDistanceMeters { get; init; } = 140f;
        [JsonProperty("maxConcurrent")] public int MaxConcurrent { get; init; } = 8;
    }

    #endregion

    #region Biome

    public sealed class BiomeTerrainLayerSpec
    {
        [JsonProperty("channel")] public string Channel { get; init; } = "R";
        [JsonProperty("materialId")] public string MaterialId { get; init; } = string.Empty;
    }

    public sealed class BiomeCliffSpec
    {
        [JsonProperty("materialId")] public string MaterialId { get; init; } = string.Empty;
        [JsonProperty("slopeStartDeg")] public float SlopeStartDeg { get; init; } = 26f;
        [JsonProperty("slopeFullDeg")] public float SlopeFullDeg { get; init; } = 36f;
        [JsonProperty("triplanarTileMeters")] public float TriplanarTileMeters { get; init; } = 10f;
    }

    public sealed class BiomeWaterSpec
    {
        [JsonProperty("shallowColorHex")] public string ShallowColorHex { get; init; } = "#267B8E";
        [JsonProperty("deepColorHex")] public string DeepColorHex { get; init; } = "#082442";
        [JsonProperty("absorptionDepthMeters")] public float AbsorptionDepthMeters { get; init; } = 6.5f;
        [JsonProperty("refractionStrength")] public float RefractionStrength { get; init; } = 0.08f;
        [JsonProperty("causticsStrength")] public float CausticsStrength { get; init; } = 0.40f;
        [JsonProperty("foamIntensity")] public float FoamIntensity { get; init; } = 1.05f;
        [JsonProperty("waveHeight")] public float WaveHeight { get; init; } = 0.10f;
        [JsonProperty("waveScale")] public float WaveScale { get; init; } = 0.24f;
        [JsonProperty("waveSpeed")] public float WaveSpeed { get; init; } = 0.70f;
        [JsonProperty("shoreWetHeightMeters")] public float ShoreWetHeightMeters { get; init; } = 1.2f;
    }

    public sealed class BiomeScatterPoolSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("modelIds")] public List<string> ModelIds { get; init; } = new List<string>();
        [JsonProperty("allowedChannels")] public List<string> AllowedChannels { get; init; } = new List<string>();
        [JsonProperty("maxSlopeDeg")] public float MaxSlopeDeg { get; init; } = 22f;
        [JsonProperty("minAboveWaterMeters")] public float MinAboveWaterMeters { get; init; } = 2.0f;
        [JsonProperty("densityPer100Sqm")] public float DensityPer100Sqm { get; init; } = 0.35f;
        [JsonProperty("scaleRange")] public float[] ScaleRange { get; init; } = new[] { 0.85f, 1.35f };
        [JsonProperty("alignToSlope")] public float AlignToSlope { get; init; } = 0.15f;
    }

    public sealed class BiomeSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("defaultStyleId")] public string DefaultStyleId { get; init; } = string.Empty;
        [JsonProperty("terrainLayers")] public List<BiomeTerrainLayerSpec> TerrainLayers { get; init; } = new List<BiomeTerrainLayerSpec>();
        [JsonProperty("cliff")] public BiomeCliffSpec Cliff { get; init; } = new BiomeCliffSpec();
        [JsonProperty("water")] public BiomeWaterSpec Water { get; init; } = new BiomeWaterSpec();
        [JsonProperty("ambientFxIds")] public List<string> AmbientFxIds { get; init; } = new List<string>();
        [JsonProperty("scatterPools")] public List<BiomeScatterPoolSpec> ScatterPools { get; init; } = new List<BiomeScatterPoolSpec>();
    }

    #endregion

    #region Global Rules, Factions, House Colors, Weapons & Entities

    public sealed class HouseColorEntrySpec
    {
        [JsonProperty("slot")] public int Slot { get; init; }
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("primaryHex")] public string PrimaryHex { get; init; } = "#2D7FF9";
        [JsonProperty("accentHex")] public string AccentHex { get; init; } = "#153D7A";
        [JsonProperty("emissiveHex")] public string EmissiveHex { get; init; } = "#5BB2FF";
    }

    public sealed class HouseColorPaletteSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = "house_colors";
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("slots")] public List<HouseColorEntrySpec> Slots { get; init; } = new List<HouseColorEntrySpec>();
    }

    public sealed class FactionSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("emblemUri")] public string EmblemUri { get; init; }
        [JsonProperty("uiThemeId")] public string UiThemeId { get; init; }
        [JsonProperty("startingEntityId")] public string StartingEntityId { get; init; } = string.Empty;
        [JsonProperty("defaultColorSlot")] public int DefaultColorSlot { get; init; }
    }

    public sealed class UiThemeColorsSpec
    {
        [JsonProperty("panelBgHex")] public string PanelBgHex { get; init; } = "#141921";
        [JsonProperty("panelTextureOpacity")] public float PanelTextureOpacity { get; init; } = 1.00f;
        [JsonProperty("panelBgAlpha")] public float PanelBgAlpha { get; init; } = 0.88f;
        [JsonProperty("instrumentBgHex")] public string InstrumentBgHex { get; init; } = "#080A0F";
        [JsonProperty("instrumentBgAlpha")] public float InstrumentBgAlpha { get; init; } = 0.94f;
        [JsonProperty("cardBgHex")] public string CardBgHex { get; init; } = "#212938";
        [JsonProperty("cardBgAlpha")] public float CardBgAlpha { get; init; } = 0.90f;
        [JsonProperty("cardDisabledBgHex")] public string CardDisabledBgHex { get; init; } = "#19191E";
        [JsonProperty("cardDisabledBgAlpha")] public float CardDisabledBgAlpha { get; init; } = 0.72f;
        [JsonProperty("borderHex")] public string BorderHex { get; init; } = "#47576B";
        [JsonProperty("accentHex")] public string AccentHex { get; init; } = "#388FF5";
        [JsonProperty("buttonHighlightHex")] public string ButtonHighlightHex { get; init; } = "#3B5980";
        [JsonProperty("buttonHighlightBorderHex")] public string ButtonHighlightBorderHex { get; init; } = "#FFDB4D";
        [JsonProperty("selectionCardBorderHex")] public string SelectionCardBorderHex { get; init; } = "#FFDB4D";
        [JsonProperty("stanceActiveBgHex")] public string StanceActiveBgHex { get; init; } = "#388FF5";
        [JsonProperty("stanceActiveBorderHex")] public string StanceActiveBorderHex { get; init; } = "#FFFFFF";
        [JsonProperty("fundsTextHex")] public string FundsTextHex { get; init; } = "#FFDB4D";
        [JsonProperty("textHex")] public string TextHex { get; init; } = "#EBF2FF";
        [JsonProperty("mutedTextHex")] public string MutedTextHex { get; init; } = "#9AA8B8";
        [JsonProperty("textShadowHex")] public string TextShadowHex { get; init; } = "#000000";
        [JsonProperty("textShadowAlpha")] public float TextShadowAlpha { get; init; } = 0.82f;
        [JsonProperty("powerSupplyHex")] public string PowerSupplyHex { get; init; } = "#2EC747";
        [JsonProperty("powerWarningHex")] public string PowerWarningHex { get; init; } = "#F2C230";
        [JsonProperty("powerDemandHex")] public string PowerDemandHex { get; init; } = "#E0332E";
        [JsonProperty("powerSliderHex")] public string PowerSliderHex { get; init; } = "#FFFFFF";
        [JsonProperty("hpHighHex")] public string HpHighHex { get; init; } = "#30D654";
        [JsonProperty("hpMidHex")] public string HpMidHex { get; init; } = "#F5C82E";
        [JsonProperty("hpLowHex")] public string HpLowHex { get; init; } = "#EB362E";
        [JsonProperty("hotkeyTextHex")] public string HotkeyTextHex { get; init; } = "#FFDB4D";
        [JsonProperty("radarFrustumHex")] public string RadarFrustumHex { get; init; } = "#F5C346";
        [JsonProperty("radarFrustumFillAlpha")] public float RadarFrustumFillAlpha { get; init; } = 0.18f;
        [JsonProperty("radarOreHex")] public string RadarOreHex { get; init; } = "#6EF582";
        [JsonProperty("radarEnemyHex")] public string RadarEnemyHex { get; init; } = "#F5413C";
        [JsonProperty("radarUnexploredHex")] public string RadarUnexploredHex { get; init; } = "#0A0B0D";
        [JsonProperty("radarWaterHex")] public string RadarWaterHex { get; init; } = "#1C3D6B";
        [JsonProperty("radarLandLowHex")] public string RadarLandLowHex { get; init; } = "#3D5738";
        [JsonProperty("radarLandHighHex")] public string RadarLandHighHex { get; init; } = "#807A70";
        [JsonProperty("radarExploredDimMul")] public float RadarExploredDimMul { get; init; } = 0.48f;
        [JsonProperty("progressVeilHex")] public string ProgressVeilHex { get; init; } = "#0D1014";
        [JsonProperty("progressVeilAlpha")] public float ProgressVeilAlpha { get; init; } = 0.62f;
        [JsonProperty("progressEdgeGlowHex")] public string ProgressEdgeGlowHex { get; init; } = "#FFE480";
        [JsonProperty("progressEdgeGlowAlpha")] public float ProgressEdgeGlowAlpha { get; init; } = 0.75f;
        [JsonProperty("progressBarHex")] public string ProgressBarHex { get; init; } = "#33D658";
        [JsonProperty("disabledCardTintHex")] public string DisabledCardTintHex { get; init; } = "#8A8E96";
        [JsonProperty("disabledDimAlpha")] public float DisabledDimAlpha { get; init; } = 0.50f;
    }

    public sealed class UiThemeTypographySpec
    {
        [JsonProperty("fontUri")] public string FontUri { get; init; }
        [JsonProperty("numericFontUri")] public string NumericFontUri { get; init; }
        [JsonProperty("fundsFontSize")] public int FundsFontSize { get; init; } = 15;
        [JsonProperty("headerFontSize")] public int HeaderFontSize { get; init; } = 13;
        [JsonProperty("countFontSize")] public int CountFontSize { get; init; } = 18;
        [JsonProperty("hotkeyFontSize")] public int HotkeyFontSize { get; init; } = 11;
        [JsonProperty("tooltipFontSize")] public int TooltipFontSize { get; init; } = 12;
        [JsonProperty("fundsBold")] public bool FundsBold { get; init; } = true;
        [JsonProperty("headerBold")] public bool HeaderBold { get; init; } = true;
        [JsonProperty("hotkeyBold")] public bool HotkeyBold { get; init; } = true;
        [JsonProperty("shadowOffsetPx")] public int ShadowOffsetPx { get; init; } = 1;
    }

    public sealed class UiThemeCardOverlaySpec
    {
        // "RadialClockwise" | "RadialCounterClockwise" | "VerticalTopDown" | "VerticalBottomUp"
        [JsonProperty("progressMode")] public string ProgressMode { get; init; } = "RadialCounterClockwise";
        [JsonProperty("progressBarHeightPx")] public int ProgressBarHeightPx { get; init; } = 0;
    }

    public sealed class UiThemePowerMeterSpec
    {
        [JsonProperty("tickCount")] public int TickCount { get; init; } = 36;
        [JsonProperty("tickFillRatio")] public float TickFillRatio { get; init; } = 0.76f;
        [JsonProperty("tickOffAlpha")] public float TickOffAlpha { get; init; } = 0.32f;
        [JsonProperty("tightThreshold")] public int TightThreshold { get; init; } = 25;
        [JsonProperty("sliderWidthPx")] public int SliderWidthPx { get; init; } = 24;
        [JsonProperty("sliderHeightPx")] public int SliderHeightPx { get; init; } = 12;
        [JsonProperty("barInsetX")] public float BarInsetX { get; init; } = 3f;
        [JsonProperty("barInsetY")] public float BarInsetY { get; init; } = 8f;
    }

    public sealed class UiThemeLayoutSpec
    {
        [JsonProperty("sliceBorderPx")] public int SliceBorderPx { get; init; } = 12;
        [JsonProperty("m2VerticalCapPx")] public int M2VerticalCapPx { get; init; } = 28;
        [JsonProperty("radarFrameBleedPx")] public int RadarFrameBleedPx { get; init; } = 0;
        [JsonProperty("powerFrameBleedPx")] public int PowerFrameBleedPx { get; init; } = 0;
        [JsonProperty("instrumentFrameBleedPx")] public int InstrumentFrameBleedPx { get; init; } = 0;
        [JsonProperty("fundsTextLeftPadPx")] public int FundsTextLeftPadPx { get; init; } = 0;
        [JsonProperty("showCollapseButton")] public bool ShowCollapseButton { get; init; } = false;
    }

    public sealed class UiThemeTexturesSpec
    {
        // Per-module visual canvas plates & optional independent shoulder armor (purely visual, clicks pass through)
        [JsonProperty("m1PanelBgUri")] public string M1PanelBgUri { get; init; }
        [JsonProperty("m1ShoulderWingUri")] public string M1ShoulderWingUri { get; init; }
        [JsonProperty("m2PanelBgUri")] public string M2PanelBgUri { get; init; }
        [JsonProperty("m3PanelBgUri")] public string M3PanelBgUri { get; init; }
        [JsonProperty("m4PanelBgUri")] public string M4PanelBgUri { get; init; }
        [JsonProperty("windowFrameUri")] public string WindowFrameUri { get; init; }
        [JsonProperty("tooltipFrameUri")] public string TooltipFrameUri { get; init; }
        [JsonProperty("modalFrameUri")] public string ModalFrameUri { get; init; }

        // Reusable 4-state metallic button bases (normal/locked, available/unlocked, hover, active)
        [JsonProperty("buttonNormalUri")] public string ButtonNormalUri { get; init; }
        [JsonProperty("buttonAvailableUri")] public string ButtonAvailableUri { get; init; }
        [JsonProperty("buttonHoverUri")] public string ButtonHoverUri { get; init; }
        [JsonProperty("buttonActiveUri")] public string ButtonActiveUri { get; init; }

        // Recessed instrument wells, gauges, power slider, radar backdrop/mask, glossy HP bar, portrait & card sockets
        [JsonProperty("radarBgUri")] public string RadarBgUri { get; init; }
        [JsonProperty("radarFrameUri")] public string RadarFrameUri { get; init; }
        [JsonProperty("radarMaskUri")] public string RadarMaskUri { get; init; }
        [JsonProperty("fundsBgUri")] public string FundsBgUri { get; init; }
        [JsonProperty("powerBarFrameUri")] public string PowerBarFrameUri { get; init; }
        [JsonProperty("powerBarFillUri")] public string PowerBarFillUri { get; init; }
        [JsonProperty("powerSliderUri")] public string PowerSliderUri { get; init; }
        [JsonProperty("titleBarFrameUri")] public string TitleBarFrameUri { get; init; }
        [JsonProperty("hpBarFillUri")] public string HpBarFillUri { get; init; }
        [JsonProperty("portraitFrameUri")] public string PortraitFrameUri { get; init; }
        [JsonProperty("emptySlotUri")] public string EmptySlotUri { get; init; }
        [JsonProperty("cardFrameUri")] public string CardFrameUri { get; init; }
        [JsonProperty("cardHoverFrameUri")] public string CardHoverFrameUri { get; init; }
        [JsonProperty("cardSelectedFrameUri")] public string CardSelectedFrameUri { get; init; }
        [JsonProperty("progressVeilUri")] public string ProgressVeilUri { get; init; }
        [JsonProperty("disabledOverlayUri")] public string DisabledOverlayUri { get; init; }

        // Faction emblem, optional M2 collapse toggle icons & icon dictionaries
        [JsonProperty("factionEmblemUri")] public string FactionEmblemUri { get; init; }
        [JsonProperty("collapseIconUri")] public string CollapseIconUri { get; init; }
        [JsonProperty("collapseIconOnUri")] public string CollapseIconOnUri { get; init; }
        [JsonProperty("categoryIconUris")] public Dictionary<string, string> CategoryIconUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("categoryIconOnUris")] public Dictionary<string, string> CategoryIconOnUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("toolIconUris")] public Dictionary<string, string> ToolIconUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("toolIconOnUris")] public Dictionary<string, string> ToolIconOnUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("skillIconUris")] public Dictionary<string, string> SkillIconUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("auxButtonUris")] public Dictionary<string, string> AuxButtonUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class UiThemeSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("colors")] public UiThemeColorsSpec Colors { get; init; } = new UiThemeColorsSpec();
        [JsonProperty("typography")] public UiThemeTypographySpec Typography { get; init; } = new UiThemeTypographySpec();
        [JsonProperty("cardOverlay")] public UiThemeCardOverlaySpec CardOverlay { get; init; } = new UiThemeCardOverlaySpec();
        [JsonProperty("powerMeter")] public UiThemePowerMeterSpec PowerMeter { get; init; } = new UiThemePowerMeterSpec();
        [JsonProperty("layout")] public UiThemeLayoutSpec Layout { get; init; } = new UiThemeLayoutSpec();
        [JsonProperty("textures")] public UiThemeTexturesSpec Textures { get; init; } = new UiThemeTexturesSpec();
    }

    public sealed class SurfaceRuleSpec
    {
        [JsonProperty("surfaceTag")] public string SurfaceTag { get; init; } = "Default";
        [JsonProperty("speedMulByDomain")] public Dictionary<string, float> SpeedMulByDomain { get; init; } = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("hazardDps")] public float HazardDps { get; init; } = 0f;
        [JsonProperty("hazardDamageType")] public string HazardDamageType { get; init; }
        [JsonProperty("coverDamageMul")] public float CoverDamageMul { get; init; } = 1.0f;
        [JsonProperty("concealInfantry")] public bool ConcealInfantry { get; init; } = false;
    }

    public sealed class ElevationCombatRulesSpec
    {
        [JsonProperty("highGroundRangeBonusMeters")] public float HighGroundRangeBonusMeters { get; init; } = 2.0f;
        [JsonProperty("highGroundDamageMul")] public float HighGroundDamageMul { get; init; } = 1.05f;
        [JsonProperty("lowToHighDamageMul")] public float LowToHighDamageMul { get; init; } = 0.90f;
        [JsonProperty("elevationThresholdMeters")] public float ElevationThresholdMeters { get; init; } = 3.0f;
    }

    public sealed class CameraControlRulesSpec
    {
        [JsonProperty("minHeightMeters")] public float MinHeightMeters { get; init; } = 18f;
        [JsonProperty("maxHeightMeters")] public float MaxHeightMeters { get; init; } = 110f;
        [JsonProperty("minPitchDeg")] public float MinPitchDeg { get; init; } = 36f;
        [JsonProperty("maxPitchDeg")] public float MaxPitchDeg { get; init; } = 64f;
        [JsonProperty("panSpeedMetersPerSec")] public float PanSpeedMetersPerSec { get; init; } = 55f;
        [JsonProperty("zoomSpeed")] public float ZoomSpeed { get; init; } = 18f;
    }

    public sealed class GlobalRulesSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = "global_rules";
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("simTickHz")] public int SimTickHz { get; init; } = 20;
        [JsonProperty("defaultBuildRadiusMeters")] public float DefaultBuildRadiusMeters { get; init; } = 65f;
        [JsonProperty("extraFactorySpeedBonus")] public float ExtraFactorySpeedBonus { get; init; } = 0.35f;
        [JsonProperty("damageArmorMatrix")] public Dictionary<string, Dictionary<string, float>> DamageArmorMatrix { get; init; } =
            new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("surfaceRules")] public List<SurfaceRuleSpec> SurfaceRules { get; init; } = new List<SurfaceRuleSpec>();
        [JsonProperty("elevationRules")] public ElevationCombatRulesSpec ElevationRules { get; init; } = new ElevationCombatRulesSpec();
        [JsonProperty("cameraControls")] public CameraControlRulesSpec CameraControls { get; init; } = new CameraControlRulesSpec();
    }

    public sealed class WeaponSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("minRangeMeters")] public float MinRangeMeters { get; init; } = 0f;
        [JsonProperty("maxRangeMeters")] public float MaxRangeMeters { get; init; } = 32f;
        [JsonProperty("reloadSec")] public float ReloadSec { get; init; } = 1.8f;
        [JsonProperty("burstCount")] public int BurstCount { get; init; } = 1;
        [JsonProperty("damage")] public float Damage { get; init; } = 50f;
        [JsonProperty("damageType")] public string DamageType { get; init; } = "ArmorPiercing";
        [JsonProperty("targetDomains")] public List<string> TargetDomains { get; init; } = new List<string> { "Land", "Naval" };
        [JsonProperty("deliveryType")] public string DeliveryType { get; init; } = "Ballistic";
        [JsonProperty("projectileSpeed")] public float ProjectileSpeed { get; init; } = 65f;
        [JsonProperty("gravityMul")] public float GravityMul { get; init; } = 1.0f;
        [JsonProperty("splashRadiusMeters")] public float SplashRadiusMeters { get; init; } = 0f;
        [JsonProperty("friendlyFireMul")] public float FriendlyFireMul { get; init; } = 0f;
        [JsonProperty("canFireWhileMoving")] public bool CanFireWhileMoving { get; init; } = true;
        [JsonProperty("suppressionPower")] public float SuppressionPower { get; init; } = 0f;
        [JsonProperty("fireFxId")] public string FireFxId { get; init; }
        [JsonProperty("impactFxId")] public string ImpactFxId { get; init; }
        [JsonProperty("fireAudioId")] public string FireAudioId { get; init; }
    }

    public sealed class EntityAiCardSpec
    {
        [JsonProperty("role")] public string Role { get; init; } = "General";
        [JsonProperty("counters")] public List<string> Counters { get; init; } = new List<string>();
        [JsonProperty("weakTo")] public List<string> WeakTo { get; init; } = new List<string>();
        [JsonProperty("aiUsageHint")] public string AiUsageHint { get; init; } = string.Empty;
    }

    public sealed class EntityLocomotorSpec
    {
        [JsonProperty("domain")] public string Domain { get; init; } = "Land";
        [JsonProperty("maxSpeed")] public float MaxSpeed { get; init; } = 8f;
        [JsonProperty("turnRateDeg")] public float TurnRateDeg { get; init; } = 180f;
        [JsonProperty("maxClimbSlopeDeg")] public float MaxClimbSlopeDeg { get; init; } = 26f;
        [JsonProperty("maxWadeDepthMeters")] public float MaxWadeDepthMeters { get; init; } = 0.6f;
        [JsonProperty("minWaterDraftMeters")] public float MinWaterDraftMeters { get; init; } = 0f;
        [JsonProperty("crushLevel")] public int CrushLevel { get; init; } = 0;
        [JsonProperty("crushableLevel")] public int CrushableLevel { get; init; } = 0;
    }

    public sealed class DirectionalArmorSpec
    {
        [JsonProperty("frontMul")] public float FrontMul { get; init; } = 1.0f;
        [JsonProperty("sideMul")] public float SideMul { get; init; } = 1.0f;
        [JsonProperty("rearMul")] public float RearMul { get; init; } = 1.0f;
    }

    public sealed class EntitySpawnOnDeathSpec
    {
        [JsonProperty("entityOrProjectileId")] public string EntityOrProjectileId { get; init; } = string.Empty;
        [JsonProperty("weaponId")] public string WeaponId { get; init; }
        [JsonProperty("inheritVelocity")] public bool InheritVelocity { get; init; } = true;
    }

    public sealed class EntityHarvesterSpec
    {
        [JsonProperty("carryCapacity")] public float CarryCapacity { get; init; } = 600f;
        [JsonProperty("harvestRatePerSec")] public float HarvestRatePerSec { get; init; } = 100f;
        [JsonProperty("unloadRatePerSec")] public float UnloadRatePerSec { get; init; } = 300f;
    }

    public sealed class EntitySpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("factionId")] public string FactionId { get; init; } = string.Empty;
        [JsonProperty("category")] public string Category { get; init; } = "Vehicle";
        [JsonProperty("tags")] public List<string> Tags { get; init; } = new List<string>();
        [JsonProperty("modelId")] public string ModelId { get; init; } = string.Empty;
        [JsonProperty("iconUri")] public string IconUri { get; init; }
        [JsonProperty("portraitUri")] public string PortraitUri { get; init; }
        [JsonProperty("cost")] public int Cost { get; init; } = 800;
        [JsonProperty("buildTimeSec")] public float BuildTimeSec { get; init; } = 8f;
        [JsonProperty("powerDelta")] public int PowerDelta { get; init; } = 0;
        [JsonProperty("providesBuildRadiusMeters")] public float ProvidesBuildRadiusMeters { get; init; } = 0f;
        [JsonProperty("isRefinery")] public bool IsRefinery { get; init; } = false;
        [JsonProperty("deployIntoEntityId")] public string DeployIntoEntityId { get; init; }
        [JsonProperty("harvester")] public EntityHarvesterSpec Harvester { get; init; }
        [JsonProperty("prerequisites")] public List<string> Prerequisites { get; init; } = new List<string>();
        [JsonProperty("maxHp")] public float MaxHp { get; init; } = 400f;
        [JsonProperty("armorType")] public string ArmorType { get; init; } = "MediumArmor";
        [JsonProperty("directionalArmor")] public DirectionalArmorSpec DirectionalArmor { get; init; } = new DirectionalArmorSpec();
        [JsonProperty("footprintRadiusMeters")] public float FootprintRadiusMeters { get; init; } = 2.0f;
        [JsonProperty("buildingGridSize")] public int[] BuildingGridSize { get; init; }
        [JsonProperty("visionRadiusMeters")] public float VisionRadiusMeters { get; init; } = 45f;
        [JsonProperty("detectStealthRadiusMeters")] public float DetectStealthRadiusMeters { get; init; } = 0f;
        [JsonProperty("isStealth")] public bool IsStealth { get; init; } = false;
        [JsonProperty("locomotor")] public EntityLocomotorSpec Locomotor { get; init; } = new EntityLocomotorSpec();
        [JsonProperty("weaponIds")] public List<string> WeaponIds { get; init; } = new List<string>();
        [JsonProperty("spawnOnDeath")] public List<EntitySpawnOnDeathSpec> SpawnOnDeath { get; init; } = new List<EntitySpawnOnDeathSpec>();
        [JsonProperty("aiCard")] public EntityAiCardSpec AiCard { get; init; } = new EntityAiCardSpec();
    }

    #endregion
}
