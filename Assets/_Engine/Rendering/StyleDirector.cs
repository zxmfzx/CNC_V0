using System;
using System.Threading.Tasks;
using Cnc.Core;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Cnc.Rendering
{
    /// <summary>
    /// Stateless global look &amp; lighting executor driven 100% by StyleSpec (*.style.json).
    /// Controls directional sun/fill lights, tri-color ambient light, ACES URP Volume post-processing,
    /// height-distance fog, cloud shadows, and RTS terrain/prop/unit readability shader globals.
    /// </summary>
    public sealed class StyleDirector
    {
        private readonly AssetProvider _assets;
        private readonly DisposableScope _scope;
        private readonly Light _sunLight;
        private readonly Light _fillLight;
        private readonly Volume _globalVolume;
        private readonly VolumeProfile _volumeProfile;
        private readonly Tonemapping _tonemapping;
        private readonly ColorAdjustments _colorAdjustments;
        private readonly WhiteBalance _whiteBalance;

        public StyleSpec ActiveStyle { get; private set; }

        public StyleDirector(Transform rootParent, AssetProvider assets, DisposableScope scope)
        {
            _assets = assets;
            _scope = scope ?? throw new ArgumentNullException(nameof(scope));

            _sunLight = CreateDirectionalLight("CNC_SunLight", rootParent, castShadows: true);
            _fillLight = CreateDirectionalLight("CNC_FillLight1", rootParent, castShadows: false);

            var volGo = new GameObject("CNC_GlobalStyleVolume");
            if (rootParent != null) volGo.transform.SetParent(rootParent, false);
            _scope.Track(volGo, UnityObjectReleaser.Release);

            _globalVolume = volGo.AddComponent<Volume>();
            _globalVolume.isGlobal = true;
            _globalVolume.priority = 10f;

            _volumeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            _volumeProfile.name = "CNC_RuntimeStyleProfile";
            _scope.Track(_volumeProfile, UnityObjectReleaser.Release);
            _globalVolume.sharedProfile = _volumeProfile;

            _tonemapping = _volumeProfile.Add<Tonemapping>(overrides: true);
            _colorAdjustments = _volumeProfile.Add<ColorAdjustments>(overrides: true);
            _whiteBalance = _volumeProfile.Add<WhiteBalance>(overrides: true);
        }

        public async Task ApplyStyleAsync(StyleSpec style)
        {
            if (style == null) return;
            ApplyStyleImmediate(style);

            if (_assets != null && style.Atmosphere != null && !string.IsNullOrWhiteSpace(style.Atmosphere.CloudShadowTexture))
            {
                var cloudTex = await _assets.LoadTextureAsync(style.Atmosphere.CloudShadowTexture, srgb: false, TextureFallbackKind.White);
                Shader.SetGlobalTexture(CncShaderIds.GlobalCloudShadowMap, cloudTex);
            }
            else if (_assets != null)
            {
                Shader.SetGlobalTexture(CncShaderIds.GlobalCloudShadowMap, _assets.DefaultCloudTex);
            }
        }

        /// <summary>
        /// Synchronous &lt;1ms style update for live LookDev slider dragging and JSON hot-reload.
        /// </summary>
        public void ApplyStyleImmediate(StyleSpec style)
        {
            if (style == null) return;
            ActiveStyle = style;

            var l = style.Lighting ?? new StyleLightingSpec();
            _sunLight.transform.rotation = Quaternion.Euler(l.SunElevationDeg, l.SunAzimuthDeg, 0f);
            _sunLight.color = CncShaderIds.ParseHex(l.SunColorHex, Color.white);
            _sunLight.intensity = l.SunIntensity;
            _sunLight.shadowStrength = Mathf.Clamp01(l.ShadowStrength);

            var f = l.FillLight1 ?? new FillLightSpec();
            _fillLight.transform.rotation = Quaternion.Euler(f.ElevationDeg, f.AzimuthDeg, 0f);
            _fillLight.color = CncShaderIds.ParseHex(f.ColorHex, new Color(0.55f, 0.70f, 0.87f));
            _fillLight.intensity = f.Intensity;
            _fillLight.enabled = f.Intensity > 0.001f;

            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = CncShaderIds.ParseHex(l.AmbientSkyHex, new Color(0.5f, 0.65f, 0.84f));
            RenderSettings.ambientEquatorColor = CncShaderIds.ParseHex(l.AmbientEquatorHex, new Color(0.65f, 0.69f, 0.73f));
            RenderSettings.ambientGroundColor = CncShaderIds.ParseHex(l.AmbientGroundHex, new Color(0.29f, 0.28f, 0.26f));
            RenderSettings.reflectionIntensity = Mathf.Clamp(l.IblIntensity, 0f, 2f);
            RenderSettings.sun = _sunLight;

            var cg = style.ColorGrading ?? new StyleColorGradingSpec();
            _tonemapping.mode.value = ParseTonemapper(cg.Tonemapper);
            _colorAdjustments.postExposure.value = cg.PostExposure;
            _colorAdjustments.contrast.value = cg.Contrast;
            _colorAdjustments.saturation.value = cg.Saturation;
            _whiteBalance.temperature.value = cg.WhiteBalanceTemp;

            var r = style.Readability ?? new StyleReadabilitySpec();
            float lumaMin = r.TerrainLumaClamp != null && r.TerrainLumaClamp.Length >= 2 ? r.TerrainLumaClamp[0] : 0.12f;
            float lumaMax = r.TerrainLumaClamp != null && r.TerrainLumaClamp.Length >= 2 ? r.TerrainLumaClamp[1] : 0.78f;

            Shader.SetGlobalVector(CncShaderIds.GlobalReadabilityParams, new Vector4(
                r.TerrainSaturationMul, r.PropSaturationMul, r.UnitSaturationMul, r.HouseColorSaturationMul));
            Shader.SetGlobalVector(CncShaderIds.GlobalReadabilityExtra, new Vector4(
                lumaMin, lumaMax, r.ContactAoStrength, r.UnitRimHighlight));

            var a = style.Atmosphere ?? new StyleAtmosphereSpec();
            var fogColor = CncShaderIds.ParseHex(a.FogColorHex, new Color(0.73f, 0.80f, 0.88f));
            bool fogOn = a.FogEndMeters > a.FogStartMeters + 1f;
            Shader.SetGlobalVector(CncShaderIds.GlobalFogParams, new Vector4(
                a.FogStartMeters, a.FogEndMeters, a.FogHeightFalloff, fogOn ? 1f : 0f));
            Shader.SetGlobalColor(CncShaderIds.GlobalFogColor, fogColor);

            float velX = a.CloudShadowVelocity != null && a.CloudShadowVelocity.Length >= 2 ? a.CloudShadowVelocity[0] : 0.01f;
            float velZ = a.CloudShadowVelocity != null && a.CloudShadowVelocity.Length >= 2 ? a.CloudShadowVelocity[1] : 0.008f;
            Shader.SetGlobalVector(CncShaderIds.GlobalCloudShadowParams, new Vector4(
                1f / Mathf.Max(10f, a.CloudShadowScaleMeters), a.CloudShadowStrength, velX, velZ));

            if (_assets != null && string.IsNullOrWhiteSpace(a.CloudShadowTexture))
            {
                Shader.SetGlobalTexture(CncShaderIds.GlobalCloudShadowMap, _assets.DefaultCloudTex);
            }
        }

        private Light CreateDirectionalLight(string lightName, Transform parent, bool castShadows)
        {
            var go = new GameObject(lightName);
            if (parent != null) go.transform.SetParent(parent, false);
            _scope.Track(go, UnityObjectReleaser.Release);

            var light = go.AddComponent<Light>();
            light.type = LightType.Directional;
            light.shadows = castShadows ? LightShadows.Soft : LightShadows.None;
            light.shadowBias = 0.05f;
            light.shadowNormalBias = 0.4f;
            return light;
        }

        private static TonemappingMode ParseTonemapper(string name)
        {
            if (string.Equals(name, "Neutral", StringComparison.OrdinalIgnoreCase)) return TonemappingMode.Neutral;
            if (string.Equals(name, "None", StringComparison.OrdinalIgnoreCase)) return TonemappingMode.None;
            return TonemappingMode.ACES;
        }
    }
}
