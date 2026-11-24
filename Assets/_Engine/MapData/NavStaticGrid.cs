using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.MapData
{
    [Flags]
    public enum NavCellFlags : ushort
    {
        None = 0,
        PassableLand = 1 << 0,
        PassableNaval = 1 << 1,
        PassableAmphibious = 1 << 2,
        BuildableLand = 1 << 3,
        BuildableWater = 1 << 4,
        Cliff = 1 << 5,
        VisionBlocker = 1 << 6,
        Ramp = 1 << 7
    }

    public sealed class NavStaticGrid
    {
        private readonly NavCellFlags[] _flags;
        private readonly byte[] _surfaceIds;
        private readonly bool[] _occupiedByBuilding;
        private readonly List<string> _surfacePalette = new List<string> { "Default" };
        private readonly Dictionary<string, byte> _surfaceTagToId =
            new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase) { ["Default"] = 0 };

        public int Width { get; }
        public int Height { get; }

        public NavStaticGrid(int width, int height, NavCellFlags[] flags = null, byte[] surfaceIds = null)
        {
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            Width = width;
            Height = height;
            int total = width * height;
            _flags = flags != null && flags.Length == total ? flags : new NavCellFlags[total];
            _surfaceIds = surfaceIds != null && surfaceIds.Length == total ? surfaceIds : new byte[total];
            _occupiedByBuilding = new bool[total];
        }

        public bool InBounds(int x, int z) => x >= 0 && x < Width && z >= 0 && z < Height;

        public NavCellFlags GetFlags(int x, int z) => InBounds(x, z) ? _flags[z * Width + x] : NavCellFlags.None;

        public void SetFlags(int x, int z, NavCellFlags value)
        {
            if (InBounds(x, z))
            {
                _flags[z * Width + x] = value;
            }
        }

        public byte RegisterSurfaceTag(string surfaceTag)
        {
            if (string.IsNullOrWhiteSpace(surfaceTag)) return 0;
            if (_surfaceTagToId.TryGetValue(surfaceTag, out byte existing)) return existing;
            if (_surfacePalette.Count >= 255) return 0;

            byte id = (byte)_surfacePalette.Count;
            _surfacePalette.Add(surfaceTag);
            _surfaceTagToId[surfaceTag] = id;
            return id;
        }

        public byte GetSurfaceId(int x, int z) => InBounds(x, z) ? _surfaceIds[z * Width + x] : (byte)0;

        public string GetSurfaceTag(int x, int z)
        {
            byte id = GetSurfaceId(x, z);
            return id < _surfacePalette.Count ? _surfacePalette[id] : "Default";
        }

        public void SetSurfaceId(int x, int z, byte surfaceId)
        {
            if (InBounds(x, z))
            {
                _surfaceIds[z * Width + x] = surfaceId;
            }
        }

        public void SetSurfaceTag(int x, int z, string surfaceTag)
        {
            SetSurfaceId(x, z, RegisterSurfaceTag(surfaceTag));
        }

        public bool IsOccupiedByBuilding(int x, int z) => InBounds(x, z) && _occupiedByBuilding[z * Width + x];

        public void SetFootprintOccupied(Int2 centerCell, int footprintW, int footprintH, bool occupied)
        {
            int startX = centerCell.X - footprintW / 2;
            int startZ = centerCell.Y - footprintH / 2;
            for (int dz = 0; dz < footprintH; dz++)
            {
                for (int dx = 0; dx < footprintW; dx++)
                {
                    int cx = startX + dx;
                    int cz = startZ + dz;
                    if (InBounds(cx, cz))
                    {
                        _occupiedByBuilding[cz * Width + cx] = occupied;
                    }
                }
            }
        }

        public bool IsPassable(int x, int z, string domain)
        {
            if (!InBounds(x, z)) return false;
            if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (_occupiedByBuilding[z * Width + x])
            {
                return false;
            }

            var f = _flags[z * Width + x];
            if (string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase))
                return (f & NavCellFlags.PassableNaval) != 0;
            if (string.Equals(domain, "Amphibious", StringComparison.OrdinalIgnoreCase))
                return (f & (NavCellFlags.PassableLand | NavCellFlags.PassableNaval | NavCellFlags.PassableAmphibious)) != 0;
            return (f & NavCellFlags.PassableLand) != 0;
        }

        public bool CanPlaceFootprint(Int2 centerCell, int footprintW, int footprintH, bool onWater)
        {
            int startX = centerCell.X - footprintW / 2;
            int startZ = centerCell.Y - footprintH / 2;
            var required = onWater ? NavCellFlags.BuildableWater : NavCellFlags.BuildableLand;

            for (int dz = 0; dz < footprintH; dz++)
            {
                for (int dx = 0; dx < footprintW; dx++)
                {
                    int cx = startX + dx;
                    int cz = startZ + dz;
                    if (!InBounds(cx, cz)) return false;
                    int idx = cz * Width + cx;
                    if (_occupiedByBuilding[idx]) return false;
                    var f = _flags[idx];
                    if ((f & required) == 0 || (f & NavCellFlags.Cliff) != 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public void StampRoadCorridor(ITerrainSampler sampler, MapRoadSpec road)
        {
            if (sampler == null || road?.PointsXZ == null || road.PointsXZ.Count < 2) return;
            byte roadId = RegisterSurfaceTag("Road");
            float halfW = Math.Max(1.5f, road.WidthMeters * 0.5f);

            for (int i = 0; i < road.PointsXZ.Count - 1; i++)
            {
                if (road.PointsXZ[i].Length < 2 || road.PointsXZ[i + 1].Length < 2) continue;
                float x0 = road.PointsXZ[i][0], z0 = road.PointsXZ[i][1];
                float x1 = road.PointsXZ[i + 1][0], z1 = road.PointsXZ[i + 1][1];
                float dist = (float)Math.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));
                int steps = Math.Max(1, (int)Math.Ceiling(dist / 1.5f));

                for (int s = 0; s <= steps; s++)
                {
                    float t = (float)s / steps;
                    float px = x0 + (x1 - x0) * t;
                    float pz = z0 + (z1 - z0) * t;

                    for (float oz = -halfW; oz <= halfW; oz += 2f)
                    {
                        for (float ox = -halfW; ox <= halfW; ox += 2f)
                        {
                            var cell = sampler.WorldToCell(px + ox, pz + oz);
                            SetSurfaceId(cell.X, cell.Y, roadId);
                        }
                    }
                }
            }
        }

        public static NavStaticGrid BakeFromTerrain(
            ITerrainSampler sampler,
            float maxWalkSlopeDeg = 26f,
            float maxBuildSlopeDeg = 12f)
        {
            int w = sampler.GridWidth;
            int h = sampler.GridHeight;
            var grid = new NavStaticGrid(w, h);

            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    var pos = sampler.CellToWorld(x, z);
                    if (!sampler.PlayableBounds.Contains(pos.X, pos.Y))
                    {
                        grid.SetFlags(x, z, NavCellFlags.None);
                        continue;
                    }

                    float slope = sampler.SampleSlopeDeg(pos.X, pos.Y);
                    var waterZone = sampler.ClassifyWaterZone(pos.X, pos.Y);
                    NavCellFlags flags = NavCellFlags.None;

                    if (slope > maxWalkSlopeDeg)
                    {
                        flags |= NavCellFlags.Cliff | NavCellFlags.VisionBlocker;
                    }
                    else
                    {
                        switch (waterZone)
                        {
                            case WaterDepthZone.DryLand:
                                flags |= NavCellFlags.PassableLand | NavCellFlags.PassableAmphibious;
                                if (slope <= maxBuildSlopeDeg) flags |= NavCellFlags.BuildableLand;
                                else flags |= NavCellFlags.Ramp;
                                break;
                            case WaterDepthZone.FordWading:
                                flags |= NavCellFlags.PassableLand | NavCellFlags.PassableAmphibious;
                                break;
                            case WaterDepthZone.AmphibiousShore:
                                flags |= NavCellFlags.PassableAmphibious;
                                break;
                            case WaterDepthZone.DeepNaval:
                                flags |= NavCellFlags.PassableNaval | NavCellFlags.PassableAmphibious | NavCellFlags.BuildableWater;
                                break;
                        }
                    }

                    grid.SetFlags(x, z, flags);
                }
            }

            return grid;
        }
    }
}
