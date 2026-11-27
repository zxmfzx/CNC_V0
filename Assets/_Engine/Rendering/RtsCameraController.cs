using Cnc.Core;
using Cnc.MapData;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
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
        private RenderPipelineAsset _originalQualityRp;
        private UniversalRenderPipelineAsset _runtimeUrpClone;
        private bool _hasClonedUrp;

        private Vector3 _focusXZ;
        private float _smoothFocusY;
        private float _focusYVelocity;
        private bool _hasSmoothFocusY;
        private bool _isMiddlePanDragging;
        private Vector3 _grabAnchorWorldXZ;
        private float _height = 95f;
        private float _pitchDeg = 48f;
        private float _yawDeg = 0f;
        private float _fovDeg = 26f;
        private bool _orthographic;

        private const float ReferenceFovDeg = 42f;
        private const float EdgeScrollMarginPx = 16f;
        private const float ExtremeEdgeScrollMarginPx = 3f;
        private const float AltScrollPitchStepDeg = 4.5f;
        private const float AltMiddleYawSensitivity = 0.28f;
        private static readonly int s_cameraFocusPosId = Shader.PropertyToID("_CncCameraFocusPos");

        public Camera Camera => _camera;
        public Vector3 FocusXZ => _focusXZ;
        public float FieldOfViewDeg => _fovDeg;
        public float YawDeg => _yawDeg;
        public float PitchDeg => _pitchDeg;
        public float HeightMeters => _height;
        public bool IsOrthographic => _orthographic;

        private float EffectiveMaxHeight => _terrain != null
            ? Mathf.Max(_rules.MaxHeightMeters, Mathf.Min(560f, Mathf.Max(_terrain.WorldWidthMeters, _terrain.WorldHeightMeters) * 0.28f))
            : _rules.MaxHeightMeters;

        public void Initialize(CameraControlRulesSpec rules, ITerrainSampler terrain, Vector3 initialFocusXZ)
        {
            _rules = rules ?? new CameraControlRulesSpec();
            _terrain = terrain;
            _focusXZ = new Vector3(initialFocusXZ.x, 0f, initialFocusXZ.z);
            float initH = _rules.DefaultHeightMeters > 1f ? _rules.DefaultHeightMeters : 80f;
            _height = Mathf.Clamp(initH, _rules.MinHeightMeters, EffectiveMaxHeight);
            _fovDeg = Mathf.Clamp(_rules.FieldOfViewDeg > 1f ? _rules.FieldOfViewDeg : 26f, 8f, 60f);
            _yawDeg = _rules.DefaultYawDeg;
            _pitchDeg = Mathf.Clamp(_rules.DefaultPitchDeg > 5f ? _rules.DefaultPitchDeg : 48f, _rules.MinPitchDeg, _rules.MaxPitchDeg);
            _orthographic = false;

            _camera = GetComponent<Camera>();
            if (_camera == null) _camera = gameObject.AddComponent<Camera>();
            _camera.tag = "MainCamera";
            _camera.fieldOfView = _fovDeg;
            _camera.nearClipPlane = 2.0f;
            _camera.farClipPlane = 1800f;

            var urpCam = GetComponent<UniversalAdditionalCameraData>();
            if (urpCam == null) urpCam = gameObject.AddComponent<UniversalAdditionalCameraData>();
            urpCam.renderPostProcessing = true;
            urpCam.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            urpCam.antialiasingQuality = AntialiasingQuality.Medium;
            urpCam.requiresDepthOption = CameraOverrideOption.On;
            urpCam.requiresColorOption = CameraOverrideOption.On;

            if (GetComponent<AudioListener>() == null)
            {
                gameObject.AddComponent<AudioListener>();
            }

            ApplyTransform(instantFocusY: true);
        }

        public void UpdateRules(CameraControlRulesSpec rules)
        {
            if (rules != null)
            {
                _rules = rules;
                _height = Mathf.Clamp(_height, _rules.MinHeightMeters, EffectiveMaxHeight);
                _fovDeg = Mathf.Clamp(_rules.FieldOfViewDeg > 1f ? _rules.FieldOfViewDeg : _fovDeg, 8f, 60f);
                _pitchDeg = Mathf.Clamp(_pitchDeg, _rules.MinPitchDeg, _rules.MaxPitchDeg);
                if (_camera != null) _camera.fieldOfView = _fovDeg;
                ApplyTransform();
            }
        }

        public void SetCameraPreset(float fovDeg, float yawDeg, float pitchDeg, bool orthographic = false)
        {
            _orthographic = orthographic;
            _fovDeg = Mathf.Clamp(fovDeg, 8f, 60f);
            _yawDeg = yawDeg;
            _pitchDeg = Mathf.Clamp(pitchDeg, 20f, 80f);
            if (_camera != null) _camera.fieldOfView = _fovDeg;
            ApplyTransform(instantFocusY: true);
        }

        public void FocusOn(Vector3 worldXZ)
        {
            _focusXZ = new Vector3(worldXZ.x, 0f, worldXZ.z);
            ApplyTransform(instantFocusY: true);
        }

        public void SetView(Vector3 worldXZ, float heightMeters)
        {
            _focusXZ = new Vector3(worldXZ.x, 0f, worldXZ.z);
            _height = Mathf.Clamp(heightMeters, _rules.MinHeightMeters, EffectiveMaxHeight);
            ApplyTransform(instantFocusY: true);
        }

        private void Update()
        {
            if (_camera == null) return;

            float dt = Time.unscaledDeltaTime;
            float zoomScale = Mathf.Lerp(0.55f, 2.2f, Mathf.InverseLerp(_rules.MinHeightMeters, EffectiveMaxHeight, _height));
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

            // 3. Middle Mouse Drag:
            //    - Plain MMB Drag: 1:1 ray-plane ground-anchor canvas grab pan
            //    - Alt + MMB Drag: rotate camera yaw
            if (CncInputReader.MiddleMouseHeld && CncInputReader.IsAltHeld)
            {
                _isMiddlePanDragging = false;
                if (!CncInputReader.IsMouseOverUi())
                {
                    _yawDeg += CncInputReader.MouseDelta.x * AltMiddleYawSensitivity;
                }
            }
            else if (CncInputReader.MiddleMouseHeld)
            {
                if (!_isMiddlePanDragging)
                {
                    if (!CncInputReader.IsMouseOverUi() && TryProjectScreenToFocusPlane(CncInputReader.MousePosition, out Vector3 startHit))
                    {
                        _grabAnchorWorldXZ = new Vector3(startHit.x, 0f, startHit.z);
                        _isMiddlePanDragging = true;
                    }
                }
                else if (TryProjectScreenToFocusPlane(CncInputReader.MousePosition, out Vector3 curHit))
                {
                    _focusXZ.x -= curHit.x - _grabAnchorWorldXZ.x;
                    _focusXZ.z -= curHit.z - _grabAnchorWorldXZ.z;
                }
            }
            else
            {
                _isMiddlePanDragging = false;
            }

            // 4. Scroll: Zoom (height-proportional snappy feel) | Alt + Scroll: Tilt pitch up/down
            float scroll = CncInputReader.IsMouseOverUi() ? 0f : CncInputReader.ScrollY;
            if (Mathf.Abs(scroll) > 0.001f)
            {
                if (CncInputReader.IsAltHeld)
                {
                    _pitchDeg = Mathf.Clamp(_pitchDeg - scroll * AltScrollPitchStepDeg, _rules.MinPitchDeg, _rules.MaxPitchDeg);
                }
                else
                {
                    float heightFactor = Mathf.Clamp(_height / 55f, 0.5f, 4.2f);
                    _height = Mathf.Clamp(_height - scroll * _rules.ZoomSpeed * heightFactor, _rules.MinHeightMeters, EffectiveMaxHeight);
                }
            }

            if (_terrain != null)
            {
                var rect = _terrain.PlayableBounds;
                // Gentle zoom-proportional inset keeps high-altitude RTS camera nicely framed inside the battlefield
                // (prevents accidentally sliding half the viewport into empty off-map corners while still reaching corners zoomed in).
                float maxSafeInsetX = rect.Width * 0.36f;
                float maxSafeInsetZ = rect.Height * 0.36f;
                float insetX = Mathf.Min(maxSafeInsetX, Mathf.Clamp(_height * 0.28f, 6f, 110f));
                float insetZ = Mathf.Min(maxSafeInsetZ, Mathf.Clamp(_height * 0.28f, 6f, 110f));
                _focusXZ.x = Mathf.Clamp(_focusXZ.x, rect.MinX + insetX, rect.MaxX - insetX);
                _focusXZ.z = Mathf.Clamp(_focusXZ.z, rect.MinZ + insetZ, rect.MaxZ - insetZ);
            }

            ApplyTransform();
        }

        private float SampleRailTargetFocusY(float wx, float wz)
        {
            if (_terrain == null) return 0f;

            float waterY = _terrain.SampleWaterLevel(wx, wz);
            float floorY = waterY + 2.8f;

            float SampleClamped(float sx, float sz)
            {
                return Mathf.Max(floorY, _terrain.SampleHeight(sx, sz));
            }

            const float radius = 22f;
            float c = SampleClamped(wx, wz);
            float n = SampleClamped(wx, wz + radius);
            float s = SampleClamped(wx, wz - radius);
            float e = SampleClamped(wx + radius, wz);
            float w = SampleClamped(wx - radius, wz);
            float avgY = (c * 2f + n + s + e + w) / 6f;

            // At high RTS overview zoom, flatten vertical terrain following onto a steady combat plane.
            float altFlatten = Mathf.InverseLerp(65f, 115f, _height) * 0.85f;
            float plateauY = Mathf.Max(floorY, 3.6f);
            return Mathf.Lerp(avgY, plateauY, altFlatten);
        }

        private bool TryProjectScreenToFocusPlane(Vector2 screenPos, out Vector3 worldHit)
        {
            worldHit = Vector3.zero;
            if (_camera == null) return false;

            Ray ray = _camera.ScreenPointToRay(new Vector3(screenPos.x, screenPos.y, 0f));
            var plane = new Plane(Vector3.up, new Vector3(0f, _smoothFocusY, 0f));
            if (plane.Raycast(ray, out float dist) && dist > 0f && dist < 4000f)
            {
                worldHit = ray.GetPoint(dist);
                return true;
            }
            return false;
        }

        private void ApplyTransform(bool instantFocusY = false)
        {
            float targetFocusY = SampleRailTargetFocusY(_focusXZ.x, _focusXZ.z);
            if (instantFocusY || !_hasSmoothFocusY)
            {
                _smoothFocusY = targetFocusY;
                _focusYVelocity = 0f;
                _hasSmoothFocusY = true;
            }
            else
            {
                float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.0001f, 0.05f);
                _smoothFocusY = Mathf.SmoothDamp(_smoothFocusY, targetFocusY, ref _focusYVelocity, 0.28f, Mathf.Infinity, dt);
            }

            Vector3 target = new Vector3(_focusXZ.x, _smoothFocusY, _focusXZ.z);
            float radPitch = _pitchDeg * Mathf.Deg2Rad;
            Quaternion yawRot = Quaternion.Euler(0f, _yawDeg, 0f);

            float effHeight;
            float backDist;
            if (_orthographic)
            {
                effHeight = 110f;
                backDist = effHeight / Mathf.Max(0.2f, Mathf.Tan(radPitch));
            }
            else
            {
                // Equivalent ground-span distance compensation across FOV (26° RA3 micro-perspective <-> 42° 3D).
                float refTan = Mathf.Tan(ReferenceFovDeg * 0.5f * Mathf.Deg2Rad);
                float curTan = Mathf.Tan(Mathf.Clamp(_fovDeg, 8f, 60f) * 0.5f * Mathf.Deg2Rad);
                float fovScale = refTan / Mathf.Max(0.05f, curTan);
                effHeight = _height * fovScale;
                backDist = effHeight / Mathf.Max(0.2f, Mathf.Tan(radPitch));
            }

            Vector3 offset = yawRot * new Vector3(0f, effHeight, -backDist);
            float camDist = offset.magnitude;

            if (_camera != null)
            {
                _camera.orthographic = _orthographic;
                if (_orthographic)
                {
                    _camera.orthographicSize = _height * 0.44f;
                    _camera.nearClipPlane = -600f;
                    _camera.farClipPlane = 2400f;
                }
                else
                {
                    _camera.fieldOfView = _fovDeg;
                    // Push nearClipPlane right up ahead of the battlefield ground plane so URP Shadow Cascade 0 & 1
                    // are NEVER wasted on hundreds of meters of empty mid-air space in front of a high-altitude RTS camera!
                    _camera.nearClipPlane = Mathf.Clamp(camDist * 0.46f, 2.0f, 450f);
                    _camera.farClipPlane = Mathf.Max(2800f, camDist * 4.5f);
                }
            }

            // Adaptive URP shadow distance on a runtime clone so serialized CNC_URP_Asset.asset on disk is NEVER dirtied!
            if (Application.isPlaying)
            {
                EnsureRuntimeUrpClone();
                if (_runtimeUrpClone != null)
                {
                    float targetShadowDist = _orthographic
                        ? Mathf.Clamp(_height * 3.1f + 220f, 260f, 1650f)
                        : Mathf.Clamp(camDist + _height * 2.15f + 160f, 260f, 1950f);
                    if (Mathf.Abs(_runtimeUrpClone.shadowDistance - targetShadowDist) > 12f)
                    {
                        _runtimeUrpClone.shadowDistance = targetShadowDist;
                    }
                }
            }

            transform.position = target + offset;
            transform.LookAt(target);
            Shader.SetGlobalVector(s_cameraFocusPosId, new Vector4(target.x, target.y, target.z, Mathf.Max(2f, _height)));
        }

        private void EnsureRuntimeUrpClone()
        {
            if (_hasClonedUrp) return;
            var active = QualitySettings.renderPipeline as UniversalRenderPipelineAsset
                ?? GraphicsSettings.defaultRenderPipeline as UniversalRenderPipelineAsset;
            if (active == null) return;

            _originalQualityRp = QualitySettings.renderPipeline;
            _runtimeUrpClone = Instantiate(active);
            _runtimeUrpClone.name = active.name + "_RuntimeClone";
            QualitySettings.renderPipeline = _runtimeUrpClone;
            _hasClonedUrp = true;
        }

        private void OnDestroy()
        {
            if (_hasClonedUrp)
            {
                if (QualitySettings.renderPipeline == _runtimeUrpClone)
                {
                    QualitySettings.renderPipeline = _originalQualityRp;
                }
                if (_runtimeUrpClone != null)
                {
                    UnityObjectReleaser.Release(_runtimeUrpClone);
                    _runtimeUrpClone = null;
                }
                _hasClonedUrp = false;
            }
        }
    }
}
