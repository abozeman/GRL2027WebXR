using System;
using System.IO;
using Assets.Scripts.Managers;
using GRL.BroadcastCamera;
using Racing.Playables;
using TMPro;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent Editor tool that wires the client-side NascarBroadcastDirector onto Main Camera
    /// and creates:
    ///   1. Dark-themed bottom-left 2D SpectatorBroadcastHUD (Screen Space - Overlay)
    ///   2. 120ms XR Comfort Fade Canvas (Screen Space - Camera, stereo-safe, disabled at rest)
    ///   3. Dark-themed World-Space Spatial XR Perch Panel (>= 56dp target buttons for hand-raycast / controller UI)
    /// in Assets/Scenes/GRLGame.unity.
    /// - Strictly client-side (never modifies RaceTrackShell or any networked server prefab).
    /// - Preserves TelemetrySceneObjectPlaceholder SortKey (3031102390) on save.
    /// </summary>
    public static class WebXRNascarBroadcastSetup
    {
        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";
        private const string HudCanvasName = "SpectatorBroadcastHUD";
        private const string XrFadeCanvasName = "XrSpectatorComfortFade";
        private const string XrSpatialCanvasName = "XrSpectatorSpatialHUD";

        [MenuItem("Tools/GRL WebXR/Wire NASCAR Spectator Broadcast Director in GRLGame")]
        public static void SetupMenu()
        {
            SetupInternal();
        }

        public static void SetupFromBatch()
        {
            try
            {
                SetupInternal();
                VerifyWebGLPlayerScriptCompilation();
                Debug.Log("[WebXRNascarBroadcastSetup] NascarBroadcastDirector (12 shots + 4 schemes) + 2D HUD + XR Comfort Fade + Spatial Perch Panel wired & WebGL compilation verified (0 errors).");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WebXRNascarBroadcastSetup] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        public static void SetupAllScenesFromBatch()
        {
            try
            {
                WebXRSpectatorLobbySetup.SetupInternal();
                SetupInternal();
                VerifyWebGLPlayerScriptCompilation();
                Debug.Log("[WebXRNascarBroadcastSetup] Reconciled GRLLobby.unity + GRLGame.unity and verified WebGL Player script compilation (0 errors).");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WebXRNascarBroadcastSetup] SetupAllScenesFromBatch FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        private static void VerifyWebGLPlayerScriptCompilation()
        {
            string tempDir = Path.Combine("Temp", "WebGLPlayerScriptCheck");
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

            Debug.Log($"[WebXRNascarBroadcastSetup] WebGL Player script compilation SUCCEEDED ({assemblyCount} player assemblies built under UNITY_WEBGL && !UNITY_EDITOR).");
        }

        public static void SetupInternal()
        {
            Scene scene = EditorSceneManager.OpenScene(GrlGameScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException($"Failed to open '{GrlGameScenePath}'.");
            }

            Camera mainCam = FindMainCamera(scene);
            if (mainCam == null)
            {
                throw new InvalidOperationException($"Main Camera not found in '{GrlGameScenePath}'.");
            }

            // 1. Attach NascarBroadcastDirector strictly on local Main Camera (never on server/networked prefabs)
            NascarBroadcastDirector director = mainCam.GetComponent<NascarBroadcastDirector>();
            if (director == null)
            {
                director = mainCam.gameObject.AddComponent<NascarBroadcastDirector>();
                Debug.Log($"[WebXRNascarBroadcastSetup] Added NascarBroadcastDirector to '{mainCam.gameObject.name}'.");
            }

            // Resolve scene track/race managers (read-only references; never modifies RaceTrackShell)
            GRLTrackVisualsManagerV2 trackVisuals = FindComponentInScene<GRLTrackVisualsManagerV2>(scene);
            RaceAnimationController raceAnim = FindComponentInScene<RaceAnimationController>(scene);
            PostDrawCameraFramingController postDrawCam = FindComponentInScene<PostDrawCameraFramingController>(scene);

            TMP_FontAsset fontAsset = ResolveDefaultTmpFont();

            // 2. Rebuild dark-themed bottom-left 2D SpectatorBroadcastHUD Canvas (12 shots + Scheme + Reroll + Hide) + optional driver [TV Cam] toggle
            Build2DSpectatorHud(
                scene,
                fontAsset,
                out Canvas hudCanvas,
                out GameObject hudDockGo,
                out TextMeshProUGUI statusText,
                out Button autoTvBtn,
                out Image autoTvImg,
                out TextMeshProUGUI autoTvLabel,
                out Button schemeCycleBtn,
                out Image schemeCycleImg,
                out TextMeshProUGUI schemeCycleLabel,
                out Button rerollCutBtn,
                out Button hideHudBtn,
                out Button[] camButtons,
                out Image[] camButtonImages,
                out Button driverTvCamBtn,
                out Image driverTvCamImg,
                out TextMeshProUGUI driverTvCamLabel);

            // 3. Rebuild stereo-safe 120ms XR Comfort Fade Canvas (ScreenSpaceCamera so it works in VR & 2D)
            BuildXrComfortFadeCanvas(
                scene,
                mainCam,
                out Canvas xrFadeCanvas,
                out CanvasGroup xrFadeGroup);

            // 4. Rebuild dark-themed World-Space Spatial XR Perch Panel (>= 56dp target sizing)
            BuildXrSpatialPerchHud(
                scene,
                mainCam,
                fontAsset,
                out Canvas xrSpatialCanvas,
                out GameObject xrSpatialDockGo,
                out TextMeshProUGUI xrSpatialStatus,
                out Button xrSpatialAutoTvBtn,
                out Image xrSpatialAutoTvImg,
                out TextMeshProUGUI xrSpatialAutoTvLabel,
                out Button[] xrPerchBtns,
                out Image[] xrPerchImgs);

            // 5. Wire all Inspector bindings & default 4 Broadcast Scheme presets on NascarBroadcastDirector
            SerializedObject dirSo = new SerializedObject(director);
            dirSo.FindProperty("targetCamera").objectReferenceValue = mainCam;
            dirSo.FindProperty("trackVisualsManager").objectReferenceValue = trackVisuals;
            dirSo.FindProperty("raceAnimationController").objectReferenceValue = raceAnim;
            dirSo.FindProperty("postDrawCameraController").objectReferenceValue = postDrawCam;
            dirSo.FindProperty("raceTrackShellTransform").objectReferenceValue = trackVisuals != null ? trackVisuals.transform : null;
            dirSo.FindProperty("activateAutomaticallyInSpectatorMode").boolValue = true;
            dirSo.FindProperty("autoActivateWhenNoLocalCarAuthority").boolValue = true;
            dirSo.FindProperty("forcedSpectatorGraceSeconds").floatValue = 1.0f;
            dirSo.FindProperty("forceDirectorActive").boolValue = false;
            dirSo.FindProperty("autoTvEnabled").boolValue = true;

            // Default Broadcast Scheme & 4 serialized scheme preset profiles
            dirSo.FindProperty("activeScheme").enumValueIndex = (int)NascarBroadcastDirector.BroadcastScheme.FOX_Sunday_Live;
            dirSo.FindProperty("verticalSafeFraming").boolValue = false;
            WireDefaultSchemeProfiles(dirSo.FindProperty("schemeProfiles"));

            // XR Comfort defaults
            dirSo.FindProperty("editorSimulateImmersiveXr").boolValue = false;
            dirSo.FindProperty("xrPerchMinHoldSeconds").floatValue = 6.0f;
            dirSo.FindProperty("xrPerchMaxHoldSeconds").floatValue = 8.0f;
            dirSo.FindProperty("xrComfortFadeDurationSeconds").floatValue = 0.12f;

            // 2D HUD bindings
            dirSo.FindProperty("hudCanvas").objectReferenceValue = hudCanvas;
            dirSo.FindProperty("hudPanelRoot").objectReferenceValue = hudDockGo;
            dirSo.FindProperty("statusLabel").objectReferenceValue = statusText;
            dirSo.FindProperty("autoTvButton").objectReferenceValue = autoTvBtn;
            dirSo.FindProperty("autoTvButtonImage").objectReferenceValue = autoTvImg;
            dirSo.FindProperty("autoTvButtonLabel").objectReferenceValue = autoTvLabel;
            dirSo.FindProperty("schemeCycleButton").objectReferenceValue = schemeCycleBtn;
            dirSo.FindProperty("schemeCycleButtonImage").objectReferenceValue = schemeCycleImg;
            dirSo.FindProperty("schemeCycleButtonLabel").objectReferenceValue = schemeCycleLabel;
            dirSo.FindProperty("rerollCutButton").objectReferenceValue = rerollCutBtn;
            dirSo.FindProperty("hideHudButton").objectReferenceValue = hideHudBtn;
            dirSo.FindProperty("driverTvCamToggleButton").objectReferenceValue = driverTvCamBtn;
            dirSo.FindProperty("driverTvCamToggleImage").objectReferenceValue = driverTvCamImg;
            dirSo.FindProperty("driverTvCamToggleLabel").objectReferenceValue = driverTvCamLabel;

            int camArrayLen = NascarBroadcastDirector.ShotCount + 1;
            SerializedProperty btnsProp = dirSo.FindProperty("cameraButtons");
            btnsProp.arraySize = camArrayLen;
            SerializedProperty imgsProp = dirSo.FindProperty("cameraButtonImages");
            imgsProp.arraySize = camArrayLen;
            for (int i = 0; i < camArrayLen; i++)
            {
                btnsProp.GetArrayElementAtIndex(i).objectReferenceValue = camButtons[i];
                imgsProp.GetArrayElementAtIndex(i).objectReferenceValue = camButtonImages[i];
            }

            // XR Comfort Fade & Spatial Panel bindings
            dirSo.FindProperty("xrComfortFadeCanvas").objectReferenceValue = xrFadeCanvas;
            dirSo.FindProperty("xrComfortFadeGroup").objectReferenceValue = xrFadeGroup;
            dirSo.FindProperty("xrSpatialHudCanvas").objectReferenceValue = xrSpatialCanvas;
            dirSo.FindProperty("xrSpatialPanelRoot").objectReferenceValue = xrSpatialDockGo;
            dirSo.FindProperty("xrSpatialStatusLabel").objectReferenceValue = xrSpatialStatus;
            dirSo.FindProperty("xrSpatialAutoTvButton").objectReferenceValue = xrSpatialAutoTvBtn;
            dirSo.FindProperty("xrSpatialAutoTvButtonImage").objectReferenceValue = xrSpatialAutoTvImg;
            dirSo.FindProperty("xrSpatialAutoTvButtonLabel").objectReferenceValue = xrSpatialAutoTvLabel;

            SerializedProperty xrBtnsProp = dirSo.FindProperty("xrPerchButtons");
            xrBtnsProp.arraySize = 4;
            SerializedProperty xrImgsProp = dirSo.FindProperty("xrPerchButtonImages");
            xrImgsProp.arraySize = 4;
            for (int i = 0; i < 4; i++)
            {
                xrBtnsProp.GetArrayElementAtIndex(i).objectReferenceValue = xrPerchBtns[i];
                xrImgsProp.GetArrayElementAtIndex(i).objectReferenceValue = xrPerchImgs[i];
            }

            dirSo.ApplyModifiedPropertiesWithoutUndo();

            int missingScripts = CountMissingScripts(scene);
            if (missingScripts > 0)
            {
                throw new InvalidOperationException($"Found {missingScripts} missing script(s) in '{GrlGameScenePath}'.");
            }

            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene, GrlGameScenePath))
            {
                throw new InvalidOperationException($"Failed to save '{GrlGameScenePath}'.");
            }

            AssetDatabase.SaveAssets();
            RestorePlaceholderSortKeyInSceneFile();

            Debug.Log(
                $"[WebXRNascarBroadcastSetup] Bound references -> " +
                $"MainCamera={(mainCam != null ? mainCam.name : "null")} | " +
                $"TrackVisuals={(trackVisuals != null ? trackVisuals.name : "null")} | " +
                $"RaceAnim={(raceAnim != null ? raceAnim.name : "null")} | " +
                $"PostDrawCam={(postDrawCam != null ? postDrawCam.name : "null")} | " +
                $"XrFade={xrFadeCanvas.name} | XrSpatial={xrSpatialCanvas.name}.");
        }

        private static void WireDefaultSchemeProfiles(SerializedProperty profilesProp)
        {
            NascarBroadcastDirector.BroadcastSchemeProfile[] defaults = NascarBroadcastDirector.CreateDefaultSchemeProfiles();
            profilesProp.arraySize = defaults.Length;

            for (int i = 0; i < defaults.Length; i++)
            {
                NascarBroadcastDirector.BroadcastSchemeProfile src = defaults[i];
                SerializedProperty elem = profilesProp.GetArrayElementAtIndex(i);
                elem.FindPropertyRelative("scheme").enumValueIndex = (int)src.scheme;
                elem.FindPropertyRelative("displayName").stringValue = src.displayName;
                elem.FindPropertyRelative("shortHudLabel").stringValue = src.shortHudLabel;
                elem.FindPropertyRelative("minHold").floatValue = src.minHold;
                elem.FindPropertyRelative("maxHold").floatValue = src.maxHold;
                elem.FindPropertyRelative("shakeMultiplier").floatValue = src.shakeMultiplier;
                elem.FindPropertyRelative("autoHideHud").boolValue = src.autoHideHud;
                elem.FindPropertyRelative("verticalSafeFraming").boolValue = src.verticalSafeFraming;
                elem.FindPropertyRelative("verticalSafeFovMultiplier").floatValue = src.verticalSafeFovMultiplier;

                SerializedProperty weightsProp = elem.FindPropertyRelative("shotWeights");
                weightsProp.arraySize = NascarBroadcastDirector.ShotCount;
                for (int w = 0; w < NascarBroadcastDirector.ShotCount; w++)
                {
                    weightsProp.GetArrayElementAtIndex(w).floatValue = src.shotWeights[w];
                }
            }
        }

        private static void Build2DSpectatorHud(
            Scene scene,
            TMP_FontAsset fontAsset,
            out Canvas canvas,
            out GameObject dockGo,
            out TextMeshProUGUI statusText,
            out Button autoTvBtn,
            out Image autoTvImg,
            out TextMeshProUGUI autoTvLabel,
            out Button schemeCycleBtn,
            out Image schemeCycleImg,
            out TextMeshProUGUI schemeCycleLabel,
            out Button rerollCutBtn,
            out Button hideHudBtn,
            out Button[] camButtons,
            out Image[] camButtonImages,
            out Button driverTvCamBtn,
            out Image driverTvCamImg,
            out TextMeshProUGUI driverTvCamLabel)
        {
            GameObject existingHud = FindRootByName(scene, HudCanvasName);
            if (existingHud != null)
            {
                UnityEngine.Object.DestroyImmediate(existingHud);
            }

            GameObject canvasGo = new GameObject(HudCanvasName);
            canvasGo.layer = 5;
            SceneManager.MoveGameObjectToScene(canvasGo, scene);

            canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 65;
            canvas.enabled = false;

            CanvasScaler scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            canvasGo.AddComponent<GraphicRaycaster>();

            dockGo = new GameObject("SpectatorHudDock", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup));
            dockGo.layer = 5;
            dockGo.transform.SetParent(canvasGo.transform, false);

            RectTransform dockRt = dockGo.GetComponent<RectTransform>();
            dockRt.anchorMin = new Vector2(0f, 0f);
            dockRt.anchorMax = new Vector2(0f, 0f);
            dockRt.pivot = new Vector2(0f, 0f);
            dockRt.anchoredPosition = new Vector2(24f, 24f);
            dockRt.sizeDelta = new Vector2(900f, 114f);

            Image dockBg = dockGo.GetComponent<Image>();
            dockBg.color = new Color(0.05f, 0.07f, 0.11f, 0.88f);
            dockBg.raycastTarget = true;

            VerticalLayoutGroup vlg = dockGo.GetComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(10, 10, 7, 7);
            vlg.spacing = 5f;
            vlg.childAlignment = TextAnchor.UpperLeft;
            vlg.childControlWidth = true;
            vlg.childControlHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            CreateAccentLine(dockRt, new Color(0.10f, 0.72f, 0.90f, 0.92f));

            statusText = CreateStatusLabel(dockRt, "SPECTATOR TV [FOX SUNDAY LIVE]  •  PRE-RACE / START LIGHTS", 13f, 18f, fontAsset);

            // Row 1: Auto TV, Scheme Cycle [Tab], Reroll [R], and Stations 1-6
            GameObject row1Go = CreateHorizontalRow(dockRt, "ControlsRow", 32f, 5f);

            autoTvBtn = CreateHudButton(
                row1Go.transform,
                "AutoTvToggleButton",
                "AUTO TV: ON",
                114f,
                30f,
                12f,
                new Color(0.76f, 0.14f, 0.18f, 0.98f),
                fontAsset,
                out autoTvImg,
                out autoTvLabel);

            schemeCycleBtn = CreateHudButton(
                row1Go.transform,
                "SchemeCycleButton",
                "[Tab] FOX LIVE",
                138f,
                30f,
                12f,
                new Color(0.12f, 0.36f, 0.72f, 0.96f),
                fontAsset,
                out schemeCycleImg,
                out schemeCycleLabel);

            rerollCutBtn = CreateHudButton(
                row1Go.transform,
                "RerollCutButton",
                "[R] Cut",
                70f,
                30f,
                12f,
                new Color(0.20f, 0.24f, 0.34f, 0.94f),
                fontAsset,
                out _,
                out _);

            camButtons = new Button[NascarBroadcastDirector.ShotCount + 1];
            camButtonImages = new Image[NascarBroadcastDirector.ShotCount + 1];

            CreateCameraSlot(row1Go.transform, 1, "CamBtn_1_ApexBlimp", "[1] Blimp", 84f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 2, "CamBtn_2_FenceWhip", "[2] Fence", 84f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 3, "CamBtn_3_RailDolly", "[3] Rail", 78f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 4, "CamBtn_4_Gopher", "[4] Gopher", 90f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 5, "CamBtn_5_Finish", "[5] Finish", 86f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row1Go.transform, 6, "CamBtn_6_Infield", "[6] Infield", 88f, 30f, 12f, fontAsset, camButtons, camButtonImages);

            // Row 2: Expanded Shots 7-12, Free Orbit [F], and Hide HUD [H]
            GameObject row2Go = CreateHorizontalRow(dockRt, "ExpandedShotsRow", 32f, 5f);

            CreateCameraSlot(row2Go.transform, 7, "CamBtn_7_RoofCam", "[7] Roof", 84f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 8, "CamBtn_8_RearBumper", "[8] Bumper", 96f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 9, "CamBtn_9_SplitterNose", "[9] Nose", 84f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 10, "CamBtn_10_BackstretchCable", "[0] Cable", 88f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 11, "CamBtn_11_BattleZoom", "[-] Battle", 90f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 12, "CamBtn_12_MegalodonHero", "[=] Hero", 84f, 30f, 12f, fontAsset, camButtons, camButtonImages);
            CreateCameraSlot(row2Go.transform, 0, "CamBtn_0_FreeOrbit", "[F] Orbit", 86f, 30f, 12f, fontAsset, camButtons, camButtonImages);

            hideHudBtn = CreateHudButton(
                row2Go.transform,
                "HideHudButton",
                "[H] Hide UI",
                94f,
                30f,
                12f,
                new Color(0.16f, 0.18f, 0.25f, 0.92f),
                fontAsset,
                out _,
                out _);

            dockGo.SetActive(false);

            // Optional compact [TV Cam] toggle pill for Practice SimCar drivers (bottom-left above dock, hidden by default)
            driverTvCamBtn = CreateHudButton(
                canvasGo.transform,
                "DriverTvCamToggleButton",
                "[TV Cam]",
                118f,
                34f,
                13f,
                new Color(0.11f, 0.14f, 0.20f, 0.92f),
                fontAsset,
                out driverTvCamImg,
                out driverTvCamLabel);
            RectTransform tvBtnRt = driverTvCamBtn.GetComponent<RectTransform>();
            tvBtnRt.anchorMin = new Vector2(0f, 0f);
            tvBtnRt.anchorMax = new Vector2(0f, 0f);
            tvBtnRt.pivot = new Vector2(0f, 0f);
            tvBtnRt.anchoredPosition = new Vector2(24f, 146f);
            driverTvCamBtn.gameObject.SetActive(false);
        }

        private static GameObject CreateHorizontalRow(RectTransform parent, string name, float preferredHeight, float spacing)
        {
            GameObject rowGo = new GameObject(name, typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            rowGo.layer = 5;
            rowGo.transform.SetParent(parent, false);
            rowGo.GetComponent<LayoutElement>().preferredHeight = preferredHeight;

            HorizontalLayoutGroup hlg = rowGo.GetComponent<HorizontalLayoutGroup>();
            hlg.spacing = spacing;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = false;
            hlg.childControlHeight = false;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;
            return rowGo;
        }

        private static void BuildXrComfortFadeCanvas(
            Scene scene,
            Camera mainCam,
            out Canvas fadeCanvas,
            out CanvasGroup fadeGroup)
        {
            GameObject existing = FindRootByName(scene, XrFadeCanvasName);
            if (existing != null)
            {
                UnityEngine.Object.DestroyImmediate(existing);
            }

            GameObject canvasGo = new GameObject(XrFadeCanvasName);
            canvasGo.layer = 5;
            SceneManager.MoveGameObjectToScene(canvasGo, scene);

            fadeCanvas = canvasGo.AddComponent<Canvas>();
            // ScreenSpaceCamera renders cleanly across stereoscopic WebXR / Quest eyes and 2D preview
            fadeCanvas.renderMode = RenderMode.ScreenSpaceCamera;
            fadeCanvas.worldCamera = mainCam;
            fadeCanvas.planeDistance = 0.08f;
            fadeCanvas.sortingOrder = 120;
            fadeCanvas.enabled = false;

            fadeGroup = canvasGo.AddComponent<CanvasGroup>();
            fadeGroup.alpha = 0f;
            fadeGroup.interactable = false;
            fadeGroup.blocksRaycasts = false;

            GameObject blackGo = new GameObject("FadeQuad", typeof(RectTransform), typeof(Image));
            blackGo.layer = 5;
            blackGo.transform.SetParent(canvasGo.transform, false);

            RectTransform rt = blackGo.GetComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            Image blackImg = blackGo.GetComponent<Image>();
            blackImg.color = Color.black;
            blackImg.raycastTarget = false;
        }

        private static void BuildXrSpatialPerchHud(
            Scene scene,
            Camera mainCam,
            TMP_FontAsset fontAsset,
            out Canvas spatialCanvas,
            out GameObject dockGo,
            out TextMeshProUGUI statusText,
            out Button autoTvBtn,
            out Image autoTvImg,
            out TextMeshProUGUI autoTvLabel,
            out Button[] perchButtons,
            out Image[] perchButtonImages)
        {
            GameObject existing = FindRootByName(scene, XrSpatialCanvasName);
            if (existing != null)
            {
                UnityEngine.Object.DestroyImmediate(existing);
            }

            GameObject canvasGo = new GameObject(XrSpatialCanvasName);
            canvasGo.layer = 5;
            SceneManager.MoveGameObjectToScene(canvasGo, scene);

            spatialCanvas = canvasGo.AddComponent<Canvas>();
            spatialCanvas.renderMode = RenderMode.WorldSpace;
            spatialCanvas.worldCamera = mainCam;
            spatialCanvas.sortingOrder = 70;
            spatialCanvas.enabled = false;

            CanvasScaler scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 10f;

            canvasGo.AddComponent<GraphicRaycaster>();

            // World-space physical dimensions: 688x134 px * 0.0012 = 0.826m x 0.161m at 1.15m distance.
            // Button height = 68px (>= 56dp comfort raycast target size for Quest/WebXR hand & controller pointers).
            RectTransform canvasRt = canvasGo.GetComponent<RectTransform>();
            canvasRt.sizeDelta = new Vector2(688f, 134f);
            canvasRt.localScale = Vector3.one * 0.0012f;

            dockGo = new GameObject("XrSpatialPerchDock", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup));
            dockGo.layer = 5;
            dockGo.transform.SetParent(canvasRt, false);

            RectTransform dockRt = dockGo.GetComponent<RectTransform>();
            dockRt.anchorMin = Vector2.zero;
            dockRt.anchorMax = Vector2.one;
            dockRt.offsetMin = Vector2.zero;
            dockRt.offsetMax = Vector2.zero;

            Image dockBg = dockGo.GetComponent<Image>();
            dockBg.color = new Color(0.05f, 0.07f, 0.11f, 0.92f);
            dockBg.raycastTarget = true;

            VerticalLayoutGroup vlg = dockGo.GetComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(14, 14, 12, 12);
            vlg.spacing = 10f;
            vlg.childAlignment = TextAnchor.UpperLeft;
            vlg.childControlWidth = true;
            vlg.childControlHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            CreateAccentLine(dockRt, new Color(0.12f, 0.78f, 0.96f, 0.96f));

            statusText = CreateStatusLabel(dockRt, "XR AUTO PERCH  •  START/FINISH WALL PERCH", 18f, 24f, fontAsset);

            GameObject rowGo = new GameObject("PerchControlsRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            rowGo.layer = 5;
            rowGo.transform.SetParent(dockRt, false);
            rowGo.GetComponent<LayoutElement>().preferredHeight = 68f;

            HorizontalLayoutGroup hlg = rowGo.GetComponent<HorizontalLayoutGroup>();
            hlg.spacing = 10f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = false;
            hlg.childControlHeight = false;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            autoTvBtn = CreateHudButton(
                rowGo.transform,
                "XrAutoTvButton",
                "AUTO TV\nON",
                122f,
                68f,
                16f,
                new Color(0.76f, 0.14f, 0.18f, 0.98f),
                fontAsset,
                out autoTvImg,
                out autoTvLabel);

            perchButtons = new Button[4];
            perchButtonImages = new Image[4];

            CreateXrPerchSlot(rowGo.transform, 0, "XrPerchBtn_0_StartFinish", "[1]\nSTART WALL", 124f, fontAsset, perchButtons, perchButtonImages);
            CreateXrPerchSlot(rowGo.transform, 1, "XrPerchBtn_1_ApexTower", "[2]\nAPEX TOWER", 124f, fontAsset, perchButtons, perchButtonImages);
            CreateXrPerchSlot(rowGo.transform, 2, "XrPerchBtn_2_ApronLow", "[3]\nAPRON LOW", 122f, fontAsset, perchButtons, perchButtonImages);
            CreateXrPerchSlot(rowGo.transform, 3, "XrPerchBtn_3_Backstretch", "[4]\nBACKSTRETCH", 128f, fontAsset, perchButtons, perchButtonImages);

            dockGo.SetActive(false);
        }

        private static void CreateAccentLine(RectTransform parent, Color color)
        {
            GameObject accentGo = new GameObject("TopAccentBar", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            accentGo.layer = 5;
            accentGo.transform.SetParent(parent, false);
            Image accentImg = accentGo.GetComponent<Image>();
            accentImg.color = color;
            accentImg.raycastTarget = false;
            LayoutElement accentLe = accentGo.GetComponent<LayoutElement>();
            accentLe.preferredHeight = 3f;
            accentLe.minHeight = 3f;
        }

        private static TextMeshProUGUI CreateStatusLabel(
            RectTransform parent,
            string initialText,
            float fontSize,
            float height,
            TMP_FontAsset fontAsset)
        {
            GameObject statusGo = new GameObject("StatusLabel", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(LayoutElement));
            statusGo.layer = 5;
            statusGo.transform.SetParent(parent, false);
            TextMeshProUGUI statusText = statusGo.GetComponent<TextMeshProUGUI>();
            if (fontAsset != null) statusText.font = fontAsset;
            statusText.text = initialText;
            statusText.fontSize = fontSize;
            statusText.fontStyle = FontStyles.Bold;
            statusText.color = new Color(0.84f, 0.94f, 1.0f, 0.96f);
            statusText.alignment = TextAlignmentOptions.MidlineLeft;
            statusText.raycastTarget = false;
            statusGo.GetComponent<LayoutElement>().preferredHeight = height;
            return statusText;
        }

        private static void CreateCameraSlot(
            Transform parent,
            int modeIndex,
            string goName,
            string label,
            float width,
            float height,
            float fontSize,
            TMP_FontAsset fontAsset,
            Button[] buttonArray,
            Image[] imageArray)
        {
            Button btn = CreateHudButton(
                parent,
                goName,
                label,
                width,
                height,
                fontSize,
                new Color(0.11f, 0.14f, 0.20f, 0.92f),
                fontAsset,
                out Image bgImg,
                out _);

            buttonArray[modeIndex] = btn;
            imageArray[modeIndex] = bgImg;
        }

        private static void CreateXrPerchSlot(
            Transform parent,
            int perchIndex,
            string goName,
            string label,
            float width,
            TMP_FontAsset fontAsset,
            Button[] buttonArray,
            Image[] imageArray)
        {
            // 68px tall buttons (>= 56dp target sizing for VR hand/controller raycasts)
            Button btn = CreateHudButton(
                parent,
                goName,
                label,
                width,
                68f,
                15f,
                new Color(0.11f, 0.14f, 0.20f, 0.94f),
                fontAsset,
                out Image bgImg,
                out _);

            buttonArray[perchIndex] = btn;
            imageArray[perchIndex] = bgImg;
        }

        private static Button CreateHudButton(
            Transform parent,
            string name,
            string label,
            float width,
            float height,
            float fontSize,
            Color bgColor,
            TMP_FontAsset fontAsset,
            out Image bgImage,
            out TextMeshProUGUI labelTmp)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            go.layer = 5;
            go.transform.SetParent(parent, false);

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(width, height);

            bgImage = go.GetComponent<Image>();
            bgImage.color = bgColor;
            bgImage.raycastTarget = true;

            GameObject textGo = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI));
            textGo.layer = 5;
            textGo.transform.SetParent(rt, false);

            RectTransform textRt = textGo.GetComponent<RectTransform>();
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = new Vector2(4f, 2f);
            textRt.offsetMax = new Vector2(-4f, -2f);

            labelTmp = textGo.GetComponent<TextMeshProUGUI>();
            if (fontAsset != null) labelTmp.font = fontAsset;
            labelTmp.text = label;
            labelTmp.fontSize = fontSize;
            labelTmp.fontStyle = FontStyles.Bold;
            labelTmp.alignment = TextAlignmentOptions.Center;
            labelTmp.color = Color.white;
            labelTmp.raycastTarget = false;

            Button btn = go.GetComponent<Button>();
            btn.targetGraphic = bgImage;

            ColorBlock cb = btn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.12f, 1.12f, 1.12f, 1f);
            cb.pressedColor = new Color(0.82f, 0.82f, 0.82f, 1f);
            cb.selectedColor = Color.white;
            btn.colors = cb;

            return btn;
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
                Debug.Log("[WebXRNascarBroadcastSetup] Restored TelemetrySceneObjectPlaceholder SortKey -> 3031102390.");
            }
        }

        private static Camera FindMainCamera(Scene scene)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root == null) continue;
                Camera[] cams = root.GetComponentsInChildren<Camera>(true);
                for (int i = 0; i < cams.Length; i++)
                {
                    if (cams[i] != null && (cams[i].CompareTag("MainCamera") || cams[i].name == "Main Camera"))
                    {
                        return cams[i];
                    }
                }
            }
            return FindComponentInScene<Camera>(scene);
        }

        private static T FindComponentInScene<T>(Scene scene) where T : Component
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root == null) continue;
                T found = root.GetComponentInChildren<T>(true);
                if (found != null) return found;
            }
            return null;
        }

        private static GameObject FindRootByName(Scene scene, string name)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root != null && root.name == name) return root;
            }
            return null;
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

        private static int CountMissingScripts(Scene scene)
        {
            int count = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    count += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(all[i].gameObject);
                }
            }
            return count;
        }
    }
}
