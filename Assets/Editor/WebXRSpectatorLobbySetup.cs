using System;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent Editor tool to wire Pure Spectator controls and GRLClientRole into Assets/Scenes/GRLLobby.unity:
    /// - Attaches GRLClientRole (with Editor Play Mode Inspector test toggle) to RoomManager.
    /// - Creates/updates PureSpectatorControlsBar directly below the Lobby Scroll View containing:
    ///     1. SpectatorModeToggle ("PURE SPECTATOR: OFF / ON") for choosing Pure Spectator before picking any race card.
    ///     2. WatchLiveSpectatorButton ("WATCH LIVE (PURE SPECTATOR)  [S]") for one-click / [S] Pure Spectator entry.
    /// - Wires all SerializedObject references onto RoomSetupManager cleanly.
    /// </summary>
    public static class WebXRSpectatorLobbySetup
    {
        private const string GrlLobbyScenePath = "Assets/Scenes/GRLLobby.unity";
        private const string ControlsBarName = "PureSpectatorControlsBar";

        [MenuItem("Tools/GRL WebXR/Wire Pure Spectator UI in GRLLobby")]
        public static void SetupMenu()
        {
            SetupInternal();
        }

        public static void SetupFromBatch()
        {
            try
            {
                SetupInternal();
                Debug.Log("[WebXRSpectatorLobbySetup] Pure Spectator Lobby UI & GRLClientRole wired and verified in GRLLobby.unity.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WebXRSpectatorLobbySetup] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        public static void SetupInternal()
        {
            Scene scene = EditorSceneManager.OpenScene(GrlLobbyScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException($"Failed to open '{GrlLobbyScenePath}'.");
            }

            RoomSetupManager roomSetup = FindComponentInScene<RoomSetupManager>(scene);
            if (roomSetup == null)
            {
                throw new InvalidOperationException($"RoomSetupManager not found in '{GrlLobbyScenePath}'.");
            }

            Canvas lobbyCanvas = FindComponentInScene<Canvas>(scene);
            if (lobbyCanvas == null)
            {
                throw new InvalidOperationException($"Canvas not found in '{GrlLobbyScenePath}'.");
            }

            // 1. Ensure GRLClientRole component exists on RoomManager (for Editor Play Mode Inspector test toggle)
            GRLClientRole clientRole = roomSetup.GetComponent<GRLClientRole>();
            if (clientRole == null)
            {
                clientRole = roomSetup.gameObject.AddComponent<GRLClientRole>();
                Debug.Log($"[WebXRSpectatorLobbySetup] Added GRLClientRole component to '{roomSetup.gameObject.name}'.");
            }

            // 2. Rebuild PureSpectatorControlsBar cleanly under the Lobby Canvas
            Transform existingBar = lobbyCanvas.transform.Find(ControlsBarName);
            if (existingBar != null)
            {
                UnityEngine.Object.DestroyImmediate(existingBar.gameObject);
            }

            TMP_FontAsset fontAsset = ResolveDefaultTmpFont();

            GameObject barGo = new GameObject(ControlsBarName, typeof(RectTransform), typeof(HorizontalLayoutGroup));
            barGo.layer = 5;
            barGo.transform.SetParent(lobbyCanvas.transform, false);

            RectTransform barRt = barGo.GetComponent<RectTransform>();
            barRt.anchorMin = new Vector2(0.5f, 0.5f);
            barRt.anchorMax = new Vector2(0.5f, 0.5f);
            barRt.pivot = new Vector2(0.5f, 0.5f);
            barRt.anchoredPosition = new Vector2(0f, -145f);
            barRt.sizeDelta = new Vector2(800f, 56f);

            HorizontalLayoutGroup hlg = barGo.GetComponent<HorizontalLayoutGroup>();
            hlg.spacing = 12f;
            hlg.childAlignment = TextAnchor.MiddleCenter;
            hlg.childControlWidth = false;
            hlg.childControlHeight = false;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            // 2a. Pure Spectator Mode Toggle
            Toggle spectatorToggle = CreateSpectatorModeToggle(
                barRt,
                fontAsset,
                out Image toggleBgImage,
                out TextMeshProUGUI toggleLabel);

            // 2b. DRIVE PRACTICE Button
            Button drivePracticeBtn = CreateActionButton(
                barRt,
                "DrivePracticeButton",
                "DRIVE PRACTICE",
                210f,
                54f,
                16f,
                new Color(0.12f, 0.52f, 0.28f, 0.96f),
                fontAsset,
                out Image driveBtnImage,
                out TextMeshProUGUI driveBtnLabel);

            // 2c. WATCH LIVE (PURE SPECTATOR) [S] Button
            Button watchLiveBtn = CreateActionButton(
                barRt,
                "WatchLiveSpectatorButton",
                "WATCH LIVE (PURE SPECTATOR)  [S]",
                340f,
                54f,
                16f,
                new Color(0.06f, 0.44f, 0.64f, 0.96f),
                fontAsset,
                out Image watchBtnImage,
                out TextMeshProUGUI watchBtnLabel);

            // 3. Wire RoomSetupManager serialized references
            SerializedObject roomSo = new SerializedObject(roomSetup);
            roomSo.FindProperty("drivePracticeButton").objectReferenceValue = drivePracticeBtn;
            roomSo.FindProperty("drivePracticeButtonLabel").objectReferenceValue = driveBtnLabel;
            roomSo.FindProperty("drivePracticeButtonImage").objectReferenceValue = driveBtnImage;
            roomSo.FindProperty("watchLiveSpectatorButton").objectReferenceValue = watchLiveBtn;
            roomSo.FindProperty("watchLiveSpectatorButtonLabel").objectReferenceValue = watchBtnLabel;
            roomSo.FindProperty("watchLiveSpectatorButtonImage").objectReferenceValue = watchBtnImage;
            roomSo.FindProperty("spectatorModeToggle").objectReferenceValue = spectatorToggle;
            roomSo.FindProperty("spectatorModeToggleLabel").objectReferenceValue = toggleLabel;
            roomSo.FindProperty("spectatorModeToggleBackground").objectReferenceValue = toggleBgImage;
            roomSo.FindProperty("enableSpectatorKeyboardShortcut").boolValue = true;
            roomSo.ApplyModifiedPropertiesWithoutUndo();

            int missingScripts = CountMissingScripts(scene);
            if (missingScripts > 0)
            {
                throw new InvalidOperationException($"Found {missingScripts} missing script(s) in '{GrlLobbyScenePath}'.");
            }

            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene, GrlLobbyScenePath))
            {
                throw new InvalidOperationException($"Failed to save '{GrlLobbyScenePath}'.");
            }

            AssetDatabase.SaveAssets();
        }

        private static Toggle CreateSpectatorModeToggle(
            RectTransform parent,
            TMP_FontAsset fontAsset,
            out Image backgroundImage,
            out TextMeshProUGUI labelText)
        {
            GameObject toggleGo = new GameObject("SpectatorModeToggle", typeof(RectTransform), typeof(Image), typeof(Toggle));
            toggleGo.layer = 5;
            toggleGo.transform.SetParent(parent, false);

            RectTransform toggleRt = toggleGo.GetComponent<RectTransform>();
            toggleRt.sizeDelta = new Vector2(226f, 54f);

            backgroundImage = toggleGo.GetComponent<Image>();
            backgroundImage.color = new Color(0.17f, 0.21f, 0.29f, 0.94f);
            backgroundImage.raycastTarget = true;

            // Checkbox outer box
            GameObject boxGo = new GameObject("CheckboxBox", typeof(RectTransform), typeof(Image));
            boxGo.layer = 5;
            boxGo.transform.SetParent(toggleRt, false);

            RectTransform boxRt = boxGo.GetComponent<RectTransform>();
            boxRt.anchorMin = new Vector2(0f, 0.5f);
            boxRt.anchorMax = new Vector2(0f, 0.5f);
            boxRt.pivot = new Vector2(0.5f, 0.5f);
            boxRt.anchoredPosition = new Vector2(28f, 0f);
            boxRt.sizeDelta = new Vector2(24f, 24f);

            Image boxImg = boxGo.GetComponent<Image>();
            boxImg.color = new Color(0.08f, 0.11f, 0.16f, 0.95f);
            boxImg.raycastTarget = false;

            // Checkbox active indicator
            GameObject checkGo = new GameObject("Checkmark", typeof(RectTransform), typeof(Image));
            checkGo.layer = 5;
            checkGo.transform.SetParent(boxRt, false);

            RectTransform checkRt = checkGo.GetComponent<RectTransform>();
            checkRt.anchorMin = new Vector2(0.18f, 0.18f);
            checkRt.anchorMax = new Vector2(0.82f, 0.82f);
            checkRt.offsetMin = Vector2.zero;
            checkRt.offsetMax = Vector2.zero;

            Image checkImg = checkGo.GetComponent<Image>();
            checkImg.color = new Color(0.24f, 0.92f, 1.0f, 1f);
            checkImg.raycastTarget = false;

            // Label
            GameObject labelGo = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI));
            labelGo.layer = 5;
            labelGo.transform.SetParent(toggleRt, false);

            RectTransform labelRt = labelGo.GetComponent<RectTransform>();
            labelRt.anchorMin = Vector2.zero;
            labelRt.anchorMax = Vector2.one;
            labelRt.offsetMin = new Vector2(52f, 4f);
            labelRt.offsetMax = new Vector2(-12f, -4f);

            labelText = labelGo.GetComponent<TextMeshProUGUI>();
            if (fontAsset != null) labelText.font = fontAsset;
            labelText.text = "SPECTATOR: OFF";
            labelText.fontSize = 15f;
            labelText.fontStyle = FontStyles.Bold;
            labelText.alignment = TextAlignmentOptions.MidlineLeft;
            labelText.color = Color.white;
            labelText.raycastTarget = false;

            Toggle toggle = toggleGo.GetComponent<Toggle>();
            toggle.targetGraphic = backgroundImage;
            toggle.graphic = checkImg;
            toggle.isOn = false;

            ColorBlock colors = toggle.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.08f, 1.08f, 1.08f, 1f);
            colors.pressedColor = new Color(0.84f, 0.84f, 0.84f, 1f);
            colors.selectedColor = Color.white;
            toggle.colors = colors;

            return toggle;
        }

        private static Button CreateActionButton(
            RectTransform parent,
            string goName,
            string label,
            float width,
            float height,
            float fontSize,
            Color bgColor,
            TMP_FontAsset fontAsset,
            out Image buttonImage,
            out TextMeshProUGUI labelText)
        {
            GameObject btnGo = new GameObject(goName, typeof(RectTransform), typeof(Image), typeof(Button));
            btnGo.layer = 5;
            btnGo.transform.SetParent(parent, false);

            RectTransform btnRt = btnGo.GetComponent<RectTransform>();
            btnRt.sizeDelta = new Vector2(width, height);

            buttonImage = btnGo.GetComponent<Image>();
            buttonImage.color = bgColor;
            buttonImage.raycastTarget = true;

            GameObject labelGo = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI));
            labelGo.layer = 5;
            labelGo.transform.SetParent(btnRt, false);

            RectTransform labelRt = labelGo.GetComponent<RectTransform>();
            labelRt.anchorMin = Vector2.zero;
            labelRt.anchorMax = Vector2.one;
            labelRt.offsetMin = new Vector2(10f, 4f);
            labelRt.offsetMax = new Vector2(-10f, -4f);

            labelText = labelGo.GetComponent<TextMeshProUGUI>();
            if (fontAsset != null) labelText.font = fontAsset;
            labelText.text = label;
            labelText.fontSize = fontSize;
            labelText.fontStyle = FontStyles.Bold;
            labelText.alignment = TextAlignmentOptions.Center;
            labelText.color = Color.white;
            labelText.raycastTarget = false;

            Button button = btnGo.GetComponent<Button>();
            button.targetGraphic = buttonImage;

            ColorBlock colors = button.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.10f, 1.10f, 1.10f, 1f);
            colors.pressedColor = new Color(0.82f, 0.82f, 0.82f, 1f);
            colors.selectedColor = Color.white;
            button.colors = colors;

            return button;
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
