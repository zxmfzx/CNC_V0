using System;
using System.Collections.Generic;
using Cnc.Core;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Stateless visual rig binder attached to instantiated .glb models.
    /// Maps ModelSpec semantic sockets (Turret, Barrel, Muzzle, DamageSmoke) and logical animation
    /// states (Idle, Move, FirePrimary, Die) onto actual GLB hierarchy transforms and legacy Animation clips.
    /// </summary>
    public sealed class UnitRigDriver : MonoBehaviour
    {
        private ModelSpec _spec;
        private Transform _turretBone;
        private Transform _barrelBone;
        private readonly List<Transform> _muzzles = new List<Transform>(2);
        private readonly List<GameObject> _damageSmokeNodes = new List<GameObject>(2);
        private Animation _legacyAnimation;
        private string _activeLogicalState = string.Empty;

        public Transform TurretBone => _turretBone;
        public IReadOnlyList<Transform> Muzzles => _muzzles;
        public string ActiveLogicalState => _activeLogicalState;

        public void Bind(ModelSpec spec)
        {
            _spec = spec;
            _muzzles.Clear();
            _damageSmokeNodes.Clear();
            _legacyAnimation = GetComponentInChildren<Animation>(includeInactive: true);

            if (spec == null) return;

            var allTransforms = GetComponentsInChildren<Transform>(includeInactive: true);
            var sockets = spec.Sockets;
            if (sockets != null)
            {
                _turretBone = FindMatchingBone(allTransforms, sockets.TurretYawBone);
                _barrelBone = FindMatchingBone(allTransforms, sockets.BarrelPitchBone);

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
                float localTurretYaw = Mathf.DeltaAngle(worldBodyYawDeg, worldTurretYawDeg);
                _turretBone.localRotation = Quaternion.Euler(0f, localTurretYaw, 0f);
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

        private void TryPlayMappedAnimation(string logicalState)
        {
            if (_legacyAnimation == null || _spec?.Animations == null) return;
            if (!_spec.Animations.TryGetValue(logicalState, out var binding) || string.IsNullOrWhiteSpace(binding.Clip))
            {
                return;
            }

            var state = _legacyAnimation[binding.Clip];
            if (state != null)
            {
                state.wrapMode = binding.Loop ? WrapMode.Loop : WrapMode.Once;
                _legacyAnimation.CrossFade(binding.Clip, 0.12f);
            }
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
