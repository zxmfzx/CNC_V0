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
            bool showcaseModels = ParseCliArg("-cncShowcaseModels", "0") == "1";
            Directory.CreateDirectory(outDir);

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var go = new GameObject("CLI_BattlefieldBootstrap");
            var boot = go.AddComponent<BattlefieldBootstrap>();
            Task bootTask = boot.BootMatchAsync(mapId);

            double startTime = EditorApplication.timeSinceStartup;
            int settleFrames = 0;
            bool showcaseSpawned = false;

            void Tick()
            {
                EditorApplication.QueuePlayerLoopUpdate();

                if (EditorApplication.timeSinceStartup - startTime > 120.0)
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
                if (showcaseModels && !showcaseSpawned)
                {
                    showcaseSpawned = true;
                    SpawnFactionShowcase(boot);
                }
                boot.SyncVisualSnapshotNow();
                if (boot.HasPendingEntitySpawns) return;

                if (++settleFrames < 6) return;

                EditorApplication.update -= Tick;
                try
                {
                    if (showcaseModels)
                    {
                        boot.EnforceLocalFogOfWar = false;
                        boot.CameraController.SetView(new Vector3(0f, 0f, 5f), 118f);
                        RenderCameraToPng(boot, Path.Combine(outDir, "showcase_1_overview_118m.png"), 1600, 900);

                        boot.CameraController.SetView(new Vector3(0f, 0f, -38f), 44f);
                        RenderCameraToPng(boot, Path.Combine(outDir, "showcase_2_allies_44m.png"), 1600, 900);

                        boot.CameraController.SetView(new Vector3(0f, 0f, 18f), 44f);
                        RenderCameraToPng(boot, Path.Combine(outDir, "showcase_3_soviet_44m.png"), 1600, 900);

                        boot.CameraController.SetView(new Vector3(0f, 0f, 44f), 44f);
                        RenderCameraToPng(boot, Path.Combine(outDir, "showcase_4_empire_44m.png"), 1600, 900);

                        boot.CameraController.SetView(new Vector3(-32f, 0f, 48f), 36f);
                        RenderCameraToPng(boot, Path.Combine(outDir, "showcase_5_empire_closeup_36m.png"), 1600, 900);

                        // 拍摄全阵营最高宏观上限 195m 战略总览图（与最新有效缩放上限严格一致）
                        boot.CameraController.SetView(new Vector3(-120f, 0f, 120f), 195f);
                        // 渲染并落盘第六张宏观战略视角陈列截图
                        RenderCameraToPng(boot, Path.Combine(outDir, "showcase_6_strategic_195m.png"), 1600, 900);

                        Debug.Log($"[CNC-CLI-CAPTURE] Saved 6 faction showcase screenshots to '{outDir}'.");
                    }
                    else
                    {
                        boot.EnforceLocalFogOfWar = true;
                        // 对齐当前默认战术视角高度 68m 拍摄开启战争迷雾标准图
                        boot.CameraController.SetView(new Vector3(-188f, 0f, 178f), 68f);
                        // 输出第一张 68m 战术迷雾开启截图
                        RenderCameraToPng(boot, Path.Combine(outDir, "shot_1_tactical_68m_fow_on.png"), 1600, 900);

                        boot.EnforceLocalFogOfWar = false;
                        // 对齐当前默认战术视角高度 68m 拍摄关闭战争迷雾对照图
                        boot.CameraController.SetView(new Vector3(-188f, 0f, 178f), 68f);
                        // 输出第二张 68m 战术迷雾关闭截图
                        RenderCameraToPng(boot, Path.Combine(outDir, "shot_2_tactical_68m_fow_off.png"), 1600, 900);

                        boot.EnforceLocalFogOfWar = false;
                        boot.CameraController.SetView(new Vector3(0f, 0f, 376f), 34f);
                        RenderCameraToPng(boot, Path.Combine(outDir, "shot_3_closeup_34m_north_island.png"), 1600, 900);

                        boot.EnforceLocalFogOfWar = false;
                        // 对齐大人口团战最高有效视角 195m 拍摄跨岛桥梁宏观战场全景
                        boot.CameraController.SetView(new Vector3(-60f, 0f, 50f), 195f);
                        // 输出第四张 195m 宏观双岛总览截图
                        RenderCameraToPng(boot, Path.Combine(outDir, "shot_4_grand_overview_195m.png"), 1600, 900);

                        boot.EnforceLocalFogOfWar = false;
                        boot.CameraController.SetView(new Vector3(-138f, 0f, 206f), 54f);
                        RenderCameraToPng(boot, Path.Combine(outDir, "shot_5_ore_foliage_coast_54m.png"), 1600, 900);

                        Debug.Log($"[CNC-CLI-CAPTURE] Saved 5 screenshots to '{outDir}'.");
                    }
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

        private static void SpawnFactionShowcase(BattlefieldBootstrap boot)
        {
            var w = boot?.World;
            if (w == null) return;
            boot.EnforceLocalFogOfWar = false;
            w.RegisterSeat(1, "faction_allies", 1, isHuman: true, startingFunds: 10000);
            w.RegisterSeat(2, "faction_soviet", 2, isHuman: false, startingFunds: 10000);
            w.RegisterSeat(3, "faction_empire", 3, isHuman: false, startingFunds: 10000);

            // 在中央岛南侧陈列盟军核心建筑与代表性陆军单位队列
            string[] allyStructs = { "struct_allied_conyard", "struct_allied_powerplant", "struct_allied_barracks", "struct_allied_refinery", "struct_allied_warfactory", "struct_allied_turret" };
            for (int i = 0; i < allyStructs.Length; i++)
                w.SpawnEntity(allyStructs[i], 1, new Cnc.Core.Float3(-40f + i * 16f, 0f, -46f), yawDeg: 180f);
            string[] allyUnits = { "unit_allied_mcv", "unit_allied_harvester", "unit_allied_guardian_tank", "unit_allied_peacekeeper" };
            for (int i = 0; i < allyUnits.Length; i++)
                w.SpawnEntity(allyUnits[i], 1, new Cnc.Core.Float3(-24f + i * 16f, 0f, -31f), yawDeg: 210f);

            // 在中央岛中北侧陈列苏联核心建筑与重装作战单位队列
            string[] sovStructs = { "struct_soviet_conyard", "struct_soviet_powerplant", "struct_soviet_barracks", "struct_soviet_refinery", "struct_soviet_warfactory", "struct_soviet_sentry_gun" };
            for (int i = 0; i < sovStructs.Length; i++)
                w.SpawnEntity(sovStructs[i], 2, new Cnc.Core.Float3(-40f + i * 16f, 0f, 22f), yawDeg: 180f);
            string[] sovUnits = { "unit_soviet_mcv", "unit_soviet_harvester", "unit_soviet_hammer_tank", "unit_soviet_conscript" };
            for (int i = 0; i < sovUnits.Length; i++)
                w.SpawnEntity(sovUnits[i], 2, new Cnc.Core.Float3(-24f + i * 16f, 0f, 11f), yawDeg: 210f);

            // 在中央岛最北侧陈列昇阳帝国建筑与变形机甲单位队列
            string[] empStructs = { "struct_empire_conyard", "struct_empire_powerplant", "struct_empire_barracks", "struct_empire_refinery", "struct_empire_warfactory", "struct_empire_defender_vx" };
            for (int i = 0; i < empStructs.Length; i++)
                w.SpawnEntity(empStructs[i], 3, new Cnc.Core.Float3(-40f + i * 16f, 0f, 48f), yawDeg: 180f);
            string[] empUnits = { "unit_empire_mcv", "unit_empire_miner", "unit_empire_tsunami_tank", "unit_empire_king_oni", "unit_empire_mecha_tengu", "unit_empire_striker_vx", "unit_empire_imperial_warrior" };
            for (int i = 0; i < empUnits.Length; i++)
                w.SpawnEntity(empUnits[i], 3, new Cnc.Core.Float3(-36f + i * 12f, 0f, 36f), yawDeg: 210f);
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
            var urp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset;
            float prevShadowDist = urp != null ? urp.shadowDistance : 0f;
            try
            {
                if (urp != null && urp.shadowDistance < 1950f) urp.shadowDistance = 1950f;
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
                if (urp != null) urp.shadowDistance = prevShadowDist;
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
