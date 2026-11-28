using UnityEngine;

namespace Cnc.Rendering
{
    public static class CncShaderIds
    {
        // Shader names
        public const string ShaderUnitBuilding = "CNC/UnitBuildingPbr";
        public const string ShaderTerrain = "CNC/TerrainPbr";
        public const string ShaderWater = "CNC/WaterPbr";
        public const string ShaderPropInstanced = "CNC/PropInstancedPbr";
        public const string ShaderDecal = "CNC/DecalPbr";
        public const string ShaderFallbackError = "CNC/FallbackError";
        public const string ShaderUiCardVeil = "CNC/UiCardVeil";
        public const string ShaderWorldHealthBar = "CNC/WorldHealthBarInstanced";
        public const string ShaderWaterRipple = "CNC/WaterRippleInstanced";
        public const string ShaderBuildGhostHologram = "CNC/BuildGhostHologram";
        public const string ShaderBuildFootprintGrid = "CNC/BuildFootprintGrid";

        // Global StyleDirector Uniforms (outside UnityPerMaterial to keep SRP Batcher 100% alive)
        public static readonly int GlobalReadabilityParams = Shader.PropertyToID("_CncReadabilityParams");
        public static readonly int GlobalReadabilityExtra = Shader.PropertyToID("_CncReadabilityExtra");
        public static readonly int GlobalFogParams = Shader.PropertyToID("_CncFogParams");
        public static readonly int GlobalFogColor = Shader.PropertyToID("_CncFogColor");
        public static readonly int GlobalCloudShadowParams = Shader.PropertyToID("_CncCloudShadowParams");
        public static readonly int GlobalCloudShadowMap = Shader.PropertyToID("_CncCloudShadowMap");
        public static readonly int GlobalEnvCubemap = Shader.PropertyToID("_CncEnvCubemap");
        public static readonly int GlobalFogOfWarWorldRect = Shader.PropertyToID("_CncFogOfWarWorldRect");
        public static readonly int GlobalFogOfWarParams = Shader.PropertyToID("_CncFogOfWarParams");
        public static readonly int GlobalFogOfWarTex = Shader.PropertyToID("_CncFogOfWarTex");
        // 全局水位参数（x: 水面高度, y: 是否有水），供 3D 护岸与桥墩绘制水线湿石潮痕
        public static readonly int GlobalWaterParams = Shader.PropertyToID("_CncWaterParams");

        // Unit / Prop / Decal Properties
        public static readonly int BaseMap = Shader.PropertyToID("_BaseMap");
        public static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
        public static readonly int BumpMap = Shader.PropertyToID("_BumpMap");
        public static readonly int BumpScale = Shader.PropertyToID("_BumpScale");
        public static readonly int OrmMap = Shader.PropertyToID("_OrmMap");
        public static readonly int SpecMap = Shader.PropertyToID("_SpecMap");
        public static readonly int HouseMaskMap = Shader.PropertyToID("_HouseMaskMap");
        public static readonly int EmissiveMap = Shader.PropertyToID("_EmissiveMap");
        public static readonly int EmissiveColor = Shader.PropertyToID("_EmissiveColor");
        public static readonly int HouseColorPrimary = Shader.PropertyToID("_HouseColorPrimary");
        public static readonly int HouseColorAccent = Shader.PropertyToID("_HouseColorAccent");
        public static readonly int RoughnessRemap = Shader.PropertyToID("_RoughnessRemap");
        public static readonly int MetallicRemap = Shader.PropertyToID("_MetallicRemap");
        public static readonly int AoStrength = Shader.PropertyToID("_AoStrength");
        public static readonly int AlphaCutoff = Shader.PropertyToID("_AlphaCutoff");
        public static readonly int Cull = Shader.PropertyToID("_Cull");
        public static readonly int EdgeFeather = Shader.PropertyToID("_EdgeFeather");
        public static readonly int Roughness = Shader.PropertyToID("_Roughness");

        // Terrain Properties
        public static readonly int SplatMap = Shader.PropertyToID("_SplatMap");
        public static readonly int[] LayerAlbedo =
        {
            Shader.PropertyToID("_Layer0Albedo"),
            Shader.PropertyToID("_Layer1Albedo"),
            Shader.PropertyToID("_Layer2Albedo"),
            Shader.PropertyToID("_Layer3Albedo")
        };
        public static readonly int[] LayerNormal =
        {
            Shader.PropertyToID("_Layer0Normal"),
            Shader.PropertyToID("_Layer1Normal"),
            Shader.PropertyToID("_Layer2Normal"),
            Shader.PropertyToID("_Layer3Normal")
        };
        public static readonly int[] LayerOrm =
        {
            Shader.PropertyToID("_Layer0Orm"),
            Shader.PropertyToID("_Layer1Orm"),
            Shader.PropertyToID("_Layer2Orm"),
            Shader.PropertyToID("_Layer3Orm")
        };
        public static readonly int[] LayerHeight =
        {
            Shader.PropertyToID("_Layer0Height"),
            Shader.PropertyToID("_Layer1Height"),
            Shader.PropertyToID("_Layer2Height"),
            Shader.PropertyToID("_Layer3Height")
        };
        public static readonly int[] LayerTint =
        {
            Shader.PropertyToID("_Layer0Tint"),
            Shader.PropertyToID("_Layer1Tint"),
            Shader.PropertyToID("_Layer2Tint"),
            Shader.PropertyToID("_Layer3Tint")
        };
        public static readonly int CliffAlbedo = Shader.PropertyToID("_CliffAlbedo");
        public static readonly int CliffNormal = Shader.PropertyToID("_CliffNormal");
        public static readonly int CliffOrm = Shader.PropertyToID("_CliffOrm");
        public static readonly int CliffTint = Shader.PropertyToID("_CliffTint");
        public static readonly int LayerTileMeters = Shader.PropertyToID("_LayerTileMeters");
        public static readonly int LayerNormalScales = Shader.PropertyToID("_LayerNormalScales");
        public static readonly int LayerRoughnessMin = Shader.PropertyToID("_LayerRoughnessMin");
        public static readonly int LayerRoughnessMax = Shader.PropertyToID("_LayerRoughnessMax");
        public static readonly int AntiTilingParams = Shader.PropertyToID("_AntiTilingParams");
        public static readonly int CliffParams = Shader.PropertyToID("_CliffParams");
        public static readonly int WaterShoreParams = Shader.PropertyToID("_WaterShoreParams");

        // Water Properties
        public static readonly int ShallowColor = Shader.PropertyToID("_ShallowColor");
        public static readonly int DeepColor = Shader.PropertyToID("_DeepColor");
        public static readonly int FoamColor = Shader.PropertyToID("_FoamColor");
        public static readonly int WaveParams = Shader.PropertyToID("_WaveParams");
        public static readonly int OpticalParams = Shader.PropertyToID("_OpticalParams");
        public static readonly int WaterDetailBumpMap = Shader.PropertyToID("_DetailBumpMap");

        public static Color ParseHex(string hex, Color fallback)
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorUtility.TryParseHtmlString(hex, out var c))
            {
                return c;
            }
            return fallback;
        }
    }
}
