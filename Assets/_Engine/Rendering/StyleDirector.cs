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
        private readonly Bloom _bloom;
        private readonly Cubemap _envCubemap;
        // 将程序化天空环境贴图提升至 128 分辨率，使水面与金属反射呈现清晰云带与地平线层次
        private const int EnvCubemapSize = 128;

        public StyleSpec ActiveStyle { get; private set; }
        public float EffectiveSunIntensity => _sunLight != null ? _sunLight.intensity : 0f;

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
            _bloom = _volumeProfile.Add<Bloom>(overrides: true);
            _bloom.threshold.value = 1.15f;
            _bloom.intensity.value = 0.14f;
            _bloom.scatter.value = 0.55f;

            _envCubemap = new Cubemap(EnvCubemapSize, TextureFormat.RGBAHalf, mipChain: true)
            {
                name = "CNC_ProceduralSkyIBL",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear
            };
            _scope.Track(_envCubemap, UnityObjectReleaser.Release);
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
            _sunLight.intensity = l.ComputeNormalizedSunIntensity();
            _sunLight.shadowStrength = Mathf.Clamp01(l.ShadowStrength);

            var f = l.FillLight1 ?? new FillLightSpec();
            _fillLight.transform.rotation = Quaternion.Euler(f.ElevationDeg, f.AzimuthDeg, 0f);
            _fillLight.color = CncShaderIds.ParseHex(f.ColorHex, new Color(0.55f, 0.70f, 0.87f));
            _fillLight.intensity = f.Intensity;
            _fillLight.enabled = f.Intensity > 0.001f;

            RenderSettings.ambientMode = AmbientMode.Trilight;
            Color skyCol = CncShaderIds.ParseHex(l.AmbientSkyHex, new Color(0.5f, 0.65f, 0.84f));
            Color eqCol = CncShaderIds.ParseHex(l.AmbientEquatorHex, new Color(0.65f, 0.69f, 0.73f));
            Color gndCol = CncShaderIds.ParseHex(l.AmbientGroundHex, new Color(0.29f, 0.28f, 0.26f));
            RenderSettings.ambientSkyColor = skyCol;
            RenderSettings.ambientEquatorColor = eqCol;
            RenderSettings.ambientGroundColor = gndCol;
            RenderSettings.reflectionIntensity = Mathf.Clamp(l.IblIntensity, 0f, 2f);
            RenderSettings.sun = _sunLight;
            UpdateProceduralEnvironmentCubemap(skyCol, eqCol, gndCol, _sunLight.color, -_sunLight.transform.forward);
            RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
            RenderSettings.customReflectionTexture = _envCubemap;
            Shader.SetGlobalTexture(CncShaderIds.GlobalEnvCubemap, _envCubemap);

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
                lumaMin, lumaMax, 0f, r.UnitRimHighlight));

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
            if (castShadows)
            {
                var urpLight = go.AddComponent<UniversalAdditionalLightData>();
                urpLight.usePipelineSettings = true;
            }
            return light;
        }

        private static TonemappingMode ParseTonemapper(string name)
        {
            if (string.Equals(name, "Neutral", StringComparison.OrdinalIgnoreCase)) return TonemappingMode.Neutral;
            if (string.Equals(name, "None", StringComparison.OrdinalIgnoreCase)) return TonemappingMode.None;
            return TonemappingMode.ACES;
        }

        private void UpdateProceduralEnvironmentCubemap(Color sky, Color equator, Color ground, Color sunCol, Vector3 toSunDir)
        {
            if (_envCubemap == null) return;
            Vector3 sunN = toSunDir.sqrMagnitude > 1e-4f ? toSunDir.normalized : new Vector3(0.4f, 0.7f, 0.5f).normalized;
            var pixels = new Color[EnvCubemapSize * EnvCubemapSize];

            for (int f = 0; f < 6; f++)
            {
                var face = (CubemapFace)f;
                for (int y = 0; y < EnvCubemapSize; y++)
                {
                    float v = ((y + 0.5f) / EnvCubemapSize) * 2f - 1f;
                    for (int x = 0; x < EnvCubemapSize; x++)
                    {
                        float u = ((x + 0.5f) / EnvCubemapSize) * 2f - 1f;
                        Vector3 dir = FaceUVToDir(face, u, v).normalized;
                        // 上半球构建天顶冷蓝到地平线亮薄雾的渐变，下半球保留柔和地面漫反射色阶
                        Color env = dir.y >= 0f
                            ? Color.Lerp(equator * 1.06f, sky * 1.12f, Mathf.Pow(dir.y, 0.52f))
                            : Color.Lerp(equator * 0.62f, ground * 0.70f, Mathf.Pow(-dir.y, 0.72f));
                        // 在天空穹顶叠加多频程序化高空亮云带，让港湾水面倒影具备丰富明暗块面
                        if (dir.y > 0.03f)
                        {
                            float cx = dir.x / (dir.y + 0.32f);
                            float cz = dir.z / (dir.y + 0.32f);
                            float bandA = Mathf.Sin(cx * 2.1f + cz * 1.4f) * Mathf.Cos(cx * 0.9f - cz * 2.3f);
                            float bandB = Mathf.Sin(cx * 4.7f - cz * 3.1f + 1.2f) * 0.5f + 0.5f;
                            float cloudMask = Mathf.Clamp01((bandA * 0.55f + bandB * 0.45f - 0.12f) * 1.65f);
                            float horizonFade = Mathf.Clamp01((dir.y - 0.03f) * 4.0f) * Mathf.Clamp01(1.15f - dir.y);
                            Color cloudCol = Color.Lerp(equator * 1.18f, Color.white * 1.15f, 0.65f);
                            env = Color.Lerp(env, cloudCol, cloudMask * horizonFade * 0.42f);
                        }
                        // 在地平线附近增加暖白散射光带强化水面侧逆光反射层次
                        float horizonGlow = Mathf.Exp(-Mathf.Abs(dir.y) * 9.5f);
                        env += Color.Lerp(equator, sunCol, 0.45f) * (horizonGlow * 0.22f);
                        float sunDot = Mathf.Max(0f, Vector3.Dot(dir, sunN));
                        // 强化太阳核心高光与大气光晕以驱动水面闪烁星芒
                        env += sunCol * (Mathf.Pow(sunDot, 96f) * 3.6f + Mathf.Pow(sunDot, 12f) * 0.18f);
                        pixels[y * EnvCubemapSize + x] = env;
                    }
                }
                _envCubemap.SetPixels(pixels, face);
            }
            _envCubemap.Apply(updateMipmaps: true, makeNoLongerReadable: false);
        }

        private static Vector3 FaceUVToDir(CubemapFace face, float u, float v)
        {
            return face switch
            {
                CubemapFace.PositiveX => new Vector3(1f, -v, -u),
                CubemapFace.NegativeX => new Vector3(-1f, -v, u),
                CubemapFace.PositiveY => new Vector3(u, 1f, v),
                CubemapFace.NegativeY => new Vector3(u, -1f, -v),
                CubemapFace.PositiveZ => new Vector3(u, -v, 1f),
                _ => new Vector3(-u, -v, -1f),
            };
        }
    }
}
