using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.InputSystem;
using Debug = UnityEngine.Debug;

namespace Cnc.Rendering
{
    /// <summary>
    /// End-to-end runtime entry point for the &lt;10KB Battlefield.unity shell scene.
    /// Pure external-pack single track with parametric C# map synthesis, async boot generation fencing,
    /// clean Unbind/Dispose lifecycle, and decoupled IBattlefieldHud binding (zero OnGUI).
    /// </summary>
    public sealed class BattlefieldBootstrap : MonoBehaviour
    {
        private static Func<GameObject, IBattlefieldHud> s_hudFactory;

        public static void RegisterHudFactory(Func<GameObject, IBattlefieldHud> factory)
        {
            s_hudFactory = factory;
        }

        [SerializeField] private string defaultMapId = "archipelago_2p";
        [SerializeField] private bool enforceLocalFogOfWar = true;

        private DisposableScope _matchScope;
        private DiagnosticSink _diagnostics;
        private PackFileSystem _packFs;
        private ContentDatabase _db;
        private LoadedMapPackage _map;
        private AssetProvider _assets;
        private MaterialPool _materials;
        private StyleDirector _styleDirector;
        private DataDrivenFxAndAudioSystem _fxAudio;
        private SimulationWorld _world;
        private EntityViewSync _viewSync;
        private WaterInteractionRenderer _waterInteraction;
        private FogOfWarOverlay _fogOverlay;
        private RtsCameraController _cameraController;
        private HumanInputSeat _humanInput;
        private IBattlefieldHud _hud;
        private HotReloadBus _hotReload;

        private IPlayerSeat _humanSeat;
        private IPlayerSeat _aiSeat;
        private readonly HashSet<int> _cachedVisibleEntityIds = new HashSet<int>(128);
        private float _simAccumulator;
        private bool _isReady;
        private int _bootGeneration;

        public string DefaultMapId => defaultMapId;
        public string ActiveMapId { get; private set; }
        public ContentDatabase Database => _db;
        public PackFileSystem FileSystem => _packFs;
        public StyleDirector StyleDirector => _styleDirector;
        public MaterialPool MaterialPool => _materials;
        public SimulationWorld World => _world;
        public IPlayerSeat HumanSeat => _humanSeat;
        public IPlayerSeat AiSeat => _aiSeat;
        public HumanInputSeat HumanInput => _humanInput;
        public IBattlefieldHud Hud => _hud;
        public RtsCameraController CameraController => _cameraController;
        public AssembledMapView MapView { get; private set; }
        public float InterpolationAlpha { get; private set; }
        public int HotReloadCount { get; private set; }
        public bool IsReady => _isReady;
        public bool HasPendingEntitySpawns => _viewSync != null && _viewSync.PendingSpawnCount > 0;

        public void SyncVisualSnapshotNow()
        {
            if (!_isReady || _world == null) return;
            if (enforceLocalFogOfWar) _fogOverlay?.SyncIfDirty(force: true);
            RefreshCachedVisibilityFilter();
            _viewSync?.SyncInterpolated(0f, enforceLocalFogOfWar ? _cachedVisibleEntityIds : null);
        }

        public bool EnforceLocalFogOfWar
        {
            get => enforceLocalFogOfWar;
            set
            {
                enforceLocalFogOfWar = value;
                if (enforceLocalFogOfWar)
                {
                    if (_fogOverlay == null && _humanSeat != null && _map != null && _matchScope != null)
                    {
                        _fogOverlay = new FogOfWarOverlay(_humanSeat.FogState, _map.Terrain, _matchScope);
                    }
                    _fogOverlay?.SyncIfDirty(force: true);
                }
                else
                {
                    FogOfWarOverlay.DisableGlobalFogOfWar();
                }
                RefreshCachedVisibilityFilter();
            }
        }

        public async Task ApplyStyleByIdAsync(string styleId)
        {
            if (_db == null || _styleDirector == null) return;
            if (_db.Styles.TryGetById(styleId, out var style))
            {
                await _styleDirector.ApplyStyleAsync(style);
            }
        }

        public void ForceHotReload()
        {
            if (_packFs != null)
            {
                ApplyHotReloadIncremental(null);
            }
        }

        public Task RestartCurrentMatchAsync()
        {
            string targetMap = string.IsNullOrEmpty(ActiveMapId) ? defaultMapId : ActiveMapId;
            return BootMatchAsync(targetMap);
        }

        public event Action<SimulationWorld, IPlayerSeat> OnMatchBooted;
        public event Action OnAfterSimTick;

        private void Awake()
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 120;
        }

        private async void Start()
        {
            try
            {
                await BootMatchAsync(defaultMapId);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        public async Task BootMatchAsync(string mapId)
        {
            int gen = ++_bootGeneration;
            _isReady = false;
            _simAccumulator = 0f;

            // Unbind persistent MonoBehaviour adapters BEFORE disposing _matchScope so no stale GPU/Unity references survive!
            _hud?.Unbind();
            _humanInput?.Unbind();
            _fogOverlay = null;
            _waterInteraction = null;
            _viewSync = null;
            _world = null;
            _humanSeat = null;
            _aiSeat = null;
            MapView = null;

            _matchScope?.Dispose();
            _matchScope = new DisposableScope($"Battlefield_{mapId}");
            _diagnostics = new DiagnosticSink(new UnityCncLogger());
            ActiveMapId = mapId;

            string packsRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            _packFs = new PackFileSystem(packsRoot, _diagnostics);
            _db = ContentDatabase.Load(_packFs, _diagnostics);
            _map = MapPackageLoader.Load(_packFs, mapId, _diagnostics);

            if (_map == null)
            {
                Debug.LogError($"[CNC-BATTLEFIELD] Failed to load map '{mapId}'.");
                return;
            }

            // Prewarm all 3 HPA* domain portal graphs (Land/Naval/Amphibious) concurrently with GLB/terrain assembly
            // so the very first cross-island or water move query executes with zero hitch!
            var prewarmNavTask = Task.Run(() => _map.Nav.ChunkGraph.PrewarmAllDomains());

            _assets = new AssetProvider(_packFs, _matchScope, _diagnostics);
            _matchScope.Track(_assets);
            _materials = new MaterialPool(_db, _assets, _matchScope, _diagnostics);
            _styleDirector = new StyleDirector(transform, _assets, _matchScope);
            _fxAudio = new DataDrivenFxAndAudioSystem(_db, _packFs, transform, _matchScope);

            string styleId = !string.IsNullOrEmpty(_map.Spec.StyleOverrideId)
                ? _map.Spec.StyleOverrideId
                : (_db.Biomes.TryGetById(_map.Spec.BiomeId, out var biome) && !string.IsNullOrEmpty(biome.DefaultStyleId)
                    ? biome.DefaultStyleId
                    : (_db.Styles.Count > 0 ? _db.Styles[0].Id : string.Empty));
            if (!string.IsNullOrEmpty(styleId) && _db.Styles.TryGetById(styleId, out var styleSpec))
            {
                await _styleDirector.ApplyStyleAsync(styleSpec);
                if (gen != _bootGeneration || _matchScope.IsDisposed) return;
            }

            MapView = await MapViewAssembler.AssembleAsync(_map, _db, _assets, _materials, transform, _matchScope);
            if (gen != _bootGeneration || _matchScope.IsDisposed) return;

            await prewarmNavTask;
            if (gen != _bootGeneration || _matchScope.IsDisposed) return;

            _world = new SimulationWorld(_db, _map);
            MapView.VeinCarpet?.BindWorld(_world);

            // Dynamically initialize all seats declared by the map (supports 2P / 4P / 6P / 8P maps cleanly!)
            var seatIds = new List<int>(8);
            var mapSpawns = _map.Spec.GameplayAnchors?.SpawnPoints;
            if (mapSpawns != null)
            {
                for (int i = 0; i < mapSpawns.Count; i++)
                {
                    int sid = mapSpawns[i].SeatIndex > 0 ? mapSpawns[i].SeatIndex : (i + 1);
                    if (!seatIds.Contains(sid)) seatIds.Add(sid);
                }
            }
            if (seatIds.Count < 2)
            {
                seatIds.Clear();
                seatIds.Add(1);
                seatIds.Add(2);
            }
            seatIds.Sort();

            int[] fallbackColorPalette = { 3, 2, 1, 4, 5, 6, 7, 8, 9, 10 };
            var usedColors = new HashSet<int>();
            var seatConfigs = new List<MatchInitializer.MatchSeatConfig>(seatIds.Count);
            for (int i = 0; i < seatIds.Count; i++)
            {
                int sid = seatIds[i];
                var fac = ResolveSeatFactionFromMap(sid) ?? (_db.Factions.Count > 0 ? _db.Factions[i % _db.Factions.Count] : null);
                int preferredSlot = fac != null && fac.DefaultColorSlot > 0
                    ? fac.DefaultColorSlot
                    : fallbackColorPalette[i % fallbackColorPalette.Length];
                if (!usedColors.Add(preferredSlot))
                {
                    for (int c = 0; c < fallbackColorPalette.Length; c++)
                    {
                        if (usedColors.Add(fallbackColorPalette[c]))
                        {
                            preferredSlot = fallbackColorPalette[c];
                            break;
                        }
                    }
                }

                seatConfigs.Add(new MatchInitializer.MatchSeatConfig
                {
                    SeatId = sid,
                    FactionId = fac?.Id ?? "faction_empire",
                    HouseColorSlot = preferredSlot,
                    IsHuman = i == 0
                });
            }

            var seats = MatchInitializer.InitializeSkirmish(_world, seatConfigs);

            _humanSeat = seats.Count > 0 ? seats[0] : null;
            _aiSeat = seats.Count > 1 ? seats[1] : null;

            Vector3 initialCamFocus = Vector3.zero;
            var primaryBase = _humanSeat != null ? _world.GetPrimaryMainBase(_humanSeat.SeatId) : null;
            if (primaryBase != null)
            {
                initialCamFocus = new Vector3(primaryBase.Position.X, 0f, primaryBase.Position.Z);
            }

            _waterInteraction = new WaterInteractionRenderer(_world, _matchScope);
            _viewSync = new EntityViewSync(_world, _assets, _materials, _fxAudio, transform, _matchScope,
                _waterInteraction, MapView.ScatterInstancer, MapView.BridgeVisuals);

            if (enforceLocalFogOfWar && _humanSeat != null)
            {
                _fogOverlay = new FogOfWarOverlay(_humanSeat.FogState, _map.Terrain, _matchScope);
            }
            else
            {
                FogOfWarOverlay.DisableGlobalFogOfWar();
            }

            var camGo = new GameObject("Battlefield_RtsCamera");
            camGo.transform.SetParent(transform, false);
            _matchScope.Track(camGo, UnityObjectReleaser.Release);
            _cameraController = camGo.AddComponent<RtsCameraController>();
            _cameraController.Initialize(_db.GlobalRules.CameraControls, _map.Terrain, initialCamFocus);
            ApplyCameraResetKeybinding();
            MapView.ScatterInstancer?.SetCullCamera(_cameraController.Camera);
            MapView.VeinCarpet?.SetCullCamera(_cameraController.Camera);

            _humanInput = gameObject.GetComponent<HumanInputSeat>();
            if (_humanInput == null) _humanInput = gameObject.AddComponent<HumanInputSeat>();
            _humanInput.Bind(_world, _humanSeat, _cameraController.Camera, _matchScope, _assets, _materials, _cameraController);

            _hud ??= GetComponent<IBattlefieldHud>();
            if (_hud == null && s_hudFactory != null)
            {
                _hud = s_hudFactory(gameObject);
            }
            _hud?.Bind(this, _world, _humanSeat, _humanInput, _cameraController, _assets, _matchScope);

            if (primaryBase != null)
            {
                _humanInput.SelectSingleEntity(primaryBase.EntityId);
            }

            RefreshCachedVisibilityFilter();

            _hotReload = new HotReloadBus(packsRoot, debounceMs: 20);
            _hotReload.Start();
            _matchScope.Track(_hotReload);

            _isReady = true;
            OnMatchBooted?.Invoke(_world, _aiSeat);
            Debug.Log($"[CNC-BATTLEFIELD] Booted parametric/external map '{mapId}' ({MapView.TerrainChunkCount} chunks, {MapView.RoadRibbonCount} roads, {MapView.ScatteredInstanceCount} real instanced props, {_world.Entities.Count} entities).");
        }

        private void Update()
        {
            if (!_isReady || _world == null) return;

            PollStressBenchmarkHotkeys();

            // Time-sliced HPA* intra-chunk edge prewarm (1.5ms/frame cap during opening seconds -> 0 load stall & 0 first-water hitch!)
            if (_map?.Nav?.ChunkGraph != null && !_map.Nav.ChunkGraph.IsFullPrewarmComplete)
            {
                _map.Nav.ChunkGraph.TickIncrementalPrewarm(1.5);
            }

            _hotReload?.DrainOnMainThread(ApplyHotReloadIncremental);
            if (!_isReady || _world == null) return;

            float fixedStep = 1f / Mathf.Max(1, _db.GlobalRules.SimTickHz);
            _simAccumulator += Mathf.Min(Time.deltaTime, 0.25f);
            bool ticked = false;
            while (_simAccumulator >= fixedStep)
            {
                _simAccumulator -= fixedStep;
                long t0 = Stopwatch.GetTimestamp();
                _world.Step(fixedStep);
                _lastSimTickMs = (float)((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                _viewSync.ConsumeSimEvents();
                _humanInput?.ConsumeSimStepEvents();
                MapView?.ScatterInstancer?.TickVehicleClutterReactions(_world);
                OnAfterSimTick?.Invoke();
                ticked = true;
            }

            if (ticked)
            {
                if (enforceLocalFogOfWar)
                {
                    _fogOverlay?.SyncIfDirty();
                }
                // Throttle expensive full-roster observation snapshot rebuilds in massive battles (>300 units)
                float nowRt = Time.realtimeSinceStartup;
                if (_world.Entities.Count <= 300 || (nowRt - _lastObsRefreshRealtime) >= 0.25f)
                {
                    _humanInput?.RefreshObservationCache();
                    _lastObsRefreshRealtime = nowRt;
                }
                RefreshCachedVisibilityFilter();

                if (_stressBenchmarkActive && (nowRt - _lastStressLogRealtime) >= 2.0f)
                {
                    _lastStressLogRealtime = nowRt;
                    float fps = Time.smoothDeltaTime > 1e-4f ? 1f / Time.smoothDeltaTime : 0f;
                    Debug.Log($"[CNC-STRESS] Entities={_world.Entities.Count} | SimTick={_lastSimTickMs:F2}ms | Render={fps:F1} FPS | Tier0_GO={_viewSync.ActiveEntityViewCount} | Tier1_GPUInst={_viewSync.LastInstancedUnitCount} | InstProj={_viewSync.LastInstancedProjectileCount}");
                }
            }

            float alpha = _simAccumulator / fixedStep;
            InterpolationAlpha = alpha;
            _viewSync.SyncInterpolated(alpha, enforceLocalFogOfWar ? _cachedVisibleEntityIds : null);
            _waterInteraction?.RenderFrame(Time.deltaTime, alpha, enforceLocalFogOfWar ? _cachedVisibleEntityIds : null);
        }

        private float _lastSimTickMs;
        private float _lastStressLogRealtime;
        private bool _stressBenchmarkActive;

        private void PollStressBenchmarkHotkeys()
        {
            var kb = Keyboard.current;
            if (kb == null) return;
            bool mods = (kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed) &&
                        (kb.leftShiftKey.isPressed || kb.rightShiftKey.isPressed);
            if (!mods) return;

            if (kb.f9Key.wasPressedThisFrame) SpawnStressBattle(1000);
            else if (kb.f10Key.wasPressedThisFrame) SpawnStressBattle(5000);
            else if (kb.f11Key.wasPressedThisFrame) SpawnStressBattle(10000);
        }

        public void SpawnStressBattle(int totalUnits)
        {
            if (_world == null || _map == null || totalUnits <= 0) return;
            string[] p1Roster = { "unit_empire_tsunami_tank", "unit_empire_mecha_tengu", "unit_empire_imperial_warrior" };
            string[] p2Roster = { "unit_allied_guardian_tank", "unit_allied_ifv", "unit_allied_peacekeeper" };

            var p1Ids = new List<int>(totalUnits / 2 + 1);
            var p2Ids = new List<int>(totalUnits / 2 + 1);
            var playable = _map.Terrain.PlayableBounds;
            int cols = Math.Max(10, (int)Math.Ceiling(Math.Sqrt(totalUnits * 0.5)));

            int p1Seat = _humanSeat != null ? _humanSeat.SeatId : 1;
            int p2Seat = _aiSeat != null ? _aiSeat.SeatId : 2;
            var sw = Stopwatch.StartNew();

            for (int i = 0; i < totalUnits; i++)
            {
                bool isP1 = (i & 1) == 0;
                int halfIdx = i >> 1;
                int row = halfIdx / cols;
                int col = halfIdx % cols;
                float cx = isP1 ? -190f + (col - cols * 0.5f) * 1.15f : 185f + (col - cols * 0.5f) * 1.15f;
                float cz = isP1 ? 150f + (row - cols * 0.25f) * 1.15f : -155f + (row - cols * 0.25f) * 1.15f;
                cx = Math.Max(playable.MinX + 4f, Math.Min(playable.MaxX - 4f, cx));
                cz = Math.Max(playable.MinZ + 4f, Math.Min(playable.MaxZ - 4f, cz));
                string defId = isP1 ? p1Roster[halfIdx % p1Roster.Length] : p2Roster[halfIdx % p2Roster.Length];
                var e = _world.SpawnEntity(defId, isP1 ? p1Seat : p2Seat, new Float3(cx, 0f, cz));
                if (e != null)
                {
                    if (isP1) p1Ids.Add(e.EntityId);
                    else p2Ids.Add(e.EntityId);
                }
            }

            if (_humanSeat != null && p1Ids.Count > 0)
            {
                _humanSeat.SubmitCommand(new SeatCommand
                {
                    CommandId = $"stress_p1_{totalUnits}_{_world.WorldTick}",
                    SeatId = p1Seat,
                    Kind = SeatCommandKind.AttackMove,
                    EntityIds = p1Ids,
                    TargetPosition = new Float3(-10f, 0f, 10f)
                });
            }
            if (_aiSeat != null && p2Ids.Count > 0)
            {
                _aiSeat.SubmitCommand(new SeatCommand
                {
                    CommandId = $"stress_p2_{totalUnits}_{_world.WorldTick}",
                    SeatId = p2Seat,
                    Kind = SeatCommandKind.AttackMove,
                    EntityIds = p2Ids,
                    TargetPosition = new Float3(10f, 0f, -10f)
                });
            }

            sw.Stop();
            _stressBenchmarkActive = true;
            _lastStressLogRealtime = Time.realtimeSinceStartup - 2.0f;
            Debug.Log($"[CNC-STRESS] Spawned {p1Ids.Count + p2Ids.Count} mixed units & dispatched Sparse Flow Field march in {sw.Elapsed.TotalMilliseconds:F1}ms! (Hotkeys: Ctrl+Shift+F9=1K, F10=5K, F11=10K)");
        }

        private float _lastObsRefreshRealtime = -999f;

        private void RefreshCachedVisibilityFilter()
        {
            if (!enforceLocalFogOfWar || _humanSeat == null || _world == null)
            {
                _cachedVisibleEntityIds.Clear();
                return;
            }
            _world.CollectVisibleEntityIds(_humanSeat.SeatId, _cachedVisibleEntityIds);
        }

        private FactionSpec ResolveSeatFactionFromMap(int seatIndex)
        {
            var spawns = _map?.Spec?.GameplayAnchors?.SpawnPoints;
            if (spawns == null) return null;
            for (int i = 0; i < spawns.Count; i++)
            {
                var sp = spawns[i];
                int spSeat = sp.SeatIndex > 0 ? sp.SeatIndex : 1;
                if (spSeat != seatIndex || string.IsNullOrEmpty(sp.EntityId)) continue;
                if (_db.Entities.TryGetById(sp.EntityId, out var ent) &&
                    !string.IsNullOrEmpty(ent.FactionId) &&
                    _db.Factions.TryGetById(ent.FactionId, out var fac))
                {
                    return fac;
                }
            }
            return null;
        }

        private void ApplyHotReloadIncremental(HotReloadBatch batch)
        {
            if (batch != null && (batch.HasCategory(HotReloadCategory.Map) || batch.HasCategory(HotReloadCategory.Biome)))
            {
                HotReloadCount++;
                _ = RestartCurrentMatchAsync();
                return;
            }

            _packFs.Rescan(_diagnostics);
            _db = ContentDatabase.Load(_packFs, _diagnostics);
            _world.ReloadDatabase(_db);
            _materials.UpdateDatabase(_db);
            _fxAudio.UpdateDatabase(_db);
            _cameraController?.UpdateRules(_db.GlobalRules.CameraControls);
            _humanInput?.RefreshKeybindings();
            _hud?.RebuildCatalog();

            if (_styleDirector?.ActiveStyle != null && _db.Styles.TryGetById(_styleDirector.ActiveStyle.Id, out var refreshedStyle))
            {
                _styleDirector.ApplyStyleImmediate(refreshedStyle);
            }
            for (int i = 0; i < _db.Materials.Count; i++)
            {
                _materials.RefreshScalarsInPlace(_db.Materials[i]);
            }
            _cameraController?.UpdateRules(_db.GlobalRules.CameraControls);
            ApplyCameraResetKeybinding();
            HotReloadCount++;
        }

        private void ApplyCameraResetKeybinding()
        {
            if (_cameraController == null) return;
            string binding = _db?.Keybindings?.GetBinding("ResetCameraView", "Backspace") ?? "Backspace";
            if (!CncInputReader.TryParseKey(binding, out var key))
            {
                key = UnityEngine.InputSystem.Key.Backspace;
            }
            _cameraController.SetResetViewKey(key);
        }

        private void OnDestroy()
        {
            _hud?.Unbind();
            _humanInput?.Unbind();
            _matchScope?.Dispose();
            _matchScope = null;
        }
    }
}
