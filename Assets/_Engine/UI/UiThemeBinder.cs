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
    /// Binds external UiThemeSpec (*.uitheme.json) colors, 9-slice plates, fonts, icons,
    /// and Z/X/C tool cursor hints onto UI Toolkit VisualElements with async texture loading.
    /// </summary>
    public sealed class UiThemeBinder
    {
        private readonly AssetProvider _assets;
        private readonly Dictionary<string, Texture2D> _texCache = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

        public UiThemeSpec Theme { get; private set; }
        public Font BaseFont { get; private set; }
        public Font NumericFont { get; private set; }

        public UiThemeBinder(AssetProvider assets)
        {
            _assets = assets;
        }

        public void SetTheme(UiThemeSpec theme)
        {
            Theme = theme ?? new UiThemeSpec();
            _texCache.Clear();
            BaseFont = !string.IsNullOrWhiteSpace(Theme.Typography?.FontUri) ? _assets?.TryLoadFont(Theme.Typography.FontUri) : null;
            NumericFont = !string.IsNullOrWhiteSpace(Theme.Typography?.NumericFontUri) ? _assets?.TryLoadFont(Theme.Typography.NumericFontUri) : BaseFont;
        }

        public Color ParseColor(string hex, Color fallback, float alphaOverride = -1f)
        {
            Color c = CncShaderIds.ParseHex(hex, fallback);
            if (alphaOverride >= 0f) c.a = Mathf.Clamp01(alphaOverride);
            return c;
        }

        public void ApplyPanelStyle(VisualElement el, string plateUri, bool isInstrument = false)
        {
            if (el == null || Theme == null) return;
            var cols = Theme.Colors ?? new UiThemeColorsSpec();
            var lay = Theme.Layout ?? new UiThemeLayoutSpec();

            Color bg = isInstrument
                ? ParseColor(cols.InstrumentBgHex, new Color(0.04f, 0.05f, 0.07f), cols.InstrumentBgAlpha)
                : ParseColor(cols.PanelBgHex, new Color(0.08f, 0.10f, 0.13f), cols.PanelBgAlpha);
            Color border = ParseColor(cols.BorderHex, new Color(0.32f, 0.40f, 0.50f), 0.92f);

            el.style.backgroundColor = bg;
            SetBorder(el, 1.5f, border);

            int slice = Math.Max(0, lay.SliceBorderPx);
            el.style.unitySliceLeft = slice;
            el.style.unitySliceRight = slice;
            el.style.unitySliceTop = slice;
            el.style.unitySliceBottom = slice;

            if (!string.IsNullOrWhiteSpace(plateUri))
            {
                _ = ApplyTextureAsync(el, plateUri, tintWhite: true);
            }
            else
            {
                el.style.backgroundImage = StyleKeyword.None;
            }
        }

        public void ApplyFont(TextElement label, bool numeric, int fontSize, bool bold, Color color)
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
        }

        public async Task ApplyTextureAsync(VisualElement target, string packUri, bool tintWhite = true)
        {
            if (target == null || string.IsNullOrWhiteSpace(packUri) || _assets == null) return;
            var tex = await GetTextureAsync(packUri);
            if (tex != null && target.panel != null)
            {
                target.style.backgroundImage = new StyleBackground(tex);
                if (tintWhite) target.style.unityBackgroundImageTintColor = Color.white;
            }
        }

        public async Task<Texture2D> GetTextureAsync(string packUri)
        {
            if (string.IsNullOrWhiteSpace(packUri) || _assets == null) return null;
            if (_texCache.TryGetValue(packUri, out var cached) && cached != null) return cached;
            var tex = await _assets.LoadTextureAsync(packUri, srgb: true, TextureFallbackKind.White);
            if (tex != null && tex != _assets.ErrorCheckerTex)
            {
                _texCache[packUri] = tex;
                return tex;
            }
            return null;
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
