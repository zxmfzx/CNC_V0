using Cnc.Core;
using Cnc.Rendering;
using UnityEngine;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    /// <summary>
    /// Creates zero-asset runtime PanelSettings for Unity 6 UI Toolkit UIDocuments,
    /// tracked inside DisposableScope for leak-free match restarts.
    /// </summary>
    public static class PanelSettingsFactory
    {
        public static PanelSettings CreateRuntimePanelSettings(string name, float sortingOrder, DisposableScope scope = null)
        {
            var ps = ScriptableObject.CreateInstance<PanelSettings>();
            ps.name = name;
            ps.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            ps.referenceResolution = new Vector2Int(1920, 1080);
            ps.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
            ps.match = 1.0f;
            ps.sortingOrder = sortingOrder;
            ps.clearColor = false;
            ps.clearDepthStencil = false;
            scope?.Track(ps, UnityObjectReleaser.Release);
            return ps;
        }
    }
}
