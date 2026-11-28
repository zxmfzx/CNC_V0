using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cnc.Rendering
{
    /// <summary>
    /// Authentic RA3 / modern RTS 3-layer building placement ghost:
    ///   1. Real 3D .glb building hologram (Fresnel rim + scanline blueprint shader, smoothly rotating in 4 cardinal dirs)
    ///   2. Per-cell terrain-conforming tactical footprint grid (individual green/red 2m cells showing exact obstruction)
    ///   3. Factory exit direction chevron arrow (for production facilities) + weapon range ring (for defensive turrets)
    /// </summary>
    internal sealed class BuildingPlacementGhost : IDisposable
    {
        private static readonly int IsInvalidId = Shader.PropertyToID("_IsInvalid");
        private static readonly int GhostAlphaId = Shader.PropertyToID("_GhostAlpha");
        private static readonly int TintColorId = Shader.PropertyToID("_TintColor");
        private static readonly int SurfacePropId = Shader.PropertyToID("_Surface");
        private static readonly int SrcBlendPropId = Shader.PropertyToID("_SrcBlend");
        private static readonly int DstBlendPropId = Shader.PropertyToID("_DstBlend");
        private static readonly int ZWritePropId = Shader.PropertyToID("_ZWrite");

        private static readonly Color InvalidTintColor = new Color(1.0f, 0.22f, 0.18f, 0.72f);
        private static readonly Color FallbackValidTint = new Color(0.88f, 0.96f, 0.94f, 0.62f);
        private static readonly Color FallbackInvalidTint = new Color(1.0f, 0.26f, 0.22f, 0.68f);

        private static readonly Color32 TileValidCol = new Color32(46, 238, 122, 134);
        private static readonly Color32 TileInvalidCol = new Color32(255, 56, 46, 174);
        private static readonly Color32 TileOutOfRadiusCol = new Color32(255, 172, 40, 156);
        private static readonly Color32 ArrowValidCol = new Color32(64, 248, 198, 224);
        private static readonly Color32 ArrowInvalidCol = new Color32(255, 84, 70, 212);
        private static readonly Color32 RangeRingCol = new Color32(95, 235, 255, 118);

        private readonly SimulationWorld _world;
        private readonly AssetProvider _assets;
        private readonly MaterialPool _materials;
        private readonly Shader _ghostShader;
        private readonly bool _usingCustomGhostShader;
        private readonly Material _gridMat;
        private readonly List<Material> _activeGhostMaterials = new List<Material>(8);

        private GameObject _root;
        private Transform _modelPivot;
        private GameObject _modelInstance;
        private Mesh _gridMesh;
        private MeshFilter _gridFilter;
        private Mesh _arrowMesh;
        private MeshFilter _arrowFilter;
        private Mesh _rangeRingMesh;
        private MeshFilter _rangeRingFilter;

        private EntitySpec _activeSpec;
        private int _loadGeneration;
        private float _visualYawDeg;
        private bool _hasVisualYaw;
        private bool _lastOverallValid = true;
        private bool _disposed;

        // Reusable geometry scratch arrays (zero per-frame GC while dragging placement ghost!)
        private Vector3[] _gridVerts = Array.Empty<Vector3>();
        private Color32[] _gridColors = Array.Empty<Color32>();
        private int[] _gridTris = Array.Empty<int>();
        private int _gridTileCount;

        public bool IsVisible => _root != null && _root.activeSelf;

        public BuildingPlacementGhost(
            SimulationWorld world,
            AssetProvider assets,
            MaterialPool materials,
            DisposableScope scope)
        {
            _world = world;
            _assets = assets;
            _materials = materials;

            var customGhost = Shader.Find(CncShaderIds.ShaderBuildGhostHologram);
            _usingCustomGhostShader = customGhost != null;
            _ghostShader = customGhost
                ?? Shader.Find("Universal Render Pipeline/Unlit")
                ?? Shader.Find(CncShaderIds.ShaderFallbackError);

            var gridShader = Shader.Find(CncShaderIds.ShaderBuildFootprintGrid);
            bool customGrid = gridShader != null;
            gridShader ??= Shader.Find("Universal Render Pipeline/Unlit")
                ?? Shader.Find(CncShaderIds.ShaderFallbackError);
            _gridMat = new Material(gridShader) { name = "CNC_BuildFootprintGridMat" };
            if (!customGrid)
            {
                ConfigureTransparentFallback(_gridMat, new Color(0.20f, 0.90f, 0.52f, 0.45f), (int)RenderQueue.Transparent + 10);
            }
            scope?.Track(_gridMat, UnityObjectReleaser.Release);

            scope?.Track(this);
        }

        private static void ConfigureTransparentFallback(Material mat, Color tint, int queue)
        {
            if (mat == null) return;
            if (mat.HasProperty(SurfacePropId)) mat.SetFloat(SurfacePropId, 1f);
            if (mat.HasProperty(SrcBlendPropId)) mat.SetFloat(SrcBlendPropId, (float)BlendMode.SrcAlpha);
            if (mat.HasProperty(DstBlendPropId)) mat.SetFloat(DstBlendPropId, (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty(ZWritePropId)) mat.SetFloat(ZWritePropId, 0f);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.renderQueue = queue;
            if (mat.HasProperty(CncShaderIds.BaseColor)) mat.SetColor(CncShaderIds.BaseColor, tint);
            else mat.color = tint;
        }

        public void Show(EntitySpec spec, float initialYawDeg, int houseColorSlot)
        {
            if (_disposed || spec == null) return;

            bool sameSpec = _activeSpec != null &&
                string.Equals(_activeSpec.Id, spec.Id, StringComparison.OrdinalIgnoreCase) &&
                _root != null;

            _activeSpec = spec;
            EnsureRootHierarchy();
            _root.SetActive(true);

            if (!sameSpec)
            {
                _visualYawDeg = SimulationWorld.NormalizeCardinalYawDeg(initialYawDeg);
                _hasVisualYaw = true;
                ReleaseModelInstance();
                RebuildAuxiliaryVisuals(spec);
                int gen = ++_loadGeneration;
                _ = LoadRealHologramModelAsync(spec, houseColorSlot, gen);
            }
        }

        public void Hide()
        {
            _loadGeneration++;
            _activeSpec = null;
            _hasVisualYaw = false;
            if (_root != null)
            {
                _root.SetActive(false);
            }
            ReleaseModelInstance();
        }

        public void UpdateFrame(
            Float3 snappedPos,
            float targetCardinalYawDeg,
            bool overallValid,
            bool enforceBuildRadius,
            int ownerSeatId)
        {
            if (_disposed || _root == null || !_root.activeSelf || _activeSpec == null) return;

            float targetYaw = SimulationWorld.NormalizeCardinalYawDeg(targetCardinalYawDeg);
            if (!_hasVisualYaw)
            {
                _visualYawDeg = targetYaw;
                _hasVisualYaw = true;
            }
            else
            {
                _visualYawDeg = Mathf.LerpAngle(_visualYawDeg, targetYaw, Mathf.Clamp01(Time.deltaTime * 22f));
            }

            _root.transform.position = new Vector3(snappedPos.X, snappedPos.Y, snappedPos.Z);
            if (_modelPivot != null)
            {
                _modelPivot.localRotation = Quaternion.Euler(0f, _visualYawDeg, 0f);
            }

            // Update 3D textured ghost valid/invalid state across all cloned submesh materials
            _lastOverallValid = overallValid;
            ApplyValidityToGhostMaterials(overallValid);

            UpdatePerCellFootprintGrid(snappedPos, targetYaw, enforceBuildRadius, ownerSeatId);
            UpdateExitArrowVisual(snappedPos, _visualYawDeg, overallValid);
            UpdateRangeRingVisual(snappedPos);
        }

        private void ApplyValidityToGhostMaterials(bool overallValid)
        {
            float invalidFlag = overallValid ? 0f : 1f;
            for (int i = 0; i < _activeGhostMaterials.Count; i++)
            {
                var mat = _activeGhostMaterials[i];
                if (mat == null) continue;
                if (_usingCustomGhostShader && mat.HasProperty(IsInvalidId))
                {
                    mat.SetFloat(IsInvalidId, invalidFlag);
                }
                else if (mat.HasProperty(CncShaderIds.BaseColor))
                {
                    mat.SetColor(CncShaderIds.BaseColor, overallValid ? FallbackValidTint : FallbackInvalidTint);
                }
                else
                {
                    mat.color = overallValid ? FallbackValidTint : FallbackInvalidTint;
                }
            }
        }

        private void EnsureRootHierarchy()
        {
            if (_root != null) return;

            _root = new GameObject("CNC_BuildPlacementGhostRoot");
            var pivotGo = new GameObject("HologramModelPivot");
            pivotGo.transform.SetParent(_root.transform, false);
            _modelPivot = pivotGo.transform;

            // Layer 2: Per-cell footprint grid (world-space vertex mesh anchored at origin)
            var gridGo = new GameObject("FootprintGrid");
            gridGo.transform.SetParent(_root.transform, false);
            _gridMesh = new Mesh { name = "CNC_BuildFootprintGridMesh" };
            _gridMesh.MarkDynamic();
            _gridFilter = gridGo.AddComponent<MeshFilter>();
            _gridFilter.sharedMesh = _gridMesh;
            var gridMr = gridGo.AddComponent<MeshRenderer>();
            gridMr.sharedMaterial = _gridMat;
            gridMr.shadowCastingMode = ShadowCastingMode.Off;
            gridMr.receiveShadows = false;

            // Layer 3a: Factory exit direction chevron arrow
            var arrowGo = new GameObject("ExitDirectionArrow");
            arrowGo.transform.SetParent(_root.transform, false);
            _arrowMesh = new Mesh { name = "CNC_BuildExitArrowMesh" };
            _arrowMesh.MarkDynamic();
            _arrowFilter = arrowGo.AddComponent<MeshFilter>();
            _arrowFilter.sharedMesh = _arrowMesh;
            var arrowMr = arrowGo.AddComponent<MeshRenderer>();
            arrowMr.sharedMaterial = _gridMat;
            arrowMr.shadowCastingMode = ShadowCastingMode.Off;
            arrowMr.receiveShadows = false;

            // Layer 3b: Defense turret weapon range ring
            var ringGo = new GameObject("WeaponRangeRing");
            ringGo.transform.SetParent(_root.transform, false);
            _rangeRingMesh = new Mesh { name = "CNC_BuildRangeRingMesh" };
            _rangeRingMesh.MarkDynamic();
            _rangeRingFilter = ringGo.AddComponent<MeshFilter>();
            _rangeRingFilter.sharedMesh = _rangeRingMesh;
            var ringMr = ringGo.AddComponent<MeshRenderer>();
            ringMr.sharedMaterial = _gridMat;
            ringMr.shadowCastingMode = ShadowCastingMode.Off;
            ringMr.receiveShadows = false;
        }

        private async System.Threading.Tasks.Task LoadRealHologramModelAsync(EntitySpec spec, int houseSlot, int gen)
        {
            try
            {
                if (_assets == null || _world?.Database?.Models == null || string.IsNullOrWhiteSpace(spec.ModelId))
                    return;
                if (!_world.Database.Models.TryGetById(spec.ModelId, out var modelSpec))
                    return;

                var go = await _assets.InstantiateModelAsync(
                    modelSpec, _materials, houseSlot, _modelPivot, $"GhostModel_{spec.Id}");

                if (_disposed || gen != _loadGeneration || _root == null || !_root.activeSelf || go == null)
                {
                    if (go != null) UnityObjectReleaser.Release(go);
                    return;
                }

                // Strip colliders & animation drivers; clone each submesh's real PBR textures & faction paint
                // into our 2-pass RA3 placement ghost shader (Depth Prepass + translucent real-color forward pass).
                var cols = go.GetComponentsInChildren<Collider>(includeInactive: true);
                for (int i = 0; i < cols.Length; i++) UnityObjectReleaser.Release(cols[i]);

                var anims = go.GetComponentsInChildren<Animation>(includeInactive: true);
                for (int i = 0; i < anims.Length; i++) anims[i].enabled = false;

                ReleaseGhostMaterials();
                var clonedBySrc = new Dictionary<Material, Material>(8);
                var renderers = go.GetComponentsInChildren<Renderer>(includeInactive: true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    var r = renderers[i];
                    if (r == null) continue;
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    r.receiveShadows = false;
                    var srcMats = r.sharedMaterials;
                    int matCount = Math.Max(1, srcMats != null ? srcMats.Length : 1);
                    var ghostMats = new Material[matCount];
                    for (int m = 0; m < matCount; m++)
                    {
                        Material src = (srcMats != null && m < srcMats.Length) ? srcMats[m] : null;
                        if (src != null && clonedBySrc.TryGetValue(src, out var cachedGhost))
                        {
                            ghostMats[m] = cachedGhost;
                            continue;
                        }

                        var gMat = CreateTexturedGhostMaterial(src, spec.Id);
                        if (src != null) clonedBySrc[src] = gMat;
                        _activeGhostMaterials.Add(gMat);
                        ghostMats[m] = gMat;
                    }
                    r.sharedMaterials = ghostMats;
                }

                ApplyValidityToGhostMaterials(_lastOverallValid);

                go.transform.localPosition = Vector3.zero;
                go.transform.localRotation = Quaternion.identity;
                go.SetActive(true);
                _modelInstance = go;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[CNC-GHOST] Failed loading 3D hologram for '{spec?.Id}': {ex.Message}");
            }
        }

        private Material CreateTexturedGhostMaterial(Material src, string specId)
        {
            var mat = new Material(_ghostShader)
            {
                name = src != null ? $"CNC_Ghost_{specId}_{src.name}" : $"CNC_Ghost_{specId}"
            };

            Texture baseTex = null;
            Vector2 baseScale = Vector2.one;
            Vector2 baseOffset = Vector2.zero;
            Color baseCol = Color.white;
            Texture houseMask = null;
            Color housePrimary = new Color(0.18f, 0.52f, 0.94f, 1f);
            Color houseAccent = new Color(0.08f, 0.24f, 0.50f, 1f);
            float alphaCutoff = 0f;
            float cullMode = (float)CullMode.Back;

            if (src != null)
            {
                if (src.HasProperty(CncShaderIds.BaseMap))
                {
                    baseTex = src.GetTexture(CncShaderIds.BaseMap);
                    baseScale = src.GetTextureScale(CncShaderIds.BaseMap);
                    baseOffset = src.GetTextureOffset(CncShaderIds.BaseMap);
                }
                else if (src.mainTexture != null)
                {
                    baseTex = src.mainTexture;
                }

                if (src.HasProperty(CncShaderIds.BaseColor)) baseCol = src.GetColor(CncShaderIds.BaseColor);
                if (src.HasProperty(CncShaderIds.HouseMaskMap)) houseMask = src.GetTexture(CncShaderIds.HouseMaskMap);
                if (src.HasProperty(CncShaderIds.HouseColorPrimary)) housePrimary = src.GetColor(CncShaderIds.HouseColorPrimary);
                if (src.HasProperty(CncShaderIds.HouseColorAccent)) houseAccent = src.GetColor(CncShaderIds.HouseColorAccent);
                if (src.HasProperty(CncShaderIds.AlphaCutoff)) alphaCutoff = src.GetFloat(CncShaderIds.AlphaCutoff);
                if (src.HasProperty(CncShaderIds.Cull)) cullMode = src.GetFloat(CncShaderIds.Cull);
            }

            if (_usingCustomGhostShader)
            {
                if (baseTex != null && mat.HasProperty(CncShaderIds.BaseMap))
                {
                    mat.SetTexture(CncShaderIds.BaseMap, baseTex);
                    mat.SetTextureScale(CncShaderIds.BaseMap, baseScale);
                    mat.SetTextureOffset(CncShaderIds.BaseMap, baseOffset);
                }
                if (mat.HasProperty(CncShaderIds.BaseColor)) mat.SetColor(CncShaderIds.BaseColor, baseCol);
                if (houseMask != null && mat.HasProperty(CncShaderIds.HouseMaskMap)) mat.SetTexture(CncShaderIds.HouseMaskMap, houseMask);
                if (mat.HasProperty(CncShaderIds.HouseColorPrimary)) mat.SetColor(CncShaderIds.HouseColorPrimary, housePrimary);
                if (mat.HasProperty(CncShaderIds.HouseColorAccent)) mat.SetColor(CncShaderIds.HouseColorAccent, houseAccent);
                if (mat.HasProperty(CncShaderIds.AlphaCutoff)) mat.SetFloat(CncShaderIds.AlphaCutoff, alphaCutoff);
                if (mat.HasProperty(CncShaderIds.Cull)) mat.SetFloat(CncShaderIds.Cull, cullMode);
                if (mat.HasProperty(TintColorId)) mat.SetColor(TintColorId, InvalidTintColor);
                if (mat.HasProperty(GhostAlphaId)) mat.SetFloat(GhostAlphaId, 0.68f);
                if (mat.HasProperty(IsInvalidId)) mat.SetFloat(IsInvalidId, _lastOverallValid ? 0f : 1f);
            }
            else
            {
                if (baseTex != null && mat.HasProperty(CncShaderIds.BaseMap))
                {
                    mat.SetTexture(CncShaderIds.BaseMap, baseTex);
                    mat.SetTextureScale(CncShaderIds.BaseMap, baseScale);
                    mat.SetTextureOffset(CncShaderIds.BaseMap, baseOffset);
                }
                ConfigureTransparentFallback(mat, _lastOverallValid ? FallbackValidTint : FallbackInvalidTint, (int)RenderQueue.Transparent + 20);
            }

            return mat;
        }

        private void ReleaseGhostMaterials()
        {
            for (int i = 0; i < _activeGhostMaterials.Count; i++)
            {
                if (_activeGhostMaterials[i] != null)
                {
                    UnityObjectReleaser.Release(_activeGhostMaterials[i]);
                }
            }
            _activeGhostMaterials.Clear();
        }

        private void RebuildAuxiliaryVisuals(EntitySpec spec)
        {
            if (_arrowFilter != null)
            {
                bool showArrow = IsProductionOrHub(spec);
                _arrowFilter.gameObject.SetActive(showArrow);
            }

            if (_rangeRingFilter != null)
            {
                float rangeM = ResolvePrimaryWeaponRange(spec);
                _rangeRingFilter.gameObject.SetActive(rangeM > 2f);
            }
        }

        private void UpdatePerCellFootprintGrid(Float3 center, float cardinalYaw, bool enforceBuildRadius, int ownerSeatId)
        {
            if (_gridMesh == null || _world?.Map == null || _activeSpec == null) return;

            var terrain = _world.Map.Terrain;
            var nav = _world.Map.Nav;
            float cellSize = Math.Max(0.25f, _world.Map.Spec.Bounds?.CellSizeMeters ?? 1f);
            SimulationWorld.GetRotatedStructureFootprintMeters(_activeSpec, cardinalYaw, out float wm, out float hm);

            // Group footprint into crisp 2m x 2m tactical tiles (matching 2m placement snap!)
            const float TileSize = 2.0f;
            int tilesX = Math.Max(1, Mathf.RoundToInt(wm / TileSize));
            int tilesZ = Math.Max(1, Mathf.RoundToInt(hm / TileSize));
            int tileCount = tilesX * tilesZ;
            int vertCount = tileCount * 4;
            int triIdxCount = tileCount * 6;

            bool needRebuildTopo = tileCount != _gridTileCount || _gridVerts.Length != vertCount;
            if (needRebuildTopo)
            {
                _gridTileCount = tileCount;
                _gridVerts = new Vector3[vertCount];
                _gridColors = new Color32[vertCount];
                _gridTris = new int[triIdxCount];
                for (int t = 0; t < tileCount; t++)
                {
                    int v = t * 4;
                    int idx = t * 6;
                    _gridTris[idx + 0] = v + 0;
                    _gridTris[idx + 1] = v + 2;
                    _gridTris[idx + 2] = v + 1;
                    _gridTris[idx + 3] = v + 1;
                    _gridTris[idx + 4] = v + 2;
                    _gridTris[idx + 5] = v + 3;
                }
            }

            bool onWater = string.Equals(_activeSpec.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
            string elevDomain = onWater ? "Naval" : "Land";
            bool withinRadius = !enforceBuildRadius || _world.IsWithinBuildRadius(ownerSeatId, center);
            int subCellsPerTile = Math.Max(1, Mathf.RoundToInt(TileSize / cellSize));

            float startX = -tilesX * TileSize * 0.5f;
            float startZ = -tilesZ * TileSize * 0.5f;
            const float Inset = 0.14f;
            const float LiftY = 0.16f;

            int ti = 0;
            for (int tz = 0; tz < tilesZ; tz++)
            {
                float lz0 = startZ + tz * TileSize + Inset;
                float lz1 = startZ + (tz + 1) * TileSize - Inset;
                float tileCenterZ = center.Z + startZ + (tz + 0.5f) * TileSize;

                for (int tx = 0; tx < tilesX; tx++)
                {
                    float lx0 = startX + tx * TileSize + Inset;
                    float lx1 = startX + (tx + 1) * TileSize - Inset;
                    float tileCenterX = center.X + startX + (tx + 0.5f) * TileSize;

                    var tileNavCell = terrain.WorldToCell(tileCenterX, tileCenterZ);
                    bool tileLegal = nav.CanPlaceFootprint(tileNavCell, subCellsPerTile, subCellsPerTile, onWater);

                    Color32 col = !tileLegal
                        ? TileInvalidCol
                        : (!withinRadius ? TileOutOfRadiusCol : TileValidCol);

                    // Sample terrain elevation at each tile corner so the grid drapes cleanly over coastal slopes
                    float y00 = GridPathfinder.SampleDomainElevation(terrain, elevDomain, center.X + lx0, center.Z + lz0) - center.Y + LiftY;
                    float y10 = GridPathfinder.SampleDomainElevation(terrain, elevDomain, center.X + lx1, center.Z + lz0) - center.Y + LiftY;
                    float y01 = GridPathfinder.SampleDomainElevation(terrain, elevDomain, center.X + lx0, center.Z + lz1) - center.Y + LiftY;
                    float y11 = GridPathfinder.SampleDomainElevation(terrain, elevDomain, center.X + lx1, center.Z + lz1) - center.Y + LiftY;

                    int v = ti * 4;
                    _gridVerts[v + 0] = new Vector3(lx0, y00, lz0);
                    _gridVerts[v + 1] = new Vector3(lx1, y10, lz0);
                    _gridVerts[v + 2] = new Vector3(lx0, y01, lz1);
                    _gridVerts[v + 3] = new Vector3(lx1, y11, lz1);

                    _gridColors[v + 0] = col;
                    _gridColors[v + 1] = col;
                    _gridColors[v + 2] = col;
                    _gridColors[v + 3] = col;
                    ti++;
                }
            }

            if (needRebuildTopo) _gridMesh.Clear();
            _gridMesh.vertices = _gridVerts;
            _gridMesh.colors32 = _gridColors;
            if (needRebuildTopo) _gridMesh.triangles = _gridTris;
            _gridMesh.RecalculateBounds();
        }

        private void UpdateExitArrowVisual(Float3 center, float visualYawDeg, bool overallValid)
        {
            if (_arrowFilter == null || !_arrowFilter.gameObject.activeSelf || _activeSpec == null) return;

            SimulationWorld.GetStructureFootprintMeters(_activeSpec, out _, out float baseH);
            float forwardDist = baseH * 0.5f + 2.3f;
            float rad = visualYawDeg * Mathf.Deg2Rad;
            float sinA = Mathf.Sin(rad);
            float cosA = Mathf.Cos(rad);

            // Local +Z exit chevron (shaft + sharp arrowhead pointing in rollout direction)
            Vector2[] localPts =
            {
                new Vector2(-0.95f, forwardDist - 0.85f),
                new Vector2( 0.95f, forwardDist - 0.85f),
                new Vector2(-0.95f, forwardDist + 0.65f),
                new Vector2( 0.95f, forwardDist + 0.65f),
                new Vector2(-2.20f, forwardDist + 0.65f),
                new Vector2( 2.20f, forwardDist + 0.65f),
                new Vector2( 0.00f, forwardDist + 2.95f)
            };

            var terrain = _world.Map.Terrain;
            bool onWater = string.Equals(_activeSpec.Locomotor?.Domain, "Naval", StringComparison.OrdinalIgnoreCase);
            string elevDomain = onWater ? "Naval" : "Land";

            var verts = new Vector3[localPts.Length];
            var cols = new Color32[localPts.Length];
            Color32 col = overallValid ? ArrowValidCol : ArrowInvalidCol;
            for (int i = 0; i < localPts.Length; i++)
            {
                float lx = localPts[i].x;
                float lz = localPts[i].y;
                float wx = lx * cosA + lz * sinA;
                float wz = -lx * sinA + lz * cosA;
                float wy = GridPathfinder.SampleDomainElevation(terrain, elevDomain, center.X + wx, center.Z + wz) - center.Y + 0.24f;
                verts[i] = new Vector3(wx, wy, wz);
                cols[i] = col;
            }

            _arrowMesh.Clear();
            _arrowMesh.vertices = verts;
            _arrowMesh.colors32 = cols;
            _arrowMesh.triangles = new[] { 0, 2, 1, 1, 2, 3, 4, 6, 5 };
            _arrowMesh.RecalculateBounds();
        }

        private void UpdateRangeRingVisual(Float3 center)
        {
            if (_rangeRingFilter == null || !_rangeRingFilter.gameObject.activeSelf || _activeSpec == null) return;
            float rangeM = ResolvePrimaryWeaponRange(_activeSpec);
            if (rangeM <= 2f) return;

            const int Segs = 64;
            float innerR = Math.Max(0.5f, rangeM - 0.45f);
            float outerR = rangeM + 0.15f;
            var verts = new Vector3[Segs * 2];
            var cols = new Color32[Segs * 2];
            var tris = new int[Segs * 6];
            var terrain = _world.Map.Terrain;

            for (int i = 0; i < Segs; i++)
            {
                float ang = (i / (float)Segs) * Mathf.PI * 2f;
                float ca = Mathf.Cos(ang);
                float sa = Mathf.Sin(ang);
                float ix = ca * innerR, iz = sa * innerR;
                float ox = ca * outerR, oz = sa * outerR;
                float iy = GridPathfinder.SampleDomainElevation(terrain, "Amphibious", center.X + ix, center.Z + iz) - center.Y + 0.22f;
                float oy = GridPathfinder.SampleDomainElevation(terrain, "Amphibious", center.X + ox, center.Z + oz) - center.Y + 0.22f;

                verts[i * 2 + 0] = new Vector3(ix, iy, iz);
                verts[i * 2 + 1] = new Vector3(ox, oy, oz);
                cols[i * 2 + 0] = RangeRingCol;
                cols[i * 2 + 1] = RangeRingCol;

                int next = (i + 1) % Segs;
                int t = i * 6;
                tris[t + 0] = i * 2 + 0;
                tris[t + 1] = i * 2 + 1;
                tris[t + 2] = next * 2 + 1;
                tris[t + 3] = i * 2 + 0;
                tris[t + 4] = next * 2 + 1;
                tris[t + 5] = next * 2 + 0;
            }

            _rangeRingMesh.Clear();
            _rangeRingMesh.vertices = verts;
            _rangeRingMesh.colors32 = cols;
            _rangeRingMesh.triangles = tris;
            _rangeRingMesh.RecalculateBounds();
        }

        private bool IsProductionOrHub(EntitySpec spec)
        {
            if (spec == null) return false;
            if (spec.FactoryExitStartOffset != null || spec.FactoryRallyOffset != null) return true;
            return SimulationWorld.IsConstructionYard(spec) ||
                   SimulationWorld.HasEntityTag(spec, "Production") ||
                   SimulationWorld.HasEntityTag(spec, "VehicleFactory") ||
                   SimulationWorld.HasEntityTag(spec, "InfantryFactory") ||
                   SimulationWorld.HasEntityTag(spec, "NavalFactory");
        }

        private float ResolvePrimaryWeaponRange(EntitySpec spec)
        {
            if (spec?.WeaponIds == null || spec.WeaponIds.Count == 0 || _world?.Database?.Weapons == null) return 0f;
            return _world.Database.Weapons.TryGetById(spec.WeaponIds[0], out var wpn) ? wpn.MaxRangeMeters : 0f;
        }

        private void ReleaseModelInstance()
        {
            if (_modelInstance != null)
            {
                UnityObjectReleaser.Release(_modelInstance);
                _modelInstance = null;
            }
            ReleaseGhostMaterials();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _loadGeneration++;
            ReleaseModelInstance();
            if (_gridMesh != null) { UnityObjectReleaser.Release(_gridMesh); _gridMesh = null; }
            if (_arrowMesh != null) { UnityObjectReleaser.Release(_arrowMesh); _arrowMesh = null; }
            if (_rangeRingMesh != null) { UnityObjectReleaser.Release(_rangeRingMesh); _rangeRingMesh = null; }
            if (_root != null) { UnityObjectReleaser.Release(_root); _root = null; }
        }
    }
}
