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
        public const byte MaxClearance = 15;
        public const float MinSurfaceCostFactor = 0.83f;

        private readonly NavCellFlags[] _flags;
        private readonly byte[] _surfaceIds;
        private readonly bool[] _occupiedByBuilding;
        private readonly ushort[] _oreBlockCounts;
        private readonly ushort[] _hardObstacleCounts;
        private readonly ushort[] _softObstacleCounts;
        private readonly ushort[] _destroyedBridgeCounts;
        private readonly byte[] _clearanceLand;
        private readonly byte[] _clearanceNaval;
        private readonly byte[] _clearanceAmphibious;
        private readonly float[] _surfaceCostFactors = new float[256];
        private bool _fullClearanceDirty = true;
        private bool _hasPartialDirtyRect;
        private int _dirtyMinX;
        private int _dirtyMinZ;
        private int _dirtyMaxX;
        private int _dirtyMaxZ;
        private NavChunkGraph _chunkGraph;
        private readonly List<string> _surfacePalette = new List<string> { "Default" };
        private readonly Dictionary<string, byte> _surfaceTagToId =
            new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase) { ["Default"] = 0 };

        private static int s_nextInstanceId;

        public int Width { get; }
        public int Height { get; }
        public int InstanceId { get; } = System.Threading.Interlocked.Increment(ref s_nextInstanceId);
        public int TopologyVersion { get; private set; } = 1;
        public NavChunkGraph ChunkGraph
        {
            get
            {
                EnsureClearanceBuilt();
                return _chunkGraph ?? (_chunkGraph = new NavChunkGraph(this));
            }
        }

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
            _oreBlockCounts = new ushort[total];
            _hardObstacleCounts = new ushort[total];
            _softObstacleCounts = new ushort[total];
            _destroyedBridgeCounts = new ushort[total];
            _clearanceLand = new byte[total];
            _clearanceNaval = new byte[total];
            _clearanceAmphibious = new byte[total];
            for (int i = 0; i < _surfaceCostFactors.Length; i++) _surfaceCostFactors[i] = 1.0f;
        }

        public bool InBounds(int x, int z) => x >= 0 && x < Width && z >= 0 && z < Height;

        public NavCellFlags GetFlags(int x, int z) => InBounds(x, z) ? _flags[z * Width + x] : NavCellFlags.None;

        public void SetFlags(int x, int z, NavCellFlags value)
        {
            if (InBounds(x, z))
            {
                int idx = z * Width + x;
                if (_flags[idx] != value)
                {
                    _flags[idx] = value;
                    TopologyVersion++;
                    if (!_fullClearanceDirty)
                    {
                        MarkClearanceRectDirty(x, z, x, z);
                    }
                }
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
            _surfaceCostFactors[id] = ComputeSurfaceCostFactor(surfaceTag);
            return id;
        }

        private static float ComputeSurfaceCostFactor(string surfaceTag)
        {
            if (string.Equals(surfaceTag, "Road", StringComparison.OrdinalIgnoreCase)) return MinSurfaceCostFactor;
            if (string.Equals(surfaceTag, "Snow", StringComparison.OrdinalIgnoreCase)) return 1.08f;
            if (string.Equals(surfaceTag, "ForestCover", StringComparison.OrdinalIgnoreCase)) return 1.16f;
            if (string.Equals(surfaceTag, "Mud", StringComparison.OrdinalIgnoreCase)) return 1.32f;
            if (string.Equals(surfaceTag, "RadiationZone", StringComparison.OrdinalIgnoreCase)) return 2.40f;
            return 1.0f;
        }

        public float GetMovementCostFactor(int x, int z) => InBounds(x, z) ? _surfaceCostFactors[_surfaceIds[z * Width + x]] : 1.0f;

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

        public bool IsBlockedByOre(int x, int z) => InBounds(x, z) && _oreBlockCounts[z * Width + x] > 0;
        public bool IsBlockedByHardObstacle(int x, int z) => InBounds(x, z) && _hardObstacleCounts[z * Width + x] > 0;
        public bool IsBlockedBySoftObstacle(int x, int z) => InBounds(x, z) && _softObstacleCounts[z * Width + x] > 0;
        public bool IsDestroyedBridgeCell(int x, int z) => InBounds(x, z) && _destroyedBridgeCounts[z * Width + x] > 0;

        public void AddHardObstacleBlock(Int2 centerCell, int footprintW, int footprintH, int delta)
        {
            if (delta == 0) return;
            int startX = centerCell.X - footprintW / 2;
            int startZ = centerCell.Y - footprintH / 2;
            bool changed = false;
            for (int dz = 0; dz < footprintH; dz++)
            {
                for (int dx = 0; dx < footprintW; dx++)
                {
                    int cx = startX + dx;
                    int cz = startZ + dz;
                    if (!InBounds(cx, cz)) continue;
                    int idx = cz * Width + cx;
                    bool wasBlocked = _hardObstacleCounts[idx] > 0;
                    int next = _hardObstacleCounts[idx] + delta;
                    _hardObstacleCounts[idx] = (ushort)(next < 0 ? 0 : (next > ushort.MaxValue ? ushort.MaxValue : next));
                    if (wasBlocked != (_hardObstacleCounts[idx] > 0)) changed = true;
                }
            }
            if (changed)
            {
                TopologyVersion++;
                if (!_fullClearanceDirty)
                {
                    MarkClearanceRectDirty(startX, startZ, startX + footprintW - 1, startZ + footprintH - 1);
                }
            }
        }

        public void AddSoftObstacleBlock(Int2 centerCell, int footprintW, int footprintH, int delta)
        {
            if (delta == 0) return;
            int startX = centerCell.X - footprintW / 2;
            int startZ = centerCell.Y - footprintH / 2;
            for (int dz = 0; dz < footprintH; dz++)
            {
                for (int dx = 0; dx < footprintW; dx++)
                {
                    int cx = startX + dx;
                    int cz = startZ + dz;
                    if (!InBounds(cx, cz)) continue;
                    int idx = cz * Width + cx;
                    int next = _softObstacleCounts[idx] + delta;
                    _softObstacleCounts[idx] = (ushort)(next < 0 ? 0 : (next > ushort.MaxValue ? ushort.MaxValue : next));
                }
            }
        }

        public bool HasObstacleInFootprint(Int2 centerCell, int footprintW, int footprintH)
        {
            int startX = centerCell.X - footprintW / 2;
            int startZ = centerCell.Y - footprintH / 2;
            for (int dz = 0; dz < footprintH; dz++)
            {
                for (int dx = 0; dx < footprintW; dx++)
                {
                    int cx = startX + dx;
                    int cz = startZ + dz;
                    if (!InBounds(cx, cz)) continue;
                    int idx = cz * Width + cx;
                    if (_hardObstacleCounts[idx] > 0 || _softObstacleCounts[idx] > 0) return true;
                }
            }
            return false;
        }

        public void SetBridgeCellsDestroyed(int minX, int minZ, int maxX, int maxZ, Func<int, int, bool> cellPredicate, bool destroyed)
        {
            int x0 = Math.Max(0, minX);
            int z0 = Math.Max(0, minZ);
            int x1 = Math.Min(Width - 1, maxX);
            int z1 = Math.Min(Height - 1, maxZ);
            bool changed = false;
            int delta = destroyed ? 1 : -1;

            for (int cz = z0; cz <= z1; cz++)
            {
                for (int cx = x0; cx <= x1; cx++)
                {
                    if (cellPredicate != null && !cellPredicate(cx, cz)) continue;
                    int idx = cz * Width + cx;
                    bool wasDestroyed = _destroyedBridgeCounts[idx] > 0;
                    int next = _destroyedBridgeCounts[idx] + delta;
                    _destroyedBridgeCounts[idx] = (ushort)(next < 0 ? 0 : (next > ushort.MaxValue ? ushort.MaxValue : next));
                    if (wasDestroyed != (_destroyedBridgeCounts[idx] > 0)) changed = true;
                }
            }

            if (changed)
            {
                TopologyVersion++;
                if (!_fullClearanceDirty)
                {
                    MarkClearanceRectDirty(x0, z0, x1, z1);
                }
            }
        }

        public void AddOreFootprintBlock(Int2 centerCell, int footprintW, int footprintH, int delta)
        {
            if (delta == 0) return;
            int startX = centerCell.X - footprintW / 2;
            int startZ = centerCell.Y - footprintH / 2;
            for (int dz = 0; dz < footprintH; dz++)
            {
                for (int dx = 0; dx < footprintW; dx++)
                {
                    int cx = startX + dx;
                    int cz = startZ + dz;
                    if (!InBounds(cx, cz)) continue;
                    int idx = cz * Width + cx;
                    int next = _oreBlockCounts[idx] + delta;
                    _oreBlockCounts[idx] = (ushort)(next < 0 ? 0 : (next > ushort.MaxValue ? ushort.MaxValue : next));
                }
            }
        }

        public bool HasOreInFootprint(Int2 centerCell, int footprintW, int footprintH)
        {
            int startX = centerCell.X - footprintW / 2;
            int startZ = centerCell.Y - footprintH / 2;
            for (int dz = 0; dz < footprintH; dz++)
            {
                for (int dx = 0; dx < footprintW; dx++)
                {
                    int cx = startX + dx;
                    int cz = startZ + dz;
                    if (InBounds(cx, cz) && _oreBlockCounts[cz * Width + cx] > 0) return true;
                }
            }
            return false;
        }

        public void SetFootprintOccupied(Int2 centerCell, int footprintW, int footprintH, bool occupied)
        {
            int startX = centerCell.X - footprintW / 2;
            int startZ = centerCell.Y - footprintH / 2;
            bool changed = false;
            for (int dz = 0; dz < footprintH; dz++)
            {
                for (int dx = 0; dx < footprintW; dx++)
                {
                    int cx = startX + dx;
                    int cz = startZ + dz;
                    if (InBounds(cx, cz))
                    {
                        int idx = cz * Width + cx;
                        if (_occupiedByBuilding[idx] != occupied)
                        {
                            _occupiedByBuilding[idx] = occupied;
                            changed = true;
                        }
                    }
                }
            }
            if (changed)
            {
                TopologyVersion++;
                if (!_fullClearanceDirty)
                {
                    MarkClearanceRectDirty(startX, startZ, startX + footprintW - 1, startZ + footprintH - 1);
                }
            }
        }

        private void MarkClearanceRectDirty(int rawMinX, int rawMinZ, int rawMaxX, int rawMaxZ)
        {
            const int Pad = MaxClearance + 2;
            int minX = Math.Max(0, rawMinX - Pad);
            int minZ = Math.Max(0, rawMinZ - Pad);
            int maxX = Math.Min(Width - 1, rawMaxX + Pad);
            int maxZ = Math.Min(Height - 1, rawMaxZ + Pad);

            if (!_hasPartialDirtyRect)
            {
                _dirtyMinX = minX;
                _dirtyMinZ = minZ;
                _dirtyMaxX = maxX;
                _dirtyMaxZ = maxZ;
                _hasPartialDirtyRect = true;
            }
            else
            {
                if (minX < _dirtyMinX) _dirtyMinX = minX;
                if (minZ < _dirtyMinZ) _dirtyMinZ = minZ;
                if (maxX > _dirtyMaxX) _dirtyMaxX = maxX;
                if (maxZ > _dirtyMaxZ) _dirtyMaxZ = maxZ;
            }

            _chunkGraph?.InvalidateCellRect(minX, minZ, maxX, maxZ);
        }

        /// <summary>
        /// Computes required integer clearance cells from unit physical footprint radius and map cell size.
        /// Infantry (~0.8m) -> 1 cell (passes 1m/2m alleys), medium tanks (~2.2m) -> 2 cells, heavy/MCV (~2.8m) -> 3 cells on 1m grids.
        /// </summary>
        public static int ComputeUnitClearanceCells(float footprintRadiusMeters, float cellSizeMeters)
        {
            float cs = Math.Max(0.25f, cellSizeMeters);
            if (footprintRadiusMeters <= 0.01f) return 1;
            return Math.Max(1, Math.Min(4, (int)Math.Floor(Math.Max(0f, footprintRadiusMeters - 0.35f) / cs) + 1));
        }

        public int GetClearance(int x, int z, string domain)
        {
            if (!InBounds(x, z)) return 0;
            if (string.Equals(domain, "Air", StringComparison.OrdinalIgnoreCase)) return MaxClearance;

            EnsureClearanceBuilt();
            int idx = z * Width + x;
            if (string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase))
                return _clearanceNaval[idx];
            if (string.Equals(domain, "Amphibious", StringComparison.OrdinalIgnoreCase))
                return _clearanceAmphibious[idx];
            return _clearanceLand[idx];
        }

        public bool IsPassableWithClearance(int x, int z, string domain, int requiredClearanceCells = 1)
        {
            int req = Math.Max(1, Math.Min(MaxClearance, requiredClearanceCells));
            return GetClearance(x, z, domain) >= req;
        }

        internal void EnsureClearanceBuilt()
        {
            if (_fullClearanceDirty)
            {
                BuildDomainClearance(_clearanceLand, NavCellFlags.PassableLand);
                BuildDomainClearance(_clearanceNaval, NavCellFlags.PassableNaval);
                BuildDomainClearance(_clearanceAmphibious, NavCellFlags.PassableLand | NavCellFlags.PassableNaval | NavCellFlags.PassableAmphibious);
                _fullClearanceDirty = false;
                _hasPartialDirtyRect = false;
                return;
            }

            if (!_hasPartialDirtyRect) return;

            UpdateDomainClearanceWindow(_clearanceLand, NavCellFlags.PassableLand, _dirtyMinX, _dirtyMinZ, _dirtyMaxX, _dirtyMaxZ);
            UpdateDomainClearanceWindow(_clearanceNaval, NavCellFlags.PassableNaval, _dirtyMinX, _dirtyMinZ, _dirtyMaxX, _dirtyMaxZ);
            UpdateDomainClearanceWindow(
                _clearanceAmphibious,
                NavCellFlags.PassableLand | NavCellFlags.PassableNaval | NavCellFlags.PassableAmphibious,
                _dirtyMinX, _dirtyMinZ, _dirtyMaxX, _dirtyMaxZ);
            _hasPartialDirtyRect = false;
        }

        private void BuildDomainClearance(byte[] dst, NavCellFlags domainMask)
        {
            UpdateDomainClearanceWindow(dst, domainMask, 0, 0, Width - 1, Height - 1);
        }

        private void UpdateDomainClearanceWindow(byte[] dst, NavCellFlags domainMask, int minX, int minZ, int maxX, int maxZ)
        {
            int w = Width;
            int h = Height;
            minX = Math.Max(0, minX);
            minZ = Math.Max(0, minZ);
            maxX = Math.Min(w - 1, maxX);
            maxZ = Math.Min(h - 1, maxZ);

            for (int z = minZ; z <= maxZ; z++)
            {
                int row = z * w;
                bool borderZ = z == 0 || z == h - 1;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = row + x;
                    bool isLandOnlyMask = domainMask == NavCellFlags.PassableLand;
                    bool blockedByBridge = isLandOnlyMask && _destroyedBridgeCounts[idx] > 0;
                    if (_occupiedByBuilding[idx] || _hardObstacleCounts[idx] > 0 || blockedByBridge || (_flags[idx] & domainMask) == 0)
                    {
                        dst[idx] = 0;
                        continue;
                    }
                    if (borderZ || x == 0 || x == w - 1)
                    {
                        dst[idx] = 1;
                        continue;
                    }

                    int m = dst[idx - 1];
                    int up = dst[idx - w];
                    int ul = dst[idx - w - 1];
                    int ur = dst[idx - w + 1];
                    if (up < m) m = up;
                    if (ul < m) m = ul;
                    if (ur < m) m = ur;
                    int val = m + 1;
                    dst[idx] = (byte)(val > MaxClearance ? MaxClearance : val);
                }
            }

            for (int z = maxZ; z >= minZ; z--)
            {
                int row = z * w;
                bool maxBorderZ = z == h - 1;
                for (int x = maxX; x >= minX; x--)
                {
                    int idx = row + x;
                    byte cur = dst[idx];
                    if (cur <= 1 || maxBorderZ || x == w - 1 || x == 0 || z == 0) continue;

                    int m = dst[idx + 1];
                    int dn = dst[idx + w];
                    int dl = dst[idx + w - 1];
                    int dr = dst[idx + w + 1];
                    if (dn < m) m = dn;
                    if (dl < m) m = dl;
                    if (dr < m) m = dr;
                    int val = m + 1;
                    if (val < cur) dst[idx] = (byte)val;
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

            int idx = z * Width + x;
            if (_occupiedByBuilding[idx] || _hardObstacleCounts[idx] > 0)
            {
                return false;
            }

            var f = _flags[idx];
            if (string.Equals(domain, "Naval", StringComparison.OrdinalIgnoreCase))
                return (f & NavCellFlags.PassableNaval) != 0;
            if (string.Equals(domain, "Amphibious", StringComparison.OrdinalIgnoreCase))
                return (f & (NavCellFlags.PassableLand | NavCellFlags.PassableNaval | NavCellFlags.PassableAmphibious)) != 0;
            if (_destroyedBridgeCounts[idx] > 0) return false;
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
                    if (_occupiedByBuilding[idx] || _oreBlockCounts[idx] > 0 || _hardObstacleCounts[idx] > 0 || _softObstacleCounts[idx] > 0 || _destroyedBridgeCounts[idx] > 0) return false;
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
