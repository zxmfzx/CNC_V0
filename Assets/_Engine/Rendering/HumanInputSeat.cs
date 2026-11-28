using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cnc.Rendering
{
    /// <summary>
    /// Human player seat adapter powered by Unity.InputSystem &amp; external keybindings.json.
    /// Zero OnGUI calls: selection marquee &amp; world HP/status bars are rendered by Cnc.UI (UI Toolkit + GPU Instancing).
    /// Supports Z (Sell), X (Toggle Power), C (Toggle Repair) cursor tool modes.
    /// </summary>
    public sealed class HumanInputSeat : MonoBehaviour
    {
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private Camera _camera;
        private DisposableScope _scope;

        private SeatObservationSnapshot _cachedObservation;
        private readonly List<int> _selectedIds = new List<int>();
        private readonly HashSet<int> _selectedLookup = new HashSet<int>();
        private bool _isDragging;
        private Vector2 _dragStartScreen;
        private Vector2 _dragCurrentScreen;
        private int _cmdCounter;

        // Interactive Building Placement Ghost
        private string _activeBuildStructureId;
        private GameObject _placementGhost;
        private Material _ghostMaterial;
        private bool _ghostIsValid;
        private Float3 _ghostSnappedPos;

        // Z/X/C Structure Tool Mode
        private StructureToolMode _activeToolMode = StructureToolMode.None;
        private bool _attackMoveArmed;
        private int _escapeConsumedFrame = -1;
        private int _selectionRevision;
        private int _emptyGroundClickRevision;
        private int _lastSingleClickEntityId = -1;
        private float _lastSingleClickTime = -10f;
        private int _hoveredEntityId = -1;
        private string _activeStanceTag = "Default";
        private string _lastAckStatus = "就绪";
        private bool _lastAckIsError;

        // Cached external keybindings
        private Key _keySellMode = Key.Z;
        private Key _keyPowerMode = Key.X;
        private Key _keyRepairMode = Key.C;
        private Key _keyAttackMove = Key.A;
        private Key _keyStop = Key.S;
        private Key _keyDeploy = Key.F;
        private bool _toolInstantOnSelected;

        public IReadOnlyList<int> SelectedEntityIds => _selectedIds;
        public bool IsEntitySelected(int entityId) => _selectedLookup.Contains(entityId);
        public int HoveredEntityId => _hoveredEntityId;
        public int SelectionRevision => _selectionRevision;
        public int EmptyGroundClickRevision => _emptyGroundClickRevision;
        public string ActiveStanceTag => _activeStanceTag;
        public SeatObservationSnapshot CachedObservation => _cachedObservation;
        public string LastAckStatus => _lastAckStatus;
        public bool LastAckIsError => _lastAckIsError;
        public bool IsAttackMoveArmed => _attackMoveArmed;
        public string ActiveBuildStructureId => _activeBuildStructureId;
        public StructureToolMode ActiveToolMode => _activeToolMode;
        public bool IsBoxDragging => _isDragging && Vector2.Distance(_dragStartScreen, _dragCurrentScreen) > 8f;
        public Vector2 DragStartScreen => _dragStartScreen;
        public Vector2 DragCurrentScreen => _dragCurrentScreen;
        public bool WasEscapeConsumedThisFrame => _escapeConsumedFrame == Time.frameCount;

        public event Action<StructureToolMode> OnToolModeChanged;

        public void Bind(SimulationWorld world, IPlayerSeat seat, Camera cam, DisposableScope scope)
        {
            Unbind();
            _world = world;
            _seat = seat;
            _camera = cam;
            _scope = scope;

            RefreshKeybindings();
            RefreshObservationCache();

            if (_scope != null)
            {
                var shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find(CncShaderIds.ShaderFallbackError);
                _ghostMaterial = new Material(shader) { name = "CNC_BuildPlacementGhostMat" };
                _scope.Track(_ghostMaterial, UnityObjectReleaser.Release);
            }
        }

        public void Unbind()
        {
            CancelPlacementGhost(silent: true);
            SetToolMode(StructureToolMode.None, silent: true);
            _attackMoveArmed = false;
            _isDragging = false;
            _selectedIds.Clear();
            _selectedLookup.Clear();
            _cachedObservation = null;
            _ghostMaterial = null;
            _world = null;
            _seat = null;
            _camera = null;
            _scope = null;
        }

        public void RefreshKeybindings()
        {
            var kb = _world?.Database?.Keybindings;
            _keySellMode = ResolveKey(kb, "SellMode", Key.Z);
            _keyPowerMode = ResolveKey(kb, "TogglePowerMode", Key.X);
            _keyRepairMode = ResolveKey(kb, "RepairMode", Key.C);
            _keyAttackMove = ResolveKey(kb, "AttackMove", Key.A);
            _keyStop = ResolveKey(kb, "Stop", Key.S);
            _keyDeploy = ResolveKey(kb, "Deploy", Key.F);
            _toolInstantOnSelected = kb != null &&
                string.Equals(kb.ToolModeBehavior, "InstantOnSelected", StringComparison.OrdinalIgnoreCase);
        }

        private static Key ResolveKey(KeybindingsSpec kb, string action, Key fallback)
        {
            if (kb != null && CncInputReader.TryParseKey(kb.GetBinding(action, string.Empty), out var parsed))
            {
                return parsed;
            }
            return fallback;
        }

        public void SetToolMode(StructureToolMode mode, bool silent = false)
        {
            if (_activeToolMode == mode) return;
            if (mode != StructureToolMode.None)
            {
                CancelPlacementGhost(silent: true);
                _attackMoveArmed = false;
                _isDragging = false;
            }
            _activeToolMode = mode;
            OnToolModeChanged?.Invoke(mode);
            if (!silent)
            {
                string msg = mode switch
                {
                    StructureToolMode.Sell => "[Z 卖除模式] 左键点击己方建筑变卖返款（右键/Esc 退出）",
                    StructureToolMode.Power => "[X 断电模式] 左键点击己方耗电建筑切换停机/供电（右键/Esc 退出）",
                    StructureToolMode.Repair => "[C 修理模式] 左键点击己方受损建筑或断裂桥梁进行维修（右键/Esc 退出）",
                    _ => "已退出建筑工具模式"
                };
                SetStatus(msg, isError: false);
            }
        }

        public void ToggleToolMode(StructureToolMode mode)
        {
            if (_activeToolMode == mode)
            {
                SetToolMode(StructureToolMode.None);
                return;
            }

            if (_toolInstantOnSelected && TryApplyToolModeToSelectedStructures(mode))
            {
                return;
            }
            SetToolMode(mode);
        }

        private bool TryApplyToolModeToSelectedStructures(StructureToolMode mode)
        {
            if (_world == null || _seat == null || _selectedIds.Count == 0) return false;
            bool appliedAny = false;
            var copy = new List<int>(_selectedIds);
            for (int i = 0; i < copy.Count; i++)
            {
                if (_world.TryGetEntity(copy[i], out var ent) && ent.IsAlive && ent.OwnerSeatId == _seat.SeatId && ent.IsStructure)
                {
                    SubmitStructureToolOnEntity(mode, ent.EntityId);
                    appliedAny = true;
                }
            }
            return appliedAny;
        }

        public CommandAck SubmitStructureToolOnEntity(StructureToolMode mode, int entityId)
        {
            if (_seat == null || entityId <= 0 || mode == StructureToolMode.None) return null;
            SeatCommandKind kind = mode switch
            {
                StructureToolMode.Sell => SeatCommandKind.SellStructure,
                StructureToolMode.Power => SeatCommandKind.ToggleStructurePower,
                StructureToolMode.Repair => SeatCommandKind.ToggleStructureRepair,
                _ => SeatCommandKind.Stop
            };

            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = kind,
                TargetEntityId = entityId
            });

            if (ack.Code == CommandResultCode.Ok && mode == StructureToolMode.Sell)
            {
                RemoveEntityFromSelection(entityId);
            }

            SetStatus($"[{ack.Code}] {kind} #{entityId} -> {ack.Message}", ack.Code != CommandResultCode.Ok);
            RefreshObservationCache();
            return ack;
        }

        public void SelectSingleEntity(int entityId)
        {
            _selectedIds.Clear();
            _selectedLookup.Clear();
            if (entityId > 0)
            {
                _selectedIds.Add(entityId);
                _selectedLookup.Add(entityId);
            }
            _selectionRevision++;
        }

        public void RemoveEntityFromSelection(int entityId)
        {
            if (_selectedLookup.Remove(entityId))
            {
                _selectedIds.Remove(entityId);
                _selectionRevision++;
            }
        }

        public void FilterSelectionByDefId(string defId)
        {
            if (_world == null || string.IsNullOrEmpty(defId)) return;
            _selectedIds.Clear();
            var ents = _world.Entities;
            for (int i = 0; i < ents.Count; i++)
            {
                var e = ents[i];
                if (e.IsAlive && _selectedLookup.Contains(e.EntityId) &&
                    string.Equals(e.Spec.Id, defId, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedIds.Add(e.EntityId);
                }
            }
            _selectedLookup.Clear();
            for (int i = 0; i < _selectedIds.Count; i++) _selectedLookup.Add(_selectedIds[i]);
            _selectionRevision++;
        }

        public void RemoveDefIdFromSelection(string defId)
        {
            if (_world == null || string.IsNullOrEmpty(defId)) return;
            var ents = _world.Entities;
            for (int i = 0; i < ents.Count; i++)
            {
                var e = ents[i];
                if (e.IsAlive && _selectedLookup.Contains(e.EntityId) &&
                    string.Equals(e.Spec.Id, defId, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedLookup.Remove(e.EntityId);
                    _selectedIds.Remove(e.EntityId);
                }
            }
            _selectionRevision++;
        }

        public void SetReflexStanceForSelected(string stanceTag)
        {
            if (string.IsNullOrWhiteSpace(stanceTag)) return;
            _activeStanceTag = stanceTag;
            if (_selectedIds.Count == 0 || _seat == null)
            {
                SetStatus($"姿态 -> {stanceTag}（框选单位后生效）", isError: false);
                return;
            }
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = SeatCommandKind.SetReflexStance,
                EntityIds = new List<int>(_selectedIds),
                StanceTag = stanceTag
            });
            SetStatus($"[{ack.Code}] 姿态 {stanceTag} ({_selectedIds.Count} 单位)", ack.Code != CommandResultCode.Ok);
        }

        public void BeginBuildPlacement(string structureDefId)
        {
            if (string.IsNullOrEmpty(structureDefId)) return;
            SetToolMode(StructureToolMode.None, silent: true);
            _attackMoveArmed = false;
            _activeBuildStructureId = structureDefId;
            CancelGhostObjectOnly();
            SetStatus($"放置建筑：{structureDefId}（左键落地，右键/Esc 取消）", isError: false);
        }

        public void ArmAttackMove()
        {
            if (_selectedIds.Count == 0)
            {
                SetStatus("请先选择至少 1 个单位以执行攻击移动。", isError: true);
                return;
            }
            CancelPlacementGhost(silent: true);
            SetToolMode(StructureToolMode.None, silent: true);
            _attackMoveArmed = true;
            SetStatus("[攻击移动] 右键点击目标区域（Esc 取消）", isError: false);
        }

        public void IssueStop()
        {
            if (_selectedIds.Count == 0 || _seat == null) return;
            _attackMoveArmed = false;
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = SeatCommandKind.Stop,
                EntityIds = new List<int>(_selectedIds)
            });
            SetStatus($"[{ack.Code}] 停止 ({_selectedIds.Count} 单位)", ack.Code != CommandResultCode.Ok);
        }

        public void IssueMoveOrAttackMoveToWorld(Vector3 worldPos, bool attackMove)
        {
            if (_selectedIds.Count == 0 || _seat == null) return;
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = attackMove ? SeatCommandKind.AttackMove : SeatCommandKind.Move,
                EntityIds = new List<int>(_selectedIds),
                TargetPosition = new Float3(worldPos.x, worldPos.y, worldPos.z)
            });
            SetStatus($"[{ack.Code}] {(attackMove ? "攻击移动" : "移动")} -> ({worldPos.x:F0},{worldPos.z:F0})", ack.Code != CommandResultCode.Ok);
        }

        public void TriggerActiveAbility()
        {
            if (_selectedIds.Count == 0 || _seat == null)
            {
                SetStatus("请先选择一个单位或建筑。", isError: true);
                return;
            }
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = SeatCommandKind.UseAbility,
                EntityIds = new List<int>(_selectedIds)
            });
            SetStatus($"[{ack.Code}] {ack.Message}", ack.Code != CommandResultCode.Ok);
            if (ack.Code == CommandResultCode.Ok && _world != null)
            {
                var events = _world.LastTickEvents;
                for (int i = events.Count - 1; i >= 0; i--)
                {
                    if (events[i].Kind == SimEventKind.EntityDeployed && events[i].SeatId == _seat.SeatId)
                    {
                        SelectSingleEntity(events[i].SourceEntityId);
                        break;
                    }
                }
            }
            RefreshObservationCache();
        }

        public CommandAck SubmitProduce(string entityDefId)
        {
            if (_seat == null || string.IsNullOrEmpty(entityDefId)) return null;
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = SeatCommandKind.ProduceEntity,
                DefId = entityDefId
            });
            string disp = ResolveDefDisplayName(entityDefId);
            SetStatus(ack.Code == CommandResultCode.Ok ? $"开始建造：{disp}" : $"无法建造 {disp}：{ack.Message}", ack.Code != CommandResultCode.Ok);
            RefreshObservationCache();
            return ack;
        }

        public CommandAck SubmitCancelProduction(string entityDefId)
        {
            if (_seat == null || string.IsNullOrEmpty(entityDefId)) return null;
            if (string.Equals(_activeBuildStructureId, entityDefId, StringComparison.OrdinalIgnoreCase))
            {
                CancelPlacementGhost(silent: true);
            }
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = SeatCommandKind.CancelProduction,
                DefId = entityDefId
            });
            string disp = ResolveDefDisplayName(entityDefId);
            SetStatus(ack.Code == CommandResultCode.Ok ? $"已取消建造：{disp}" : $"取消失败：{ack.Message}", ack.Code != CommandResultCode.Ok);
            RefreshObservationCache();
            return ack;
        }

        public CommandAck SubmitSetPrimaryBuilding(int entityId)
        {
            if (_seat == null || entityId <= 0) return null;
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = SeatCommandKind.SetPrimaryBuilding,
                TargetEntityId = entityId
            });
            string entName = _world != null && _world.TryGetEntity(entityId, out var ent) && !string.IsNullOrEmpty(ent.Spec?.DisplayName)
                ? ent.Spec.DisplayName
                : $"#{entityId}";
            SetStatus(ack.Code == CommandResultCode.Ok ? $"已设为主要建筑：{entName}" : $"设置主建筑失败：{ack.Message}", ack.Code != CommandResultCode.Ok);
            return ack;
        }

        private string ResolveDefDisplayName(string defId)
        {
            if (_world?.Database?.Entities != null &&
                !string.IsNullOrEmpty(defId) &&
                _world.Database.Entities.TryGetById(defId, out var spec) &&
                !string.IsNullOrEmpty(spec.DisplayName))
            {
                return spec.DisplayName;
            }
            return defId ?? string.Empty;
        }

        public bool TrySetPrimaryFromSelection()
        {
            if (_world == null || _seat == null || _selectedIds.Count == 0) return false;
            var ents = _world.Entities;
            for (int s = 0; s < _selectedIds.Count; s++)
            {
                int id = _selectedIds[s];
                for (int i = 0; i < ents.Count; i++)
                {
                    var e = ents[i];
                    if (e.EntityId == id && e.IsAlive && e.OwnerSeatId == _seat.SeatId &&
                        SimulationWorld.CanBePrimaryBuilding(e.Spec))
                    {
                        var ack = SubmitSetPrimaryBuilding(e.EntityId);
                        return ack != null && ack.Code == CommandResultCode.Ok;
                    }
                }
            }
            return false;
        }

        private void SetStatus(string msg, bool isError)
        {
            _lastAckStatus = msg;
            _lastAckIsError = isError;
        }

        public void RefreshObservationCache()
        {
            if (_seat != null)
            {
                _cachedObservation = _seat.CaptureObservation();
            }
        }

        private void Update()
        {
            if (_world == null || _seat == null || _camera == null) return;

            // Z / X / C hotkeys always responsive (even when switching between tool modes!)
            if (CncInputReader.WasKeyPressed(_keySellMode)) ToggleToolMode(StructureToolMode.Sell);
            else if (CncInputReader.WasKeyPressed(_keyPowerMode)) ToggleToolMode(StructureToolMode.Power);
            else if (CncInputReader.WasKeyPressed(_keyRepairMode)) ToggleToolMode(StructureToolMode.Repair);

            if (!string.IsNullOrEmpty(_activeBuildStructureId))
            {
                _attackMoveArmed = false;
                UpdatePlacementGhostMode();
                return;
            }

            if (_activeToolMode != StructureToolMode.None)
            {
                UpdateStructureToolMode();
                return;
            }

            HandleHotkeys();
            SyncCompletedTransformSelection();
            UpdateHoveredEntity();
            HandleSelectionInput();
            HandleOrderInput();
        }

        private void SyncCompletedTransformSelection()
        {
            if (_world == null || _seat == null || _selectedIds.Count == 0) return;
            var events = _world.LastTickEvents;
            if (events == null || events.Count == 0) return;
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev.Kind == SimEventKind.EntityDeployed && ev.SeatId == _seat.SeatId && ev.TargetEntityId > 0 && _selectedLookup.Contains(ev.TargetEntityId))
                {
                    _selectedLookup.Remove(ev.TargetEntityId);
                    int idx = _selectedIds.IndexOf(ev.TargetEntityId);
                    if (idx >= 0) _selectedIds[idx] = ev.SourceEntityId;
                    else _selectedIds.Add(ev.SourceEntityId);
                    _selectedLookup.Add(ev.SourceEntityId);
                    _selectionRevision++;
                }
            }
        }

        private void UpdateHoveredEntity()
        {
            _hoveredEntityId = -1;
            if (_isDragging || CncInputReader.IsMouseOverUi() || _camera == null || _world == null)
            {
                return;
            }

            Vector2 mouse = CncInputReader.MousePosition;
            int bestId = -1;
            float bestDist = 36f;

            var entities = _world.Entities;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive) continue;
                Vector3 sp = _camera.WorldToScreenPoint(new Vector3(e.Position.X, e.Position.Y + 1f, e.Position.Z));
                if (sp.z <= 0f) continue;
                float d = Vector2.Distance(new Vector2(sp.x, sp.y), mouse);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestId = e.EntityId;
                }
            }
            _hoveredEntityId = bestId;
        }

        private void UpdateStructureToolMode()
        {
            bool escPressed = CncInputReader.WasKeyPressed(Key.Escape);
            bool rmbBattlefield = CncInputReader.RightMouseDown && !CncInputReader.IsMouseOverUi();
            if (escPressed || rmbBattlefield)
            {
                if (escPressed) _escapeConsumedFrame = Time.frameCount;
                SetToolMode(StructureToolMode.None);
                return;
            }

            if (CncInputReader.LeftMouseDown && !CncInputReader.IsMouseOverUi())
            {
                int structId = FindOwnStructureAtScreenPoint(CncInputReader.MousePosition, 54f);
                if (structId > 0)
                {
                    SubmitStructureToolOnEntity(_activeToolMode, structId);
                }
                else if (_activeToolMode == StructureToolMode.Repair &&
                         Physics.Raycast(_camera.ScreenPointToRay(CncInputReader.MousePosition), out var hit, 4000f))
                {
                    var hitPos = new Float3(hit.point.x, hit.point.y, hit.point.z);
                    var bridge = _world.FindBridgeAt(hitPos, extraMargin: 4.5f);
                    if (bridge != null)
                    {
                        var ack = _seat.SubmitCommand(new SeatCommand
                        {
                            CommandId = $"h_{++_cmdCounter}",
                            SeatId = _seat.SeatId,
                            Kind = SeatCommandKind.RepairBridge,
                            TargetEntityId = bridge.BridgeId,
                            TargetPosition = hitPos
                        });
                        SetStatus($"[{ack.Code}] 桥梁维修 -> {ack.Message}", ack.Code != CommandResultCode.Ok);
                        RefreshObservationCache();
                    }
                    else
                    {
                        SetStatus("请左键点击己方受损建筑或受损/断裂桥梁（右键/Esc 退出工具模式）", isError: false);
                    }
                }
                else
                {
                    SetStatus("请左键点击己方建筑（右键/Esc 退出工具模式）", isError: false);
                }
            }
        }

        private int FindOwnStructureAtScreenPoint(Vector2 screenPos, float maxPixelDist)
        {
            if (_world == null || _seat == null || _camera == null) return -1;

            // First try exact raycast world proximity
            Vector3 hitPoint = Vector3.zero;
            bool hasHit = Physics.Raycast(_camera.ScreenPointToRay(screenPos), out var hit, 4000f);
            if (hasHit) hitPoint = hit.point;

            int bestId = -1;
            float bestScore = float.MaxValue;
            var ents = _world.Entities;
            for (int i = 0; i < ents.Count; i++)
            {
                var e = ents[i];
                if (!e.IsAlive || !e.IsStructure || e.OwnerSeatId != _seat.SeatId) continue;

                if (hasHit)
                {
                    float r = Mathf.Max(4.0f, e.Spec.FootprintRadiusMeters + 1.8f);
                    float dWorld = Vector2.Distance(new Vector2(hitPoint.x, hitPoint.z), new Vector2(e.Position.X, e.Position.Z));
                    if (dWorld <= r && dWorld < bestScore)
                    {
                        bestScore = dWorld;
                        bestId = e.EntityId;
                        continue;
                    }
                }

                Vector3 sp = _camera.WorldToScreenPoint(new Vector3(e.Position.X, e.Position.Y + 1.5f, e.Position.Z));
                if (sp.z <= 0f) continue;
                float dPx = Vector2.Distance(new Vector2(sp.x, sp.y), screenPos);
                if (dPx < maxPixelDist && dPx * 0.2f < bestScore)
                {
                    bestScore = dPx * 0.2f;
                    bestId = e.EntityId;
                }
            }
            return bestId;
        }

        private bool HandleTargetedRightClickOrders()
        {
            if (_selectedIds.Count == 0)
            {
                _attackMoveArmed = false;
                return false;
            }

            if (_attackMoveArmed && CncInputReader.WasKeyPressed(Key.Escape))
            {
                _escapeConsumedFrame = Time.frameCount;
                _attackMoveArmed = false;
                SetStatus("已取消攻击移动。", isError: false);
                return true;
            }

            if (!CncInputReader.RightMouseDown || CncInputReader.IsMouseOverUi()) return false;

            if (CncInputReader.IsCtrlHeld)
            {
                _attackMoveArmed = false;
                return TryIssueForceAttackAtScreenPoint(CncInputReader.MousePosition);
            }

            if (_attackMoveArmed || CncInputReader.IsKeyHeld(_keyAttackMove))
            {
                _attackMoveArmed = false;
                var ray = _camera.ScreenPointToRay(CncInputReader.MousePosition);
                if (!Physics.Raycast(ray, out var hit, 4000f)) return true;

                int clickedEnemyId = FindEnemyNearPoint(hit.point, 4.5f);
                var clickedOre = clickedEnemyId <= 0
                    ? _world.FindNearestActiveOrePatch(new Float3(hit.point.x, hit.point.y, hit.point.z), 2.0f)
                    : null;
                if (clickedOre != null)
                {
                    var ack = _seat.SubmitCommand(new SeatCommand
                    {
                        CommandId = $"h_{++_cmdCounter}",
                        SeatId = _seat.SeatId,
                        Kind = SeatCommandKind.ForceAttack,
                        EntityIds = new List<int>(_selectedIds),
                        TargetPosition = clickedOre.Position
                    });
                    SetStatus($"[{ack.Code}] 攻击清除矿石 ({clickedOre.Position.X:F0},{clickedOre.Position.Z:F0})", ack.Code != CommandResultCode.Ok);
                    return true;
                }

                IssueMoveOrAttackMoveToWorld(hit.point, attackMove: true);
                return true;
            }

            return false;
        }

        private void UpdatePlacementGhostMode()
        {
            if (_world.Database.Entities.TryGetById(_activeBuildStructureId, out var activeSpec))
            {
                string readyId = _world.GetReadyStructureDefId(_seat.SeatId, SimulationWorld.IsDefenseStructure(activeSpec));
                if (!string.Equals(readyId, _activeBuildStructureId, StringComparison.OrdinalIgnoreCase))
                {
                    CancelPlacementGhost(silent: true);
                    return;
                }
            }

            bool escPressed = CncInputReader.WasKeyPressed(Key.Escape);
            bool rmbBattlefield = CncInputReader.RightMouseDown && !CncInputReader.IsMouseOverUi();
            if (escPressed || rmbBattlefield)
            {
                if (escPressed) _escapeConsumedFrame = Time.frameCount;
                CancelPlacementGhost();
                return;
            }

            EnsureGhostObject();

            var ray = _camera.ScreenPointToRay(CncInputReader.MousePosition);
            if (Physics.Raycast(ray, out var hit, 4000f))
            {
                var snapped = _world.SnapStructurePlacementXZ(hit.point.x, hit.point.z);
                string placeDomain = activeSpec?.Locomotor?.Domain ?? "Land";
                float surfaceY = GridPathfinder.SampleDomainElevation(_world.Map.Terrain, placeDomain, snapped.X, snapped.Y);
                _ghostSnappedPos = new Float3(snapped.X, surfaceY, snapped.Y);

                _placementGhost.transform.position = new Vector3(_ghostSnappedPos.X, _ghostSnappedPos.Y + 0.5f, _ghostSnappedPos.Z);

                var validation = _seat.ValidateCommand(new SeatCommand
                {
                    CommandId = "ghost_validate",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.PlaceStructure,
                    DefId = _activeBuildStructureId,
                    TargetPosition = _ghostSnappedPos
                });
                _ghostIsValid = validation.Code == CommandResultCode.Ok;
                if (_ghostMaterial != null)
                {
                    _ghostMaterial.color = _ghostIsValid
                        ? new Color(0.15f, 0.95f, 0.35f, 0.65f)
                        : new Color(0.95f, 0.20f, 0.20f, 0.65f);
                }

                if (CncInputReader.LeftMouseDown && !CncInputReader.IsMouseOverUi())
                {
                    var ack = _seat.SubmitCommand(new SeatCommand
                    {
                        CommandId = $"h_{++_cmdCounter}",
                        SeatId = _seat.SeatId,
                        Kind = SeatCommandKind.PlaceStructure,
                        DefId = _activeBuildStructureId,
                        TargetPosition = _ghostSnappedPos
                    });
                    SetStatus($"[{ack.Code}] 放置 {_activeBuildStructureId} -> {ack.Message}", ack.Code != CommandResultCode.Ok);
                    if (ack.Code == CommandResultCode.Ok)
                    {
                        CancelPlacementGhost(silent: true);
                        RefreshObservationCache();
                    }
                }
            }
        }

        private void EnsureGhostObject()
        {
            if (_placementGhost != null) return;
            _placementGhost = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _placementGhost.name = "CNC_BuildFootprintGhost";
            if (_placementGhost.TryGetComponent<Collider>(out var col)) UnityObjectReleaser.Release(col);
            if (_placementGhost.TryGetComponent<Renderer>(out var rend) && _ghostMaterial != null)
            {
                rend.sharedMaterial = _ghostMaterial;
            }

            float wm = 8f, hm = 8f;
            if (_world.Database.Entities.TryGetById(_activeBuildStructureId, out var spec))
            {
                SimulationWorld.GetStructureFootprintMeters(spec, out wm, out hm);
            }
            _placementGhost.transform.localScale = new Vector3(wm * 0.95f, 1.0f, hm * 0.95f);
        }

        private void CancelGhostObjectOnly()
        {
            if (_placementGhost != null)
            {
                UnityObjectReleaser.Release(_placementGhost);
                _placementGhost = null;
            }
        }

        public void CancelPlacementGhost(bool silent = false)
        {
            bool hadActive = !string.IsNullOrEmpty(_activeBuildStructureId);
            _activeBuildStructureId = null;
            CancelGhostObjectOnly();
            if (!silent && hadActive) SetStatus("已取消建筑放置。", isError: false);
        }

        private void OnDisable()
        {
            CancelPlacementGhost(silent: true);
        }

        private bool TryIssueForceAttackAtScreenPoint(Vector2 screenPos)
        {
            if (_selectedIds.Count == 0 || _seat == null || _camera == null) return false;
            var ray = _camera.ScreenPointToRay(screenPos);
            if (!Physics.Raycast(ray, out var hit, 4000f)) return true;

            int clickedAnyId = FindAnyEntityNearPoint(hit.point, 4.5f);
            var oreHit = clickedAnyId <= 0
                ? _world.FindNearestActiveOrePatch(new Float3(hit.point.x, hit.point.y, hit.point.z), 2.5f)
                : null;
            Float3 aimPos = oreHit != null ? oreHit.Position : new Float3(hit.point.x, hit.point.y, hit.point.z);
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = SeatCommandKind.ForceAttack,
                EntityIds = new List<int>(_selectedIds),
                TargetEntityId = clickedAnyId,
                TargetPosition = aimPos
            });
            string targetDesc = clickedAnyId > 0
                ? $"目标 #{clickedAnyId}"
                : (oreHit != null ? $"矿石 ({aimPos.X:F0},{aimPos.Z:F0})" : $"地面 ({hit.point.x:F0},{hit.point.z:F0})");
            SetStatus($"[{ack.Code}] 强制攻击 {targetDesc}", ack.Code != CommandResultCode.Ok);
            return true;
        }

        private void HandleSelectionInput()
        {
            if (CncInputReader.LeftMouseDown)
            {
                if (CncInputReader.IsMouseOverUi()) return;
                if (CncInputReader.IsCtrlHeld && _selectedIds.Count > 0)
                {
                    _isDragging = false;
                    TryIssueForceAttackAtScreenPoint(CncInputReader.MousePosition);
                    return;
                }
                _isDragging = true;
                _dragStartScreen = CncInputReader.MousePosition;
                _dragCurrentScreen = _dragStartScreen;
            }
            else if (CncInputReader.LeftMouseHeld && _isDragging)
            {
                _dragCurrentScreen = CncInputReader.MousePosition;
            }
            else if (CncInputReader.LeftMouseUp && _isDragging)
            {
                _isDragging = false;
                _dragCurrentScreen = CncInputReader.MousePosition;
                PerformSelection(_dragStartScreen, _dragCurrentScreen);
            }
        }

        private void PerformSelection(Vector2 startScreen, Vector2 endScreen)
        {
            _selectedIds.Clear();
            _selectedLookup.Clear();
            bool isBox = Vector2.Distance(startScreen, endScreen) > 8f;
            float minX = Mathf.Min(startScreen.x, endScreen.x);
            float maxX = Mathf.Max(startScreen.x, endScreen.x);
            float minY = Mathf.Min(startScreen.y, endScreen.y);
            float maxY = Mathf.Max(startScreen.y, endScreen.y);

            int bestSingleId = -1;
            float bestSingleDist = 38f;

            var entities = _world.Entities;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!e.IsAlive || e.OwnerSeatId != _seat.SeatId) continue;

                Vector3 sp = _camera.WorldToScreenPoint(new Vector3(e.Position.X, e.Position.Y + 1f, e.Position.Z));
                if (sp.z <= 0f) continue;

                if (isBox)
                {
                    if (sp.x >= minX && sp.x <= maxX && sp.y >= minY && sp.y <= maxY)
                    {
                        _selectedIds.Add(e.EntityId);
                        _selectedLookup.Add(e.EntityId);
                    }
                }
                else
                {
                    float d = Vector2.Distance(new Vector2(sp.x, sp.y), endScreen);
                    if (d < bestSingleDist)
                    {
                        bestSingleDist = d;
                        bestSingleId = e.EntityId;
                    }
                }
            }

            if (!isBox && bestSingleId > 0)
            {
                _selectedIds.Add(bestSingleId);
                _selectedLookup.Add(bestSingleId);

                bool isDoubleClick = (bestSingleId == _lastSingleClickEntityId) &&
                    (Time.unscaledTime - _lastSingleClickTime <= 0.35f);
                if (isDoubleClick)
                {
                    _lastSingleClickEntityId = -1;
                    if (_world.TryGetEntity(bestSingleId, out var e) && e.IsAlive &&
                        e.OwnerSeatId == _seat.SeatId && SimulationWorld.CanBePrimaryBuilding(e.Spec))
                    {
                        SubmitSetPrimaryBuilding(bestSingleId);
                    }
                }
                else
                {
                    _lastSingleClickEntityId = bestSingleId;
                    _lastSingleClickTime = Time.unscaledTime;
                }
            }
            else
            {
                _lastSingleClickEntityId = -1;
            }

            if (_selectedIds.Count == 0) _emptyGroundClickRevision++;
            _selectionRevision++;
        }

        private void HandleOrderInput()
        {
            if (HandleTargetedRightClickOrders()) return;
            if (!CncInputReader.RightMouseDown || _selectedIds.Count == 0 || CncInputReader.IsMouseOverUi()) return;

            var ray = _camera.ScreenPointToRay(CncInputReader.MousePosition);
            if (!Physics.Raycast(ray, out var hit, 4000f)) return;

            int clickedEnemyId = FindEnemyNearPoint(hit.point, 4.5f);
            if (clickedEnemyId > 0)
            {
                var ack = _seat.SubmitCommand(new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.AttackTarget,
                    EntityIds = new List<int>(_selectedIds),
                    TargetEntityId = clickedEnemyId
                });
                SetStatus($"[{ack.Code}] 攻击目标 #{clickedEnemyId}", ack.Code != CommandResultCode.Ok);
            }
            else
            {
                IssueMoveOrAttackMoveToWorld(hit.point, attackMove: CncInputReader.IsShiftHeld);
            }
        }

        private void HandleHotkeys()
        {
            if (CncInputReader.WasKeyPressed(_keyAttackMove) && _selectedIds.Count > 0) ArmAttackMove();
            else if (CncInputReader.WasKeyPressed(_keyStop) && _selectedIds.Count > 0) IssueStop();
            else if (CncInputReader.WasKeyPressed(_keyDeploy) && _selectedIds.Count > 0) TriggerActiveAbility();
        }

        private int FindEnemyNearPoint(Vector3 point, float radius)
        {
            if (_cachedObservation == null) return -1;
            int bestId = -1;
            float bestDist = radius;
            for (int i = 0; i < _cachedObservation.VisibleEntities.Count; i++)
            {
                var e = _cachedObservation.VisibleEntities[i];
                if (e.OwnerSeatId == _seat.SeatId || e.IsStaleGhost) continue;
                float d = Vector2.Distance(new Vector2(point.x, point.z), new Vector2(e.Position.X, e.Position.Z));
                if (d < bestDist)
                {
                    bestDist = d;
                    bestId = e.EntityId;
                }
            }
            return bestId;
        }

        private int FindAnyEntityNearPoint(Vector3 point, float radius)
        {
            if (_cachedObservation == null) return -1;
            int bestId = -1;
            float bestDist = radius;
            for (int i = 0; i < _cachedObservation.VisibleEntities.Count; i++)
            {
                var e = _cachedObservation.VisibleEntities[i];
                if (e.IsStaleGhost) continue;
                if (_selectedIds.Count == 1 && _selectedIds[0] == e.EntityId) continue;
                float d = Vector2.Distance(new Vector2(point.x, point.z), new Vector2(e.Position.X, e.Position.Z));
                if (d < bestDist)
                {
                    bestDist = d;
                    bestId = e.EntityId;
                }
            }
            return bestId;
        }
    }
}
