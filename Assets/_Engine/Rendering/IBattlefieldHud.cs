using Cnc.Core;
using Cnc.Simulation;

namespace Cnc.Rendering
{
    public enum StructureToolMode
    {
        None = 0,
        Sell = 1,
        Power = 2,
        Repair = 3
    }

    /// <summary>
    /// Decoupled HUD contract owned by Cnc.Rendering and implemented by Cnc.UI (strictly unidirectional dependency).
    /// </summary>
    public interface IBattlefieldHud
    {
        UiThemeSpec ActiveTheme { get; }

        void Bind(
            BattlefieldBootstrap boot,
            SimulationWorld world,
            IPlayerSeat seat,
            HumanInputSeat input,
            RtsCameraController cameraController,
            AssetProvider assets,
            DisposableScope scope);

        void Unbind();
        void RebuildCatalog();
        void SetThemeOverride(string themeId);
        void TogglePauseMenu();
    }
}
