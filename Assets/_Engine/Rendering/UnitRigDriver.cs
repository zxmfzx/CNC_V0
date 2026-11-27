using System;
using System.Collections.Generic;
using Cnc.Core;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace Cnc.Rendering
{
    /// <summary>
    /// Stateless visual rig binder attached to instantiated .glb models.
    /// Uses Unity's modern Playables API (zero legacy Animation component dependency)
    /// to drive logical states (Idle, Move, FirePrimary, Die) and semantic turret/muzzle/smoke bones.
    /// </summary>
    public sealed class UnitRigDriver : MonoBehaviour
    {
        private ModelSpec _spec;
        private Transform _turretBone;
        private readonly List<Transform> _muzzles = new List<Transform>(2);
        private readonly List<GameObject> _damageSmokeNodes = new List<GameObject>(2);
        private readonly Dictionary<string, AnimationClip> _clipByName = new Dictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);

        private Animator _animator;
        private PlayableGraph _graph;
        private AnimationPlayableOutput _playableOutput;
        private bool _graphCreated;
        private string _activeLogicalState = string.Empty;
        private float _localTurretYawDeg;
        private bool _hasTurretState;

        public Transform TurretBone => _turretBone;
        public IReadOnlyList<Transform> Muzzles => _muzzles;
        public string ActiveLogicalState => _activeLogicalState;

        public void Bind(ModelSpec spec, IReadOnlyList<AnimationClip> externalClips = null)
        {
            DisposeGraph();
            _spec = spec;
            _muzzles.Clear();
            _damageSmokeNodes.Clear();
            _clipByName.Clear();
            _activeLogicalState = string.Empty;
            _localTurretYawDeg = 0f;
            _hasTurretState = false;

            if (externalClips != null)
            {
                for (int i = 0; i < externalClips.Count; i++)
                {
                    var c = externalClips[i];
                    if (c != null && !string.IsNullOrEmpty(c.name)) _clipByName[c.name] = c;
                }
            }

            _animator = GetComponentInChildren<Animator>(includeInactive: true);
            if (_animator != null && _animator.runtimeAnimatorController != null)
            {
                var clips = _animator.runtimeAnimatorController.animationClips;
                for (int i = 0; i < clips.Length; i++)
                {
                    if (clips[i] != null && !string.IsNullOrEmpty(clips[i].name))
                    {
                        _clipByName[clips[i].name] = clips[i];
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
        }

        public void ApplyVisualState(float worldBodyYawDeg, float worldTurretYawDeg, bool isMoving, bool recentlyFired, float hpRatio01)
        {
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

            string desiredState = recentlyFired ? "FirePrimary" : (isMoving ? "Move" : "Idle");
            if (!string.Equals(_activeLogicalState, desiredState, StringComparison.Ordinal))
            {
                _activeLogicalState = desiredState;
                TryPlayMappedAnimation(desiredState);
            }
        }

        private void LateUpdate()
        {
            if (_hasTurretState && _turretBone != null)
            {
                _turretBone.localRotation = Quaternion.Euler(0f, _localTurretYawDeg, 0f);
            }
        }

        private void TryPlayMappedAnimation(string logicalState)
        {
            if (_spec?.Animations == null || _clipByName.Count == 0) return;
            if (!_spec.Animations.TryGetValue(logicalState, out var binding) || string.IsNullOrWhiteSpace(binding.Clip))
            {
                return;
            }
            if (!_clipByName.TryGetValue(binding.Clip, out var clip) || clip == null || clip.legacy)
            {
                return;
            }

            if (_animator == null)
            {
                _animator = GetComponentInChildren<Animator>(includeInactive: true);
                if (_animator == null)
                {
                    _animator = gameObject.AddComponent<Animator>();
                }
            }

            DisposeGraph();
            _graph = PlayableGraph.Create($"Rig_{name}_{logicalState}");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
            _playableOutput = AnimationPlayableOutput.Create(_graph, "Animation", _animator);
            var clipPlayable = AnimationClipPlayable.Create(_graph, clip);
            clipPlayable.SetApplyFootIK(false);
            clipPlayable.SetDuration(binding.Loop ? double.PositiveInfinity : clip.length);
            _playableOutput.SetSourcePlayable(clipPlayable);
            _graph.Play();
            _graphCreated = true;
        }

        private void DisposeGraph()
        {
            if (_graphCreated)
            {
                if (_graph.IsValid()) _graph.Destroy();
                _graphCreated = false;
            }
        }

        private void OnDestroy()
        {
            DisposeGraph();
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
