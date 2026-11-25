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
    /// End-to-end runtime entry point for the &lt;30KB Battlefield.unity shell scene.
    /// Zero hardcoded faction or unit IDs: seats and starting forces are driven 100% by
    /// ContentDatabase.Factions and MapSpec.GameplayAnchors.
    /// </summary>
    public sealed class BattlefieldBootstrap : MonoBehaviour
    {
        [SerializeField] private string defaultMapId = "skirmish_sandbox";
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
        private FogOfWarOverlay _fogOverlay;
        private RtsCameraController _cameraController;
        private HumanInputSeat _humanInput;
        private CncClassicSidebar _sidebar;
        private HotReloadBus _hotReload;

        private IPlayerSeat _humanSeat;
        private IPlayerSeat _aiSeat;
        private readonly HashSet<int> _cachedVisibleEntityIds = new HashSet<int>(128);
        private float _simAccumulator;
        private bool _isReady;

        public string DefaultMapId => defaultMapId;
        public ContentDatabase Database => _db;
        public PackFileSystem FileSystem => _packFs;
        public StyleDirector StyleDirector => _styleDirector;
        public MaterialPool MaterialPool => _materials;
        public SimulationWorld World => _world;
        public IPlayerSeat HumanSeat => _humanSeat;
        public IPlayerSeat AiSeat => _aiSeat;
        public HumanInputSeat HumanInput => _humanInput;
        public CncClassicSidebar Sidebar => _sidebar;
        public RtsCameraController CameraController => _cameraController;
        public AssembledMapView MapView { get; private set; }
        public int HotReloadCount { get; private set; }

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
                ApplyHotReloadIncremental();
            }
        }

        public event Action<SimulationWorld, IPlayerSeat> OnMatchBooted;
        public event Action OnAfterSimTick;

        private void Awake()
        {
            // Cap frame rate cleanly at 120 FPS (vSyncCount=0 so Application.targetFrameRate is respected).
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 120;
        }

        private async void Start()
        {
            await BootMatchAsync(defaultMapId);
        }

        public async Task BootMatchAsync(string mapId)
        {
            _isReady = false;
            _matchScope?.Dispose();
            _matchScope = new DisposableScope($"Battlefield_{mapId}");
            _diagnostics = new DiagnosticSink(new UnityCncLogger());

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
            }

            MapView = await MapViewAssembler.AssembleAsync(_map, _db, _assets, _materials, transform, _matchScope);

            _world = new SimulationWorld(_db, _map);

            // Resolve Seat 1 & Seat 2 factions dynamically from map spawnPoints -> ContentDatabase.Factions (zero hardcoding!).
            var fac1 = ResolveSeatFactionFromMap(1) ?? (_db.Factions.Count > 0 ? _db.Factions[0] : null);
            var fac2 = ResolveSeatFactionFromMap(2) ?? (_db.Factions.Count > 1 ? _db.Factions[1] : fac1);

            _humanSeat = _world.RegisterSeat(
                seatId: 1,
                factionId: fac1?.Id ?? "seat_1",
                houseColorSlot: fac1?.DefaultColorSlot ?? 1,
                isHuman: true,
                startingFunds: 5000);

            _aiSeat = _world.RegisterSeat(
                seatId: 2,
                factionId: fac2?.Id ?? "seat_2",
                houseColorSlot: fac2?.DefaultColorSlot ?? 2,
                isHuman: false,
                startingFunds: 5000);

            Vector3 initialCamFocus = Vector3.zero;
            int humanStartingMcvId = -1;
            var spawns = _map.Spec.GameplayAnchors?.SpawnPoints;
            if (spawns != null)
            {
                for (int i = 0; i < spawns.Count; i++)
                {
                    var sp = spawns[i];
                    float px = sp.PositionXZ != null && sp.PositionXZ.Length >= 1 ? sp.PositionXZ[0] : 0f;
                    float pz = sp.PositionXZ != null && sp.PositionXZ.Length >= 2 ? sp.PositionXZ[1] : 0f;
                    int seatOwner = sp.SeatIndex > 0 ? sp.SeatIndex : 1;
                    var seatFaction = seatOwner == 1 ? fac1 : fac2;

                    // Classic RA2 match start: every seat always starts with a default MCV right at its spawn anchor.
                    string builderId = FindDeployableBuilderId(seatFaction?.Id);
                    SimEntity spawnedMcv = null;
                    if (!string.IsNullOrEmpty(builderId))
                    {
                        spawnedMcv = _world.SpawnEntity(builderId, seatOwner, new Float3(px, 0f, pz), sp.YawDeg);
                        if (seatOwner == 1 && spawnedMcv != null && humanStartingMcvId < 0)
                        {
                            humanStartingMcvId = spawnedMcv.EntityId;
                        }
                    }

                    string defId = !string.IsNullOrEmpty(sp.EntityId) ? sp.EntityId : seatFaction?.StartingEntityId;
                    if (!string.IsNullOrEmpty(defId) && !string.Equals(defId, builderId, StringComparison.OrdinalIgnoreCase))
                    {
                        float unitOffset = spawnedMcv != null ? 8f : 0f;
                        _world.SpawnEntity(defId, seatOwner, new Float3(px + unitOffset, 0f, pz), sp.YawDeg);
                    }

                    if (seatOwner == 1)
                    {
                        initialCamFocus = new Vector3(px, 0f, pz);
                    }
                }
            }

            _viewSync = new EntityViewSync(_world, _assets, _materials, _fxAudio, transform, _matchScope);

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
            MapView.ScatterInstancer?.SetCullCamera(_cameraController.Camera);

            _humanInput = gameObject.GetComponent<HumanInputSeat>();
            if (_humanInput == null) _humanInput = gameObject.AddComponent<HumanInputSeat>();
            _humanInput.Bind(_world, _humanSeat, _cameraController.Camera, _matchScope);

            _sidebar = gameObject.GetComponent<CncClassicSidebar>();
            if (_sidebar == null) _sidebar = gameObject.AddComponent<CncClassicSidebar>();
            _sidebar.Bind(this, _world, _humanSeat, _humanInput, _cameraController, _assets, _matchScope);

            if (humanStartingMcvId > 0)
            {
                _humanInput.SelectSingleEntity(humanStartingMcvId);
            }

            RefreshCachedVisibilityFilter();

            _hotReload = new HotReloadBus(packsRoot, debounceMs: 20);
            _hotReload.Start();
            _matchScope.Track(_hotReload);

            _isReady = true;
            OnMatchBooted?.Invoke(_world, _aiSeat);
            Debug.Log($"[CNC-BATTLEFIELD] Booted map '{mapId}' ({MapView.TerrainChunkCount} chunks, {MapView.RoadRibbonCount} roads, {MapView.ScatteredInstanceCount} instanced props, {_world.Entities.Count} entities).");
        }

        private void Update()
        {
            if (!_isReady || _world == null) return;

            _hotReload?.DrainOnMainThread(_ => ApplyHotReloadIncremental());

            float fixedStep = 1f / Mathf.Max(1, _db.GlobalRules.SimTickHz);
            _simAccumulator += Mathf.Min(Time.deltaTime, 0.25f);
            bool ticked = false;
            while (_simAccumulator >= fixedStep)
            {
                _simAccumulator -= fixedStep;
                _world.Step(fixedStep);
                _viewSync.ConsumeSimEvents();
                OnAfterSimTick?.Invoke();
                ticked = true;
            }

            if (ticked)
            {
                _fogOverlay?.SyncIfDirty();
                _humanInput?.RefreshObservationCache();
                RefreshCachedVisibilityFilter();
            }

            float alpha = _simAccumulator / fixedStep;
            _viewSync.SyncInterpolated(alpha, enforceLocalFogOfWar ? _cachedVisibleEntityIds : null);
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

        private string FindDeployableBuilderId(string factionId)
        {
            string anyFallback = null;
            for (int i = 0; i < _db.Entities.Count; i++)
            {
                var e = _db.Entities[i];
                if (string.IsNullOrEmpty(e.DeployIntoEntityId)) continue;
                if (string.Equals(e.Category, "Structure", StringComparison.OrdinalIgnoreCase)) continue;
                anyFallback ??= e.Id;
                if (string.IsNullOrEmpty(factionId) || string.Equals(e.FactionId, factionId, StringComparison.OrdinalIgnoreCase))
                {
                    return e.Id;
                }
            }
            return anyFallback;
        }

        private void ApplyHotReloadIncremental()
        {
            _packFs.Rescan(_diagnostics);
            _db = ContentDatabase.Load(_packFs, _diagnostics);
            _world.ReloadDatabase(_db);
            _materials.UpdateDatabase(_db);
            _fxAudio.UpdateDatabase(_db);
            _sidebar?.RebuildCatalog();

            if (_styleDirector?.ActiveStyle != null && _db.Styles.TryGetById(_styleDirector.ActiveStyle.Id, out var refreshedStyle))
            {
                _styleDirector.ApplyStyleImmediate(refreshedStyle);
            }
            for (int i = 0; i < _db.Materials.Count; i++)
            {
                _materials.RefreshScalarsInPlace(_db.Materials[i]);
            }
            _cameraController?.UpdateRules(_db.GlobalRules.CameraControls);
            HotReloadCount++;
        }

        private void OnDestroy()
        {
            _matchScope?.Dispose();
            _matchScope = null;
        }
    }
}
