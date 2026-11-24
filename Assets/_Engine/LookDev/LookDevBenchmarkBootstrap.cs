using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cnc.AgentBridge;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Rendering;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.Universal;

namespace Cnc.LookDev
{
    /// <summary>
    /// Runtime bootstrapper for the &lt;30KB LookDev_Benchmark.unity shell scene.
    /// Procedurally constructs the PBR calibration arena (sculpted 4-layer terrain + cliff + water basin
    /// + spline asphalt road + instanced props + 3-faction GLB showcase) entirely from external ContentPacks/.
    /// </summary>
    public sealed class LookDevBenchmarkBootstrap : MonoBehaviour
    {
        [SerializeField] private string defaultStyleId = "modern_tactical_bright";
        [SerializeField] private string defaultBiomeId = "biome_lookdev_alpine";

        private DisposableScope _sessionScope;
        private DiagnosticSink _diagnostics;
        private PackFileSystem _packFs;
        private ContentDatabase _db;
        private AssetProvider _assets;
        private MaterialPool _materials;
        private StyleDirector _styleDirector;
        private HotReloadBus _hotReload;
        private LoopbackTacticalChannel _aiChannel;
        private LookDevOverlayPanel _overlay;

        private Camera _mainCamera;
        private float _camYaw = -35f;
        private float _camPitch = 42f;
        private float _camDistance = 42f;
        private Vector3 _camTarget = new Vector3(0f, 1.5f, 0f);

        public ContentDatabase Database => _db;
        public PackFileSystem FileSystem => _packFs;
        public StyleDirector StyleDirector => _styleDirector;
        public MaterialPool MaterialPool => _materials;
        public LoopbackTacticalChannel AiChannel => _aiChannel;
        public DiagnosticSink Diagnostics => _diagnostics;
        public int HotReloadApplyCount { get; private set; }

        private async void Start()
        {
            await InitializeLookDevAsync();
        }

        public async Task InitializeLookDevAsync()
        {
            _sessionScope?.Dispose();
            _sessionScope = new DisposableScope("LookDevSession");
            _diagnostics = new DiagnosticSink(new UnityCncLogger());

            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            _packFs = new PackFileSystem(packsRoot, _diagnostics);
            _db = ContentDatabase.Load(_packFs, _diagnostics);

            _assets = new AssetProvider(_packFs, _sessionScope, _diagnostics);
            _sessionScope.Track(_assets);
            _materials = new MaterialPool(_db, _assets, _sessionScope, _diagnostics);
            _styleDirector = new StyleDirector(transform, _assets, _sessionScope);

            SetupCamera();
            FogOfWarOverlay.DisableGlobalFogOfWar();
            await ApplyStyleByIdAsync(defaultStyleId);
            await BuildCalibrationArenaAsync();

            SetupAiSpectatorPreview();

            _hotReload = new HotReloadBus(packsRoot, debounceMs: 20);
            _hotReload.Start();
            _sessionScope.Track(_hotReload);

            _overlay = gameObject.GetComponent<LookDevOverlayPanel>();
            if (_overlay == null)
            {
                _overlay = gameObject.AddComponent<LookDevOverlayPanel>();
            }
            _overlay.Bind(this);
        }

        public async Task ApplyStyleByIdAsync(string styleId)
        {
            if (_db == null || _styleDirector == null) return;
            if (!_db.Styles.TryGetById(styleId, out var style) && _db.Styles.Count > 0)
            {
                style = _db.Styles[0];
            }

            if (style != null)
            {
                await _styleDirector.ApplyStyleAsync(style);
            }
        }

        public async Task ReloadConfigsInPlaceAsync()
        {
            if (_packFs == null) return;
            _packFs.Rescan(_diagnostics);
            _db = ContentDatabase.Load(_packFs, _diagnostics);
            _materials.UpdateDatabase(_db);

            string currentId = _styleDirector?.ActiveStyle?.Id ?? defaultStyleId;
            await ApplyStyleByIdAsync(currentId);

            for (int i = 0; i < _db.Materials.Count; i++)
            {
                _materials.RefreshScalarsInPlace(_db.Materials[i]);
            }

            HotReloadApplyCount++;
        }

        private void Update()
        {
            if (_hotReload != null)
            {
                _hotReload.DrainOnMainThread(batch => { _ = ReloadConfigsInPlaceAsync(); });
            }

            UpdateOrbitCamera();
        }

        private void OnDestroy()
        {
            _sessionScope?.Dispose();
            _sessionScope = null;
        }

        private void SetupCamera()
        {
            var camGo = new GameObject("LookDev_Camera");
            camGo.transform.SetParent(transform, false);
            _sessionScope.Track(camGo, UnityObjectReleaser.Release);

            _mainCamera = camGo.AddComponent<Camera>();
            _mainCamera.tag = "MainCamera";
            _mainCamera.fieldOfView = 42f;
            _mainCamera.nearClipPlane = 0.3f;
            _mainCamera.farClipPlane = 600f;
            _mainCamera.clearFlags = CameraClearFlags.Skybox;

            var urpCam = camGo.AddComponent<UniversalAdditionalCameraData>();
            urpCam.renderPostProcessing = true;
            urpCam.requiresDepthOption = CameraOverrideOption.On;
            urpCam.requiresColorOption = CameraOverrideOption.On;

            ApplyCameraTransform();
        }

        private void UpdateOrbitCamera()
        {
            if (_mainCamera == null) return;
            if (CncInputReader.RightMouseHeld)
            {
                var delta = CncInputReader.MouseDelta;
                _camYaw += delta.x * 0.25f;
                _camPitch = Mathf.Clamp(_camPitch - delta.y * 0.20f, 15f, 80f);
            }

            float scroll = CncInputReader.ScrollY;
            if (Mathf.Abs(scroll) > 0.001f)
            {
                _camDistance = Mathf.Clamp(_camDistance - scroll * 6f, 10f, 110f);
            }

            float moveSpeed = 18f * Time.deltaTime;
            Vector3 fwd = Quaternion.Euler(0f, _camYaw, 0f) * Vector3.forward;
            Vector3 right = Quaternion.Euler(0f, _camYaw, 0f) * Vector3.right;
            if (CncInputReader.IsKeyHeld(Key.W)) _camTarget += fwd * moveSpeed;
            if (CncInputReader.IsKeyHeld(Key.S)) _camTarget -= fwd * moveSpeed;
            if (CncInputReader.IsKeyHeld(Key.D)) _camTarget += right * moveSpeed;
            if (CncInputReader.IsKeyHeld(Key.A)) _camTarget -= right * moveSpeed;

            ApplyCameraTransform();
        }

        private void ApplyCameraTransform()
        {
            if (_mainCamera == null) return;
            Quaternion rot = Quaternion.Euler(_camPitch, _camYaw, 0f);
            _mainCamera.transform.position = _camTarget + rot * new Vector3(0f, 0f, -_camDistance);
            _mainCamera.transform.LookAt(_camTarget);
        }

        private async Task BuildCalibrationArenaAsync()
        {
            var arenaRoot = new GameObject("CalibrationArena");
            arenaRoot.transform.SetParent(transform, false);
            _sessionScope.Track(arenaRoot, UnityObjectReleaser.Release);

            _db.Biomes.TryGetById(defaultBiomeId, out var biome);
            biome ??= new BiomeSpec { Id = "default_lookdev" };

            // 1. Sculpted 4-layer PBR terrain mesh with cliff ridge + sunken water basin
            var splatTex = CreateLookDevSplatTexture();
            var terrainMat = await _materials.BuildTerrainMaterialAsync(biome, splatTex, _assets.BlackTex, waterLevelMeters: -0.6f);
            var terrainMesh = BuildLookDevTerrainMesh(width: 96f, depth: 96f, res: 65);
            CreateMeshObject("LookDev_Terrain", terrainMesh, terrainMat, arenaRoot.transform, Vector3.zero);

            // 2. Physical water basin plane
            var waterMat = _materials.BuildWaterMaterial(biome);
            var waterMesh = BuildQuadMesh(38f, 34f, subdiv: 24);
            CreateMeshObject("LookDev_WaterBasin", waterMesh, waterMat, arenaRoot.transform, new Vector3(22f, -0.6f, -18f), castShadows: false);

            // 3. Spline road asphalt decal strip across flat center
            var roadMat = await _materials.GetOrCreateUnitMaterialAsync("mat_road_asphalt_decal", houseColorSlot: 0);
            var roadMesh = BuildQuadMesh(7.5f, 54f, subdiv: 8);
            CreateMeshObject("LookDev_RoadDecal", roadMesh, roadMat, arenaRoot.transform, new Vector3(-6f, 0.06f, 0f), castShadows: false);

            // 4. 3-Faction GLB Showcase (Allies Blue=1, Soviet Red=2, Empire Gold=3)
            var showcase = new (string ModelId, int HouseSlot, Vector3 Pos, float Yaw)[]
            {
                ("model_allied_guardian_tank", 1, new Vector3(-12f, 0.0f, 6f), 25f),
                ("model_soviet_hammer_tank", 2, new Vector3(0f, 0.0f, 6f), 15f),
                ("model_soviet_apocalypse_tank", 2, new Vector3(9f, 0.0f, 8f), -10f),
                ("model_empire_king_oni", 3, new Vector3(-2f, 0.0f, -6f), 35f),
                ("model_allied_airfield", 1, new Vector3(-20f, 0.0f, -14f), 0f)
            };

            for (int i = 0; i < showcase.Length; i++)
            {
                var item = showcase[i];
                _db.Models.TryGetById(item.ModelId, out var modelSpec);
                var go = await _assets.InstantiateModelAsync(modelSpec, _materials, item.HouseSlot, arenaRoot.transform, item.ModelId);
                go.transform.localPosition = item.Pos;
                go.transform.localRotation = Quaternion.Euler(0f, item.Yaw, 0f);
            }
        }

        private void SetupAiSpectatorPreview()
        {
            _aiChannel = new LoopbackTacticalChannel("DeepSeek_LookDev_Preview");
            _sessionScope.Track(_aiChannel);

            var initPayload = MatchInitPayload.BuildFromContent(
                matchId: "lookdev_preview",
                seatId: 2,
                factionId: "faction_soviet",
                map: new MapSpec { Id = "lookdev_arena", DisplayName = "LookDev Calibration Arena" },
                db: _db);

            _aiChannel.SendPerception(TacticalStreamEnvelope.Create(
                seq: 1,
                type: TacticalPacketType.MATCH_INIT,
                seatId: 2,
                worldTick: 0,
                matchTimeSec: 0f,
                payload: initPayload));

            _aiChannel.EnqueueIncomingIntent(TacticalStreamEnvelope.Create(
                seq: 2,
                type: TacticalPacketType.TACTICAL_INTENT,
                seatId: 2,
                worldTick: 20,
                matchTimeSec: 1.0f,
                payload: new TacticalIntentPayload
                {
                    ThoughtSummary = "Read 3 entity cards from ContentPacks. Ready to contest center road with Hammer Tanks.",
                    Commands = new List<SeatCommand>
                    {
                        new SeatCommand { CommandId = "preview_1", SeatId = 2, Kind = SeatCommandKind.AttackMove, SemanticZoneId = "center_road" }
                    }
                }));
        }

        private GameObject CreateMeshObject(string objName, Mesh mesh, Material mat, Transform parent, Vector3 pos, bool castShadows = true)
        {
            var go = new GameObject(objName);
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

        private Mesh BuildLookDevTerrainMesh(float width, float depth, int res)
        {
            var mesh = new Mesh { name = "LookDev_TerrainMesh" };
            _sessionScope.Track(mesh, UnityObjectReleaser.Release);

            var verts = new Vector3[res * res];
            var uvs = new Vector2[res * res];
            for (int z = 0; z < res; z++)
            {
                float vz = (float)z / (res - 1);
                float wz = (vz - 0.5f) * depth;
                for (int x = 0; x < res; x++)
                {
                    float vx = (float)x / (res - 1);
                    float wx = (vx - 0.5f) * width;
                    float h = EvaluateCalibrationHeight(wx, wz);
                    verts[z * res + x] = new Vector3(wx, h, wz);
                    uvs[z * res + x] = new Vector2(vx, vz);
                }
            }

            var tris = new int[(res - 1) * (res - 1) * 6];
            int idx = 0;
            for (int z = 0; z < res - 1; z++)
            {
                for (int x = 0; x < res - 1; x++)
                {
                    int i00 = z * res + x;
                    int i10 = i00 + 1;
                    int i01 = i00 + res;
                    int i11 = i01 + 1;
                    tris[idx++] = i00; tris[idx++] = i01; tris[idx++] = i10;
                    tris[idx++] = i10; tris[idx++] = i01; tris[idx++] = i11;
                }
            }

            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static float EvaluateCalibrationHeight(float x, float z)
        {
            // Back-right high-ground cliff ridge (>32 deg slope to trigger triplanar rock cliff shader)
            float ridgeDist = Vector2.Distance(new Vector2(x, z), new Vector2(22f, 24f));
            float ridge = Mathf.Clamp01(1f - (ridgeDist - 12f) / 14f);
            float h = ridge * ridge * (3f - 2f * ridge) * 11f;

            // Front-right sunken water basin (down to -4.2m below waterLevel=-0.6m)
            float basinDist = Vector2.Distance(new Vector2(x, z), new Vector2(22f, -18f));
            float basin = Mathf.Clamp01(1f - (basinDist - 8f) / 12f);
            h -= basin * basin * (3f - 2f * basin) * 4.2f;

            return h;
        }

        private Mesh BuildQuadMesh(float width, float depth, int subdiv)
        {
            var mesh = new Mesh { name = "LookDev_QuadMesh" };
            _sessionScope.Track(mesh, UnityObjectReleaser.Release);

            int side = Math.Max(2, subdiv);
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
            int idx = 0;
            for (int z = 0; z < side - 1; z++)
            {
                for (int x = 0; x < side - 1; x++)
                {
                    int i00 = z * side + x;
                    int i10 = i00 + 1;
                    int i01 = i00 + side;
                    int i11 = i01 + 1;
                    tris[idx++] = i00; tris[idx++] = i01; tris[idx++] = i10;
                    tris[idx++] = i10; tris[idx++] = i01; tris[idx++] = i11;
                }
            }

            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            return mesh;
        }

        private Texture2D CreateLookDevSplatTexture()
        {
            const int size = 128;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false, linear: true)
            {
                name = "LookDev_SplatMask",
                wrapMode = TextureWrapMode.Clamp
            };
            var pixels = new Color[size * size];

            for (int y = 0; y < size; y++)
            {
                float fy = (float)y / (size - 1);
                for (int x = 0; x < size; x++)
                {
                    float fx = (float)x / (size - 1);
                    float r = Mathf.Clamp01(1f - fx * 1.4f + fy * 0.4f); // Snow (top-left)
                    float g = Mathf.Clamp01(fy * 1.2f * fx);             // Tundra grass (top-right)
                    float b = Mathf.Clamp01(fx * (1f - fy) * 1.6f);      // Gravel coast near water basin
                    float a = Mathf.Clamp01((1f - fy) * (1f - fx));      // Mud/dirt foreground
                    float sum = Mathf.Max(0.001f, r + g + b + a);
                    pixels[y * size + x] = new Color(r / sum, g / sum, b / sum, a / sum);
                }
            }

            tex.SetPixels(pixels);
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            _sessionScope.Track(tex, UnityObjectReleaser.Release);
            return tex;
        }
    }
}
