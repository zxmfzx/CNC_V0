using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.Simulation
{
    internal sealed class CombatBallisticsSystem
    {
        private const float GravityMetersPerSecSq = 9.81f;
        private readonly SimulationWorld _world;

        public CombatBallisticsSystem(SimulationWorld world)
        {
            _world = world;
        }

        public void TickWeapons(float dt, List<SimEntity> entities, SpatialHashGrid spatialHash, List<SimEntity> scratch)
        {
            var db = _world.Database;
            bool useStaggeredScan = entities.Count > 160;
            int tickBucket = (int)(_world.WorldTick & 3L);

            for (int i = 0; i < entities.Count; i++)
            {
                var attacker = entities[i];
                if (!attacker.IsAlive || attacker.WeaponCooldowns.Length == 0) continue;

                for (int w = 0; w < attacker.WeaponCooldowns.Length; w++)
                {
                    if (attacker.WeaponCooldowns[w] > 0f)
                    {
                        attacker.WeaponCooldowns[w] = Math.Max(0f, attacker.WeaponCooldowns[w] - dt);
                    }
                }

                // Offline defensive turrets or transforming units cannot aim or fire!
                if ((attacker.IsStructure && attacker.IsPowerDisabled) || attacker.IsTransforming) continue;

                int wCount = Math.Min(attacker.WeaponCooldowns.Length, attacker.Spec.WeaponIds?.Count ?? 0);
                if (wCount == 0) continue;

                // Stagger idle auto-target spatial scans across 4 tick buckets in large battles (zero impact on explicit targets or reload timing!)
                bool allowSpatialAutoScan = !useStaggeredScan ||
                    attacker.TargetEntityId > 0 ||
                    attacker.ForceAttackGroundActive ||
                    (i & 3) == tickBucket;
                if (!allowSpatialAutoScan) continue;

                bool aimedTurret = false;
                bool isMoving = attacker.Velocity.LengthSquared > 0.04f;

                for (int w = 0; w < wCount; w++)
                {
                    if (!db.Weapons.TryGetById(attacker.Spec.WeaponIds[w], out var wpn)) continue;

                    SimEntity target = ResolveTargetSpatial(attacker, wpn, spatialHash, scratch);
                    bool firingAtGround = false;
                    Float3 aimTargetPos = default;

                    if (target != null)
                    {
                        aimTargetPos = new Float3(target.Position.X, target.Position.Y + 1.0f, target.Position.Z);
                    }
                    else if (attacker.ForceAttackGroundActive)
                    {
                        if (attacker.ForceAttackClearingOre &&
                            _world.FindNearestActiveOrePatch(attacker.ForceAttackGroundPosition, 1.3f) == null)
                        {
                            var nextOre = _world.FindNearestActiveOrePatch(attacker.ForceAttackOriginPosition, 3.8f);
                            if (nextOre != null)
                            {
                                attacker.ForceAttackGroundPosition = nextOre.Position;
                            }
                            else
                            {
                                attacker.ForceAttackGroundActive = false;
                                attacker.ForceAttackActive = false;
                                attacker.ForceAttackClearingOre = false;
                            }
                        }

                        if (attacker.ForceAttackGroundActive)
                        {
                            float dGround = SimulationWorld.DistanceXZ(attacker.Position, attacker.ForceAttackGroundPosition);
                            if (dGround <= wpn.MaxRangeMeters && dGround >= wpn.MinRangeMeters)
                            {
                                firingAtGround = true;
                                aimTargetPos = attacker.ForceAttackGroundPosition;
                            }
                        }
                    }

                    if (!aimedTurret && (target != null || firingAtGround))
                    {
                        if (attacker.ForceAttackActive && attacker.Waypoints.Count > 0)
                        {
                            float haltMargin = attacker.ForceAttackClearingOre ? 5.0f : 1.5f;
                            float haltRange = Math.Max(wpn.MinRangeMeters + 1.0f, wpn.MaxRangeMeters - haltMargin);
                            if (SimulationWorld.DistanceXZ(attacker.Position, aimTargetPos) <= haltRange)
                            {
                                attacker.Waypoints.Clear();
                                attacker.WaypointIndex = 0;
                            }
                        }
                        float dx = aimTargetPos.X - attacker.Position.X;
                        float dz = aimTargetPos.Z - attacker.Position.Z;
                        attacker.TurretYawDeg = (float)(Math.Atan2(dx, dz) * (180.0 / Math.PI));
                        aimedTurret = true;
                    }

                    if (target == null && !firingAtGround) continue;
                    if (attacker.WeaponCooldowns[w] > 0f) continue;
                    if (isMoving && !wpn.CanFireWhileMoving) continue;

                    attacker.WeaponCooldowns[w] = Math.Max(0.1f, wpn.ReloadSec);
                    attacker.LastFiredSec = _world.MatchTimeSec;
                    if (target != null)
                    {
                        FireWeapon(attacker, target, wpn);
                    }
                    else
                    {
                        FireWeaponAtPoint(attacker, aimTargetPos, wpn);
                    }
                }

                if (!aimedTurret)
                {
                    attacker.TurretYawDeg = attacker.YawDeg;
                }
            }
        }

        public void TickProjectiles(float dt, List<SimProjectile> projectiles, SpatialHashGrid spatialHash, List<SimEntity> scratch)
        {
            var map = _world.Map;

            for (int i = projectiles.Count - 1; i >= 0; i--)
            {
                var p = projectiles[i];
                if (!p.IsActive)
                {
                    int lastIdx = projectiles.Count - 1;
                    projectiles[i] = projectiles[lastIdx];
                    projectiles.RemoveAt(lastIdx);
                    continue;
                }

                p.PrevPosition = p.Position;
                p.AgeSec += dt;

                float g = GravityMetersPerSecSq * Math.Max(0f, p.Weapon.GravityMul);
                p.Velocity = new Float3(p.Velocity.X, p.Velocity.Y - g * dt, p.Velocity.Z);
                p.Position = new Float3(
                    p.Position.X + p.Velocity.X * dt,
                    p.Position.Y + p.Velocity.Y * dt,
                    p.Position.Z + p.Velocity.Z * dt);

                bool hit = false;
                SimEntity directTarget = null;

                if (p.TargetEntityId > 0 && _world.TryGetEntity(p.TargetEntityId, out var tgt) && tgt.IsAlive)
                {
                    float hitR = Math.Max(1.5f, tgt.Spec.FootprintRadiusMeters + 0.5f);
                    if ((p.Position - new Float3(tgt.Position.X, tgt.Position.Y + 1.0f, tgt.Position.Z)).Length <= hitR)
                    {
                        hit = true;
                        directTarget = tgt;
                    }
                }

                float groundY = map.Terrain.SampleHeight(p.Position.X, p.Position.Z);
                float waterY = map.Terrain.SampleWaterLevel(p.Position.X, p.Position.Z);
                float impactSurfaceY = float.IsNegativeInfinity(waterY) ? groundY : Math.Max(groundY, waterY);

                if (!hit && p.TargetEntityId <= 0 && p.Position.Y <= groundY + 1.0f &&
                    _world.FindNearestActiveOrePatch(p.Position, 0.75f) != null)
                {
                    p.Position = new Float3(p.Position.X, Math.Max(groundY, p.Position.Y), p.Position.Z);
                    hit = true;
                }

                if (!hit && (p.Position.Y <= impactSurfaceY || p.AgeSec >= p.MaxLifetimeSec))
                {
                    p.Position = new Float3(p.Position.X, impactSurfaceY, p.Position.Z);
                    hit = true;
                }

                if (hit)
                {
                    p.IsActive = false;
                    ApplyWeaponImpact(p.OwnerSeatId, p.SourceEntityId, p.Weapon, p.Position, p.Velocity.Normalized(), directTarget, spatialHash, scratch);
                    int lastIdx = projectiles.Count - 1;
                    projectiles[i] = projectiles[lastIdx];
                    projectiles.RemoveAt(lastIdx);
                }
            }
        }

        public void ApplyWeaponImpact(
            int ownerSeatId,
            int sourceEntityId,
            WeaponSpec wpn,
            Float3 impactPos,
            Float3 hitDir,
            SimEntity directTarget,
            SpatialHashGrid spatialHash,
            List<SimEntity> scratch)
        {
            _world.EmitEvent(new SimEvent(SimEventKind.ProjectileImpacted, _world.WorldTick, ownerSeatId,
                sourceEntityId, directTarget?.EntityId ?? -1, wpn.ImpactFxId ?? wpn.Id, impactPos));

            if (!string.IsNullOrEmpty(wpn.ImpactFxId) && _world.Database.Fx.TryGetById(wpn.ImpactFxId, out var fxSpec) &&
                !string.IsNullOrEmpty(fxSpec.TemporarySurfaceTag) && fxSpec.TemporarySurfaceDurationSec > 0f)
            {
                _world.AddDynamicSurfaceZone(fxSpec.TemporarySurfaceTag, new Float2(impactPos.X, impactPos.Z),
                    Math.Max(2f, fxSpec.TemporarySurfaceRadiusMeters), fxSpec.TemporarySurfaceDurationSec);
            }

            float attackerHeight = _world.TryGetEntity(sourceEntityId, out var src) ? src.Position.Y : impactPos.Y;
            bool isExplicitForceAttack = src != null && src.ForceAttackActive;

            if (wpn.SplashRadiusMeters > 0.05f || directTarget == null)
            {
                float envRadius = Math.Max(2.2f, wpn.SplashRadiusMeters);
                _world.DamageOreAt(impactPos, Math.Max(1.8f, wpn.SplashRadiusMeters), wpn.Damage);
                _world.DamageEnvObstaclesAt(impactPos, envRadius, wpn.Damage, hitDir, sourceEntityId, ownerSeatId);
                _world.DamageBridgesAt(impactPos, envRadius, wpn.Damage, sourceEntityId, ownerSeatId);
            }

            if (wpn.SplashRadiusMeters > 0.05f)
            {
                float r = wpn.SplashRadiusMeters;
                spatialHash.QueryCircleXZ(impactPos, r + 5f, scratch);
                for (int i = 0; i < scratch.Count; i++)
                {
                    var victim = scratch[i];
                    if (!victim.IsAlive) continue;
                    bool isFriendly = victim.OwnerSeatId == ownerSeatId;
                    float ffMul = isFriendly
                        ? (wpn.FriendlyFireMul > 0f ? wpn.FriendlyFireMul : (isExplicitForceAttack && victim.EntityId != sourceEntityId ? 1f : 0f))
                        : 1f;
                    if (ffMul <= 0f) continue;

                    float dist = SimulationWorld.DistanceXZ(impactPos, victim.Position);
                    if (dist > r + victim.Spec.FootprintRadiusMeters) continue;

                    float falloff = Math.Max(0.25f, 1f - dist / Math.Max(0.5f, r + victim.Spec.FootprintRadiusMeters));
                    ApplyDamageToEntity(victim, wpn, attackerHeight, hitDir, falloff * ffMul);
                }
            }
            else if (directTarget != null && directTarget.IsAlive)
            {
                bool isFriendly = directTarget.OwnerSeatId == ownerSeatId;
                float ffMul = isFriendly
                    ? (wpn.FriendlyFireMul > 0f ? wpn.FriendlyFireMul : (isExplicitForceAttack ? 1f : 0f))
                    : 1f;
                if (ffMul > 0f)
                {
                    ApplyDamageToEntity(directTarget, wpn, attackerHeight, hitDir, ffMul);
                }
            }
        }

        private SimEntity ResolveTargetSpatial(SimEntity attacker, WeaponSpec wpn, SpatialHashGrid spatialHash, List<SimEntity> scratch)
        {
            var elevRules = _world.Database.GlobalRules?.ElevationRules;
            float baseMaxRange = wpn.MaxRangeMeters;
            float highBonus = Math.Max(0f, elevRules?.HighGroundRangeBonusMeters ?? 0f);
            float elevThreshold = Math.Max(0.5f, elevRules?.ElevationThresholdMeters ?? 3.0f);
            float searchRadius = baseMaxRange + highBonus;

            // Explicit target MUST still obey fog-of-war, stealth detection, domain, and [MinRange, effRange]!
            if (attacker.TargetEntityId > 0)
            {
                if (!_world.TryGetEntity(attacker.TargetEntityId, out var explicitTarget) || !explicitTarget.IsAlive)
                {
                    attacker.TargetEntityId = -1;
                }
                else
                {
                    bool allowedFriendlyForce = attacker.ForceAttackActive && explicitTarget.OwnerSeatId == attacker.OwnerSeatId && explicitTarget.EntityId != attacker.EntityId;
                    bool visibleEnemy = _world.IsEntityTargetableBySeat(attacker.OwnerSeatId, explicitTarget);
                    if (!allowedFriendlyForce && !visibleEnemy)
                    {
                        attacker.TargetEntityId = -1;
                    }
                    else
                    {
                        float effRange = baseMaxRange + ((attacker.Position.Y - explicitTarget.Position.Y >= elevThreshold) ? highBonus : 0f);
                        float d = SimulationWorld.DistanceXZ(attacker.Position, explicitTarget.Position);
                        if (d <= effRange && d >= wpn.MinRangeMeters && CanWeaponTargetDomain(wpn, explicitTarget.Spec.Locomotor?.Domain))
                        {
                            return explicitTarget;
                        }
                    }
                }
            }

            spatialHash.QueryHostilesCircleXZ(attacker.OwnerSeatId, attacker.Position, searchRadius, scratch);
            SimEntity best = null;
            float bestDist = searchRadius;

            for (int i = 0; i < scratch.Count; i++)
            {
                var cand = scratch[i];
                if (!_world.IsEntityTargetableBySeat(attacker.OwnerSeatId, cand)) continue;
                if (!CanWeaponTargetDomain(wpn, cand.Spec.Locomotor?.Domain)) continue;

                float effRange = baseMaxRange + ((attacker.Position.Y - cand.Position.Y >= elevThreshold) ? highBonus : 0f);
                float d = SimulationWorld.DistanceXZ(attacker.Position, cand.Position);
                if (d <= effRange && d <= bestDist && d >= wpn.MinRangeMeters)
                {
                    bestDist = d;
                    best = cand;
                }
            }
            if (best != null)
            {
                attacker.TargetEntityId = best.EntityId;
            }
            return best;
        }

        private void FireWeapon(SimEntity attacker, SimEntity target, WeaponSpec wpn)
        {
            Float3 muzzle = new Float3(attacker.Position.X, attacker.Position.Y + 1.6f, attacker.Position.Z);
            Float3 aimPoint = new Float3(target.Position.X, target.Position.Y + 1.0f, target.Position.Z);

            _world.EmitEvent(new SimEvent(SimEventKind.WeaponFired, _world.WorldTick, attacker.OwnerSeatId,
                attacker.EntityId, target.EntityId, wpn.Id, muzzle, aimPoint));

            if (IsInstantDelivery(wpn))
            {
                ApplyWeaponImpact(attacker.OwnerSeatId, attacker.EntityId, wpn, aimPoint, (aimPoint - muzzle).Normalized(), target,
                    _world.SpatialHash, _world.QueryScratch);
                return;
            }

            SpawnArcProjectile(attacker.OwnerSeatId, attacker.EntityId, wpn, muzzle, aimPoint, target.EntityId);
        }

        private void FireWeaponAtPoint(SimEntity attacker, Float3 aimPoint, WeaponSpec wpn)
        {
            Float3 muzzle = new Float3(attacker.Position.X, attacker.Position.Y + 1.6f, attacker.Position.Z);
            float groundY = _world.Map.Terrain.SampleHeight(aimPoint.X, aimPoint.Z);
            float waterY = _world.Map.Terrain.SampleWaterLevel(aimPoint.X, aimPoint.Z);
            float targetY = float.IsNegativeInfinity(waterY) ? groundY : Math.Max(groundY, waterY);
            aimPoint = new Float3(aimPoint.X, targetY + 0.35f, aimPoint.Z);

            _world.EmitEvent(new SimEvent(SimEventKind.WeaponFired, _world.WorldTick, attacker.OwnerSeatId,
                attacker.EntityId, -1, wpn.Id, muzzle, aimPoint));

            if (IsInstantDelivery(wpn))
            {
                ApplyWeaponImpact(attacker.OwnerSeatId, attacker.EntityId, wpn, aimPoint, (aimPoint - muzzle).Normalized(), null,
                    _world.SpatialHash, _world.QueryScratch);
                return;
            }

            SpawnArcProjectile(attacker.OwnerSeatId, attacker.EntityId, wpn, muzzle, aimPoint, -1);
        }

        private void SpawnArcProjectile(int seatId, int sourceEntityId, WeaponSpec wpn, Float3 muzzle, Float3 aimPoint, int targetEntityId)
        {
            float dist = Math.Max(0.5f, (aimPoint - muzzle).Length);
            float flightTime = dist / wpn.ProjectileSpeed;
            float g = GravityMetersPerSecSq * Math.Max(0f, wpn.GravityMul);
            float vx = (aimPoint.X - muzzle.X) / flightTime;
            float vz = (aimPoint.Z - muzzle.Z) / flightTime;
            float vy = (aimPoint.Y - muzzle.Y + 0.5f * g * flightTime * flightTime) / flightTime;

            _world.AddInternalProjectile(seatId, sourceEntityId, wpn, string.Empty, muzzle, new Float3(vx, vy, vz), targetEntityId);
        }

        private void ApplyDamageToEntity(SimEntity victim, WeaponSpec wpn, float attackerHeight, Float3 hitDir, float extraMul)
        {
            float armorMul = _world.Rules.GetDamageMultiplier(wpn.DamageType, victim.Spec.ArmorType);
            float elevMul = _world.Rules.GetElevationDamageMultiplier(attackerHeight, victim.Position.Y);

            float rad = victim.YawDeg * (float)(Math.PI / 180.0);
            var victimFwd = new Float3((float)Math.Sin(rad), 0f, (float)Math.Cos(rad));
            float dirMul = CombatRuleLookup.GetDirectionalArmorMultiplier(victimFwd, hitDir, victim.Spec.DirectionalArmor);

            var surfaceRule = _world.Rules.GetSurfaceRule(_world.ResolveSurfaceTagAt(victim.Position));
            float coverMul = string.Equals(victim.Spec.Category, "Infantry", StringComparison.OrdinalIgnoreCase)
                ? surfaceRule.CoverDamageMul
                : 1f;

            float finalDamage = wpn.Damage * armorMul * elevMul * dirMul * coverMul * extraMul;
            if (finalDamage <= 0f) return;

            victim.Hp -= finalDamage;
            victim.LastDamagedSec = _world.MatchTimeSec;

            if (victim.IsStructure || victim.Spec.Harvester != null)
            {
                string alertTag = victim.IsStructure ? "BASE_UNDER_ATTACK" : "HARVESTER_UNDER_ATTACK";
                _world.EmitEvent(new SimEvent(SimEventKind.UrgentAlert, _world.WorldTick, victim.OwnerSeatId,
                    victim.EntityId, -1, alertTag, victim.Position));
            }
        }

        private static bool IsInstantDelivery(WeaponSpec wpn)
        {
            return string.Equals(wpn.DeliveryType, "Instant", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(wpn.DeliveryType, "Beam", StringComparison.OrdinalIgnoreCase) ||
                   wpn.ProjectileSpeed <= 0.1f;
        }

        private static bool CanWeaponTargetDomain(WeaponSpec wpn, string targetDomain)
        {
            if (wpn.TargetDomains == null || wpn.TargetDomains.Count == 0) return true;
            string dom = string.IsNullOrEmpty(targetDomain) ? "Land" : targetDomain;
            for (int i = 0; i < wpn.TargetDomains.Count; i++)
            {
                if (string.Equals(wpn.TargetDomains[i], dom, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
