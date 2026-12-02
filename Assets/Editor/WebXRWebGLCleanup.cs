using System;
using System.Collections.Generic;
using RestClient.Scripts.Clients;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.XR.Management;

namespace GRL.EditorTools
{
    /// <summary>
    /// Idempotent WebGL asset & scene cleanup tool for GRL2027WebXR ONLY:
    /// 1. Removes missing MonoBehaviour scripts (e.g. 'Background') from GRLLogin, GRLLobby, GRLGame, GRLClient & UI prefabs.
    /// 2. Clears any stale serialized baseUrl / IP fields in scenes and wires TMP_InputField references on WebXRLogin.
    /// 3. Switches URP Assets off FSR to Linear upscaling (and renderScale = 1.0) for WebGL 2.0 compatibility.
    /// 4. Verifies WebXR.WebXRLoader is enabled under XR Plug-in Management -> WebGL.
    /// Preserves all Fusion NetworkObject SortKeys and NetworkedBehaviours untouched.
    /// </summary>
    public static class WebXRWebGLCleanup
    {
        private static readonly string[] ScenePaths =
        {
            "Assets/Scenes/GRLLogin.unity",
            "Assets/Scenes/GRLLobby.unity",
            "Assets/Scenes/GRLGame.unity",
            "Assets/Scenes/GRLClient.unity"
        };

        private static readonly string[] UrpAssetPaths =
        {
            "Assets/Settings/Mobile_RPAsset.asset",
            "Assets/Settings/PC_RPAsset.asset"
        };

        [MenuItem("Tools/GRL WebXR/Clean Missing Scripts, URP Upscaling & Verify WebXR Loader")]
        public static void RunMenu()
        {
            RunInternal();
        }

        public static void RunFromBatch()
        {
            try
            {
                RunInternal();
                Debug.Log("[WebXRWebGLCleanup] ALL CLEANUP & VERIFICATION STEPS SUCCEEDED.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WebXRWebGLCleanup] FAILED: {ex}");
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
            }
        }

        private static void RunInternal()
        {
            // 1. Clean missing MonoBehaviours across UI prefabs
            CleanPrefabsInFolder("Assets/Prefabs/UI");

            // 2. Clean missing MonoBehaviours & stale Inspector URLs across scenes
            for (int i = 0; i < ScenePaths.Length; i++)
            {
                string scenePath = ScenePaths[i];
                if (!System.IO.File.Exists(scenePath)) continue;

                Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                if (!scene.IsValid()) continue;

                bool dirty = false;
                int removedCount = 0;

                foreach (GameObject root in scene.GetRootGameObjects())
                {
                    Transform[] all = root.GetComponentsInChildren<Transform>(true);
                    for (int t = 0; t < all.Length; t++)
                    {
                        GameObject go = all[t].gameObject;
                        int missing = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go);
                        if (missing > 0)
                        {
                            Debug.Log($"[WebXRWebGLCleanup] Removing {missing} missing MonoBehaviour(s) from '{GetPath(go.transform)}' in '{scenePath}'.");
                            GameObjectUtility.RemoveMonoBehavioursWithMissingScript(go);
                            removedCount += missing;
                            dirty = true;
                        }
                    }

                    // Clear stale Inspector baseUrl overrides on RoomSetupManager
                    RoomSetupManager[] roomManagers = root.GetComponentsInChildren<RoomSetupManager>(true);
                    for (int r = 0; r < roomManagers.Length; r++)
                    {
                        SerializedObject so = new SerializedObject(roomManagers[r]);
                        SerializedProperty prop = so.FindProperty("baseUrl");
                        if (prop != null && !string.IsNullOrEmpty(prop.stringValue))
                        {
                            Debug.Log($"[WebXRWebGLCleanup] Clearing stale RoomSetupManager.baseUrl='{prop.stringValue}' in '{scenePath}'.");
                            prop.stringValue = string.Empty;
                            so.ApplyModifiedPropertiesWithoutUndo();
                            dirty = true;
                        }
                    }

                    // Clear stale Inspector baseUrl overrides on RestClientTrackAPI
                    RestClientTrackAPI[] trackApis = root.GetComponentsInChildren<RestClientTrackAPI>(true);
                    for (int r = 0; r < trackApis.Length; r++)
                    {
                        SerializedObject so = new SerializedObject(trackApis[r]);
                        SerializedProperty prop = so.FindProperty("baseUrl");
                        if (prop != null && !string.IsNullOrEmpty(prop.stringValue))
                        {
                            Debug.Log($"[WebXRWebGLCleanup] Clearing stale RestClientTrackAPI.baseUrl='{prop.stringValue}' in '{scenePath}'.");
                            prop.stringValue = string.Empty;
                            so.ApplyModifiedPropertiesWithoutUndo();
                            dirty = true;
                        }
                    }

                    // Wire TMP_InputField references & clear override on WebXRLogin
                    WebXRLogin[] logins = root.GetComponentsInChildren<WebXRLogin>(true);
                    for (int l = 0; l < logins.Length; l++)
                    {
                        WebXRLogin login = logins[l];
                        SerializedObject so = new SerializedObject(login);

                        SerializedProperty overrideProp = so.FindProperty("editorApiBaseUrlOverride");
                        if (overrideProp != null && !string.IsNullOrEmpty(overrideProp.stringValue))
                        {
                            overrideProp.stringValue = string.Empty;
                            dirty = true;
                        }

                        if (login.UserName != null)
                        {
                            TMP_InputField uField = login.UserName.GetComponentInParent<TMP_InputField>();
                            SerializedProperty uProp = so.FindProperty("userNameInputField");
                            if (uField != null && uProp != null && uProp.objectReferenceValue != uField)
                            {
                                uProp.objectReferenceValue = uField;
                                Debug.Log($"[WebXRWebGLCleanup] Wired WebXRLogin.userNameInputField -> '{uField.name}' in '{scenePath}'.");
                                dirty = true;
                            }
                        }

                        if (login.Password != null)
                        {
                            TMP_InputField pField = login.Password.GetComponentInParent<TMP_InputField>();
                            SerializedProperty pProp = so.FindProperty("passwordInputField");
                            if (pField != null && pProp != null && pProp.objectReferenceValue != pField)
                            {
                                pProp.objectReferenceValue = pField;
                                Debug.Log($"[WebXRWebGLCleanup] Wired WebXRLogin.passwordInputField -> '{pField.name}' in '{scenePath}'.");
                                dirty = true;
                            }
                        }

                        so.ApplyModifiedPropertiesWithoutUndo();
                    }
                }

                if (dirty)
                {
                    EditorSceneManager.MarkSceneDirty(scene);
                    EditorSceneManager.SaveScene(scene, scenePath);
                    Debug.Log($"[WebXRWebGLCleanup] Saved '{scenePath}' (missingRemoved={removedCount}).");
                }
                else
                {
                    Debug.Log($"[WebXRWebGLCleanup] Verified '{scenePath}' clean (missingRemoved=0).");
                }
            }

            // 3. Configure URP Assets off FSR -> Linear & renderScale = 1.0 for WebGL 2.0
            for (int i = 0; i < UrpAssetPaths.Length; i++)
            {
                UniversalRenderPipelineAsset rp = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(UrpAssetPaths[i]);
                if (rp == null) continue;

                UpscalingFilterSelection prevFilter = rp.upscalingFilter;
                float prevScale = rp.renderScale;

                rp.upscalingFilter = UpscalingFilterSelection.Linear;
                rp.renderScale = 1.0f;
                EditorUtility.SetDirty(rp);

                Debug.Log($"[WebXRWebGLCleanup] URP '{UrpAssetPaths[i]}': upscalingFilter {prevFilter} -> {rp.upscalingFilter} | renderScale {prevScale:F2} -> {rp.renderScale:F2}");
            }

            // 4. Verify WebXR.WebXRLoader is enabled under XR Plug-in Management -> WebGL
            XRGeneralSettings webglXr = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.WebGL);
            if (webglXr == null || webglXr.Manager == null)
            {
                throw new InvalidOperationException("XRGeneralSettings for BuildTargetGroup.WebGL is null!");
            }

            bool hasWebXrLoader = false;
            var loaders = webglXr.Manager.activeLoaders;
            for (int i = 0; i < loaders.Count; i++)
            {
                if (loaders[i] != null && loaders[i].GetType().FullName == "WebXR.WebXRLoader")
                {
                    hasWebXrLoader = true;
                    break;
                }
            }

            if (!hasWebXrLoader)
            {
                XRLoader webXrLoaderAsset = AssetDatabase.LoadAssetAtPath<XRLoader>("Assets/XR/Loaders/WebXRLoader.asset");
                if (webXrLoaderAsset != null && webglXr.Manager.TryAddLoader(webXrLoaderAsset))
                {
                    hasWebXrLoader = true;
                    EditorUtility.SetDirty(webglXr.Manager);
                    EditorUtility.SetDirty(webglXr);
                }
            }

            Debug.Log($"[WebXRWebGLCleanup] XR Plug-in Management (WebGL): WebXR.WebXRLoader enabled={hasWebXrLoader}, activeLoaders={webglXr.Manager.activeLoaders.Count}, InitManagerOnStart={webglXr.InitManagerOnStart}");
            if (!hasWebXrLoader)
            {
                throw new InvalidOperationException("WebXR.WebXRLoader is NOT enabled under XR Plug-in Management -> WebGL!");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
        }

        private static void CleanPrefabsInFolder(string folderPath)
        {
            string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { folderPath });
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                GameObject root = PrefabUtility.LoadPrefabContents(path);
                if (root == null) continue;

                try
                {
                    int totalRemoved = 0;
                    Transform[] all = root.GetComponentsInChildren<Transform>(true);
                    for (int t = 0; t < all.Length; t++)
                    {
                        int missing = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(all[t].gameObject);
                        if (missing > 0)
                        {
                            Debug.Log($"[WebXRWebGLCleanup] Removing {missing} missing MonoBehaviour(s) from prefab '{path}' -> '{GetPath(all[t])}'.");
                            GameObjectUtility.RemoveMonoBehavioursWithMissingScript(all[t].gameObject);
                            totalRemoved += missing;
                        }
                    }

                    if (totalRemoved > 0)
                    {
                        PrefabUtility.SaveAsPrefabAsset(root, path);
                    }
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }
        }

        private static string GetPath(Transform t)
        {
            var stack = new Stack<string>();
            while (t != null)
            {
                stack.Push(t.name);
                t = t.parent;
            }
            return string.Join("/", stack);
        }
    }
}
