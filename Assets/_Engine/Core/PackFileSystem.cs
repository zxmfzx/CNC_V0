using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Cnc.Core
{
    public sealed class PackManifest
    {
        [JsonProperty("schemaVersion")]
        public int SchemaVersion { get; }

        [JsonProperty("id")]
        public string Id { get; }

        [JsonProperty("displayName")]
        public string DisplayName { get; }

        [JsonProperty("priority")]
        public int Priority { get; }

        [JsonConstructor]
        public PackManifest(int schemaVersion, string id, string displayName, int priority)
        {
            SchemaVersion = schemaVersion;
            Id = id ?? string.Empty;
            DisplayName = string.IsNullOrEmpty(displayName) ? Id : displayName;
            Priority = priority;
        }
    }

    public sealed class MountedPack
    {
        public PackManifest Manifest { get; }
        public string DirectoryPath { get; }
        public string FolderName { get; }

        public MountedPack(PackManifest manifest, string directoryPath, string folderName)
        {
            Manifest = manifest;
            DirectoryPath = directoryPath;
            FolderName = folderName;
        }
    }

    public readonly struct PackFileLayer
    {
        public readonly MountedPack Pack;
        public readonly string VirtualRelativePath;
        public readonly string AbsolutePath;

        public PackFileLayer(MountedPack pack, string virtualRelativePath, string absolutePath)
        {
            Pack = pack;
            VirtualRelativePath = virtualRelativePath;
            AbsolutePath = absolutePath;
        }
    }

    /// <summary>
    /// Priority-ordered virtual filesystem over external ContentPacks/ (completely outside Assets/, zero .meta).
    /// Higher priority packs override lower priority packs (e.g. 00_base &lt; 10_hd_override &lt; 20_mod).
    /// </summary>
    public sealed class PackFileSystem
    {
        public const string PackUriPrefix = "pack://";

        private readonly List<MountedPack> _packs = new List<MountedPack>();

        public string RootDirectory { get; }
        public IReadOnlyList<MountedPack> MountedPacks => _packs;

        public PackFileSystem(string contentPacksRoot, DiagnosticSink diagnostics = null)
        {
            RootDirectory = string.IsNullOrEmpty(contentPacksRoot)
                ? string.Empty
                : Path.GetFullPath(contentPacksRoot);
            Rescan(diagnostics);
        }

        public void Rescan(DiagnosticSink diagnostics = null)
        {
            _packs.Clear();
            if (string.IsNullOrEmpty(RootDirectory) || !Directory.Exists(RootDirectory))
            {
                diagnostics?.Error(
                    CncErrorCodes.PackRootMissing,
                    RootDirectory,
                    "ContentPacks root directory does not exist.");
                return;
            }

            var subDirs = Directory.GetDirectories(RootDirectory);
            var discovered = new List<MountedPack>();
            for (int i = 0; i < subDirs.Length; i++)
            {
                string dir = subDirs[i];
                string folderName = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(folderName) || folderName.StartsWith("_", StringComparison.Ordinal))
                {
                    continue;
                }

                string manifestPath = Path.Combine(dir, "pack.json");
                if (!File.Exists(manifestPath))
                {
                    continue;
                }

                try
                {
                    string json = ReadTextShared(manifestPath);
                    var manifest = JsonConvert.DeserializeObject<PackManifest>(json);
                    if (manifest == null || string.IsNullOrWhiteSpace(manifest.Id))
                    {
                        diagnostics?.Error(
                            CncErrorCodes.PackManifestInvalid,
                            manifestPath,
                            "pack.json is missing a valid 'id'.");
                        continue;
                    }

                    discovered.Add(new MountedPack(manifest, dir, folderName));
                }
                catch (Exception ex)
                {
                    diagnostics?.Error(
                        CncErrorCodes.PackManifestInvalid,
                        manifestPath,
                        $"Failed to parse pack.json: {ex.Message}");
                }
            }

            discovered.Sort((a, b) =>
            {
                int p = a.Manifest.Priority.CompareTo(b.Manifest.Priority);
                return p != 0 ? p : string.CompareOrdinal(a.FolderName, b.FolderName);
            });

            _packs.AddRange(discovered);
        }

        public static string NormalizeRelativePath(string uriOrRelativePath)
        {
            if (string.IsNullOrWhiteSpace(uriOrRelativePath))
            {
                return string.Empty;
            }

            string trimmed = uriOrRelativePath.Trim();
            if (trimmed.StartsWith(PackUriPrefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(PackUriPrefix.Length);
            }

            trimmed = trimmed.Replace('\\', '/').TrimStart('/');
            if (trimmed.Contains("..", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Path traversal is forbidden in pack URI: '{uriOrRelativePath}'.");
            }

            return trimmed;
        }

        public bool TryResolvePhysicalPath(string uriOrRelativePath, out string absolutePath)
        {
            absolutePath = null;
            string rel = NormalizeRelativePath(uriOrRelativePath);
            if (string.IsNullOrEmpty(rel))
            {
                return false;
            }

            // Highest priority pack wins.
            for (int i = _packs.Count - 1; i >= 0; i--)
            {
                string candidate = Path.Combine(_packs[i].DirectoryPath, rel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate))
                {
                    absolutePath = candidate;
                    return true;
                }
            }

            return false;
        }

        public string ResolvePhysicalPathOrNull(string uriOrRelativePath)
        {
            return TryResolvePhysicalPath(uriOrRelativePath, out var path) ? path : null;
        }

        /// <summary>
        /// Enumerates all overlay layers (lowest priority to highest priority) for files matching
        /// a subfolder and search pattern, grouped by their normalized virtual relative path.
        /// </summary>
        public Dictionary<string, List<PackFileLayer>> EnumerateLayeredFiles(
            string subDirectory,
            string searchPattern,
            SearchOption searchOption = SearchOption.AllDirectories)
        {
            var result = new Dictionary<string, List<PackFileLayer>>(StringComparer.OrdinalIgnoreCase);
            string normalizedSub = NormalizeRelativePath(subDirectory);

            for (int i = 0; i < _packs.Count; i++)
            {
                var pack = _packs[i];
                string searchRoot = string.IsNullOrEmpty(normalizedSub)
                    ? pack.DirectoryPath
                    : Path.Combine(pack.DirectoryPath, normalizedSub.Replace('/', Path.DirectorySeparatorChar));

                if (!Directory.Exists(searchRoot))
                {
                    continue;
                }

                var files = Directory.GetFiles(searchRoot, searchPattern, searchOption);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);

                for (int f = 0; f < files.Length; f++)
                {
                    string abs = files[f];
                    if (abs.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rel = Path.GetRelativePath(pack.DirectoryPath, abs).Replace('\\', '/');
                    if (!result.TryGetValue(rel, out var layers))
                    {
                        layers = new List<PackFileLayer>(2);
                        result[rel] = layers;
                    }

                    layers.Add(new PackFileLayer(pack, rel, abs));
                }
            }

            return result;
        }

        /// <summary>
        /// Loads JSON files across all packs, grouping overlays by logical JSON "id" (or filename stem)
        /// in ascending pack priority order.
        /// </summary>
        public Dictionary<string, List<(string SourcePath, JObject Document)>> LoadLayeredJsonDocuments(
            string subDirectory,
            string searchPattern,
            DiagnosticSink diagnostics = null,
            SearchOption searchOption = SearchOption.AllDirectories)
        {
            var byId = new Dictionary<string, List<(string, JObject)>>(StringComparer.OrdinalIgnoreCase);
            var layeredFiles = EnumerateLayeredFiles(subDirectory, searchPattern, searchOption);

            foreach (var kvp in layeredFiles.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var layers = kvp.Value;
                for (int i = 0; i < layers.Count; i++)
                {
                    var layer = layers[i];
                    try
                    {
                        string text = ReadTextShared(layer.AbsolutePath);
                        var jObj = JObject.Parse(text);
                        string id = jObj.Value<string>("id");
                        if (string.IsNullOrWhiteSpace(id))
                        {
                            id = GetStemFromRelativePath(layer.VirtualRelativePath);
                            jObj["id"] = id;
                        }

                        if (!byId.TryGetValue(id, out var docList))
                        {
                            docList = new List<(string, JObject)>(2);
                            byId[id] = docList;
                        }

                        docList.Add((layer.AbsolutePath, jObj));
                    }
                    catch (Exception ex)
                    {
                        diagnostics?.Error(
                            CncErrorCodes.JsonParseFailed,
                            layer.AbsolutePath,
                            $"Failed to parse JSON: {ex.Message}");
                    }
                }
            }

            return byId;
        }

        public static string ReadTextShared(string path, int maxRetries = 3)
        {
            Exception lastError = null;
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    return reader.ReadToEnd();
                }
                catch (IOException ex)
                {
                    lastError = ex;
                    if (attempt + 1 < maxRetries)
                    {
                        System.Threading.Thread.Sleep(5 * (attempt + 1));
                    }
                }
            }

            throw lastError ?? new IOException($"Unable to read file '{path}'.");
        }

        public static byte[] ReadBytesShared(string path, int maxRetries = 3)
        {
            Exception lastError = null;
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var ms = new MemoryStream((int)stream.Length);
                    stream.CopyTo(ms);
                    return ms.ToArray();
                }
                catch (IOException ex)
                {
                    lastError = ex;
                    if (attempt + 1 < maxRetries)
                    {
                        System.Threading.Thread.Sleep(5 * (attempt + 1));
                    }
                }
            }

            throw lastError ?? new IOException($"Unable to read file '{path}'.");
        }

        private static string GetStemFromRelativePath(string virtualRelativePath)
        {
            string fileName = Path.GetFileName(virtualRelativePath);
            int dot = fileName.IndexOf('.');
            return dot > 0 ? fileName.Substring(0, dot) : fileName;
        }
    }
}
