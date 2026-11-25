using Cnc.Core;
using Cnc.MapData;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.Universal;

namespace Cnc.Rendering
{
    /// <summary>
    /// Data-driven RTS top-down camera configured 100% by GlobalRulesSpec.CameraControls
    /// and driven exclusively via Unity.InputSystem.
    /// </summary>
    public sealed class RtsCameraController : MonoBehaviour
    {
        private CameraControlRulesSpec _rules = new CameraControlRulesSpec();
        private ITerrainSampler _terrain;
        private Camera _camera;

        private Vector3 _focusXZ;
        private float _height = 46f;
        private float _pitchDeg = 52f;
        private float _yawDeg;

        private const float EdgeScrollMarginPx = 16f;
        private const float ExtremeEdgeScrollMarginPx = 3f;
        private const float AltScrollPitchStepDeg = 4.5f;
        private const float AltMiddleYawSensitivity = 0.28f;

        public Camera Camera => _camera;

        public void Initialize(CameraControlRulesSpec rules, ITerrainSampler terrain, Vector3 initialFocusXZ)
        {
            _rules = rules ?? new CameraControlRulesSpec();
            _terrain = terrain;
            _focusXZ = new Vector3(initialFocusXZ.x, 0f, initialFocusXZ.z);
            _height = Mathf.Clamp(46f, _rules.MinHeightMeters, _rules.MaxHeightMeters);
            float initT = Mathf.InverseLerp(_rules.MinHeightMeters, _rules.MaxHeightMeters, _height);
            _pitchDeg = Mathf.Lerp(_rules.MinPitchDeg, _rules.MaxPitchDeg, initT);

            _camera = GetComponent<Camera>();
            if (_camera == null) _camera = gameObject.AddComponent<Camera>();
            _camera.tag = "MainCamera";
            _camera.fieldOfView = 42f;
            _camera.nearClipPlane = 0.5f;
            _camera.farClipPlane = 900f;

            var urpCam = GetComponent<UniversalAdditionalCameraData>();
            if (urpCam == null) urpCam = gameObject.AddComponent<UniversalAdditionalCameraData>();
            urpCam.renderPostProcessing = true;
            urpCam.requiresDepthOption = CameraOverrideOption.On;
            urpCam.requiresColorOption = CameraOverrideOption.On;

            if (GetComponent<AudioListener>() == null)
            {
                gameObject.AddComponent<AudioListener>();
            }

            ApplyTransform();
        }

        public void UpdateRules(CameraControlRulesSpec rules)
        {
            if (rules != null)
            {
                _rules = rules;
                _height = Mathf.Clamp(_height, _rules.MinHeightMeters, _rules.MaxHeightMeters);
            }
        }

        public void FocusOn(Vector3 worldXZ)
        {
            _focusXZ = new Vector3(worldXZ.x, 0f, worldXZ.z);
            ApplyTransform();
        }

        private void Update()
        {
            if (_camera == null) return;

            float dt = Time.unscaledDeltaTime;
            float zoomScale = Mathf.Lerp(0.6f, 1.8f, Mathf.InverseLerp(_rules.MinHeightMeters, _rules.MaxHeightMeters, _height));
            float panSpeed = _rules.PanSpeedMetersPerSec * zoomScale;

            Vector3 fwd = Quaternion.Euler(0f, _yawDeg, 0f) * Vector3.forward;
            Vector3 right = Quaternion.Euler(0f, _yawDeg, 0f) * Vector3.right;

            // 1. Arrow keys pan
            if (CncInputReader.IsKeyHeld(Key.UpArrow)) _focusXZ += fwd * (panSpeed * dt);
            if (CncInputReader.IsKeyHeld(Key.DownArrow)) _focusXZ -= fwd * (panSpeed * dt);
            if (CncInputReader.IsKeyHeld(Key.RightArrow)) _focusXZ += right * (panSpeed * dt);
            if (CncInputReader.IsKeyHeld(Key.LeftArrow)) _focusXZ -= right * (panSpeed * dt);

            // 2. Screen-edge scrolling:
            //    - Outside UI: comfortable 16px margin.
            //    - Over UI (e.g., right sidebar): only the outermost 3px physical screen stop scrolls (when no mouse button is held),
            //      so clicking rightmost cards (8px inset) never accidentally pans, while slamming the cursor right always pans smoothly.
            bool noButtonsHeld = !CncInputReader.LeftMouseHeld && !CncInputReader.RightMouseHeld && !CncInputReader.MiddleMouseHeld;
            bool overUi = CncInputReader.IsMouseOverUi();
            if (Application.isFocused && (!overUi || noButtonsHeld) && !CncInputReader.MiddleMouseHeld)
            {
                Vector2 m = CncInputReader.MousePosition;
                if (m.x >= 0f && m.x <= Screen.width && m.y >= 0f && m.y <= Screen.height)
                {
                    float margin = overUi ? ExtremeEdgeScrollMarginPx : EdgeScrollMarginPx;
                    if (m.x <= margin) _focusXZ -= right * (panSpeed * dt);
                    else if (m.x >= Screen.width - margin) _focusXZ += right * (panSpeed * dt);

                    if (m.y <= margin) _focusXZ -= fwd * (panSpeed * dt);
                    else if (m.y >= Screen.height - margin) _focusXZ += fwd * (panSpeed * dt);
                }
            }

            // 3. Alt + Middle Mouse Drag: rotate camera yaw
            if (CncInputReader.IsAltHeld && CncInputReader.MiddleMouseHeld)
            {
                _yawDeg += CncInputReader.MouseDelta.x * AltMiddleYawSensitivity;
            }

            // 4. Scroll: Zoom | Alt + Scroll: Tilt pitch up/down
            float scroll = CncInputReader.IsMouseOverUi() ? 0f : CncInputReader.ScrollY;
            if (Mathf.Abs(scroll) > 0.001f)
            {
                if (CncInputReader.IsAltHeld)
                {
                    float minPitch = Mathf.Min(20f, _rules.MinPitchDeg);
                    float maxPitch = Mathf.Max(80f, _rules.MaxPitchDeg);
                    _pitchDeg = Mathf.Clamp(_pitchDeg - scroll * AltScrollPitchStepDeg, minPitch, maxPitch);
                }
                else
                {
                    _height = Mathf.Clamp(_height - scroll * _rules.ZoomSpeed, _rules.MinHeightMeters, _rules.MaxHeightMeters);
                }
            }

            if (_terrain != null)
            {
                var rect = _terrain.PlayableBounds;
                _focusXZ.x = Mathf.Clamp(_focusXZ.x, rect.MinX, rect.MaxX);
                _focusXZ.z = Mathf.Clamp(_focusXZ.z, rect.MinZ, rect.MaxZ);
            }

            ApplyTransform();
        }

        private void ApplyTransform()
        {
            float groundY = _terrain != null ? _terrain.SampleHeight(_focusXZ.x, _focusXZ.z) : 0f;

            Vector3 target = new Vector3(_focusXZ.x, groundY, _focusXZ.z);
            float radPitch = _pitchDeg * Mathf.Deg2Rad;
            float backDist = _height / Mathf.Max(0.2f, Mathf.Tan(radPitch));

            Quaternion yawRot = Quaternion.Euler(0f, _yawDeg, 0f);
            Vector3 offset = yawRot * new Vector3(0f, _height, -backDist);
            transform.position = target + offset;
            transform.LookAt(target);
        }
    }
}
