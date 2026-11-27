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
            // 向全局着色器下发当前地图水位参数，驱动 3D 护岸与桥墩水线湿石潮痕
            Shader.SetGlobalVector(CncShaderIds.GlobalWaterParams, new Vector4(bounds.WaterLevelMeters, bounds.HasWater ? 1f : 0f, 0f, 0f));
            var terrainMat = await materials.BuildTerrainMaterialAsync(biome, splatTex, bounds.WaterLevelMeters);

            // 1. Precompute separable C2 smoothed visual heightfield once (<5ms at 1025x1025), then build chunks + outer apron
            float[] smoothGrid = BuildSmoothVisualHeightGrid(map.Terrain);
            int chunkCount = BuildTerrainChunks(map, smoothGrid, terrainMat, root.transform, scope);
            float outerApronMeters = Mathf.Max(260f, bounds.WidthMeters * 0.6f);
            BuildOuterTerrainApron(map, smoothGrid, terrainMat, outerApronMeters, root.transform, scope);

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
                    float py = SampleSmoothVisualHeight(map.Terrain, smoothGrid, px, pz) + yOff;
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

            // 4.5 沿参数化群岛与跨海堤道自动装配通用砌石护岸与钢混桥梁模块，塑造硬表面微缩沙盘边缘
            await AssembleDioramaHardEdgesAsync(map, db, assets, materials, root.transform, scope);

            // 5. GPU-instanced biome scatter pools (trees / rocks / boulders)
            var scatterInstancer = root.AddComponent<ScatterPoolInstancer>();
            await scatterInstancer.BuildFromBiomeAsync(biome, map, db, assets, materials, scope);

            // 6. GPU-instanced fine RA2 gold & rich gem ore carpets synchronized with ResourceNodes
            var veinCarpet = root.AddComponent<ResourceVeinCarpetRenderer>();
            await veinCarpet.BuildAsync(map, db, assets, materials);

            return new AssembledMapView(
                root, chunkCount, roadCount, scatterInstancer.TotalInstanceCount, terrainMat, waterMat, scatterInstancer, veinCarpet);
        }

        private static int BuildTerrainChunks(LoadedMapPackage map, float[] smoothGrid, Material terrainMat, Transform parent, DisposableScope scope)
        {
            var bounds = map.Spec.Bounds ?? new MapBoundsSpec();
            float totalW = bounds.WidthMeters;
            float totalH = bounds.HeightMeters;
            float chunkSize = Mathf.Max(16f, bounds.ChunkSizeMeters);

            int chunksX = Mathf.Max(1, Mathf.CeilToInt(totalW / chunkSize));
            int chunksZ = Mathf.Max(1, Mathf.CeilToInt(totalH / chunkSize));
            float halfW = totalW * 0.5f;
            float halfH = totalH * 0.5f;
            // Adaptive per-chunk mesh resolution: supports 1024m+ grand maps at full 1m cliff crispness with 64 chunks (<65k verts/mesh)!
            float visualStep = Mathf.Min(Mathf.Max(1f, bounds.CellSizeMeters), 1f);
            int vertsPerSide = Mathf.Clamp(Mathf.RoundToInt(chunkSize / visualStep) + 1, 17, 129);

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

                            float wy = SampleSmoothVisualHeight(map.Terrain, smoothGrid, wx, wz);
                            var wn = SampleSmoothVisualNormal(map.Terrain, smoothGrid, wx, wz);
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
            float[] smoothGrid,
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

            // Match inner terrain chunk edge vertex density along map perimeter & cleanly fill corners (1025x13 = 13,325 verts < 65k limit).
            float visualStep = Mathf.Min(Mathf.Max(1f, bounds.CellSizeMeters), 1f);
            int edgeVertsX = Mathf.Clamp(Mathf.RoundToInt(totalW / visualStep) + 1, 65, 1025);
            int edgeVertsZ = Mathf.Clamp(Mathf.RoundToInt(totalH / visualStep) + 1, 65, 1025);

            // 群岛海图在地图外裙紧贴边界压沉入海底，彻底消除长桥底下的浅黄三角沙坡穿帮
            bool sinkIslandApron = bounds.HasWater && map.Spec.Generator?.Islands != null && map.Spec.Generator.Islands.Count > 0;
            float seaFloorY = bounds.WaterLevelMeters - 2.8f;

            BuildApronStrip("Apron_South", -halfW, halfW, -outH, -halfH, edgeVertsX, 13, halfW, halfH, totalW, totalH, map.Terrain, smoothGrid, terrainMat, parent, scope, sinkIslandApron, seaFloorY);
            BuildApronStrip("Apron_North", -halfW, halfW, halfH, outH, edgeVertsX, 13, halfW, halfH, totalW, totalH, map.Terrain, smoothGrid, terrainMat, parent, scope, sinkIslandApron, seaFloorY);
            BuildApronStrip("Apron_West", -outW, -halfW, -halfH, halfH, 13, edgeVertsZ, halfW, halfH, totalW, totalH, map.Terrain, smoothGrid, terrainMat, parent, scope, sinkIslandApron, seaFloorY);
            BuildApronStrip("Apron_East", halfW, outW, -halfH, halfH, 13, edgeVertsZ, halfW, halfH, totalW, totalH, map.Terrain, smoothGrid, terrainMat, parent, scope, sinkIslandApron, seaFloorY);

            BuildApronStrip("Apron_SW", -outW, -halfW, -outH, -halfH, 13, 13, halfW, halfH, totalW, totalH, map.Terrain, smoothGrid, terrainMat, parent, scope, sinkIslandApron, seaFloorY);
            BuildApronStrip("Apron_SE", halfW, outW, -outH, -halfH, 13, 13, halfW, halfH, totalW, totalH, map.Terrain, smoothGrid, terrainMat, parent, scope, sinkIslandApron, seaFloorY);
            BuildApronStrip("Apron_NW", -outW, -halfW, halfH, outH, 13, 13, halfW, halfH, totalW, totalH, map.Terrain, smoothGrid, terrainMat, parent, scope, sinkIslandApron, seaFloorY);
            BuildApronStrip("Apron_NE", halfW, outW, halfH, outH, 13, 13, halfW, halfH, totalW, totalH, map.Terrain, smoothGrid, terrainMat, parent, scope, sinkIslandApron, seaFloorY);
        }

        private static void BuildApronStrip(
            string name,
            float xMin, float xMax, float zMin, float zMax,
            int vxCount, int vzCount,
            float halfW, float halfH, float totalW, float totalH,
            ITerrainSampler terrain,
            float[] smoothGrid,
            Material terrainMat,
            Transform parent,
            DisposableScope scope,
            bool sinkToSeaFloor = false,
            float seaFloorY = 1.0f)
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

                    float wy = SampleSmoothVisualHeight(terrain, smoothGrid, cx, cz);
                    var wn = SampleSmoothVisualNormal(terrain, smoothGrid, cx, cz);
                    // 在群岛海图边界外 6m 内迅速降落到海底，避免外裙在跨海长桥下方露出三角沙坡
                    if (sinkToSeaFloor)
                    {
                        float outDist = Mathf.Max(Mathf.Abs(wx - cx), Mathf.Abs(wz - cz));
                        float sinkT = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(outDist / 6f));
                        wy = Mathf.Lerp(wy, seaFloorY, sinkT);
                        wn = Vector3.Slerp(wn, Vector3.up, sinkT);
                    }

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
        /// Precomputes a separable 2-pass quadratic/cubic [1, 4, 1]/6 smoothed visual height grid once in O(N)
        /// (~5ms for 1025x1025), eliminating 45-degree staircase teeth without mutating simulation heightfields.
        /// </summary>
        private static float[] BuildSmoothVisualHeightGrid(ITerrainSampler terrain)
        {
            int gw = Mathf.Max(2, terrain.GridWidth);
            int gh = Mathf.Max(2, terrain.GridHeight);
            var tmp = new float[gw * gh];
            var smooth = new float[gw * gh];

            for (int z = 0; z < gh; z++)
            {
                int row = z * gw;
                for (int x = 0; x < gw; x++)
                {
                    float hL = terrain.GetGridHeight(x - 1, z);
                    float hC = terrain.GetGridHeight(x, z);
                    float hR = terrain.GetGridHeight(x + 1, z);
                    tmp[row + x] = (hL + 4f * hC + hR) * (1f / 6f);
                }
            }

            for (int z = 0; z < gh; z++)
            {
                int zD = Math.Max(0, z - 1) * gw;
                int z0 = z * gw;
                int zU = Math.Min(gh - 1, z + 1) * gw;
                for (int x = 0; x < gw; x++)
                {
                    smooth[z0 + x] = (tmp[zD + x] + 4f * tmp[z0 + x] + tmp[zU + x]) * (1f / 6f);
                }
            }

            return smooth;
        }

        private static float SampleSmoothVisualHeight(ITerrainSampler terrain, float[] smoothGrid, float wx, float wz)
        {
            int gw = Mathf.Max(2, terrain.GridWidth);
            int gh = Mathf.Max(2, terrain.GridHeight);
            float halfW = terrain.WorldWidthMeters * 0.5f;
            float halfH = terrain.WorldHeightMeters * 0.5f;
            float gx = Mathf.Clamp((wx + halfW) / terrain.WorldWidthMeters * (gw - 1), 0f, gw - 1f);
            float gz = Mathf.Clamp((wz + halfH) / terrain.WorldHeightMeters * (gh - 1), 0f, gh - 1f);

            int x0 = Mathf.FloorToInt(gx);
            int z0 = Mathf.FloorToInt(gz);
            int x1 = Math.Min(x0 + 1, gw - 1);
            int z1 = Math.Min(z0 + 1, gh - 1);
            float tx = gx - x0;
            float tz = gz - z0;

            float h00 = smoothGrid[z0 * gw + x0];
            float h10 = smoothGrid[z0 * gw + x1];
            float h01 = smoothGrid[z1 * gw + x0];
            float h11 = smoothGrid[z1 * gw + x1];
            return Mathf.Lerp(Mathf.Lerp(h00, h10, tx), Mathf.Lerp(h01, h11, tx), tz);
        }

        private static Vector3 SampleSmoothVisualNormal(ITerrainSampler terrain, float[] smoothGrid, float wx, float wz)
        {
            const float eps = 0.5f;
            float hL = SampleSmoothVisualHeight(terrain, smoothGrid, wx - eps, wz);
            float hR = SampleSmoothVisualHeight(terrain, smoothGrid, wx + eps, wz);
            float hD = SampleSmoothVisualHeight(terrain, smoothGrid, wx, wz - eps);
            float hU = SampleSmoothVisualHeight(terrain, smoothGrid, wx, wz + eps);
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

        // 沿参数化群岛岸线与跨海堤道自动装配通用砌石护岸、棱堡转角与钢混桥梁并静态合批
        private static async Task AssembleDioramaHardEdgesAsync(
            LoadedMapPackage map,
            ContentDatabase db,
            AssetProvider assets,
            MaterialPool materials,
            Transform parent,
            DisposableScope scope)
        {
            var gen = map?.Spec?.Generator;
            if (gen == null || !gen.Enabled)
            {
                return;
            }
            bool hasIslands = gen.Islands != null && gen.Islands.Count > 0;
            bool hasCauseways = gen.Causeways != null && gen.Causeways.Count > 0;
            if (!hasIslands && !hasCauseways)
            {
                return;
            }

            // 从内容数据库查询通用护岸与桥梁模型定义，缺失时自动降级不阻塞地图加载
            db.Models.TryGetById("model_prop_diorama_seawall_straight", out var wallSpec);
            db.Models.TryGetById("model_prop_diorama_seawall_corner", out var cornerSpec);
            db.Models.TryGetById("model_prop_diorama_bridge_deck", out var bridgeSpec);
            if (wallSpec == null && cornerSpec == null && bridgeSpec == null)
            {
                return;
            }

            var bounds = map.Spec.Bounds ?? new MapBoundsSpec();
            float halfMapW = bounds.WidthMeters * 0.5f;
            float halfMapH = bounds.HeightMeters * 0.5f;

            // 创建硬表面土木工程根节点并收集静态合批对象
            var edgeRoot = new GameObject("DioramaHardEdges");
            edgeRoot.transform.SetParent(parent, false);
            var placedNodes = new List<GameObject>(256);

            // 1. 沿每座岛屿的四条直边与四个转角装配砌石护岸，并自动避让跨海桥梁接口
            if (hasIslands && (wallSpec != null || cornerSpec != null))
            {
                const float wallSegmentLength = 8.0f;
                for (int i = 0; i < gen.Islands.Count; i++)
                {
                    var isl = gen.Islands[i];
                    if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2)
                    {
                        continue;
                    }
                    float cx = isl.CenterXZ[0];
                    float cz = isl.CenterXZ[1];
                    float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Mathf.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                    float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Mathf.Max(8f, isl.HalfSizeXZ[1]) : hx;
                    float cr = Mathf.Max(1.5f, isl.CornerRadiusMeters);
                    // 按与 ParametricMapSynthesizer 相同的正旋转角还原岛屿局部主轴
                    float rad = isl.RotationDeg * Mathf.Deg2Rad;
                    float cosA = Mathf.Cos(rad);
                    float sinA = Mathf.Sin(rad);
                    Vector2 axisX = new Vector2(cosA, sinA);
                    Vector2 axisZ = new Vector2(-sinA, cosA);
                    float deckY = isl.HeightMeters;

                    // 在岛屿四个内缩圆角位置放置齐平紧凑的切角护岸棱堡
                    if (cornerSpec != null)
                    {
                        float cornerInsetX = Mathf.Max(2f, hx - cr * 0.56f);
                        float cornerInsetZ = Mathf.Max(2f, hz - cr * 0.56f);
                        Vector2[] cornerSigns =
                        {
                            new Vector2(1f, 1f),
                            new Vector2(-1f, 1f),
                            new Vector2(-1f, -1f),
                            new Vector2(1f, -1f)
                        };
                        for (int cIdx = 0; cIdx < cornerSigns.Length; cIdx++)
                        {
                            Vector2 s = cornerSigns[cIdx];
                            Vector2 wPos = new Vector2(cx, cz) + axisX * (s.x * cornerInsetX) + axisZ * (s.y * cornerInsetZ);
                            if (Mathf.Abs(wPos.x) > halfMapW + 8f || Mathf.Abs(wPos.y) > halfMapH + 8f)
                            {
                                continue;
                            }
                            if (IsInsideCausewayOpening(wPos.x, wPos.y, gen.Causeways, extraMargin: 2.6f))
                            {
                                continue;
                            }
                            Vector2 bisector = (axisX * s.x + axisZ * s.y).normalized;
                            var cornerGo = await assets.InstantiateModelAsync(cornerSpec, materials, 0, edgeRoot.transform, $"SeawallCorner_{i}_{cIdx}");
                            // 若切图作用域在异步加载期间已销毁则立即释放当前节点并中止后续装配
                            if (scope.IsDisposed)
                            {
                                // 销毁尚未随根节点统一回收的挂起实例
                                if (cornerGo != null)
                                {
                                    // 立即释放临时转角护岸对象防止残留
                                    UnityObjectReleaser.Release(cornerGo);
                                }
                                // 提前结束硬表面装配流程避免无效循环
                                return;
                            }
                            // 模型加载为空时跳过该转角继续装配后续护岸
                            if (cornerGo == null)
                            {
                                continue;
                            }
                            cornerGo.transform.localPosition = new Vector3(wPos.x, deckY, wPos.y);
                            cornerGo.transform.localRotation = Quaternion.LookRotation(new Vector3(bisector.x, 0f, bisector.y), Vector3.up);
                            placedNodes.Add(cornerGo);
                        }
                    }

                    // 沿岛屿四条外缘按 8m 标准模数铺设直段斜坡砌石护岸，并紧贴桥头消除楔形缝隙
                    if (wallSpec != null)
                    {
                        float straightSpanX = Mathf.Max(0f, (hx - cr * 0.68f) * 2f);
                        float straightSpanZ = Mathf.Max(0f, (hz - cr * 0.68f) * 2f);
                        (Vector2 Outward, Vector2 Tangent, float Offset, float Span)[] sides =
                        {
                            (axisZ, axisX, hz + 0.30f, straightSpanX),
                            (-axisZ, -axisX, hz + 0.30f, straightSpanX),
                            (axisX, -axisZ, hx + 0.30f, straightSpanZ),
                            (-axisX, axisZ, hx + 0.30f, straightSpanZ)
                        };
                        for (int sIdx = 0; sIdx < sides.Length; sIdx++)
                        {
                            var side = sides[sIdx];
                            if (side.Span < 4f)
                            {
                                continue;
                            }
                            int segCount = Mathf.Max(1, Mathf.CeilToInt(side.Span / wallSegmentLength));
                            float step = side.Span / segCount;
                            float scaleX = step / wallSegmentLength;
                            Quaternion rot = Quaternion.LookRotation(new Vector3(side.Outward.x, 0f, side.Outward.y), Vector3.up);

                            for (int k = 0; k < segCount; k++)
                            {
                                float along = -side.Span * 0.5f + (k + 0.5f) * step;
                                Vector2 wPos = new Vector2(cx, cz) + side.Outward * side.Offset + side.Tangent * along;
                                if (Mathf.Abs(wPos.x) > halfMapW + 8f || Mathf.Abs(wPos.y) > halfMapH + 8f)
                                {
                                    continue;
                                }
                                // 仅避让桥梁行车道净宽加少量桥台余量，让护岸紧密咬合桥头无豁口
                                if (IsInsideCausewayOpening(wPos.x, wPos.y, gen.Causeways, extraMargin: 2.6f))
                                {
                                    continue;
                                }
                                var wallGo = await assets.InstantiateModelAsync(wallSpec, materials, 0, edgeRoot.transform, $"Seawall_{i}_{sIdx}_{k}");
                                // 若切图作用域在异步加载期间已销毁则立即释放当前节点并中止后续装配
                                if (scope.IsDisposed)
                                {
                                    // 销毁尚未随根节点统一回收的挂起实例
                                    if (wallGo != null)
                                    {
                                        // 立即释放临时直段护岸对象防止残留
                                        UnityObjectReleaser.Release(wallGo);
                                    }
                                    // 提前结束硬表面装配流程避免无效循环
                                    return;
                                }
                                // 模型加载为空时跳过当前直段继续铺设后续护岸
                                if (wallGo == null)
                                {
                                    continue;
                                }
                                wallGo.transform.localPosition = new Vector3(wPos.x, deckY, wPos.y);
                                wallGo.transform.localRotation = rot;
                                wallGo.transform.localScale = new Vector3(scaleX, 1f, 1f);
                                placedNodes.Add(wallGo);
                            }
                        }
                    }
                }
            }

            // 2. 沿所有跨海堤道装配标准钢混桥梁段（自动延伸至外裙海域并紧密咬合岛屿岸缘）
            if (hasCauseways && bridgeSpec != null)
            {
                const float bridgeSpanLength = 16.0f;
                const float baseBridgeWidth = 20.0f;
                for (int c = 0; c < gen.Causeways.Count; c++)
                {
                    var cw = gen.Causeways[c];
                    if (cw?.StartXZ == null || cw.StartXZ.Length < 2 || cw.EndXZ == null || cw.EndXZ.Length < 2)
                    {
                        continue;
                    }
                    Vector2 pStart = new Vector2(cw.StartXZ[0], cw.StartXZ[1]);
                    Vector2 pEnd = new Vector2(cw.EndXZ[0], cw.EndXZ[1]);
                    Vector2 delta = pEnd - pStart;
                    float totalLen = delta.magnitude;
                    if (totalLen < 6f)
                    {
                        continue;
                    }
                    Vector2 dir = delta / totalLen;
                    Quaternion rot = Quaternion.LookRotation(new Vector3(dir.x, 0f, dir.y), Vector3.up);
                    float widthScale = Mathf.Clamp(cw.WidthMeters / baseBridgeWidth, 0.45f, 1.8f);
                    int segCount = Mathf.Max(1, Mathf.RoundToInt(totalLen / bridgeSpanLength));
                    float step = totalLen / segCount;
                    float lenScale = step / bridgeSpanLength;

                    for (int k = 0; k < segCount; k++)
                    {
                        Vector2 mid = pStart + dir * ((k + 0.5f) * step);
                        // 允许外围跨海通道顺延覆盖至可视外裙海域，消除边界截断生硬感
                        if (Mathf.Abs(mid.x) > halfMapW + 130f || Mathf.Abs(mid.y) > halfMapH + 130f)
                        {
                            continue;
                        }
                        // 允许桥头稍微深入岛屿岸缘 6.5m 以完全封住岸坡衔接缝
                        if (hasIslands && IsDeepInsideAnyIsland(mid.x, mid.y, gen.Islands, marginMeters: -6.5f))
                        {
                            continue;
                        }
                        var bridgeGo = await assets.InstantiateModelAsync(bridgeSpec, materials, 0, edgeRoot.transform, $"Bridge_{c}_{k}");
                        // 若切图作用域在异步加载期间已销毁则立即释放当前节点并中止后续装配
                        if (scope.IsDisposed)
                        {
                            // 销毁尚未随根节点统一回收的挂起实例
                            if (bridgeGo != null)
                            {
                                // 立即释放临时桥面对象防止残留
                                UnityObjectReleaser.Release(bridgeGo);
                            }
                            // 提前结束硬表面装配流程避免无效循环
                            return;
                        }
                        // 模型加载为空时跳过当前桥段继续装配后续跨海通道
                        if (bridgeGo == null)
                        {
                            continue;
                        }
                        bridgeGo.transform.localPosition = new Vector3(mid.x, cw.HeightMeters + 0.08f, mid.y);
                        bridgeGo.transform.localRotation = rot;
                        bridgeGo.transform.localScale = new Vector3(widthScale, 1f, lenScale);
                        placedNodes.Add(bridgeGo);
                    }
                }
            }

            // 3. 在群岛滨水步道四角与桥口两侧点缀通用路灯微件，赋予沙盘精致建筑尺度感（统一参与静态合批）
            if (hasIslands && db.Models.TryGetById("model_prop_street_lamp", out var lampSpec))
            {
                for (int i = 0; i < gen.Islands.Count; i++)
                {
                    var isl = gen.Islands[i];
                    if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2)
                    {
                        continue;
                    }
                    float cx = isl.CenterXZ[0];
                    float cz = isl.CenterXZ[1];
                    float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Mathf.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                    float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Mathf.Max(8f, isl.HalfSizeXZ[1]) : hx;
                    float rad = isl.RotationDeg * Mathf.Deg2Rad;
                    Vector2 axisX = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
                    Vector2 axisZ = new Vector2(-Mathf.Sin(rad), Mathf.Cos(rad));
                    float insetX = Mathf.Max(4f, hx - 4.2f);
                    float insetZ = Mathf.Max(4f, hz - 4.2f);
                    Vector2[] lampOffsets =
                    {
                        new Vector2(insetX, insetZ),
                        new Vector2(-insetX, insetZ),
                        new Vector2(-insetX, -insetZ),
                        new Vector2(insetX, -insetZ),
                        new Vector2(insetX, 13.5f),
                        new Vector2(insetX, -13.5f),
                        new Vector2(-insetX, 13.5f),
                        new Vector2(-insetX, -13.5f),
                        new Vector2(13.5f, insetZ),
                        new Vector2(-13.5f, insetZ),
                        new Vector2(13.5f, -insetZ),
                        new Vector2(-13.5f, -insetZ)
                    };
                    for (int lIdx = 0; lIdx < lampOffsets.Length; lIdx++)
                    {
                        Vector2 loc = lampOffsets[lIdx];
                        Vector2 wPos = new Vector2(cx, cz) + axisX * loc.x + axisZ * loc.y;
                        if (Mathf.Abs(wPos.x) > halfMapW - 4f || Mathf.Abs(wPos.y) > halfMapH - 4f)
                        {
                            continue;
                        }
                        if (IsInsideCausewayOpening(wPos.x, wPos.y, gen.Causeways, extraMargin: 1.8f))
                        {
                            continue;
                        }
                        float py = map.Terrain.SampleHeight(wPos.x, wPos.y);
                        Vector2 inward = (new Vector2(cx, cz) - wPos).normalized;
                        var lampGo = await assets.InstantiateModelAsync(lampSpec, materials, 0, edgeRoot.transform, $"PromenadeLamp_{i}_{lIdx}");
                        // 若切图作用域在异步加载期间已销毁则立即释放当前节点并中止后续装配
                        if (scope.IsDisposed)
                        {
                            // 销毁尚未随根节点统一回收的挂起实例
                            if (lampGo != null)
                            {
                                // 立即释放临时路灯对象防止残留
                                UnityObjectReleaser.Release(lampGo);
                            }
                            // 提前结束硬表面装配流程避免无效循环
                            return;
                        }
                        // 模型加载为空时跳过该点位继续布置其余步道微件
                        if (lampGo == null)
                        {
                            continue;
                        }
                        lampGo.transform.localPosition = new Vector3(wPos.x, py, wPos.y);
                        lampGo.transform.localRotation = Quaternion.LookRotation(new Vector3(inward.x, 0f, inward.y), Vector3.up);
                        lampGo.transform.localScale = Vector3.one * 0.92f;
                        placedNodes.Add(lampGo);
                    }
                }
            }

            // 对全部可读硬表面护岸与桥梁网格执行静态合批，将数百段组件压缩至极少 DrawCall
            if (placedNodes.Count > 1 && !scope.IsDisposed)
            {
                // 记录合批前的原始原型网格集合以区分运行时新分配的合并网格
                var preCombineMeshes = new HashSet<Mesh>();
                // 缓存参与静态合批的网格过滤器以便合批后回收合并网格资产
                var batchFilters = new List<MeshFilter>(placedNodes.Count);
                var readableBatch = new List<GameObject>(placedNodes.Count);
                for (int i = 0; i < placedNodes.Count; i++)
                {
                    var mfs = placedNodes[i].GetComponentsInChildren<MeshFilter>(includeInactive: false);
                    for (int j = 0; j < mfs.Length; j++)
                    {
                        if (mfs[j].sharedMesh != null && mfs[j].sharedMesh.isReadable)
                        {
                            // 登记原始 glTF 共享网格避免误将原型网格纳入单局地图销毁列表
                            preCombineMeshes.Add(mfs[j].sharedMesh);
                            // 保存过滤器引用用于合批完成后反查动态合并网格
                            batchFilters.Add(mfs[j]);
                            readableBatch.Add(mfs[j].gameObject);
                        }
                    }
                }
                if (readableBatch.Count > 1)
                {
                    StaticBatchingUtility.Combine(readableBatch.ToArray(), edgeRoot);
                    // 去重记录已托管的合并网格防止同一合并资产被重复注册释放
                    var trackedCombined = new HashSet<Mesh>();
                    // 遍历合批后的网格过滤器提取 StaticBatchingUtility 新生成的合并网格
                    for (int i = 0; i < batchFilters.Count; i++)
                    {
                        // 读取当前过滤器在静态合批后绑定的共享网格
                        Mesh postMesh = batchFilters[i] != null ? batchFilters[i].sharedMesh : null;
                        // 仅将合批新生成的独立网格纳入地图生命周期作用域托管
                        if (postMesh != null && !preCombineMeshes.Contains(postMesh) && trackedCombined.Add(postMesh))
                        {
                            // 在切图或热重载销毁作用域时显式释放合并 GPU 网格防止内存泄漏
                            scope.Track(postMesh, UnityObjectReleaser.Release);
                        }
                    }
                }
            }
        }

        // 判断指定世界坐标是否落入任意跨海堤道/桥梁接口净空范围内
        private static bool IsInsideCausewayOpening(float wx, float wz, List<MapGeneratorCausewaySpec> causeways, float extraMargin)
        {
            if (causeways == null || causeways.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < causeways.Count; i++)
            {
                var cw = causeways[i];
                if (cw?.StartXZ == null || cw.StartXZ.Length < 2 || cw.EndXZ == null || cw.EndXZ.Length < 2)
                {
                    continue;
                }
                float ax = cw.StartXZ[0];
                float az = cw.StartXZ[1];
                float bx = cw.EndXZ[0];
                float bz = cw.EndXZ[1];
                float abx = bx - ax;
                float abz = bz - az;
                float lenSq = abx * abx + abz * abz;
                float t = lenSq > 1e-4f ? Mathf.Clamp01(((wx - ax) * abx + (wz - az) * abz) / lenSq) : 0f;
                float dx = wx - (ax + abx * t);
                float dz = wz - (az + abz * t);
                float clearR = Mathf.Max(3.5f, cw.WidthMeters * 0.5f) + extraMargin;
                if (dx * dx + dz * dz < clearR * clearR)
                {
                    return true;
                }
            }
            return false;
        }

        // 判断指定世界坐标是否位于任意岛屿内部台地深处（用于自动裁切跨海桥梁端点）
        private static bool IsDeepInsideAnyIsland(float wx, float wz, List<MapGeneratorIslandSpec> islands, float marginMeters)
        {
            for (int i = 0; i < islands.Count; i++)
            {
                var isl = islands[i];
                if (isl?.CenterXZ == null || isl.CenterXZ.Length < 2)
                {
                    continue;
                }
                float hx = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 1 ? Mathf.Max(8f, isl.HalfSizeXZ[0]) : 35f;
                float hz = isl.HalfSizeXZ != null && isl.HalfSizeXZ.Length >= 2 ? Mathf.Max(8f, isl.HalfSizeXZ[1]) : hx;
                float cr = Mathf.Max(1f, isl.CornerRadiusMeters);
                float rad = -isl.RotationDeg * Mathf.Deg2Rad;
                float c = Mathf.Cos(rad);
                float s = Mathf.Sin(rad);
                float dx = wx - isl.CenterXZ[0];
                float dz = wz - isl.CenterXZ[1];
                float rx = dx * c - dz * s;
                float rz = dx * s + dz * c;
                float qx = Mathf.Abs(rx) - Mathf.Max(1f, hx - cr);
                float qz = Mathf.Abs(rz) - Mathf.Max(1f, hz - cr);
                float outside = Mathf.Sqrt(Mathf.Max(qx, 0f) * Mathf.Max(qx, 0f) + Mathf.Max(qz, 0f) * Mathf.Max(qz, 0f));
                float inside = Mathf.Min(Mathf.Max(qx, qz), 0f);
                float signedDist = outside + inside - cr;
                if (signedDist < marginMeters)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
