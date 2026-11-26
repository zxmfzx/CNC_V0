using System;
using System.IO;
using Cnc.Core;
using Cnc.Rendering;
using UnityEditor;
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

        [MenuItem("CNC/Rebuild Clean Battlefield Shell Scene", priority = 21)]
        public static void RebuildCleanShellScene()
        {
            CncProjectSetup.BuildPipelineAndShellScenes();
        }

        [MenuItem("CNC/Open External ContentPacks Folder", priority = 22)]
        public static void OpenContentPacksFolder()
        {
            string root = ContentPacksPathResolver.ResolveDefaultRoot();
            if (Directory.Exists(root))
            {
                EditorUtility.RevealInFinder(root);
            }
            else
            {
                Debug.LogWarning($"[CNC-EDITOR] ContentPacks directory not found: '{root}'.");
            }
        }
    }
}
