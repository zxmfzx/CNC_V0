using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.Simulation
{
    /// <summary>
    /// Baked O(1) lookup tables compiled from GlobalRulesSpec for damage-armor matrix,
    /// terrain surface hazards/cover/speed, directional armor, and elevation modifiers.
    /// </summary>
    public sealed class CombatRuleLookup
    {
        private readonly Dictionary<string, Dictionary<string, float>> _matrix;
        private readonly Dictionary<string, SurfaceRuleSpec> _surfaceRules;
        private readonly ElevationCombatRulesSpec _elevation;

        public CombatRuleLookup(GlobalRulesSpec rules)
        {
            rules ??= new GlobalRulesSpec();
            _matrix = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
            if (rules.DamageArmorMatrix != null)
            {
                foreach (var kvp in rules.DamageArmorMatrix)
                {
                    var inner = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                    if (kvp.Value != null)
                    {
                        foreach (var a in kvp.Value)
                        {
                            inner[a.Key] = a.Value;
                        }
                    }
                    _matrix[kvp.Key] = inner;
                }
            }

            _surfaceRules = new Dictionary<string, SurfaceRuleSpec>(StringComparer.OrdinalIgnoreCase);
            if (rules.SurfaceRules != null)
            {
                for (int i = 0; i < rules.SurfaceRules.Count; i++)
                {
                    var sr = rules.SurfaceRules[i];
                    if (sr != null && !string.IsNullOrEmpty(sr.SurfaceTag))
                    {
                        _surfaceRules[sr.SurfaceTag] = sr;
                    }
                }
            }

            _elevation = rules.ElevationRules ?? new ElevationCombatRulesSpec();
        }

        public float GetDamageMultiplier(string damageType, string armorType)
        {
            if (string.IsNullOrEmpty(damageType) || string.IsNullOrEmpty(armorType))
            {
                return 1f;
            }

            if (_matrix.TryGetValue(damageType, out var armorMap) &&
                armorMap.TryGetValue(armorType, out float mul))
            {
                return mul;
            }

            return 1f;
        }

        public SurfaceRuleSpec GetSurfaceRule(string surfaceTag)
        {
            if (!string.IsNullOrEmpty(surfaceTag) && _surfaceRules.TryGetValue(surfaceTag, out var rule))
            {
                return rule;
            }

            return _surfaceRules.TryGetValue("Default", out var def) ? def : new SurfaceRuleSpec();
        }

        public float ComputeTerrainHazardDamage(string surfaceTag, string armorType, float deltaTimeSec)
        {
            var rule = GetSurfaceRule(surfaceTag);
            if (rule.HazardDps <= 0f || deltaTimeSec <= 0f)
            {
                return 0f;
            }

            float mul = GetDamageMultiplier(rule.HazardDamageType, armorType);
            return rule.HazardDps * deltaTimeSec * mul;
        }

        public float GetElevationDamageMultiplier(float attackerHeight, float targetHeight)
        {
            float diff = attackerHeight - targetHeight;
            if (diff >= _elevation.ElevationThresholdMeters) return _elevation.HighGroundDamageMul;
            if (diff <= -_elevation.ElevationThresholdMeters) return _elevation.LowToHighDamageMul;
            return 1f;
        }

        public static float GetDirectionalArmorMultiplier(Float3 targetForward, Float3 incomingHitDirection, DirectionalArmorSpec spec)
        {
            if (spec == null) return 1f;
            // incomingHitDirection points from attacker -> target; negate to get vector toward attacker.
            var toAttacker = new Float3(-incomingHitDirection.X, 0f, -incomingHitDirection.Z).Normalized();
            var fwd = new Float3(targetForward.X, 0f, targetForward.Z).Normalized();
            float dot = Float3.Dot(fwd, toAttacker);
            if (dot >= 0.5f) return spec.FrontMul;
            if (dot <= -0.5f) return spec.RearMul;
            return spec.SideMul;
        }
    }
}
