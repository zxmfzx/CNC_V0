using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Cnc.Core;
using GLTFast;
using KtxUnity;
using Unity.Collections;
using UnityEngine;

namespace Cnc.Rendering
{
    public enum TextureFallbackKind
    {
        ErrorChecker = 0,
        White = 1,
        Black = 2,
        FlatNormal = 3,
        DefaultOrm = 4,
        MidGray = 5
    }

    /// <summary>
    /// Stateless external asset loader for KTX2 (GPU-compressed BC7/BC5 transcode), linear/sRGB controlled PNGs
    /// (with makeNoLongerReadable: true to release CPU mirrors), and glTFast .glb prototype caching.
    /// Every dynamic resource is owned by a DisposableScope to guarantee zero GPU memory leaks.
    /// Missing or corrupt files always fall back to visible checker placeholders with structured error codes.
    /// </summary>
    public sealed class AssetProvider : IDisposable
    {
        private readonly PackFileSystem _fs;
        private readonly DiagnosticSink _diagnostics;
        private readonly DisposableScope _scope;
        private readonly Dictionary<(string Uri, bool Srgb), Texture2D> _textureCache =
            new Dictionary<(string, bool), Texture2D>();
        private readonly Dictionary<string, GltfImport> _gltfPrototypeCache =
            new Dictionary<string, GltfImport>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Font> _fontCache =
            new Dictionary<string, Font>(StringComparer.OrdinalIgnoreCase);

        public Texture2D WhiteTex { get; }
        public Texture2D BlackTex { get; }
        public Texture2D FlatNormalTex { get; }
        public Texture2D DefaultOrmTex { get; }
        public Texture2D MidGrayTex { get; }
        public Texture2D ErrorCheckerTex { get; }
        public Texture2D DefaultCloudTex { get; }

        public AssetProvider(PackFileSystem fileSystem, DisposableScope scope, DiagnosticSink diagnostics = null)
        {
            _fs = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            _scope = scope ?? throw new ArgumentNullException(nameof(scope));
            _diagnostics = diagnostics;

            WhiteTex = CreateSolidTexture(new Color32(255, 255, 255, 255), linear: false, "Cnc_DefaultWhite");
            BlackTex = CreateSolidTexture(new Color32(0, 0, 0, 255), linear: true, "Cnc_DefaultBlack");
            FlatNormalTex = CreateSolidTexture(new Color32(128, 128, 255, 255), linear: true, "Cnc_DefaultNormal");
            DefaultOrmTex = CreateSolidTexture(new Color32(255, 165, 0, 255), linear: true, "Cnc_DefaultOrm");
            MidGrayTex = CreateSolidTexture(new Color32(128, 128, 128, 255), linear: true, "Cnc_DefaultMidGray");
            ErrorCheckerTex = CreateErrorCheckerTexture("Cnc_ErrorChecker");
            DefaultCloudTex = CreateSoftCloudTexture("Cnc_DefaultCloud");
        }

        public Font TryLoadFont(string packUri)
        {
            if (string.IsNullOrWhiteSpace(packUri)) return null;
            string key = PackFileSystem.NormalizeRelativePath(packUri).ToLowerInvariant();
            if (_fontCache.TryGetValue(key, out var cached)) return cached;
            if (!_fs.TryResolvePhysicalPath(packUri, out string physicalPath)) return null;
            try
            {
                var font = new Font(physicalPath);
                _scope.Track(font, UnityObjectReleaser.Release);
                _fontCache[key] = font;
                return font;
            }
            catch
            {
                return null;
            }
        }

        public Texture2D GetFallbackTexture(TextureFallbackKind kind)
        {
            return kind switch
            {
                TextureFallbackKind.White => WhiteTex,
                TextureFallbackKind.Black => BlackTex,
                TextureFallbackKind.FlatNormal => FlatNormalTex,
                TextureFallbackKind.DefaultOrm => DefaultOrmTex,
                TextureFallbackKind.MidGray => MidGrayTex,
                _ => ErrorCheckerTex
            };
        }

        public async Task<Texture2D> LoadTextureAsync(
            string packUri,
            bool srgb,
            TextureFallbackKind fallbackKind = TextureFallbackKind.ErrorChecker)
        {
            if (string.IsNullOrWhiteSpace(packUri))
            {
                return GetFallbackTexture(fallbackKind);
            }

            string normalized = PackFileSystem.NormalizeRelativePath(packUri);
            var key = (normalized.ToLowerInvariant(), srgb);
            if (_textureCache.TryGetValue(key, out var cached) && cached != null)
            {
                return cached;
            }

            if (!_fs.TryResolvePhysicalPath(packUri, out string physicalPath))
            {
                _diagnostics?.Error(
                    CncErrorCodes.TextureMissing,
                    packUri,
                    $"Texture URI '{packUri}' could not be resolved in any mounted ContentPack. Falling back to {fallbackKind}.");
                return GetFallbackTexture(fallbackKind);
            }

            try
            {
                Texture2D loaded;
                if (physicalPath.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase))
                {
                    loaded = await LoadKtx2Async(physicalPath, srgb);
                }
                else
                {
                    loaded = LoadStandardImage(physicalPath, srgb);
                }

                if (loaded == null)
                {
                    _diagnostics?.Error(
                        CncErrorCodes.TextureMissing,
                        physicalPath,
                        "Decoded texture was null. Using fallback texture.");
                    return GetFallbackTexture(fallbackKind);
                }

                loaded.name = Path.GetFileName(physicalPath);
                loaded.wrapMode = TextureWrapMode.Repeat;
                loaded.filterMode = FilterMode.Trilinear;
                loaded.anisoLevel = 8;

                _scope.Track(loaded, UnityObjectReleaser.Release);
                _textureCache[key] = loaded;
                return loaded;
            }
            catch (Exception ex)
            {
                _diagnostics?.Error(
                    CncErrorCodes.TextureMissing,
                    physicalPath,
                    $"Failed to load texture '{packUri}': {ex.Message}");
                return GetFallbackTexture(fallbackKind);
            }
        }

        public async Task<GameObject> InstantiateModelAsync(
            ModelSpec spec,
            MaterialPool materialPool,
            int houseColorSlot,
            Transform parent,
            string instanceName = null)
        {
            string goName = string.IsNullOrEmpty(instanceName) ? (spec?.Id ?? "MissingModel") : instanceName;
            var root = new GameObject(goName);
            if (parent != null)
            {
                root.transform.SetParent(parent, worldPositionStays: false);
            }

            if (spec == null || string.IsNullOrWhiteSpace(spec.MeshUri))
            {
                _diagnostics?.Error(CncErrorCodes.MeshMissing, goName, "ModelSpec or meshUri is empty. Creating fallback placeholder.");
                AttachFallbackPlaceholder(root.transform, materialPool);
                return root;
            }

            string normalizedUri = PackFileSystem.NormalizeRelativePath(spec.MeshUri);
            if (!_gltfPrototypeCache.TryGetValue(normalizedUri, out var gltf))
            {
                if (!_fs.TryResolvePhysicalPath(spec.MeshUri, out string physicalPath))
                {
                    _diagnostics?.Error(
                        CncErrorCodes.MeshMissing,
                        spec.MeshUri,
                        $"Model mesh '{spec.MeshUri}' not found in ContentPacks. Using checker placeholder.");
                    AttachFallbackPlaceholder(root.transform, materialPool);
                    return root;
                }

                try
                {
                    byte[] bytes = PackFileSystem.ReadBytesShared(physicalPath);
                    gltf = new GltfImport();
                    bool ok = await gltf.Load(bytes, new Uri(physicalPath));
                    if (_scope.IsDisposed || root == null)
                    {
                        gltf.Dispose();
                        if (root != null) UnityObjectReleaser.Release(root);
                        return null;
                    }
                    if (!ok)
                    {
                        gltf.Dispose();
                        _diagnostics?.Error(CncErrorCodes.MeshMissing, physicalPath, "glTFast failed to load GLB binary.");
                        AttachFallbackPlaceholder(root.transform, materialPool);
                        return root;
                    }

                    _scope.Track(gltf);
                    _gltfPrototypeCache[normalizedUri] = gltf;
                }
                catch (Exception ex)
                {
                    _diagnostics?.Error(CncErrorCodes.MeshMissing, physicalPath, $"Exception loading GLB: {ex.Message}");
                    AttachFallbackPlaceholder(root.transform, materialPool);
                    return root;
                }
            }

            var meshPivot = new GameObject("VisualRoot");
            meshPivot.transform.SetParent(root.transform, worldPositionStays: false);

            bool instantiated = await gltf.InstantiateMainSceneAsync(meshPivot.transform);
            if (_scope.IsDisposed || root == null)
            {
                if (root != null) UnityObjectReleaser.Release(root);
                return null;
            }
            if (!instantiated)
            {
                _diagnostics?.Error(CncErrorCodes.MeshMissing, spec.MeshUri, "glTFast InstantiateMainSceneAsync returned false.");
                AttachFallbackPlaceholder(root.transform, materialPool);
                return root;
            }

            // Apply pure visual transform calibration from model.json.
            if (spec.Transform != null)
            {
                float s = spec.Transform.UniformScale > 1e-4f ? spec.Transform.UniformScale : 1f;
                meshPivot.transform.localScale = Vector3.one * s;
                meshPivot.transform.localRotation = Quaternion.Euler(0f, spec.Transform.YawOffsetDeg, 0f);
                if (spec.Transform.PivotOffset != null && spec.Transform.PivotOffset.Length >= 3)
                {
                    meshPivot.transform.localPosition = new Vector3(
                        spec.Transform.PivotOffset[0],
                        spec.Transform.PivotOffset[1],
                        spec.Transform.PivotOffset[2]);
                }
            }

            // Bind SRP-Batcher pooled materials by materialSlots & apply rendering flags.
            await BindModelMaterialsAsync(meshPivot, spec, materialPool, houseColorSlot);
            return root;
        }

        private static async Task BindModelMaterialsAsync(
            GameObject visualRoot,
            ModelSpec spec,
            MaterialPool materialPool,
            int houseColorSlot)
        {
            if (materialPool == null)
            {
                return;
            }

            var renderers = visualRoot.GetComponentsInChildren<Renderer>(includeInactive: true);
            bool castShadows = spec.Rendering == null || spec.Rendering.CastShadows;
            bool receiveShadows = spec.Rendering == null || spec.Rendering.ReceiveShadows;

            string defaultSlotMatId = null;
            if (spec.MaterialSlots != null)
            {
                if (!spec.MaterialSlots.TryGetValue("*", out defaultSlotMatId))
                {
                    spec.MaterialSlots.TryGetValue("Default", out defaultSlotMatId);
                }
            }

            for (int r = 0; r < renderers.Length; r++)
            {
                var renderer = renderers[r];
                renderer.shadowCastingMode = castShadows
                    ? UnityEngine.Rendering.ShadowCastingMode.On
                    : UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = receiveShadows;

                if (spec.MaterialSlots == null || spec.MaterialSlots.Count == 0)
                {
                    continue;
                }

                var currentMats = renderer.sharedMaterials;
                var replaced = new Material[currentMats.Length];
                bool anyChanged = false;

                for (int m = 0; m < currentMats.Length; m++)
                {
                    string matSlotName = currentMats[m] != null ? currentMats[m].name : renderer.name;
                    string targetMatId = ResolveSlotMaterialId(spec.MaterialSlots, matSlotName, renderer.name, defaultSlotMatId);
                    if (!string.IsNullOrEmpty(targetMatId))
                    {
                        replaced[m] = await materialPool.GetOrCreateUnitMaterialAsync(targetMatId, houseColorSlot);
                        anyChanged = true;
                    }
                    else
                    {
                        replaced[m] = currentMats[m];
                    }
                }

                if (anyChanged)
                {
                    renderer.sharedMaterials = replaced;
                }
            }
        }

        private static string ResolveSlotMaterialId(
            Dictionary<string, string> slots,
            string originalMaterialName,
            string rendererName,
            string fallbackDefaultId)
        {
            if (slots.TryGetValue(originalMaterialName, out var exact)) return exact;
            if (slots.TryGetValue(rendererName, out var byRenderer)) return byRenderer;
            foreach (var kvp in slots)
            {
                if (kvp.Key == "*" || kvp.Key == "Default") continue;
                if (originalMaterialName.IndexOf(kvp.Key, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    rendererName.IndexOf(kvp.Key, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return kvp.Value;
                }
            }
            return fallbackDefaultId;
        }

        private static void AttachFallbackPlaceholder(Transform parent, MaterialPool materialPool)
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "FallbackPlaceholder";
            cube.transform.SetParent(parent, worldPositionStays: false);
            cube.transform.localPosition = new Vector3(0f, 1f, 0f);
            cube.transform.localScale = new Vector3(2f, 2f, 2f);
            if (materialPool != null && cube.TryGetComponent<Renderer>(out var rend))
            {
                rend.sharedMaterial = materialPool.ErrorFallbackMaterial;
            }
        }

        private static async Task<Texture2D> LoadKtx2Async(string physicalPath, bool srgb)
        {
            byte[] bytes = PackFileSystem.ReadBytesShared(physicalPath);
            using var native = new NativeArray<byte>(bytes, Allocator.Persistent);
            var ktx = new KtxTexture();
            var result = await ktx.LoadFromBytes(native.AsReadOnly(), linear: !srgb);
            return result != null && result.errorCode == ErrorCode.Success ? result.texture : null;
        }

        private static Texture2D LoadStandardImage(string physicalPath, bool srgb)
        {
            byte[] bytes = PackFileSystem.ReadBytesShared(physicalPath);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true, linear: !srgb);
            if (!ImageConversion.LoadImage(tex, bytes, markNonReadable: false))
            {
                UnityObjectReleaser.Release(tex);
                return null;
            }

            // Generate mipmaps, apply fast GPU DXT block compression on sRGB color/UI textures (4x-8x less VRAM),
            // and immediately discard the CPU-side duplicate pixel buffer.
            if (srgb && tex.width >= 64 && tex.height >= 64 && (tex.width % 4 == 0) && (tex.height % 4 == 0))
            {
                tex.Apply(updateMipmaps: true, makeNoLongerReadable: false);
                tex.Compress(highQuality: false);
                tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            }
            else
            {
                tex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            }
            return tex;
        }

        private Texture2D CreateSolidTexture(Color32 color, bool linear, string texName)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false, linear: linear)
            {
                name = texName
            };
            tex.SetPixels32(new[] { color, color, color, color });
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            _scope.Track(tex, UnityObjectReleaser.Release);
            return tex;
        }

        private Texture2D CreateErrorCheckerTexture(string texName)
        {
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true, linear: false)
            {
                name = texName,
                wrapMode = TextureWrapMode.Repeat
            };
            var pixels = new Color32[size * size];
            var magenta = new Color32(255, 0, 210, 255);
            var dark = new Color32(28, 28, 34, 255);

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool odd = ((x / 8) + (y / 8)) % 2 == 1;
                    pixels[y * size + x] = odd ? magenta : dark;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            _scope.Track(tex, UnityObjectReleaser.Release);
            return tex;
        }

        private Texture2D CreateSoftCloudTexture(string texName)
        {
            const int size = 128;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true, linear: true)
            {
                name = texName,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear
            };
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                float fy = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float fx = (float)x / size;
                    float n = 0.5f + 0.25f * Mathf.Sin(fx * Mathf.PI * 2f) * Mathf.Cos(fy * Mathf.PI * 2f)
                                   + 0.25f * Mathf.Sin((fx + fy) * Mathf.PI * 4f);
                    byte v = (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(115f, 255f, n)), 0, 255);
                    pixels[y * size + x] = new Color32(v, v, v, 255);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            _scope.Track(tex, UnityObjectReleaser.Release);
            return tex;
        }

        public void Dispose()
        {
            _textureCache.Clear();
            _gltfPrototypeCache.Clear();
        }
    }
}
