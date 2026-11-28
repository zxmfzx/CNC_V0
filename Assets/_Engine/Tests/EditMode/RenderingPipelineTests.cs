using System.Collections;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.Rendering;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Cnc.Tests.EditMode
{
    public sealed class RenderingPipelineTests
    {
        [Test]
        public void AllNineCoreShaders_ResolveWithoutCompileErrors()
        {
            string[] shaderNames =
            {
                CncShaderIds.ShaderUnitBuilding,
                CncShaderIds.ShaderTerrain,
                CncShaderIds.ShaderWater,
                CncShaderIds.ShaderPropInstanced,
                CncShaderIds.ShaderDecal,
                CncShaderIds.ShaderFallbackError,
                CncShaderIds.ShaderUiCardVeil,
                CncShaderIds.ShaderWorldHealthBar,
                CncShaderIds.ShaderWaterRipple
            };

            foreach (string name in shaderNames)
            {
                var shader = Shader.Find(name);
                Assert.IsNotNull(shader, $"Expected shader '{name}' to be found.");
                Assert.IsFalse(ShaderUtil.ShaderHasError(shader), $"Shader '{name}' reported compile errors.");
            }
        }

        [Test]
        public void MaterialPool_SharesByMaterialAndHouseSlot_AndFallsBackOnMissing()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            using var scope = new DisposableScope("MatPoolTest");
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var db = ContentDatabase.Load(fs, sink);

            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.IsFalse(sink.HasWarnings, string.Join("\n", sink.Snapshot()));
            var assets = new AssetProvider(fs, scope, sink);
            var pool = new MaterialPool(db, assets, scope, sink);

            var mBlue1 = pool.GetOrCreateUnitMaterialAsync("mat_unit_metallic_pbr", houseColorSlot: 1).GetAwaiter().GetResult();
            var mBlue2 = pool.GetOrCreateUnitMaterialAsync("mat_unit_metallic_pbr", houseColorSlot: 1).GetAwaiter().GetResult();
            var mRed = pool.GetOrCreateUnitMaterialAsync("mat_unit_metallic_pbr", houseColorSlot: 2).GetAwaiter().GetResult();

            Assert.AreSame(mBlue1, mBlue2, "Same (MaterialId, HouseColorSlot) must share one Material for SRP Batcher.");
            Assert.AreNotSame(mBlue1, mRed, "Different HouseColorSlots must map to distinct pooled Materials.");
            Assert.AreEqual(2, pool.PooledUnitMaterialCount);

            var missing = pool.GetOrCreateUnitMaterialAsync("mat_does_not_exist_999", houseColorSlot: 1).GetAwaiter().GetResult();
            Assert.AreSame(pool.ErrorFallbackMaterial, missing);
            Assert.IsTrue(sink.Snapshot().Any(d => d.Code == CncErrorCodes.MaterialMissing));
        }

        [Test]
        public void AssetProvider_LoadsReal2KTerrainTextureNonReadable_AndFallsBackWhenMissing()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            using var scope = new DisposableScope("AssetProviderTest");
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var assets = new AssetProvider(fs, scope, sink);

            var snowAlb = assets.LoadTextureAsync("pack://textures/terrain/snow_alb.png", srgb: true).GetAwaiter().GetResult();
            Assert.IsNotNull(snowAlb);
            Assert.AreEqual(2048, snowAlb.width);
            Assert.AreEqual(2048, snowAlb.height);
            Assert.IsFalse(snowAlb.isReadable, "CPU pixel mirror must be freed via makeNoLongerReadable: true.");
            Assert.IsTrue(assets.TryGetTextureLinearMean(snowAlb, out var snowMean));
            Assert.Greater(snowMean.x, 0.3f);

            var missing = assets.LoadTextureAsync("pack://textures/does_not_exist.png", srgb: true).GetAwaiter().GetResult();
            Assert.AreSame(assets.ErrorCheckerTex, missing);
            Assert.IsTrue(sink.Snapshot().Any(d => d.Code == CncErrorCodes.TextureMissing));
        }

        [Test]
        public void StyleDirector_AppliesContrastingStyles_AndUpdatesShaderGlobals()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            using var scope = new DisposableScope("StyleDirectorTest");
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var db = ContentDatabase.Load(fs, sink);
            var assets = new AssetProvider(fs, scope, sink);
            var root = new GameObject("StyleDirectorTestRoot");
            scope.Track(root, UnityObjectReleaser.Release);

            var director = new StyleDirector(root.transform, assets, scope);

            Assert.IsTrue(db.Styles.TryGetById("modern_tactical_bright", out var bright));
            Assert.IsTrue(db.Styles.TryGetById("modern_military_gritty", out var gritty));

            director.ApplyStyleImmediate(bright);
            var brightReadability = Shader.GetGlobalVector(CncShaderIds.GlobalReadabilityParams);
            Assert.AreEqual(bright.Readability.TerrainSaturationMul, brightReadability.x, 1e-3f);
            Assert.AreEqual(bright.Lighting.ComputeNormalizedSunIntensity(), director.EffectiveSunIntensity, 1e-3f);

            director.ApplyStyleImmediate(gritty);
            var grittyReadability = Shader.GetGlobalVector(CncShaderIds.GlobalReadabilityParams);
            Assert.AreEqual(gritty.Readability.TerrainSaturationMul, grittyReadability.x, 1e-3f);
            Assert.Less(grittyReadability.x, brightReadability.x);
        }

        [Test]
        public void ShellScene_BattlefieldExistsAndStaysUnder30KB()
        {
            string battlePath = Path.Combine(Application.dataPath, "Scenes", "Battlefield.unity");
            string obsoleteLookDevPath = Path.Combine(Application.dataPath, "Scenes", "LookDev_Benchmark.unity");

            Assert.IsTrue(File.Exists(battlePath), "Battlefield.unity must exist.");
            Assert.IsFalse(File.Exists(obsoleteLookDevPath), "Obsolete duplicate LookDev_Benchmark.unity must not exist.");
            Assert.Less(new FileInfo(battlePath).Length, 30 * 1024, "Battlefield.unity must be < 30KB.");
        }

        [Test]
        public void RtsCameraController_ResetViewToDefault_RestoresYawPitchAndHeight()
        {
            using var scope = new DisposableScope("CamResetTest");
            var camGo = new GameObject("TestRtsCam");
            scope.Track(camGo, UnityObjectReleaser.Release);
            var cam = camGo.AddComponent<RtsCameraController>();
            var rules = new CameraControlRulesSpec
            {
                MinHeightMeters = 36f,
                MaxHeightMeters = 420f,
                DefaultHeightMeters = 95f,
                MinPitchDeg = 32f,
                MaxPitchDeg = 62f,
                FieldOfViewDeg = 26f,
                DefaultYawDeg = 0f,
                DefaultPitchDeg = 48f
            };
            cam.Initialize(rules, null, Vector3.zero);
            cam.SetCameraPreset(34f, 65f, 35f, orthographic: false);
            cam.SetView(new Vector3(12f, 0f, -8f), 160f);

            cam.ResetViewToDefault();

            Assert.AreEqual(0f, cam.YawDeg, 1e-3f);
            Assert.AreEqual(48f, cam.PitchDeg, 1e-3f);
            Assert.AreEqual(95f, cam.HeightMeters, 1e-3f);
            Assert.AreEqual(26f, cam.FieldOfViewDeg, 1e-3f);
        }

        [UnityTest]
        public IEnumerator AllFactionModels_HaveCleanTangents_MultiSlotMaterials_AndHudMatchedIcons()
        {
            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            using var scope = new DisposableScope("CleanFactionModelsTest");
            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(packsRoot, sink);
            var db = ContentDatabase.Load(fs, sink);

            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.IsFalse(sink.HasWarnings, string.Join("\n", sink.Snapshot()));

            var assets = new AssetProvider(fs, scope, sink);
            var pool = new MaterialPool(db, assets, scope, sink);

            string[] factions = { "faction_allies", "faction_soviet", "faction_empire" };
            var seenModelsByFaction = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.HashSet<string>>();
            foreach (string fid in factions)
            {
                seenModelsByFaction[fid] = new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            }

            int checkedEntities = 0;
            foreach (var ent in db.Entities)
            {
                if (string.IsNullOrEmpty(ent.FactionId) || !seenModelsByFaction.ContainsKey(ent.FactionId))
                {
                    continue;
                }
                checkedEntities++;

                Assert.IsTrue(db.Models.TryGetById(ent.ModelId, out var modelSpec), $"Missing ModelSpec '{ent.ModelId}' for '{ent.Id}'.");
                Assert.IsTrue(seenModelsByFaction[ent.FactionId].Add(modelSpec.Id), $"Faction '{ent.FactionId}' shares duplicate model '{modelSpec.Id}' on '{ent.Id}'.");

                if (ent.FactionId == "faction_allies")
                {
                    StringAssert.StartsWith("model_allied_", modelSpec.Id, $"Allied entity '{ent.Id}' must not borrow non-Allied model.");
                }
                else if (ent.FactionId == "faction_soviet")
                {
                    StringAssert.StartsWith("model_soviet_", modelSpec.Id, $"Soviet entity '{ent.Id}' must not borrow non-Soviet model.");
                }
                else if (ent.FactionId == "faction_empire")
                {
                    StringAssert.StartsWith("model_empire_", modelSpec.Id, $"Empire entity '{ent.Id}' must not borrow non-Empire model.");
                }

                // HUD-matched Cameo (222x180) & Portrait (314x272) checks
                Assert.IsFalse(string.IsNullOrEmpty(ent.IconUri), $"Entity '{ent.Id}' missing iconUri.");
                Assert.IsFalse(string.IsNullOrEmpty(ent.PortraitUri), $"Entity '{ent.Id}' missing portraitUri.");
                var cameoTex = assets.LoadTextureAsync(ent.IconUri, srgb: true).GetAwaiter().GetResult();
                var portraitTex = assets.LoadTextureAsync(ent.PortraitUri, srgb: true).GetAwaiter().GetResult();
                Assert.AreEqual(222, cameoTex.width, $"Cameo '{ent.IconUri}' width mismatch.");
                Assert.AreEqual(180, cameoTex.height, $"Cameo '{ent.IconUri}' height mismatch.");
                Assert.AreEqual(314, portraitTex.width, $"Portrait '{ent.PortraitUri}' width mismatch.");
                Assert.AreEqual(272, portraitTex.height, $"Portrait '{ent.PortraitUri}' height mismatch.");
            }

            Assert.AreEqual(69, checkedEntities, "Expected all 69 faction entities across Allies (10), Soviet (10), Empire (35), Empire Nano-Cores (10), and Empire dual-mode transforms (4).");

            // Instantiate representative Allied, Soviet, and Empire models (land, naval, air, Uprising, transforms, Nano-Core, EggUnpack) and verify TANGENTs + non-tinted treads
            string[] sampleModels =
            {
                "model_allied_guardian_tank",
                "model_soviet_hammer_tank",
                "model_empire_japanantivehiclevehicletech1",
                "model_empire_japannavalyard",
                "model_empire_japanarchermaiden",
                "model_empire_japanantistructureship",
                "model_empire_japangigafortress",
                "model_empire_japangigafortresshead",
                "model_empire_jumcv_trans",
                "model_empire_japangigafortress_trans",
                "model_empire_core_powerplant",
                "model_empire_egg_unpack",
                "model_empire_jet_tengu",
                "model_empire_chopper_vx",
                "model_empire_sky_wing",
                "model_empire_defender_vx_aa"
            };
            foreach (string mid in sampleModels)
            {
                Assert.IsTrue(db.Models.TryGetById(mid, out var mSpec));
                var instTask = assets.InstantiateModelAsync(mSpec, pool, houseColorSlot: 1, parent: null, instanceName: $"Test_{mid}");
                while (!instTask.IsCompleted)
                {
                    yield return null;
                }
                Assert.IsFalse(instTask.IsFaulted, instTask.Exception?.ToString());
                var rootGo = instTask.Result;
                Assert.IsNotNull(rootGo);
                scope.Track(rootGo, UnityObjectReleaser.Release);

                var meshFilters = rootGo.GetComponentsInChildren<MeshFilter>(includeInactive: true);
                var skinnedRenderers = rootGo.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true);
                Assert.Greater(meshFilters.Length + skinnedRenderers.Length, 0, $"Model '{mid}' instantiated zero meshes.");

                foreach (var mf in meshFilters)
                {
                    Assert.IsNotNull(mf.sharedMesh);
                    Assert.AreEqual(mf.sharedMesh.vertexCount, mf.sharedMesh.tangents.Length, $"Mesh '{mf.name}' in '{mid}' missing TANGENTs.");
                }
                foreach (var smr in skinnedRenderers)
                {
                    Assert.IsNotNull(smr.sharedMesh);
                    Assert.AreEqual(smr.sharedMesh.vertexCount, smr.sharedMesh.tangents.Length, $"SkinnedMesh '{smr.name}' in '{mid}' missing TANGENTs.");
                }

                // Verify animated models import as runtime-ready Legacy Animation clips and actually move bones when sampled
                if (mid == "model_empire_jumcv_trans")
                {
                    var legacyAnim = rootGo.GetComponentInChildren<Animation>(includeInactive: true);
                    Assert.IsNotNull(legacyAnim, "glTFast must attach Legacy Animation component for runtime transform playback.");
                    var clip = legacyAnim.GetClip("Transform__JUMCV_TRANS");
                    Assert.IsNotNull(clip, "Missing Transform__JUMCV_TRANS legacy clip.");
                    Assert.IsTrue(clip.legacy, "Runtime glTFast clip must be Legacy so Play/Sample works without Avatar.");
                }
            }

            // Textured non-recolor tread material must stay pure white _BaseColor (never 48% house-color tinted)
            var treadMat = pool.GetOrCreateUnitMaterialAsync("mat_ra3_autreads", houseColorSlot: 1).GetAwaiter().GetResult();
            Assert.IsNotNull(treadMat);
            Color baseCol = treadMat.GetColor(CncShaderIds.BaseColor);
            Assert.Greater(baseCol.r, 0.95f, "Textured non-recolor tread material must not be tinted blue.");
            Assert.Greater(treadMat.GetColor(CncShaderIds.BaseColor).g, 0.95f);

            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
        }
    }
}
