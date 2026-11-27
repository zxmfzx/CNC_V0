using System;
using System.IO;
using System.Threading.Tasks;
using Cnc.Core;
using Cnc.Rendering;
using UnityEditor;
using UnityEditor.SceneManagement;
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

        [MenuItem("CNC/Capture LookDev Screenshots", priority = 23)]
        public static void CaptureBattlefieldLookDevCli()
        {
            string outDir = ParseCliArg("-cncOutDir", Path.Combine(Path.GetTempPath(), "cnc_lookdev_captures"));
            string mapId = ParseCliArg("-cncMap", "ra2_island_fortress");
            Directory.CreateDirectory(outDir);

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var go = new GameObject("CLI_BattlefieldBootstrap");
            var boot = go.AddComponent<BattlefieldBootstrap>();
            Task bootTask = boot.BootMatchAsync(mapId);

            double startTime = EditorApplication.timeSinceStartup;
            int settleFrames = 0;

            void Tick()
            {
                EditorApplication.QueuePlayerLoopUpdate();

                if (EditorApplication.timeSinceStartup - startTime > 60.0)
                {
                    EditorApplication.update -= Tick;
                    Debug.LogError("[CNC-CLI-CAPTURE] Timed out waiting for battlefield boot.");
                    if (go != null) UnityEngine.Object.DestroyImmediate(go);
                    if (Application.isBatchMode) EditorApplication.Exit(1);
                    return;
                }

                if (!bootTask.IsCompleted) return;
                if (bootTask.IsFaulted)
                {
                    EditorApplication.update -= Tick;
                    Debug.LogException(bootTask.Exception);
                    if (go != null) UnityEngine.Object.DestroyImmediate(go);
                    if (Application.isBatchMode) EditorApplication.Exit(1);
                    return;
                }

                if (!boot.IsReady) return;
                boot.SyncVisualSnapshotNow();
                if (boot.HasPendingEntitySpawns) return;

                if (++settleFrames < 4) return;

                EditorApplication.update -= Tick;
                try
                {
                    boot.EnforceLocalFogOfWar = true;
                    boot.CameraController.SetView(new Vector3(-68f, 0f, 58f), 80f);
                    RenderCameraToPng(boot, Path.Combine(outDir, "shot_1_strategic_fow_on.png"), 1600, 900);

                    boot.EnforceLocalFogOfWar = false;
                    boot.CameraController.SetView(new Vector3(-68f, 0f, 58f), 80f);
                    RenderCameraToPng(boot, Path.Combine(outDir, "shot_2_strategic_fow_off.png"), 1600, 900);

                    boot.EnforceLocalFogOfWar = false;
                    boot.CameraController.SetView(new Vector3(0f, 0f, 164f), 34f);
                    RenderCameraToPng(boot, Path.Combine(outDir, "shot_3_closeup_north_island.png"), 1600, 900);

                    Debug.Log($"[CNC-CLI-CAPTURE] Saved 3 screenshots to '{outDir}'.");
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex);
                    if (go != null) UnityEngine.Object.DestroyImmediate(go);
                    if (Application.isBatchMode) EditorApplication.Exit(1);
                    return;
                }

                if (go != null) UnityEngine.Object.DestroyImmediate(go);
                if (Application.isBatchMode) EditorApplication.Exit(0);
            }

            EditorApplication.update += Tick;
        }

        private static void RenderCameraToPng(BattlefieldBootstrap boot, string outPath, int width, int height)
        {
            var cam = boot?.CameraController?.Camera;
            if (cam == null) throw new InvalidOperationException("Main camera missing during CLI capture.");

            var rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                antiAliasing = 1
            };
            var prevTarget = cam.targetTexture;
            var prevActive = RenderTexture.active;
            try
            {
                boot.SyncVisualSnapshotNow();
                cam.targetTexture = rt;
                boot.MapView?.ScatterInstancer?.SubmitInstancedBatches(cam);
                boot.MapView?.VeinCarpet?.SubmitInstancedBatches(cam);
                cam.Render();

                RenderTexture.active = rt;
                var tex = new Texture2D(width, height, TextureFormat.RGB24, mipChain: false, linear: false);
                try
                {
                    tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                    tex.Apply(updateMipmaps: false, makeNoLongerReadable: false);
                    File.WriteAllBytes(outPath, tex.EncodeToPNG());
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(tex);
                }
            }
            finally
            {
                cam.targetTexture = prevTarget;
                RenderTexture.active = prevActive;
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
        }

        private static string ParseCliArg(string key, string fallback)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }
            return fallback;
        }
    }
}
