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
    /// Wires MapViewAssembler (chunks + water + roads + GPU instanced scatter), FogOfWarOverlay,
    /// StyleDirector, 20Hz SimulationWorld, EntityViewSync, DataDrivenFxAndAudioSystem,
    /// RtsCameraController, HumanInputSeat, and full ContentDatabase HotReloadBus.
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
        private HotReloadBus _hotReload;

        private IPlayerSeat _humanSeat;
        private IPlayerSeat _aiSeat;
        private float _simAccumulator;
        private bool _isReady;

        public string DefaultMapId => defaultMapId;
        public SimulationWorld World => _world;
        public IPlayerSeat HumanSeat => _humanSeat;
        public IPlayerSeat AiSeat => _aiSeat;
        public AssembledMapView MapView { get; private set; }

        public event Action<SimulationWorld, IPlayerSeat> OnMatchBooted;
        public event Action OnAfterSimTick;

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
                    : "modern_tactical_bright");
            if (_db.Styles.TryGetById(styleId, out var styleSpec))
            {
                await _styleDirector.ApplyStyleAsync(styleSpec);
            }

            MapView = await MapViewAssembler.AssembleAsync(_map, _db, _assets, _materials, transform, _matchScope);

            _world = new SimulationWorld(_db, _map);
            _humanSeat = _world.RegisterSeat(seatId: 1, factionId: "faction_allies", houseColorSlot: 1, isHuman: true, startingFunds: 5000);
            _aiSeat = _world.RegisterSeat(seatId: 2, factionId: "faction_soviet", houseColorSlot: 2, isHuman: false, startingFunds: 5000);

            Vector3 initialCamFocus = Vector3.zero;
            var spawns = _map.Spec.GameplayAnchors?.SpawnPoints;
            if (spawns != null)
            {
                for (int i = 0; i < spawns.Count; i++)
                {
                    var sp = spawns[i];
                    float px = sp.PositionXZ != null && sp.PositionXZ.Length >= 1 ? sp.PositionXZ[0] : 0f;
                    float pz = sp.PositionXZ != null && sp.PositionXZ.Length >= 2 ? sp.PositionXZ[1] : 0f;
                    int seatOwner = sp.SeatIndex > 0 ? sp.SeatIndex : 1;
                    string defId = !string.IsNullOrEmpty(sp.EntityId) ? sp.EntityId : "unit_allied_guardian_tank";
                    _world.SpawnEntity(defId, seatOwner, new Float3(px, 0f, pz), sp.YawDeg);
                    if (seatOwner == 1)
                    {
                        _world.SpawnEntity("unit_allied_mcv", 1, new Float3(px + 8f, 0f, pz), sp.YawDeg);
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

            _humanInput = gameObject.GetComponent<HumanInputSeat>() ?? gameObject.AddComponent<HumanInputSeat>();
            _humanInput.Bind(_world, _humanSeat, _cameraController.Camera, _matchScope);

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
            while (_simAccumulator >= fixedStep)
            {
                _simAccumulator -= fixedStep;
                _world.Step(fixedStep);
                _viewSync.ConsumeSimEvents();
                OnAfterSimTick?.Invoke();
            }

            _fogOverlay?.SyncIfDirty();

            float alpha = _simAccumulator / fixedStep;
            HashSet<int> visibleFilter = null;
            if (enforceLocalFogOfWar && _humanSeat != null)
            {
                var obs = _humanSeat.CaptureObservation();
                visibleFilter = new HashSet<int>(obs.VisibleEntities.Count);
                for (int i = 0; i < obs.VisibleEntities.Count; i++)
                {
                    visibleFilter.Add(obs.VisibleEntities[i].EntityId);
                }
            }

            _viewSync.SyncInterpolated(alpha, visibleFilter);
        }

        private void ApplyHotReloadIncremental()
        {
            _packFs.Rescan(_diagnostics);
            _db = ContentDatabase.Load(_packFs, _diagnostics);
            _world.ReloadDatabase(_db);

            if (_styleDirector?.ActiveStyle != null && _db.Styles.TryGetById(_styleDirector.ActiveStyle.Id, out var refreshedStyle))
            {
                _styleDirector.ApplyStyleImmediate(refreshedStyle);
            }
            for (int i = 0; i < _db.Materials.Count; i++)
            {
                _materials.RefreshScalarsInPlace(_db.Materials[i]);
            }
            _cameraController?.UpdateRules(_db.GlobalRules.CameraControls);
        }

        private void OnDestroy()
        {
            _matchScope?.Dispose();
            _matchScope = null;
        }
    }
}
