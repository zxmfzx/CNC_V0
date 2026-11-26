using System;
using System.IO;
using Cnc.Core;
using Newtonsoft.Json.Linq;

namespace Cnc.MapData
{
    public sealed class LoadedMapPackage
    {
        public MapSpec Spec { get; }
        public TerrainHeightGrid Terrain { get; }
        public NavStaticGrid Nav { get; }
        public TacticalTopologyAnalyzer Topology { get; }
        public string MapFolderRelative { get; }
        public SynthesizedSplatData SynthesizedSplat { get; }

        public LoadedMapPackage(
            MapSpec spec,
            TerrainHeightGrid terrain,
            NavStaticGrid nav,
            TacticalTopologyAnalyzer topology,
            string mapFolderRelative,
            SynthesizedSplatData synthesizedSplat = null)
        {
            Spec = spec ?? throw new ArgumentNullException(nameof(spec));
            Terrain = terrain ?? throw new ArgumentNullException(nameof(terrain));
            Nav = nav ?? throw new ArgumentNullException(nameof(nav));
            Topology = topology ?? throw new ArgumentNullException(nameof(topology));
            MapFolderRelative = mapFolderRelative ?? string.Empty;
            SynthesizedSplat = synthesizedSplat;
        }
    }

    /// <summary>
    /// Pure data-layer loader that reads maps/&lt;map_id&gt;/map.json from PackFileSystem.
    /// When MapSpec.Generator.Enabled is true, synthesizes terrain, nav grid, and biome splat purely in C#.
    /// Otherwise loads binary heightmap.bytes / nav_static.bytes with full 16-bit NavCellFlags support.
    /// </summary>
    public static class MapPackageLoader
    {
        public static LoadedMapPackage Load(
            PackFileSystem fs,
            string mapId,
            DiagnosticSink diagnostics = null)
        {
            if (fs == null) throw new ArgumentNullException(nameof(fs));
            if (string.IsNullOrWhiteSpace(mapId)) throw new ArgumentException("mapId is required.", nameof(mapId));

            string mapSubDir = $"maps/{mapId}";
            var layered = fs.LoadLayeredJsonDocuments(mapSubDir, "map.json", diagnostics, SearchOption.TopDirectoryOnly);
            if (layered.Count == 0)
            {
                diagnostics?.Error(
                    CncErrorCodes.MapDataMissing,
                    mapSubDir,
                    $"Map manifest '{mapSubDir}/map.json' not found in any mounted ContentPack.");
                return null;
            }

            var resolved = JObjectDeepMerger.ResolveAll(layered, diagnostics);
            JObject mapDoc = null;
            foreach (var kvp in resolved)
            {
                mapDoc = kvp.Value;
                break;
            }

            var spec = SchemaValidator.ValidateAndDeserialize<MapSpec>(mapDoc, $"{mapSubDir}/map.json", diagnostics);
            if (spec == null)
            {
                return null;
            }

            var bounds = spec.Bounds ?? new MapBoundsSpec();
            var topology = new TacticalTopologyAnalyzer(bounds, spec.TacticalTopology);

            // Parametric synthesis path (100% JSON parameter-driven, instant biome reskinning!)
            if (spec.Generator != null && spec.Generator.Enabled)
            {
                var synth = ParametricMapSynthesizer.Synthesize(spec);
                return new LoadedMapPackage(spec, synth.Terrain, synth.Nav, topology, mapSubDir, synth.Splat);
            }

            float cellSize = Math.Max(0.25f, bounds.CellSizeMeters);
            int gridW = Math.Max(2, (int)Math.Round(bounds.WidthMeters / cellSize));
            int gridH = Math.Max(2, (int)Math.Round(bounds.HeightMeters / cellSize));

            TerrainHeightGrid terrain;
            string heightRel = CombineVirtual(mapSubDir, spec.DataFiles?.Heightmap ?? "heightmap.bytes");
            if (fs.TryResolvePhysicalPath(heightRel, out string heightAbs))
            {
                byte[] raw = PackFileSystem.ReadBytesShared(heightAbs);
                int expectedBytes = gridW * gridH * 2;
                if (raw.Length == expectedBytes)
                {
                    terrain = TerrainHeightGrid.FromLittleEndianBytes(gridW, gridH, raw, bounds, spec.WaterBodies);
                }
                else
                {
                    int inferredSide = (int)Math.Round(Math.Sqrt(raw.Length / 2.0));
                    if (inferredSide * inferredSide * 2 == raw.Length && inferredSide >= 2)
                    {
                        gridW = inferredSide;
                        gridH = inferredSide;
                        terrain = TerrainHeightGrid.FromLittleEndianBytes(gridW, gridH, raw, bounds, spec.WaterBodies);
                    }
                    else
                    {
                        diagnostics?.Warning(
                            CncErrorCodes.MapDataMissing,
                            heightAbs,
                            $"Heightmap size mismatch ({raw.Length} bytes, expected {expectedBytes}). Using flat fallback.");
                        terrain = new TerrainHeightGrid(gridW, gridH, new ushort[gridW * gridH], bounds, spec.WaterBodies);
                    }
                }
            }
            else
            {
                diagnostics?.Warning(
                    CncErrorCodes.MapDataMissing,
                    heightRel,
                    "Heightmap binary missing. Using flat fallback grid.");
                terrain = new TerrainHeightGrid(gridW, gridH, new ushort[gridW * gridH], bounds, spec.WaterBodies);
            }

            NavStaticGrid nav = null;
            string navRel = CombineVirtual(mapSubDir, spec.DataFiles?.NavGrid ?? "nav_static.bytes");
            if (fs.TryResolvePhysicalPath(navRel, out string navAbs))
            {
                byte[] navRaw = PackFileSystem.ReadBytesShared(navAbs);
                int cells = terrain.GridWidth * terrain.GridHeight;
                if (navRaw.Length == cells * 3)
                {
                    // Full 16-bit NavCellFlags + 8-bit surfaceId
                    var flags = new NavCellFlags[cells];
                    var surfaces = new byte[cells];
                    for (int i = 0; i < cells; i++)
                    {
                        ushort rawFlags = (ushort)(navRaw[i * 3] | (navRaw[i * 3 + 1] << 8));
                        flags[i] = (NavCellFlags)rawFlags;
                        surfaces[i] = navRaw[i * 3 + 2];
                    }
                    nav = new NavStaticGrid(terrain.GridWidth, terrain.GridHeight, flags, surfaces);
                }
                else if (navRaw.Length == cells * 2)
                {
                    // Legacy 2-byte format (low 8-bit flags + surfaceId)
                    var flags = new NavCellFlags[cells];
                    var surfaces = new byte[cells];
                    for (int i = 0; i < cells; i++)
                    {
                        flags[i] = (NavCellFlags)navRaw[i * 2];
                        surfaces[i] = navRaw[i * 2 + 1];
                    }
                    nav = new NavStaticGrid(terrain.GridWidth, terrain.GridHeight, flags, surfaces);
                }
            }

            nav ??= NavStaticGrid.BakeFromTerrain(terrain);
            if (spec.Roads != null)
            {
                for (int i = 0; i < spec.Roads.Count; i++)
                {
                    nav.StampRoadCorridor(terrain, spec.Roads[i]);
                }
            }

            return new LoadedMapPackage(spec, terrain, nav, topology, mapSubDir);
        }

        public static string CombineVirtual(string folder, string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;
            if (fileName.StartsWith(PackFileSystem.PackUriPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return fileName;
            }
            return $"{folder.TrimEnd('/')}/{fileName.TrimStart('/')}";
        }
    }
}
