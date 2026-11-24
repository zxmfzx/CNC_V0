using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cnc.Rendering
{
    /// <summary>
    /// Null-safe Unity.InputSystem reader shared by RTS Camera, HumanInputSeat, and LookDev tools.
    /// Eliminates all legacy UnityEngine.Input calls while remaining safe in headless EditMode tests.
    /// Also tracks IMGUI overlay blocking rects so UI clicks/drags/scrolls never bleed into battlefield input.
    /// </summary>
    public static class CncInputReader
    {
        private static readonly Dictionary<string, Rect> s_uiBlockingRects = new Dictionary<string, Rect>(4);

        public static void RegisterUiBlockingRect(string id, Rect guiTopLeftRect)
        {
            if (!string.IsNullOrEmpty(id))
            {
                s_uiBlockingRects[id] = guiTopLeftRect;
            }
        }

        public static void UnregisterUiBlockingRect(string id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                s_uiBlockingRects.Remove(id);
            }
        }

        public static bool IsMouseOverUi()
        {
            if (s_uiBlockingRects.Count == 0 || Mouse.current == null) return false;
            Vector2 pos = MousePosition;
            Vector2 guiPos = new Vector2(pos.x, Screen.height - pos.y);
            foreach (var kv in s_uiBlockingRects)
            {
                if (kv.Value.Contains(guiPos)) return true;
            }
            return false;
        }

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

        public static bool MiddleMouseHeld =>
            Mouse.current != null && Mouse.current.middleButton.isPressed;

        public static bool IsKeyHeld(Key key) =>
            Keyboard.current != null && Keyboard.current[key].isPressed;

        public static bool WasKeyPressed(Key key) =>
            Keyboard.current != null && Keyboard.current[key].wasPressedThisFrame;

        public static bool IsShiftHeld =>
            Keyboard.current != null && (Keyboard.current.leftShiftKey.isPressed || Keyboard.current.rightShiftKey.isPressed);

        public static bool IsAltHeld =>
            Keyboard.current != null && (Keyboard.current.leftAltKey.isPressed || Keyboard.current.rightAltKey.isPressed);

        public static bool IsCtrlHeld =>
            Keyboard.current != null && (Keyboard.current.leftCtrlKey.isPressed || Keyboard.current.rightCtrlKey.isPressed);
    }
}
