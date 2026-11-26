using Cnc.Core;
using UnityEngine;
using UnityEngine.UIElements;

namespace Cnc.Rendering
{
    /// <summary>
    /// Creates runtime PanelSettings cloned from Resources/CNC_DefaultPanelSettings
    /// (preserving UnityDefaultRuntimeTheme.tss so Sliders, ScrollViews, Buttons, and Text render cleanly
    /// in both Editor Play Mode and standalone builds).
    /// </summary>
    public static class CncPanelSettingsUtility
    {
        private const string DefaultResourcePath = "CNC_DefaultPanelSettings";

        public static PanelSettings CreateRuntimePanelSettings(string name, float sortingOrder, DisposableScope scope = null)
        {
            var template = Resources.Load<PanelSettings>(DefaultResourcePath);
            PanelSettings ps = template != null
                ? Object.Instantiate(template)
                : ScriptableObject.CreateInstance<PanelSettings>();

            ps.name = name;
            ps.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            ps.referenceResolution = new Vector2Int(1920, 1080);
            ps.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
            ps.match = 1.0f;
            ps.sortingOrder = sortingOrder;
            ps.clearColor = false;
            ps.clearDepthStencil = true;
            scope?.Track(ps, UnityObjectReleaser.Release);
            return ps;
        }
    }
}
