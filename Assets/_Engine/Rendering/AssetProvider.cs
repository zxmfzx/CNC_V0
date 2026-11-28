using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Cnc.Core;
using GLTFast;
using GLTFast.Logging;
using GLTFast.Materials;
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
    /// Cached submesh &amp; material descriptor extracted from a .glb model for zero-GameObject GPU Instancing.
    /// </summary>
    public sealed class ModelSubmeshBatchPart
    {
        public Mesh Mesh { get; }
        public int SubmeshIndex { get; }
        public Material Material { get; }
        public Matrix4x4 LocalMatrix { get; }
        public Bounds LocalBounds { get; }
        public bool CastShadows { get; }
        public bool ReceiveShadows { get; }

        public ModelSubmeshBatchPart(
            Mesh mesh,
            int submeshIndex,
            Material material,
            Matrix4x4 localMatrix,
            Bounds localBounds,
            bool castShadows,
            bool receiveShadows)
        {
            Mesh = mesh;
            SubmeshIndex = submeshIndex;
            Material = material;
            LocalMatrix = localMatrix;
            LocalBounds = localBounds;
            CastShadows = castShadows;
            ReceiveShadows = receiveShadows;
        }
    }

    /// <summary>
    /// Stateless external asset loader with in-flight Task deduplication for KTX2, sRGB/linear PNGs,
    /// .glb prototype caching, and multi-submesh instancing prototype extraction.
    /// </summary>
    public sealed class AssetProvider : IDisposable
    {
        /// <summary>
        /// Lightweight glTFast material generator that preserves exact glTF material slot names
        /// in standalone Player builds even when glTFast's default ShaderGraph shaders are stripped.
        /// Every generated material is owned and disposed by its owning GltfImport instance.
        /// </summary>
        private sealed class CncSlotTagMaterialGenerator : IMaterialGenerator
        {
            private Shader _placeholderShader;

            private Shader ResolvePlaceholderShader()
            {
                if (_placeholderShader == null)
                {
                    _placeholderShader = Shader.Find(CncShaderIds.ShaderUnitBuilding)
                        ?? Shader.Find(CncShaderIds.ShaderPropInstanced)
                        ?? Shader.Find("Universal Render Pipeline/Unlit")
                        ?? Shader.Find("Hidden/InternalErrorShader");
                }
                return _placeholderShader;
            }

            public Material GetDefaultMaterial(bool pointsSupport = false)
            {
                var shader = ResolvePlaceholderShader();
                return shader != null ? new Material(shader) { name = "Default" } : null;
            }

            public Material GenerateMaterial(GLTFast.Schema.MaterialBase gltfMaterial, IGltfReadable gltf, bool pointsSupport = false)
            {
                var shader = ResolvePlaceholderShader();
                if (shader == null) return null;
                string slotName = !string.IsNullOrWhiteSpace(gltfMaterial?.name) ? gltfMaterial.name : "Default";
                return new Material(shader) { name = slotName };
            }

            public void SetLogger(ICodeLogger logger) { }
        }

        private readonly PackFileSystem _fs;
        private readonly DiagnosticSink _diagnostics;
        private readonly DisposableScope _scope;
        private readonly CncSlotTagMaterialGenerator _slotTagMatGen = new CncSlotTagMaterialGenerator();

        private readonly Dictionary<(string Uri, bool Srgb), Texture2D> _textureCache =
            new Dictionary<(string, bool), Texture2D>();
        private readonly Dictionary<(string Uri, bool Srgb), Task<Texture2D>> _inFlightTextures =
            new Dictionary<(string, bool), Task<Texture2D>>();
        private readonly Dictionary<Texture2D, Vector3> _textureLinearMeanCache =
            new Dictionary<Texture2D, Vector3>();

        private readonly Dictionary<string, GltfImport> _gltfPrototypeCache =
            new Dictionary<string, GltfImport>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Task<GltfImport>> _inFlightGltfs =
            new Dictionary<string, Task<GltfImport>>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, List<ModelSubmeshBatchPart>> _instancedModelCache =
            new Dictionary<string, List<ModelSubmeshBatchPart>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Task<List<ModelSubmeshBatchPart>>> _inFlightInstancedModels =
            new Dictionary<string, Task<List<ModelSubmeshBatchPart>>>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, Font> _fontCache =
            new Dictionary<string, Font>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Texture2D> _cursorCache =
            new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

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

            _textureLinearMeanCache[WhiteTex] = Vector3.one;
            _textureLinearMeanCache[BlackTex] = new Vector3(0.04f, 0.04f, 0.04f);
            _textureLinearMeanCache[MidGrayTex] = new Vector3(0.5f, 0.5f, 0.5f);
        }

        public bool TryGetTextureLinearMean(Texture2D tex, out Vector3 linearMean)
        {
            if (tex != null && _textureLinearMeanCache.TryGetValue(tex, out linearMean))
            {
                return true;
            }
            linearMean = Vector3.one;
            return false;
        }

        public Font TryLoadFont(string packUri)
        {
            if (string.IsNullOrWhiteSpace(packUri)) return null;
            if (!PackFileSystem.TryNormalizeRelativePath(packUri, out string norm) || string.IsNullOrEmpty(norm)) return null;
            string key = norm.ToLowerInvariant();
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

        public Texture2D TryLoadCursorTexture(string packUri)
        {
            if (string.IsNullOrWhiteSpace(packUri)) return null;
            if (!PackFileSystem.TryNormalizeRelativePath(packUri, out string norm) || string.IsNullOrEmpty(norm)) return null;
            string key = norm.ToLowerInvariant();
            if (_cursorCache.TryGetValue(key, out var cached) && cached != null) return cached;
            if (!_fs.TryResolvePhysicalPath(packUri, out string physicalPath)) return null;
            try
            {
                byte[] bytes = PackFileSystem.ReadBytesShared(physicalPath);
                // Unity Cursor.SetCursor requires CPU-readable RGBA32 texture with mipChain = false.
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false, linear: false)
                {
                    name = $"Cursor_{Path.GetFileName(physicalPath)}",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear
                };
                if (!ImageConversion.LoadImage(tex, bytes, markNonReadable: false))
                {
                    UnityObjectReleaser.Release(tex);
                    return null;
                }
                tex.Apply(updateMipmaps: false, makeNoLongerReadable: false);
                _scope.Track(tex, UnityObjectReleaser.Release);
                _cursorCache[key] = tex;
                return tex;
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

        public Task<Texture2D> LoadTextureAsync(
            string packUri,
            bool srgb,
            TextureFallbackKind fallbackKind = TextureFallbackKind.ErrorChecker)
        {
            if (string.IsNullOrWhiteSpace(packUri))
            {
                return Task.FromResult(GetFallbackTexture(fallbackKind));
            }

            if (!PackFileSystem.TryNormalizeRelativePath(packUri, out string normalized) || string.IsNullOrEmpty(normalized))
            {
                _diagnostics?.Error(CncErrorCodes.TextureMissing, packUri, $"Rejected unsafe texture URI '{packUri}'.");
                return Task.FromResult(GetFallbackTexture(fallbackKind));
            }

            var key = (normalized.ToLowerInvariant(), srgb);
            if (_textureCache.TryGetValue(key, out var cached) && cached != null)
            {
                return Task.FromResult(cached);
            }

            if (_inFlightTextures.TryGetValue(key, out var pending))
            {
                return pending;
            }

            var task = LoadTextureCoreAsync(packUri, normalized, key, srgb, fallbackKind);
            _inFlightTextures[key] = task;
            return task;
        }

        private async Task<Texture2D> LoadTextureCoreAsync(
            string packUri,
            string normalized,
            (string Uri, bool Srgb) key,
            bool srgb,
            TextureFallbackKind fallbackKind)
        {
            try
            {
                if (!_fs.TryResolvePhysicalPath(packUri, out string physicalPath))
                {
                    _diagnostics?.Error(
                        CncErrorCodes.TextureMissing,
                        packUri,
                        $"Texture URI '{packUri}' could not be resolved in any mounted ContentPack. Falling back to {fallbackKind}.");
                    return GetFallbackTexture(fallbackKind);
                }

                Texture2D loaded = physicalPath.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase)
                    ? await LoadKtx2Async(physicalPath, srgb)
                    : LoadStandardImage(physicalPath, srgb);

                if (loaded != null && physicalPath.EndsWith(".ktx2", StringComparison.OrdinalIgnoreCase))
                {
                    _textureLinearMeanCache[loaded] = loaded.isReadable
                        ? ComputeLinearMeanFromReadableTexture(loaded, srgb)
                        : new Vector3(0.5f, 0.5f, 0.5f);
                }

                if (_scope.IsDisposed)
                {
                    if (loaded != null) UnityObjectReleaser.Release(loaded);
                    return GetFallbackTexture(fallbackKind);
                }

                if (loaded == null)
                {
                    _diagnostics?.Error(CncErrorCodes.TextureMissing, physicalPath, "Decoded texture was null.");
                    return GetFallbackTexture(fallbackKind);
                }

                bool isUiTex = normalized.StartsWith("ui/", StringComparison.OrdinalIgnoreCase);
                loaded.name = Path.GetFileName(physicalPath);
                loaded.wrapMode = isUiTex ? TextureWrapMode.Clamp : TextureWrapMode.Repeat;
                loaded.filterMode = FilterMode.Trilinear;
                loaded.anisoLevel = isUiTex ? 1 : 9;
                if (!isUiTex)
                {
                    loaded.mipMapBias = -0.06f;
                }

                _scope.Track(loaded, UnityObjectReleaser.Release);
                _textureCache[key] = loaded;
                return loaded;
            }
            catch (Exception ex)
            {
                _diagnostics?.Error(CncErrorCodes.TextureMissing, packUri, $"Failed to load texture '{packUri}': {ex.Message}");
                return GetFallbackTexture(fallbackKind);
            }
            finally
            {
                _inFlightTextures.Remove(key);
            }
        }

        public AnimationClip[] GetCachedAnimationClips(string meshUri)
        {
            if (string.IsNullOrWhiteSpace(meshUri)) return Array.Empty<AnimationClip>();
            if (!PackFileSystem.TryNormalizeRelativePath(meshUri, out string normalizedUri) || string.IsNullOrEmpty(normalizedUri))
            {
                return Array.Empty<AnimationClip>();
            }
            if (_gltfPrototypeCache.TryGetValue(normalizedUri, out var gltf) && gltf != null)
            {
                return gltf.GetAnimationClips() ?? Array.Empty<AnimationClip>();
            }
            return Array.Empty<AnimationClip>();
        }

        private Task<GltfImport> LoadGltfPrototypeAsync(string meshUri)
        {
            if (!PackFileSystem.TryNormalizeRelativePath(meshUri, out string normalizedUri) || string.IsNullOrEmpty(normalizedUri))
            {
                return Task.FromResult<GltfImport>(null);
            }

            if (_gltfPrototypeCache.TryGetValue(normalizedUri, out var cached) && cached != null)
            {
                return Task.FromResult(cached);
            }

            if (_inFlightGltfs.TryGetValue(normalizedUri, out var pending))
            {
                return pending;
            }

            var task = LoadGltfPrototypeCoreAsync(meshUri, normalizedUri);
            _inFlightGltfs[normalizedUri] = task;
            return task;
        }

        private async Task<GltfImport> LoadGltfPrototypeCoreAsync(string meshUri, string normalizedUri)
        {
            try
            {
                if (!_fs.TryResolvePhysicalPath(meshUri, out string physicalPath))
                {
                    _diagnostics?.Error(CncErrorCodes.MeshMissing, meshUri, $"Model mesh '{meshUri}' not found in ContentPacks.");
                    return null;
                }

                byte[] bytes = PackFileSystem.ReadBytesShared(physicalPath);
                // Always use UninterruptedDeferAgent so InstantiateMainSceneAsync finishes cleanly in 1 frame
                // without glTFast's default time-budget frame-splitting causing end-of-transform visual hitches.
                IDeferAgent deferAgent = new UninterruptedDeferAgent();
                var importSettings = new ImportSettings
                {
                    AnimationMethod = AnimationMethod.Legacy,
                    NodeNameMethod = NameImportMethod.Original
                };
                var gltf = new GltfImport(deferAgent: deferAgent, materialGenerator: _slotTagMatGen);
                bool ok = await gltf.Load(bytes, new Uri(physicalPath), importSettings);
                if (_scope.IsDisposed)
                {
                    gltf.Dispose();
                    return null;
                }

                if (!ok)
                {
                    gltf.Dispose();
                    _diagnostics?.Error(CncErrorCodes.MeshMissing, physicalPath, "glTFast failed to load GLB binary.");
                    return null;
                }

                _scope.Track(gltf);
                _gltfPrototypeCache[normalizedUri] = gltf;
                return gltf;
            }
            catch (Exception ex)
            {
                _diagnostics?.Error(CncErrorCodes.MeshMissing, meshUri, $"Exception loading GLB: {ex.Message}");
                return null;
            }
            finally
            {
                _inFlightGltfs.Remove(normalizedUri);
            }
        }

        /// <summary>
        /// Extracts cached multi-submesh Mesh + instancing-enabled Material descriptors from a .glb ModelSpec
        /// for zero-GameObject GPU Instancing (trees, bushes, ferns, grass, rocks).
        /// </summary>
        public Task<List<ModelSubmeshBatchPart>> LoadInstancedModelPartsAsync(
            ModelSpec spec,
            MaterialPool materialPool,
            int houseColorSlot = 0)
        {
            return LoadInstancedPartsInternalAsync(spec, materialPool, houseColorSlot, useUnitShader: false);
        }

        /// <summary>
        /// Extracts cached multi-submesh Mesh (including baked SkinnedMeshRenderer rest poses) + GPU-instanced
        /// CNC/UnitBuildingPbr materials for Tier-1 10,000+ unit crowd rendering with zero GameObjects!
        /// </summary>
        public Task<List<ModelSubmeshBatchPart>> LoadInstancedUnitPartsAsync(
            ModelSpec spec,
            MaterialPool materialPool,
            int houseColorSlot = 0)
        {
            return LoadInstancedPartsInternalAsync(spec, materialPool, houseColorSlot, useUnitShader: true);
        }

        private Task<List<ModelSubmeshBatchPart>> LoadInstancedPartsInternalAsync(
            ModelSpec spec,
            MaterialPool materialPool,
            int houseColorSlot,
            bool useUnitShader)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.MeshUri))
            {
                return Task.FromResult<List<ModelSubmeshBatchPart>>(null);
            }

            string cacheKey = $"{spec.Id.ToLowerInvariant()}:{houseColorSlot}:{(useUnitShader ? "u" : "p")}";
            if (_instancedModelCache.TryGetValue(cacheKey, out var cached))
            {
                return Task.FromResult(cached);
            }

            if (_inFlightInstancedModels.TryGetValue(cacheKey, out var pending))
            {
                return pending;
            }

            var task = LoadInstancedModelPartsCoreAsync(spec, materialPool, houseColorSlot, cacheKey, useUnitShader);
            _inFlightInstancedModels[cacheKey] = task;
            return task;
        }

        private async Task<List<ModelSubmeshBatchPart>> LoadInstancedModelPartsCoreAsync(
            ModelSpec spec,
            MaterialPool materialPool,
            int houseColorSlot,
            string cacheKey,
            bool useUnitShader)
        {
            GameObject tempRoot = null;
            try
            {
                var gltf = await LoadGltfPrototypeAsync(spec.MeshUri);
                if (gltf == null || _scope.IsDisposed) return null;

                tempRoot = new GameObject($"__InstProto_{spec.Id}");
                tempRoot.SetActive(false);

                var meshPivot = new GameObject("VisualRoot");
                meshPivot.transform.SetParent(tempRoot.transform, false);
                ApplyModelTransform(meshPivot.transform, spec.Transform);

                bool instantiated = await gltf.InstantiateMainSceneAsync(meshPivot.transform);
                if (!instantiated || _scope.IsDisposed || tempRoot == null)
                {
                    return null;
                }

                bool castShadows = spec.Rendering == null || spec.Rendering.CastShadows;
                bool receiveShadows = spec.Rendering == null || spec.Rendering.ReceiveShadows;
                string defaultSlotMatId = ResolveDefaultSlotMaterialId(spec.MaterialSlots);

                var parts = new List<ModelSubmeshBatchPart>(4);
                var filters = meshPivot.GetComponentsInChildren<MeshFilter>(includeInactive: true);
                Matrix4x4 rootInv = tempRoot.transform.worldToLocalMatrix;

                for (int i = 0; i < filters.Length; i++)
                {
                    var mf = filters[i];
                    var mesh = mf.sharedMesh;
                    if (mesh == null || mesh.vertexCount == 0) continue;

                    var mr = mf.GetComponent<MeshRenderer>();
                    var sharedMats = mr != null ? mr.sharedMaterials : Array.Empty<Material>();
                    Matrix4x4 localMtx = rootInv * mf.transform.localToWorldMatrix;

                    int subCount = Math.Max(1, mesh.subMeshCount);
                    for (int s = 0; s < subCount; s++)
                    {
                        Material origMat = s < sharedMats.Length ? sharedMats[s] : null;
                        string matSlotName = origMat != null && !string.IsNullOrWhiteSpace(origMat.name)
                            ? origMat.name
                            : ResolveGltfSourceMaterialName(gltf, mf.name, s);
                        string targetMatId = spec.MaterialSlots != null && spec.MaterialSlots.Count > 0
                            ? ResolveSlotMaterialId(spec.MaterialSlots, matSlotName, mf.name, defaultSlotMatId)
                            : null;

                        Material instMat = null;
                        if (!string.IsNullOrEmpty(targetMatId) && materialPool != null)
                        {
                            instMat = useUnitShader
                                ? await materialPool.GetOrCreateUnitInstancedMaterialAsync(targetMatId, houseColorSlot)
                                : await materialPool.GetOrCreatePropInstancedMaterialAsync(targetMatId, houseColorSlot);
                        }
                        else if (origMat != null)
                        {
                            instMat = new Material(origMat) { enableInstancing = true };
                            _scope.Track(instMat, UnityObjectReleaser.Release);
                        }

                        if (instMat != null)
                        {
                            parts.Add(new ModelSubmeshBatchPart(
                                mesh, s, instMat, localMtx, mesh.bounds, castShadows, receiveShadows));
                        }
                    }
                }

                // Also bake SkinnedMeshRenderer rest poses for unit models so walkers/infantry/tanks batch via GPU Instancing!
                if (useUnitShader)
                {
                    var skinned = meshPivot.GetComponentsInChildren<SkinnedMeshRenderer>(includeInactive: true);
                    for (int i = 0; i < skinned.Length; i++)
                    {
                        var smr = skinned[i];
                        if (smr == null || smr.sharedMesh == null || smr.sharedMesh.vertexCount == 0) continue;
                        var bakedMesh = new Mesh { name = $"{spec.Id}_{smr.name}_InstBaked" };
                        smr.BakeMesh(bakedMesh, useScale: false);
                        bakedMesh.RecalculateBounds();
                        _scope.Track(bakedMesh, UnityObjectReleaser.Release);

                        var sharedMats = smr.sharedMaterials ?? Array.Empty<Material>();
                        Matrix4x4 localMtx = rootInv * smr.transform.localToWorldMatrix;
                        int subCount = Math.Max(1, bakedMesh.subMeshCount);
                        for (int s = 0; s < subCount; s++)
                        {
                            Material origMat = s < sharedMats.Length ? sharedMats[s] : null;
                            string matSlotName = origMat != null && !string.IsNullOrWhiteSpace(origMat.name)
                                ? origMat.name
                                : ResolveGltfSourceMaterialName(gltf, smr.name, s);
                            string targetMatId = spec.MaterialSlots != null && spec.MaterialSlots.Count > 0
                                ? ResolveSlotMaterialId(spec.MaterialSlots, matSlotName, smr.name, defaultSlotMatId)
                                : null;

                            Material instMat = null;
                            if (!string.IsNullOrEmpty(targetMatId) && materialPool != null)
                            {
                                instMat = await materialPool.GetOrCreateUnitInstancedMaterialAsync(targetMatId, houseColorSlot);
                            }
                            else if (origMat != null)
                            {
                                instMat = new Material(origMat) { enableInstancing = true };
                                _scope.Track(instMat, UnityObjectReleaser.Release);
                            }

                            if (instMat != null)
                            {
                                parts.Add(new ModelSubmeshBatchPart(
                                    bakedMesh, s, instMat, localMtx, bakedMesh.bounds, castShadows, receiveShadows));
                            }
                        }
                    }
                }

                if (parts.Count == 0)
                {
                    Debug.LogWarning($"[CNC-ASSET] Model '{spec.Id}' ({spec.MeshUri}) resolved 0 instanced submesh parts (filters={filters.Length}).");
                }
                else if (!_scope.IsDisposed)
                {
                    _instancedModelCache[cacheKey] = parts;
                }
                return parts;
            }
            catch (Exception ex)
            {
                _diagnostics?.Error(CncErrorCodes.MeshMissing, spec.Id, $"Failed extracting instanced submeshes: {ex.Message}");
                return null;
            }
            finally
            {
                if (tempRoot != null) UnityObjectReleaser.Release(tempRoot);
                _inFlightInstancedModels.Remove(cacheKey);
            }
        }

        public async Task PrewarmModelAsync(ModelSpec spec)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.MeshUri) || _scope.IsDisposed) return;
            await LoadGltfPrototypeAsync(spec.MeshUri);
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
            root.SetActive(false);
            if (parent != null)
            {
                root.transform.SetParent(parent, worldPositionStays: false);
            }

            if (spec == null || string.IsNullOrWhiteSpace(spec.MeshUri))
            {
                _diagnostics?.Error(CncErrorCodes.MeshMissing, goName, "ModelSpec or meshUri is empty. Creating fallback placeholder.");
                AttachFallbackPlaceholder(root.transform, materialPool);
                root.SetActive(true);
                return root;
            }

            var gltf = await LoadGltfPrototypeAsync(spec.MeshUri);
            if (_scope.IsDisposed || root == null)
            {
                if (root != null) UnityObjectReleaser.Release(root);
                return null;
            }
            if (gltf == null)
            {
                AttachFallbackPlaceholder(root.transform, materialPool);
                root.SetActive(true);
                return root;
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
                root.SetActive(true);
                return root;
            }

            ApplyModelTransform(meshPivot.transform, spec.Transform);
            await BindModelMaterialsAsync(meshPivot, gltf, spec, materialPool, houseColorSlot);
            if (_scope.IsDisposed || root == null)
            {
                if (root != null) UnityObjectReleaser.Release(root);
                return null;
            }
            root.SetActive(true);
            return root;
        }

        private static void ApplyModelTransform(Transform pivot, ModelTransformSpec transformSpec)
        {
            if (transformSpec == null) return;
            float s = transformSpec.UniformScale > 1e-4f ? transformSpec.UniformScale : 1f;
            pivot.localScale = Vector3.one * s;
            pivot.localRotation = Quaternion.Euler(0f, transformSpec.YawOffsetDeg, 0f);
            if (transformSpec.PivotOffset != null && transformSpec.PivotOffset.Length >= 3)
            {
                pivot.localPosition = new Vector3(
                    transformSpec.PivotOffset[0],
                    transformSpec.PivotOffset[1],
                    transformSpec.PivotOffset[2]);
            }
        }

        private static async Task BindModelMaterialsAsync(
            GameObject visualRoot,
            GltfImport gltf,
            ModelSpec spec,
            MaterialPool materialPool,
            int houseColorSlot)
        {
            if (materialPool == null) return;

            var renderers = visualRoot.GetComponentsInChildren<Renderer>(includeInactive: true);
            bool castShadows = spec.Rendering == null || spec.Rendering.CastShadows;
            bool receiveShadows = spec.Rendering == null || spec.Rendering.ReceiveShadows;
            string defaultSlotMatId = ResolveDefaultSlotMaterialId(spec.MaterialSlots);

            for (int r = 0; r < renderers.Length; r++)
            {
                var renderer = renderers[r];
                renderer.shadowCastingMode = castShadows
                    ? UnityEngine.Rendering.ShadowCastingMode.On
                    : UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = receiveShadows;

                if (spec.MaterialSlots == null || spec.MaterialSlots.Count == 0) continue;

                var currentMats = renderer.sharedMaterials;
                var replaced = new Material[currentMats.Length];
                bool anyChanged = false;

                for (int m = 0; m < currentMats.Length; m++)
                {
                    string matSlotName = currentMats[m] != null && !string.IsNullOrWhiteSpace(currentMats[m].name)
                        ? currentMats[m].name
                        : ResolveGltfSourceMaterialName(gltf, renderer.name, m);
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

        private static string ResolveGltfSourceMaterialName(GltfImport gltf, string nodeName, int submeshIndex)
        {
            try
            {
                var root = gltf?.GetSourceRoot();
                var materials = root?.Materials;
                if (materials == null || materials.Count == 0) return nodeName ?? string.Empty;

                var nodes = root.Nodes;
                var meshes = root.Meshes;
                if (nodes != null && meshes != null && !string.IsNullOrEmpty(nodeName))
                {
                    for (int n = 0; n < nodes.Count; n++)
                    {
                        var node = nodes[n];
                        if (node == null || node.mesh < 0 || node.mesh >= meshes.Count) continue;
                        if (!string.Equals(node.name, nodeName, StringComparison.OrdinalIgnoreCase)) continue;
                        var prims = meshes[node.mesh]?.Primitives;
                        if (prims != null && submeshIndex >= 0 && submeshIndex < prims.Count)
                        {
                            int matIdx = prims[submeshIndex].material;
                            if (matIdx >= 0 && matIdx < materials.Count && !string.IsNullOrWhiteSpace(materials[matIdx]?.name))
                            {
                                return materials[matIdx].name;
                            }
                        }
                    }
                }

                if (submeshIndex >= 0 && submeshIndex < materials.Count && !string.IsNullOrWhiteSpace(materials[submeshIndex]?.name))
                {
                    return materials[submeshIndex].name;
                }
            }
            catch
            {
                // Non-fatal fallback
            }
            return nodeName ?? string.Empty;
        }

        private static string ResolveDefaultSlotMaterialId(Dictionary<string, string> slots)
        {
            if (slots == null) return null;
            if (slots.TryGetValue("*", out var star)) return star;
            if (slots.TryGetValue("Default", out var def)) return def;
            if (slots.Count == 1)
            {
                foreach (var kv in slots) return kv.Value;
            }
            return null;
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

        private Texture2D LoadStandardImage(string physicalPath, bool srgb)
        {
            byte[] bytes = PackFileSystem.ReadBytesShared(physicalPath);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true, linear: !srgb);
            if (!ImageConversion.LoadImage(tex, bytes, markNonReadable: false))
            {
                UnityObjectReleaser.Release(tex);
                return null;
            }

            // Compute linear RGB mean on CPU BEFORE texture compression and makeNoLongerReadable.
            _textureLinearMeanCache[tex] = ComputeLinearMeanFromReadableTexture(tex, srgb, mipLevel: 0);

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

        private static Vector3 ComputeLinearMeanFromReadableTexture(Texture2D tex, bool srgb, int mipLevel = -1)
        {
            if (tex == null || !tex.isReadable) return new Vector3(0.5f, 0.5f, 0.5f);
            int targetMip = mipLevel >= 0 ? Math.Min(mipLevel, Math.Max(0, tex.mipmapCount - 1)) : Math.Max(0, tex.mipmapCount - 1);
            int w = Math.Max(1, tex.width >> targetMip);
            int h = Math.Max(1, tex.height >> targetMip);
            Color32[] pixels = tex.GetPixels32(targetMip);
            if (pixels == null || pixels.Length == 0) return new Vector3(0.5f, 0.5f, 0.5f);

            int stepX = Math.Max(1, w / 64);
            int stepY = Math.Max(1, h / 64);
            double sumR = 0.0, sumG = 0.0, sumB = 0.0, weightSum = 0.0;
            double fallbackR = 0.0, fallbackG = 0.0, fallbackB = 0.0;
            int totalSamples = 0;

            for (int y = 0; y < h; y += stepY)
            {
                int row = y * w;
                for (int x = 0; x < w; x += stepX)
                {
                    int idx = row + x;
                    if ((uint)idx >= (uint)pixels.Length) continue;
                    Color32 px = pixels[idx];
                    float r = px.r * (1f / 255f);
                    float g = px.g * (1f / 255f);
                    float b = px.b * (1f / 255f);
                    if (srgb)
                    {
                        r = Mathf.GammaToLinearSpace(r);
                        g = Mathf.GammaToLinearSpace(g);
                        b = Mathf.GammaToLinearSpace(b);
                    }

                    fallbackR += r;
                    fallbackG += g;
                    fallbackB += b;
                    totalSamples++;

                    if (px.a > 8)
                    {
                        double aw = px.a * (1.0 / 255.0);
                        sumR += r * aw;
                        sumG += g * aw;
                        sumB += b * aw;
                        weightSum += aw;
                    }
                }
            }

            if (weightSum >= 1e-3)
            {
                return new Vector3((float)(sumR / weightSum), (float)(sumG / weightSum), (float)(sumB / weightSum));
            }
            if (totalSamples > 0)
            {
                return new Vector3((float)(fallbackR / totalSamples), (float)(fallbackG / totalSamples), (float)(fallbackB / totalSamples));
            }
            return new Vector3(0.5f, 0.5f, 0.5f);
        }

        private Texture2D CreateSolidTexture(Color32 color, bool linear, string texName)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false, linear: linear) { name = texName };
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
            const int size = 256;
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
                    // Seamless integer-period 4-octave FBM cumulus cloud coverage (zero sine checkerboard artifacts)
                    float n = SampleTileableNoise(fx, fy, 3, 17) * 0.50f
                            + SampleTileableNoise(fx, fy, 6, 43) * 0.27f
                            + SampleTileableNoise(fx, fy, 12, 97) * 0.15f
                            + SampleTileableNoise(fx, fy, 24, 193) * 0.08f;
                    // Shape into broad organic cloud banks separated by clear sunlit openings
                    float t = Mathf.Clamp01((n - 0.26f) / 0.52f);
                    float cumulus = t * t * (3f - 2f * t);
                    byte v = (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(48f, 255f, cumulus)), 0, 255);
                    pixels[y * size + x] = new Color32(v, v, v, 255);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            _scope.Track(tex, UnityObjectReleaser.Release);
            return tex;
        }

        private static float SampleTileableNoise(float fx, float fy, int period, int seed)
        {
            float px = fx * period;
            float py = fy * period;
            int x0 = Mathf.FloorToInt(px);
            int y0 = Mathf.FloorToInt(py);
            float tx = px - x0;
            float ty = py - y0;
            float sx = tx * tx * (3f - 2f * tx);
            float sy = ty * ty * (3f - 2f * ty);

            int ix0 = ((x0 % period) + period) % period;
            int iy0 = ((y0 % period) + period) % period;
            int ix1 = (ix0 + 1) % period;
            int iy1 = (iy0 + 1) % period;

            float v00 = HashLattice01(ix0, iy0, seed);
            float v10 = HashLattice01(ix1, iy0, seed);
            float v01 = HashLattice01(ix0, iy1, seed);
            float v11 = HashLattice01(ix1, iy1, seed);

            float nx0 = Mathf.Lerp(v00, v10, sx);
            float nx1 = Mathf.Lerp(v01, v11, sx);
            return Mathf.Lerp(nx0, nx1, sy);
        }

        private static float HashLattice01(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                return (h & 0x00FFFFFFu) / 16777215f;
            }
        }

        public void Dispose()
        {
            _textureCache.Clear();
            _inFlightTextures.Clear();
            _textureLinearMeanCache.Clear();
            _gltfPrototypeCache.Clear();
            _inFlightGltfs.Clear();
            _instancedModelCache.Clear();
            _inFlightInstancedModels.Clear();
            _fontCache.Clear();
            _cursorCache.Clear();
        }
    }
}
