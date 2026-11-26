using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.MapData
{
    /// <summary>
    /// Maps continuous world coordinates to human &amp; LLM-friendly A1..H8 tactical sectors
    /// and resolves named strategic zones (high ground, expansions, chokepoints).
    /// </summary>
    public sealed class TacticalTopologyAnalyzer
    {
        private readonly MapBoundsSpec _bounds;
        private readonly TacticalTopologySpec _topology;
        private readonly int _cols;
        private readonly int _rows;

        public TacticalTopologySpec Topology => _topology;

        public TacticalTopologyAnalyzer(MapBoundsSpec bounds, TacticalTopologySpec topology)
        {
            _bounds = bounds ?? new MapBoundsSpec();
            _topology = topology ?? new TacticalTopologySpec();
            ParseGrid(_topology.SectorGrid, out _cols, out _rows);
        }

        public string GetSectorCode(float worldX, float worldZ)
        {
            float halfW = _bounds.WidthMeters * 0.5f;
            float halfH = _bounds.HeightMeters * 0.5f;
            float u = Clamp01((worldX + halfW) / Math.Max(1f, _bounds.WidthMeters));
            float v = Clamp01((worldZ + halfH) / Math.Max(1f, _bounds.HeightMeters));

            int col = Math.Min(_cols - 1, (int)Math.Floor(u * _cols));
            int row = Math.Min(_rows - 1, (int)Math.Floor((1f - v) * _rows));
            char colLetter = (char)('A' + Math.Min(25, col));
            return $"{colLetter}{row + 1}";
        }

        public bool TryGetSectorCenterWorld(string sectorCode, out float worldX, out float worldZ)
        {
            worldX = 0f;
            worldZ = 0f;
            if (string.IsNullOrWhiteSpace(sectorCode)) return false;

            string trimmed = sectorCode.Trim().ToUpperInvariant();
            if (trimmed.Length < 2) return false;
            char colChar = trimmed[0];
            if (colChar < 'A' || colChar > 'Z') return false;
            int col = colChar - 'A';
            if (!int.TryParse(trimmed.Substring(1), out int row1Based)) return false;
            int row = row1Based - 1;
            if (col < 0 || col >= _cols || row < 0 || row >= _rows) return false;

            float halfW = _bounds.WidthMeters * 0.5f;
            float halfH = _bounds.HeightMeters * 0.5f;
            float u = (col + 0.5f) / _cols;
            float v = 1f - (row + 0.5f) / _rows;
            worldX = u * _bounds.WidthMeters - halfW;
            worldZ = v * _bounds.HeightMeters - halfH;
            return true;
        }

        public TacticalZoneSpec FindZoneById(string zoneId)
        {
            if (string.IsNullOrWhiteSpace(zoneId) || _topology.NamedZones == null)
            {
                return null;
            }

            for (int i = 0; i < _topology.NamedZones.Count; i++)
            {
                if (string.Equals(_topology.NamedZones[i].Id, zoneId, StringComparison.OrdinalIgnoreCase))
                {
                    return _topology.NamedZones[i];
                }
            }

            return null;
        }

        public TacticalZoneSpec FindNearestZone(float worldX, float worldZ, out float distanceMeters)
        {
            distanceMeters = float.MaxValue;
            TacticalZoneSpec best = null;
            if (_topology.NamedZones == null)
            {
                return null;
            }

            for (int i = 0; i < _topology.NamedZones.Count; i++)
            {
                var z = _topology.NamedZones[i];
                if (z.CenterXZ == null || z.CenterXZ.Length < 2) continue;
                float dx = worldX - z.CenterXZ[0];
                float dz = worldZ - z.CenterXZ[1];
                float dist = (float)Math.Sqrt(dx * dx + dz * dz);
                if (dist < distanceMeters)
                {
                    distanceMeters = dist;
                    best = z;
                }
            }

            return best;
        }

        public IReadOnlyList<string> GetConnectedZones(string zoneId, string domainFilter = null)
        {
            var connected = new List<string>();
            if (string.IsNullOrWhiteSpace(zoneId) || _topology.Lanes == null)
            {
                return connected;
            }

            for (int i = 0; i < _topology.Lanes.Count; i++)
            {
                var lane = _topology.Lanes[i];
                if (!string.IsNullOrEmpty(domainFilter) &&
                    !lane.Domain.Contains(domainFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (lane.Nodes == null) continue;
                for (int n = 0; n < lane.Nodes.Count; n++)
                {
                    if (!string.Equals(lane.Nodes[n], zoneId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (n > 0 && !connected.Contains(lane.Nodes[n - 1])) connected.Add(lane.Nodes[n - 1]);
                    if (n + 1 < lane.Nodes.Count && !connected.Contains(lane.Nodes[n + 1])) connected.Add(lane.Nodes[n + 1]);
                }
            }

            return connected;
        }

        private static void ParseGrid(string spec, out int cols, out int rows)
        {
            cols = 8;
            rows = 8;
            if (string.IsNullOrWhiteSpace(spec)) return;
            var parts = spec.ToLowerInvariant().Split('x');
            if (parts.Length == 2 &&
                int.TryParse(parts[0], out int c) && c >= 1 && c <= 26 &&
                int.TryParse(parts[1], out int r) && r >= 1 && r <= 26)
            {
                cols = c;
                rows = r;
            }
        }

        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
    }
}
