using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.MapData;
using UnityEngine;

namespace Cnc.Rendering
{
    public sealed class AssembledMapView
    {
        public GameObject Root { get; }
        public int TerrainChunkCount { get; }
        public int RoadRibbonCount { get; }
        public int ScatteredInstanceCount { get; }
        public Material TerrainMaterial { get; }
        public Material WaterMaterial { get; }
        public ScatterPoolInstancer ScatterInstancer { get; }
        public ResourceVeinCarpetRenderer VeinCarpet { get; }

        public AssembledMapView(
            GameObject root,
            int chunkCount,
            int roadCount,
            int scatterCount,
            Material terrainMat,
            Material waterMat,
            ScatterPoolInstancer scatterInstancer,
            ResourceVeinCarpetRenderer veinCarpet)
        {
            Root = root;
            TerrainChunkCount = chunkCount;
            RoadRibbonCount = roadCount;
            ScatteredInstanceCount = scatterCount;
            TerrainMaterial = terrainMat;
            WaterMaterial = waterMat;
            ScatterInstancer = scatterInstancer;
            VeinCarpet = veinCarpet;
        }
    }

    /// <summary>
    /// Stateless runtime 3D map assembler driven 100% by LoadedMapPackage + BiomeSpec.
    /// Generates chunked terrain meshes (using ITerrainSampler), physical water surfaces,
    /// ground-conforming spline road decals, and GPU-instanced prop batches inside a DisposableScope.
    /// </summary>
    public static class MapViewAssembler
    {
        public static async Task<AssembledMapView> AssembleAsync(
            LoadedMapPackage map,
            ContentDatabase db,
            AssetProvider assets,
            MaterialPool materials,
            Transform parent,
            DisposableScope scope)
        {
            if (map == null) throw new ArgumentNullException(nameof(map));
            if (db == null) throw new ArgumentNullException(nameof(db));
            if (assets == null) throw new ArgumentNullException(nameof(assets));
            if (materials == null) throw new ArgumentNullException(nameof(materials));
            if (scope == null) throw new ArgumentNullException(nameof(scope));

            var root = new GameObject($"MapView_{map.Spec.Id}");
            if (parent != null) root.transform.SetParent(parent, false);
            scope.Track(root, UnityObjectReleaser.Release);

            db.Biomes.TryGetById(map.Spec.BiomeId, out var biome);
            biome ??= db.Biomes.Count > 0 ? db.Biomes[0] : new BiomeSpec { Id = "default" };

            Texture2D splatTex;
            if (map.SynthesizedSplat != null && map.SynthesizedSplat.Rgba32Bytes != null)
            {
                splatTex = new Texture2D(
                    map.SynthesizedSplat.Width,
                    map.SynthesizedSplat.Height,
                    TextureFormat.RGBA32,
                    mipChain: true,
                    linear: true)
                {
                    name = $"SynthesizedSplat_{map.Spec.Id}",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear
                };
                splatTex.SetPixelData(map.SynthesizedSplat.Rgba32Bytes, mipLevel: 0);
                splatTex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
                scope.Track(splatTex, UnityObjectReleaser.Release);
            }
            else
            {
                string splatUri = MapPackageLoader.CombineVirtual(map.MapFolderRelative, map.Spec.DataFiles?.SplatMask ?? "splat_biomes.png");
                splatTex = await assets.LoadTextureAsync(splatUri, srgb: false, TextureFallbackKind.White);
                splatTex.wrapMode = TextureWrapMode.Clamp;
            }

            var bounds = map.Spec.Bounds ?? new MapBoundsSpec();
            var terrainMat = await materials.BuildTerrainMaterialAsync(biome, splatTex, bounds.WaterLevelMeters);

            // 1. Chunked terrain meshes + wide seamless outer landscape apron (scales with grand 512m+ maps!)
            int chunkCount = BuildTerrainChunks(map, terrainMat, root.transform, scope);
            float outerApronMeters = Mathf.Max(260f, bounds.WidthMeters * 0.6f);
            BuildOuterTerrainApron(map, terrainMat, outerApronMeters, root.transform, scope);

            // 2. Global sea plane + any local water bodies
            Material waterMat = null;
            if (bounds.HasWater)
            {
                waterMat = await materials.BuildWaterMaterialAsync(biome);
                var seaMesh = BuildSubdividedPlaneMesh(
                    bounds.WidthMeters + outerApronMeters * 2f,
                    bounds.HeightMeters + outerApronMeters * 2f,
                    180, scope, "SeaPlaneMesh");
                CreateStaticObject("Water_SeaPlane", seaMesh, waterMat, root.transform,
                    new Vector3(0f, bounds.WaterLevelMeters, 0f), castShadows: false, scope);
            }

            if (map.Spec.WaterBodies != null && map.Spec.WaterBodies.Count > 0)
            {
                waterMat ??= await materials.BuildWaterMaterialAsync(biome);
                for (int i = 0; i < map.Spec.WaterBodies.Count; i++)
                {
                    var wb = map.Spec.WaterBodies[i];
                    float cx = (wb.Bounds.MinX + wb.Bounds.MaxX) * 0.5f;
                    float cz = (wb.Bounds.MinZ + wb.Bounds.MaxZ) * 0.5f;
                    var lakeMesh = BuildSubdividedPlaneMesh(Mathf.Max(2f, wb.Bounds.Width), Mathf.Max(2f, wb.Bounds.Height), 12, scope, $"WaterBody_{wb.Id}");
                    CreateStaticObject($"WaterBody_{wb.Id}", lakeMesh, waterMat, root.transform,
                        new Vector3(cx, wb.WaterLevelMeters, cz), castShadows: false, scope);
                }
            }

            // 3. Ground-conforming spline road ribbons
            int roadCount = 0;
            if (map.Spec.Roads != null)
            {
                for (int i = 0; i < map.Spec.Roads.Count; i++)
                {
                    var road = map.Spec.Roads[i];
                    if (road.PointsXZ == null || road.PointsXZ.Count < 2) continue;
                    string matId = "mat_road_asphalt_decal";
                    if (!string.IsNullOrEmpty(road.FxId) && db.Fx.TryGetById(road.FxId, out var fxSpec) && !string.IsNullOrEmpty(fxSpec.MaterialId))
                    {
                        matId = fxSpec.MaterialId;
                    }

                    var roadMat = await materials.GetOrCreateUnitMaterialAsync(matId, houseColorSlot: 0);
                    var roadMesh = BuildRoadRibbonMesh(road, map.Terrain, scope);
                    CreateStaticObject($"Road_{road.Id}", roadMesh, roadMat, root.transform, Vector3.zero, castShadows: false, scope);
                    roadCount++;
                }
            }

            // 4. Placed props (grouped under a single static props root for batching)
            if (map.Spec.PlacedProps != null && map.Spec.PlacedProps.Count > 0)
            {
                var propsRoot = new GameObject("PlacedProps");
                propsRoot.transform.SetParent(root.transform, false);
                var batchCandidates = new List<GameObject>(map.Spec.PlacedProps.Count);

                for (int i = 0; i < map.Spec.PlacedProps.Count; i++)
                {
                    var prop = map.Spec.PlacedProps[i];
                    db.Models.TryGetById(prop.ModelId, out var mSpec);
                    var go = await assets.InstantiateModelAsync(mSpec, materials, houseColorSlot: 0, propsRoot.transform, $"Prop_{i}_{prop.ModelId}");
                    if (go == null || scope.IsDisposed) continue;
                    float px = prop.Position != null && prop.Position.Length >= 1 ? prop.Position[0] : 0f;
                    float yOff = prop.Position != null && prop.Position.Length >= 2 ? prop.Position[1] : 0f;
                    float pz = prop.Position != null && prop.Position.Length >= 3 ? prop.Position[2] : 0f;
                    float py = SampleSmoothVisualHeight(map.Terrain, px, pz) + yOff;
                    go.transform.localPosition = new Vector3(px, py, pz);
                    go.transform.localRotation = Quaternion.Euler(0f, prop.YawDeg, 0f);
                    go.transform.localScale = Vector3.one * Mathf.Max(0.1f, prop.Scale);
                    batchCandidates.Add(go);
                }

                // Safely static-batch readable opaque prop meshes to cut CPU render & shadow draw calls by ~10x.
                var readableBatch = new List<GameObject>(batchCandidates.Count);
                for (int i = 0; i < batchCandidates.Count; i++)
                {
                    var mfs = batchCandidates[i].GetComponentsInChildren<MeshFilter>(includeInactive: false);
                    for (int j = 0; j < mfs.Length; j++)
                    {
                        if (mfs[j].sharedMesh != null && mfs[j].sharedMesh.isReadable)
                        {
                            readableBatch.Add(mfs[j].gameObject);
                        }
                    }
                }
                if (readableBatch.Count > 1)
                {
                    StaticBatchingUtility.Combine(readableBatch.ToArray(), propsRoot);
                }
            }

            // 5. GPU-instanced biome scatter pools (trees / rocks / boulders)
            var scatterInstancer = root.AddComponent<ScatterPoolInstancer>();
            await scatterInstancer.BuildFromBiomeAsync(biome, map, db, assets, materials, scope);

            // 6. GPU-instanced fine RA2 gold & rich gem ore carpets synchronized with ResourceNodes
            var veinCarpet = root.AddComponent<ResourceVeinCarpetRenderer>();
            await veinCarpet.BuildAsync(map, db, assets, materials);

            return new AssembledMapView(
                root, chunkCount, roadCount, scatterInstancer.TotalInstanceCount, terrainMat, waterMat, scatterInstancer, veinCarpet);
        }

        private static int BuildTerrainChunks(LoadedMapPackage map, Material terrainMat, Transform parent, DisposableScope scope)
        {
            var bounds = map.Spec.Bounds ?? new MapBoundsSpec();
            float totalW = bounds.WidthMeters;
            float totalH = bounds.HeightMeters;
            float chunkSize = Mathf.Max(16f, bounds.ChunkSizeMeters);

            int chunksX = Mathf.Max(1, Mathf.CeilToInt(totalW / chunkSize));
            int chunksZ = Mathf.Max(1, Mathf.CeilToInt(totalH / chunkSize));
            float halfW = totalW * 0.5f;
            float halfH = totalH * 0.5f;
            // Adaptive per-chunk mesh resolution: supports 512m+ grand maps at full 2m cliff crispness with only 64 chunks!
            float visualStep = Mathf.Min(Mathf.Max(1f, bounds.CellSizeMeters), 1f);
            int vertsPerSide = Mathf.Clamp(Mathf.RoundToInt(chunkSize / visualStep) + 1, 17, 65);

            int built = 0;
            for (int cz = 0; cz < chunksZ; cz++)
            {
                float zMin = -halfH + cz * chunkSize;
                float zMax = Mathf.Min(halfH, zMin + chunkSize);

                for (int cx = 0; cx < chunksX; cx++)
                {
                    float xMin = -halfW + cx * chunkSize;
                    float xMax = Mathf.Min(halfW, xMin + chunkSize);

                    var mesh = new Mesh { name = $"TerrainChunk_{cx}_{cz}" };
                    scope.Track(mesh, UnityObjectReleaser.Release);

                    var verts = new Vector3[vertsPerSide * vertsPerSide];
                    var norms = new Vector3[vertsPerSide * vertsPerSide];
                    var uvs = new Vector2[vertsPerSide * vertsPerSide];

                    for (int iz = 0; iz < vertsPerSide; iz++)
                    {
                        float tz = (float)iz / (vertsPerSide - 1);
                        float wz = Mathf.Lerp(zMin, zMax, tz);
                        float v = (wz + halfH) / totalH;

                        for (int ix = 0; ix < vertsPerSide; ix++)
                        {
                            float tx = (float)ix / (vertsPerSide - 1);
                            float wx = Mathf.Lerp(xMin, xMax, tx);
                            float u = (wx + halfW) / totalW;

                            float wy = SampleSmoothVisualHeight(map.Terrain, wx, wz);
                            var wn = SampleSmoothVisualNormal(map.Terrain, wx, wz);
                            int idx = iz * vertsPerSide + ix;
                            verts[idx] = new Vector3(wx, wy, wz);
                            norms[idx] = wn;
                            uvs[idx] = new Vector2(u, v);
                        }
                    }

                    var tris = new int[(vertsPerSide - 1) * (vertsPerSide - 1) * 6];
                    int t = 0;
                    for (int iz = 0; iz < vertsPerSide - 1; iz++)
                    {
                        for (int ix = 0; ix < vertsPerSide - 1; ix++)
                        {
                            int i00 = iz * vertsPerSide + ix;
                            int i10 = i00 + 1;
                            int i01 = i00 + vertsPerSide;
                            int i11 = i01 + 1;
                            tris[t++] = i00; tris[t++] = i01; tris[t++] = i10;
                            tris[t++] = i10; tris[t++] = i01; tris[t++] = i11;
                        }
                    }

                    mesh.vertices = verts;
                    mesh.normals = norms;
                    mesh.uv = uvs;
                    mesh.triangles = tris;
                    mesh.RecalculateTangents();
                    mesh.RecalculateBounds();

                    var go = CreateStaticObject($"TerrainChunk_{cx}_{cz}", mesh, terrainMat, parent, Vector3.zero, castShadows: true, scope);
                    var col = go.AddComponent<MeshCollider>();
                    col.sharedMesh = mesh;
                    built++;
                }
            }

            return built;
        }

        private static void BuildOuterTerrainApron(
            LoadedMapPackage map,
            Material terrainMat,
            float apronWidth,
            Transform parent,
            DisposableScope scope)
        {
            var bounds = map.Spec.Bounds ?? new MapBoundsSpec();
            float totalW = bounds.WidthMeters;
            float totalH = bounds.HeightMeters;
            float halfW = totalW * 0.5f;
            float halfH = totalH * 0.5f;
            float outW = halfW + apronWidth;
            float outH = halfH + apronWidth;

            // Match inner terrain chunk edge vertex density along map perimeter & cleanly fill corners.
            float visualStep = Mathf.Min(Mathf.Max(1f, bounds.CellSizeMeters), 1f);
            int edgeVertsX = Mathf.Clamp(Mathf.RoundToInt(totalW / visualStep) + 1, 65, 513);
            int edgeVertsZ = Mathf.Clamp(Mathf.RoundToInt(totalH / visualStep) + 1, 65, 513);

            BuildApronStrip("Apron_South", -halfW, halfW, -outH, -halfH, edgeVertsX, 13, halfW, halfH, totalW, totalH, map.Terrain, terrainMat, parent, scope);
            BuildApronStrip("Apron_North", -halfW, halfW, halfH, outH, edgeVertsX, 13, halfW, halfH, totalW, totalH, map.Terrain, terrainMat, parent, scope);
            BuildApronStrip("Apron_West", -outW, -halfW, -halfH, halfH, 13, edgeVertsZ, halfW, halfH, totalW, totalH, map.Terrain, terrainMat, parent, scope);
            BuildApronStrip("Apron_East", halfW, outW, -halfH, halfH, 13, edgeVertsZ, halfW, halfH, totalW, totalH, map.Terrain, terrainMat, parent, scope);

            BuildApronStrip("Apron_SW", -outW, -halfW, -outH, -halfH, 13, 13, halfW, halfH, totalW, totalH, map.Terrain, terrainMat, parent, scope);
            BuildApronStrip("Apron_SE", halfW, outW, -outH, -halfH, 13, 13, halfW, halfH, totalW, totalH, map.Terrain, terrainMat, parent, scope);
            BuildApronStrip("Apron_NW", -outW, -halfW, halfH, outH, 13, 13, halfW, halfH, totalW, totalH, map.Terrain, terrainMat, parent, scope);
            BuildApronStrip("Apron_NE", halfW, outW, halfH, outH, 13, 13, halfW, halfH, totalW, totalH, map.Terrain, terrainMat, parent, scope);
        }

        private static void BuildApronStrip(
            string name,
            float xMin, float xMax, float zMin, float zMax,
            int vxCount, int vzCount,
            float halfW, float halfH, float totalW, float totalH,
            ITerrainSampler terrain,
            Material terrainMat,
            Transform parent,
            DisposableScope scope)
        {
            var mesh = new Mesh { name = name };
            scope.Track(mesh, UnityObjectReleaser.Release);

            var verts = new Vector3[vxCount * vzCount];
            var norms = new Vector3[vxCount * vzCount];
            var uvs = new Vector2[vxCount * vzCount];

            for (int iz = 0; iz < vzCount; iz++)
            {
                float wz = Mathf.Lerp(zMin, zMax, (float)iz / (vzCount - 1));
                float cz = Mathf.Clamp(wz, -halfH, halfH);
                float v = (cz + halfH) / totalH;

                for (int ix = 0; ix < vxCount; ix++)
                {
                    float wx = Mathf.Lerp(xMin, xMax, (float)ix / (vxCount - 1));
                    float cx = Mathf.Clamp(wx, -halfW, halfW);
                    float u = (cx + halfW) / totalW;

                    float wy = SampleSmoothVisualHeight(terrain, cx, cz);
                    var wn = SampleSmoothVisualNormal(terrain, cx, cz);

                    int idx = iz * vxCount + ix;
                    verts[idx] = new Vector3(wx, wy, wz);
                    norms[idx] = wn;
                    uvs[idx] = new Vector2(u, v);
                }
            }

            var tris = new int[(vxCount - 1) * (vzCount - 1) * 6];
            int t = 0;
            for (int iz = 0; iz < vzCount - 1; iz++)
            {
                for (int ix = 0; ix < vxCount - 1; ix++)
                {
                    int i00 = iz * vxCount + ix;
                    int i10 = i00 + 1;
                    int i01 = i00 + vxCount;
                    int i11 = i01 + 1;
                    tris[t++] = i00; tris[t++] = i01; tris[t++] = i10;
                    tris[t++] = i10; tris[t++] = i01; tris[t++] = i11;
                }
            }

            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            CreateStaticObject(name, mesh, terrainMat, parent, Vector3.zero, castShadows: false, scope);
        }

        private static Mesh BuildRoadRibbonMesh(MapRoadSpec road, ITerrainSampler terrain, DisposableScope scope)
        {
            var mesh = new Mesh { name = $"RoadMesh_{road.Id}" };
            scope.Track(mesh, UnityObjectReleaser.Release);

            var sampledPts = new List<Vector2>();
            for (int i = 0; i < road.PointsXZ.Count - 1; i++)
            {
                var p0 = new Vector2(road.PointsXZ[i][0], road.PointsXZ[i][1]);
                var p1 = new Vector2(road.PointsXZ[i + 1][0], road.PointsXZ[i + 1][1]);
                int steps = Mathf.Max(2, Mathf.CeilToInt(Vector2.Distance(p0, p1) / 3f));
                for (int s = 0; s < steps; s++)
                {
                    if (i > 0 && s == 0) continue;
                    sampledPts.Add(Vector2.Lerp(p0, p1, (float)s / steps));
                }
            }
            var last = road.PointsXZ[road.PointsXZ.Count - 1];
            sampledPts.Add(new Vector2(last[0], last[1]));

            float halfWidth = Mathf.Max(1f, road.WidthMeters) * 0.5f;
            var verts = new Vector3[sampledPts.Count * 2];
            var uvs = new Vector2[sampledPts.Count * 2];
            float distAccum = 0f;

            for (int i = 0; i < sampledPts.Count; i++)
            {
                Vector2 prev = sampledPts[Mathf.Max(0, i - 1)];
                Vector2 next = sampledPts[Mathf.Min(sampledPts.Count - 1, i + 1)];
                Vector2 tangent = (next - prev).normalized;
                if (tangent.sqrMagnitude < 1e-4f) tangent = Vector2.up;
                Vector2 right = new Vector2(tangent.y, -tangent.x);

                if (i > 0) distAccum += Vector2.Distance(sampledPts[i - 1], sampledPts[i]);

                Vector2 leftPt = sampledPts[i] - right * halfWidth;
                Vector2 rightPt = sampledPts[i] + right * halfWidth;

                verts[i * 2] = new Vector3(leftPt.x, terrain.SampleHeight(leftPt.x, leftPt.y) + 0.08f, leftPt.y);
                verts[i * 2 + 1] = new Vector3(rightPt.x, terrain.SampleHeight(rightPt.x, rightPt.y) + 0.08f, rightPt.y);
                uvs[i * 2] = new Vector2(0f, distAccum / Mathf.Max(1f, road.WidthMeters));
                uvs[i * 2 + 1] = new Vector2(1f, distAccum / Mathf.Max(1f, road.WidthMeters));
            }

            var tris = new int[(sampledPts.Count - 1) * 6];
            int t = 0;
            for (int i = 0; i < sampledPts.Count - 1; i++)
            {
                int v0 = i * 2;
                int v1 = v0 + 1;
                int v2 = v0 + 2;
                int v3 = v0 + 3;
                tris[t++] = v0; tris[t++] = v2; tris[t++] = v1;
                tris[t++] = v1; tris[t++] = v2; tris[t++] = v3;
            }

            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildSubdividedPlaneMesh(float width, float depth, int subdiv, DisposableScope scope, string meshName)
        {
            var mesh = new Mesh { name = meshName };
            scope.Track(mesh, UnityObjectReleaser.Release);

            int side = Mathf.Max(2, subdiv);
            var verts = new Vector3[side * side];
            var uvs = new Vector2[side * side];
            for (int z = 0; z < side; z++)
            {
                float vz = (float)z / (side - 1);
                for (int x = 0; x < side; x++)
                {
                    float vx = (float)x / (side - 1);
                    verts[z * side + x] = new Vector3((vx - 0.5f) * width, 0f, (vz - 0.5f) * depth);
                    uvs[z * side + x] = new Vector2(vx, vz);
                }
            }

            var tris = new int[(side - 1) * (side - 1) * 6];
            int t = 0;
            for (int z = 0; z < side - 1; z++)
            {
                for (int x = 0; x < side - 1; x++)
                {
                    int i00 = z * side + x;
                    int i10 = i00 + 1;
                    int i01 = i00 + side;
                    int i11 = i01 + 1;
                    tris[t++] = i00; tris[t++] = i01; tris[t++] = i10;
                    tris[t++] = i10; tris[t++] = i01; tris[t++] = i11;
                }
            }

            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>
        /// C2 uniform cubic B-spline visual sampler over the TerrainHeightGrid lattice.
        /// Eliminates 45-degree 2m diagonal staircase teeth on upper cliff crests and shorelines
        /// while preserving flat plateau elevations and steep cliff contrast without simulation mutation.
        /// </summary>
        private static float SampleSmoothVisualHeight(ITerrainSampler terrain, float wx, float wz)
        {
            int gw = Mathf.Max(2, terrain.GridWidth);
            int gh = Mathf.Max(2, terrain.GridHeight);
            float halfW = terrain.WorldWidthMeters * 0.5f;
            float halfH = terrain.WorldHeightMeters * 0.5f;
            float stepX = terrain.WorldWidthMeters / (gw - 1);
            float stepZ = terrain.WorldHeightMeters / (gh - 1);
            float gx = Mathf.Clamp((wx + halfW) / stepX, 0f, gw - 1f);
            float gz = Mathf.Clamp((wz + halfH) / stepZ, 0f, gh - 1f);

            int ix = Mathf.FloorToInt(gx);
            int iz = Mathf.FloorToInt(gz);
            EvalBSplineWeights(gx - ix, out float wx0, out float wx1, out float wx2, out float wx3);
            EvalBSplineWeights(gz - iz, out float wz0, out float wz1, out float wz2, out float wz3);

            int cx0 = Mathf.Clamp(ix - 1, 0, gw - 1);
            int cx1 = Mathf.Clamp(ix, 0, gw - 1);
            int cx2 = Mathf.Clamp(ix + 1, 0, gw - 1);
            int cx3 = Mathf.Clamp(ix + 2, 0, gw - 1);

            float lx0 = -halfW + cx0 * stepX;
            float lx1 = -halfW + cx1 * stepX;
            float lx2 = -halfW + cx2 * stepX;
            float lx3 = -halfW + cx3 * stepX;

            float sum = 0f;
            for (int dz = -1; dz <= 2; dz++)
            {
                float wzWeight = dz == -1 ? wz0 : (dz == 0 ? wz1 : (dz == 1 ? wz2 : wz3));
                int cz = Mathf.Clamp(iz + dz, 0, gh - 1);
                float lz = -halfH + cz * stepZ;
                float row = terrain.SampleHeight(lx0, lz) * wx0
                          + terrain.SampleHeight(lx1, lz) * wx1
                          + terrain.SampleHeight(lx2, lz) * wx2
                          + terrain.SampleHeight(lx3, lz) * wx3;
                sum += row * wzWeight;
            }
            return sum;
        }

        private static void EvalBSplineWeights(float t, out float w0, out float w1, out float w2, out float w3)
        {
            float t2 = t * t;
            float t3 = t2 * t;
            float omt = 1f - t;
            w0 = (omt * omt * omt) * (1f / 6f);
            w1 = (3f * t3 - 6f * t2 + 4f) * (1f / 6f);
            w2 = (-3f * t3 + 3f * t2 + 3f * t + 1f) * (1f / 6f);
            w3 = t3 * (1f / 6f);
        }

        private static Vector3 SampleSmoothVisualNormal(ITerrainSampler terrain, float wx, float wz)
        {
            const float eps = 0.5f;
            float hL = SampleSmoothVisualHeight(terrain, wx - eps, wz);
            float hR = SampleSmoothVisualHeight(terrain, wx + eps, wz);
            float hD = SampleSmoothVisualHeight(terrain, wx, wz - eps);
            float hU = SampleSmoothVisualHeight(terrain, wx, wz + eps);
            return new Vector3(hL - hR, 2f * eps, hD - hU).normalized;
        }

        private static GameObject CreateStaticObject(string name, Mesh mesh, Material mat, Transform parent, Vector3 pos, bool castShadows, DisposableScope scope)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = castShadows
                ? UnityEngine.Rendering.ShadowCastingMode.On
                : UnityEngine.Rendering.ShadowCastingMode.Off;
            return go;
        }
    }
}
