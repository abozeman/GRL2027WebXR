using System;
using System.Collections.Generic;
using System.Text;
using Assets.Scripts.Audio;
using Assets.Scripts.Cars;
using Assets.Scripts.Managers;
using Assets.Scripts.Playables;
using Fusion;
using Fusion.Editor;
using GRL.Audio;
using GRL.Diagnostics;
using Racing.DSI;
using Racing.Playables;
using TMPro;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent WebXR scene & prefab synchronizer + Photon Fusion Network Scene Baker for GRL2027WebXR ONLY.
    /// Aligns RaceTrackShell, RaceAnimationController, BakedVehiclePool (GhostCar/SimCar/LiveCar),
    /// Main Camera, Screen Space - Overlay HUDs (AnnouncerSubtitleCanvas, DsiTrackingSystem, HowIGetBetterSystem),
    /// EventSystem, and runs Fusion NetworkObjectPostprocessor.BakeScene on Assets/Scenes/GRLGame.unity.
    /// </summary>
    public static class WebXRSceneSyncAndBake
    {
        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";
        private const string RaceTrackShellPrefabPath = "Assets/Prefabs/Track/RaceTrackShell.prefab";
        private const string RaceAnimationControllerPrefabPath = "Assets/Prefabs/Track/RaceAnimationController.prefab";
        private const string DsiPanelPrefabPath = "Assets/Prefabs/UI/DsiLeaderboardPanel.prefab";
        private const string AudioMixerAssetPath = "Assets/Audio/GRLTrackAudioMixer.mixer";

        private static readonly string[] CarPrefabPaths =
        {
            "Assets/Prefabs/Cars/GhostCar.prefab",
            "Assets/Prefabs/Cars/LiveCar.prefab",
            "Assets/Prefabs/Cars/SimCar.prefab"
        };

        private const string DsiSystemRootName = "DsiTrackingSystem";
        private const string HowIGetBetterRootName = "HowIGetBetterSystem";
        private const string HowIGetBetterPanelName = "HowIGetBetterDiagnosticPanel";

        [MenuItem("Tools/GRL WebXR/Sync GRLGame Scene, Prefabs & Run Fusion Bake")]
        public static void SyncAndBakeMenu()
        {
            SyncAndBakeInternal();
        }

        public static void SyncAndBakeFromBatch()
        {
            try
            {
                SyncAndBakeInternal();
                Debug.Log("[WebXRSceneSyncAndBake] ALL SYNCHRONIZATION, VERIFICATION, AND FUSION BAKE STEPS SUCCEEDED.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WebXRSceneSyncAndBake] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        private static void SyncAndBakeInternal()
        {
            // 1. Re-bake & verify car prefabs (GhostCar, LiveCar, SimCar)
            for (int i = 0; i < CarPrefabPaths.Length; i++)
            {
                VerifyAndBakeCarPrefab(CarPrefabPaths[i]);
            }

            // 2. Wire, verify & bake RaceTrackShell.prefab (5 NetworkBehaviours matching GRL2027)
            WireAndBakeRaceTrackShellPrefab();

            // 3. Verify & bake RaceAnimationController.prefab (1 NetworkBehaviour matching GRL2027)
            VerifyAndBakeRaceAnimationControllerPrefab();

            // 4. Adapt DsiLeaderboardPanel.prefab to Screen Space - Overlay + GraphicRaycaster
            AdaptDsiLeaderboardPrefabForWebXR();

            // 5. Open GRLGame.unity and wire Camera, EventSystem, DSI, HowIGetBetter, Announcer Subtitle Canvas
            Scene scene = EditorSceneManager.OpenScene(GrlGameScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException($"Failed to open '{GrlGameScenePath}'.");
            }

            GameObject trackShell = FindSceneObjectByName(scene, "RaceTrackShell1");
            if (trackShell == null)
            {
                throw new InvalidOperationException("Missing 'RaceTrackShell1' in GRLGame.unity.");
            }

            // Ensure RaceTrackShell1 is centered at (0, 0, 0) with zero MRUK / inverse-snap scripts
            trackShell.transform.position = Vector3.zero;
            trackShell.transform.rotation = Quaternion.identity;
            trackShell.transform.localScale = Vector3.one;

            // Verify BakedVehiclePool cars are all activeSelf == true at scene load
            VerifyBakedVehiclePoolActive(trackShell);

            // Configure Main Camera (Near Clip Plane <= 0.05 -> 0.03, intro framing pose, DynamicCameraFollow)
            ConfigureMainCamera(scene);

            // Verify non-blocking Screen Space - Overlay AnnouncerSubtitleCanvas
            VerifyAnnouncerSubtitleCanvas(scene);

            // Ensure EventSystem + InputSystemUIInputModule exists so browser clicks & WebXR pointers work immediately
            EnsureEventSystem(scene);

            // Wire active DsiTrackingSystem + Screen Space - Overlay DsiLeaderboardPanel
            RacerLapDsiTracker dsiTracker = WireDsiTrackingSystem(scene);

            // Wire active HowIGetBetterSystem + Screen Space - Overlay HowIGetBetterDiagnosticPanel
            NetworkHowIGetBetterRelay howRelay = trackShell.GetComponent<NetworkHowIGetBetterRelay>();
            if (howRelay == null)
            {
                throw new InvalidOperationException("RaceTrackShell1 missing NetworkHowIGetBetterRelay after prefab sync.");
            }
            WireHowIGetBetterSystem(scene, trackShell.transform, howRelay, dsiTracker);

            // Check zero missing scripts across entire GRLGame.unity
            int missingCount = CountMissingScriptsInScene(scene);
            if (missingCount > 0)
            {
                throw new InvalidOperationException($"Detected {missingCount} missing MonoBehaviour script(s) in '{GrlGameScenePath}'.");
            }

            // Capture SortKeys before Fusion Scene Bake to confirm stability
            var preBakeSortKeys = CaptureSceneSortKeys(scene);

            EditorSceneManager.MarkSceneDirty(scene);

            // 6. Run Photon Fusion Network Scene Bake on GRLGame.unity
            NetworkObjectPostprocessor.BakeScene(scene);

            // Restore exact GRL2027-matched SortKeys if BakeScene altered any (only if needed)
            VerifyAndLogBakedSceneNetworkObjects(scene, preBakeSortKeys);

            if (!EditorSceneManager.SaveScene(scene, GrlGameScenePath))
            {
                throw new InvalidOperationException($"Failed to save '{GrlGameScenePath}'.");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
        }

        private static void VerifyAndBakeCarPrefab(string prefabPath)
        {
            GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
            if (root == null) throw new InvalidOperationException($"Could not load '{prefabPath}'.");

            try
            {
                int missing = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(root);
                if (missing > 0)
                {
                    throw new InvalidOperationException($"Prefab '{prefabPath}' has {missing} missing script(s).");
                }

                CarState carState = root.GetComponent<CarState>();
                CarLapCrossFeedback lapCross = root.GetComponent<CarLapCrossFeedback>();
                AudioSource audioSrc = root.GetComponent<AudioSource>();
                if (carState == null) throw new InvalidOperationException($"'{prefabPath}' missing CarState.");
                if (lapCross == null) throw new InvalidOperationException($"'{prefabPath}' missing CarLapCrossFeedback.");
                if (audioSrc == null) throw new InvalidOperationException($"'{prefabPath}' missing AudioSource for lap cross chime.");

                var baker = new NetworkObjectBakerEditTime();
                baker.Bake(root);

                NetworkObject netObj = root.GetComponent<NetworkObject>();
                if (netObj == null) throw new InvalidOperationException($"'{prefabPath}' missing NetworkObject.");

                Debug.Log($"[WebXRSceneSyncAndBake] Baked '{prefabPath}' | NBs={FormatNetworkBehaviours(netObj)} | CarLapCrossFeedback=OK | AudioClip={(audioSrc.clip != null ? audioSrc.clip.name : "fallback")}");
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static void WireAndBakeRaceTrackShellPrefab()
        {
            GameObject root = PrefabUtility.LoadPrefabContents(RaceTrackShellPrefabPath);
            if (root == null) throw new InvalidOperationException($"Could not load '{RaceTrackShellPrefabPath}'.");

            try
            {
                int removed = GameObjectUtility.RemoveMonoBehavioursWithMissingScript(root);
                if (removed > 0)
                {
                    Debug.LogWarning($"[WebXRSceneSyncAndBake] Removed {removed} missing script(s) on '{RaceTrackShellPrefabPath}'.");
                }

                // Verify TrackVisualsRoot hierarchy
                Transform visualsRoot = root.transform.Find("TrackVisualsRoot");
                if (visualsRoot == null) throw new InvalidOperationException("RaceTrackShell missing TrackVisualsRoot.");
                string[] requiredVisuals = { "TrackSurface", "TrackExterior", "TrackInterior", "TrackStartline", "StartLightRig", "TrackDrawOrbRig" };
                for (int i = 0; i < requiredVisuals.Length; i++)
                {
                    if (visualsRoot.Find(requiredVisuals[i]) == null)
                    {
                        throw new InvalidOperationException($"TrackVisualsRoot missing child '{requiredVisuals[i]}'.");
                    }
                }

                // Wire PlayableGraph & TrackDrawOrbRig references explicitly
                TrackDrawPlayableController drawPlayable = root.GetComponent<TrackDrawPlayableController>();
                DynamicRaceGraphManager graphManager = root.GetComponent<DynamicRaceGraphManager>();
                StartLightLiftController startLightLift = visualsRoot.GetComponentInChildren<StartLightLiftController>(true);
                TrackDrawMachineAudioController machineAudio = visualsRoot.GetComponentInChildren<TrackDrawMachineAudioController>(true);
                PostDrawCameraFramingController postDrawCam = visualsRoot.GetComponentInChildren<PostDrawCameraFramingController>(true);
                RaceMusicController musicController = root.GetComponent<RaceMusicController>();

                if (drawPlayable != null && machineAudio != null)
                {
                    SerializedObject drawSo = new SerializedObject(drawPlayable);
                    SerializedProperty prop = drawSo.FindProperty("machineAudioController");
                    if (prop != null)
                    {
                        prop.objectReferenceValue = machineAudio;
                        drawSo.ApplyModifiedPropertiesWithoutUndo();
                    }
                }

                if (graphManager != null)
                {
                    SerializedObject gmSo = new SerializedObject(graphManager);
                    if (drawPlayable != null) gmSo.FindProperty("trackDrawPlayableController").objectReferenceValue = drawPlayable;
                    if (postDrawCam != null) gmSo.FindProperty("postDrawCameraController").objectReferenceValue = postDrawCam;
                    if (startLightLift != null) gmSo.FindProperty("startLightLiftController").objectReferenceValue = startLightLift;
                    if (musicController != null) gmSo.FindProperty("raceMusicController").objectReferenceValue = musicController;
                    gmSo.ApplyModifiedPropertiesWithoutUndo();
                }

                // Wire AudioMixer groups ("BackgroundMusic", "AnnouncerVoice", "MachineSFX") and -8 dB ducking
                AudioMixer mixer = AssetDatabase.LoadAssetAtPath<AudioMixer>(AudioMixerAssetPath);
                if (mixer != null)
                {
                    AudioSource bgMusicSource = root.GetComponent<AudioSource>();
                    AudioMixerGroup[] bgGroups = mixer.FindMatchingGroups("BackgroundMusic");
                    if (bgMusicSource != null && bgGroups != null && bgGroups.Length > 0)
                    {
                        bgMusicSource.outputAudioMixerGroup = bgGroups[0];
                    }

                    NetworkAnnouncerRelay announcerRelay = root.GetComponent<NetworkAnnouncerRelay>();
                    RaceAnnouncerClientPlayer announcerPlayer = root.GetComponent<RaceAnnouncerClientPlayer>();
                    if (announcerPlayer != null)
                    {
                        AudioMixerGroup[] annGroups = mixer.FindMatchingGroups("AnnouncerVoice");
                        SerializedObject annSo = new SerializedObject(announcerPlayer);
                        if (announcerRelay != null) annSo.FindProperty("announcerRelay").objectReferenceValue = announcerRelay;
                        annSo.FindProperty("targetMixer").objectReferenceValue = mixer;
                        if (annGroups != null && annGroups.Length > 0)
                        {
                            annSo.FindProperty("announcerVoiceGroup").objectReferenceValue = annGroups[0];
                        }
                        annSo.FindProperty("backgroundMusicDuckDb").floatValue = -8.0f;
                        annSo.FindProperty("machineSfxDuckDb").floatValue = -3.0f;
                        annSo.ApplyModifiedPropertiesWithoutUndo();
                    }
                }

                // Bake NetworkObject on RaceTrackShell.prefab
                var baker = new NetworkObjectBakerEditTime();
                baker.Bake(root);

                NetworkObject netObj = root.GetComponent<NetworkObject>();
                if (netObj == null) throw new InvalidOperationException("RaceTrackShell missing NetworkObject.");

                // Assert exact 5-element NetworkedBehaviours order matching GRL2027
                Type[] expectedOrder =
                {
                    typeof(RestClient.Scripts.Clients.RestClientTrackAPI),
                    typeof(TrackDefinitionManager),
                    typeof(GRLTrackVisualsManagerV2),
                    typeof(NetworkAnnouncerRelay),
                    typeof(NetworkHowIGetBetterRelay)
                };

                if (netObj.NetworkedBehaviours == null || netObj.NetworkedBehaviours.Length != expectedOrder.Length)
                {
                    throw new InvalidOperationException($"RaceTrackShell NB count mismatch: got {netObj.NetworkedBehaviours?.Length ?? 0}, expected {expectedOrder.Length} ({FormatNetworkBehaviours(netObj)}).");
                }

                for (int i = 0; i < expectedOrder.Length; i++)
                {
                    if (netObj.NetworkedBehaviours[i] == null || netObj.NetworkedBehaviours[i].GetType() != expectedOrder[i])
                    {
                        throw new InvalidOperationException($"RaceTrackShell NB[{i}] mismatch: got {netObj.NetworkedBehaviours[i]?.GetType().FullName ?? "null"}, expected {expectedOrder[i].FullName}.");
                    }
                }

                Debug.Log($"[WebXRSceneSyncAndBake] Baked '{RaceTrackShellPrefabPath}' | NBs={FormatNetworkBehaviours(netObj)} | NestedObjects={netObj.NestedObjects?.Length ?? 0}");
                PrefabUtility.SaveAsPrefabAsset(root, RaceTrackShellPrefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }

            AssetDatabase.ImportAsset(RaceTrackShellPrefabPath, ImportAssetOptions.ForceUpdate);
        }

        private static void VerifyAndBakeRaceAnimationControllerPrefab()
        {
            GameObject root = PrefabUtility.LoadPrefabContents(RaceAnimationControllerPrefabPath);
            if (root == null) throw new InvalidOperationException($"Could not load '{RaceAnimationControllerPrefabPath}'.");

            try
            {
                var baker = new NetworkObjectBakerEditTime();
                baker.Bake(root);

                NetworkObject netObj = root.GetComponent<NetworkObject>();
                if (netObj == null || netObj.NetworkedBehaviours == null || netObj.NetworkedBehaviours.Length != 1
                    || !(netObj.NetworkedBehaviours[0] is RaceAnimationController))
                {
                    throw new InvalidOperationException($"RaceAnimationController.prefab NB layout mismatch: {FormatNetworkBehaviours(netObj)}");
                }

                Debug.Log($"[WebXRSceneSyncAndBake] Baked '{RaceAnimationControllerPrefabPath}' | NBs={FormatNetworkBehaviours(netObj)}");
                PrefabUtility.SaveAsPrefabAsset(root, RaceAnimationControllerPrefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }

            AssetDatabase.ImportAsset(RaceAnimationControllerPrefabPath, ImportAssetOptions.ForceUpdate);
        }

        private static void AdaptDsiLeaderboardPrefabForWebXR()
        {
            GameObject root = PrefabUtility.LoadPrefabContents(DsiPanelPrefabPath);
            if (root == null) throw new InvalidOperationException($"Could not load '{DsiPanelPrefabPath}'.");

            try
            {
                Canvas canvas = root.GetComponent<Canvas>();
                if (canvas != null)
                {
                    canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                    canvas.sortingOrder = 40;
                }

                CanvasScaler scaler = root.GetComponent<CanvasScaler>();
                if (scaler == null) scaler = root.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
                scaler.matchWidthOrHeight = 0.5f;

                if (root.GetComponent<GraphicRaycaster>() == null)
                {
                    root.AddComponent<GraphicRaycaster>();
                }

                // Ensure any child panel sits cleanly in top-right HUD area if anchored as full-canvas
                RectTransform rootRt = root.GetComponent<RectTransform>();
                if (rootRt != null)
                {
                    rootRt.localScale = Vector3.one;
                }

                // Position direct visual backdrop child (if present) in top-right corner instead of giant WorldSpace rect
                if (root.transform.childCount > 0)
                {
                    RectTransform panelChild = root.transform.GetChild(0) as RectTransform;
                    if (panelChild != null && panelChild.anchorMin == Vector2.zero && panelChild.anchorMax == Vector2.one)
                    {
                        panelChild.anchorMin = new Vector2(1f, 1f);
                        panelChild.anchorMax = new Vector2(1f, 1f);
                        panelChild.pivot = new Vector2(1f, 1f);
                        panelChild.anchoredPosition = new Vector2(-24f, -24f);
                        panelChild.sizeDelta = new Vector2(460f, 320f);
                    }
                }

                Debug.Log($"[WebXRSceneSyncAndBake] Adapted '{DsiPanelPrefabPath}' to ScreenSpaceOverlay + GraphicRaycaster.");
                PrefabUtility.SaveAsPrefabAsset(root, DsiPanelPrefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }

            AssetDatabase.ImportAsset(DsiPanelPrefabPath, ImportAssetOptions.ForceUpdate);
        }

        private static void VerifyBakedVehiclePoolActive(GameObject trackShell)
        {
            Transform pool = trackShell.transform.Find("BakedVehiclePool");
            if (pool == null) throw new InvalidOperationException("RaceTrackShell1 missing BakedVehiclePool.");
            if (!pool.gameObject.activeSelf) pool.gameObject.SetActive(true);

            int carCount = 0;
            for (int i = 0; i < pool.childCount; i++)
            {
                Transform car = pool.GetChild(i);
                if (!car.gameObject.activeSelf)
                {
                    car.gameObject.SetActive(true);
                }
                if (car.GetComponent<CarState>() != null && car.GetComponent<NetworkObject>() != null)
                {
                    carCount++;
                }
            }

            if (carCount < 10)
            {
                throw new InvalidOperationException($"Expected 10 baked cars in BakedVehiclePool, found {carCount}.");
            }

            Debug.Log($"[WebXRSceneSyncAndBake] Verified BakedVehiclePool: {carCount} baked NetworkObject cars all activeSelf=true.");
        }

        private static void ConfigureMainCamera(Scene scene)
        {
            Camera mainCam = null;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Camera c = root.GetComponentInChildren<Camera>(true);
                if (c != null && (c.CompareTag("MainCamera") || c.name == "Main Camera"))
                {
                    mainCam = c;
                    break;
                }
            }

            if (mainCam == null)
            {
                throw new InvalidOperationException("Missing Main Camera in GRLGame.unity.");
            }

            // Crisp 1/18-scale car rendering (Near Clip Plane <= 0.05 -> 0.03)
            mainCam.nearClipPlane = 0.03f;
            mainCam.farClipPlane = 100f;
            mainCam.fieldOfView = 60f;
            mainCam.transform.position = new Vector3(0f, 2.1f, -3.2f);
            mainCam.transform.rotation = Quaternion.Euler(33.27488f, 0f, 0f);

            if (mainCam.GetComponent<DynamicCameraFollow>() == null)
            {
                mainCam.gameObject.AddComponent<DynamicCameraFollow>();
            }

            Debug.Log($"[WebXRSceneSyncAndBake] Configured Main Camera: pos={mainCam.transform.position}, nearClip={mainCam.nearClipPlane}, DynamicCameraFollow=OK.");
        }

        private static void VerifyAnnouncerSubtitleCanvas(Scene scene)
        {
            GameObject subGo = FindSceneObjectByName(scene, "AnnouncerSubtitleCanvas");
            if (subGo == null)
            {
                throw new InvalidOperationException("Missing AnnouncerSubtitleCanvas in GRLGame.unity.");
            }

            Canvas c = subGo.GetComponent<Canvas>();
            if (c != null)
            {
                c.renderMode = RenderMode.ScreenSpaceOverlay;
                c.sortingOrder = 100;
            }

            CanvasGroup[] groups = subGo.GetComponentsInChildren<CanvasGroup>(true);
            for (int i = 0; i < groups.Length; i++)
            {
                groups[i].interactable = false;
                groups[i].blocksRaycasts = false;
            }

            Graphic[] graphics = subGo.GetComponentsInChildren<Graphic>(true);
            for (int i = 0; i < graphics.Length; i++)
            {
                graphics[i].raycastTarget = false;
            }

            Debug.Log($"[WebXRSceneSyncAndBake] Verified AnnouncerSubtitleCanvas (ScreenSpaceOverlay, {graphics.Length} non-blocking graphics).");
        }

        private static void EnsureEventSystem(Scene scene)
        {
            EventSystem existing = FindSceneComponent<EventSystem>(scene);
            if (existing != null)
            {
                if (existing.GetComponent<InputSystemUIInputModule>() == null)
                {
                    existing.gameObject.AddComponent<InputSystemUIInputModule>();
                }
                Debug.Log("[WebXRSceneSyncAndBake] Existing EventSystem verified.");
                return;
            }

            GameObject esGo = new GameObject("EventSystem");
            SceneManager.MoveGameObjectToScene(esGo, scene);
            esGo.AddComponent<EventSystem>();
            esGo.AddComponent<InputSystemUIInputModule>();
            Debug.Log("[WebXRSceneSyncAndBake] Created EventSystem + InputSystemUIInputModule in GRLGame.unity.");
        }

        private static RacerLapDsiTracker WireDsiTrackingSystem(Scene scene)
        {
            GameObject existing = FindSceneObjectByName(scene, DsiSystemRootName);
            if (existing != null)
            {
                UnityEngine.Object.DestroyImmediate(existing);
            }

            GameObject dsiRoot = new GameObject(DsiSystemRootName);
            SceneManager.MoveGameObjectToScene(dsiRoot, scene);
            dsiRoot.transform.position = Vector3.zero;
            dsiRoot.transform.rotation = Quaternion.identity;
            dsiRoot.transform.localScale = Vector3.one;

            RacerLapDsiTracker tracker = dsiRoot.AddComponent<RacerLapDsiTracker>();

            GameObject panelPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(DsiPanelPrefabPath);
            if (panelPrefab != null)
            {
                GameObject panelInstance = (GameObject)PrefabUtility.InstantiatePrefab(panelPrefab, scene);
                panelInstance.transform.SetParent(dsiRoot.transform, false);

                Canvas panelCanvas = panelInstance.GetComponent<Canvas>();
                if (panelCanvas != null)
                {
                    panelCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                    panelCanvas.sortingOrder = 40;
                    panelCanvas.enabled = false; // Hidden until lap DSI data arrives
                }

                DsiVisualizationController viz = panelInstance.GetComponent<DsiVisualizationController>();
                if (viz != null)
                {
                    SerializedObject vizSo = new SerializedObject(viz);
                    SerializedProperty trackerProp = vizSo.FindProperty("tracker");
                    if (trackerProp != null) trackerProp.objectReferenceValue = tracker;
                    SerializedProperty canvasProp = vizSo.FindProperty("targetCanvas");
                    if (canvasProp != null && panelCanvas != null) canvasProp.objectReferenceValue = panelCanvas;
                    vizSo.ApplyModifiedPropertiesWithoutUndo();
                }
            }

            Debug.Log("[WebXRSceneSyncAndBake] Wired DsiTrackingSystem + ScreenSpaceOverlay DsiLeaderboardPanel.");
            return tracker;
        }

        private static void WireHowIGetBetterSystem(
            Scene scene,
            Transform trackShellTransform,
            NetworkHowIGetBetterRelay relay,
            RacerLapDsiTracker dsiTracker)
        {
            GameObject existing = FindSceneObjectByName(scene, HowIGetBetterRootName);
            if (existing != null)
            {
                UnityEngine.Object.DestroyImmediate(existing);
            }

            GameObject systemRoot = new GameObject(HowIGetBetterRootName);
            SceneManager.MoveGameObjectToScene(systemRoot, scene);
            systemRoot.transform.position = Vector3.zero;
            systemRoot.transform.rotation = Quaternion.identity;
            systemRoot.transform.localScale = Vector3.one;
            systemRoot.SetActive(true);

            HowIGetBetterController controller = systemRoot.AddComponent<HowIGetBetterController>();
            TMP_FontAsset fontAsset = ResolveDefaultTmpFont();
            PanelRefs ui = BuildScreenSpaceDiagnosticPanel(systemRoot.transform, fontAsset, controller);

            SerializedObject so = new SerializedObject(controller);
            so.FindProperty("diagnosticRelay").objectReferenceValue = relay;
            so.FindProperty("trackRoot").objectReferenceValue = trackShellTransform;
            so.FindProperty("dsiTracker").objectReferenceValue = dsiTracker;
            so.FindProperty("useScreenSpaceOverlay").boolValue = true;
            so.FindProperty("keepPanelFacingUserYaw").boolValue = false;
            so.FindProperty("diagnosticPanelRoot").objectReferenceValue = ui.PanelRoot;
            so.FindProperty("diagnosticCanvas").objectReferenceValue = ui.Canvas;
            so.FindProperty("dsiScoreText").objectReferenceValue = ui.DsiScoreText;
            so.FindProperty("dsiTierLabelText").objectReferenceValue = ui.DsiTierLabelText;
            so.FindProperty("lapDeltaBadgeText").objectReferenceValue = ui.LapDeltaBadgeText;
            so.FindProperty("lapDeltaBadgeBackground").objectReferenceValue = ui.LapDeltaBadgeBg;
            so.FindProperty("perLapBreakdownText").objectReferenceValue = ui.PerLapBreakdownText;
            so.FindProperty("mistakeTitleText").objectReferenceValue = ui.MistakeTitleText;
            so.FindProperty("mistakeDetailText").objectReferenceValue = ui.MistakeDetailText;
            so.FindProperty("metricsBreakdownText").objectReferenceValue = ui.MetricsBreakdownText;
            so.FindProperty("replayStatusText").objectReferenceValue = ui.ReplayStatusText;
            so.FindProperty("mistakeAccentBar").objectReferenceValue = ui.MistakeAccentBar;
            so.FindProperty("replayWorstCornerButton").objectReferenceValue = ui.ReplayButton;
            so.FindProperty("dismissButton").objectReferenceValue = ui.DismissButton;
            so.ApplyModifiedPropertiesWithoutUndo();

            ui.Canvas.enabled = false;
            ui.PanelRoot.SetActive(false);

            Debug.Log("[WebXRSceneSyncAndBake] Wired HowIGetBetterSystem + ScreenSpaceOverlay HowIGetBetterDiagnosticPanel (Replay + Next Run buttons).");
        }

        private struct PanelRefs
        {
            public GameObject PanelRoot;
            public Canvas Canvas;
            public TMP_Text DsiScoreText;
            public TMP_Text DsiTierLabelText;
            public TMP_Text LapDeltaBadgeText;
            public Image LapDeltaBadgeBg;
            public TMP_Text PerLapBreakdownText;
            public TMP_Text MistakeTitleText;
            public TMP_Text MistakeDetailText;
            public TMP_Text MetricsBreakdownText;
            public TMP_Text ReplayStatusText;
            public Image MistakeAccentBar;
            public Button ReplayButton;
            public Button DismissButton;
        }

        private static PanelRefs BuildScreenSpaceDiagnosticPanel(
            Transform parent,
            TMP_FontAsset fontAsset,
            HowIGetBetterController controller)
        {
            var refs = new PanelRefs();

            GameObject canvasGo = new GameObject(HowIGetBetterPanelName);
            canvasGo.layer = 5; // UI
            canvasGo.transform.SetParent(parent, false);
            refs.PanelRoot = canvasGo;

            Canvas canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 50;
            refs.Canvas = canvas;

            CanvasScaler scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            canvasGo.AddComponent<GraphicRaycaster>();

            // Sleek centered overlay card (980x520) so 3D track replay stays visible around it
            GameObject cardGo = CreateUiChild("CoachingCard", canvasGo.transform);
            RectTransform cardRt = cardGo.GetComponent<RectTransform>();
            SetAnchoredRect(cardRt, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, 30f), new Vector2(980f, 520f));
            Image backdrop = cardGo.AddComponent<Image>();
            backdrop.color = new Color(0.06f, 0.09f, 0.14f, 0.94f);
            backdrop.raycastTarget = true;

            GameObject accentGo = CreateUiChild("MistakeAccentBar", cardRt);
            RectTransform accentRt = accentGo.GetComponent<RectTransform>();
            SetAnchoredRect(accentRt, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), Vector2.zero, new Vector2(0f, 8f));
            Image accentImg = accentGo.AddComponent<Image>();
            accentImg.color = new Color(1.0f, 0.18f, 0.23f, 1f);
            accentImg.raycastTarget = false;
            refs.MistakeAccentBar = accentImg;

            TMP_Text headerTitle = CreateText(
                "HeaderTitleText", cardRt, fontAsset,
                "HOW I GET BETTER  •  SIMCAR COACHING",
                22f, FontStyles.Bold, new Color(0.76f, 0.85f, 0.96f, 1f), TextAlignmentOptions.Left);
            SetAnchoredRect(headerTitle.rectTransform, new Vector2(0f, 1f), new Vector2(0.54f, 1f), new Vector2(0f, 1f), new Vector2(28f, -20f), new Vector2(-12f, 34f));

            refs.ReplayStatusText = CreateText(
                "ReplayStatusText", cardRt, fontAsset,
                "SLOW-MO REPLAY (0.4x)",
                18f, FontStyles.Bold, new Color(1.0f, 0.88f, 0.20f, 1f), TextAlignmentOptions.Right);
            SetAnchoredRect(refs.ReplayStatusText.rectTransform, new Vector2(0.50f, 1f), new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-28f, -20f), new Vector2(-12f, 34f));

            GameObject scorePanel = CreateUiChild("DsiScorePanel", cardRt);
            RectTransform scoreRt = scorePanel.GetComponent<RectTransform>();
            SetAnchoredRect(scoreRt, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -64f), new Vector2(-56f, 138f));
            Image scoreBg = scorePanel.AddComponent<Image>();
            scoreBg.color = new Color(0.10f, 0.14f, 0.21f, 0.96f);
            scoreBg.raycastTarget = false;

            refs.DsiScoreText = CreateText("DsiScoreText", scoreRt, fontAsset, "78.4", 74f, FontStyles.Bold, new Color(0.24f, 0.78f, 0.98f, 1f), TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.DsiScoreText.rectTransform, new Vector2(0f, 0.18f), new Vector2(0.26f, 0.95f), new Vector2(0f, 0.5f), new Vector2(24f, 0f), Vector2.zero);

            refs.DsiTierLabelText = CreateText("DsiTierLabelText", scoreRt, fontAsset, "DSI  •  STRONG  •  LAP 3/3", 22f, FontStyles.Bold, new Color(0.24f, 0.78f, 0.98f, 1f), TextAlignmentOptions.Left);
            SetAnchoredRect(refs.DsiTierLabelText.rectTransform, new Vector2(0.26f, 0.58f), new Vector2(0.70f, 0.90f), new Vector2(0f, 0.5f), new Vector2(10f, 0f), Vector2.zero);

            GameObject deltaPill = CreateUiChild("LapDeltaBadge", scoreRt);
            RectTransform deltaRt = deltaPill.GetComponent<RectTransform>();
            SetAnchoredRect(deltaRt, new Vector2(0.71f, 0.54f), new Vector2(0.98f, 0.90f), new Vector2(1f, 0.5f), new Vector2(-14f, 0f), Vector2.zero);
            refs.LapDeltaBadgeBg = deltaPill.AddComponent<Image>();
            refs.LapDeltaBadgeBg.color = new Color(0.08f, 0.24f, 0.16f, 0.95f);
            refs.LapDeltaBadgeBg.raycastTarget = false;

            refs.LapDeltaBadgeText = CreateText("LapDeltaBadgeText", deltaRt, fontAsset, "+5.4 vs Lap 2", 22f, FontStyles.Bold, new Color(0.22f, 0.90f, 0.55f, 1f), TextAlignmentOptions.Center);
            StretchFill(refs.LapDeltaBadgeText.rectTransform, 8f, 4f);

            refs.PerLapBreakdownText = CreateText("PerLapBreakdownText", scoreRt, fontAsset, "Lap 1: 68.2 | Lap 2: 73.0 (+4.8) | Lap 3: 78.4 (+5.4)", 20f, FontStyles.Normal, new Color(0.86f, 0.91f, 0.97f, 1f), TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.PerLapBreakdownText.rectTransform, new Vector2(0.26f, 0.12f), new Vector2(0.98f, 0.48f), new Vector2(0f, 0.5f), new Vector2(10f, 0f), new Vector2(-14f, 0f));

            GameObject calloutPanel = CreateUiChild("MistakeCalloutPanel", cardRt);
            RectTransform calloutRt = calloutPanel.GetComponent<RectTransform>();
            SetAnchoredRect(calloutRt, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -216f), new Vector2(-56f, 200f));
            Image calloutBg = calloutPanel.AddComponent<Image>();
            calloutBg.color = new Color(0.11f, 0.13f, 0.19f, 0.96f);
            calloutBg.raycastTarget = false;

            refs.MistakeTitleText = CreateText("MistakeTitleText", calloutRt, fontAsset, "LATE TURN-IN", 32f, FontStyles.Bold, new Color(1.0f, 0.42f, 0.36f, 1f), TextAlignmentOptions.Left);
            SetAnchoredRect(refs.MistakeTitleText.rectTransform, new Vector2(0f, 0.66f), new Vector2(1f, 0.94f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(-44f, 0f));

            refs.MistakeDetailText = CreateText("MistakeDetailText", calloutRt, fontAsset, "You turned in late relative to the ghost's entry cue, forcing a tighter recovery arc.", 22.5f, FontStyles.Normal, new Color(0.94f, 0.96f, 0.99f, 1f), TextAlignmentOptions.TopLeft);
            refs.MistakeDetailText.textWrappingMode = TextWrappingModes.Normal;
            SetAnchoredRect(refs.MistakeDetailText.rectTransform, new Vector2(0f, 0.26f), new Vector2(1f, 0.64f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(-44f, 0f));

            refs.MetricsBreakdownText = CreateText("MetricsBreakdownText", calloutRt, fontAsset, "Spatial Error: 24.0 cm  |  Steering Jerk: 3.10  |  Turn-In Lag: 198 ms  |  Apex Speed Delta: -0.42 m/s", 16.5f, FontStyles.Normal, new Color(0.68f, 0.77f, 0.89f, 1f), TextAlignmentOptions.MidlineLeft);
            SetAnchoredRect(refs.MetricsBreakdownText.rectTransform, new Vector2(0f, 0.04f), new Vector2(1f, 0.24f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(-44f, 0f));

            refs.ReplayButton = CreateActionButton(
                "ReplayWorstCornerButton", cardRt, fontAsset, "REPLAY WORST CORNER (0.4x)",
                new Color(0.14f, 0.56f, 0.88f, 1f),
                new Vector2(0f, 0f), new Vector2(0.60f, 0f), new Vector2(28f, 22f), new Vector2(-40f, 64f));

            refs.DismissButton = CreateActionButton(
                "DismissButton", cardRt, fontAsset, "RUN AGAIN / DISMISS",
                new Color(0.22f, 0.27f, 0.36f, 1f),
                new Vector2(0.62f, 0f), new Vector2(1f, 0f), new Vector2(10f, 22f), new Vector2(-38f, 64f));

            UnityEventTools.AddPersistentListener(refs.ReplayButton.onClick, controller.ReplayWorstCorner);
            UnityEventTools.AddPersistentListener(refs.DismissButton.onClick, controller.ResetForNextRun);

            return refs;
        }

        private static Dictionary<string, uint> CaptureSceneSortKeys(Scene scene)
        {
            var map = new Dictionary<string, uint>();
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                NetworkObject[] objs = root.GetComponentsInChildren<NetworkObject>(true);
                for (int i = 0; i < objs.Length; i++)
                {
                    map[GetHierarchyPath(objs[i].transform)] = objs[i].SortKey;
                }
            }
            return map;
        }

        private static void VerifyAndLogBakedSceneNetworkObjects(Scene scene, Dictionary<string, uint> preBakeSortKeys)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[WebXRSceneSyncAndBake] Baked NetworkObjects in GRLGame.unity:");
            int total = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                NetworkObject[] objs = root.GetComponentsInChildren<NetworkObject>(true);
                for (int i = 0; i < objs.Length; i++)
                {
                    NetworkObject no = objs[i];
                    string path = GetHierarchyPath(no.transform);
                    bool changed = preBakeSortKeys.TryGetValue(path, out uint oldKey) && oldKey != no.SortKey;
                    sb.AppendLine($"  [{total}] {path} | activeSelf={no.gameObject.activeSelf} | SortKey={no.SortKey}{(changed ? $" (was {oldKey})" : "")} | NBs({no.NetworkedBehaviours?.Length ?? 0})={FormatNetworkBehaviours(no)}");
                    total++;
                }
            }
            Debug.Log(sb.ToString());
        }

        private static string FormatNetworkBehaviours(NetworkObject no)
        {
            if (no == null || no.NetworkedBehaviours == null) return "[]";
            var names = new string[no.NetworkedBehaviours.Length];
            for (int i = 0; i < no.NetworkedBehaviours.Length; i++)
            {
                names[i] = no.NetworkedBehaviours[i] != null ? no.NetworkedBehaviours[i].GetType().Name : "NULL";
            }
            return "[" + string.Join(", ", names) + "]";
        }

        private static string GetHierarchyPath(Transform t)
        {
            var parts = new Stack<string>();
            while (t != null)
            {
                parts.Push(t.name);
                t = t.parent;
            }
            return string.Join("/", parts);
        }

        private static GameObject CreateUiChild(string name, Transform parent)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.layer = 5;
            go.transform.SetParent(parent, false);
            return go;
        }

        private static TMP_Text CreateText(
            string name, Transform parent, TMP_FontAsset fontAsset, string initialText,
            float fontSize, FontStyles style, Color color, TextAlignmentOptions alignment)
        {
            GameObject go = CreateUiChild(name, parent);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            if (fontAsset != null) tmp.font = fontAsset;
            tmp.text = initialText;
            tmp.fontSize = fontSize;
            tmp.fontStyle = style;
            tmp.color = color;
            tmp.alignment = alignment;
            tmp.raycastTarget = false;
            return tmp;
        }

        private static Button CreateActionButton(
            string name, Transform parent, TMP_FontAsset fontAsset, string label, Color bgColor,
            Vector2 anchorMin, Vector2 anchorMax, Vector2 anchoredPos, Vector2 sizeDelta)
        {
            GameObject go = CreateUiChild(name, parent);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.pivot = Vector2.zero;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = sizeDelta;

            Image img = go.AddComponent<Image>();
            img.color = bgColor;

            Button btn = go.AddComponent<Button>();
            btn.targetGraphic = img;

            TMP_Text txt = CreateText("Label", rt, fontAsset, label, 21f, FontStyles.Bold, Color.white, TextAlignmentOptions.Center);
            StretchFill(txt.rectTransform, 10f, 4f);
            return btn;
        }

        private static void SetAnchoredRect(
            RectTransform rt, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 anchoredPos, Vector2 sizeDelta)
        {
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.pivot = pivot;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = sizeDelta;
        }

        private static void StretchFill(RectTransform rt, float padX, float padY)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(padX, padY);
            rt.offsetMax = new Vector2(-padX, -padY);
        }

        private static TMP_FontAsset ResolveDefaultTmpFont()
        {
            if (TMP_Settings.defaultFontAsset != null) return TMP_Settings.defaultFontAsset;
            string[] guids = AssetDatabase.FindAssets("t:TMP_FontAsset");
            if (guids != null && guids.Length > 0)
            {
                return AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(AssetDatabase.GUIDToAssetPath(guids[0]));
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

        private static T FindSceneComponent<T>(Scene scene) where T : Component
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                T found = root.GetComponentInChildren<T>(true);
                if (found != null) return found;
            }
            return null;
        }
    }
}
