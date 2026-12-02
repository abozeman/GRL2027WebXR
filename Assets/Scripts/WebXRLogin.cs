using Assets.Scripts.Config;
using RestClient.Core;
using RestClient.Core.Models;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

public class WebXRLogin : MonoBehaviour
{
    private const string LoginEndpointPath = "/api/auth/login";

    public TextMeshProUGUI UserName;
    public TextMeshProUGUI Password;

    [Header("Input Fields (Preferred over Child TMP_Text)")]
    [Tooltip("Optional direct TMP_InputField references. Auto-resolved from UserName/Password parent if blank.")]
    [SerializeField] private TMP_InputField userNameInputField;
    [SerializeField] private TMP_InputField passwordInputField;

    [Header("Editor-Only Local Playtesting Override")]
    [Tooltip("Ignored in WebGL builds (WebGL always uses Application.absoluteURL origin). In Editor, GRL_API_BASE_URL env var takes precedence.")]
    [SerializeField] private string editorApiBaseUrlOverride = "";

    [Header("Scene Routing")]
    [Tooltip("The exact name of the next scene to load upon successful auth")]
    public string nextSceneName = "GRLLobby";

    private bool _isSubmitting;
    private bool _sceneLoading;

    private void Awake()
    {
        ResolveInputFields();
    }

    private void ResolveInputFields()
    {
        if (userNameInputField == null && UserName != null)
        {
            userNameInputField = UserName.GetComponentInParent<TMP_InputField>();
        }

        if (passwordInputField == null && Password != null)
        {
            passwordInputField = Password.GetComponentInParent<TMP_InputField>();
        }
    }

    private static string ReadCleanInput(TMP_InputField inputField, TextMeshProUGUI fallbackLabel)
    {
        string raw = inputField != null
            ? inputField.text
            : (fallbackLabel != null ? fallbackLabel.text : string.Empty);

        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        // Strip invisible TMP zero-width spaces (\u200B), BOM (\uFEFF), and line breaks
        return raw
            .Replace("\u200B", string.Empty)
            .Replace("\uFEFF", string.Empty)
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty)
            .Trim();
    }

    public void SyncUserWithDatabase()
    {
        if (_isSubmitting || _sceneLoading)
        {
            Debug.Log("[Database Auth] Login already in progress or scene loading; ignoring duplicate click.");
            return;
        }

        ResolveInputFields();

        string cleanUserName = ReadCleanInput(userNameInputField, UserName);
        string cleanPassword = ReadCleanInput(passwordInputField, Password);

        if (string.IsNullOrEmpty(cleanUserName))
        {
            Debug.LogWarning("[Database Auth] Username is empty after trimming; aborting login request.");
            return;
        }

        string apiUrl = WebRuntimeEndpoints.ResolveUrl(LoginEndpointPath, editorApiBaseUrlOverride);
        if (!WebRuntimeEndpoints.IsValidResolvedUrl(apiUrl, out string validationError))
        {
            Debug.LogError($"[Database Auth] Invalid API URL: {validationError}");
            return;
        }

        _isSubmitting = true;
        Debug.Log($"[Database Auth] Initiating API call to add user '{cleanUserName}' -> POST {apiUrl}");

        RequestHeader header = new RequestHeader
        {
            Key = "Content-Type",
            Value = "application/json"
        };

        string jsonPayload = JsonUtility.ToJson(new GRLUser
        {
            provider_name = "WebXR",
            provider_user_id = cleanUserName,
            provider_email = cleanPassword
        });

        StartCoroutine(RestWebClient.Instance.HttpPost(
            apiUrl,
            jsonPayload,
            OnRequestComplete,
            new List<RequestHeader> { header }));
    }

    private void OnRequestComplete(Response response)
    {
        if (_sceneLoading)
        {
            return;
        }

        long statusCode = response != null ? response.StatusCode : 0;
        string error = response != null ? response.Error : "Null response";
        string data = response != null ? response.Data : string.Empty;

        Debug.Log($"[Database Auth] Status Code: {statusCode}");

        // Transition ONLY on genuine 200 (Existing User) or 201 (New User Created) without network error
        bool isSuccess = string.IsNullOrEmpty(error) && (statusCode == 200 || statusCode == 201);
        if (isSuccess)
        {
            Debug.Log("[Database Auth] Success! Transitioning to next scene...");
            GoToScene();
        }
        else
        {
            _isSubmitting = false;
            Debug.LogError($"[Database Auth] Failed (status={statusCode}). Error: {error} | Data: {data}");
        }
    }

    public void GoToScene()
    {
        if (_sceneLoading)
        {
            return;
        }

        _sceneLoading = true;
        _isSubmitting = true;
        Debug.Log($"[Transition] Loading scene: {nextSceneName} asynchronously...");
        SceneManager.LoadSceneAsync(nextSceneName);
    }

    [System.Serializable]
    public class GRLUser
    {
        public string provider_name;
        public string provider_user_id;
        public string provider_email;
    }
}
