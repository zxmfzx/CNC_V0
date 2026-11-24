using System;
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

        public byte GetSurfaceId(int x, int z) => InBounds(x, z) ? _surfaceIds[z * Width + x] : (byte)0;

        public void SetSurfaceId(int x, int z, byte surfaceId)
        {
            if (InBounds(x, z))
            {
                _surfaceIds[z * Width + x] = surfaceId;
            }
        }

        public bool IsPassable(int x, int z, string domain)
        {
            var f = GetFlags(x, z);
            if (string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase))
                return (f & NavCellFlags.PassableNaval) != 0;
            if (string.Equals(domain, "Amphibious", StringComparison.OrdinalIgnoreCase))
                return (f & (NavCellFlags.PassableLand | NavCellFlags.PassableNaval | NavCellFlags.PassableAmphibious)) != 0;
            if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase))
                return InBounds(x, z);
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
                    var f = _flags[cz * Width + cx];
                    if ((f & required) == 0 || (f & NavCellFlags.Cliff) != 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Derives default passability &amp; buildability masks directly from a height grid and slope limits.
        /// </summary>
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
