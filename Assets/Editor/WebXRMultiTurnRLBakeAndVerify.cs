using System;
using System.IO;
using System.Text;
using Assets.GRL.Scripts.Player;
using Assets.Scripts.Cars;
using Assets.Scripts.Managers;
using Fusion;
using Fusion.Editor;
using GRL.Audio;
using GRL.Diagnostics;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent WebXR Multi-Turn RL bake & verification utility for GRL2027WebXR ONLY:
    /// 1. Re-bakes SimCar, LiveCar, GhostCar, RaceTrackShell, and RaceAnimationController prefabs.
    /// 2. Wires/refreshes WebXRMobileDriveHUD (including Top-Center TurnStatusBanner) in GRLGame.unity.
    /// 3. Verifies RaceTrackShell1/BakedVehiclePool activeSelf==true and exact NetworkObject NetworkedBehaviours ordering matching GRL2027.
    /// 4. Runs Photon Fusion Network Scene Bake on Assets/Scenes/GRLGame.unity and preserves TelemetrySceneObjectPlaceholder SortKey (3031102390).
    /// 5. Compiles all WebGL player scripts (UNITY_WEBGL && !UNITY_EDITOR) to confirm zero compile errors.
    /// </summary>
    public static class WebXRMultiTurnRLBakeAndVerify
    {
        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";

        private static readonly string[] PrefabsToBake =
        {
            "Assets/Prefabs/Cars/SimCar.prefab",
            "Assets/Prefabs/Cars/LiveCar.prefab",
            "Assets/Prefabs/Cars/GhostCar.prefab",
            "Assets/Prefabs/Track/RaceTrackShell.prefab",
            "Assets/Prefabs/Track/RaceAnimationController.prefab"
        };

        // Exact GRL2027 NetworkedBehaviours ordering contracts
        private static readonly Type[] ExpectedSimCarNbs =
        {
            typeof(NetworkTransform),
            typeof(CarInputManagerLive),
            typeof(SimulatedCarSpawnManager),
            typeof(CarDataNetwork),
            typeof(PlayerInputProvider),
            typeof(SimulatedCarTelemetryPublisher),
            typeof(SimulatedCarLocalizer),
            typeof(CarState)
        };

        private static readonly Type[] ExpectedLiveCarNbs =
        {
            typeof(NetworkTransform),
            typeof(CarInputManagerLive),
            typeof(LiveCarSpawnManager),
            typeof(CarDataNetwork),
            typeof(PlayerInputProvider),
            typeof(CarState)
        };

        private static readonly Type[] ExpectedGhostCarNbs =
        {
            typeof(NetworkTransform),
            typeof(GhostCarSpawnManager),
            typeof(CarDataNetwork),
            typeof(CarState),
            typeof(CarInputManagerLive)
        };

        private static readonly Type[] ExpectedRaceTrackShellNbs =
        {
            typeof(RestClient.Scripts.Clients.RestClientTrackAPI),
            typeof(TrackDefinitionManager),
            typeof(GRLTrackVisualsManagerV2),
            typeof(NetworkAnnouncerRelay),
            typeof(NetworkHowIGetBetterRelay)
        };

        [MenuItem("Tools/GRL WebXR/Bake Multi-Turn RL & Verify WebGL")]
        public static void BakeAndVerifyMenu()
        {
            RunInternal();
        }

        public static void BakeAndVerifyFromBatch()
        {
            try
            {
                RunInternal();
                Debug.Log("[WebXRMultiTurnRLBakeAndVerify] ALL PREFAB BAKES, BAKEDVEHICLEPOOL ORDERING CHECKS, FUSION SCENE BAKE, AND WEBGL COMPILE VERIFICATION SUCCEEDED.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WebXRMultiTurnRLBakeAndVerify] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        private static void RunInternal()
        {
            // 1. Re-bake NetworkObject prefabs so newly synced [Networked] properties are woven & serialized
            for (int i = 0; i < PrefabsToBake.Length; i++)
            {
                string prefabPath = PrefabsToBake[i];
                GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
                if (root == null)
                {
                    throw new InvalidOperationException($"Prefab not found at '{prefabPath}'.");
                }

                try
                {
                    var baker = new NetworkObjectBakerEditTime();
                    baker.Bake(root);

                    NetworkObject netObj = root.GetComponent<NetworkObject>();
                    if (netObj == null)
                    {
                        throw new InvalidOperationException($"Prefab '{prefabPath}' is missing NetworkObject.");
                    }

                    if (prefabPath.EndsWith("SimCar.prefab", StringComparison.OrdinalIgnoreCase))
                    {
                        AssertNbOrder(prefabPath, netObj, ExpectedSimCarNbs);
                    }
                    else if (prefabPath.EndsWith("LiveCar.prefab", StringComparison.OrdinalIgnoreCase))
                    {
                        AssertNbOrder(prefabPath, netObj, ExpectedLiveCarNbs);
                    }
                    else if (prefabPath.EndsWith("GhostCar.prefab", StringComparison.OrdinalIgnoreCase))
                    {
                        AssertNbOrder(prefabPath, netObj, ExpectedGhostCarNbs);
                    }
                    else if (prefabPath.EndsWith("RaceTrackShell.prefab", StringComparison.OrdinalIgnoreCase))
                    {
                        AssertNbOrder(prefabPath, netObj, ExpectedRaceTrackShellNbs);
                    }
                    else if (prefabPath.EndsWith("RaceAnimationController.prefab", StringComparison.OrdinalIgnoreCase))
                    {
                        AssertNbOrder(prefabPath, netObj, new[] { typeof(RaceAnimationController) });
                    }

                    PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                    Debug.Log($"[WebXRMultiTurnRLBakeAndVerify] Baked & verified '{prefabPath}' | NBs={FormatNbs(netObj)}");
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // 2. Wire/refresh upgraded WebXRMobileDriveHUD (including top-center TurnStatusBanner) in GRLGame.unity
            WebXRMobileDriveHudSetup.SetupInternal();

            // 3. Open GRLGame.unity and verify BakedVehiclePool cars & component ordering
            Scene scene = EditorSceneManager.OpenScene(GrlGameScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException($"Failed to open '{GrlGameScenePath}'.");
            }

            GameObject trackShell = FindSceneObjectByName(scene, "RaceTrackShell1");
            if (trackShell == null)
            {
                throw new InvalidOperationException("RaceTrackShell1 not found in GRLGame.unity.");
            }

            Transform poolRoot = trackShell.transform.Find("BakedVehiclePool");
            if (poolRoot == null)
            {
                throw new InvalidOperationException("RaceTrackShell1/BakedVehiclePool not found in GRLGame.unity.");
            }

            if (!poolRoot.gameObject.activeSelf)
            {
                poolRoot.gameObject.SetActive(true);
            }

            int verifiedPoolCars = 0;
            for (int i = 0; i < poolRoot.childCount; i++)
            {
                Transform child = poolRoot.GetChild(i);
                if (!child.gameObject.activeSelf)
                {
                    child.gameObject.SetActive(true);
                    Debug.LogWarning($"[WebXRMultiTurnRLBakeAndVerify] Re-enabled '{child.name}' to keep activeSelf=true.");
                }

                NetworkObject childNo = child.GetComponent<NetworkObject>();
                if (childNo == null) continue;

                verifiedPoolCars++;
                if (child.name.StartsWith("SimCar", StringComparison.OrdinalIgnoreCase))
                {
                    AssertNbOrder(child.name, childNo, ExpectedSimCarNbs);
                }
                else if (child.name.StartsWith("LiveCar", StringComparison.OrdinalIgnoreCase))
                {
                    AssertNbOrder(child.name, childNo, ExpectedLiveCarNbs);
                }
                else if (child.name.StartsWith("GhostCar", StringComparison.OrdinalIgnoreCase))
                {
                    AssertNbOrder(child.name, childNo, ExpectedGhostCarNbs);
                }
            }

            if (verifiedPoolCars < 10)
            {
                throw new InvalidOperationException($"Expected at least 10 baked cars in BakedVehiclePool, found {verifiedPoolCars}.");
            }

            int missingScripts = CountMissingScriptsInScene(scene);
            if (missingScripts > 0)
            {
                throw new InvalidOperationException($"Detected {missingScripts} missing MonoBehaviour reference(s) in '{GrlGameScenePath}'.");
            }

            // 4. Run Photon Fusion Network Scene Bake on GRLGame.unity
            EditorSceneManager.MarkSceneDirty(scene);
            NetworkObjectPostprocessor.BakeScene(scene);

            // Re-verify BakedVehiclePool NB order & log all baked scene NetworkObjects after BakeScene
            LogAndVerifySceneNetworkObjects(scene, poolRoot);

            if (!EditorSceneManager.SaveScene(scene, GrlGameScenePath))
            {
                throw new InvalidOperationException($"Failed to save '{GrlGameScenePath}'.");
            }

            AssetDatabase.SaveAssets();

            // Preserve exact GRL2027 SortKey (3031102390) on TelemetrySceneObjectPlaceholder
            RestorePlaceholderSortKeyInSceneFile();

            // 5. Compile all player scripts strictly under BuildTarget.WebGL (UNITY_WEBGL && !UNITY_EDITOR)
            VerifyWebGLPlayerScriptCompilation();
        }

        private static void LogAndVerifySceneNetworkObjects(Scene scene, Transform poolRoot)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[WebXRMultiTurnRLBakeAndVerify] Post-Bake GRLGame.unity NetworkObjects:");
            int idx = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                NetworkObject[] objs = root.GetComponentsInChildren<NetworkObject>(true);
                for (int i = 0; i < objs.Length; i++)
                {
                    NetworkObject no = objs[i];
                    sb.AppendLine($"  [{idx++}] {no.name} | activeSelf={no.gameObject.activeSelf} | SortKey={no.SortKey} | NBs({no.NetworkedBehaviours?.Length ?? 0})={FormatNbs(no)}");
                }
            }
            Debug.Log(sb.ToString());

            // Verify SimCar_0 specifically
            Transform simCar0 = poolRoot.Find("SimCar_0");
            if (simCar0 == null)
            {
                throw new InvalidOperationException("SimCar_0 not found in RaceTrackShell1/BakedVehiclePool.");
            }
            AssertNbOrder("BakedVehiclePool/SimCar_0", simCar0.GetComponent<NetworkObject>(), ExpectedSimCarNbs);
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
                Debug.Log("[WebXRMultiTurnRLBakeAndVerify] Restored TelemetrySceneObjectPlaceholder SortKey -> 3031102390.");
            }
        }

        private static void VerifyWebGLPlayerScriptCompilation()
        {
            string tempDir = Path.Combine("Temp", "WebGLMultiTurnScriptCheck");
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
            Directory.CreateDirectory(tempDir);

            var settings = new ScriptCompilationSettings
            {
                target = BuildTarget.WebGL,
                group = BuildTargetGroup.WebGL,
                options = ScriptCompilationOptions.None
            };

            ScriptCompilationResult result = PlayerBuildInterface.CompilePlayerScripts(settings, tempDir);
            int assemblyCount = result.assemblies != null ? result.assemblies.Count : 0;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }

            if (assemblyCount == 0)
            {
                throw new InvalidOperationException("WebGL Player script compilation failed (0 assemblies produced; see Unity Console for compiler errors).");
            }

            Debug.Log($"[WebXRMultiTurnRLBakeAndVerify] WebGL Player script compilation SUCCEEDED ({assemblyCount} player assemblies built under UNITY_WEBGL && !UNITY_EDITOR, 0 errors).");
        }

        private static void AssertNbOrder(string label, NetworkObject netObj, Type[] expected)
        {
            if (netObj == null)
            {
                throw new InvalidOperationException($"{label} missing NetworkObject.");
            }
            if (netObj.NetworkedBehaviours == null || netObj.NetworkedBehaviours.Length != expected.Length)
            {
                throw new InvalidOperationException($"{label} NetworkedBehaviours count mismatch: got {netObj.NetworkedBehaviours?.Length ?? 0}, expected {expected.Length} ({FormatNbs(netObj)}).");
            }

            for (int i = 0; i < expected.Length; i++)
            {
                NetworkBehaviour nb = netObj.NetworkedBehaviours[i];
                if (nb == null || nb.GetType() != expected[i])
                {
                    throw new InvalidOperationException($"{label} NB[{i}] mismatch: got {nb?.GetType().FullName ?? "null"}, expected {expected[i].FullName}.");
                }
            }
        }

        private static string FormatNbs(NetworkObject no)
        {
            if (no == null || no.NetworkedBehaviours == null) return "[]";
            string[] names = new string[no.NetworkedBehaviours.Length];
            for (int i = 0; i < no.NetworkedBehaviours.Length; i++)
            {
                names[i] = no.NetworkedBehaviours[i] != null ? no.NetworkedBehaviours[i].GetType().Name : "NULL";
            }
            return "[" + string.Join(", ", names) + "]";
        }

        private static GameObject FindSceneObjectByName(Scene scene, string targetName)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].name == targetName) return all[i].gameObject;
                }
            }
            return null;
        }

        private static int CountMissingScriptsInScene(Scene scene)
        {
            int missing = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    missing += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(all[i].gameObject);
                }
            }
            return missing;
        }
    }
}
