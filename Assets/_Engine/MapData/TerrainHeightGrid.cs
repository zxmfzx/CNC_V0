using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.MapData
{
    public enum WaterDepthZone
    {
        DryLand = 0,
        FordWading = 1,
        AmphibiousShore = 2,
        DeepNaval = 3
    }

    public interface ITerrainSampler
    {
        int GridWidth { get; }
        int GridHeight { get; }
        float WorldWidthMeters { get; }
        float WorldHeightMeters { get; }
        RectF PlayableBounds { get; }

        float SampleHeight(float worldX, float worldZ);
        float GetGridHeight(int cellX, int cellZ);
        Float3 SampleNormal(float worldX, float worldZ);
        float SampleSlopeDeg(float worldX, float worldZ);
        float SampleWaterLevel(float worldX, float worldZ);
        float SampleWaterDepth(float worldX, float worldZ);
        WaterDepthZone ClassifyWaterZone(float worldX, float worldZ);
        Int2 WorldToCell(float worldX, float worldZ);
        Float2 CellToWorld(int cellX, int cellZ);
    }

    /// <summary>
    /// Authoritative bilinear 16-bit heightmap sampler shared by terrain chunk meshes,
    /// decals, scatter placement, camera ground clearance, pathfinding, and ballistic impact checks.
    /// </summary>
    public sealed class TerrainHeightGrid : ITerrainSampler
    {
        private readonly ushort[] _heightsR16;
        private readonly float _minElev;
        private readonly float _elevSpan;
        private readonly float _seaLevel;
        private readonly bool _hasSea;
        private readonly float _fordMaxDepth;
        private readonly float _minNavalDraft;
        private readonly IReadOnlyList<MapWaterBodySpec> _waterBodies;
        private readonly float _halfW;
        private readonly float _halfH;

        public int GridWidth { get; }
        public int GridHeight { get; }
        public float WorldWidthMeters { get; }
        public float WorldHeightMeters { get; }
        public RectF PlayableBounds { get; }

        public TerrainHeightGrid(
            int gridWidth,
            int gridHeight,
            ushort[] heightsR16,
            MapBoundsSpec bounds,
            IReadOnlyList<MapWaterBodySpec> waterBodies = null)
        {
            if (gridWidth < 2 || gridHeight < 2)
            {
                throw new ArgumentOutOfRangeException(nameof(gridWidth), "Height grid must be at least 2x2.");
            }

            if (heightsR16 == null || heightsR16.Length != gridWidth * gridHeight)
            {
                throw new ArgumentException("Height buffer length must equal gridWidth * gridHeight.", nameof(heightsR16));
            }

            bounds ??= new MapBoundsSpec();
            GridWidth = gridWidth;
            GridHeight = gridHeight;
            _heightsR16 = heightsR16;
            WorldWidthMeters = bounds.WidthMeters;
            WorldHeightMeters = bounds.HeightMeters;
            _halfW = WorldWidthMeters * 0.5f;
            _halfH = WorldHeightMeters * 0.5f;
            PlayableBounds = bounds.ComputePlayableRect();
            _minElev = bounds.MinElevationMeters;
            _elevSpan = Math.Max(0.001f, bounds.MaxElevationMeters - bounds.MinElevationMeters);
            _seaLevel = bounds.WaterLevelMeters;
            _hasSea = bounds.HasWater;
            _fordMaxDepth = Math.Max(0.05f, bounds.FordMaxDepthMeters);
            _minNavalDraft = Math.Max(_fordMaxDepth + 0.1f, bounds.MinNavalDraftMeters);
            _waterBodies = waterBodies ?? Array.Empty<MapWaterBodySpec>();
        }

        public static TerrainHeightGrid FromLittleEndianBytes(
            int gridWidth,
            int gridHeight,
            byte[] rawBytes,
            MapBoundsSpec bounds,
            IReadOnlyList<MapWaterBodySpec> waterBodies = null)
        {
            int expectedBytes = gridWidth * gridHeight * 2;
            if (rawBytes == null || rawBytes.Length != expectedBytes)
            {
                throw new ArgumentException($"Expected {expectedBytes} bytes for {gridWidth}x{gridHeight} R16 heightmap, got {rawBytes?.Length ?? 0}.");
            }

            var heights = new ushort[gridWidth * gridHeight];
            Buffer.BlockCopy(rawBytes, 0, heights, 0, expectedBytes);
            return new TerrainHeightGrid(gridWidth, gridHeight, heights, bounds, waterBodies);
        }

        public float SampleHeight(float worldX, float worldZ)
        {
            float u = Clamp01((worldX + _halfW) / WorldWidthMeters);
            float v = Clamp01((worldZ + _halfH) / WorldHeightMeters);

            float gx = u * (GridWidth - 1);
            float gz = v * (GridHeight - 1);

            int x0 = (int)Math.Floor(gx);
            int z0 = (int)Math.Floor(gz);
            int x1 = Math.Min(x0 + 1, GridWidth - 1);
            int z1 = Math.Min(z0 + 1, GridHeight - 1);

            float tx = gx - x0;
            float tz = gz - z0;

            float h00 = SampleCellHeight(x0, z0);
            float h10 = SampleCellHeight(x1, z0);
            float h01 = SampleCellHeight(x0, z1);
            float h11 = SampleCellHeight(x1, z1);

            float hx0 = h00 + (h10 - h00) * tx;
            float hx1 = h01 + (h11 - h01) * tx;
            return hx0 + (hx1 - hx0) * tz;
        }

        public Float3 SampleNormal(float worldX, float worldZ)
        {
            float stepX = WorldWidthMeters / (GridWidth - 1);
            float stepZ = WorldHeightMeters / (GridHeight - 1);

            float hL = SampleHeight(worldX - stepX, worldZ);
            float hR = SampleHeight(worldX + stepX, worldZ);
            float hD = SampleHeight(worldX, worldZ - stepZ);
            float hU = SampleHeight(worldX, worldZ + stepZ);

            float dHdX = (hR - hL) / (2f * stepX);
            float dHdZ = (hU - hD) / (2f * stepZ);
            return new Float3(-dHdX, 1f, -dHdZ).Normalized();
        }

        public float SampleSlopeDeg(float worldX, float worldZ)
        {
            var n = SampleNormal(worldX, worldZ);
            float dotUp = Math.Max(-1f, Math.Min(1f, n.Y));
            return (float)(Math.Acos(dotUp) * (180.0 / Math.PI));
        }

        public float SampleWaterLevel(float worldX, float worldZ)
        {
            float bestLevel = _hasSea ? _seaLevel : float.NegativeInfinity;
            for (int i = 0; i < _waterBodies.Count; i++)
            {
                var body = _waterBodies[i];
                if (body.Bounds.Contains(worldX, worldZ) && body.WaterLevelMeters > bestLevel)
                {
                    bestLevel = body.WaterLevelMeters;
                }
            }
            return bestLevel;
        }

        public float SampleWaterDepth(float worldX, float worldZ)
        {
            float waterLevel = SampleWaterLevel(worldX, worldZ);
            if (float.IsNegativeInfinity(waterLevel))
            {
                return 0f;
            }

            float terrainH = SampleHeight(worldX, worldZ);
            return Math.Max(0f, waterLevel - terrainH);
        }

        public WaterDepthZone ClassifyWaterZone(float worldX, float worldZ)
        {
            float depth = SampleWaterDepth(worldX, worldZ);
            if (depth <= 0.001f) return WaterDepthZone.DryLand;
            if (depth <= _fordMaxDepth) return WaterDepthZone.FordWading;
            if (depth < _minNavalDraft) return WaterDepthZone.AmphibiousShore;
            return WaterDepthZone.DeepNaval;
        }

        public Int2 WorldToCell(float worldX, float worldZ)
        {
            float u = Clamp01((worldX + _halfW) / WorldWidthMeters);
            float v = Clamp01((worldZ + _halfH) / WorldHeightMeters);
            int cx = Math.Min(GridWidth - 1, (int)Math.Floor(u * GridWidth));
            int cz = Math.Min(GridHeight - 1, (int)Math.Floor(v * GridHeight));
            return new Int2(cx, cz);
        }

        public Float2 CellToWorld(int cellX, int cellZ)
        {
            float u = (cellX + 0.5f) / GridWidth;
            float v = (cellZ + 0.5f) / GridHeight;
            return new Float2(u * WorldWidthMeters - _halfW, v * WorldHeightMeters - _halfH);
        }

        public float GetGridHeight(int cellX, int cellZ)
        {
            int cx = Math.Max(0, Math.Min(GridWidth - 1, cellX));
            int cz = Math.Max(0, Math.Min(GridHeight - 1, cellZ));
            return SampleCellHeight(cx, cz);
        }

        private float SampleCellHeight(int x, int z)
        {
            ushort raw = _heightsR16[z * GridWidth + x];
            return _minElev + (raw / 65535f) * _elevSpan;
        }

        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
    }
}
