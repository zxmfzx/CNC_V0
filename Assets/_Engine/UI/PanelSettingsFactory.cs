using Cnc.Core;
using Cnc.Rendering;
using UnityEngine.UIElements;

namespace Cnc.UI
{
    /// <summary>
    /// Delegates to CncPanelSettingsUtility so Cnc.UI and Cnc.LookDev share the themed runtime PanelSettings clone.
    /// </summary>
    public static class PanelSettingsFactory
    {
        public static PanelSettings CreateRuntimePanelSettings(string name, float sortingOrder, DisposableScope scope = null)
        {
            return CncPanelSettingsUtility.CreateRuntimePanelSettings(name, sortingOrder, scope);
        }
    }
}
