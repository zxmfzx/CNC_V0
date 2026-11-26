using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Cnc.Core
{
    public enum HotReloadCategory
    {
        Unknown = 0,
        PackManifest = 1,
        GlobalRules = 2,
        Style = 3,
        Material = 4,
        Model = 5,
        Biome = 6,
        Map = 7,
        Entity = 8,
        Weapon = 9,
        Fx = 10,
        Audio = 11,
        FactionOrPalette = 12,
        Texture = 13,
        MeshBinary = 14,
        UiTheme = 15,
        Keybindings = 16
    }

    public readonly struct HotReloadChange
    {
        public readonly string FullPath;
        public readonly HotReloadCategory Category;
        public readonly DateTime UtcTimestamp;

        public HotReloadChange(string fullPath, HotReloadCategory category, DateTime utcTimestamp)
        {
            FullPath = fullPath;
            Category = category;
            UtcTimestamp = utcTimestamp;
        }
    }

    public sealed class HotReloadBatch
    {
        public IReadOnlyList<HotReloadChange> Changes { get; }
        public DateTime CreatedUtc { get; }

        public HotReloadBatch(IReadOnlyList<HotReloadChange> changes, DateTime createdUtc)
        {
            Changes = changes;
            CreatedUtc = createdUtc;
        }

        public bool HasCategory(HotReloadCategory category)
        {
            for (int i = 0; i < Changes.Count; i++)
            {
                if (Changes[i].Category == category)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Thread-safe external ContentPacks file watcher with 20ms debounce window.
    /// Background OS events are coalesced and delivered exclusively via MainThreadChannel
    /// so main-thread consumers can apply &lt;50ms incremental hot reloads safely.
    /// </summary>
    public sealed class HotReloadBus : IDisposable
    {
        private readonly string _watchRoot;
        private readonly int _debounceMs;
        private readonly object _gate = new object();
        private readonly Dictionary<string, HotReloadChange> _pending =
            new Dictionary<string, HotReloadChange>(StringComparer.OrdinalIgnoreCase);
        private readonly MainThreadChannel<HotReloadBatch> _channel = new MainThreadChannel<HotReloadBatch>();

        private FileSystemWatcher _watcher;
        private Timer _debounceTimer;
        private bool _disposed;

        public string WatchRoot => _watchRoot;
        public int PendingBatchCount => _channel.PendingCount;

        public HotReloadBus(string contentPacksRoot, int debounceMs = 20)
        {
            _watchRoot = string.IsNullOrEmpty(contentPacksRoot)
                ? string.Empty
                : Path.GetFullPath(contentPacksRoot);
            _debounceMs = Math.Max(5, debounceMs);
        }

        public void Start()
        {
            lock (_gate)
            {
                if (_disposed || _watcher != null || string.IsNullOrEmpty(_watchRoot) || !Directory.Exists(_watchRoot))
                {
                    return;
                }

                _debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
                _watcher = new FileSystemWatcher(_watchRoot)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 65536,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size
                };

                _watcher.Changed += OnFileEvent;
                _watcher.Created += OnFileEvent;
                _watcher.Deleted += OnFileEvent;
                _watcher.Renamed += OnRenamedEvent;
                _watcher.Error += OnWatcherError;
                _watcher.EnableRaisingEvents = true;
            }
        }

        public void NotifyPathChanged(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return;
            }

            QueueChange(fullPath, immediate: false);
        }

        public void NotifyPathRenamed(string oldFullPath, string newFullPath)
        {
            if (!ShouldIgnore(oldFullPath))
            {
                QueueChange(oldFullPath, immediate: false);
            }
            if (!ShouldIgnore(newFullPath))
            {
                QueueChange(newFullPath, immediate: false);
            }
        }

        public void FlushPendingNow()
        {
            OnDebounceElapsed(null);
        }

        public int DrainOnMainThread(Action<HotReloadBatch> handler)
        {
            return _channel.Drain(handler);
        }

        public static HotReloadCategory ClassifyPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return HotReloadCategory.Unknown;
            }

            string normalized = fullPath.Replace('\\', '/').ToLowerInvariant();
            string fileName = Path.GetFileName(normalized);

            if (fileName == "pack.json") return HotReloadCategory.PackManifest;
            if (fileName.StartsWith("keybindings", StringComparison.Ordinal) && fileName.EndsWith(".json", StringComparison.Ordinal))
                return HotReloadCategory.Keybindings;
            if (fileName.EndsWith(".style.json")) return HotReloadCategory.Style;
            if (fileName.EndsWith(".uitheme.json") || fileName.EndsWith(".ttf") || fileName.EndsWith(".otf"))
                return HotReloadCategory.UiTheme;
            if (fileName.EndsWith(".mat.json")) return HotReloadCategory.Material;
            if (fileName.EndsWith(".model.json")) return HotReloadCategory.Model;
            if (fileName.EndsWith(".biome.json")) return HotReloadCategory.Biome;
            if (fileName == "map.json" || normalized.Contains("/maps/")) return HotReloadCategory.Map;
            if (fileName.EndsWith(".entity.json")) return HotReloadCategory.Entity;
            if (fileName.EndsWith(".weapon.json")) return HotReloadCategory.Weapon;
            if (fileName.EndsWith(".fx.json")) return HotReloadCategory.Fx;
            if (fileName.EndsWith(".audio.json") || fileName.EndsWith(".ogg") || fileName.EndsWith(".wav"))
                return HotReloadCategory.Audio;
            if (fileName.EndsWith(".faction.json") || normalized.Contains("/palettes/"))
                return HotReloadCategory.FactionOrPalette;
            if (normalized.Contains("/configs/")) return HotReloadCategory.GlobalRules;
            if (fileName.EndsWith(".ktx2") || fileName.EndsWith(".png") || fileName.EndsWith(".hdr") || fileName.EndsWith(".exr"))
                return HotReloadCategory.Texture;
            if (fileName.EndsWith(".glb") || fileName.EndsWith(".gltf"))
                return HotReloadCategory.MeshBinary;

            return HotReloadCategory.Unknown;
        }

        private void OnFileEvent(object sender, FileSystemEventArgs e)
        {
            if (!ShouldIgnore(e.FullPath))
            {
                QueueChange(e.FullPath, immediate: false);
            }
        }

        private void OnRenamedEvent(object sender, RenamedEventArgs e)
        {
            NotifyPathRenamed(e.OldFullPath, e.FullPath);
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            // Buffer overflow or transient OS watcher error: enqueue a synthetic pack-level refresh.
            string marker = Path.Combine(_watchRoot, "pack.json");
            QueueChange(marker, immediate: false);
        }

        private static bool ShouldIgnore(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return true;
            }

            string lower = path.ToLowerInvariant();
            return lower.EndsWith(".tmp") ||
                   lower.EndsWith(".meta") ||
                   lower.EndsWith("~") ||
                   lower.Contains("\\_schemas\\") ||
                   lower.Contains("/_schemas/");
        }

        private void QueueChange(string fullPath, bool immediate)
        {
            var category = ClassifyPath(fullPath);
            if (category == HotReloadCategory.Unknown)
            {
                return;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _pending[fullPath] = new HotReloadChange(fullPath, category, DateTime.UtcNow);
                if (immediate)
                {
                    _debounceTimer?.Change(0, Timeout.Infinite);
                }
                else
                {
                    _debounceTimer?.Change(_debounceMs, Timeout.Infinite);
                }
            }
        }

        private void OnDebounceElapsed(object state)
        {
            HotReloadChange[] batchItems = null;
            lock (_gate)
            {
                if (_disposed || _pending.Count == 0)
                {
                    return;
                }

                batchItems = new HotReloadChange[_pending.Count];
                _pending.Values.CopyTo(batchItems, 0);
                _pending.Clear();
            }

            if (batchItems != null && batchItems.Length > 0)
            {
                _channel.Post(new HotReloadBatch(batchItems, DateTime.UtcNow));
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_watcher != null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Changed -= OnFileEvent;
                    _watcher.Created -= OnFileEvent;
                    _watcher.Deleted -= OnFileEvent;
                    _watcher.Renamed -= OnRenamedEvent;
                    _watcher.Error -= OnWatcherError;
                    _watcher.Dispose();
                    _watcher = null;
                }

                _debounceTimer?.Dispose();
                _debounceTimer = null;
                _pending.Clear();
            }
        }
    }
}
