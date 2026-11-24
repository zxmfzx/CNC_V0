using System.Collections.Generic;
using System.IO;
using Cnc.AgentBridge;
using Cnc.Core;
using Cnc.Rendering;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cnc.LookDev
{
    /// <summary>
    /// Live LookDev parameter tuning deck + one-click delta JSON writeback to ContentPacks/10_hd_override/
    /// + AI Commander bidirectional thought-stream spectator panel.
    /// </summary>
    public sealed class LookDevOverlayPanel : MonoBehaviour
    {
        private LookDevBenchmarkBootstrap _host;
        private bool _visible = true;
        private string _statusMessage = "Ready. Drag sliders or switch style preset.";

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

        private readonly List<string> _aiThoughtLog = new List<string>();
        private Vector2 _aiScroll;

        public void Bind(LookDevBenchmarkBootstrap host)
        {
            _host = host;
            SyncSlidersFromActiveStyle();
            RefreshAiLog();
        }

        private void Update()
        {
            if (CncInputReader.WasKeyPressed(Key.F1))
            {
                _visible = !_visible;
            }
        }

        private void SyncSlidersFromActiveStyle()
        {
            var s = _host?.StyleDirector?.ActiveStyle;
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

        private void RefreshAiLog()
        {
            _aiThoughtLog.Clear();
            if (_host?.AiChannel == null) return;
            var sent = _host.AiChannel.SentJsonlHistory;
            for (int i = 0; i < sent.Count; i++)
            {
                var env = TacticalJsonlCodec.DeserializeLine(sent[i]);
                if (env != null)
                {
                    _aiThoughtLog.Add($"[OUT {env.Type}] tick={env.WorldTick} seat={env.SeatId}");
                }
            }

            while (_host.AiChannel.TryDequeueIntent(out var intent))
            {
                var payload = intent.ReadPayload<TacticalIntentPayload>();
                _aiThoughtLog.Add($"[AI THOUGHT] {payload?.ThoughtSummary}");
            }
        }

        private void OnGUI()
        {
            if (!_visible || _host == null || _host.Database == null) return;

            // Left panel: Style & PBR LookDev controls
            GUILayout.BeginArea(new Rect(14, 14, 340, Screen.height - 28), "CNC LookDev Calibration Deck (F1 Toggle)", GUI.skin.window);

            GUILayout.Label($"Active Style: {_host.StyleDirector?.ActiveStyle?.Id ?? "None"} | HotReloads: {_host.HotReloadApplyCount}");
            GUILayout.Label($"SRP Pooled Unit Materials: {_host.MaterialPool?.PooledUnitMaterialCount ?? 0}");

            GUILayout.BeginHorizontal();
            for (int i = 0; i < _host.Database.Styles.Count; i++)
            {
                var st = _host.Database.Styles[i];
                if (GUILayout.Button(st.Id))
                {
                    _ = ApplyPresetAsync(st.Id);
                }
            }
            GUILayout.EndHorizontal();

            bool dirty = false;
            dirty |= DrawSlider("Sun Elevation", ref _sunElev, 10f, 85f);
            dirty |= DrawSlider("Sun Azimuth", ref _sunAzim, 0f, 360f);
            dirty |= DrawSlider("Sun Intensity", ref _sunInt, 0.4f, 4.5f);
            dirty |= DrawSlider("ACES Exposure", ref _exposure, -1.5f, 1.5f);
            dirty |= DrawSlider("ACES Contrast", ref _contrast, -30f, 50f);
            dirty |= DrawSlider("ACES Saturation", ref _saturation, -40f, 40f);
            dirty |= DrawSlider("White Balance Temp", ref _temp, -30f, 30f);
            dirty |= DrawSlider("Terrain Saturation", ref _terrainSat, 0.4f, 1.3f);
            dirty |= DrawSlider("Unit Saturation", ref _unitSat, 0.6f, 1.4f);
            dirty |= DrawSlider("Unit Rim Highlight", ref _unitRim, 0.0f, 0.35f);
            dirty |= DrawSlider("Cloud Shadow Strength", ref _cloudStrength, 0.0f, 0.6f);

            if (dirty)
            {
                ApplyLiveOverrides();
            }

            GUILayout.Space(8);
            if (GUILayout.Button("Write Delta JSON -> 10_hd_override"))
            {
                WriteDeltaStyleToOverridePack();
            }

            if (GUILayout.Button("Force Reload ContentPacks"))
            {
                _ = ReloadAndSyncAsync();
            }

            GUILayout.Label(_statusMessage, GUI.skin.box);
            GUILayout.EndArea();

            // Right panel: AI Commander Thought-Stream Spectator
            GUILayout.BeginArea(new Rect(Screen.width - 364, 14, 350, 320), "AI Commander Stream Spectator", GUI.skin.window);
            if (GUILayout.Button("Inject Test URGENT_EVENT (Base Under Attack)"))
            {
                _host.AiChannel?.SendPerception(TacticalStreamEnvelope.Create(
                    seq: _aiThoughtLog.Count + 10,
                    type: TacticalPacketType.URGENT_EVENT,
                    seatId: 2,
                    worldTick: 120,
                    matchTimeSec: 6.0f,
                    payload: new UrgentEventPayload
                    {
                        EventKind = "HARVESTER_UNDER_ATTACK",
                        Sector = "D4",
                        ZoneId = "exp_south",
                        Summary = "Allied Guardian Tank raiding southern ore expansion!"
                    }));
                _aiThoughtLog.Add("[OUT URGENT_EVENT] HARVESTER_UNDER_ATTACK @ D4 (exp_south)");
                _aiThoughtLog.Add("[AI REFLEX] Redirecting Hammer Squad -> Kite & FocusAntiArmor");
            }

            _aiScroll = GUILayout.BeginScrollView(_aiScroll);
            for (int i = 0; i < _aiThoughtLog.Count; i++)
            {
                GUILayout.Label(_aiThoughtLog[i], GUI.skin.box);
            }
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private async System.Threading.Tasks.Task ApplyPresetAsync(string styleId)
        {
            await _host.ApplyStyleByIdAsync(styleId);
            SyncSlidersFromActiveStyle();
            _statusMessage = $"Switched style -> {styleId}";
        }

        private async System.Threading.Tasks.Task ReloadAndSyncAsync()
        {
            await _host.ReloadConfigsInPlaceAsync();
            SyncSlidersFromActiveStyle();
            _statusMessage = "Reloaded ContentPacks in-place.";
        }

        private void ApplyLiveOverrides()
        {
            var cur = _host.StyleDirector.ActiveStyle;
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

            _host.StyleDirector.ApplyStyleImmediate(patched);
        }

        private void WriteDeltaStyleToOverridePack()
        {
            var cur = _host.StyleDirector?.ActiveStyle;
            if (cur == null || _host.FileSystem == null) return;

            string outDir = Path.Combine(_host.FileSystem.RootDirectory, "10_hd_override", "styles");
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
            _statusMessage = $"Saved delta override -> 10_hd_override/styles/{cur.Id}.style.json";
        }

        private static bool DrawSlider(string label, ref float value, float min, float max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{label}: {value:F2}", GUILayout.Width(165));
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
