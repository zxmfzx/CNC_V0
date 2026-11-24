using UnityEngine;
using UnityEngine.InputSystem;

namespace Cnc.Rendering
{
    /// <summary>
    /// Null-safe Unity.InputSystem reader shared by RTS Camera, HumanInputSeat, and LookDev tools.
    /// Eliminates all legacy UnityEngine.Input calls while remaining safe in headless EditMode tests.
    /// </summary>
    public static class CncInputReader
    {
        public static Vector2 MousePosition =>
            Mouse.current != null ? Mouse.current.position.ReadValue() : Vector2.zero;

        public static Vector2 MouseDelta =>
            Mouse.current != null ? Mouse.current.delta.ReadValue() : Vector2.zero;

        public static float ScrollY =>
            Mouse.current != null ? Mouse.current.scroll.ReadValue().y / 120f : 0f;

        public static bool LeftMouseDown =>
            Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame;

        public static bool LeftMouseHeld =>
            Mouse.current != null && Mouse.current.leftButton.isPressed;

        public static bool LeftMouseUp =>
            Mouse.current != null && Mouse.current.leftButton.wasReleasedThisFrame;

        public static bool RightMouseDown =>
            Mouse.current != null && Mouse.current.rightButton.wasPressedThisFrame;

        public static bool RightMouseHeld =>
            Mouse.current != null && Mouse.current.rightButton.isPressed;

        public static bool IsKeyHeld(Key key) =>
            Keyboard.current != null && Keyboard.current[key].isPressed;

        public static bool WasKeyPressed(Key key) =>
            Keyboard.current != null && Keyboard.current[key].wasPressedThisFrame;

        public static bool IsShiftHeld =>
            Keyboard.current != null && (Keyboard.current.leftShiftKey.isPressed || Keyboard.current.rightShiftKey.isPressed);
    }
}
