using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    public enum CardSweepMode
    {
        RadialClockwise = 0,
        RadialCounterClockwise = 1,
        VerticalTopDown = 2,
        VerticalBottomUp = 3
    }

    /// <summary>
    /// Anti-aliased vector UI Toolkit overlay rendering radial CW/CCW or vertical production cooldown sweeps
    /// with a bright glowing leading edge — zero IMGUI/OnGUI, zero custom shader quads.
    /// </summary>
    public sealed class CardProgressVeilElement : VisualElement
    {
        private float _progress = 1f;
        private CardSweepMode _mode = CardSweepMode.RadialClockwise;
        private Color _veilColor = new Color(0.05f, 0.06f, 0.08f, 0.64f);
        private Color _edgeColor = new Color(1.0f, 0.89f, 0.50f, 0.82f);

        public CardProgressVeilElement()
        {
            pickingMode = PickingMode.Ignore;
            style.position = Position.Absolute;
            style.left = 0;
            style.right = 0;
            style.top = 0;
            style.bottom = 0;
            style.overflow = Overflow.Hidden;
            generateVisualContent += OnGenerateVisualContent;
        }

        public void SetState(float progress01, CardSweepMode mode, Color veilColor, Color edgeColor)
        {
            float clamped = Mathf.Clamp01(progress01);
            if (Mathf.Approximately(clamped, _progress) && _mode == mode && _veilColor == veilColor && _edgeColor == edgeColor)
            {
                return;
            }
            _progress = clamped;
            _mode = mode;
            _veilColor = veilColor;
            _edgeColor = edgeColor;
            MarkDirtyRepaint();
        }

        public static CardSweepMode ParseMode(string modeName)
        {
            if (string.Equals(modeName, "RadialCounterClockwise", StringComparison.OrdinalIgnoreCase))
                return CardSweepMode.RadialCounterClockwise;
            if (string.Equals(modeName, "VerticalTopDown", StringComparison.OrdinalIgnoreCase))
                return CardSweepMode.VerticalTopDown;
            if (string.Equals(modeName, "VerticalBottomUp", StringComparison.OrdinalIgnoreCase))
                return CardSweepMode.VerticalBottomUp;
            return CardSweepMode.RadialClockwise;
        }

        private void OnGenerateVisualContent(MeshGenerationContext mgc)
        {
            if (_progress >= 0.999f) return;
            Rect r = contentRect;
            if (r.width <= 1f || r.height <= 1f) return;

            var p2d = mgc.painter2D;
            float p = Mathf.Clamp01(_progress);

            if (_mode == CardSweepMode.VerticalTopDown || _mode == CardSweepMode.VerticalBottomUp)
            {
                float yEdge = _mode == CardSweepMode.VerticalTopDown ? r.height * p : r.height * (1f - p);
                float y0 = _mode == CardSweepMode.VerticalTopDown ? yEdge : 0f;
                float y1 = _mode == CardSweepMode.VerticalTopDown ? r.height : yEdge;

                p2d.fillColor = _veilColor;
                p2d.BeginPath();
                p2d.MoveTo(new Vector2(0f, y0));
                p2d.LineTo(new Vector2(r.width, y0));
                p2d.LineTo(new Vector2(r.width, y1));
                p2d.LineTo(new Vector2(0f, y1));
                p2d.ClosePath();
                p2d.Fill();

                if (p > 0.005f && _edgeColor.a > 0.01f)
                {
                    p2d.strokeColor = _edgeColor;
                    p2d.lineWidth = 2f;
                    p2d.BeginPath();
                    p2d.MoveTo(new Vector2(0f, yEdge));
                    p2d.LineTo(new Vector2(r.width, yEdge));
                    p2d.Stroke();
                }
                return;
            }

            // Radial CW / CCW remaining wedge starting from 12 o'clock (-90 deg in screen Y-down coordinates)
            Vector2 center = new Vector2(r.width * 0.5f, r.height * 0.5f);
            float radius = Mathf.Sqrt(r.width * r.width + r.height * r.height) * 0.6f;
            bool cw = _mode == CardSweepMode.RadialClockwise;

            float startAngleDeg = cw ? (-90f + p * 360f) : (-90f - 360f);
            float endAngleDeg = cw ? 270f : (-90f - p * 360f);
            if (!cw)
            {
                // Remaining uncovered sweep for CCW goes from (-90 - p*360) counterclockwise to -450 (= -90)
                startAngleDeg = -90f - 360f;
                endAngleDeg = -90f - p * 360f;
            }

            p2d.fillColor = _veilColor;
            p2d.BeginPath();
            p2d.MoveTo(center);
            const int segments = 48;
            for (int i = 0; i <= segments; i++)
            {
                float t = (float)i / segments;
                float rad = Mathf.Lerp(startAngleDeg, endAngleDeg, t) * Mathf.Deg2Rad;
                p2d.LineTo(center + new Vector2(Mathf.Cos(rad) * radius, Mathf.Sin(rad) * radius));
            }
            p2d.ClosePath();
            p2d.Fill();

            if (p > 0.005f && _edgeColor.a > 0.01f)
            {
                float edgeRad = (cw ? (-90f + p * 360f) : (-90f - p * 360f)) * Mathf.Deg2Rad;
                p2d.strokeColor = _edgeColor;
                p2d.lineWidth = 2.2f;
                p2d.BeginPath();
                p2d.MoveTo(center);
                p2d.LineTo(center + new Vector2(Mathf.Cos(edgeRad) * radius, Mathf.Sin(edgeRad) * radius));
                p2d.Stroke();
            }
        }
    }
}
