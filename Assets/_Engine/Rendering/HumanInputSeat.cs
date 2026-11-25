using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.Simulation;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cnc.Rendering
{
    /// <summary>
    /// Human player seat adapter powered by Unity.InputSystem and wired strictly into IPlayerSeat.
    /// Zero hardcoded faction or entity IDs: build/produce options are resolved dynamically from ContentDatabase.
    /// Caches SeatObservationSnapshot per 20Hz simulation tick to avoid per-frame / OnGUI GC allocations.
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

        private Texture2D _whitePixel;
        private GUIStyle _primaryBadgeStyle;
        private bool _attackMoveArmed;
        private int _escapeConsumedFrame = -1;
        private int _selectionRevision;
        private int _emptyGroundClickRevision;
        private int _lastSingleClickEntityId = -1;
        private float _lastSingleClickTime = -10f;
        private string _activeStanceTag = "Default";
        private string _lastAckStatus = "Ready.";
        private bool _lastAckIsError;

        public IReadOnlyList<int> SelectedEntityIds => _selectedIds;
        public int SelectionRevision => _selectionRevision;
        public int EmptyGroundClickRevision => _emptyGroundClickRevision;
        public string ActiveStanceTag => _activeStanceTag;
        public SeatObservationSnapshot CachedObservation => _cachedObservation;
        public string LastAckStatus => _lastAckStatus;
        public bool LastAckIsError => _lastAckIsError;
        public bool IsAttackMoveArmed => _attackMoveArmed;
        public string ActiveBuildStructureId => _activeBuildStructureId;
        public bool WasEscapeConsumedThisFrame => _escapeConsumedFrame == Time.frameCount;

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
                SetStatus($"Stance -> {stanceTag} (select units to apply)", isError: false);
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
            SetStatus($"[{ack.Code}] Stance {stanceTag} ({_selectedIds.Count} units)", ack.Code != CommandResultCode.Ok);
        }

        public void BeginBuildPlacement(string structureDefId)
        {
            if (string.IsNullOrEmpty(structureDefId)) return;
            _attackMoveArmed = false;
            _activeBuildStructureId = structureDefId;
            CancelGhostObjectOnly();
            SetStatus($"Build Mode: {structureDefId} (LMB Place, RMB/Esc Cancel)", isError: false);
        }

        public void ArmAttackMove()
        {
            if (_selectedIds.Count == 0)
            {
                SetStatus("Select at least 1 unit for Attack-Move.", isError: true);
                return;
            }
            CancelPlacementGhost();
            _attackMoveArmed = true;
            SetStatus("[ATTACK-MOVE] RMB on target area (Esc to cancel)", isError: false);
        }

        public void IssueStop()
        {
            if (_selectedIds.Count == 0) return;
            _attackMoveArmed = false;
            var ack = _seat.SubmitCommand(new SeatCommand
            {
                CommandId = $"h_{++_cmdCounter}",
                SeatId = _seat.SeatId,
                Kind = SeatCommandKind.Stop,
                EntityIds = new List<int>(_selectedIds)
            });
            SetStatus($"[{ack.Code}] Stop ({_selectedIds.Count} units)", ack.Code != CommandResultCode.Ok);
        }

        public void TriggerActiveAbility()
        {
            if (_selectedIds.Count == 0)
            {
                SetStatus("Select a unit or structure first.", isError: true);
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
            SetStatus($"[{ack.Code}] Produce {entityDefId} -> {ack.Message}", ack.Code != CommandResultCode.Ok);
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
            SetStatus($"[{ack.Code}] Cancel {entityDefId} -> {ack.Message}", ack.Code != CommandResultCode.Ok);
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
            SetStatus($"[{ack.Code}] Primary #{entityId} -> {ack.Message}", ack.Code != CommandResultCode.Ok);
            return ack;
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

        public void Bind(SimulationWorld world, IPlayerSeat seat, Camera cam, DisposableScope scope)
        {
            _world = world;
            _seat = seat;
            _camera = cam;
            _scope = scope;

            RefreshObservationCache();

            if (_whitePixel == null && _scope != null)
            {
                _whitePixel = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _whitePixel.SetPixel(0, 0, Color.white);
                _whitePixel.Apply(false, true);
                _scope.Track(_whitePixel, UnityObjectReleaser.Release);

                var shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find(CncShaderIds.ShaderFallbackError);
                _ghostMaterial = new Material(shader) { name = "CNC_BuildPlacementGhostMat" };
                _scope.Track(_ghostMaterial, UnityObjectReleaser.Release);
            }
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

            if (!string.IsNullOrEmpty(_activeBuildStructureId))
            {
                _attackMoveArmed = false;
                UpdatePlacementGhostMode();
                return;
            }

            HandleHotkeys();
            HandleSelectionInput();
            HandleOrderInput();
        }

        private bool HandleTargetedRightClickOrders()
        {
            if (_selectedIds.Count == 0)
            {
                _attackMoveArmed = false;
                return false;
            }

            // Cancel armed Attack-Move on Esc
            if (_attackMoveArmed && CncInputReader.WasKeyPressed(Key.Escape))
            {
                _escapeConsumedFrame = Time.frameCount;
                _attackMoveArmed = false;
                SetStatus("Attack-Move cancelled.", isError: false);
                return true;
            }

            if (!CncInputReader.RightMouseDown || CncInputReader.IsMouseOverUi())
            {
                return false;
            }

            // 1. Ctrl + RMB -> Force-Attack (ground or any entity including friendly/enemy)
            if (CncInputReader.IsCtrlHeld)
            {
                _attackMoveArmed = false;
                var ray = _camera.ScreenPointToRay(CncInputReader.MousePosition);
                if (!Physics.Raycast(ray, out var hit, 1200f)) return true;

                int clickedAnyId = FindAnyEntityNearPoint(hit.point, 4.5f);
                var cmd = new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.ForceAttack,
                    EntityIds = new List<int>(_selectedIds),
                    TargetEntityId = clickedAnyId,
                    TargetPosition = new Float3(hit.point.x, hit.point.y, hit.point.z)
                };
                var ack = _seat.SubmitCommand(cmd);
                string targetDesc = clickedAnyId > 0 ? $"Entity #{clickedAnyId}" : $"Ground ({hit.point.x:F0},{hit.point.z:F0})";
                SetStatus($"[{ack.Code}] Force-Attack {targetDesc} ({_selectedIds.Count} units)", ack.Code != CommandResultCode.Ok);
                return true;
            }

            // 2. A + RMB (armed or held A) -> Attack-Move
            if (_attackMoveArmed || CncInputReader.IsKeyHeld(Key.A))
            {
                _attackMoveArmed = false;
                var ray = _camera.ScreenPointToRay(CncInputReader.MousePosition);
                if (!Physics.Raycast(ray, out var hit, 1200f)) return true;

                var cmd = new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.AttackMove,
                    EntityIds = new List<int>(_selectedIds),
                    TargetPosition = new Float3(hit.point.x, hit.point.y, hit.point.z)
                };
                var ack = _seat.SubmitCommand(cmd);
                SetStatus($"[{ack.Code}] Attack-Move ({_selectedIds.Count} units) -> ({hit.point.x:F0},{hit.point.z:F0})", ack.Code != CommandResultCode.Ok);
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
            if (Physics.Raycast(ray, out var hit, 1200f))
            {
                var cell = _world.Map.Terrain.WorldToCell(hit.point.x, hit.point.z);
                var snapped = _world.Map.Terrain.CellToWorld(cell.X, cell.Y);
                float groundY = _world.Map.Terrain.SampleHeight(snapped.X, snapped.Y);
                _ghostSnappedPos = new Float3(snapped.X, groundY, snapped.Y);

                _placementGhost.transform.position = new Vector3(_ghostSnappedPos.X, _ghostSnappedPos.Y + 0.5f, _ghostSnappedPos.Z);

                var checkCmd = new SeatCommand
                {
                    CommandId = "ghost_validate",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.PlaceStructure,
                    DefId = _activeBuildStructureId,
                    TargetPosition = _ghostSnappedPos
                };
                var validation = _seat.ValidateCommand(checkCmd);
                _ghostIsValid = validation.Code == CommandResultCode.Ok;
                _ghostMaterial.color = _ghostIsValid
                    ? new Color(0.15f, 0.95f, 0.35f, 0.65f)
                    : new Color(0.95f, 0.20f, 0.20f, 0.65f);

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
                    SetStatus($"[{ack.Code}] Place {_activeBuildStructureId} -> {ack.Message}", ack.Code != CommandResultCode.Ok);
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
            if (_placementGhost.TryGetComponent<Collider>(out var col))
            {
                UnityObjectReleaser.Release(col);
            }
            if (_placementGhost.TryGetComponent<Renderer>(out var rend))
            {
                rend.sharedMaterial = _ghostMaterial;
            }

            float cellSize = _world.Map.Spec.Bounds?.CellSizeMeters ?? 4f;
            int fw = 3, fh = 3;
            if (_world.Database.Entities.TryGetById(_activeBuildStructureId, out var spec) &&
                spec.BuildingGridSize != null && spec.BuildingGridSize.Length >= 2)
            {
                fw = spec.BuildingGridSize[0];
                fh = spec.BuildingGridSize[1];
            }
            _placementGhost.transform.localScale = new Vector3(fw * cellSize * 0.95f, 1.0f, fh * cellSize * 0.95f);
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
            if (!silent && hadActive)
            {
                SetStatus("Placement cancelled.", isError: false);
            }
        }

        private void OnDisable()
        {
            CancelPlacementGhost();
        }

        private void HandleSelectionInput()
        {
            if (CncInputReader.LeftMouseDown)
            {
                if (CncInputReader.IsMouseOverUi()) return;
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
            float bestSingleDist = 36f;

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
                    for (int i = 0; i < entities.Count; i++)
                    {
                        var e = entities[i];
                        if (e.EntityId == bestSingleId && e.IsAlive && e.OwnerSeatId == _seat.SeatId &&
                            SimulationWorld.CanBePrimaryBuilding(e.Spec))
                        {
                            SubmitSetPrimaryBuilding(bestSingleId);
                            break;
                        }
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
            if (_selectedIds.Count == 0)
            {
                _emptyGroundClickRevision++;
            }
            _selectionRevision++;
        }

        private void HandleOrderInput()
        {
            if (HandleTargetedRightClickOrders()) return;
            if (!CncInputReader.RightMouseDown || _selectedIds.Count == 0 || CncInputReader.IsMouseOverUi()) return;

            var ray = _camera.ScreenPointToRay(CncInputReader.MousePosition);
            if (!Physics.Raycast(ray, out var hit, 1200f)) return;

            int clickedEnemyId = FindEnemyNearPoint(hit.point, 4.5f);
            SeatCommand cmd;
            if (clickedEnemyId > 0)
            {
                cmd = new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.AttackTarget,
                    EntityIds = new List<int>(_selectedIds),
                    TargetEntityId = clickedEnemyId
                };
            }
            else
            {
                bool attackMove = CncInputReader.IsShiftHeld;
                cmd = new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = attackMove ? SeatCommandKind.AttackMove : SeatCommandKind.Move,
                    EntityIds = new List<int>(_selectedIds),
                    TargetPosition = new Float3(hit.point.x, hit.point.y, hit.point.z)
                };
            }

            var ack = _seat.SubmitCommand(cmd);
            _lastAckStatus = $"[{ack.Code}] {cmd.Kind} ({_selectedIds.Count} units) -> {ack.Message}";
        }

        private void HandleHotkeys()
        {
            if (CncInputReader.WasKeyPressed(Key.A) && _selectedIds.Count > 0)
            {
                ArmAttackMove();
            }
            else if (CncInputReader.WasKeyPressed(Key.S) && _selectedIds.Count > 0)
            {
                IssueStop();
            }
            else if (CncInputReader.WasKeyPressed(Key.F) && _selectedIds.Count > 0)
            {
                TriggerActiveAbility();
            }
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

        private void OnGUI()
        {
            if (_world == null || _seat == null || _camera == null || _cachedObservation == null) return;

            var obs = _cachedObservation;

            // 1. Overhead HP bars & Selection brackets
            for (int i = 0; i < obs.VisibleEntities.Count; i++)
            {
                var e = obs.VisibleEntities[i];
                bool isSelected = _selectedLookup.Contains(e.EntityId);
                bool isDamaged = e.Hp < e.MaxHp - 0.1f;
                if (!isSelected && !isDamaged) continue;

                Vector3 sp = _camera.WorldToScreenPoint(new Vector3(e.Position.X, e.Position.Y + 3.2f, e.Position.Z));
                if (sp.z <= 0f) continue;

                float guiX = sp.x;
                float guiY = Screen.height - sp.y;
                float barW = e.IsStructure ? 68f : 44f;
                float hpRatio = e.MaxHp > 0f ? Mathf.Clamp01(e.Hp / e.MaxHp) : 0f;

                DrawRect(new Rect(guiX - barW * 0.5f - 1f, guiY - 1f, barW + 2f, 7f), new Color(0f, 0f, 0f, 0.8f));
                Color hpCol = e.OwnerSeatId == _seat.SeatId
                    ? Color.Lerp(Color.red, new Color(0.2f, 0.95f, 0.35f), hpRatio)
                    : new Color(0.95f, 0.25f, 0.25f);
                DrawRect(new Rect(guiX - barW * 0.5f, guiY, barW * hpRatio, 5f), hpCol);

                if (isSelected)
                {
                    DrawRect(new Rect(guiX - barW * 0.5f, guiY + 8f, barW, 2f), new Color(0.35f, 0.85f, 1f, 0.95f));
                }
            }

            // 2. Overhead "[主要]" Primary Building badge (RA2 style)
            if (_primaryBadgeStyle == null)
            {
                _primaryBadgeStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 11,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter
                };
                _primaryBadgeStyle.normal.textColor = new Color(1f, 0.88f, 0.35f, 1f);
            }
            var worldEnts = _world.Entities;
            for (int i = 0; i < worldEnts.Count; i++)
            {
                var we = worldEnts[i];
                if (!we.IsAlive || we.OwnerSeatId != _seat.SeatId || !_world.ShouldShowPrimaryBadge(we)) continue;
                Vector3 sp = _camera.WorldToScreenPoint(new Vector3(we.Position.X, we.Position.Y + 4.6f, we.Position.Z));
                if (sp.z <= 0f) continue;
                float gx = sp.x;
                float gy = Screen.height - sp.y;
                Rect pill = new Rect(gx - 22f, gy - 9f, 44f, 17f);
                DrawRect(pill, new Color(0.05f, 0.06f, 0.08f, 0.82f));
                DrawRect(new Rect(pill.x, pill.y, pill.width, 1f), new Color(1f, 0.84f, 0.25f, 0.95f));
                DrawRect(new Rect(pill.x, pill.yMax - 1f, pill.width, 1f), new Color(1f, 0.84f, 0.25f, 0.95f));
                GUI.Label(pill, "主要", _primaryBadgeStyle);
            }

            // 3. Box-select marquee
            if (_isDragging && Vector2.Distance(_dragStartScreen, _dragCurrentScreen) > 8f)
            {
                float x = Mathf.Min(_dragStartScreen.x, _dragCurrentScreen.x);
                float y = Screen.height - Mathf.Max(_dragStartScreen.y, _dragCurrentScreen.y);
                float w = Mathf.Abs(_dragCurrentScreen.x - _dragStartScreen.x);
                float h = Mathf.Abs(_dragCurrentScreen.y - _dragStartScreen.y);
                GUI.Box(new Rect(x, y, w, h), string.Empty);
            }
        }

        private void DrawRect(Rect rect, Color color)
        {
            if (_whitePixel == null) return;
            Color prev = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, _whitePixel);
            GUI.color = prev;
        }
    }
}
