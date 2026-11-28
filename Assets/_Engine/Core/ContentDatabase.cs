using System;
using System.Collections.Generic;

namespace Cnc.Core
{
    /// <summary>
    /// Top-level immutable content database baked once on load/hot-reload.
    /// All string IDs are frozen into dense DefHandle&lt;T&gt; registries for zero-allocation runtime access.
    /// </summary>
    public sealed class ContentDatabase
    {
        public PackFileSystem FileSystem { get; }
        public GlobalRulesSpec GlobalRules { get; }
        public KeybindingsSpec Keybindings { get; }
        public HouseColorPaletteSpec HouseColors { get; }
        public FrozenRegistry<FactionSpec> Factions { get; }
        public FrozenRegistry<UiThemeSpec> UiThemes { get; }
        public FrozenRegistry<StyleSpec> Styles { get; }
        public FrozenRegistry<MaterialSpec> Materials { get; }
        public FrozenRegistry<ModelSpec> Models { get; }
        public FrozenRegistry<FxSpec> Fx { get; }
        public FrozenRegistry<AudioSpec> Audio { get; }
        public FrozenRegistry<BiomeSpec> Biomes { get; }
        public FrozenRegistry<WeaponSpec> Weapons { get; }
        public FrozenRegistry<EntitySpec> Entities { get; }

        private ContentDatabase(
            PackFileSystem fileSystem,
            GlobalRulesSpec globalRules,
            KeybindingsSpec keybindings,
            HouseColorPaletteSpec houseColors,
            FrozenRegistry<FactionSpec> factions,
            FrozenRegistry<UiThemeSpec> uiThemes,
            FrozenRegistry<StyleSpec> styles,
            FrozenRegistry<MaterialSpec> materials,
            FrozenRegistry<ModelSpec> models,
            FrozenRegistry<FxSpec> fx,
            FrozenRegistry<AudioSpec> audio,
            FrozenRegistry<BiomeSpec> biomes,
            FrozenRegistry<WeaponSpec> weapons,
            FrozenRegistry<EntitySpec> entities)
        {
            FileSystem = fileSystem;
            GlobalRules = globalRules ?? new GlobalRulesSpec();
            Keybindings = keybindings ?? new KeybindingsSpec();
            HouseColors = houseColors ?? new HouseColorPaletteSpec();
            Factions = factions ?? FrozenRegistry<FactionSpec>.Empty;
            UiThemes = uiThemes ?? FrozenRegistry<UiThemeSpec>.Empty;
            Styles = styles ?? FrozenRegistry<StyleSpec>.Empty;
            Materials = materials ?? FrozenRegistry<MaterialSpec>.Empty;
            Models = models ?? FrozenRegistry<ModelSpec>.Empty;
            Fx = fx ?? FrozenRegistry<FxSpec>.Empty;
            Audio = audio ?? FrozenRegistry<AudioSpec>.Empty;
            Biomes = biomes ?? FrozenRegistry<BiomeSpec>.Empty;
            Weapons = weapons ?? FrozenRegistry<WeaponSpec>.Empty;
            Entities = entities ?? FrozenRegistry<EntitySpec>.Empty;
        }

        public static ContentDatabase Load(
            PackFileSystem fileSystem,
            DiagnosticSink diagnostics = null)
        {
            if (fileSystem == null)
            {
                throw new ArgumentNullException(nameof(fileSystem));
            }

            var globalRulesReg = LoadRegistry<GlobalRulesSpec>(fileSystem, "configs", "global_rules*.json", diagnostics);
            var keybindingsReg = LoadRegistry<KeybindingsSpec>(fileSystem, "configs", "keybindings*.json", diagnostics);
            var houseColorReg = LoadRegistry<HouseColorPaletteSpec>(fileSystem, "palettes", "house_colors*.json", diagnostics);
            var factions = LoadRegistry<FactionSpec>(fileSystem, "factions", "*.faction.json", diagnostics);
            var uiThemes = LoadRegistry<UiThemeSpec>(fileSystem, "ui", "*.uitheme.json", diagnostics);
            var styles = LoadRegistry<StyleSpec>(fileSystem, "styles", "*.style.json", diagnostics);
            var materials = LoadRegistry<MaterialSpec>(fileSystem, "materials", "*.mat.json", diagnostics);
            var models = LoadRegistry<ModelSpec>(fileSystem, "models", "*.model.json", diagnostics);
            var fx = LoadRegistry<FxSpec>(fileSystem, "fx", "*.fx.json", diagnostics);
            var audio = LoadRegistry<AudioSpec>(fileSystem, "audio", "*.audio.json", diagnostics);
            var biomes = LoadRegistry<BiomeSpec>(fileSystem, "biomes", "*.biome.json", diagnostics);
            var weapons = LoadRegistry<WeaponSpec>(fileSystem, "weapons", "*.weapon.json", diagnostics);
            var entities = LoadRegistry<EntitySpec>(fileSystem, "entities", "*.entity.json", diagnostics);

            var globalRules = globalRulesReg.Count > 0 ? globalRulesReg[0] : new GlobalRulesSpec();
            var keybindings = keybindingsReg.Count > 0 ? keybindingsReg[0] : new KeybindingsSpec();
            var houseColors = houseColorReg.Count > 0 ? houseColorReg[0] : new HouseColorPaletteSpec();

            var db = new ContentDatabase(
                fileSystem, globalRules, keybindings, houseColors,
                factions, uiThemes, styles, materials, models, fx, audio, biomes, weapons, entities);

            db.ValidateCrossReferences(diagnostics);
            return db;
        }

        private static FrozenRegistry<T> LoadRegistry<T>(
            PackFileSystem fs,
            string subDir,
            string pattern,
            DiagnosticSink diagnostics) where T : class, IIdentifiableSpec
        {
            var layered = fs.LoadLayeredJsonDocuments(subDir, pattern, diagnostics);
            if (layered.Count == 0)
            {
                return FrozenRegistry<T>.Empty;
            }

            var resolved = JObjectDeepMerger.ResolveAll(layered, diagnostics);
            var list = new List<T>(resolved.Count);

            foreach (var kvp in resolved)
            {
                string source = layered.TryGetValue(kvp.Key, out var layers) && layers.Count > 0
                    ? layers[layers.Count - 1].SourcePath
                    : kvp.Key;

                var spec = SchemaValidator.ValidateAndDeserialize<T>(kvp.Value, source, diagnostics);
                if (spec != null)
                {
                    list.Add(spec);
                }
            }

            return new FrozenRegistry<T>(list);
        }

        public void ValidateCrossReferences(DiagnosticSink diagnostics)
        {
            if (diagnostics == null)
            {
                return;
            }

            void CheckUri(string owner, string field, string uri)
            {
                if (!string.IsNullOrWhiteSpace(uri) && !FileSystem.TryResolvePhysicalPath(uri, out _))
                {
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, owner, $"{field} references missing pack file '{uri}'.");
                }
            }

            if (!string.IsNullOrEmpty(GlobalRules?.DefaultDeathFxId) && Fx.Count > 0 && !Fx.ContainsId(GlobalRules.DefaultDeathFxId))
            {
                diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, "global_rules", $"defaultDeathFxId references missing fx '{GlobalRules.DefaultDeathFxId}'.");
            }

            for (int i = 0; i < Factions.Count; i++)
            {
                var fac = Factions[i];
                if (!string.IsNullOrEmpty(fac.UiThemeId) && !UiThemes.ContainsId(fac.UiThemeId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"faction:{fac.Id}", $"uiThemeId references missing theme '{fac.UiThemeId}'.");
                if (!string.IsNullOrEmpty(fac.StartingEntityId) && !Entities.ContainsId(fac.StartingEntityId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"faction:{fac.Id}", $"startingEntityId references missing entity '{fac.StartingEntityId}'.");
            }

            for (int i = 0; i < Styles.Count; i++)
            {
                var style = Styles[i];
                CheckUri($"style:{style.Id}", "atmosphere.cloudShadowTexture", style.Atmosphere?.CloudShadowTexture);
            }

            for (int i = 0; i < Materials.Count; i++)
            {
                var mat = Materials[i];
                var t = mat.Textures;
                if (t == null) continue;
                CheckUri($"material:{mat.Id}", "textures.albedo", t.Albedo?.Uri);
                CheckUri($"material:{mat.Id}", "textures.normal", t.Normal?.Uri);
                CheckUri($"material:{mat.Id}", "textures.orm", t.Orm?.Uri);
                CheckUri($"material:{mat.Id}", "textures.height", t.Height?.Uri);
                CheckUri($"material:{mat.Id}", "textures.specular", t.Specular?.Uri);
                CheckUri($"material:{mat.Id}", "textures.houseMask", t.HouseMask?.Uri);
                CheckUri($"material:{mat.Id}", "textures.emissive", t.Emissive?.Uri);
            }

            for (int i = 0; i < Models.Count; i++)
            {
                var model = Models[i];
                CheckUri($"model:{model.Id}", "meshUri", model.MeshUri);
                if (model.MaterialSlots == null) continue;
                foreach (var slot in model.MaterialSlots)
                {
                    if (!string.IsNullOrEmpty(slot.Value) && !Materials.ContainsId(slot.Value))
                    {
                        diagnostics.Warning(
                            CncErrorCodes.CrossReferenceMissing,
                            $"model:{model.Id}",
                            $"Material slot '{slot.Key}' references missing material '{slot.Value}'.");
                    }
                }
            }

            for (int i = 0; i < Biomes.Count; i++)
            {
                var biome = Biomes[i];
                if (!string.IsNullOrEmpty(biome.DefaultStyleId) && !Styles.ContainsId(biome.DefaultStyleId))
                {
                    diagnostics.Warning(
                        CncErrorCodes.CrossReferenceMissing,
                        $"biome:{biome.Id}",
                        $"defaultStyleId references missing style '{biome.DefaultStyleId}'.");
                }

                if (biome.TerrainLayers != null)
                {
                    for (int l = 0; l < biome.TerrainLayers.Count; l++)
                    {
                        var matId = biome.TerrainLayers[l].MaterialId;
                        if (!string.IsNullOrEmpty(matId) && !Materials.ContainsId(matId))
                        {
                            diagnostics.Warning(
                                CncErrorCodes.CrossReferenceMissing,
                                $"biome:{biome.Id}",
                                $"terrainLayer[{l}] references missing material '{matId}'.");
                        }
                    }
                }

                if (!string.IsNullOrEmpty(biome.Cliff?.MaterialId) && !Materials.ContainsId(biome.Cliff.MaterialId))
                {
                    diagnostics.Warning(
                        CncErrorCodes.CrossReferenceMissing,
                        $"biome:{biome.Id}",
                        $"cliff.materialId references missing material '{biome.Cliff.MaterialId}'.");
                }

                if (biome.HardscapeKit != null)
                {
                    string[] kitModels =
                    {
                        biome.HardscapeKit.SeawallStraightModelId,
                        biome.HardscapeKit.SeawallCornerModelId,
                        biome.HardscapeKit.BridgeDeckModelId,
                        biome.HardscapeKit.BridgeDestroyedModelId,
                        biome.HardscapeKit.BridgeTJunctionModelId,
                        biome.HardscapeKit.BridgeCrossModelId,
                        biome.HardscapeKit.PromenadeLampModelId,
                        biome.HardscapeKit.BuildingPadModelId
                    };
                    for (int k = 0; k < kitModels.Length; k++)
                    {
                        if (!string.IsNullOrEmpty(kitModels[k]) && !Models.ContainsId(kitModels[k]))
                        {
                            diagnostics.Warning(
                                CncErrorCodes.CrossReferenceMissing,
                                $"biome:{biome.Id}",
                                $"hardscapeKit references missing model '{kitModels[k]}'.");
                        }
                    }
                }

                if (biome.ScatterPools != null)
                {
                    for (int s = 0; s < biome.ScatterPools.Count; s++)
                    {
                        var sp = biome.ScatterPools[s];
                        if (!string.IsNullOrEmpty(sp.StumpModelId) && !Models.ContainsId(sp.StumpModelId))
                        {
                            diagnostics.Warning(
                                CncErrorCodes.CrossReferenceMissing,
                                $"biome:{biome.Id}",
                                $"scatterPools[{s}].stumpModelId references missing model '{sp.StumpModelId}'.");
                        }
                        var modelIds = sp.ModelIds;
                        if (modelIds == null) continue;
                        for (int m = 0; m < modelIds.Count; m++)
                        {
                            if (!string.IsNullOrEmpty(modelIds[m]) && !Models.ContainsId(modelIds[m]))
                            {
                                diagnostics.Warning(
                                    CncErrorCodes.CrossReferenceMissing,
                                    $"biome:{biome.Id}",
                                    $"scatterPools[{s}].modelIds[{m}] references missing model '{modelIds[m]}'.");
                            }
                        }
                    }
                }
            }

            for (int i = 0; i < Fx.Count; i++)
            {
                var fxSpec = Fx[i];
                if (!string.IsNullOrEmpty(fxSpec.MaterialId) && !Materials.ContainsId(fxSpec.MaterialId))
                {
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"fx:{fxSpec.Id}", $"materialId references missing material '{fxSpec.MaterialId}'.");
                }
            }

            for (int i = 0; i < Audio.Count; i++)
            {
                var aud = Audio[i];
                if (aud.Clips == null) continue;
                for (int c = 0; c < aud.Clips.Count; c++)
                {
                    CheckUri($"audio:{aud.Id}", $"clips[{c}]", aud.Clips[c]);
                }
            }

            for (int i = 0; i < Weapons.Count; i++)
            {
                var wpn = Weapons[i];
                if (!string.IsNullOrEmpty(wpn.FireFxId) && !Fx.ContainsId(wpn.FireFxId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"weapon:{wpn.Id}", $"fireFxId references missing fx '{wpn.FireFxId}'.");
                if (!string.IsNullOrEmpty(wpn.ImpactFxId) && !Fx.ContainsId(wpn.ImpactFxId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"weapon:{wpn.Id}", $"impactFxId references missing fx '{wpn.ImpactFxId}'.");
                if (!string.IsNullOrEmpty(wpn.FireAudioId) && !Audio.ContainsId(wpn.FireAudioId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"weapon:{wpn.Id}", $"fireAudioId references missing audio '{wpn.FireAudioId}'.");
            }

            for (int i = 0; i < Entities.Count; i++)
            {
                var ent = Entities[i];
                CheckUri($"entity:{ent.Id}", "iconUri", ent.IconUri);
                CheckUri($"entity:{ent.Id}", "portraitUri", ent.PortraitUri);

                if (!string.IsNullOrEmpty(ent.FactionId) && Factions.Count > 0 && !Factions.ContainsId(ent.FactionId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"entity:{ent.Id}", $"factionId references missing faction '{ent.FactionId}'.");
                if (!string.IsNullOrEmpty(ent.ModelId) && !Models.ContainsId(ent.ModelId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"entity:{ent.Id}", $"modelId references missing model '{ent.ModelId}'.");
                if (!string.IsNullOrEmpty(ent.DeployIntoEntityId) && !Entities.ContainsId(ent.DeployIntoEntityId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"entity:{ent.Id}", $"deployIntoEntityId references missing entity '{ent.DeployIntoEntityId}'.");
                if (!string.IsNullOrEmpty(ent.DeployTransitionModelId) && !Models.ContainsId(ent.DeployTransitionModelId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"entity:{ent.Id}", $"deployTransitionModelId references missing model '{ent.DeployTransitionModelId}'.");
                if (!string.IsNullOrEmpty(ent.NanoCoreEntityId) && !Entities.ContainsId(ent.NanoCoreEntityId))
                    diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"entity:{ent.Id}", $"nanoCoreEntityId references missing entity '{ent.NanoCoreEntityId}'.");

                if (ent.Prerequisites != null)
                {
                    for (int p = 0; p < ent.Prerequisites.Count; p++)
                    {
                        if (!Entities.ContainsId(ent.Prerequisites[p]))
                            diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"entity:{ent.Id}", $"prerequisites[{p}] references missing entity '{ent.Prerequisites[p]}'.");
                    }
                }

                if (ent.WeaponIds != null)
                {
                    for (int w = 0; w < ent.WeaponIds.Count; w++)
                    {
                        if (!Weapons.ContainsId(ent.WeaponIds[w]))
                            diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"entity:{ent.Id}", $"weaponIds[{w}] references missing weapon '{ent.WeaponIds[w]}'.");
                    }
                }

                if (ent.SpawnOnDeath != null)
                {
                    for (int s = 0; s < ent.SpawnOnDeath.Count; s++)
                    {
                        var sp = ent.SpawnOnDeath[s];
                        if (!string.IsNullOrEmpty(sp.WeaponId) && !Weapons.ContainsId(sp.WeaponId))
                            diagnostics.Warning(CncErrorCodes.CrossReferenceMissing, $"entity:{ent.Id}", $"spawnOnDeath[{s}].weaponId references missing weapon '{sp.WeaponId}'.");
                    }
                }
            }

            for (int i = 0; i < UiThemes.Count; i++)
            {
                var ut = UiThemes[i];
                string owner = $"uitheme:{ut.Id}";
                CheckUri(owner, "typography.fontUri", ut.Typography?.FontUri);
                CheckUri(owner, "typography.numericFontUri", ut.Typography?.NumericFontUri);
                var tx = ut.Textures;
                if (tx == null) continue;
                CheckUri(owner, "textures.m1PanelBgUri", tx.M1PanelBgUri);
                CheckUri(owner, "textures.m2PanelBgUri", tx.M2PanelBgUri);
                CheckUri(owner, "textures.m3PanelBgUri", tx.M3PanelBgUri);
                CheckUri(owner, "textures.m4PanelBgUri", tx.M4PanelBgUri);
                CheckUri(owner, "textures.windowFrameUri", tx.WindowFrameUri);
                CheckUri(owner, "textures.tooltipFrameUri", tx.TooltipFrameUri);
                CheckUri(owner, "textures.modalFrameUri", tx.ModalFrameUri);
                CheckUri(owner, "textures.buttonNormalUri", tx.ButtonNormalUri);
                CheckUri(owner, "textures.buttonAvailableUri", tx.ButtonAvailableUri);
                CheckUri(owner, "textures.buttonHoverUri", tx.ButtonHoverUri);
                CheckUri(owner, "textures.buttonActiveUri", tx.ButtonActiveUri);
                CheckUri(owner, "textures.radarBgUri", tx.RadarBgUri);
                CheckUri(owner, "textures.radarFrameUri", tx.RadarFrameUri);
                CheckUri(owner, "textures.fundsBgUri", tx.FundsBgUri);
                CheckUri(owner, "textures.powerBarFrameUri", tx.PowerBarFrameUri);
                CheckUri(owner, "textures.powerBarFillUri", tx.PowerBarFillUri);
                CheckUri(owner, "textures.powerSliderUri", tx.PowerSliderUri);
                CheckUri(owner, "textures.titleBarFrameUri", tx.TitleBarFrameUri);
                CheckUri(owner, "textures.hpBarFillUri", tx.HpBarFillUri);
                CheckUri(owner, "textures.portraitFrameUri", tx.PortraitFrameUri);
                CheckUri(owner, "textures.emptySlotUri", tx.EmptySlotUri);
                CheckUri(owner, "textures.cardFrameUri", tx.CardFrameUri);
                CheckUri(owner, "textures.cardHoverFrameUri", tx.CardHoverFrameUri);
                CheckUri(owner, "textures.cardSelectedFrameUri", tx.CardSelectedFrameUri);
                CheckUri(owner, "textures.progressVeilUri", tx.ProgressVeilUri);
                CheckUri(owner, "textures.cursorSellUri", tx.CursorSellUri);
                CheckUri(owner, "textures.cursorPowerUri", tx.CursorPowerUri);
                CheckUri(owner, "textures.cursorRepairUri", tx.CursorRepairUri);
                CheckUri(owner, "textures.factionEmblemUri", tx.FactionEmblemUri);
                CheckUri(owner, "textures.collapseIconUri", tx.CollapseIconUri);
                CheckUri(owner, "textures.collapseIconOnUri", tx.CollapseIconOnUri);
                if (tx.CategoryIconUris != null) foreach (var kv in tx.CategoryIconUris) CheckUri(owner, $"textures.categoryIconUris.{kv.Key}", kv.Value);
                if (tx.CategoryIconOnUris != null) foreach (var kv in tx.CategoryIconOnUris) CheckUri(owner, $"textures.categoryIconOnUris.{kv.Key}", kv.Value);
                if (tx.ToolIconUris != null) foreach (var kv in tx.ToolIconUris) CheckUri(owner, $"textures.toolIconUris.{kv.Key}", kv.Value);
                if (tx.SkillIconUris != null) foreach (var kv in tx.SkillIconUris) CheckUri(owner, $"textures.skillIconUris.{kv.Key}", kv.Value);
                if (tx.AuxButtonUris != null) foreach (var kv in tx.AuxButtonUris) CheckUri(owner, $"textures.auxButtonUris.{kv.Key}", kv.Value);
            }
        }
    }
}
