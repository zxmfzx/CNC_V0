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
        public const float ReferenceSunElevationDeg = 48f;

        [JsonProperty("sunAzimuthDeg")] public float SunAzimuthDeg { get; init; } = 38f;
        [JsonProperty("sunElevationDeg")] public float SunElevationDeg { get; init; } = 48f;
        [JsonProperty("normalizeGroundIrradiance")] public bool NormalizeGroundIrradiance { get; init; } = true;
        [JsonProperty("sunColorHex")] public string SunColorHex { get; init; } = "#FFF5E4";
        [JsonProperty("sunIntensity")] public float SunIntensity { get; init; } = 2.4f;
        [JsonProperty("fillLight1")] public FillLightSpec FillLight1 { get; init; } = new FillLightSpec();
        [JsonProperty("ambientSkyHex")] public string AmbientSkyHex { get; init; } = "#7FA6D6";
        [JsonProperty("ambientEquatorHex")] public string AmbientEquatorHex { get; init; } = "#A6B0BA";
        [JsonProperty("ambientGroundHex")] public string AmbientGroundHex { get; init; } = "#4B4843";
        [JsonProperty("iblIntensity")] public float IblIntensity { get; init; } = 0.95f;
        [JsonProperty("shadowStrength")] public float ShadowStrength { get; init; } = 0.82f;

        public float ComputeNormalizedSunIntensity()
        {
            if (!NormalizeGroundIrradiance) return SunIntensity;
            double sinRef = Math.Sin(ReferenceSunElevationDeg * Math.PI / 180.0);
            double clampedElev = Math.Max(20.0, Math.Min(85.0, SunElevationDeg));
            double sinCur = Math.Sin(clampedElev * Math.PI / 180.0);
            return (float)(SunIntensity * (sinRef / sinCur));
        }
    }

    public sealed class StyleColorGradingSpec
    {
        [JsonProperty("tonemapper")] public string Tonemapper { get; init; } = "Neutral";
        [JsonProperty("postExposure")] public float PostExposure { get; init; } = 0.08f;
        [JsonProperty("contrast")] public float Contrast { get; init; } = 10f;
        [JsonProperty("saturation")] public float Saturation { get; init; } = 0f;
        [JsonProperty("whiteBalanceTemp")] public float WhiteBalanceTemp { get; init; } = 0f;
    }

    public sealed class StyleReadabilitySpec
    {
        [JsonProperty("terrainSaturationMul")] public float TerrainSaturationMul { get; init; } = 0.96f;
        [JsonProperty("terrainLumaClamp")] public float[] TerrainLumaClamp { get; init; } = new[] { 0.06f, 0.94f };
        [JsonProperty("propSaturationMul")] public float PropSaturationMul { get; init; } = 0.98f;
        [JsonProperty("unitSaturationMul")] public float UnitSaturationMul { get; init; } = 1.04f;
        [JsonProperty("houseColorSaturationMul")] public float HouseColorSaturationMul { get; init; } = 0.94f;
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
        [JsonProperty("targetAlbedoHex")] public string TargetAlbedoHex { get; init; }
        [JsonProperty("emissiveTintHex")] public string EmissiveTintHex { get; init; } = "#000000";
        [JsonProperty("emissiveIntensity")] public float EmissiveIntensity { get; init; } = 0f;
        [JsonProperty("normalScale")] public float NormalScale { get; init; } = 1f;
        [JsonProperty("roughnessRemap")] public float[] RoughnessRemap { get; init; } = new[] { 0.15f, 0.90f };
        [JsonProperty("metallicRemap")] public float[] MetallicRemap { get; init; } = new[] { 0.0f, 1.0f };
        [JsonProperty("aoStrength")] public float AoStrength { get; init; } = 0.85f;
        [JsonProperty("wetnessSmoothness")] public float WetnessSmoothness { get; init; } = 0.78f;
        [JsonProperty("alphaCutoff")] public float AlphaCutoff { get; init; } = 0f;

        public static Float3 ComputeCalibratedLinearTint(Float3 targetLinear, Float3 tintMultiplierLinear, Float3 textureAverageLinear)
        {
            float r = ClampGain((targetLinear.X * tintMultiplierLinear.X) / Math.Max(0.04f, textureAverageLinear.X));
            float g = ClampGain((targetLinear.Y * tintMultiplierLinear.Y) / Math.Max(0.04f, textureAverageLinear.Y));
            float b = ClampGain((targetLinear.Z * tintMultiplierLinear.Z) / Math.Max(0.04f, textureAverageLinear.Z));
            return new Float3(r, g, b);
        }

        private static float ClampGain(float v) => Math.Max(0.10f, Math.Min(4.0f, v));
    }

    public sealed class MaterialMappingSpec
    {
        [JsonProperty("tileMeters")] public float TileMeters { get; init; } = 12f;
        [JsonProperty("antiTilingRotateDeg")] public float AntiTilingRotateDeg { get; init; } = 37f;
        [JsonProperty("antiTilingBlend")] public float AntiTilingBlend { get; init; } = 0.45f;
        [JsonProperty("heightBlendSharpness")] public float HeightBlendSharpness { get; init; } = 0.20f;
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
    }

    #endregion

    #region Model, Fx, Audio & Biome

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
    }

    public sealed class ModelSocketsSpec
    {
        [JsonProperty("turretYawBone")] public string TurretYawBone { get; init; }
        [JsonProperty("muzzlePrimary")] public List<string> MuzzlePrimary { get; init; } = new List<string>();
        [JsonProperty("damageSmoke")] public List<string> DamageSmoke { get; init; } = new List<string>();
    }

    public sealed class ModelAnimationBindingSpec
    {
        [JsonProperty("clip")] public string Clip { get; init; } = string.Empty;
        [JsonProperty("loop")] public bool Loop { get; init; } = true;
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
    }

    public sealed class FxSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("kind")] public string Kind { get; init; } = "ParticleBurst";
        [JsonProperty("materialId")] public string MaterialId { get; init; }
        [JsonProperty("durationSec")] public float DurationSec { get; init; } = 1.0f;
        [JsonProperty("burstCount")] public int BurstCount { get; init; } = 0;
        [JsonProperty("startSizeRange")] public float[] StartSizeRange { get; init; } = new[] { 0.5f, 1.5f };
        [JsonProperty("colorStartHex")] public string ColorStartHex { get; init; } = "#FFFFFF";
        [JsonProperty("colorEndHex")] public string ColorEndHex { get; init; } = "#000000";
        [JsonProperty("temporarySurfaceTag")] public string TemporarySurfaceTag { get; init; }
        [JsonProperty("temporarySurfaceRadiusMeters")] public float TemporarySurfaceRadiusMeters { get; init; } = 0f;
        [JsonProperty("temporarySurfaceDurationSec")] public float TemporarySurfaceDurationSec { get; init; } = 0f;
    }

    public sealed class AudioSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("clips")] public List<string> Clips { get; init; } = new List<string>();
        [JsonProperty("volumeRange")] public float[] VolumeRange { get; init; } = new[] { 0.9f, 1.0f };
        [JsonProperty("pitchRange")] public float[] PitchRange { get; init; } = new[] { 0.95f, 1.05f };
        [JsonProperty("minDistanceMeters")] public float MinDistanceMeters { get; init; } = 12f;
        [JsonProperty("maxDistanceMeters")] public float MaxDistanceMeters { get; init; } = 140f;
        [JsonProperty("maxConcurrent")] public int MaxConcurrent { get; init; } = 8;
    }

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

    public sealed class BiomeHardscapeKitSpec
    {
        [JsonProperty("seawallStraightModelId")] public string SeawallStraightModelId { get; init; } = "model_prop_diorama_seawall_straight";
        [JsonProperty("seawallCornerModelId")] public string SeawallCornerModelId { get; init; } = "model_prop_diorama_seawall_corner";
        [JsonProperty("bridgeDeckModelId")] public string BridgeDeckModelId { get; init; } = "model_prop_diorama_bridge_deck";
        [JsonProperty("bridgeDestroyedModelId")] public string BridgeDestroyedModelId { get; init; } = "model_prop_diorama_bridge_destroyed";
        [JsonProperty("bridgeTJunctionModelId")] public string BridgeTJunctionModelId { get; init; } = "model_prop_diorama_bridge_t_junction";
        [JsonProperty("bridgeCrossModelId")] public string BridgeCrossModelId { get; init; } = "model_prop_diorama_bridge_cross";
        [JsonProperty("promenadeLampModelId")] public string PromenadeLampModelId { get; init; } = "model_prop_street_lamp";
        [JsonProperty("buildingPadModelId")] public string BuildingPadModelId { get; init; } = "model_prop_diorama_building_pad";
    }

    public sealed class BiomeScatterPoolSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("modelIds")] public List<string> ModelIds { get; init; } = new List<string>();
        [JsonProperty("maxSlopeDeg")] public float MaxSlopeDeg { get; init; } = 22f;
        [JsonProperty("minAboveWaterMeters")] public float MinAboveWaterMeters { get; init; } = 2.0f;
        [JsonProperty("densityPer100Sqm")] public float DensityPer100Sqm { get; init; } = 0.35f;
        [JsonProperty("scaleRange")] public float[] ScaleRange { get; init; } = new[] { 0.85f, 1.35f };
        [JsonProperty("alignToSlope")] public float AlignToSlope { get; init; } = 0.15f;
        // 环境层级分类：HardBlocker（巨石硬阻挡）| SoftBlocker（大树步兵可穿/轻车绕行/重坦撞倒）| VisualTopple（路灯灌木撞倒）| VisualClutter（小草压扁）
        [JsonProperty("layerTier")] public string LayerTier { get; init; } = string.Empty;
        [JsonProperty("maxHp")] public float MaxHp { get; init; } = 0f;
        [JsonProperty("crushableLevel")] public int CrushableLevel { get; init; } = 0;
        [JsonProperty("footprintRadiusMeters")] public float FootprintRadiusMeters { get; init; } = 0f;
        [JsonProperty("stumpModelId")] public string StumpModelId { get; init; } = string.Empty;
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
        [JsonProperty("hardscapeKit")] public BiomeHardscapeKitSpec HardscapeKit { get; init; } = new BiomeHardscapeKitSpec();
        [JsonProperty("scatterPools")] public List<BiomeScatterPoolSpec> ScatterPools { get; init; } = new List<BiomeScatterPoolSpec>();
    }

    #endregion
}
