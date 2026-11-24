using System;
using System.IO;
using Cnc.Core;
using Cnc.Rendering;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Cnc.Editor
{
    public static class CncEditorMenu
    {
        [MenuItem("CNC/Validate ContentPacks", priority = 20)]
        public static void ValidateContentPacks()
        {
            string root = ContentPacksPathResolver.ResolveDefaultRoot();
            var sink = new DiagnosticSink(new UnityCncLogger());
            var fs = new PackFileSystem(root, sink);
            var db = ContentDatabase.Load(fs, sink);

            Debug.Log(
                $"[CNC-VALIDATOR] Root='{root}', Packs={fs.MountedPacks.Count}, " +
                $"Styles={db.Styles.Count}, Materials={db.Materials.Count}, Models={db.Models.Count}, " +
                $"Biomes={db.Biomes.Count}, Weapons={db.Weapons.Count}, Entities={db.Entities.Count}, " +
                $"Errors={sink.HasErrors}, Warnings={sink.HasWarnings}");
        }
    }

    /// <summary>
    /// Automatically synchronizes external ContentPacks/ beside the compiled executable
    /// during Unity builds without ever copying them into Assets/StreamingAssets/.
    /// </summary>
    public sealed class ContentPacksBuildPostprocessor : IPostprocessBuildWithReport
    {
        public int callbackOrder => 100;

        public void OnPostprocessBuild(BuildReport report)
        {
            string sourceRoot = ContentPacksPathResolver.ResolveDefaultRoot();
            if (!Directory.Exists(sourceRoot))
            {
                Debug.LogWarning($"[CNC-BUILD] External ContentPacks folder not found at '{sourceRoot}'.");
                return;
            }

            string outputDir = Path.GetDirectoryName(report.summary.outputPath);
            if (string.IsNullOrEmpty(outputDir))
            {
                return;
            }

            string targetRoot = Path.Combine(outputDir, "ContentPacks");
            CopyDirectorySkippingMeta(sourceRoot, targetRoot);
            Debug.Log($"[CNC-BUILD] Synchronized external ContentPacks -> '{targetRoot}'.");
        }

        private static void CopyDirectorySkippingMeta(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                string dest = Path.Combine(targetDir, Path.GetFileName(file));
                File.Copy(file, dest, overwrite: true);
            }

            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string folder = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(folder) || folder.StartsWith("_", StringComparison.Ordinal)) continue;
                CopyDirectorySkippingMeta(subDir, Path.Combine(targetDir, folder));
            }
        }
    }
}
