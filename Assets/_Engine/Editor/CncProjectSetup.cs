using System.IO;
using Cnc.LookDev;
using Cnc.Rendering;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace Cnc.Editor
{
    public static class CncProjectSetup
    {
        private const string SettingsDir = "Assets/Settings";
        private const string ScenesDir = "Assets/Scenes";
        private const string RendererAssetPath = SettingsDir + "/CNC_URP_Renderer.asset";
        private const string PipelineAssetPath = SettingsDir + "/CNC_URP_Asset.asset";
        private const string LookDevScenePath = ScenesDir + "/LookDev_Benchmark.unity";
        private const string BattlefieldScenePath = ScenesDir + "/Battlefield.unity";

        private static bool s_restoreGameViewOnExit;

        [MenuItem("CNC/Play Battlefield (All-in-One)", priority = 1)]
        public static void PlayBattlefield()
        {
            OpenBattlefield();
            PlayerSettings.fullScreenMode = FullScreenMode.FullScreenWindow;
            PlayerSettings.defaultIsNativeResolution = true;

            var gameViewType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            if (gameViewType != null)
            {
                var gameView = EditorWindow.GetWindow(gameViewType);
                if (gameView != null)
                {
                    if (!gameView.maximized)
                    {
                        gameView.maximized = true;
                        s_restoreGameViewOnExit = true;
                        EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
                        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
                    }
                    gameView.Focus();
                }
            }

            EditorApplication.isPlaying = true;
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredEditMode && s_restoreGameViewOnExit)
            {
                s_restoreGameViewOnExit = false;
                EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
                var gameViewType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
                if (gameViewType != null)
                {
                    var gameView = EditorWindow.GetWindow(gameViewType, false, null, false);
                    if (gameView != null) gameView.maximized = false;
                }
            }
        }

        [MenuItem("CNC/Build and Run Borderless Fullscreen (Win64)", priority = 5)]
        public static void BuildAndRunBorderlessFullscreen()
        {
            OpenBattlefield();
            EnsureAlwaysIncludedShaders();
            PlayerSettings.fullScreenMode = FullScreenMode.FullScreenWindow;
            PlayerSettings.defaultIsNativeResolution = true;
            PlayerSettings.resizableWindow = true;

            string buildDir = Path.Combine(Directory.GetCurrentDirectory(), "Builds", "CNC_V0_Win64");
            Directory.CreateDirectory(buildDir);
            string exePath = Path.Combine(buildDir, "CNC_V0.exe");

            var options = new BuildPlayerOptions
            {
                scenes = new[] { BattlefieldScenePath },
                locationPathName = exePath,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.AutoRunPlayer
            };
            var report = BuildPipeline.BuildPlayer(options);
            Debug.Log($"[CNC-BUILD] Borderless Fullscreen build finished: {report.summary.result} ({exePath})");
        }

        public static void EnsureAlwaysIncludedShaders()
        {
            string[] requiredShaders =
            {
                CncShaderIds.ShaderUnitBuilding,
                CncShaderIds.ShaderTerrain,
                CncShaderIds.ShaderWater,
                CncShaderIds.ShaderPropInstanced,
                CncShaderIds.ShaderDecal,
                CncShaderIds.ShaderFallbackError,
                "Universal Render Pipeline/Unlit",
                "Universal Render Pipeline/Lit",
                "Universal Render Pipeline/Particles/Unlit",
                "Sprites/Default"
            };

            var graphicsSettings = AssetDatabase.LoadAssetAtPath<Object>("ProjectSettings/GraphicsSettings.asset");
            if (graphicsSettings == null) return;

            var so = new SerializedObject(graphicsSettings);
            var prop = so.FindProperty("m_AlwaysIncludedShaders");
            if (prop == null || !prop.isArray) return;

            int added = 0;
            for (int i = 0; i < requiredShaders.Length; i++)
            {
                var shader = Shader.Find(requiredShaders[i]);
                if (shader == null) continue;

                bool exists = false;
                for (int j = 0; j < prop.arraySize; j++)
                {
                    if (prop.GetArrayElementAtIndex(j).objectReferenceValue == shader)
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                {
                    int idx = prop.arraySize;
                    prop.InsertArrayElementAtIndex(idx);
                    prop.GetArrayElementAtIndex(idx).objectReferenceValue = shader;
                    added++;
                }
            }

            if (added > 0)
            {
                so.ApplyModifiedProperties();
                AssetDatabase.SaveAssets();
                Debug.Log($"[CNC-SETUP] Registered {added} runtime shader(s) into GraphicsSettings -> Always Included Shaders.");
            }
        }

        [MenuItem("CNC/Open Battlefield (All-in-One)", priority = 2)]
        public static void OpenBattlefield()
        {
            if (EditorApplication.isPlaying) EditorApplication.isPlaying = false;
            if (!File.Exists(BattlefieldScenePath))
            {
                BuildPipelineAndShellScenes();
            }
            var scene = EditorSceneManager.OpenScene(BattlefieldScenePath, OpenSceneMode.Single);
            BattlefieldBootstrap boot = null;
            var roots = scene.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                boot = roots[i].GetComponentInChildren<BattlefieldBootstrap>(true);
                if (boot != null) break;
            }
            if (boot != null)
            {
                bool modified = false;
                if (boot.GetComponent<BattlefieldAgentBinder>() == null)
                {
                    boot.gameObject.AddComponent<BattlefieldAgentBinder>();
                    modified = true;
                }
                if (boot.GetComponent<BattlefieldAllInOnePanel>() == null)
                {
                    boot.gameObject.AddComponent<BattlefieldAllInOnePanel>();
                    modified = true;
                }
                if (modified)
                {
                    EditorSceneManager.SaveScene(scene, BattlefieldScenePath);
                }
            }
        }

        [MenuItem("CNC/Open LookDev Benchmark", priority = 20)]
        public static void OpenLookDevBenchmark()
        {
            if (EditorApplication.isPlaying) EditorApplication.isPlaying = false;
            if (!File.Exists(LookDevScenePath)) BuildPipelineAndShellScenes();
            EditorSceneManager.OpenScene(LookDevScenePath, OpenSceneMode.Single);
        }

        [MenuItem("CNC/Setup URP Pipeline and Shell Scenes", priority = 50)]
        public static void BuildPipelineAndShellScenes()
        {
            Directory.CreateDirectory(SettingsDir);
            Directory.CreateDirectory(ScenesDir);

            // 1. Clean Unity 6 URP Pipeline Asset + Universal Renderer Data
            var rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(RendererAssetPath);
            if (rendererData == null)
            {
                rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(rendererData, RendererAssetPath);
            }

            var pipelineAsset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PipelineAssetPath);
            if (pipelineAsset == null)
            {
                pipelineAsset = UniversalRenderPipelineAsset.Create(rendererData);
                AssetDatabase.CreateAsset(pipelineAsset, PipelineAssetPath);
            }

            pipelineAsset.useSRPBatcher = true;
            pipelineAsset.supportsHDR = true;
            pipelineAsset.supportsCameraDepthTexture = true;
            pipelineAsset.supportsCameraOpaqueTexture = true;
            pipelineAsset.shadowDistance = 180f;
            pipelineAsset.shadowCascadeCount = 4;
            EditorUtility.SetDirty(rendererData);
            EditorUtility.SetDirty(pipelineAsset);

            GraphicsSettings.defaultRenderPipeline = pipelineAsset;
            QualitySettings.renderPipeline = pipelineAsset;
            EnsureAlwaysIncludedShaders();

            // 2. Clean <30KB LookDev_Benchmark.unity shell scene
            var lookDevScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var lookDevGo = new GameObject("LookDevBootstrap");
            lookDevGo.AddComponent<LookDevBenchmarkBootstrap>();
            EditorSceneManager.SaveScene(lookDevScene, LookDevScenePath);

            // 3. Clean <30KB Battlefield.unity unified all-in-one scene
            var battleScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var battleGo = new GameObject("BattlefieldBootstrap");
            battleGo.AddComponent<BattlefieldBootstrap>();
            battleGo.AddComponent<BattlefieldAgentBinder>();
            battleGo.AddComponent<BattlefieldAllInOnePanel>();
            EditorSceneManager.SaveScene(battleScene, BattlefieldScenePath);

            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene(LookDevScenePath, true),
                new EditorBuildSettingsScene(BattlefieldScenePath, true)
            };

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            long lookDevBytes = new FileInfo(LookDevScenePath).Length;
            long battleBytes = new FileInfo(BattlefieldScenePath).Length;
            Debug.Log($"[CNC-SETUP] URP Pipeline & shell scenes created cleanly. LookDev_Benchmark.unity={lookDevBytes} bytes, Battlefield.unity={battleBytes} bytes.");
        }
    }
}
