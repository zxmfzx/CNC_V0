using Cnc.Rendering;
using UnityEngine;

namespace Cnc.UI
{
    /// <summary>
    /// Automatically wires CncHudController into BattlefieldBootstrap on subsystem registration,
    /// keeping Cnc.Rendering 100% decoupled from Cnc.UI (strictly unidirectional dependency graph).
    /// </summary>
    internal static class CncUiBootstrapRegistration
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void RegisterHud()
        {
            BattlefieldBootstrap.RegisterHudFactory(go =>
            {
                var existing = go.GetComponent<CncHudController>();
                return existing != null ? existing : go.AddComponent<CncHudController>();
            });
        }
    }
}
