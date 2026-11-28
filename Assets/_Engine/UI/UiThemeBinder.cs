using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.Rendering;
using UnityEngine;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    /// <summary>
    /// Binds external UiThemeSpec (*.uitheme.json) colors, coordinate-exact 3D plates, 3-slice/9-slice frames,
    /// fonts, shadowed labels, and Z/X/C tool cursors onto UI Toolkit VisualElements.
    /// </summary>
    public sealed class UiThemeBinder
    {
        private readonly AssetProvider _assets;
        private readonly Dictionary<string, Texture2D> _texCache = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _inFlight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public UiThemeSpec Theme { get; private set; }
        public Font BaseFont { get; private set; }
        public Font NumericFont { get; private set; }
        public int TextureRevision { get; private set; }

        public UiThemeBinder(AssetProvider assets)
        {
            _assets = assets;
        }

        public void SetTheme(UiThemeSpec theme)
        {
            Theme = theme ?? new UiThemeSpec();
            BaseFont = !string.IsNullOrWhiteSpace(Theme.Typography?.FontUri) ? _assets?.TryLoadFont(Theme.Typography.FontUri) : null;
            NumericFont = !string.IsNullOrWhiteSpace(Theme.Typography?.NumericFontUri) ? _assets?.TryLoadFont(Theme.Typography.NumericFontUri) : BaseFont;
            TextureRevision++;
            PreloadThemeTextures(Theme);
        }

        public Color ParseColor(string hex, Color fallback, float alphaOverride = -1f)
        {
            Color c = CncShaderIds.ParseHex(hex, fallback);
            if (alphaOverride >= 0f) c.a = Mathf.Clamp01(alphaOverride);
            return c;
        }

        public Texture2D TryGetCachedTexture(string packUri)
        {
            if (string.IsNullOrWhiteSpace(packUri) || _assets == null) return null;
            if (_texCache.TryGetValue(packUri, out var cached) && cached != null) return cached;
            if (!_inFlight.Contains(packUri))
            {
                _ = LoadAndCacheAsync(packUri);
            }
            return null;
        }

        public async Task<Texture2D> GetTextureAsync(string packUri)
        {
            if (string.IsNullOrWhiteSpace(packUri) || _assets == null) return null;
            if (_texCache.TryGetValue(packUri, out var cached) && cached != null) return cached;
            return await LoadAndCacheAsync(packUri);
        }

        private async Task<Texture2D> LoadAndCacheAsync(string packUri)
        {
            if (string.IsNullOrWhiteSpace(packUri) || _assets == null) return null;
            if (_texCache.TryGetValue(packUri, out var cached) && cached != null) return cached;
            _inFlight.Add(packUri);
            try
            {
                var tex = await _assets.LoadTextureAsync(packUri, srgb: true, TextureFallbackKind.ErrorChecker);
                if (tex != null && tex != _assets.ErrorCheckerTex && tex != _assets.WhiteTex)
                {
                    _texCache[packUri] = tex;
                    TextureRevision++;
                    return tex;
                }
            }
            finally
            {
                _inFlight.Remove(packUri);
            }
            return null;
        }

        private void PreloadThemeTextures(UiThemeSpec theme)
        {
            var t = theme?.Textures;
            if (t == null) return;

            QueuePreload(t.M1PanelBgUri);
            QueuePreload(t.M2PanelBgUri);
            QueuePreload(t.M3PanelBgUri);
            QueuePreload(t.M4PanelBgUri);
            QueuePreload(t.WindowFrameUri);
            QueuePreload(t.TooltipFrameUri);
            QueuePreload(t.ModalFrameUri);
            QueuePreload(t.ButtonNormalUri);
            QueuePreload(t.ButtonAvailableUri);
            QueuePreload(t.ButtonHoverUri);
            QueuePreload(t.ButtonActiveUri);
            QueuePreload(t.RadarBgUri);
            QueuePreload(t.RadarFrameUri);
            QueuePreload(t.FundsBgUri);
            QueuePreload(t.PowerBarFrameUri);
            QueuePreload(t.PowerBarFillUri);
            QueuePreload(t.PowerSliderUri);
            QueuePreload(t.TitleBarFrameUri);
            QueuePreload(t.HpBarFillUri);
            QueuePreload(t.PortraitFrameUri);
            QueuePreload(t.EmptySlotUri);
            QueuePreload(t.CardFrameUri);
            QueuePreload(t.CardHoverFrameUri);
            QueuePreload(t.CardSelectedFrameUri);
            QueuePreload(t.ProgressVeilUri);
            QueuePreload(t.FactionEmblemUri);
            QueuePreload(t.CollapseIconUri);
            QueuePreload(t.CollapseIconOnUri);

            QueueDictPreload(t.CategoryIconUris);
            QueueDictPreload(t.CategoryIconOnUris);
            QueueDictPreload(t.ToolIconUris);
            QueueDictPreload(t.SkillIconUris);
            QueueDictPreload(t.AuxButtonUris);
            QueueDictPreload(t.WorldStatusIconUris);
        }

        private void QueuePreload(string uri)
        {
            if (!string.IsNullOrWhiteSpace(uri) && !_texCache.ContainsKey(uri) && !_inFlight.Contains(uri))
            {
                _ = LoadAndCacheAsync(uri);
            }
        }

        private void QueueDictPreload(Dictionary<string, string> dict)
        {
            if (dict == null) return;
            foreach (var kv in dict) QueuePreload(kv.Value);
        }

        public void ApplyFont(TextElement label, bool numeric, int fontSize, bool bold, Color color, bool withShadow = true)
        {
            if (label == null) return;
            var f = numeric ? NumericFont : BaseFont;
            if (f != null)
            {
                label.style.unityFontDefinition = FontDefinition.FromFont(f);
            }
            label.style.fontSize = fontSize;
            label.style.unityFontStyleAndWeight = bold ? FontStyle.Bold : FontStyle.Normal;
            label.style.color = color;

            if (withShadow && Theme != null)
            {
                int off = Mathf.Clamp(Theme.Typography?.ShadowOffsetPx ?? 1, 0, 3);
                if (off > 0)
                {
                    Color sc = ParseColor(
                        Theme.Colors?.TextShadowHex,
                        Color.black,
                        Theme.Colors?.TextShadowAlpha ?? 0.85f);
                    label.style.textShadow = new TextShadow
                    {
                        offset = new Vector2(off, off),
                        blurRadius = 0f,
                        color = sc
                    };
                }
            }
        }

        public static void ApplyRawPlate(VisualElement el, Texture2D tex, float opacity = 1f)
        {
            if (el == null) return;
            el.style.unitySliceLeft = 0;
            el.style.unitySliceRight = 0;
            el.style.unitySliceTop = 0;
            el.style.unitySliceBottom = 0;
            el.style.unitySliceScale = 1f;
            if (tex != null)
            {
                el.style.backgroundColor = Color.clear;
                el.style.backgroundImage = new StyleBackground(tex);
                el.style.unityBackgroundImageTintColor = new Color(1f, 1f, 1f, Mathf.Clamp01(opacity));
                SetBorder(el, 0f, Color.clear);
            }
            else
            {
                el.style.backgroundImage = StyleKeyword.None;
            }
        }

        public static void ApplyVerticalThreeSlice(VisualElement el, Texture2D tex, int capPx, float opacity = 1f, float sliceScale = 1f)
        {
            if (el == null) return;
            if (tex != null)
            {
                int cap = Mathf.Clamp(capPx, 1, Math.Max(1, tex.height / 3));
                el.style.backgroundColor = Color.clear;
                el.style.backgroundImage = new StyleBackground(tex);
                el.style.unityBackgroundImageTintColor = new Color(1f, 1f, 1f, Mathf.Clamp01(opacity));
                el.style.unitySliceLeft = 0;
                el.style.unitySliceRight = 0;
                el.style.unitySliceTop = cap;
                el.style.unitySliceBottom = cap;
                el.style.unitySliceScale = Mathf.Clamp(sliceScale, 0.25f, 2f);
                SetBorder(el, 0f, Color.clear);
            }
            else
            {
                el.style.backgroundImage = StyleKeyword.None;
            }
        }

        public static void ApplyNineSlice(VisualElement el, Texture2D tex, int slicePx, float elementMinDimPx, float opacity = 1f)
        {
            if (el == null) return;
            if (tex != null)
            {
                // 2x HiDPI button/window textures (e.g. 128x128 buttons, 480x240 tooltip) must slice at 0.5x logical scale
                // so a 12-texel corner renders at crisp 6px logical instead of an oversized 12px chunky border!
                float sliceScale = (tex.width >= 96 && tex.height >= 96) ? 0.5f : 1f;
                int maxTexB = Math.Min(tex.width / 3, tex.height / 3);
                int maxRectTexB = Math.Max(2, Mathf.FloorToInt((elementMinDimPx * 0.28f) / sliceScale));
                int b = Mathf.Clamp(slicePx, 2, Math.Min(maxTexB, maxRectTexB));

                el.style.backgroundColor = Color.clear;
                el.style.backgroundImage = new StyleBackground(tex);
                el.style.unityBackgroundImageTintColor = new Color(1f, 1f, 1f, Mathf.Clamp01(opacity));
                el.style.unitySliceLeft = b;
                el.style.unitySliceRight = b;
                el.style.unitySliceTop = b;
                el.style.unitySliceBottom = b;
                el.style.unitySliceScale = sliceScale;
                SetBorder(el, 0f, Color.clear);
            }
            else
            {
                el.style.backgroundImage = StyleKeyword.None;
            }
        }

        public static void ApplyImage(Image img, Texture2D tex, ScaleMode scaleMode, Color tint)
        {
            if (img == null) return;
            img.image = tex;
            img.scaleMode = scaleMode;
            img.tintColor = tint;
            img.style.display = tex != null ? DisplayStyle.Flex : DisplayStyle.None;
        }

        public static void SetBorder(VisualElement el, float width, Color color)
        {
            el.style.borderLeftWidth = width;
            el.style.borderRightWidth = width;
            el.style.borderTopWidth = width;
            el.style.borderBottomWidth = width;
            el.style.borderLeftColor = color;
            el.style.borderRightColor = color;
            el.style.borderTopColor = color;
            el.style.borderBottomColor = color;
        }
    }
}
