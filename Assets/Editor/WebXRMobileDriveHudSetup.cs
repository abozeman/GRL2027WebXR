using System;
using System.IO;
using Assets.Scripts.UI;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent Editor tool to build and wire the Screen Space - Overlay
    /// WebXRMobileDriveHUD Canvas into Assets/Scenes/GRLGame.unity (GRL2027WebXR ONLY):
    /// - Single-thumb 2D Circular Thumb-Stick (SingleThumbCircularJoystick, 300x300 circular ring + crosshair + forward chevron)
    /// - Live top-center Left-Hand / Right-Hand switcher pill ([ < Stick: RIGHT ] / [ Stick: LEFT > ])
    /// - Non-blocking "Rotate phone sideways" portrait banner below the switcher pill
    /// - Tiny top-left [Touch UI] QA toggle button for Desktop PC testing
    /// - Preserves TelemetrySceneObjectPlaceholder SortKey (3031102390) on save.
    /// </summary>
    public static class WebXRMobileDriveHudSetup
    {
        private const string GrlGameScenePath = "Assets/Scenes/GRLGame.unity";
        private const string HudCanvasName = "WebXRMobileDriveHUD";

        [MenuItem("Tools/GRL WebXR/Wire Mobile Touch Drive HUD in GRLGame")]
        public static void SetupMenu()
        {
            SetupInternal();
        }

        public static void SetupFromBatch()
        {
            try
            {
                SetupInternal();
                Debug.Log("[WebXRMobileDriveHudSetup] SingleThumbCircularJoystick + live L/R switcher wired & verified in GRLGame.unity.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WebXRMobileDriveHudSetup] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        public static void SetupInternal()
        {
            Scene scene = EditorSceneManager.OpenScene(GrlGameScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException($"Failed to open '{GrlGameScenePath}'.");
            }

            EnsureInputSystemEventSystem(scene);

            GameObject existing = FindRootByName(scene, HudCanvasName);
            if (existing != null)
            {
                UnityEngine.Object.DestroyImmediate(existing);
            }

            TMP_FontAsset fontAsset = ResolveDefaultTmpFont();

            // Dedicated Screen Space - Overlay Canvas
            GameObject canvasGo = new GameObject(HudCanvasName);
            canvasGo.layer = 5;
            SceneManager.MoveGameObjectToScene(canvasGo, scene);

            Canvas canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 60;

            CanvasScaler scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            canvasGo.AddComponent<GraphicRaycaster>();
            WebXRMobileDriveHUD hud = canvasGo.AddComponent<WebXRMobileDriveHUD>();

            // Non-blocking full-screen safe-area container (all parent containers raycastTarget = false)
            GameObject safeAreaGo = CreateNonBlockingContainer("SafeAreaRoot", canvasGo.transform);
            RectTransform safeAreaRt = safeAreaGo.GetComponent<RectTransform>();
            StretchFull(safeAreaRt);

            GameObject controlsGo = CreateNonBlockingContainer("TouchControlsContainer", safeAreaRt);
            RectTransform controlsRt = controlsGo.GetComponent<RectTransform>();
            StretchFull(controlsRt);

            // 1. Single-Thumb 2D Circular Virtual Joystick (300x300 ring, anchored at Bottom-Right (-220, 220) by default)
            RectTransform joystickAnchorRt = CreateCircularJoystick(controlsRt, fontAsset, out SingleThumbCircularJoystick circularJoystick);

            // 2. Live Mid-Race Handedness Switcher Pill below the Top-Center Turn Status Banner
            Button handednessBtn = CreateHandednessToggle(
                controlsRt,
                fontAsset,
                out Image handednessImg,
                out TextMeshProUGUI handednessLabel);

            // 3. Top-Center Multi-Turn Status Banner ("HOUSE AI (1.5 m/s) SETTING TARGET TIME" / "UP NEXT — QUEUED FOR YOUR RUN" / "YOUR TURN — RACE THE AI GHOST!")
            GameObject turnStatusBanner = CreateTurnStatusBanner(
                safeAreaRt,
                fontAsset,
                out Image turnStatusBg,
                out TextMeshProUGUI turnStatusLabel);
            turnStatusBanner.SetActive(false);

            // 4. Non-blocking Portrait Orientation Banner ("Rotate phone sideways") positioned cleanly below the switcher pill
            GameObject rotateBanner = CreateRotatePhoneBanner(safeAreaRt, fontAsset);
            rotateBanner.SetActive(false);

            // 5. Tiny Desktop PC corner [Touch UI] QA Toggle Button
            Button desktopToggleBtn = CreateDesktopTouchToggle(
                safeAreaRt,
                fontAsset,
                out Image desktopToggleImg,
                out TextMeshProUGUI desktopToggleLabel);

            // Wire WebXRMobileDriveHUD serialized references
            SerializedObject hudSo = new SerializedObject(hud);
            hudSo.FindProperty("hudCanvas").objectReferenceValue = canvas;
            hudSo.FindProperty("safeAreaRoot").objectReferenceValue = safeAreaRt;
            hudSo.FindProperty("controlsContainer").objectReferenceValue = controlsGo;
            hudSo.FindProperty("joystickAnchorContainer").objectReferenceValue = joystickAnchorRt;
            hudSo.FindProperty("circularJoystick").objectReferenceValue = circularJoystick;
            hudSo.FindProperty("handednessToggleButton").objectReferenceValue = handednessBtn;
            hudSo.FindProperty("handednessToggleImage").objectReferenceValue = handednessImg;
            hudSo.FindProperty("handednessToggleLabel").objectReferenceValue = handednessLabel;
            hudSo.FindProperty("rotatePhoneBanner").objectReferenceValue = rotateBanner;
            hudSo.FindProperty("desktopTouchToggleButton").objectReferenceValue = desktopToggleBtn;
            hudSo.FindProperty("desktopTouchToggleImage").objectReferenceValue = desktopToggleImg;
            hudSo.FindProperty("desktopTouchToggleLabel").objectReferenceValue = desktopToggleLabel;
            hudSo.FindProperty("turnStatusBannerRoot").objectReferenceValue = turnStatusBanner;
            hudSo.FindProperty("turnStatusBannerBackground").objectReferenceValue = turnStatusBg;
            hudSo.FindProperty("turnStatusBannerLabel").objectReferenceValue = turnStatusLabel;
            hudSo.FindProperty("forceShowInEditor").boolValue = false;
            hudSo.FindProperty("requireActiveLocalCarOnMobile").boolValue = true;
            hudSo.FindProperty("respectSafeArea").boolValue = true;
            hudSo.FindProperty("defaultHandedness").enumValueIndex = (int)JoystickHandedness.Right;
            hudSo.FindProperty("leftSideAnchoredPos").vector2Value = new Vector2(220f, 220f);
            hudSo.FindProperty("rightSideAnchoredPos").vector2Value = new Vector2(-220f, 220f);
            hudSo.ApplyModifiedPropertiesWithoutUndo();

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
                Debug.Log("[WebXRMobileDriveHudSetup] Restored TelemetrySceneObjectPlaceholder SortKey -> 3031102390.");
            }
        }

        private static RectTransform CreateCircularJoystick(
            RectTransform parent,
            TMP_FontAsset fontAsset,
            out SingleThumbCircularJoystick joystick)
        {
            // Anchor wrapper that moves cleanly between Bottom-Left (220, 220) and Bottom-Right (-220, 220) mid-race
            GameObject anchorGo = new GameObject("SingleThumbCircularJoystick", typeof(RectTransform));
            anchorGo.layer = 5;
            anchorGo.transform.SetParent(parent, false);

            RectTransform anchorRt = anchorGo.GetComponent<RectTransform>();
            anchorRt.anchorMin = new Vector2(1f, 0f);
            anchorRt.anchorMax = new Vector2(1f, 0f);
            anchorRt.pivot = new Vector2(0.5f, 0.5f);
            anchorRt.anchoredPosition = new Vector2(-220f, 220f);
            anchorRt.sizeDelta = new Vector2(340f, 340f);

            // Transparent oversized touch zone around the 300x300 circular ring so off-center landings register cleanly
            Image hitAreaImg = anchorGo.AddComponent<Image>();
            hitAreaImg.color = new Color(1f, 1f, 1f, 0f);
            hitAreaImg.raycastTarget = true;

            // Circular pad (300 x 300 centered inside the 340 x 340 hit pad)
            GameObject padGo = CreateNonBlockingContainer("JoystickPad", anchorRt);
            RectTransform padRt = padGo.GetComponent<RectTransform>();
            padRt.anchorMin = new Vector2(0.5f, 0.5f);
            padRt.anchorMax = new Vector2(0.5f, 0.5f);
            padRt.pivot = new Vector2(0.5f, 0.5f);
            padRt.anchoredPosition = Vector2.zero;
            padRt.sizeDelta = new Vector2(300f, 300f);

            Image basePlateImg = padGo.AddComponent<Image>();
            basePlateImg.color = new Color(0.06f, 0.10f, 0.18f, 0.56f);
            basePlateImg.raycastTarget = false;

            // Crisp outer ring border + subtle crosshair + upward forward chevron (procedural anti-aliased sprite applied at runtime)
            GameObject ringGo = CreateNonBlockingContainer("OuterRingAndGuides", padRt);
            RectTransform ringRt = ringGo.GetComponent<RectTransform>();
            StretchFull(ringRt);

            Image outerRingImg = ringGo.AddComponent<Image>();
            outerRingImg.color = new Color(0.74f, 0.88f, 1.0f, 0.50f);
            outerRingImg.raycastTarget = false;

            // Subtle non-blocking directional labels
            CreateNonBlockingLabel("GasLabel", padRt, fontAsset, "GAS", 16f, new Vector2(0.32f, 0.84f), new Vector2(0.68f, 0.96f), new Color(0.28f, 0.96f, 0.56f, 0.78f));
            CreateNonBlockingLabel("RevLabel", padRt, fontAsset, "REV", 15f, new Vector2(0.32f, 0.04f), new Vector2(0.68f, 0.16f), new Color(1f, 0.46f, 0.48f, 0.72f));

            // Draggable inner circular thumb puck (raycastTarget = false so hit pad receives all drags cleanly)
            GameObject puckGo = CreateNonBlockingContainer("ThumbPuck", padRt);
            RectTransform puckRt = puckGo.GetComponent<RectTransform>();
            puckRt.anchorMin = new Vector2(0.5f, 0.5f);
            puckRt.anchorMax = new Vector2(0.5f, 0.5f);
            puckRt.pivot = new Vector2(0.5f, 0.5f);
            puckRt.anchoredPosition = Vector2.zero;
            puckRt.sizeDelta = new Vector2(106f, 106f);

            Image puckImg = puckGo.AddComponent<Image>();
            puckImg.color = new Color(0.90f, 0.95f, 1.0f, 0.90f);
            puckImg.raycastTarget = false;

            joystick = anchorGo.AddComponent<SingleThumbCircularJoystick>();
            SerializedObject joySo = new SerializedObject(joystick);
            joySo.FindProperty("padRect").objectReferenceValue = padRt;
            joySo.FindProperty("thumbPuck").objectReferenceValue = puckRt;
            joySo.FindProperty("basePlateImage").objectReferenceValue = basePlateImg;
            joySo.FindProperty("outerRingImage").objectReferenceValue = outerRingImg;
            joySo.FindProperty("puckImage").objectReferenceValue = puckImg;
            joySo.FindProperty("deadzone").floatValue = 0.08f;
            joySo.FindProperty("useCircleToSquareCompensation").boolValue = true;
            joySo.FindProperty("activePuckScale").floatValue = 1.06f;
            joySo.ApplyModifiedPropertiesWithoutUndo();

            return anchorRt;
        }

        private static Button CreateHandednessToggle(
            RectTransform parent,
            TMP_FontAsset fontAsset,
            out Image bg,
            out TextMeshProUGUI label)
        {
            GameObject btnGo = new GameObject("HandednessToggleButton", typeof(RectTransform));
            btnGo.layer = 5;
            btnGo.transform.SetParent(parent, false);

            RectTransform rt = btnGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -80f);
            rt.sizeDelta = new Vector2(250f, 52f);

            bg = btnGo.AddComponent<Image>();
            bg.color = new Color(0.08f, 0.13f, 0.22f, 0.84f);
            bg.raycastTarget = true;

            Button btn = btnGo.AddComponent<Button>();
            btn.targetGraphic = bg;
            ColorBlock colors = btn.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(0.86f, 0.95f, 1f, 1f);
            colors.pressedColor = new Color(0.30f, 0.82f, 1f, 1f);
            colors.selectedColor = Color.white;
            btn.colors = colors;

            label = CreateNonBlockingLabel(
                "Label",
                rt,
                fontAsset,
                "[ < Stick: RIGHT ]",
                20f,
                new Vector2(0.06f, 0f),
                new Vector2(0.94f, 1f),
                new Color(0.92f, 0.97f, 1f, 0.98f));

            return btn;
        }

        private static GameObject CreateTurnStatusBanner(
            RectTransform parent,
            TMP_FontAsset fontAsset,
            out Image bg,
            out TextMeshProUGUI label)
        {
            GameObject bannerGo = CreateNonBlockingContainer("TurnStatusBanner", parent);
            RectTransform rt = bannerGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -16f);
            rt.sizeDelta = new Vector2(720f, 54f);

            bg = bannerGo.AddComponent<Image>();
            bg.color = new Color(0.11f, 0.08f, 0.03f, 0.88f);
            bg.raycastTarget = false;

            label = CreateNonBlockingLabel(
                "BannerLabel",
                rt,
                fontAsset,
                WebXRMobileDriveHUD.TurnBannerHouseAI,
                23f,
                new Vector2(0.03f, 0.05f),
                new Vector2(0.97f, 0.95f),
                new Color(1.00f, 0.84f, 0.28f, 1.00f));

            return bannerGo;
        }

        private static GameObject CreateRotatePhoneBanner(RectTransform parent, TMP_FontAsset fontAsset)
        {
            GameObject bannerGo = CreateNonBlockingContainer("RotatePhoneBanner", parent);
            RectTransform rt = bannerGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -142f);
            rt.sizeDelta = new Vector2(560f, 56f);

            Image bg = bannerGo.AddComponent<Image>();
            bg.color = new Color(0.08f, 0.11f, 0.18f, 0.86f);
            bg.raycastTarget = false;

            CreateNonBlockingLabel("BannerText", rt, fontAsset, "Rotate phone sideways for best driving view", 22f, Vector2.zero, Vector2.one, new Color(1f, 0.92f, 0.42f, 1f));
            return bannerGo;
        }

        private static Button CreateDesktopTouchToggle(
            RectTransform parent,
            TMP_FontAsset fontAsset,
            out Image bg,
            out TextMeshProUGUI label)
        {
            GameObject btnGo = new GameObject("DesktopTouchUIToggle", typeof(RectTransform));
            btnGo.layer = 5;
            btnGo.transform.SetParent(parent, false);

            RectTransform rt = btnGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(18f, -18f);
            rt.sizeDelta = new Vector2(168f, 40f);

            bg = btnGo.AddComponent<Image>();
            bg.color = new Color(0.08f, 0.11f, 0.17f, 0.72f);
            bg.raycastTarget = true;

            Button btn = btnGo.AddComponent<Button>();
            btn.targetGraphic = bg;

            label = CreateNonBlockingLabel("Label", rt, fontAsset, "[Touch UI]", 18f, Vector2.zero, Vector2.one, new Color(0.86f, 0.92f, 1f, 0.90f));
            return btn;
        }

        private static TextMeshProUGUI CreateNonBlockingLabel(
            string name,
            RectTransform parent,
            TMP_FontAsset fontAsset,
            string text,
            float fontSize,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Color color)
        {
            GameObject go = CreateNonBlockingContainer(name, parent);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            TextMeshProUGUI tmp = go.AddComponent<TextMeshProUGUI>();
            if (fontAsset != null) tmp.font = fontAsset;
            tmp.text = text;
            tmp.fontSize = fontSize;
            tmp.fontStyle = FontStyles.Bold;
            tmp.color = color;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.raycastTarget = false;
            return tmp;
        }

        private static void EnsureInputSystemEventSystem(Scene scene)
        {
            EventSystem es = null;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                es = root.GetComponentInChildren<EventSystem>(true);
                if (es != null) break;
            }

            if (es == null)
            {
                GameObject esGo = new GameObject("EventSystem");
                SceneManager.MoveGameObjectToScene(esGo, scene);
                es = esGo.AddComponent<EventSystem>();
            }

            StandaloneInputModule legacy = es.GetComponent<StandaloneInputModule>();
            if (legacy != null) UnityEngine.Object.DestroyImmediate(legacy);

            if (es.GetComponent<InputSystemUIInputModule>() == null)
            {
                es.gameObject.AddComponent<InputSystemUIInputModule>();
            }
        }

        private static GameObject CreateNonBlockingContainer(string name, Transform parent)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.layer = 5;
            go.transform.SetParent(parent, false);
            return go;
        }

        private static void StretchFull(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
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

        private static GameObject FindRootByName(Scene scene, string name)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root != null && root.name == name) return root;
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
