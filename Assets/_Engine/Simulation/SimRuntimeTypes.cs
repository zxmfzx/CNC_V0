using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.Simulation
{
    public enum SimEventKind
    {
        EntitySpawned = 0,
        EntityDestroyed = 1,
        WeaponFired = 2,
        ProjectileImpacted = 3,
        UrgentAlert = 4
    }

    public readonly struct SimEvent
    {
        public readonly SimEventKind Kind;
        public readonly long WorldTick;
        public readonly int SeatId;
        public readonly int SourceEntityId;
        public readonly int TargetEntityId;
        public readonly string TagOrAssetId;
        public readonly Float3 Position;
        public readonly Float3 SecondaryPosition;

        public SimEvent(
            SimEventKind kind,
            long worldTick,
            int seatId,
            int sourceEntityId,
            int targetEntityId,
            string tagOrAssetId,
            Float3 position,
            Float3 secondaryPosition = default)
        {
            Kind = kind;
            WorldTick = worldTick;
            SeatId = seatId;
            SourceEntityId = sourceEntityId;
            TargetEntityId = targetEntityId;
            TagOrAssetId = tagOrAssetId ?? string.Empty;
            Position = position;
            SecondaryPosition = secondaryPosition;
        }
    }

    public sealed class ProductionQueueItem
    {
        public string DefId { get; }
        public float RemainingSec { get; set; }
        public float TotalSec { get; }

        public ProductionQueueItem(string defId, float buildTimeSec)
        {
            DefId = defId;
            TotalSec = buildTimeSec > 0.05f ? buildTimeSec : 0.05f;
            RemainingSec = TotalSec;
        }
    }

    public sealed class SimEntity
    {
        public int EntityId { get; }
        public DefHandle<EntitySpec> Handle { get; }
        public EntitySpec Spec { get; }
        public int OwnerSeatId { get; }
        public bool IsStructure { get; }

        public Float3 PrevPosition { get; set; }
        public Float3 Position { get; set; }
        public Float3 Velocity { get; set; }
        public float PrevYawDeg { get; set; }
        public float YawDeg { get; set; }

        public float Hp { get; set; }
        public float MaxHp { get; }
        public bool IsAlive => Hp > 0f;
        public float LastDamagedSec { get; set; } = -999f;

        public int TargetEntityId { get; set; } = -1;
        public bool AttackMoveActive { get; set; }
        public Float3 AttackMoveDestination { get; set; }
        public TacticalReflexStance ReflexStance { get; set; } = TacticalReflexStance.Default;

        public List<Float3> Waypoints { get; } = new List<Float3>();
        public int WaypointIndex { get; set; }
        public float[] WeaponCooldowns { get; }
        public Queue<ProductionQueueItem> ProductionQueue { get; } = new Queue<ProductionQueueItem>();

        public SimEntity(int entityId, DefHandle<EntitySpec> handle, EntitySpec spec, int ownerSeatId, Float3 startPos, float yawDeg)
        {
            EntityId = entityId;
            Handle = handle;
            Spec = spec;
            OwnerSeatId = ownerSeatId;
            IsStructure = string.Equals(spec.Category, "Structure", System.StringComparison.OrdinalIgnoreCase);
            Position = startPos;
            PrevPosition = startPos;
            YawDeg = yawDeg;
            PrevYawDeg = yawDeg;
            MaxHp = spec.MaxHp > 0f ? spec.MaxHp : 100f;
            Hp = MaxHp;
            int wCount = spec.WeaponIds?.Count ?? 0;
            WeaponCooldowns = new float[wCount];
        }

        public SimEntitySnapshot ToSnapshot(float currentTimeSec)
        {
            return new SimEntitySnapshot
            {
                EntityId = EntityId,
                DefId = Spec.Id,
                OwnerSeatId = OwnerSeatId,
                Category = Spec.Category,
                IsStructure = IsStructure,
                Position = Position,
                Hp = Hp,
                MaxHp = MaxHp,
                IsUnderAttack = (currentTimeSec - LastDamagedSec) <= 3.0f
            };
        }
    }

    /// <summary>
    /// Unified ballistic projectile used for tank shells, artillery, guided missiles,
    /// AND falling aircraft/turret wrecks spawned via EntitySpec.SpawnOnDeath (with friendlyFireMul).
    /// </summary>
    public sealed class SimProjectile
    {
        public int ProjectileId { get; }
        public int OwnerSeatId { get; }
        public int SourceEntityId { get; }
        public WeaponSpec Weapon { get; }
        public string VisualModelId { get; }
        public Float3 PrevPosition { get; set; }
        public Float3 Position { get; set; }
        public Float3 Velocity { get; set; }
        public int TargetEntityId { get; }
        public float AgeSec { get; set; }
        public float MaxLifetimeSec { get; }
        public bool IsActive { get; set; } = true;

        public SimProjectile(
            int projectileId,
            int ownerSeatId,
            int sourceEntityId,
            WeaponSpec weapon,
            string visualModelId,
            Float3 startPos,
            Float3 initialVelocity,
            int targetEntityId = -1,
            float maxLifetimeSec = 12f)
        {
            ProjectileId = projectileId;
            OwnerSeatId = ownerSeatId;
            SourceEntityId = sourceEntityId;
            Weapon = weapon;
            VisualModelId = visualModelId ?? string.Empty;
            Position = startPos;
            PrevPosition = startPos;
            Velocity = initialVelocity;
            TargetEntityId = targetEntityId;
            MaxLifetimeSec = maxLifetimeSec;
        }
    }

    public sealed class DynamicSurfaceZone
    {
        public string SurfaceTag { get; }
        public Float2 CenterXZ { get; }
        public float RadiusMeters { get; }
        public float RemainingSec { get; set; }

        public DynamicSurfaceZone(string surfaceTag, Float2 centerXZ, float radiusMeters, float durationSec)
        {
            SurfaceTag = surfaceTag;
            CenterXZ = centerXZ;
            RadiusMeters = radiusMeters;
            RemainingSec = durationSec;
        }
    }
}
