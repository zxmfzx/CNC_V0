using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.Rendering;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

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
    }
}
