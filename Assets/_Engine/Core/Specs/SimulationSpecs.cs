using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Cnc.Core
{
    public sealed class HouseColorEntrySpec
    {
        [JsonProperty("slot")] public int Slot { get; init; }
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("primaryHex")] public string PrimaryHex { get; init; } = "#2D7FF9";
        [JsonProperty("accentHex")] public string AccentHex { get; init; } = "#153D7A";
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
        [JsonProperty("uiThemeId")] public string UiThemeId { get; init; }
        [JsonProperty("startingEntityId")] public string StartingEntityId { get; init; } = string.Empty;
        [JsonProperty("defaultColorSlot")] public int DefaultColorSlot { get; init; }
    }

    public sealed class ProductionTabSpec
    {
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("hotkeyAction")] public string HotkeyAction { get; init; } = string.Empty;
        [JsonProperty("isStructureTab")] public bool IsStructureTab { get; init; } = false;
        [JsonProperty("entityCategories")] public List<string> EntityCategories { get; init; } = new List<string>();
        [JsonProperty("requiredTags")] public List<string> RequiredTags { get; init; } = new List<string>();
        [JsonProperty("excludedTags")] public List<string> ExcludedTags { get; init; } = new List<string>();
        [JsonProperty("producerTags")] public List<string> ProducerTags { get; init; } = new List<string>();
    }

    public sealed class SurfaceRuleSpec
    {
        [JsonProperty("surfaceTag")] public string SurfaceTag { get; init; } = "Default";
        [JsonProperty("speedMulByDomain")] public Dictionary<string, float> SpeedMulByDomain { get; init; } = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("hazardDps")] public float HazardDps { get; init; } = 0f;
        [JsonProperty("hazardDamageType")] public string HazardDamageType { get; init; }
        [JsonProperty("coverDamageMul")] public float CoverDamageMul { get; init; } = 1.0f;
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
        [JsonProperty("minHeightMeters")] public float MinHeightMeters { get; init; } = 24f;
        [JsonProperty("maxHeightMeters")] public float MaxHeightMeters { get; init; } = 420f;
        [JsonProperty("defaultHeightMeters")] public float DefaultHeightMeters { get; init; } = 95f;
        [JsonProperty("minPitchDeg")] public float MinPitchDeg { get; init; } = 32f;
        [JsonProperty("maxPitchDeg")] public float MaxPitchDeg { get; init; } = 62f;
        [JsonProperty("fieldOfViewDeg")] public float FieldOfViewDeg { get; init; } = 26f;
        [JsonProperty("defaultYawDeg")] public float DefaultYawDeg { get; init; } = 0f;
        [JsonProperty("defaultPitchDeg")] public float DefaultPitchDeg { get; init; } = 48f;
        [JsonProperty("panSpeedMetersPerSec")] public float PanSpeedMetersPerSec { get; init; } = 135f;
        [JsonProperty("zoomSpeed")] public float ZoomSpeed { get; init; } = 24f;
    }

    public sealed class GlobalRulesSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = "global_rules";
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("simTickHz")] public int SimTickHz { get; init; } = 20;
        [JsonProperty("startingFunds")] public int StartingFunds { get; init; } = 5000;
        [JsonProperty("defaultOreNodeValue")] public float DefaultOreNodeValue { get; init; } = 12000f;
        [JsonProperty("extraFactorySpeedBonus")] public float ExtraFactorySpeedBonus { get; init; } = 0.35f;
        [JsonProperty("lowPowerSpeedMul")] public float LowPowerSpeedMul { get; init; } = 0.50f;
        [JsonProperty("sellRefundRatio")] public float SellRefundRatio { get; init; } = 0.50f;
        [JsonProperty("repairHpPerSec")] public float RepairHpPerSec { get; init; } = 45f;
        [JsonProperty("repairCostPerHpRatio")] public float RepairCostPerHpRatio { get; init; } = 0.50f;
        [JsonProperty("retreatHpRatio")] public float RetreatHpRatio { get; init; } = 0.28f;
        [JsonProperty("oreGrowthIntervalSec")] public float OreGrowthIntervalSec { get; init; } = 3.5f;
        [JsonProperty("oreGrowthPerPulse")] public float OreGrowthPerPulse { get; init; } = 180f;
        [JsonProperty("oreMaxCapacityMul")] public float OreMaxCapacityMul { get; init; } = 1.65f;
        [JsonProperty("oreDamageToValueMul")] public float OreDamageToValueMul { get; init; } = 3.2f;
        [JsonProperty("alwaysShowPrimaryBadge")] public bool AlwaysShowPrimaryBadge { get; init; } = true;
        [JsonProperty("defaultDeathFxId")] public string DefaultDeathFxId { get; init; } = "fx_cannon_explosion";
        [JsonProperty("productionTabs")] public List<ProductionTabSpec> ProductionTabs { get; init; } = new List<ProductionTabSpec>();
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
        [JsonProperty("damage")] public float Damage { get; init; } = 50f;
        [JsonProperty("damageType")] public string DamageType { get; init; } = "ArmorPiercing";
        [JsonProperty("targetDomains")] public List<string> TargetDomains { get; init; } = new List<string> { "Land", "Naval" };
        [JsonProperty("deliveryType")] public string DeliveryType { get; init; } = "Ballistic";
        [JsonProperty("projectileSpeed")] public float ProjectileSpeed { get; init; } = 65f;
        [JsonProperty("gravityMul")] public float GravityMul { get; init; } = 1.0f;
        [JsonProperty("splashRadiusMeters")] public float SplashRadiusMeters { get; init; } = 0f;
        [JsonProperty("friendlyFireMul")] public float FriendlyFireMul { get; init; } = 0f;
        [JsonProperty("canFireWhileMoving")] public bool CanFireWhileMoving { get; init; } = true;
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
        [JsonProperty("deployTransitionModelId")] public string DeployTransitionModelId { get; init; }
        [JsonProperty("deployTransitionDurationSec")] public float DeployTransitionDurationSec { get; init; } = 0f;
        [JsonProperty("deployTransitionReverse")] public bool DeployTransitionReverse { get; init; } = false;
        [JsonProperty("nanoCoreEntityId")] public string NanoCoreEntityId { get; init; }
        [JsonProperty("factoryExitStartOffset")] public float[] FactoryExitStartOffset { get; init; }
        [JsonProperty("factoryRallyOffset")] public float[] FactoryRallyOffset { get; init; }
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
}
