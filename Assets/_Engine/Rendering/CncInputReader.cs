using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cnc.Rendering
{
    /// <summary>
    /// Null-safe Unity.InputSystem reader shared by RTS Camera, HumanInputSeat, Cnc.UI, and Cnc.LookDev.
    /// Supports both UI Toolkit pointer-picking predicates and rect fallback regions, plus keybindings.json Key parsing.
    /// </summary>
    public static class CncInputReader
    {
        private static readonly Dictionary<string, Rect> s_uiBlockingRects = new Dictionary<string, Rect>(4);
        private static readonly Dictionary<string, Func<Vector2, bool>> s_uiPointerPredicates =
            new Dictionary<string, Func<Vector2, bool>>(4);

        public static void RegisterUiBlockingRect(string id, Rect guiTopLeftRect)
        {
            if (!string.IsNullOrEmpty(id)) s_uiBlockingRects[id] = guiTopLeftRect;
        }

        public static void UnregisterUiBlockingRect(string id)
        {
            if (!string.IsNullOrEmpty(id)) s_uiBlockingRects.Remove(id);
        }

        public static void RegisterUiPointerPredicate(string id, Func<Vector2, bool> isScreenPosOverUi)
        {
            if (!string.IsNullOrEmpty(id) && isScreenPosOverUi != null)
            {
                s_uiPointerPredicates[id] = isScreenPosOverUi;
            }
        }

        public static void UnregisterUiPointerPredicate(string id)
        {
            if (!string.IsNullOrEmpty(id)) s_uiPointerPredicates.Remove(id);
        }

        public static bool IsMouseOverUi()
        {
            if (Mouse.current == null) return false;
            Vector2 screenPos = MousePosition;

            foreach (var kv in s_uiPointerPredicates)
            {
                if (kv.Value != null && kv.Value(screenPos)) return true;
            }

            if (s_uiBlockingRects.Count > 0)
            {
                Vector2 guiPos = new Vector2(screenPos.x, Screen.height - screenPos.y);
                foreach (var kv in s_uiBlockingRects)
                {
                    if (kv.Value.Contains(guiPos)) return true;
                }
            }
            return false;
        }

        public static bool TryParseKey(string keyName, out Key key)
        {
            key = Key.None;
            if (string.IsNullOrWhiteSpace(keyName)) return false;
            string trimmed = keyName.Trim();
            if (Enum.TryParse(trimmed, ignoreCase: true, out key) && key != Key.None)
            {
                return true;
            }
            if (trimmed.Length == 1 && trimmed[0] >= '0' && trimmed[0] <= '9')
            {
                return Enum.TryParse("Digit" + trimmed, ignoreCase: true, out key) && key != Key.None;
            }
            return false;
        }

        public static Vector2 MousePosition =>
            Mouse.current != null ? Mouse.current.position.ReadValue() : Vector2.zero;

        public static Vector2 MouseDelta =>
            Mouse.current != null ? Mouse.current.delta.ReadValue() : Vector2.zero;

        public static float ScrollY
        {
            get
            {
                if (Mouse.current == null) return 0f;
                float raw = Mouse.current.scroll.ReadValue().y;
                if (Mathf.Abs(raw) < 1e-4f) return 0f;
                return Mathf.Abs(raw) >= 60f ? (raw / 120f) : raw;
            }
        }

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
            key != Key.None && Keyboard.current != null && Keyboard.current[key].isPressed;

        public static bool WasKeyPressed(Key key) =>
            key != Key.None && Keyboard.current != null && Keyboard.current[key].wasPressedThisFrame;

        public static bool IsShiftHeld =>
            Keyboard.current != null && (Keyboard.current.leftShiftKey.isPressed || Keyboard.current.rightShiftKey.isPressed);

        public static bool IsAltHeld =>
            Keyboard.current != null && (Keyboard.current.leftAltKey.isPressed || Keyboard.current.rightAltKey.isPressed);

        public static bool IsCtrlHeld =>
            Keyboard.current != null && (Keyboard.current.leftCtrlKey.isPressed || Keyboard.current.rightCtrlKey.isPressed);
    }
}
