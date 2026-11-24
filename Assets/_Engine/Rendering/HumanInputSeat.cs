using System;
using System.Collections.Generic;
using Cnc.Core;
using Cnc.Simulation;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Human player mouse/keyboard &amp; HUD adapter wired strictly into the symmetric IPlayerSeat contract.
    /// Translates box selection, click-to-move, attack-move, and production hotkeys into the exact
    /// same SeatCommand objects used by AI commanders.
    /// </summary>
    public sealed class HumanInputSeat : MonoBehaviour
    {
        private SimulationWorld _world;
        private IPlayerSeat _seat;
        private Camera _camera;

        private readonly List<int> _selectedIds = new List<int>();
        private bool _isDragging;
        private Vector2 _dragStartScreen;
        private Vector2 _dragCurrentScreen;
        private int _cmdCounter;
        private string _lastAckStatus = "LMB/Drag: Select | RMB: Move/Attack | Key 1: Produce Tank";

        public IReadOnlyList<int> SelectedEntityIds => _selectedIds;

        public void Bind(SimulationWorld world, IPlayerSeat seat, Camera cam)
        {
            _world = world;
            _seat = seat;
            _camera = cam;
        }

        private void Update()
        {
            if (_world == null || _seat == null || _camera == null) return;

            HandleSelectionInput();
            HandleOrderInput();
            HandleHotkeys();
        }

        private void HandleSelectionInput()
        {
            if (Input.GetMouseButtonDown(0))
            {
                _isDragging = true;
                _dragStartScreen = Input.mousePosition;
                _dragCurrentScreen = _dragStartScreen;
            }
            else if (Input.GetMouseButton(0) && _isDragging)
            {
                _dragCurrentScreen = Input.mousePosition;
            }
            else if (Input.GetMouseButtonUp(0) && _isDragging)
            {
                _isDragging = false;
                _dragCurrentScreen = Input.mousePosition;
                PerformSelection(_dragStartScreen, _dragCurrentScreen);
            }
        }

        private void PerformSelection(Vector2 startScreen, Vector2 endScreen)
        {
            _selectedIds.Clear();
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
            }
        }

        private void HandleOrderInput()
        {
            if (!Input.GetMouseButtonDown(1) || _selectedIds.Count == 0) return;

            var ray = _camera.ScreenPointToRay(Input.mousePosition);
            if (!Physics.Raycast(ray, out var hit, 1000f)) return;

            // Check if clicking near a visible enemy entity -> AttackTarget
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
                bool attackMove = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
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
            if (Input.GetKeyDown(KeyCode.Alpha1))
            {
                var ack = _seat.SubmitCommand(new SeatCommand
                {
                    CommandId = $"h_{++_cmdCounter}",
                    SeatId = _seat.SeatId,
                    Kind = SeatCommandKind.ProduceEntity,
                    DefId = "unit_allied_guardian_tank"
                });
                _lastAckStatus = $"[{ack.Code}] Produce Guardian Tank -> {ack.Message}";
            }
        }

        private int FindEnemyNearPoint(Vector3 point, float radius)
        {
            var obs = _seat.CaptureObservation();
            int bestId = -1;
            float bestDist = radius;
            for (int i = 0; i < obs.VisibleEntities.Count; i++)
            {
                var e = obs.VisibleEntities[i];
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

        private void OnGUI()
        {
            if (_world == null || _seat == null) return;

            if (_isDragging && Vector2.Distance(_dragStartScreen, _dragCurrentScreen) > 8f)
            {
                float x = Mathf.Min(_dragStartScreen.x, _dragCurrentScreen.x);
                float y = Screen.height - Mathf.Max(_dragStartScreen.y, _dragCurrentScreen.y);
                float w = Mathf.Abs(_dragCurrentScreen.x - _dragStartScreen.x);
                float h = Mathf.Abs(_dragCurrentScreen.y - _dragStartScreen.y);
                GUI.Box(new Rect(x, y, w, h), string.Empty);
            }

            var obs = _seat.CaptureObservation();
            GUILayout.BeginArea(new Rect(14, 14, 520, 74), GUI.skin.box);
            GUILayout.Label($"Seat {_seat.SeatId} ({_seat.FactionId}) | Funds: {obs.Economy.Funds} | Power: {obs.Economy.PowerProduced}/{obs.Economy.PowerConsumed} | Tick: {_world.WorldTick} | Selected: {_selectedIds.Count}");
            GUILayout.Label(_lastAckStatus);
            GUILayout.EndArea();
        }
    }
}
