using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cnc.Core;
using Cnc.Rendering;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Cnc.Tests.EditMode
{
    public sealed class PackAndMergerTests
    {
        private string _tempRoot;

        [SetUp]
        public void SetUp()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "cnc_pack_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }

        [Test]
        public void CrossPackOverlay_And_ExtendsDeepMerge_WorkWithMergeBy()
        {
            WriteFile("00_base/pack.json", @"{ ""schemaVersion"": 1, ""id"": ""base"", ""priority"": 0 }");
            WriteFile("10_hd/pack.json", @"{ ""schemaVersion"": 1, ""id"": ""hd"", ""priority"": 10 }");

            WriteFile("00_base/styles/base_style.style.json", @"{
              ""schemaVersion"": 1,
              ""id"": ""base_style"",
              ""displayName"": ""Base Style"",
              ""lighting"": { ""sunIntensity"": 2.0, ""sunAzimuthDeg"": 40.0 },
              ""readability"": { ""terrainSaturationMul"": 0.85, ""unitSaturationMul"": 1.05 }
            }");

            WriteFile("00_base/styles/snow_bright.style.json", @"{
              ""schemaVersion"": 1,
              ""id"": ""snow_bright"",
              ""extends"": ""base_style"",
              ""displayName"": ""Snow Bright"",
              ""lighting"": { ""sunIntensity"": 2.5 }
            }");

            // Higher priority pack patches only one nested scalar on snow_bright.
            WriteFile("10_hd/styles/snow_bright.style.json", @"{
              ""schemaVersion"": 1,
              ""id"": ""snow_bright"",
              ""readability"": { ""terrainSaturationMul"": 0.90 }
            }");

            // Verify $mergeBy keyed array patching on biome terrainLayers.
            WriteFile("00_base/biomes/test_biome.biome.json", @"{
              ""schemaVersion"": 1,
              ""id"": ""test_biome"",
              ""defaultStyleId"": ""snow_bright"",
              ""terrainLayers"": [
                { ""channel"": ""R"", ""materialId"": ""mat_old_snow"" },
                { ""channel"": ""G"", ""materialId"": ""mat_grass"" }
              ]
            }");

            WriteFile("10_hd/biomes/test_biome.biome.json", @"{
              ""schemaVersion"": 1,
              ""id"": ""test_biome"",
              ""terrainLayers"": {
                ""$mergeBy"": ""channel"",
                ""$items"": [
                  { ""channel"": ""R"", ""materialId"": ""mat_hd_snow"" },
                  { ""channel"": ""B"", ""materialId"": ""mat_gravel"" }
                ]
              }
            }");

            WriteFile("00_base/materials/mat_hd_snow.mat.json", @"{ ""schemaVersion"": 1, ""id"": ""mat_hd_snow"" }");
            WriteFile("00_base/materials/mat_grass.mat.json", @"{ ""schemaVersion"": 1, ""id"": ""mat_grass"" }");
            WriteFile("00_base/materials/mat_gravel.mat.json", @"{ ""schemaVersion"": 1, ""id"": ""mat_gravel"" }");

            var sink = new DiagnosticSink();
            var fs = new PackFileSystem(_tempRoot, sink);
            var db = ContentDatabase.Load(fs, sink);

            Assert.IsFalse(sink.HasErrors, string.Join("\n", sink.Snapshot()));
            Assert.IsTrue(db.Styles.TryGetHandle("snow_bright", out var handle));
            var style = db.Styles[handle];
            Assert.AreEqual(2.5f, style.Lighting.SunIntensity, 1e-4f);
            Assert.AreEqual(40.0f, style.Lighting.SunAzimuthDeg, 1e-4f);
            Assert.AreEqual(0.90f, style.Readability.TerrainSaturationMul, 1e-4f);
            Assert.AreEqual(1.05f, style.Readability.UnitSaturationMul, 1e-4f);

            Assert.IsTrue(db.Biomes.TryGetById("test_biome", out var biome));
            Assert.AreEqual(3, biome.TerrainLayers.Count);
            Assert.AreEqual("mat_hd_snow", biome.TerrainLayers[0].MaterialId);
            Assert.AreEqual("mat_grass", biome.TerrainLayers[1].MaterialId);
            Assert.AreEqual("mat_gravel", biome.TerrainLayers[2].MaterialId);
        }

        [Test]
        public void CircularInheritance_IsRejectedWithStructuredErrorCode()
        {
            var layered = new Dictionary<string, List<(string, JObject)>>
            {
                ["a"] = new List<(string, JObject)> { ("a.json", JObject.Parse(@"{""schemaVersion"":1,""id"":""a"",""extends"":""b""}")) },
                ["b"] = new List<(string, JObject)> { ("b.json", JObject.Parse(@"{""schemaVersion"":1,""id"":""b"",""extends"":""a""}")) }
            };

            var sink = new DiagnosticSink();
            var resolved = JObjectDeepMerger.ResolveAll(layered, sink);

            Assert.IsTrue(sink.HasErrors);
            Assert.IsTrue(sink.Snapshot().Any(d => d.Code == CncErrorCodes.InheritanceCycle));
            Assert.AreEqual(0, resolved.Count);
        }

        [Test]
        public void SchemaValidator_FlagsUnknownMisspelledField_AndRejectsInvalidVersion()
        {
            var sink = new DiagnosticSink();
            var typoDoc = JObject.Parse(@"{
              ""schemaVersion"": 1,
              ""id"": ""mat_typo"",
              ""pbr"": { ""roughnessRamp"": [0.2, 0.8] }
            }");

            var mat = SchemaValidator.ValidateAndDeserialize<MaterialSpec>(typoDoc, "mat_typo.mat.json", sink);
            Assert.IsNotNull(mat);
            Assert.IsTrue(sink.Snapshot().Any(d => d.Code == CncErrorCodes.UnknownJsonField && d.Message.Contains("roughnessRamp")));

            var badVerSink = new DiagnosticSink();
            var badVerDoc = JObject.Parse(@"{ ""schemaVersion"": 99, ""id"": ""future_mat"" }");
            var rejected = SchemaValidator.ValidateAndDeserialize<MaterialSpec>(badVerDoc, "future.mat.json", badVerSink);
            Assert.IsNull(rejected);
            Assert.IsTrue(badVerSink.Snapshot().Any(d => d.Code == CncErrorCodes.SchemaVersionInvalid));
        }

        [Test]
        public void DisposableScope_ReleasesInLifoOrder_AndDestroysUnityObjectsSafelyInEditMode()
        {
            var order = new List<int>();
            Texture2D tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var scope = new DisposableScope("TestMapScope");
            scope.Register(() => order.Add(1));
            scope.Track(tex, UnityObjectReleaser.Release);
            var child = scope.CreateChild("Child");
            child.Register(() => order.Add(2));

            scope.Dispose();
            scope.Dispose(); // Idempotent

            Assert.IsTrue(scope.IsDisposed);
            Assert.IsTrue(child.IsDisposed);
            Assert.IsTrue(tex == null, "Texture2D should be destroyed cleanly in EditMode without error.");
            CollectionAssert.AreEqual(new[] { 2, 1 }, order);
        }

        [Test]
        public void HotReloadBus_ClassifiesAndDeliversCoalescedBatchOnMainThread()
        {
            using var bus = new HotReloadBus(_tempRoot, debounceMs: 10);
            bus.NotifyPathChanged(Path.Combine(_tempRoot, "00_base", "styles", "modern.style.json"));
            bus.NotifyPathChanged(Path.Combine(_tempRoot, "00_base", "styles", "modern.style.json"));
            bus.NotifyPathChanged(Path.Combine(_tempRoot, "00_base", "materials", "snow.mat.json"));
            bus.NotifyPathChanged(Path.Combine(_tempRoot, "00_base", "ui", "ui_empire_lacquer.uitheme.json"));
            bus.FlushPendingNow();

            var batches = new List<HotReloadBatch>();
            int count = bus.DrainOnMainThread(b => batches.Add(b));

            Assert.AreEqual(1, count);
            Assert.AreEqual(3, batches[0].Changes.Count);
            Assert.IsTrue(batches[0].HasCategory(HotReloadCategory.Style));
            Assert.IsTrue(batches[0].HasCategory(HotReloadCategory.Material));
            Assert.IsTrue(batches[0].HasCategory(HotReloadCategory.UiTheme));
        }

        [Test]
        public void StyleLightingSpec_ComputeNormalizedSunIntensity_KeepsHorizontalIrradianceConstantAcrossSunAngles()
        {
            float[] elevations = { 28f, 37f, 48f, 62f };
            double expectedHorizontal = 1.72 * Math.Sin(StyleLightingSpec.ReferenceSunElevationDeg * Math.PI / 180.0);

            foreach (float elev in elevations)
            {
                var normalizedSpec = new StyleLightingSpec
                {
                    SunElevationDeg = elev,
                    SunIntensity = 1.72f,
                    NormalizeGroundIrradiance = true
                };
                float intensity = normalizedSpec.ComputeNormalizedSunIntensity();
                double actualHorizontal = intensity * Math.Sin(elev * Math.PI / 180.0);
                Assert.AreEqual(expectedHorizontal, actualHorizontal, 1e-4, $"Horizontal irradiance drifted at sunElevation={elev}");

                var rawSpec = new StyleLightingSpec
                {
                    SunElevationDeg = elev,
                    SunIntensity = 1.72f,
                    NormalizeGroundIrradiance = false
                };
                Assert.AreEqual(1.72f, rawSpec.ComputeNormalizedSunIntensity(), 1e-6f);
            }
        }

        [Test]
        public void MaterialPbrSpec_ComputeCalibratedLinearTint_NormalizesDarkTextureToTargetAlbedo()
        {
            var darkMean = new Float3(0.24f, 0.19f, 0.15f);
            var target = new Float3(0.76f, 0.58f, 0.21f);
            var gain = MaterialPbrSpec.ComputeCalibratedLinearTint(target, new Float3(1f, 1f, 1f), darkMean);

            Assert.AreEqual(target.X, gain.X * darkMean.X, 1e-4f);
            Assert.AreEqual(target.Y, gain.Y * darkMean.Y, 1e-4f);
            Assert.AreEqual(target.Z, gain.Z * darkMean.Z, 1e-4f);

            var clampedHigh = MaterialPbrSpec.ComputeCalibratedLinearTint(
                new Float3(1f, 1f, 1f), new Float3(1f, 1f, 1f), new Float3(0.01f, 0.01f, 0.01f));
            Assert.AreEqual(4.0f, clampedHigh.X, 1e-5f);

            var clampedLow = MaterialPbrSpec.ComputeCalibratedLinearTint(
                new Float3(0.01f, 0.01f, 0.01f), new Float3(1f, 1f, 1f), new Float3(1f, 1f, 1f));
            Assert.AreEqual(0.10f, clampedLow.X, 1e-5f);
        }

        private void WriteFile(string relativePath, string content)
        {
            string full = Path.Combine(_tempRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, content);
        }
    }
}
