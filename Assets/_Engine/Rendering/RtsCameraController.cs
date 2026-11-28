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
        // 滚轮缩放的目标高度，通过平滑阻尼收敛消除单格瞬跳感
        private float _targetHeight = 95f;
        // 高度平滑插值内部速度缓存
        private float _heightVelocity;
        private float _pitchDeg = 48f;
        // 玩家通过 Alt+滚轮叠加的手动俯角偏移量
        private float _manualPitchOffset;
        // 通过 SetCameraPreset 显式锁定俯角时跳过自动缩放联动
        private bool _lockPresetPitch;
        private float _yawDeg = 0f;
        private float _fovDeg = 26f;
        private bool _orthographic;
        private bool _highAltShadowTier;
        private Key _resetViewKey = Key.Backspace;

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
        public bool SuppressScrollZoom { get; set; }

        // 严格遵守配置中的战术最大高度上限，避免大地图无限制拉高到卫星视角导致水面与单位细节丢失
        private float EffectiveMaxHeight => Mathf.Max(_rules.MinHeightMeters + 10f, _rules.MaxHeightMeters);

        public void Initialize(CameraControlRulesSpec rules, ITerrainSampler terrain, Vector3 initialFocusXZ)
        {
            _rules = rules ?? new CameraControlRulesSpec();
            _terrain = terrain;
            _focusXZ = new Vector3(initialFocusXZ.x, 0f, initialFocusXZ.z);
            float initH = _rules.DefaultHeightMeters > 1f ? _rules.DefaultHeightMeters : 80f;
            _height = Mathf.Clamp(initH, _rules.MinHeightMeters, EffectiveMaxHeight);
            // 初始化时同步目标高度并清空阻尼速度，保证开局直接定位无拖影
            _targetHeight = _height;
            _heightVelocity = 0f;
            _fovDeg = Mathf.Clamp(_rules.FieldOfViewDeg > 1f ? _rules.FieldOfViewDeg : 26f, 8f, 60f);
            _yawDeg = _rules.DefaultYawDeg;
            _pitchDeg = Mathf.Clamp(_rules.DefaultPitchDeg > 5f ? _rules.DefaultPitchDeg : 48f, _rules.MinPitchDeg, _rules.MaxPitchDeg);
            // 初始化时清空手动俯角偏移并开启缩放俯角联动曲线
            _manualPitchOffset = 0f;
            _lockPresetPitch = false;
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
                // 规则热更新时同步钳制目标缩放高度防止越界回弹
                _targetHeight = Mathf.Clamp(_targetHeight, _rules.MinHeightMeters, EffectiveMaxHeight);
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
            // 预设机位显式锁定指定俯角，防止自动俯角曲线覆盖测试或截图预设
            _manualPitchOffset = 0f;
            _lockPresetPitch = true;
            if (_camera != null) _camera.fieldOfView = _fovDeg;
            ApplyTransform(instantFocusY: true);
        }

        public void FocusOn(Vector3 worldXZ)
        {
            _focusXZ = new Vector3(worldXZ.x, 0f, worldXZ.z);
            ApplyTransform(instantFocusY: true);
        }

        public void SetResetViewKey(Key key)
        {
            _resetViewKey = key != Key.None ? key : Key.Backspace;
        }

        public void ResetViewToDefault()
        {
            _orthographic = false;
            float initH = _rules.DefaultHeightMeters > 1f ? _rules.DefaultHeightMeters : 95f;
            _height = Mathf.Clamp(initH, _rules.MinHeightMeters, EffectiveMaxHeight);
            // 复位默认视角时立即对齐目标高度并归零阻尼速度
            _targetHeight = _height;
            _heightVelocity = 0f;
            _fovDeg = Mathf.Clamp(_rules.FieldOfViewDeg > 1f ? _rules.FieldOfViewDeg : 26f, 8f, 60f);
            _yawDeg = _rules.DefaultYawDeg;
            _pitchDeg = Mathf.Clamp(_rules.DefaultPitchDeg > 5f ? _rules.DefaultPitchDeg : 48f, _rules.MinPitchDeg, _rules.MaxPitchDeg);
            // 复位默认视角时清零手动俯角偏移并恢复自动俯角联动
            _manualPitchOffset = 0f;
            _lockPresetPitch = false;
            ApplyTransform(instantFocusY: true);
        }

        public void SetView(Vector3 worldXZ, float heightMeters)
        {
            _focusXZ = new Vector3(worldXZ.x, 0f, worldXZ.z);
            _height = Mathf.Clamp(heightMeters, _rules.MinHeightMeters, EffectiveMaxHeight);
            // 脚本瞬时定机位时同步目标高度，确保单元测试与离屏截图精确到位
            _targetHeight = _height;
            _heightVelocity = 0f;
            ApplyTransform(instantFocusY: true);
        }

        private void Update()
        {
            if (_camera == null) return;

            if (CncInputReader.WasKeyPressed(_resetViewKey))
            {
                ResetViewToDefault();
                return;
            }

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
            // Suppressed while placing/rotating a 4-way building ghost so wheel strictly rotates the building!
            float scroll = (SuppressScrollZoom || CncInputReader.IsMouseOverUi()) ? 0f : CncInputReader.ScrollY;
            if (Mathf.Abs(scroll) > 0.001f)
            {
                if (CncInputReader.IsAltHeld)
                {
                    // 若刚从锁定预设机位切回手动调角则先继承当前俯角差值避免视角瞬跳
                    if (_lockPresetPitch)
                    {
                        // 将预设俯角折算为相对于当前高度联动基准角的初始手动偏移
                        _manualPitchOffset = _pitchDeg - ComputeBaseZoomPitchDeg();
                        // 解除预设机位俯角锁定以恢复平滑缩放联动
                        _lockPresetPitch = false;
                    }
                    // Alt+滚轮在联动俯角曲线基础上叠加手动偏移，兼顾自由调角度与缩放联动
                    _manualPitchOffset = Mathf.Clamp(_manualPitchOffset - scroll * AltScrollPitchStepDeg, -18f, 22f);
                }
                else
                {
                    // 按目标高度比例累积缩放步长，避免长焦 20 度视场下滚轮单格瞬间跃迁
                    float heightFactor = Mathf.Clamp(_targetHeight / 55f, 0.5f, 4.2f);
                    _targetHeight = Mathf.Clamp(_targetHeight - scroll * _rules.ZoomSpeed * heightFactor, _rules.MinHeightMeters, EffectiveMaxHeight);
                }
            }

            // 以紧凑阻尼时间平滑追踪目标高度，并在接近静止时精确吸附避免微小蠕动
            if (Mathf.Abs(_targetHeight - _height) > 0.02f)
            {
                float safeDt = Mathf.Clamp(dt, 0.0001f, 0.05f);
                _height = Mathf.SmoothDamp(_height, _targetHeight, ref _heightVelocity, 0.095f, Mathf.Infinity, safeDt);
            }
            else
            {
                _height = _targetHeight;
                _heightVelocity = 0f;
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

            // 根据当前缩放高度实时计算联动俯角曲线（近景压低看立面与水波，高空抬高防遮挡）
            if (!_lockPresetPitch)
            {
                _pitchDeg = ComputeZoomCoupledPitchDeg();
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

            // 放宽高低空阴影切换阈值至 215m 以上，保证 28m..195m 大人口团战缩放全程不跳档、不抖动
            if (!_highAltShadowTier && _height > 215f) _highAltShadowTier = true;
            else if (_highAltShadowTier && _height < 195f) _highAltShadowTier = false;

            // 战术档内锁定恒定 36m 近裁剪面与 720m 阴影距离，完整覆盖 195m 视角下相邻两座岛屿战线
            float stableNear = _highAltShadowTier ? 140f : Mathf.Min(36f, Mathf.Max(2.0f, camDist * 0.36f));
            float stableFar = _highAltShadowTier ? 4000f : 3200f;
            float stableShadowDist = _highAltShadowTier ? 1280f : 720f;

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
                    // 在同一缩放档位内保持恒定近远裁剪面，确保 URP 阴影片段包围球半径稳定无闪烁
                    _camera.nearClipPlane = stableNear;
                    _camera.farClipPlane = stableFar;
                }
            }

            // Adaptive URP shadow distance on a runtime clone so serialized CNC_URP_Asset.asset on disk is NEVER dirtied!
            if (Application.isPlaying)
            {
                EnsureRuntimeUrpClone();
                if (_runtimeUrpClone != null)
                {
                    // 战术视角采用稳定双级联（近级联覆盖 48m..330m 聚焦微缩细节），高空总览采用单级联消除横穿战场的级联缝
                    int targetCascades = _highAltShadowTier ? 1 : 2;
                    if (_runtimeUrpClone.shadowCascadeCount != targetCascades)
                    {
                        _runtimeUrpClone.shadowCascadeCount = targetCascades;
                    }
                    // 固定双级联分割比例，避免长焦缩放时级联线反复扫过屏幕中心引起阴影闪烁
                    if (Mathf.Abs(_runtimeUrpClone.cascade2Split - 0.48f) > 0.01f)
                    {
                        _runtimeUrpClone.cascade2Split = 0.48f;
                    }
                    // 设置平滑级联过渡边带软化双级联交界
                    if (Mathf.Abs(_runtimeUrpClone.cascadeBorder - 0.15f) > 0.01f)
                    {
                        _runtimeUrpClone.cascadeBorder = 0.15f;
                    }
                    if (Mathf.Abs(_runtimeUrpClone.shadowDistance - stableShadowDist) > 1f)
                    {
                        _runtimeUrpClone.shadowDistance = stableShadowDist;
                    }
                }
            }

            transform.position = target + offset;
            transform.LookAt(target);
            Shader.SetGlobalVector(s_cameraFocusPosId, new Vector4(target.x, target.y, target.z, Mathf.Max(2f, _height)));
        }

        // 计算不含手动偏移的纯高度联动基准俯角（帝国时代4全景风格：默认 48°，近景平滑压低至 36° 看3D立面细节，远景抬升至 60° 总览大兵团）
        private float ComputeBaseZoomPitchDeg()
        {
            float minH = _rules.MinHeightMeters;
            float maxH = EffectiveMaxHeight;
            float defaultH = Mathf.Clamp(_rules.DefaultHeightMeters > 1f ? _rules.DefaultHeightMeters : 72f, minH, maxH);
            float basePitch = Mathf.Clamp(_rules.DefaultPitchDeg > 5f ? _rules.DefaultPitchDeg : 48f, _rules.MinPitchDeg, _rules.MaxPitchDeg);

            float pitchDelta = 0f;
            if (_height < defaultH && defaultH > minH + 0.5f)
            {
                float tIn = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(defaultH, minH, _height));
                pitchDelta = -12.0f * tIn;
            }
            else if (_height > defaultH && maxH > defaultH + 0.5f)
            {
                float tOut = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(defaultH, maxH, _height));
                pitchDelta = 12.0f * tOut;
            }

            // 返回未叠加手动滚轮偏移的联动俯角值
            return basePitch + pitchDelta;
        }

        // 计算叠加玩家手动微调并经配置上下限钳制后的最终联动俯角
        private float ComputeZoomCoupledPitchDeg()
        {
            // 汇总高度联动基准角与手动偏移并限制在合法俯仰区间内
            return Mathf.Clamp(ComputeBaseZoomPitchDeg() + _manualPitchOffset, _rules.MinPitchDeg, _rules.MaxPitchDeg);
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
