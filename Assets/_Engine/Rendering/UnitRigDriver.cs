using System;
using System.Collections.Generic;
using Cnc.Core;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Stateless visual rig binder attached to instantiated .glb models.
    /// Drives glTFast's native runtime Legacy Animation component via deterministic manual sampling
    /// (zero Avatar requirement, 100% compatible with both SkinnedMesh rigs and multi-part rigid transforms,
    /// full support for looping, forward/reverse timed transforms, independent layer-1 factory door animations,
    /// and one-shot Build/Die playback).
    /// Also provides tracked-vehicle tread UV scrolling + subtle chassis suspension motion,
    /// authentic RA3 shader height-wipe Nano-Core buildup, and 2.0s top-down sell reverse dissolve.
    /// </summary>
    public sealed class UnitRigDriver : MonoBehaviour
    {
        private static readonly int BaseMapStId = Shader.PropertyToID("_BaseMap_ST");
        private static readonly int BuildClipParamsId = Shader.PropertyToID("_BuildClipParams");

        private ModelSpec _spec;
        private Transform _visualRoot;
        private Vector3 _visualBaseLocalPos;
        private Quaternion _visualBaseLocalRot = Quaternion.identity;
        private Vector3 _visualBaseLocalScale = Vector3.one;

        private Transform _turretBone;
        private readonly List<Transform> _muzzles = new List<Transform>(2);
        private readonly List<GameObject> _damageSmokeNodes = new List<GameObject>(2);
        private readonly List<Renderer> _treadRenderers = new List<Renderer>(4);
        private readonly List<Renderer> _wipeRenderers = new List<Renderer>(8);
        private readonly Dictionary<string, AnimationClip> _clipByName = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);

        private Animation _legacyAnim;
        private AnimationState _activeState;
        private AnimationState _doorState;
        private MaterialPropertyBlock _mpb;

        private string _activeLogicalState = string.Empty;
        private float _activeClipLength;
        private float _activeClipTime;
        private bool _activeClipLoop;
        private bool _activeClipReverse;
        private float _activeClipSpeedScale = 1f;
        private bool _playingBuildIntro;
        private bool _playingDie;
        private bool _playingTransform;

        // Independent layer-1 factory door animation (WarFactory / Barracks)
        private float _doorClipLength;
        private float _doorNormalized;
        private bool _doorShouldOpen;
        private const float DoorTransitionSec = 0.66f;

        // Tracked vehicle locomotion feedback (tread UV scroll along U-axis + gentle suspension pitch/rumble)
        private bool _isTrackedVehicle;
        private bool _isMovingNow;
        private bool _wasMovingPrev;
        private float _treadScrollU;
        private float _moveAnimPhase;
        private float _pitchVelocityImpulse;
        private float _currentSuspensionPitch;

        // RA3 shader height-wipe Nano-Core buildup & Sell reverse dissolve
        private bool _playingNanoUnpack;
        private float _nanoUnpackElapsed;
        private const float NanoUnpackDurationSec = 1.85f;

        private bool _playingSellDissolve;
        private float _sellDissolveElapsed;
        private float _sellDissolveDuration = 2.0f;

        private float _wipeMinY;
        private float _wipeMaxY;

        private float _localTurretYawDeg;
        private bool _hasTurretState;

        public Transform TurretBone => _turretBone;
        public IReadOnlyList<Transform> Muzzles => _muzzles;
        public string ActiveLogicalState => _activeLogicalState;
        public bool IsPlayingDie => _playingDie;

        public void Bind(
            ModelSpec spec,
            IReadOnlyList<AnimationClip> externalClips = null,
            bool playBuildIntro = false,
            bool isTrackedVehicle = false,
            bool useNanoUnpackRise = false)
        {
            StopActiveAnimation();
            _spec = spec;
            _muzzles.Clear();
            _damageSmokeNodes.Clear();
            _treadRenderers.Clear();
            _wipeRenderers.Clear();
            _clipByName.Clear();
            _activeLogicalState = string.Empty;
            _activeClipLength = 0f;
            _activeClipTime = 0f;
            _activeClipLoop = false;
            _activeClipReverse = false;
            _activeClipSpeedScale = 1f;
            _playingBuildIntro = false;
            _playingDie = false;
            _playingTransform = false;
            _playingNanoUnpack = false;
            _nanoUnpackElapsed = 0f;
            _playingSellDissolve = false;
            _sellDissolveElapsed = 0f;
            _sellDissolveDuration = 2.0f;
            _doorState = null;
            _doorClipLength = 0f;
            _doorNormalized = 0f;
            _doorShouldOpen = false;
            _isTrackedVehicle = isTrackedVehicle;
            _isMovingNow = false;
            _wasMovingPrev = false;
            _treadScrollU = 0f;
            _moveAnimPhase = 0f;
            _pitchVelocityImpulse = 0f;
            _currentSuspensionPitch = 0f;
            _localTurretYawDeg = 0f;
            _hasTurretState = false;

            _visualRoot = transform.Find("VisualRoot");
            if (_visualRoot != null)
            {
                _visualBaseLocalPos = _visualRoot.localPosition;
                _visualBaseLocalRot = _visualRoot.localRotation;
                _visualBaseLocalScale = _visualRoot.localScale;
            }

            // Locate glTFast's SceneTransform Legacy Animation component so every curve path matches 1:1!
            _legacyAnim = GetComponentInChildren<Animation>(includeInactive: true);
            if (_legacyAnim != null)
            {
                _legacyAnim.playAutomatically = false;
                _legacyAnim.cullingType = AnimationCullingType.AlwaysAnimate;
                _legacyAnim.Stop();
                foreach (AnimationState st in _legacyAnim)
                {
                    if (st != null && st.clip != null && !string.IsNullOrEmpty(st.clip.name))
                    {
                        _clipByName[st.clip.name] = st.clip;
                    }
                }
            }

            if (externalClips != null)
            {
                for (int i = 0; i < externalClips.Count; i++)
                {
                    var c = externalClips[i];
                    if (c == null || string.IsNullOrEmpty(c.name) || !c.legacy) continue;
                    _clipByName[c.name] = c;
                    if (_legacyAnim != null && _legacyAnim.GetClip(c.name) == null)
                    {
                        _legacyAnim.AddClip(c, c.name);
                    }
                }
            }

            if (_legacyAnim == null && _clipByName.Count > 0)
            {
                GameObject host = _visualRoot != null
                    ? (_visualRoot.childCount > 0 ? _visualRoot.GetChild(0).gameObject : _visualRoot.gameObject)
                    : gameObject;
                _legacyAnim = host.AddComponent<Animation>();
                _legacyAnim.playAutomatically = false;
                _legacyAnim.cullingType = AnimationCullingType.AlwaysAnimate;
                foreach (var kvp in _clipByName)
                {
                    if (kvp.Value != null && kvp.Value.legacy)
                    {
                        _legacyAnim.AddClip(kvp.Value, kvp.Key);
                    }
                }
            }

            if (spec == null) return;

            var allTransforms = GetComponentsInChildren<Transform>(includeInactive: true);
            var sockets = spec.Sockets;
            if (sockets != null)
            {
                _turretBone = FindMatchingBone(allTransforms, sockets.TurretYawBone);

                if (sockets.MuzzlePrimary != null)
                {
                    for (int i = 0; i < sockets.MuzzlePrimary.Count; i++)
                    {
                        var m = FindMatchingBone(allTransforms, sockets.MuzzlePrimary[i]);
                        if (m != null) _muzzles.Add(m);
                    }
                }

                if (sockets.DamageSmoke != null)
                {
                    for (int i = 0; i < sockets.DamageSmoke.Count; i++)
                    {
                        var d = FindMatchingBone(allTransforms, sockets.DamageSmoke[i]);
                        if (d != null) _damageSmokeNodes.Add(d.gameObject);
                    }
                }
            }

            bool isStructureSpec = string.Equals(spec.Category, "Structure", StringComparison.OrdinalIgnoreCase);
            if (_visualRoot != null && (isTrackedVehicle || useNanoUnpackRise || isStructureSpec))
            {
                var renderers = _visualRoot.GetComponentsInChildren<Renderer>(includeInactive: true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    var r = renderers[i];
                    if (r == null) continue;
                    if (useNanoUnpackRise || isStructureSpec) _wipeRenderers.Add(r);

                    if (isTrackedVehicle)
                    {
                        bool isTread = r.name.IndexOf("tread", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       r.name.IndexOf("track", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!isTread)
                        {
                            var mats = r.sharedMaterials;
                            for (int m = 0; m < mats.Length; m++)
                            {
                                if (mats[m] != null &&
                                    (mats[m].name.IndexOf("tread", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                     mats[m].name.IndexOf("track", StringComparison.OrdinalIgnoreCase) >= 0))
                                {
                                    isTread = true;
                                    break;
                                }
                            }
                        }
                        if (isTread) _treadRenderers.Add(r);
                    }
                }
            }

            // Setup independent layer-1 Door clip if present (WarFactory / Barracks hangar doors)
            if (_legacyAnim != null &&
                spec.Animations != null &&
                spec.Animations.TryGetValue("Door", out var doorBinding) &&
                !string.IsNullOrWhiteSpace(doorBinding.Clip) &&
                _clipByName.TryGetValue(doorBinding.Clip, out var doorClip) &&
                doorClip != null && doorClip.legacy)
            {
                if (_legacyAnim.GetClip(doorClip.name) == null)
                {
                    _legacyAnim.AddClip(doorClip, doorClip.name);
                }
                _doorState = _legacyAnim[doorClip.name];
                if (_doorState != null)
                {
                    _doorClipLength = Mathf.Max(0.05f, doorClip.length);
                    _doorState.layer = 1;
                    _doorState.blendMode = AnimationBlendMode.Blend;
                    _doorState.wrapMode = WrapMode.ClampForever;
                    _doorState.weight = 1f;
                    _doorState.speed = 0f;
                    _doorState.time = 0f;
                    _doorState.enabled = true;
                }
            }

            if (playBuildIntro && useNanoUnpackRise && _wipeRenderers.Count > 0)
            {
                MeasureWorldHeightBounds(out _wipeMinY, out _wipeMaxY);
                _playingNanoUnpack = true;
                _nanoUnpackElapsed = 0f;
                ApplyHeightWipeVisual(0f, isSell: false);
            }

            if (playBuildIntro && TryPlayMappedAnimation("Build", forceLoopOverride: false))
            {
                _activeLogicalState = "Build";
                _playingBuildIntro = true;
            }
            else if (TryPlayMappedAnimation("Idle", forceLoopOverride: true))
            {
                _activeLogicalState = "Idle";
            }
        }

        public bool PlayOneShotBuild(float durationSec)
        {
            if (!TryPlayMappedAnimation("Build", forceLoopOverride: false)) return false;
            _activeLogicalState = "Build";
            _playingBuildIntro = false;
            _playingDie = false;
            _playingTransform = false;
            _activeClipReverse = false;
            _activeClipSpeedScale = durationSec > 0.05f ? (_activeClipLength / durationSec) : 1f;
            _activeClipTime = 0f;
            SampleActiveClip();
            return true;
        }

        public bool PlayTransform(float durationSec, bool reverse)
        {
            ResetVisualRootTransform();
            _playingNanoUnpack = false;
            _playingSellDissolve = false;
            ClearWipeMpb();

            string state = (_spec?.Animations != null && _spec.Animations.ContainsKey("Transform")) ? "Transform" : "Build";
            if (!TryPlayMappedAnimation(state, forceLoopOverride: false))
            {
                return false;
            }
            _activeLogicalState = state;
            _playingBuildIntro = false;
            _playingDie = false;
            _playingTransform = true;
            _activeClipReverse = reverse;
            _activeClipSpeedScale = durationSec > 0.05f ? (_activeClipLength / durationSec) : 1f;
            _activeClipTime = reverse ? _activeClipLength : 0f;
            SampleActiveClip();
            return true;
        }

        public void PlaySellDissolve(float durationSec = 2.0f)
        {
            ResetVisualRootTransform();
            _playingNanoUnpack = false;
            _playingBuildIntro = false;
            _playingTransform = false;
            _playingDie = true;
            if (_wipeRenderers.Count == 0 && _visualRoot != null)
            {
                var renderers = _visualRoot.GetComponentsInChildren<Renderer>(includeInactive: true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] != null) _wipeRenderers.Add(renderers[i]);
                }
            }
            MeasureWorldHeightBounds(out _wipeMinY, out _wipeMaxY);
            _playingSellDissolve = true;
            _sellDissolveElapsed = 0f;
            _sellDissolveDuration = Mathf.Max(0.25f, durationSec);
            ApplyHeightWipeVisual(1f, isSell: true);
        }

        public bool TryPlayDie(out float durationSec)
        {
            durationSec = 0f;
            if (_playingDie) return false;
            ResetVisualRootTransform();
            _playingNanoUnpack = false;
            _playingSellDissolve = false;
            ClearWipeMpb();
            if (TryPlayMappedAnimation("Die", forceLoopOverride: false))
            {
                _activeLogicalState = "Die";
                _playingBuildIntro = false;
                _playingTransform = false;
                _playingDie = true;
                durationSec = Mathf.Clamp(_activeClipLength, 0.35f, 3.0f);
                return true;
            }
            return false;
        }

        public void ApplyFactoryDoorState(bool shouldOpen)
        {
            _doorShouldOpen = shouldOpen;
        }

        public void ApplyVisualState(float worldBodyYawDeg, float worldTurretYawDeg, bool isMoving, bool recentlyFired, float hpRatio01)
        {
            if (_playingDie || _playingTransform) return;

            if (_isTrackedVehicle)
            {
                if (isMoving && !_wasMovingPrev) _pitchVelocityImpulse = -2.1f; // Slight nose-up torque on start
                else if (!isMoving && _wasMovingPrev) _pitchVelocityImpulse = 2.4f; // Slight nose-dip on brake
                _wasMovingPrev = isMoving;
            }
            _isMovingNow = isMoving;

            if (_turretBone != null)
            {
                _localTurretYawDeg = Mathf.DeltaAngle(worldBodyYawDeg, worldTurretYawDeg);
                _hasTurretState = true;
                _turretBone.localRotation = Quaternion.Euler(0f, _localTurretYawDeg, 0f);
            }

            bool damaged = hpRatio01 < 0.5f;
            for (int i = 0; i < _damageSmokeNodes.Count; i++)
            {
                if (_damageSmokeNodes[i] != null && _damageSmokeNodes[i].activeSelf != damaged)
                {
                    _damageSmokeNodes[i].SetActive(damaged);
                }
            }

            if (_playingBuildIntro)
            {
                return;
            }

            string desiredState = ResolveBestAvailableState(isMoving, recentlyFired);
            if (!string.Equals(_activeLogicalState, desiredState, StringComparison.Ordinal))
            {
                _activeLogicalState = desiredState;
                if (!TryPlayMappedAnimation(desiredState))
                {
                    PauseLayer0Animation();
                }
            }
        }

        private string ResolveBestAvailableState(bool isMoving, bool recentlyFired)
        {
            var anims = _spec?.Animations;
            if (anims == null || anims.Count == 0)
            {
                if (recentlyFired) return "FirePrimary";
                if (isMoving) return "Move";
                return "Idle";
            }

            if (recentlyFired && anims.ContainsKey("FirePrimary")) return "FirePrimary";
            if (isMoving && anims.ContainsKey("Move")) return "Move";
            if (anims.ContainsKey("Idle")) return "Idle";
            if (isMoving && anims.ContainsKey("FirePrimary")) return "FirePrimary";
            return "Idle";
        }

        private void Update()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            if (_playingSellDissolve)
            {
                _sellDissolveElapsed += dt;
                float u = Mathf.Clamp01(_sellDissolveElapsed / _sellDissolveDuration);
                ApplyHeightWipeVisual(1f - u, isSell: true);
                return;
            }

            if (_playingNanoUnpack)
            {
                _nanoUnpackElapsed += dt;
                float u = Mathf.Clamp01(_nanoUnpackElapsed / NanoUnpackDurationSec);
                ApplyHeightWipeVisual(u, isSell: false);
                if (u >= 1f)
                {
                    _playingNanoUnpack = false;
                    ClearWipeMpb();
                }
            }
            else if (_isTrackedVehicle && !_playingTransform && !_playingDie)
            {
                UpdateTrackedVehicleLocomotion(dt);
            }

            // Advance independent layer-1 factory door animation (0.66s open / 0.66s close)
            bool doorMoved = false;
            if (_doorState != null && _doorClipLength > 1e-4f)
            {
                float targetDoor = _doorShouldOpen ? 1f : 0f;
                if (Mathf.Abs(_doorNormalized - targetDoor) > 1e-4f)
                {
                    _doorNormalized = Mathf.MoveTowards(_doorNormalized, targetDoor, dt / DoorTransitionSec);
                    doorMoved = true;
                }
                _doorState.enabled = true;
                _doorState.weight = 1f;
                _doorState.time = _doorNormalized * _doorClipLength;
            }

            if (_legacyAnim == null) return;
            if (_activeState == null || _activeClipLength <= 1e-4f)
            {
                if (doorMoved) _legacyAnim.Sample();
                return;
            }

            float step = dt * _activeClipSpeedScale;
            if (_activeClipReverse)
            {
                _activeClipTime = Mathf.Max(0f, _activeClipTime - step);
                SampleActiveClip();
                return;
            }

            _activeClipTime += step;
            if (_activeClipLoop)
            {
                if (_activeClipTime >= _activeClipLength)
                {
                    _activeClipTime %= _activeClipLength;
                }
                SampleActiveClip();
            }
            else
            {
                if (_activeClipTime >= _activeClipLength)
                {
                    _activeClipTime = _activeClipLength;
                    SampleActiveClip();
                    if (_playingBuildIntro)
                    {
                        _playingBuildIntro = false;
                        if (_spec?.Animations != null && _spec.Animations.ContainsKey("Idle"))
                        {
                            _activeLogicalState = "Idle";
                            TryPlayMappedAnimation("Idle", forceLoopOverride: true);
                        }
                    }
                }
                else
                {
                    SampleActiveClip();
                }
            }
        }

        private void UpdateTrackedVehicleLocomotion(float dt)
        {
            if (_isMovingNow && _treadRenderers.Count > 0)
            {
                // All RA3 *_TREADS meshes unwrap track circumference along U (span 2.5~6.5) and width across V (0.6~0.9),
                // so scrolling U (BaseMap_ST.z) rolls treads forward/backward along the hull instead of sideways.
                _treadScrollU = (_treadScrollU - dt * 1.65f) % 1f;
                _mpb ??= new MaterialPropertyBlock();
                for (int i = 0; i < _treadRenderers.Count; i++)
                {
                    var r = _treadRenderers[i];
                    if (r == null) continue;
                    r.GetPropertyBlock(_mpb);
                    _mpb.SetVector(BaseMapStId, new Vector4(1f, 1f, _treadScrollU, 0f));
                    r.SetPropertyBlock(_mpb);
                }
            }

            if (_visualRoot == null) return;

            _pitchVelocityImpulse = Mathf.MoveTowards(_pitchVelocityImpulse, 0f, dt * 7.5f);
            float targetPitch = _pitchVelocityImpulse;
            float bobY = 0f;
            float rollDeg = 0f;

            if (_isMovingNow)
            {
                _moveAnimPhase += dt * 14.5f;
                bobY = (Mathf.Sin(_moveAnimPhase) * 0.5f + 0.5f) * 0.042f;
                targetPitch += Mathf.Sin(_moveAnimPhase * 0.5f) * 0.85f;
                rollDeg = Mathf.Cos(_moveAnimPhase * 0.37f) * 0.65f;
            }

            _currentSuspensionPitch = Mathf.Lerp(_currentSuspensionPitch, targetPitch, Mathf.Clamp01(dt * 11f));
            bool activeMotion = _isMovingNow || Mathf.Abs(_currentSuspensionPitch) > 0.03f;
            if (activeMotion)
            {
                _visualRoot.localPosition = _visualBaseLocalPos + new Vector3(0f, bobY, 0f);
                _visualRoot.localRotation = _visualBaseLocalRot * Quaternion.Euler(_currentSuspensionPitch, 0f, rollDeg);
            }
            else
            {
                _visualRoot.localPosition = _visualBaseLocalPos;
                _visualRoot.localRotation = _visualBaseLocalRot;
            }
        }

        private void MeasureWorldHeightBounds(out float minY, out float maxY)
        {
            minY = float.MaxValue;
            maxY = float.MinValue;
            for (int i = 0; i < _wipeRenderers.Count; i++)
            {
                var r = _wipeRenderers[i];
                if (r == null) continue;
                Bounds b = r.bounds;
                if (b.size.sqrMagnitude < 1e-5f) continue;
                if (b.min.y < minY) minY = b.min.y;
                if (b.max.y > maxY) maxY = b.max.y;
            }
            if (minY > maxY || (maxY - minY) < 0.25f)
            {
                minY = transform.position.y - 0.1f;
                maxY = transform.position.y + 8.0f;
            }
        }

        private void ApplyHeightWipeVisual(float progress01, bool isSell)
        {
            if (_wipeRenderers.Count == 0) return;
            float eased = isSell
                ? Mathf.Clamp01(progress01)
                : Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(progress01));
            float padBottom = 0.25f;
            float padTop = 0.65f;
            float clipY = Mathf.Lerp(_wipeMinY - padBottom, _wipeMaxY + padTop, eased);
            float bandWidth = Mathf.Clamp((_wipeMaxY - _wipeMinY) * 0.16f, 0.45f, 1.35f);
            var vec = new Vector4(1f, clipY, bandWidth, isSell ? 1f : 0f);

            _mpb ??= new MaterialPropertyBlock();
            for (int i = 0; i < _wipeRenderers.Count; i++)
            {
                var r = _wipeRenderers[i];
                if (r == null) continue;
                r.GetPropertyBlock(_mpb);
                _mpb.SetVector(BuildClipParamsId, vec);
                r.SetPropertyBlock(_mpb);
            }
        }

        private void ClearWipeMpb()
        {
            if (_wipeRenderers.Count == 0) return;
            _mpb ??= new MaterialPropertyBlock();
            for (int i = 0; i < _wipeRenderers.Count; i++)
            {
                var r = _wipeRenderers[i];
                if (r == null) continue;
                r.GetPropertyBlock(_mpb);
                _mpb.SetVector(BuildClipParamsId, Vector4.zero);
                r.SetPropertyBlock(_mpb);
            }
        }

        private void ResetVisualRootTransform()
        {
            if (_visualRoot == null) return;
            _visualRoot.localPosition = _visualBaseLocalPos;
            _visualRoot.localRotation = _visualBaseLocalRot;
            _visualRoot.localScale = _visualBaseLocalScale;
        }

        private void LateUpdate()
        {
            if (_hasTurretState && _turretBone != null && !_playingDie && !_playingTransform)
            {
                _turretBone.localRotation = Quaternion.Euler(0f, _localTurretYawDeg, 0f);
            }
        }

        private bool TryPlayMappedAnimation(string logicalState, bool? forceLoopOverride = null)
        {
            if (_spec?.Animations == null || _clipByName.Count == 0 || _legacyAnim == null) return false;
            if (!_spec.Animations.TryGetValue(logicalState, out var binding) || string.IsNullOrWhiteSpace(binding.Clip))
            {
                return false;
            }
            if (!_clipByName.TryGetValue(binding.Clip, out var clip) || clip == null || !clip.legacy)
            {
                return false;
            }

            if (_legacyAnim.GetClip(clip.name) == null)
            {
                _legacyAnim.AddClip(clip, clip.name);
            }

            var targetState = _legacyAnim[clip.name];
            if (targetState == null) return false;

            foreach (AnimationState st in _legacyAnim)
            {
                if (st != null && st != targetState && st != _doorState)
                {
                    st.enabled = false;
                    st.weight = 0f;
                }
            }

            _activeClipLength = Mathf.Max(0.05f, clip.length);
            _activeClipTime = 0f;
            _activeClipLoop = forceLoopOverride ?? binding.Loop;
            _activeClipReverse = false;
            _activeClipSpeedScale = 1f;

            targetState.layer = 0;
            targetState.blendMode = AnimationBlendMode.Blend;
            targetState.wrapMode = _activeClipLoop ? WrapMode.Loop : WrapMode.ClampForever;
            targetState.weight = 1f;
            targetState.speed = 0f;
            targetState.time = 0f;
            targetState.enabled = true;

            _activeState = targetState;
            SampleActiveClip();
            return true;
        }

        private void SampleActiveClip()
        {
            if (_legacyAnim == null || _activeState == null) return;
            _activeState.enabled = true;
            _activeState.weight = 1f;
            _activeState.time = _activeClipTime;
            if (_doorState != null)
            {
                _doorState.enabled = true;
                _doorState.weight = 1f;
                _doorState.time = _doorNormalized * _doorClipLength;
            }
            _legacyAnim.Sample();
        }

        private void PauseLayer0Animation()
        {
            if (_activeState != null)
            {
                _activeState.enabled = false;
                _activeState.weight = 0f;
                _activeState = null;
            }
            _activeClipLength = 0f;
            _activeClipTime = 0f;
        }

        private void StopActiveAnimation()
        {
            if (_legacyAnim != null)
            {
                foreach (AnimationState st in _legacyAnim)
                {
                    if (st != null)
                    {
                        st.enabled = false;
                        st.weight = 0f;
                    }
                }
                _legacyAnim.Stop();
            }
            _activeState = null;
            _doorState = null;
        }

        private void OnDestroy()
        {
            StopActiveAnimation();
        }

        private static Transform FindMatchingBone(Transform[] all, string targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName) || all == null) return null;
            for (int i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i].name, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return all[i];
                }
            }
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].name.IndexOf(targetName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return all[i];
                }
            }
            return null;
        }
    }
}
