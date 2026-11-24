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
        private float _yawDeg;

        public Camera Camera => _camera;

        public void Initialize(CameraControlRulesSpec rules, ITerrainSampler terrain, Vector3 initialFocusXZ)
        {
            _rules = rules ?? new CameraControlRulesSpec();
            _terrain = terrain;
            _focusXZ = new Vector3(initialFocusXZ.x, 0f, initialFocusXZ.z);
            _height = Mathf.Clamp(46f, _rules.MinHeightMeters, _rules.MaxHeightMeters);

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

            if (CncInputReader.IsKeyHeld(Key.W) || CncInputReader.IsKeyHeld(Key.UpArrow)) _focusXZ += fwd * (panSpeed * dt);
            if (CncInputReader.IsKeyHeld(Key.S) || CncInputReader.IsKeyHeld(Key.DownArrow)) _focusXZ -= fwd * (panSpeed * dt);
            if (CncInputReader.IsKeyHeld(Key.D) || CncInputReader.IsKeyHeld(Key.RightArrow)) _focusXZ += right * (panSpeed * dt);
            if (CncInputReader.IsKeyHeld(Key.A) || CncInputReader.IsKeyHeld(Key.LeftArrow)) _focusXZ -= right * (panSpeed * dt);

            if (CncInputReader.IsKeyHeld(Key.Q)) _yawDeg -= 60f * dt;
            if (CncInputReader.IsKeyHeld(Key.E)) _yawDeg += 60f * dt;

            float scroll = CncInputReader.IsMouseOverUi() ? 0f : CncInputReader.ScrollY;
            if (Mathf.Abs(scroll) > 0.001f)
            {
                _height = Mathf.Clamp(_height - scroll * _rules.ZoomSpeed, _rules.MinHeightMeters, _rules.MaxHeightMeters);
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
            float t = Mathf.InverseLerp(_rules.MinHeightMeters, _rules.MaxHeightMeters, _height);
            float pitch = Mathf.Lerp(_rules.MinPitchDeg, _rules.MaxPitchDeg, t);
            float groundY = _terrain != null ? _terrain.SampleHeight(_focusXZ.x, _focusXZ.z) : 0f;

            Vector3 target = new Vector3(_focusXZ.x, groundY, _focusXZ.z);
            float radPitch = pitch * Mathf.Deg2Rad;
            float backDist = _height / Mathf.Max(0.2f, Mathf.Tan(radPitch));

            Quaternion yawRot = Quaternion.Euler(0f, _yawDeg, 0f);
            Vector3 offset = yawRot * new Vector3(0f, _height, -backDist);
            transform.position = target + offset;
            transform.LookAt(target);
        }
    }
}
