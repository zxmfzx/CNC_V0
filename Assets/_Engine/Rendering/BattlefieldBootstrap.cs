using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Simulation;
using UnityEngine;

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

        [SerializeField] private string defaultMapId = "ra2_island_fortress";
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

            _world = new SimulationWorld(_db, _map);
            MapView.VeinCarpet?.BindWorld(_world);

            var fac1 = ResolveSeatFactionFromMap(1) ?? (_db.Factions.Count > 0 ? _db.Factions[0] : null);
            var fac2 = ResolveSeatFactionFromMap(2) ?? (_db.Factions.Count > 1 ? _db.Factions[1] : fac1);

            var seats = MatchInitializer.InitializeSkirmish(_world, new[]
            {
                new MatchInitializer.MatchSeatConfig
                {
                    SeatId = 1,
                    FactionId = fac1?.Id ?? "faction_empire",
                    HouseColorSlot = fac1?.DefaultColorSlot ?? 3,
                    IsHuman = true
                },
                new MatchInitializer.MatchSeatConfig
                {
                    SeatId = 2,
                    FactionId = fac2?.Id ?? "faction_soviet",
                    HouseColorSlot = fac2?.DefaultColorSlot ?? 2,
                    IsHuman = false
                }
            });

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
            _humanInput.Bind(_world, _humanSeat, _cameraController.Camera, _matchScope);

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

            _hotReload?.DrainOnMainThread(ApplyHotReloadIncremental);
            if (!_isReady || _world == null) return;

            float fixedStep = 1f / Mathf.Max(1, _db.GlobalRules.SimTickHz);
            _simAccumulator += Mathf.Min(Time.deltaTime, 0.25f);
            bool ticked = false;
            while (_simAccumulator >= fixedStep)
            {
                _simAccumulator -= fixedStep;
                _world.Step(fixedStep);
                _viewSync.ConsumeSimEvents();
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
                _humanInput?.RefreshObservationCache();
                RefreshCachedVisibilityFilter();
            }

            float alpha = _simAccumulator / fixedStep;
            InterpolationAlpha = alpha;
            _viewSync.SyncInterpolated(alpha, enforceLocalFogOfWar ? _cachedVisibleEntityIds : null);
            _waterInteraction?.RenderFrame(Time.deltaTime, alpha, enforceLocalFogOfWar ? _cachedVisibleEntityIds : null);
        }

        private void RefreshCachedVisibilityFilter()
        {
            _cachedVisibleEntityIds.Clear();
            if (!enforceLocalFogOfWar || _humanSeat == null) return;

            var obs = _humanSeat.CaptureObservation();
            for (int i = 0; i < obs.VisibleEntities.Count; i++)
            {
                _cachedVisibleEntityIds.Add(obs.VisibleEntities[i].EntityId);
            }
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
