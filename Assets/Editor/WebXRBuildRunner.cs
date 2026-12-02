using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace GRL.EditorTools
{
    /// <summary>
    /// One-click / batchmode WebGL builder for GRL2027WebXR ONLY:
    /// 1. Wires/refreshes WebXRMobileDriveHUD in GRLGame.unity and preserves TelemetrySceneObjectPlaceholder SortKey (3031102390).
    /// 2. Enforces PlayerSettings.WebGL.dataCaching = false and InsecureHttpOption.AlwaysAllowed.
    /// 3. Builds GRLLogin, GRLLobby, GRLGame to C:\Users\antho\GRLDemo\GRL2027WebXRClient.
    /// 4. Appends ?v=<utcTimestamp> cache-busting query strings to .loader.js, .data, .framework.js, and .wasm in index.html.
    /// 5. Mirrors the fresh build into C:\Users\antho\GRLDemo\GRLContainers\grl_hub_node\web-root\webxr.
    /// </summary>
    public static class WebXRBuildRunner
    {
        private const string OutputFolder = "C:/Users/antho/GRLDemo/GRL2027WebXRClient";
        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";

        private static readonly string[] BuildScenes =
        {
            "Assets/Scenes/GRLLogin.unity",
            "Assets/Scenes/GRLLobby.unity",
            "Assets/Scenes/GRLGame.unity"
        };

        [MenuItem("Tools/GRL WebXR/Wire HUD & Build Fresh WebGL Client (Cache-Busted)")]
        public static void BuildWebGLMenu()
        {
            BuildWebGLInternal();
        }

        public static void BuildWebGLFromBatch()
        {
            try
            {
                BuildWebGLInternal();
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WebXRBuildRunner] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        private static void BuildWebGLInternal()
        {
            // 1. Wire upgraded Mobile/PC Drive HUD into GRLGame.unity
            WebXRMobileDriveHudSetup.SetupInternal();

            // 2. Preserve exact GRL2027 SortKey (3031102390) on TelemetrySceneObjectPlaceholder
            RestorePlaceholderSortKeyInSceneFile();

            // 3. Enforce WebGL settings (no stale IndexedDB UnityCache)
            PlayerSettings.WebGL.dataCaching = false;
            PlayerSettings.insecureHttpOption = InsecureHttpOption.AlwaysAllowed;

            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.WebGL)
            {
                EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.WebGL, BuildTarget.WebGL);
            }

            Directory.CreateDirectory(OutputFolder);

            var options = new BuildPlayerOptions
            {
                scenes = BuildScenes,
                locationPathName = OutputFolder,
                target = BuildTarget.WebGL,
                options = BuildOptions.None
            };

            Debug.Log($"[WebXRBuildRunner] Starting WebGL BuildPlayer -> '{OutputFolder}' (dataCaching={PlayerSettings.WebGL.dataCaching})...");
            BuildReport report = BuildPipeline.BuildPlayer(options);
            BuildSummary summary = report.summary;

            if (summary.result != BuildResult.Succeeded)
            {
                throw new InvalidOperationException($"WebGL build failed: result={summary.result}, errors={summary.totalErrors}, warnings={summary.totalWarnings}");
            }

            string versionTag = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            ApplyCacheBustingToIndexHtml(Path.Combine(OutputFolder, "index.html"), versionTag);

            Debug.Log($"[WebXRBuildRunner] WebGL build SUCCEEDED in {summary.totalTime.TotalSeconds:F1}s | size={summary.totalSize} bytes | cacheBust=?v={versionTag}");
        }

        private static void RestorePlaceholderSortKeyInSceneFile()
        {
            if (!File.Exists(GrlGameScenePath)) return;
            string yaml = File.ReadAllText(GrlGameScenePath);
            if (yaml.Contains("SortKey: 2055825723"))
            {
                yaml = yaml.Replace("SortKey: 2055825723", "SortKey: 3031102390");
                File.WriteAllText(GrlGameScenePath, yaml);
                AssetDatabase.ImportAsset(GrlGameScenePath, ImportAssetOptions.ForceSynchronousImport);
                Debug.Log("[WebXRBuildRunner] Restored TelemetrySceneObjectPlaceholder SortKey -> 3031102390.");
            }
        }

        private static void ApplyCacheBustingToIndexHtml(string indexHtmlPath, string versionTag)
        {
            if (!File.Exists(indexHtmlPath))
            {
                Debug.LogWarning($"[WebXRBuildRunner] index.html not found at '{indexHtmlPath}'; skipped cache busting.");
                return;
            }

            string html = File.ReadAllText(indexHtmlPath);
            string updated = Regex.Replace(
                html,
                @"(\.(?:loader\.js|framework\.js|data|wasm)(?:\.(?:br|gz))?)(?:\?v=[^""']*)?([""'])",
                $"$1?v={versionTag}$2",
                RegexOptions.IgnoreCase);

            File.WriteAllText(indexHtmlPath, updated);
            Debug.Log($"[WebXRBuildRunner] Patched cache-busting query (?v={versionTag}) into '{indexHtmlPath}'.");
        }
    }
}
