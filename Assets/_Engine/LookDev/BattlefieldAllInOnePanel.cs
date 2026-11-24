using System.Collections.Generic;
using System.IO;
using Cnc.AgentBridge;
using Cnc.Core;
using Cnc.Rendering;
using Cnc.Simulation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cnc.LookDev
{
    /// <summary>
    /// Unified All-in-One Testing &amp; LookDev Control Panel attached to Battlefield.unity.
    /// Lets the user test EVERY engine feature from one single scene:
    ///   - Style presets &amp; live lighting/ACES/readability sliders + Delta JSON writeback &amp; HotReload
    ///   - Fog-of-War live toggle (Battlefield mode &lt;-&gt; Clear LookDev mode) &amp; camera bookmarks
    ///   - One-click mechanic triggers (Crushable Infantry, Radiation Terrain DOT, Falling Wreck Friendly-Fire,
    ///     Harvester+Refinery economy demo, 50ms TacticalReflex stances)
    ///   - Live AI Commander bidirectional stream &amp; LENS_REQUEST inspector
    /// </summary>
    [RequireComponent(typeof(BattlefieldBootstrap))]
    public sealed class BattlefieldAllInOnePanel : MonoBehaviour
    {
        private BattlefieldBootstrap _boot;
        private BattlefieldAgentBinder _agentBinder;
        private bool _panelVisible = false;
        private int _activeTab; // 0 = Mechanics, 1 = LookDev & Style, 2 = AI Stream
        private readonly string[] _tabNames = { "Mechanics", "Style / LookDev", "AI Stream" };

        private float _sunElev = 48f;
        private float _sunAzim = 38f;
        private float _sunInt = 2.4f;
        private float _exposure = 0.15f;
        private float _contrast = 12f;
        private float _saturation = 4f;
        private float _temp = 3f;
        private float _terrainSat = 0.88f;
        private float _unitSat = 1.05f;
        private float _unitRim = 0.11f;
        private float _cloudStrength = 0.22f;

        private string _status = "All-in-One Sandbox Ready (Press F1 to hide/show dock)";
        private Vector2 _scroll;
        private readonly List<string> _eventFeed = new List<string>(32);

        private void OnEnable()
        {
            _boot = GetComponent<BattlefieldBootstrap>();
            _agentBinder = GetComponent<BattlefieldAgentBinder>();
            if (_boot != null)
            {
                _boot.OnMatchBooted += HandleMatchBooted;
            }
        }

        private void OnDisable()
        {
            CncInputReader.UnregisterUiBlockingRect("BattlefieldAllInOnePanel");
            if (_boot != null)
            {
                _boot.OnMatchBooted -= HandleMatchBooted;
            }
        }

        private void HandleMatchBooted(SimulationWorld world, IPlayerSeat aiSeat)
        {
            SyncSlidersFromActiveStyle();
            AddFeed($"Match booted: {world.Map.Spec.DisplayName} | Entities={world.Entities.Count}");
        }

        private static float GetUiScale()
        {
            return Mathf.Clamp(Screen.height / 1080f, 1.0f, 2.2f);
        }

        private Rect GetDockRectLogical(float scale)
        {
            float vh = Screen.height / scale;
            return _panelVisible
                ? new Rect(14f, 14f, 360f, vh - 28f)
                : new Rect(14f, 14f, 160f, 28f);
        }

        private Rect GetDockRectPhysical()
        {
            float s = GetUiScale();
            var r = GetDockRectLogical(s);
            return new Rect(r.x * s, r.y * s, r.width * s, r.height * s);
        }

        private void Update()
        {
            if (CncInputReader.WasKeyPressed(Key.F1))
            {
                _panelVisible = !_panelVisible;
            }
            CncInputReader.RegisterUiBlockingRect("BattlefieldAllInOnePanel", GetDockRectPhysical());
        }

        private void SyncSlidersFromActiveStyle()
        {
            var s = _boot?.StyleDirector?.ActiveStyle;
            if (s == null) return;
            _sunElev = s.Lighting.SunElevationDeg;
            _sunAzim = s.Lighting.SunAzimuthDeg;
            _sunInt = s.Lighting.SunIntensity;
            _exposure = s.ColorGrading.PostExposure;
            _contrast = s.ColorGrading.Contrast;
            _saturation = s.ColorGrading.Saturation;
            _temp = s.ColorGrading.WhiteBalanceTemp;
            _terrainSat = s.Readability.TerrainSaturationMul;
            _unitSat = s.Readability.UnitSaturationMul;
            _unitRim = s.Readability.UnitRimHighlight;
            _cloudStrength = s.Atmosphere.CloudShadowStrength;
        }

        private void OnGUI()
        {
            if (_boot == null || _boot.World == null) return;

            float uiScale = GetUiScale();
            var prevMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(uiScale, uiScale, 1f));

            Rect dockRect = GetDockRectLogical(uiScale);
            CncInputReader.RegisterUiBlockingRect("BattlefieldAllInOnePanel", GetDockRectPhysical());

            if (!_panelVisible)
            {
                if (GUI.Button(dockRect, "Dev Test Dock (F1)"))
                {
                    _panelVisible = true;
                }
                GUI.matrix = prevMatrix;
                return;
            }

            GUILayout.BeginArea(
                dockRect,
                "CNC All-in-One Test & LookDev Dock (F1)",
                GUI.skin.window);

            // Global Fog-of-War toggle & Camera jumps always accessible at top
            GUILayout.BeginHorizontal();
            bool fow = _boot.EnforceLocalFogOfWar;
            if (GUILayout.Button(fow ? "Fog of War: ON" : "Fog of War: OFF (Clear View)"))
            {
                _boot.EnforceLocalFogOfWar = !fow;
                _status = _boot.EnforceLocalFogOfWar ? "Fog of War enabled." : "Fog of War disabled (full map visible).";
            }
            if (GUILayout.Button("Reload Packs", GUILayout.Width(100)))
            {
                _boot.ForceHotReload();
                SyncSlidersFromActiveStyle();
                _status = $"HotReloaded ContentPacks (#{_boot.HotReloadCount}).";
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Cam: Base SW")) _boot.CameraController?.FocusOn(new Vector3(-76f, 0f, -72f));
            if (GUILayout.Button("Cam: Center")) _boot.CameraController?.FocusOn(new Vector3(0f, 0f, 0f));
            if (GUILayout.Button("Cam: Sea/NE")) _boot.CameraController?.FocusOn(new Vector3(68f, 0f, -40f));
            GUILayout.EndHorizontal();

            _activeTab = GUILayout.Toolbar(_activeTab, _tabNames);
            GUILayout.Space(6);

            _scroll = GUILayout.BeginScrollView(_scroll);
            if (_activeTab == 0) DrawMechanicsTab();
            else if (_activeTab == 1) DrawStyleLookDevTab();
            else DrawAiStreamTab();
            GUILayout.EndScrollView();

            GUILayout.Label(_status, GUI.skin.box);
            GUILayout.EndArea();
            GUI.matrix = prevMatrix;
        }

        private void DrawMechanicsTab()
        {
            var world = _boot.World;
            GUILayout.Label("1. Unit Combat, Crush & Formation Separation", GUI.skin.box);
            if (GUILayout.Button("Spawn 3 Allied Tanks @ Base (Test Separation)"))
            {
                for (int i = 0; i < 3; i++)
                {
                    world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(-64f, 0f, -64f));
                }
                _status = "Spawned 3 overlapping tanks -> watch SpatialHashGrid fan them out!";
                AddFeed("Spawned 3 Allied Tanks at (-64, -64)");
            }

            if (GUILayout.Button("Spawn Enemy Infantry + Tank @ Center (Test Combat/Crush)"))
            {
                world.SpawnEntity("unit_soviet_conscript", 2, new Float3(-4f, 0f, 0f));
                world.SpawnEntity("unit_soviet_conscript", 2, new Float3(0f, 0f, 3f));
                world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(8f, 0f, 0f));
                world.SpawnEntity("unit_empire_king_oni", 2, new Float3(12f, 0f, -6f));
                _boot.CameraController?.FocusOn(Vector3.zero);
                _status = "Spawned Soviet/Empire force at Center Pass!";
                AddFeed("Spawned enemy test force at Center (0,0)");
            }

            GUILayout.Space(6);
            GUILayout.Label("2. Terrain Hazards & Unified Falling Wreck", GUI.skin.box);
            if (GUILayout.Button("Drop 20s Radiation Zone @ Center (Hurts Infantry, Tanks Immune)"))
            {
                world.AddDynamicSurfaceZone("RadiationZone", new Float2(0f, 0f), radiusMeters: 22f, durationSec: 20f);
                world.SpawnEntity("unit_soviet_conscript", 2, new Float3(0f, 0f, 0f));
                _boot.CameraController?.FocusOn(Vector3.zero);
                _status = "Dropped RadiationZone @ (0,0) for 20s -> Infantry takes DOT, Tanks take 0!";
                AddFeed("Dropped RadiationZone @ (0,0)");
            }

            if (GUILayout.Button("Drop Falling Aircraft Wreck @ Center (Friendly Fire!)"))
            {
                world.SpawnEntity("unit_allied_guardian_tank", 1, new Float3(10f, 0f, 0f));
                world.SpawnEntity("unit_soviet_hammer_tank", 2, new Float3(12f, 0f, 1f));
                world.SpawnBallisticProjectile(
                    ownerSeatId: 1,
                    weaponId: "wpn_aircraft_wreck_crash",
                    visualModelId: "model_allied_guardian_tank",
                    startPos: new Float3(-6f, 26f, 0f),
                    initialVelocity: new Float3(8.5f, 1.0f, 0f));
                _boot.CameraController?.FocusOn(new Vector3(10f, 0f, 0f));
                _status = "Launched tumbling wreck projectile -> impacts near (10,0) with 100% Friendly Fire!";
                AddFeed("Dropped falling wreck projectile toward (10,0)");
            }

            GUILayout.Space(6);
            GUILayout.Label("3. Economy, Deploy & 50ms Tactical Reflex", GUI.skin.box);
            if (GUILayout.Button("Setup Refinery + Auto-Harvester @ SW Ore"))
            {
                world.SpawnEntity("struct_allied_conyard", 1, new Float3(-76f, 0f, -72f));
                world.SpawnEntity("struct_allied_refinery", 1, new Float3(-86f, 0f, -54f));
                world.SpawnEntity("unit_allied_harvester", 1, new Float3(-89f, 0f, -50f));
                _boot.CameraController?.FocusOn(new Vector3(-86f, 0f, -54f));
                _status = "Harvester started auto-mining SW Ore -> watch Funds climb!";
                AddFeed("Setup ConYard + Refinery + Auto-Harvester @ SW");
            }

            if (GUILayout.Button("Set Selected Units -> KiteAtMaxRange Reflex"))
            {
                var sel = _boot.HumanInput?.SelectedEntityIds;
                if (sel != null && sel.Count > 0)
                {
                    var ack = _boot.HumanSeat.SubmitCommand(new SeatCommand
                    {
                        CommandId = "ui_kite",
                        SeatId = _boot.HumanSeat.SeatId,
                        Kind = SeatCommandKind.SetReflexStance,
                        EntityIds = new List<int>(sel),
                        StanceTag = "KiteAtMaxRange"
                    });
                    _status = $"[{ack.Code}] Set {sel.Count} unit(s) -> KiteAtMaxRange";
                }
                else
                {
                    _status = "Select at least 1 unit first (LMB click/drag).";
                }
            }

            GUILayout.Space(6);
            GUILayout.Label($"World Tick: {world.WorldTick} | Entities: {world.Entities.Count} | Projectiles: {world.Projectiles.Count} | Scattered Props: {_boot.MapView?.ScatteredInstanceCount ?? 0}");
        }

        private void DrawStyleLookDevTab()
        {
            var db = _boot.Database;
            if (db == null) return;

            GUILayout.Label($"Active Style: {_boot.StyleDirector?.ActiveStyle?.Id ?? "None"} | SRP Materials: {_boot.MaterialPool?.PooledUnitMaterialCount ?? 0}");

            GUILayout.BeginHorizontal();
            for (int i = 0; i < db.Styles.Count; i++)
            {
                var st = db.Styles[i];
                if (GUILayout.Button(st.Id))
                {
                    _ = ApplyPresetAsync(st.Id);
                }
            }
            GUILayout.EndHorizontal();

            if (db.UiThemes != null && db.UiThemes.Count > 0 && _boot.Sidebar != null)
            {
                GUILayout.Space(4);
                GUILayout.Label($"UI Skin Theme: {_boot.Sidebar.ActiveTheme?.Id ?? "Default"}", GUI.skin.box);
                GUILayout.BeginHorizontal();
                for (int i = 0; i < db.UiThemes.Count; i++)
                {
                    var ut = db.UiThemes[i];
                    if (GUILayout.Button(ut.Id))
                    {
                        _boot.Sidebar.SetThemeOverride(ut.Id);
                        _status = $"Switched UI Skin -> {ut.Id}";
                    }
                }
                GUILayout.EndHorizontal();
            }

            bool dirty = false;
            dirty |= DrawSlider("Sun Elevation", ref _sunElev, 10f, 85f);
            dirty |= DrawSlider("Sun Azimuth", ref _sunAzim, 0f, 360f);
            dirty |= DrawSlider("Sun Intensity", ref _sunInt, 0.4f, 4.5f);
            dirty |= DrawSlider("ACES Exposure", ref _exposure, -1.5f, 1.5f);
            dirty |= DrawSlider("ACES Contrast", ref _contrast, -30f, 50f);
            dirty |= DrawSlider("ACES Saturation", ref _saturation, -40f, 40f);
            dirty |= DrawSlider("White Balance", ref _temp, -30f, 30f);
            dirty |= DrawSlider("Terrain Sat", ref _terrainSat, 0.4f, 1.3f);
            dirty |= DrawSlider("Unit Sat", ref _unitSat, 0.6f, 1.4f);
            dirty |= DrawSlider("Unit Rim", ref _unitRim, 0.0f, 0.35f);
            dirty |= DrawSlider("Cloud Shadow", ref _cloudStrength, 0.0f, 0.6f);

            if (dirty) ApplyLiveOverrides();

            GUILayout.Space(6);
            if (GUILayout.Button("Write Delta JSON -> 10_hd_override"))
            {
                WriteDeltaStyleToOverridePack();
            }
        }

        private void DrawAiStreamTab()
        {
            var session = _agentBinder?.ActiveSession;
            GUILayout.Label(session != null
                ? $"AI Channel: {session.ChannelName} | Heartbeats: {session.HeartbeatsSent} | Cmds: {session.CommandsDispatched} | Lens: {session.LensResponsesSent}"
                : "AI Session not bound.");

            if (GUILayout.Button("Force Heartbeat Digest Push"))
            {
                session?.SendHeartbeatDigest();
                AddFeed("[OUT] Manual HEARTBEAT_DIGEST sent to AI Seat 2.");
            }

            if (session != null)
            {
                for (int i = 0; i < session.RecentThoughts.Count; i++)
                {
                    GUILayout.Label(session.RecentThoughts[i], GUI.skin.box);
                }
            }

            GUILayout.Label("Recent Event Feed:", GUI.skin.box);
            for (int i = _eventFeed.Count - 1; i >= 0; i--)
            {
                GUILayout.Label(_eventFeed[i]);
            }
        }

        private async System.Threading.Tasks.Task ApplyPresetAsync(string styleId)
        {
            await _boot.ApplyStyleByIdAsync(styleId);
            SyncSlidersFromActiveStyle();
            _status = $"Switched style -> {styleId}";
        }

        private void ApplyLiveOverrides()
        {
            var cur = _boot.StyleDirector?.ActiveStyle;
            if (cur == null) return;

            var patched = new StyleSpec
            {
                SchemaVersion = cur.SchemaVersion,
                Id = cur.Id,
                Extends = cur.Extends,
                DisplayName = cur.DisplayName,
                Lighting = new StyleLightingSpec
                {
                    SunAzimuthDeg = _sunAzim,
                    SunElevationDeg = _sunElev,
                    SunColorHex = cur.Lighting.SunColorHex,
                    SunIntensity = _sunInt,
                    FillLight1 = cur.Lighting.FillLight1,
                    AmbientSkyHex = cur.Lighting.AmbientSkyHex,
                    AmbientEquatorHex = cur.Lighting.AmbientEquatorHex,
                    AmbientGroundHex = cur.Lighting.AmbientGroundHex,
                    EnvironmentMapUri = cur.Lighting.EnvironmentMapUri,
                    IblIntensity = cur.Lighting.IblIntensity,
                    ShadowStrength = cur.Lighting.ShadowStrength,
                    ShadowMaxDistanceMeters = cur.Lighting.ShadowMaxDistanceMeters
                },
                ColorGrading = new StyleColorGradingSpec
                {
                    Tonemapper = cur.ColorGrading.Tonemapper,
                    PostExposure = _exposure,
                    Contrast = _contrast,
                    Saturation = _saturation,
                    WhiteBalanceTemp = _temp
                },
                Readability = new StyleReadabilitySpec
                {
                    TerrainSaturationMul = _terrainSat,
                    TerrainLumaClamp = cur.Readability.TerrainLumaClamp,
                    PropSaturationMul = cur.Readability.PropSaturationMul,
                    UnitSaturationMul = _unitSat,
                    HouseColorSaturationMul = cur.Readability.HouseColorSaturationMul,
                    ContactAoStrength = cur.Readability.ContactAoStrength,
                    UnitRimHighlight = _unitRim
                },
                Atmosphere = new StyleAtmosphereSpec
                {
                    FogStartMeters = cur.Atmosphere.FogStartMeters,
                    FogEndMeters = cur.Atmosphere.FogEndMeters,
                    FogHeightFalloff = cur.Atmosphere.FogHeightFalloff,
                    FogColorHex = cur.Atmosphere.FogColorHex,
                    CloudShadowTexture = cur.Atmosphere.CloudShadowTexture,
                    CloudShadowScaleMeters = cur.Atmosphere.CloudShadowScaleMeters,
                    CloudShadowStrength = _cloudStrength,
                    CloudShadowVelocity = cur.Atmosphere.CloudShadowVelocity
                }
            };

            _boot.StyleDirector.ApplyStyleImmediate(patched);
        }

        private void WriteDeltaStyleToOverridePack()
        {
            var cur = _boot.StyleDirector?.ActiveStyle;
            if (cur == null || _boot.FileSystem == null) return;

            string outDir = Path.Combine(_boot.FileSystem.RootDirectory, "10_hd_override", "styles");
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, $"{cur.Id}.style.json");

            var delta = new JObject
            {
                ["schemaVersion"] = 1,
                ["id"] = cur.Id,
                ["lighting"] = new JObject
                {
                    ["sunAzimuthDeg"] = Mathf.Round(_sunAzim * 10f) / 10f,
                    ["sunElevationDeg"] = Mathf.Round(_sunElev * 10f) / 10f,
                    ["sunIntensity"] = Mathf.Round(_sunInt * 100f) / 100f
                },
                ["colorGrading"] = new JObject
                {
                    ["postExposure"] = Mathf.Round(_exposure * 100f) / 100f,
                    ["contrast"] = Mathf.Round(_contrast * 10f) / 10f,
                    ["saturation"] = Mathf.Round(_saturation * 10f) / 10f,
                    ["whiteBalanceTemp"] = Mathf.Round(_temp * 10f) / 10f
                },
                ["readability"] = new JObject
                {
                    ["terrainSaturationMul"] = Mathf.Round(_terrainSat * 100f) / 100f,
                    ["unitSaturationMul"] = Mathf.Round(_unitSat * 100f) / 100f,
                    ["unitRimHighlight"] = Mathf.Round(_unitRim * 1000f) / 1000f
                },
                ["atmosphere"] = new JObject
                {
                    ["cloudShadowStrength"] = Mathf.Round(_cloudStrength * 100f) / 100f
                }
            };

            File.WriteAllText(outPath, delta.ToString(Formatting.Indented));
            _status = $"Saved delta -> 10_hd_override/styles/{cur.Id}.style.json";
        }

        private void AddFeed(string msg)
        {
            _eventFeed.Add(msg);
            if (_eventFeed.Count > 24) _eventFeed.RemoveAt(0);
        }

        private static bool DrawSlider(string label, ref float value, float min, float max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{label}: {value:F2}", GUILayout.Width(155));
            float next = GUILayout.HorizontalSlider(value, min, max);
            GUILayout.EndHorizontal();
            if (!Mathf.Approximately(next, value))
            {
                value = next;
                return true;
            }
            return false;
        }
    }
}
