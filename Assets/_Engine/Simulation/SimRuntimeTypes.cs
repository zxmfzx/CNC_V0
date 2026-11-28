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
        UrgentAlert = 4,
        EntityCrushed = 5,
        EntityDeployed = 6,
        StructureSold = 7,
        StructurePowerToggled = 8,
        StructureRepairToggled = 9,
        EnvObstacleDestroyed = 10,
        BridgeDestroyed = 11,
        BridgeRepaired = 12
    }

    public enum PrimaryBuildingCategory
    {
        None = 0,
        MainBase = 1,
        InfantryFactory = 2,
        VehicleFactory = 3,
        AircraftFactory = 4,
        NavalFactory = 5
    }

    public enum HarvesterCycleState
    {
        None = 0,
        MovingToOre = 1,
        Harvesting = 2,
        ReturningToRefinery = 3,
        Unloading = 4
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

    public sealed class SimOrePatch
    {
        public int PatchIndex { get; }
        public int VeinIndex { get; }
        public bool IsGem { get; }
        public int VariantIndex { get; }
        public Float3 Position { get; }
        public float YawDeg { get; }
        public Float3 VisualScale { get; }
        public float MaxAmount { get; }
        public float Amount { get; set; }
        public bool IsRegisteredBlocking { get; set; }
        public float SuppressRegrowUntilSec { get; set; }

        public bool IsActive => Amount > 0.5f;
        public float StageRatio => MaxAmount > 0.01f
            ? System.Math.Max(0f, System.Math.Min(1f, Amount / MaxAmount))
            : 0f;
        public float CollisionRadius => 0.55f + 0.45f * StageRatio;

        public SimOrePatch(
            int patchIndex,
            int veinIndex,
            bool isGem,
            int variantIndex,
            Float3 position,
            float yawDeg,
            Float3 visualScale,
            float maxAmount,
            float initialAmount)
        {
            PatchIndex = patchIndex;
            VeinIndex = veinIndex;
            IsGem = isGem;
            VariantIndex = variantIndex;
            Position = position;
            YawDeg = yawDeg;
            VisualScale = visualScale;
            MaxAmount = maxAmount > 1f ? maxAmount : 1f;
            Amount = initialAmount > 0f ? initialAmount : 0f;
        }
    }

    public sealed class SimResourceNode
    {
        private float _fallbackRemainingValue;
        internal readonly List<SimOrePatch> Patches = new List<SimOrePatch>(192);
        internal System.Action<SimOrePatch> OnPatchAmountChanged;

        public string NodeId { get; }
        public Float3 Position { get; }
        public float InitialValue { get; }
        public float MaxSpreadRadiusMeters { get; internal set; } = 10.5f;
        public bool IsGemVein { get; }

        public float RemainingValue
        {
            get
            {
                if (Patches.Count == 0) return _fallbackRemainingValue;
                float sum = 0f;
                for (int i = 0; i < Patches.Count; i++)
                {
                    if (Patches[i].Amount > 0f) sum += Patches[i].Amount;
                }
                return sum;
            }
            set
            {
                float target = System.Math.Max(0f, value);
                if (Patches.Count == 0)
                {
                    _fallbackRemainingValue = target;
                    return;
                }

                float cur = RemainingValue;
                if (cur > 0.001f)
                {
                    float scale = target / cur;
                    for (int i = 0; i < Patches.Count; i++)
                    {
                        Patches[i].Amount *= scale;
                        OnPatchAmountChanged?.Invoke(Patches[i]);
                    }
                }
                else if (target > 0.001f)
                {
                    float per = target / Patches.Count;
                    for (int i = 0; i < Patches.Count; i++)
                    {
                        Patches[i].Amount = per;
                        OnPatchAmountChanged?.Invoke(Patches[i]);
                    }
                }
            }
        }

        public int ActivePatchCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Patches.Count; i++)
                {
                    if (Patches[i].IsActive) count++;
                }
                return count;
            }
        }

        public float RemainingRatio => InitialValue > 0.001f
            ? System.Math.Max(0f, System.Math.Min(1f, RemainingValue / InitialValue))
            : 0f;

        public SimResourceNode(string nodeId, Float3 position, float initialValue = 15000f, bool isGemVein = false)
        {
            NodeId = nodeId ?? string.Empty;
            Position = position;
            InitialValue = initialValue > 1f ? initialValue : 1f;
            _fallbackRemainingValue = InitialValue;
            IsGemVein = isGemVein;
        }
    }

    public sealed class ProductionQueueItem
    {
        public string DefId { get; }
        public float RemainingSec { get; set; }
        public float TotalSec { get; }
        public int PaidCost { get; }

        public ProductionQueueItem(string defId, float buildTimeSec, int paidCost = 0)
        {
            DefId = defId;
            TotalSec = buildTimeSec > 0.05f ? buildTimeSec : 0.05f;
            RemainingSec = TotalSec;
            PaidCost = paidCost;
        }
    }

    public sealed class StructureBuildSlot
    {
        public string DefId { get; }
        public float TotalSec { get; }
        public float RemainingSec { get; set; }
        public int PaidCost { get; }
        public bool IsReady => RemainingSec <= 0f;
        public float Progress => IsReady
            ? 1f
            : (TotalSec > 0.001f ? System.Math.Max(0f, System.Math.Min(1f, 1f - RemainingSec / TotalSec)) : 1f);

        public StructureBuildSlot(string defId, float buildTimeSec, int paidCost)
        {
            DefId = defId;
            TotalSec = buildTimeSec > 0.05f ? buildTimeSec : 0.05f;
            RemainingSec = TotalSec;
            PaidCost = paidCost;
        }
    }

    public readonly struct StructureBuildSlotView
    {
        public readonly bool HasActive;
        public readonly string DefId;
        public readonly float Progress;
        public readonly float RemainingSec;
        public readonly float TotalSec;
        public readonly bool IsReady;

        public StructureBuildSlotView(bool hasActive, string defId, float progress, float remainingSec, float totalSec, bool isReady)
        {
            HasActive = hasActive;
            DefId = defId ?? string.Empty;
            Progress = progress;
            RemainingSec = remainingSec;
            TotalSec = totalSec;
            IsReady = isReady;
        }
    }

    public sealed class SimEntity
    {
        public int EntityId { get; }
        public int CreatedOrder { get; set; }
        public DefHandle<EntitySpec> Handle { get; set; }
        public EntitySpec Spec { get; set; }
        public int OwnerSeatId { get; }
        public bool IsStructure { get; }

        public Float3 PrevPosition { get; set; }
        public Float3 Position { get; set; }
        public Float3 Velocity { get; set; }
        public float PrevYawDeg { get; set; }
        public float YawDeg { get; set; }
        public float PrevTurretYawDeg { get; set; }
        public float TurretYawDeg { get; set; }
        public float LastFiredSec { get; set; } = -999f;

        public float Hp { get; set; }
        public float MaxHp { get; set; }
        public bool IsAlive => Hp > 0f;
        public float LastDamagedSec { get; set; } = -999f;

        // Structure operations (X power toggle, C repair toggle)
        public bool IsPowerDisabled { get; set; }
        public bool IsRepairing { get; set; }
        public float RepairCostRemainder { get; set; }

        public int TargetEntityId { get; set; } = -1;
        public bool ForceAttackActive { get; set; }
        public bool ForceAttackGroundActive { get; set; }
        public bool ForceAttackClearingOre { get; set; }
        public Float3 ForceAttackGroundPosition { get; set; }
        public Float3 ForceAttackOriginPosition { get; set; }
        public bool AttackMoveActive { get; set; }
        public Float3 AttackMoveDestination { get; set; }
        public TacticalReflexStance ReflexStance { get; set; } = TacticalReflexStance.Default;

        // Harvester runtime fields
        public HarvesterCycleState HarvesterState { get; set; } = HarvesterCycleState.None;
        public float CarriedResources { get; set; }
        public float UnloadFundsRemainder { get; set; }
        public int AssignedOreNodeIndex { get; set; } = -1;
        public float HarvesterRepathCooldownSec { get; set; }

        // Timed Deploy / Transform transition state (e.g. MCV <-> ConYard, Giga-Fortress Sea <-> Head)
        public string TransformTargetDefId { get; set; }
        public string TransformModelId { get; set; }
        public float TransformElapsedSec { get; set; }
        public float TransformDurationSec { get; set; }
        public bool TransformReverse { get; set; }
        public bool IsTransforming => !string.IsNullOrEmpty(TransformTargetDefId);

        // Pending remote Deploy/Unpack order (MCV / Nano-Core auto-driving to chosen placement spot & 4-way yaw)
        public bool PendingDeployActive { get; set; }
        public Float3 PendingDeployTargetPos { get; set; }
        public float PendingDeployYawDeg { get; set; }

        // Factory roll-out state: newly produced unit rolls out from inside parent bay ignoring parent footprint until clear
        public int ExitingFactoryEntityId { get; set; }
        public float DoorOpenRemainingSec { get; set; }
        public bool IsFactoryDoorOpen => DoorOpenRemainingSec > 0.01f;

        public List<Float3> Waypoints { get; } = new List<Float3>();
        public int WaypointIndex { get; set; }
        public int ActiveFlowFieldId { get; set; }
        public Float3 FlowGoalPosition { get; set; }
        public int MoveGroupId { get; set; }
        public float GroupArrivalRadius { get; set; }
        public bool IsMoveSettled { get; set; }
        public float BlockedNearGoalTimerSec { get; set; }
        public float LateralLaneRatio { get; set; }
        public bool HasActiveNavigation => WaypointIndex < Waypoints.Count || ActiveFlowFieldId > 0;
        public float[] WeaponCooldowns { get; set; }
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
            TurretYawDeg = yawDeg;
            PrevTurretYawDeg = yawDeg;
            MaxHp = spec.MaxHp > 0f ? spec.MaxHp : 100f;
            Hp = MaxHp;
            int wCount = spec.WeaponIds?.Count ?? 0;
            WeaponCooldowns = new float[wCount];
            if (spec.Harvester != null)
            {
                HarvesterState = HarvesterCycleState.MovingToOre;
            }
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
                IsStealth = Spec.IsStealth,
                Position = Position,
                Hp = Hp,
                MaxHp = MaxHp,
                IsUnderAttack = (currentTimeSec - LastDamagedSec) <= 3.0f
            };
        }
    }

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

    public sealed class SimEnvObstacle
    {
        public int ObstacleId { get; }
        public string PoolId { get; }
        public Cnc.MapData.EnvPropLayerTier Tier { get; }
        public Float3 Position { get; }
        public float YawDeg { get; }
        public float Scale { get; }
        public float FootprintRadiusMeters { get; }
        public float MaxHp { get; }
        public float Hp { get; set; }
        public int CrushableLevel { get; }
        public string StumpModelId { get; }
        public bool IsRegisteredBlocking { get; set; }
        public Float3 LastHitDirection { get; set; }

        public bool IsAlive => Hp > 0.01f;

        public SimEnvObstacle(
            int obstacleId,
            string poolId,
            Cnc.MapData.EnvPropLayerTier tier,
            Float3 position,
            float yawDeg,
            float scale,
            float footprintRadiusMeters,
            float maxHp,
            int crushableLevel,
            string stumpModelId)
        {
            ObstacleId = obstacleId;
            PoolId = poolId ?? string.Empty;
            Tier = tier;
            Position = position;
            YawDeg = yawDeg;
            Scale = scale;
            FootprintRadiusMeters = footprintRadiusMeters > 0.25f ? footprintRadiusMeters : 1.25f;
            MaxHp = maxHp > 1f ? maxHp : 150f;
            Hp = MaxHp;
            CrushableLevel = crushableLevel;
            StumpModelId = stumpModelId ?? string.Empty;
        }
    }

    public sealed class SimBridgeSegment
    {
        public int BridgeId { get; }
        public int CausewayIndex { get; }
        public Float3 Center { get; }
        public Float2 DirectionXZ { get; }
        public float HalfLengthMeters { get; }
        public float HalfWidthMeters { get; }
        public float WidthScale { get; }
        public float LengthScale { get; }
        public float MaxHp { get; }
        public float Hp { get; set; }
        public bool IsDestroyed { get; set; }
        public int RepairCost { get; }

        public SimBridgeSegment(
            int bridgeId,
            int causewayIndex,
            Float3 center,
            Float2 directionXZ,
            float halfLengthMeters,
            float halfWidthMeters,
            float widthScale,
            float lengthScale,
            float maxHp = 850f,
            int repairCost = 200)
        {
            BridgeId = bridgeId;
            CausewayIndex = causewayIndex;
            Center = center;
            DirectionXZ = directionXZ;
            HalfLengthMeters = halfLengthMeters;
            HalfWidthMeters = halfWidthMeters;
            WidthScale = widthScale;
            LengthScale = lengthScale;
            MaxHp = maxHp;
            Hp = maxHp;
            RepairCost = repairCost;
        }

        public bool ContainsXZ(float wx, float wz, float extraMargin = 0f)
        {
            float dx = wx - Center.X;
            float dz = wz - Center.Z;
            float along = dx * DirectionXZ.X + dz * DirectionXZ.Y;
            float perp = -dx * DirectionXZ.Y + dz * DirectionXZ.X;
            return System.Math.Abs(along) <= HalfLengthMeters + extraMargin &&
                   System.Math.Abs(perp) <= HalfWidthMeters + extraMargin;
        }
    }
}
