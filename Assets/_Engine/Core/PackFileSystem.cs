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
        public string FullDirectoryPathWithSep { get; }
        public string FolderName { get; }

        public MountedPack(PackManifest manifest, string directoryPath, string folderName)
        {
            Manifest = manifest;
            DirectoryPath = Path.GetFullPath(directoryPath);
            FullDirectoryPathWithSep = DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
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
    /// Enforces strict sandbox containment so no pack URI can traverse or root outside its mounted pack directory.
    /// </summary>
    public sealed class PackFileSystem
    {
        public const string PackUriPrefix = "pack://";
        public const int MaxJsonDepth = 64;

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
                    var manifest = JsonConvert.DeserializeObject<PackManifest>(json, new JsonSerializerSettings { MaxDepth = MaxJsonDepth });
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

        public static bool TryNormalizeRelativePath(string uriOrRelativePath, out string normalized)
        {
            normalized = string.Empty;
            if (string.IsNullOrWhiteSpace(uriOrRelativePath))
            {
                return true;
            }

            string trimmed = uriOrRelativePath.Trim();
            if (trimmed.StartsWith(PackUriPrefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(PackUriPrefix.Length);
            }

            // Reject UNC paths, rooted paths, Windows drive letters, NUL bytes, and alternate data streams.
            if (trimmed.IndexOf('\0') >= 0 ||
                trimmed.IndexOf(':') >= 0 ||
                trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            string slash = trimmed.Replace('\\', '/').TrimStart('/');
            if (Path.IsPathRooted(slash))
            {
                return false;
            }

            string[] segments = slash.Split('/');
            var clean = new List<string>(segments.Length);
            for (int i = 0; i < segments.Length; i++)
            {
                string seg = segments[i];
                if (seg.Length == 0 || seg == ".")
                {
                    continue;
                }
                if (seg == ".." || seg.Contains("..", StringComparison.Ordinal))
                {
                    return false;
                }
                clean.Add(seg);
            }

            normalized = string.Join("/", clean);
            return true;
        }

        public static string NormalizeRelativePath(string uriOrRelativePath)
        {
            if (!TryNormalizeRelativePath(uriOrRelativePath, out string normalized))
            {
                throw new InvalidOperationException($"Path traversal or rooted path is forbidden in pack URI: '{uriOrRelativePath}'.");
            }
            return normalized;
        }

        public bool TryResolvePhysicalPath(string uriOrRelativePath, out string absolutePath)
        {
            absolutePath = null;
            if (!TryNormalizeRelativePath(uriOrRelativePath, out string rel) || string.IsNullOrEmpty(rel))
            {
                return false;
            }

            string osRel = rel.Replace('/', Path.DirectorySeparatorChar);
            // Highest priority pack wins.
            for (int i = _packs.Count - 1; i >= 0; i--)
            {
                var pack = _packs[i];
                string candidate = Path.GetFullPath(Path.Combine(pack.DirectoryPath, osRel));
                if (!candidate.StartsWith(pack.FullDirectoryPathWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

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
                    : Path.GetFullPath(Path.Combine(pack.DirectoryPath, normalizedSub.Replace('/', Path.DirectorySeparatorChar)));

                if (!string.Equals(searchRoot, pack.DirectoryPath, StringComparison.OrdinalIgnoreCase) &&
                    !searchRoot.StartsWith(pack.FullDirectoryPathWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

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
                        var jObj = ParseJObjectBounded(text);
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

        public static JObject ParseJObjectBounded(string json)
        {
            using var sr = new StringReader(json);
            using var reader = new JsonTextReader(sr) { MaxDepth = MaxJsonDepth };
            return JObject.Load(reader);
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
