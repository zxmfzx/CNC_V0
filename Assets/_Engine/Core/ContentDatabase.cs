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
            DiagnosticSink diagnostics = null,
            ISchemaMigrator migrator = null)
        {
            if (fileSystem == null)
            {
                throw new ArgumentNullException(nameof(fileSystem));
            }

            var globalRulesReg = LoadRegistry<GlobalRulesSpec>(fileSystem, "configs", "global_rules*.json", diagnostics, migrator);
            var houseColorReg = LoadRegistry<HouseColorPaletteSpec>(fileSystem, "palettes", "house_colors*.json", diagnostics, migrator);
            var factions = LoadRegistry<FactionSpec>(fileSystem, "factions", "*.faction.json", diagnostics, migrator);
            var uiThemes = LoadRegistry<UiThemeSpec>(fileSystem, "ui", "*.uitheme.json", diagnostics, migrator);
            var styles = LoadRegistry<StyleSpec>(fileSystem, "styles", "*.style.json", diagnostics, migrator);
            var materials = LoadRegistry<MaterialSpec>(fileSystem, "materials", "*.mat.json", diagnostics, migrator);
            var models = LoadRegistry<ModelSpec>(fileSystem, "models", "*.model.json", diagnostics, migrator);
            var fx = LoadRegistry<FxSpec>(fileSystem, "fx", "*.fx.json", diagnostics, migrator);
            var audio = LoadRegistry<AudioSpec>(fileSystem, "audio", "*.audio.json", diagnostics, migrator);
            var biomes = LoadRegistry<BiomeSpec>(fileSystem, "biomes", "*.biome.json", diagnostics, migrator);
            var weapons = LoadRegistry<WeaponSpec>(fileSystem, "weapons", "*.weapon.json", diagnostics, migrator);
            var entities = LoadRegistry<EntitySpec>(fileSystem, "entities", "*.entity.json", diagnostics, migrator);

            var globalRules = globalRulesReg.Count > 0 ? globalRulesReg[0] : new GlobalRulesSpec();
            var houseColors = houseColorReg.Count > 0 ? houseColorReg[0] : new HouseColorPaletteSpec();

            var db = new ContentDatabase(
                fileSystem, globalRules, houseColors,
                factions, uiThemes, styles, materials, models, fx, audio, biomes, weapons, entities);

            db.ValidateCrossReferences(diagnostics);
            return db;
        }

        private static FrozenRegistry<T> LoadRegistry<T>(
            PackFileSystem fs,
            string subDir,
            string pattern,
            DiagnosticSink diagnostics,
            ISchemaMigrator migrator) where T : class, IIdentifiableSpec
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

                var spec = SchemaValidator.ValidateAndDeserialize<T>(kvp.Value, source, diagnostics, migrator);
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

            for (int i = 0; i < Models.Count; i++)
            {
                var model = Models[i];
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
            }

            for (int i = 0; i < Entities.Count; i++)
            {
                var ent = Entities[i];
                if (!string.IsNullOrEmpty(ent.ModelId) && !Models.ContainsId(ent.ModelId))
                {
                    diagnostics.Warning(
                        CncErrorCodes.CrossReferenceMissing,
                        $"entity:{ent.Id}",
                        $"modelId references missing model '{ent.ModelId}'.");
                }

                if (ent.WeaponIds != null)
                {
                    for (int w = 0; w < ent.WeaponIds.Count; w++)
                    {
                        if (!Weapons.ContainsId(ent.WeaponIds[w]))
                        {
                            diagnostics.Warning(
                                CncErrorCodes.CrossReferenceMissing,
                                $"entity:{ent.Id}",
                                $"weaponIds[{w}] references missing weapon '{ent.WeaponIds[w]}'.");
                        }
                    }
                }
            }
        }
    }
}
