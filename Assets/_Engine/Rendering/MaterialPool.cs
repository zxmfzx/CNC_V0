using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cnc.Core;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Shared Material pool keyed by (MaterialId, HouseColorSlot, Instanced) with in-flight Task deduplication
    /// to preserve 100% URP SRP Batcher without MaterialPropertyBlock fragmentation or instancing mutation.
    /// </summary>
    public sealed class MaterialPool
    {
        private static readonly int WindParamsId = Shader.PropertyToID("_WindParams");

        private ContentDatabase _db;
        private readonly AssetProvider _assets;
        private readonly DisposableScope _scope;
        private readonly DiagnosticSink _diagnostics;

        private readonly Dictionary<(string MatId, int HouseSlot, bool Instanced), Material> _unitMaterials =
            new Dictionary<(string, int, bool), Material>();
        private readonly Dictionary<(string MatId, int HouseSlot, bool Instanced), Task<Material>> _inFlightMaterials =
            new Dictionary<(string, int, bool), Task<Material>>();

        public Material ErrorFallbackMaterial { get; }
        public int PooledUnitMaterialCount => _unitMaterials.Count;

        public MaterialPool(
            ContentDatabase db,
            AssetProvider assets,
            DisposableScope scope,
            DiagnosticSink diagnostics = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _scope = scope ?? throw new ArgumentNullException(nameof(scope));
            _diagnostics = diagnostics;

            var fallbackShader = Shader.Find(CncShaderIds.ShaderFallbackError) ?? Shader.Find("Universal Render Pipeline/Unlit");
            ErrorFallbackMaterial = new Material(fallbackShader) { name = "CNC_ErrorFallbackMat" };
            _scope.Track(ErrorFallbackMaterial, UnityObjectReleaser.Release);
        }

        public void UpdateDatabase(ContentDatabase newDb)
        {
            if (newDb != null) _db = newDb;
        }

        public Task<Material> GetOrCreateUnitMaterialAsync(string materialId, int houseColorSlot)
        {
            return GetOrCreatePooledMaterialAsync(materialId, houseColorSlot, forceInstancing: false, usePropShader: false);
        }

        public Task<Material> GetOrCreateUnitInstancedMaterialAsync(string materialId, int houseColorSlot)
        {
            return GetOrCreatePooledMaterialAsync(materialId, houseColorSlot, forceInstancing: true, usePropShader: false);
        }

        public Task<Material> GetOrCreatePropInstancedMaterialAsync(string materialId, int houseColorSlot = 0)
        {
            return GetOrCreatePooledMaterialAsync(materialId, houseColorSlot, forceInstancing: true, usePropShader: true);
        }

        private Task<Material> GetOrCreatePooledMaterialAsync(string materialId, int houseColorSlot, bool forceInstancing, bool usePropShader)
        {
            if (string.IsNullOrWhiteSpace(materialId))
            {
                _diagnostics?.Error(CncErrorCodes.MaterialMissing, "null", "Requested empty materialId. Returning error fallback.");
                return Task.FromResult(ErrorFallbackMaterial);
            }

            if (!_db.Materials.TryGetById(materialId, out var spec))
            {
                _diagnostics?.Error(CncErrorCodes.MaterialMissing, materialId, $"Material '{materialId}' not found in ContentDatabase.");
                return Task.FromResult(ErrorFallbackMaterial);
            }

            bool wantInstanced = forceInstancing || string.Equals(spec.ShaderProfile, "PropInstanced", StringComparison.OrdinalIgnoreCase);
            bool wantPropShader = usePropShader || string.Equals(spec.ShaderProfile, "PropInstanced", StringComparison.OrdinalIgnoreCase);
            string keyMat = wantPropShader ? $"{materialId.ToLowerInvariant()}#prop" : materialId.ToLowerInvariant();
            var key = (keyMat, houseColorSlot, wantInstanced);

            if (_unitMaterials.TryGetValue(key, out var existing) && existing != null)
            {
                return Task.FromResult(existing);
            }

            if (_inFlightMaterials.TryGetValue(key, out var pending))
            {
                return pending;
            }

            var task = CreatePooledMaterialCoreAsync(spec, houseColorSlot, wantInstanced, wantPropShader, key);
            _inFlightMaterials[key] = task;
            return task;
        }

        private async Task<Material> CreatePooledMaterialCoreAsync(
            MaterialSpec spec,
            int houseColorSlot,
            bool wantInstanced,
            bool wantPropShader,
            (string MatId, int HouseSlot, bool Instanced) key)
        {
            try
            {
                string shaderName = wantPropShader && !string.Equals(spec.ShaderProfile, "Decal", StringComparison.OrdinalIgnoreCase)
                    ? CncShaderIds.ShaderPropInstanced
                    : ResolveShaderName(spec.ShaderProfile);

                var shader = Shader.Find(shaderName);
                if (shader == null)
                {
                    _diagnostics?.Error(CncErrorCodes.MaterialMissing, spec.Id, $"Shader '{shaderName}' not found.");
                    return ErrorFallbackMaterial;
                }

                var mat = new Material(shader)
                {
                    name = wantInstanced ? $"{spec.Id}_House{houseColorSlot}_Inst" : $"{spec.Id}_House{houseColorSlot}",
                    enableInstancing = wantInstanced
                };
                _scope.Track(mat, UnityObjectReleaser.Release);

                await ApplyUnitOrPropSpecToMaterialAsync(mat, spec, houseColorSlot);
                if (_scope.IsDisposed) return ErrorFallbackMaterial;

                _unitMaterials[key] = mat;
                return mat;
            }
            finally
            {
                _inFlightMaterials.Remove(key);
            }
        }

        public void RefreshScalarsInPlace(MaterialSpec updatedSpec)
        {
            if (updatedSpec == null || string.IsNullOrEmpty(updatedSpec.Id)) return;
            string propKey = $"{updatedSpec.Id}#prop";
            foreach (var kvp in _unitMaterials)
            {
                if ((string.Equals(kvp.Key.MatId, updatedSpec.Id, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(kvp.Key.MatId, propKey, StringComparison.OrdinalIgnoreCase)) &&
                    kvp.Value != null)
                {
                    ApplyScalarProperties(kvp.Value, updatedSpec, kvp.Key.HouseSlot);
                }
            }
        }

        public async Task<Material> BuildTerrainMaterialAsync(
            BiomeSpec biome,
            Texture2D splatMask,
            float waterLevelMeters)
        {
            var shader = Shader.Find(CncShaderIds.ShaderTerrain);
            if (shader == null || biome == null)
            {
                _diagnostics?.Error(CncErrorCodes.MaterialMissing, biome?.Id ?? "null", "Unable to locate CNC/TerrainPbr shader.");
                return ErrorFallbackMaterial;
            }

            var mat = new Material(shader) { name = $"Terrain_{biome.Id}" };
            _scope.Track(mat, UnityObjectReleaser.Release);

            mat.SetTexture(CncShaderIds.SplatMap, splatMask != null ? splatMask : _assets.WhiteTex);

            var tileMeters = new Vector4(12f, 12f, 12f, 12f);
            var normalScales = new Vector4(1f, 1f, 1f, 1f);
            var roughMin = new Vector4(0.35f, 0.45f, 0.50f, 0.40f);
            var roughMax = new Vector4(0.85f, 0.92f, 0.95f, 0.88f);
            float antiRotRad = 37f * Mathf.Deg2Rad;
            float antiBlend = 0.40f;
            float heightSharp = 0.20f;
            float aoStrength = 0.85f;
            float wetSmooth = 0.80f;

            for (int i = 0; i < 4; i++)
            {
                MaterialSpec layerSpec = null;
                if (biome.TerrainLayers != null && i < biome.TerrainLayers.Count)
                {
                    _db.Materials.TryGetById(biome.TerrainLayers[i].MaterialId, out layerSpec);
                }

                Texture2D alb = await LoadSlotOrFallbackAsync(layerSpec?.Textures?.Albedo, TextureFallbackKind.MidGray);
                Texture2D nrm = await LoadSlotOrFallbackAsync(layerSpec?.Textures?.Normal, TextureFallbackKind.FlatNormal);
                Texture2D orm = await LoadSlotOrFallbackAsync(layerSpec?.Textures?.Orm, TextureFallbackKind.DefaultOrm);
                Texture2D hgt = await LoadSlotOrFallbackAsync(layerSpec?.Textures?.Height, TextureFallbackKind.MidGray);

                mat.SetTexture(CncShaderIds.LayerAlbedo[i], alb);
                mat.SetTexture(CncShaderIds.LayerNormal[i], nrm);
                mat.SetTexture(CncShaderIds.LayerOrm[i], orm);
                mat.SetTexture(CncShaderIds.LayerHeight[i], hgt);
                mat.SetColor(CncShaderIds.LayerTint[i], ResolveEffectiveMaterialTint(layerSpec?.Pbr, alb));

                if (layerSpec != null)
                {
                    if (layerSpec.Mapping != null)
                    {
                        tileMeters[i] = Mathf.Max(0.5f, layerSpec.Mapping.TileMeters);
                        if (i == 0)
                        {
                            antiRotRad = layerSpec.Mapping.AntiTilingRotateDeg * Mathf.Deg2Rad;
                            antiBlend = layerSpec.Mapping.AntiTilingBlend;
                            heightSharp = layerSpec.Mapping.HeightBlendSharpness;
                        }
                    }

                    if (layerSpec.Pbr != null)
                    {
                        normalScales[i] = layerSpec.Pbr.NormalScale;
                        if (layerSpec.Pbr.RoughnessRemap != null && layerSpec.Pbr.RoughnessRemap.Length >= 2)
                        {
                            roughMin[i] = layerSpec.Pbr.RoughnessRemap[0];
                            roughMax[i] = layerSpec.Pbr.RoughnessRemap[1];
                        }
                        if (i == 0)
                        {
                            aoStrength = layerSpec.Pbr.AoStrength;
                            wetSmooth = layerSpec.Pbr.WetnessSmoothness;
                        }
                    }
                }
            }

            MaterialSpec cliffSpec = null;
            if (biome.Cliff != null && !string.IsNullOrEmpty(biome.Cliff.MaterialId))
            {
                _db.Materials.TryGetById(biome.Cliff.MaterialId, out cliffSpec);
            }

            Texture2D cliffAlb = await LoadSlotOrFallbackAsync(cliffSpec?.Textures?.Albedo, TextureFallbackKind.MidGray);
            mat.SetTexture(CncShaderIds.CliffAlbedo, cliffAlb);
            mat.SetTexture(CncShaderIds.CliffNormal, await LoadSlotOrFallbackAsync(cliffSpec?.Textures?.Normal, TextureFallbackKind.FlatNormal));
            mat.SetTexture(CncShaderIds.CliffOrm, await LoadSlotOrFallbackAsync(cliffSpec?.Textures?.Orm, TextureFallbackKind.DefaultOrm));
            mat.SetColor(CncShaderIds.CliffTint, ResolveEffectiveMaterialTint(cliffSpec?.Pbr, cliffAlb));

            mat.SetVector(CncShaderIds.LayerTileMeters, tileMeters);
            mat.SetVector(CncShaderIds.LayerNormalScales, normalScales);
            mat.SetVector(CncShaderIds.LayerRoughnessMin, roughMin);
            mat.SetVector(CncShaderIds.LayerRoughnessMax, roughMax);
            mat.SetVector(CncShaderIds.AntiTilingParams, new Vector4(antiRotRad, antiBlend, heightSharp, aoStrength));

            float startCos = Mathf.Cos((biome.Cliff?.SlopeStartDeg ?? 26f) * Mathf.Deg2Rad);
            float fullCos = Mathf.Cos((biome.Cliff?.SlopeFullDeg ?? 36f) * Mathf.Deg2Rad);
            float cliffTile = biome.Cliff?.TriplanarTileMeters ?? 10f;
            float cliffNormalScale = cliffSpec?.Pbr?.NormalScale ?? 1.15f;
            mat.SetVector(CncShaderIds.CliffParams, new Vector4(startCos, fullCos, cliffTile, cliffNormalScale));

            float wetHeight = biome.Water?.ShoreWetHeightMeters ?? 1.2f;
            mat.SetVector(CncShaderIds.WaterShoreParams, new Vector4(waterLevelMeters, wetHeight, wetSmooth, 0f));

            return mat;
        }

        public Material BuildWaterMaterial(BiomeSpec biome)
        {
            var shader = Shader.Find(CncShaderIds.ShaderWater);
            if (shader == null) return ErrorFallbackMaterial;

            var mat = new Material(shader) { name = $"Water_{biome?.Id ?? "Default"}" };
            _scope.Track(mat, UnityObjectReleaser.Release);

            var w = biome?.Water ?? new BiomeWaterSpec();
            mat.SetColor(CncShaderIds.ShallowColor, CncShaderIds.ParseHex(w.ShallowColorHex, new Color(0.15f, 0.48f, 0.56f)));
            mat.SetColor(CncShaderIds.DeepColor, CncShaderIds.ParseHex(w.DeepColorHex, new Color(0.03f, 0.14f, 0.26f)));
            mat.SetColor(CncShaderIds.FoamColor, new Color(0.90f, 0.95f, 0.99f, 1f));
            mat.SetVector(CncShaderIds.WaveParams, new Vector4(w.WaveHeight, w.WaveScale, w.WaveSpeed, w.AbsorptionDepthMeters));
            mat.SetVector(CncShaderIds.OpticalParams, new Vector4(w.RefractionStrength, w.CausticsStrength, w.FoamIntensity, 0.92f));
            if (_assets != null)
            {
                var flatNrm = _assets.GetFallbackTexture(TextureFallbackKind.FlatNormal);
                mat.SetTexture(CncShaderIds.BumpMap, flatNrm);
                mat.SetTexture(CncShaderIds.WaterDetailBumpMap, flatNrm);
            }
            return mat;
        }

        public async Task<Material> BuildWaterMaterialAsync(BiomeSpec biome)
        {
            var mat = BuildWaterMaterial(biome);
            if (_assets == null || mat == null || ReferenceEquals(mat, ErrorFallbackMaterial))
            {
                return mat;
            }

            var nrm = await _assets.LoadTextureAsync("pack://textures/terrain/sand_nrm.png", srgb: false, TextureFallbackKind.FlatNormal);
            if (!_scope.IsDisposed && mat != null)
            {
                mat.SetTexture(CncShaderIds.BumpMap, nrm);
                mat.SetTexture(CncShaderIds.WaterDetailBumpMap, nrm);
            }
            return mat;
        }

        private async Task ApplyUnitOrPropSpecToMaterialAsync(Material mat, MaterialSpec spec, int houseColorSlot)
        {
            var t = spec.Textures;
            if (mat.HasProperty(CncShaderIds.BaseMap))
                mat.SetTexture(CncShaderIds.BaseMap, await LoadSlotOrFallbackAsync(t?.Albedo, TextureFallbackKind.White));
            if (mat.HasProperty(CncShaderIds.BumpMap))
                mat.SetTexture(CncShaderIds.BumpMap, await LoadSlotOrFallbackAsync(t?.Normal, TextureFallbackKind.FlatNormal));
            if (mat.HasProperty(CncShaderIds.OrmMap))
                mat.SetTexture(CncShaderIds.OrmMap, await LoadSlotOrFallbackAsync(t?.Orm, TextureFallbackKind.DefaultOrm));
            if (mat.HasProperty(CncShaderIds.SpecMap))
                mat.SetTexture(CncShaderIds.SpecMap, await LoadSlotOrFallbackAsync(t?.Specular, TextureFallbackKind.Black));
            if (mat.HasProperty(CncShaderIds.HouseMaskMap))
                mat.SetTexture(CncShaderIds.HouseMaskMap, await LoadSlotOrFallbackAsync(t?.HouseMask, TextureFallbackKind.Black));
            if (mat.HasProperty(CncShaderIds.EmissiveMap))
                mat.SetTexture(CncShaderIds.EmissiveMap, await LoadSlotOrFallbackAsync(t?.Emissive, TextureFallbackKind.Black));

            if (string.Equals(spec.Workflow, "SpecRemap", StringComparison.OrdinalIgnoreCase))
                mat.EnableKeyword("_WORKFLOW_SPEC_REMAP");
            else
                mat.DisableKeyword("_WORKFLOW_SPEC_REMAP");

            ApplyScalarProperties(mat, spec, houseColorSlot);
        }

        private void ApplyScalarProperties(Material mat, MaterialSpec spec, int houseColorSlot)
        {
            var pbr = spec.Pbr ?? new MaterialPbrSpec();
            Texture2D baseTex = mat.HasProperty(CncShaderIds.BaseMap) ? mat.GetTexture(CncShaderIds.BaseMap) as Texture2D : null;
            Color baseColor = ResolveEffectiveMaterialTint(pbr, baseTex);
            if (mat.HasProperty(CncShaderIds.HouseColorPrimary))
            {
                ResolveHouseColors(houseColorSlot, out var primary, out var accent);
                mat.SetColor(CncShaderIds.HouseColorPrimary, primary);
                mat.SetColor(CncShaderIds.HouseColorAccent, accent);

                bool hasAlbedoTex = spec.Textures?.Albedo != null && !string.IsNullOrWhiteSpace(spec.Textures.Albedo.Uri);
                bool hasHouseMask = spec.Textures?.HouseMask != null && !string.IsNullOrWhiteSpace(spec.Textures.HouseMask.Uri);
                if (!hasHouseMask && !hasAlbedoTex && houseColorSlot > 0)
                {
                    baseColor = Color.Lerp(baseColor, primary, 0.48f);
                }
            }
            if (mat.HasProperty(CncShaderIds.BaseColor))
                mat.SetColor(CncShaderIds.BaseColor, baseColor);
            if (mat.HasProperty(CncShaderIds.BumpScale))
                mat.SetFloat(CncShaderIds.BumpScale, pbr.NormalScale);
            if (mat.HasProperty(CncShaderIds.AoStrength))
                mat.SetFloat(CncShaderIds.AoStrength, pbr.AoStrength);
            if (mat.HasProperty(CncShaderIds.EmissiveColor))
                mat.SetColor(CncShaderIds.EmissiveColor, CncShaderIds.ParseHex(pbr.EmissiveTintHex, Color.black) * pbr.EmissiveIntensity);

            if (mat.HasProperty(CncShaderIds.RoughnessRemap) && pbr.RoughnessRemap != null && pbr.RoughnessRemap.Length >= 2)
                mat.SetVector(CncShaderIds.RoughnessRemap, new Vector4(pbr.RoughnessRemap[0], pbr.RoughnessRemap[1], 0f, 0f));
            if (mat.HasProperty(CncShaderIds.Roughness) && pbr.RoughnessRemap != null && pbr.RoughnessRemap.Length >= 1)
                mat.SetFloat(CncShaderIds.Roughness, Mathf.Clamp(pbr.RoughnessRemap[0], 0.05f, 1.0f));
            if (mat.HasProperty(CncShaderIds.MetallicRemap) && pbr.MetallicRemap != null && pbr.MetallicRemap.Length >= 2)
                mat.SetVector(CncShaderIds.MetallicRemap, new Vector4(pbr.MetallicRemap[0], pbr.MetallicRemap[1], 0f, 0f));

            if (mat.HasProperty(CncShaderIds.EdgeFeather))
            {
                float feather = pbr.AlphaCutoff > 0.001f ? 0.0f : 0.18f;
                mat.SetFloat(CncShaderIds.EdgeFeather, feather);
            }
            if (mat.HasProperty(CncShaderIds.AlphaCutoff))
            {
                mat.SetFloat(CncShaderIds.AlphaCutoff, pbr.AlphaCutoff);
                bool alphaClip = pbr.AlphaCutoff > 0.001f;
                if (alphaClip) mat.EnableKeyword("_ALPHATEST_ON");
                else mat.DisableKeyword("_ALPHATEST_ON");

                if (mat.HasProperty(CncShaderIds.Cull))
                {
                    // RA3 buildings contain coplanar interior back-faces (-N) for battle-damage cutouts:
                    // only PropInstanced foliage cards should use Cull Off (0); UnitBuilding MUST keep Cull Back (2)
                    // so inverted inner faces never Z-fight or overwrite the sunlit exterior shell!
                    bool allowDoubleSided = alphaClip && string.Equals(spec.ShaderProfile, "PropInstanced", StringComparison.OrdinalIgnoreCase);
                    mat.SetFloat(CncShaderIds.Cull, allowDoubleSided ? 0f : 2f);
                }
                if (mat.HasProperty(WindParamsId))
                {
                    // 将岩石、矿晶及所有硬表面护岸/桥梁/混凝土地基排除在植被风摆之外
                    bool isStaticMineral = spec.Id.IndexOf("rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           spec.Id.IndexOf("stump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           spec.Id.IndexOf("ore", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           spec.Id.IndexOf("gem", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           spec.Id.IndexOf("diorama", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           spec.Id.IndexOf("seawall", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           spec.Id.IndexOf("concrete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           spec.Id.IndexOf("asphalt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           spec.Id.IndexOf("brick", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (isStaticMineral) mat.SetVector(WindParamsId, new Vector4(0f, 0f, 10f, 0f));
                    else if (alphaClip) mat.SetVector(WindParamsId, new Vector4(0.08f, 1.7f, 0.35f, 0f));
                    else mat.SetVector(WindParamsId, new Vector4(0.025f, 1.4f, 0.8f, 0f));
                }
            }
        }

        private Color ResolveEffectiveMaterialTint(MaterialPbrSpec pbr, Texture2D albedoTex)
        {
            Color multSrgb = CncShaderIds.ParseHex(pbr?.AlbedoTintHex, Color.white);
            if (pbr == null || string.IsNullOrWhiteSpace(pbr.TargetAlbedoHex) || albedoTex == null ||
                !_assets.TryGetTextureLinearMean(albedoTex, out Vector3 avgLin))
            {
                return multSrgb;
            }

            Color targetLin = CncShaderIds.ParseHex(pbr.TargetAlbedoHex, Color.white).linear;
            Color multLin = multSrgb.linear;
            Float3 gainLin = MaterialPbrSpec.ComputeCalibratedLinearTint(
                new Float3(targetLin.r, targetLin.g, targetLin.b),
                new Float3(multLin.r, multLin.g, multLin.b),
                new Float3(avgLin.x, avgLin.y, avgLin.z));

            if (QualitySettings.activeColorSpace == ColorSpace.Linear)
            {
                return new Color(
                    Mathf.LinearToGammaSpace(gainLin.X),
                    Mathf.LinearToGammaSpace(gainLin.Y),
                    Mathf.LinearToGammaSpace(gainLin.Z),
                    1f);
            }
            return new Color(gainLin.X, gainLin.Y, gainLin.Z, 1f);
        }

        private void ResolveHouseColors(int slot, out Color primary, out Color accent)
        {
            var entries = _db.HouseColors?.Slots;
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i].Slot == slot)
                    {
                        primary = CncShaderIds.ParseHex(entries[i].PrimaryHex, Color.blue);
                        accent = CncShaderIds.ParseHex(entries[i].AccentHex, Color.gray);
                        return;
                    }
                }
            }

            primary = new Color(0.15f, 0.45f, 0.90f, 1f);
            accent = new Color(0.08f, 0.22f, 0.48f, 1f);
        }

        private Task<Texture2D> LoadSlotOrFallbackAsync(TextureSlotSpec slot, TextureFallbackKind fallback)
        {
            if (slot == null || string.IsNullOrWhiteSpace(slot.Uri))
            {
                return Task.FromResult(_assets.GetFallbackTexture(fallback));
            }
            return _assets.LoadTextureAsync(slot.Uri, slot.Srgb, fallback);
        }

        private static string ResolveShaderName(string shaderProfile)
        {
            if (string.Equals(shaderProfile, "PropInstanced", StringComparison.OrdinalIgnoreCase))
                return CncShaderIds.ShaderPropInstanced;
            if (string.Equals(shaderProfile, "Decal", StringComparison.OrdinalIgnoreCase))
                return CncShaderIds.ShaderDecal;
            return CncShaderIds.ShaderUnitBuilding;
        }
    }
}
