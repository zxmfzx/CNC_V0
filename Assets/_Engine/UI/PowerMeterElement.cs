using System;
using Cnc.Core;
using Cnc.Rendering;
using UnityEngine;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    /// <summary>
    /// Classic C&amp;C vertical segmented power bar rendered cleanly via UI Toolkit Painter2D,
    /// driven 100% by UiThemePowerMeterSpec and UiThemeColorsSpec.
    /// </summary>
    public sealed class PowerMeterElement : VisualElement
    {
        private int _produced;
        private int _consumed;
        private UiThemeSpec _theme;

        public PowerMeterElement()
        {
            pickingMode = PickingMode.Position;
            generateVisualContent += OnGenerateVisualContent;
        }

        public void SetData(int produced, int consumed, UiThemeSpec theme)
        {
            if (_produced == produced && _consumed == consumed && ReferenceEquals(_theme, theme)) return;
            _produced = produced;
            _consumed = consumed;
            _theme = theme;
            tooltip = $"电力：供给 {_produced} / 消耗 {_consumed}" + (_consumed > _produced ? "（电力不足！）" : "");
            MarkDirtyRepaint();
        }

        private void OnGenerateVisualContent(MeshGenerationContext mgc)
        {
            Rect r = contentRect;
            if (r.width <= 2f || r.height <= 4f) return;

            var cols = _theme?.Colors ?? new UiThemeColorsSpec();
            var pm = _theme?.PowerMeter ?? new UiThemePowerMeterSpec();
            var p2d = mgc.painter2D;

            int ticks = Mathf.Clamp(pm.TickCount, 12, 64);
            float insetX = Mathf.Clamp(pm.BarInsetX, 1f, r.width * 0.3f);
            float insetY = Mathf.Clamp(pm.BarInsetY, 2f, r.height * 0.2f);
            float innerW = Mathf.Max(2f, r.width - insetX * 2f);
            float innerH = Mathf.Max(4f, r.height - insetY * 2f);

            int maxScale = Math.Max(200, Math.Max(_produced, _consumed) + 50);
            float supplyFrac = Mathf.Clamp01((float)_produced / maxScale);
            float demandFrac = Mathf.Clamp01((float)_consumed / maxScale);
            bool lowPower = _consumed > _produced;
            bool tightPower = !lowPower && (_produced - _consumed) <= pm.TightThreshold;

            Color activeCol = lowPower
                ? CncShaderIds.ParseHex(cols.PowerDemandHex, new Color(0.92f, 0.2f, 0.18f))
                : (tightPower
                    ? CncShaderIds.ParseHex(cols.PowerWarningHex, new Color(0.96f, 0.78f, 0.18f))
                    : CncShaderIds.ParseHex(cols.PowerSupplyHex, new Color(0.18f, 0.85f, 0.32f)));
            Color offCol = new Color(0.18f, 0.22f, 0.26f, Mathf.Clamp01(pm.TickOffAlpha));
            Color sliderCol = CncShaderIds.ParseHex(cols.PowerSliderHex, Color.white);

            float stepH = innerH / ticks;
            float tickH = Math.Max(1f, stepH * Mathf.Clamp(pm.TickFillRatio, 0.4f, 0.92f));

            for (int i = 0; i < ticks; i++)
            {
                float frac = (i + 0.5f) / ticks;
                float yBottom = r.height - insetY - i * stepH;
                float yTop = yBottom - tickH;
                p2d.fillColor = frac <= supplyFrac ? activeCol : offCol;
                p2d.BeginPath();
                p2d.MoveTo(new Vector2(insetX, yTop));
                p2d.LineTo(new Vector2(insetX + innerW, yTop));
                p2d.LineTo(new Vector2(insetX + innerW, yBottom));
                p2d.LineTo(new Vector2(insetX, yBottom));
                p2d.ClosePath();
                p2d.Fill();
            }

            // White horizontal collar marker indicating current power consumption demand
            float demandY = r.height - insetY - demandFrac * innerH;
            p2d.fillColor = sliderCol;
            p2d.BeginPath();
            p2d.MoveTo(new Vector2(0f, demandY - 2f));
            p2d.LineTo(new Vector2(r.width, demandY - 2f));
            p2d.LineTo(new Vector2(r.width, demandY + 2f));
            p2d.LineTo(new Vector2(0f, demandY + 2f));
            p2d.ClosePath();
            p2d.Fill();
        }
    }
}
