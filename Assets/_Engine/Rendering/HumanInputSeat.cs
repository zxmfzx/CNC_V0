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

        // Dynamically resolved faction entity IDs from ContentDatabase (zero hardcoding!)
        private string _primaryCombatUnitId;
        private string _harvesterUnitId;
        private string _primaryStructureId;

        // Interactive Building Placement Ghost
        private string _activeBuildStructureId;
        private GameObject _placementGhost;
        private Material _ghostMaterial;
        private bool _ghostIsValid;
        private Float3 _ghostSnappedPos;

        private Texture2D _whitePixel;
        private bool _attackMoveArmed;
        private string _lastAckStatus = "LMB: Select | RMB: Move/Attack | A+LMB: Attack-Move | Ctrl+LMB: Force-Attack | F: Ability/Deploy-Pack | B: Build | 1/2: Produce";

        public IReadOnlyList<int> SelectedEntityIds => _selectedIds;

        public void Bind(SimulationWorld world, IPlayerSeat seat, Camera cam, DisposableScope scope)
        {
            _world = world;
            _seat = seat;
            _camera = cam;
            _scope = scope;

            ResolveFactionCatalog();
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

        public void ResolveFactionCatalog()
        {
            _primaryCombatUnitId = null;
            _harvesterUnitId = null;
            _primaryStructureId = null;
            if (_world?.Database == null || _seat == null) return;

            var entities = _world.Database.Entities;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                bool sameFaction = string.IsNullOrEmpty(e.FactionId) ||
                                   string.Equals(e.FactionId, _seat.FactionId, StringComparison.OrdinalIgnoreCase);
                if (!sameFaction) continue;

                if (string.Equals(e.Category, "Structure", StringComparison.OrdinalIgnoreCase))
                {
                    if (e.IsRefinery || _primaryStructureId == null)
                    {
                        _primaryStructureId = e.Id;
                    }
                    continue;
                }

                if (e.Harvester != null)
                {
                    _harvesterUnitId ??= e.Id;
                    continue;
                }

                if (string.IsNullOrEmpty(e.DeployIntoEntityId) && _primaryCombatUnitId == null)
                {
                    _primaryCombatUnitId = e.Id;
                }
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
            if (HandleTargetedLeftClickOrders())
            {
                return;
            }
            HandleSelectionInput();
            HandleOrderInput();
        }

        private bool HandleTargetedLeftClickOrders()
        {
            if (_selectedIds.Count == 0)
            {
                _attackMoveArmed = false;
                return false;
            }

            // Cancel armed Attack-Move on RMB or Esc
            if (_attackMoveArmed && (CncInputReader.WasKeyPressed(Key.Escape) || CncInputReader.RightMouseDown))
            {
                _attackMoveArmed = false;
                _lastAckStatus = "Attack-Move cancelled.";
                return true;
            }

            if (!CncInputReader.LeftMouseDown || CncInputReader.IsMouseOverUi())
            {
                return false;
            }

            // 1. Ctrl + LMB -> Force-Attack (ground or any entity including friendly/enemy)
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
                _lastAckStatus = $"[{ack.Code}] Force-Attack {targetDesc} ({_selectedIds.Count} units)";
                return true;
            }

            // 2. A + LMB (armed or held A) -> Attack-Move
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
                _lastAckStatus = $"[{ack.Code}] Attack-Move ({_selectedIds.Count} units) -> ({hit.point.x:F0},{hit.point.z:F0})";
                return true;
            }

            return false;
        }

        private void UpdatePlacementGhostMode()
        {
            if (CncInputReader.WasKeyPressed(Key.Escape) || CncInputReader.RightMouseDown)
            {
                CancelPlacementGhost();
                _lastAckStatus = "Placement cancelled.";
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
                    _lastAckStatus = $"[{ack.Code}] Place {_activeBuildStructureId} -> {ack.Message}";
                    if (ack.Code == CommandResultCode.Ok)
                    {
                        CancelPlacementGhost();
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

        private void CancelPlacementGhost()
        {
            _activeBuildStructureId = null;
            if (_placementGhost != null)
            {
                UnityObjectReleaser.Release(_placementGhost);
                _placementGhost = null;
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
            }
        }

        private void HandleOrderInput()
        {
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
            if (CncInputReader.WasKeyPressed(Key.Digit1) && !string.IsNullOrEmpty(_primaryCombatUnitId))
            {
                var ack = _seat.SubmitCommand(new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.ProduceEntity,
                    DefId = _primaryCombatUnitId
                });
                _lastAckStatus = $"[{ack.Code}] Produce {_primaryCombatUnitId} -> {ack.Message}";
            }
            else if (CncInputReader.WasKeyPressed(Key.Digit2) && !string.IsNullOrEmpty(_harvesterUnitId))
            {
                var ack = _seat.SubmitCommand(new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.ProduceEntity,
                    DefId = _harvesterUnitId
                });
                _lastAckStatus = $"[{ack.Code}] Produce {_harvesterUnitId} -> {ack.Message}";
            }
            else if (CncInputReader.WasKeyPressed(Key.A) && _selectedIds.Count > 0)
            {
                _attackMoveArmed = true;
                _lastAckStatus = "[ATTACK-MOVE] LMB on target area (RMB/Esc to cancel)";
            }
            else if (CncInputReader.WasKeyPressed(Key.F) && _selectedIds.Count > 0)
            {
                var ack = _seat.SubmitCommand(new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.UseAbility,
                    EntityIds = new List<int>(_selectedIds)
                });
                _lastAckStatus = $"[{ack.Code}] Active Ability / Deploy-Pack -> {ack.Message}";
                RefreshObservationCache();
            }
            else if (CncInputReader.WasKeyPressed(Key.B) && !string.IsNullOrEmpty(_primaryStructureId))
            {
                _activeBuildStructureId = _primaryStructureId;
                _lastAckStatus = $"Build Mode: {_primaryStructureId} (LMB Place, RMB/Esc Cancel)";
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

            // 2. Box-select marquee
            if (_isDragging && Vector2.Distance(_dragStartScreen, _dragCurrentScreen) > 8f)
            {
                float x = Mathf.Min(_dragStartScreen.x, _dragCurrentScreen.x);
                float y = Screen.height - Mathf.Max(_dragStartScreen.y, _dragCurrentScreen.y);
                float w = Mathf.Abs(_dragCurrentScreen.x - _dragStartScreen.x);
                float h = Mathf.Abs(_dragCurrentScreen.y - _dragStartScreen.y);
                GUI.Box(new Rect(x, y, w, h), string.Empty);
            }

            // 3. Compact tactical HUD bar (HiDPI scaled cleanly for 1080p/2K/4K monitors)
            float uiScale = Mathf.Clamp(Screen.height / 1080f, 1.0f, 2.2f);
            var prevMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(uiScale, uiScale, 1f));
            GUILayout.BeginArea(new Rect(14, 14, 760, 72), GUI.skin.box);
            GUILayout.Label($"Seat {_seat.SeatId} ({_seat.FactionId}) | Funds: {obs.Economy.Funds} | Power: {obs.Economy.PowerProduced}/{obs.Economy.PowerConsumed} | Harvesters: {obs.Economy.HarvesterCount} | Tick: {_world.WorldTick} | Selected: {_selectedIds.Count}");
            GUILayout.Label(_lastAckStatus);
            GUILayout.EndArea();
            GUI.matrix = prevMatrix;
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
