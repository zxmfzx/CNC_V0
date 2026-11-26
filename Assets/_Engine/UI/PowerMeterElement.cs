using System;
using Cnc.Core;
using Cnc.Rendering;
using UnityEngine;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    /// <summary>
    /// Classic C&amp;C vertical 36-tick 3-state power column rendered cleanly via UI Toolkit Painter2D,
    /// driven 100% by UiThemePowerMeterSpec and UiThemeColorsSpec (exact 2afb163 proportions).
    /// </summary>
    public sealed class PowerMeterElement : VisualElement
    {
        private int _produced;
        private int _consumed;
        private UiThemeSpec _theme;
        private bool _drawFallbackCollar = true;

        public PowerMeterElement()
        {
            pickingMode = PickingMode.Position;
            generateVisualContent += OnGenerateVisualContent;
        }

        public void SetData(int produced, int consumed, UiThemeSpec theme, bool hasExternalCollarTexture)
        {
            bool drawFallback = !hasExternalCollarTexture;
            if (_produced == produced && _consumed == consumed && ReferenceEquals(_theme, theme) && _drawFallbackCollar == drawFallback)
            {
                return;
            }
            _produced = produced;
            _consumed = consumed;
            _theme = theme;
            _drawFallbackCollar = drawFallback;
            MarkDirtyRepaint();
        }

        public float ComputeDemandY(float totalHeightPx)
        {
            var pm = _theme?.PowerMeter ?? new UiThemePowerMeterSpec();
            float insetY = Mathf.Clamp(pm.BarInsetY, 2f, totalHeightPx * 0.25f);
            float innerH = Mathf.Max(4f, totalHeightPx - insetY * 2f);
            float maxPwr = Mathf.Max(50f, _produced, _consumed);
            float demandFrac = Mathf.Clamp01(_consumed / maxPwr);
            return totalHeightPx - insetY - innerH * demandFrac;
        }

        private void OnGenerateVisualContent(MeshGenerationContext mgc)
        {
            Rect r = contentRect;
            if (r.width <= 2f || r.height <= 4f) return;

            var cols = _theme?.Colors ?? new UiThemeColorsSpec();
            var pm = _theme?.PowerMeter ?? new UiThemePowerMeterSpec();
            var p2d = mgc.painter2D;

            int ticks = Mathf.Clamp(pm.TickCount, 0, 64);
            float insetX = Mathf.Clamp(pm.BarInsetX, 1f, r.width * 0.35f);
            float insetY = Mathf.Clamp(pm.BarInsetY, 2f, r.height * 0.25f);
            float innerW = Mathf.Max(2f, r.width - insetX * 2f);
            float innerH = Mathf.Max(4f, r.height - insetY * 2f);

            float maxPwr = Mathf.Max(50f, _produced, _consumed);
            float supplyFrac = Mathf.Clamp01(_produced / maxPwr);
            float demandFrac = Mathf.Clamp01(_consumed / maxPwr);
            bool lowPower = _consumed > _produced;
            int surplus = _produced - _consumed;
            bool tightPower = !lowPower && _consumed > 0 && surplus <= Math.Max(0, pm.TightThreshold);

            Color activeCol = lowPower
                ? CncShaderIds.ParseHex(cols.PowerDemandHex, new Color(0.94f, 0.20f, 0.16f))
                : (tightPower
                    ? CncShaderIds.ParseHex(cols.PowerWarningHex, new Color(0.97f, 0.78f, 0.16f))
                    : CncShaderIds.ParseHex(cols.PowerSupplyHex, new Color(0.18f, 0.90f, 0.34f)));
            Color offCol = new Color(0.20f, 0.23f, 0.26f, Mathf.Clamp01(pm.TickOffAlpha));
            Color sliderCol = CncShaderIds.ParseHex(cols.PowerSliderHex, Color.white);

            if (ticks > 0)
            {
                int litTicks = Mathf.RoundToInt(supplyFrac * ticks);
                float stepH = innerH / ticks;
                float tickH = Math.Max(1.5f, stepH * Mathf.Clamp(pm.TickFillRatio, 0.35f, 0.95f));

                for (int i = 0; i < ticks; i++)
                {
                    float yBottom = r.height - insetY - i * stepH - (stepH - tickH) * 0.5f;
                    float yTop = yBottom - tickH;
                    bool isLit = i < litTicks;
                    if (!isLit && offCol.a <= 0.01f) continue;

                    p2d.fillColor = isLit ? activeCol : offCol;
                    p2d.BeginPath();
                    p2d.MoveTo(new Vector2(insetX, yTop));
                    p2d.LineTo(new Vector2(insetX + innerW, yTop));
                    p2d.LineTo(new Vector2(insetX + innerW, yBottom));
                    p2d.LineTo(new Vector2(insetX, yBottom));
                    p2d.ClosePath();
                    p2d.Fill();
                }
            }
            else
            {
                float supH = innerH * supplyFrac;
                if (supH > 0.5f)
                {
                    float yBottom = r.height - insetY;
                    float yTop = yBottom - supH;
                    p2d.fillColor = activeCol;
                    p2d.BeginPath();
                    p2d.MoveTo(new Vector2(insetX, yTop));
                    p2d.LineTo(new Vector2(insetX + innerW, yTop));
                    p2d.LineTo(new Vector2(insetX + innerW, yBottom));
                    p2d.LineTo(new Vector2(insetX, yBottom));
                    p2d.ClosePath();
                    p2d.Fill();
                }
            }

            if (_drawFallbackCollar)
            {
                float demY = r.height - insetY - demandFrac * innerH;
                p2d.fillColor = new Color(0f, 0f, 0f, 0.78f);
                p2d.BeginPath();
                p2d.MoveTo(new Vector2(0f, demY - 2f));
                p2d.LineTo(new Vector2(r.width, demY - 2f));
                p2d.LineTo(new Vector2(r.width, demY + 2.5f));
                p2d.LineTo(new Vector2(0f, demY + 2.5f));
                p2d.ClosePath();
                p2d.Fill();

                p2d.fillColor = sliderCol;
                p2d.BeginPath();
                p2d.MoveTo(new Vector2(0f, demY - 1.5f));
                p2d.LineTo(new Vector2(r.width, demY - 1.5f));
                p2d.LineTo(new Vector2(r.width, demY + 1.5f));
                p2d.LineTo(new Vector2(0f, demY + 1.5f));
                p2d.ClosePath();
                p2d.Fill();
            }
        }
    }
}
