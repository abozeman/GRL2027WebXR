using System;
using System.Text;
using UnityEngine;

/// <summary>
/// Lightweight static/singleton state holder controlling whether this WebXR client
/// enters a Photon Fusion race session as a driving Contestant or a read-only Pure Spectator.
/// - In WebGL builds, auto-enables Role.Spectator when the URL query string contains
///   ?mode=spectator or ?spectate=1.
/// - In Unity Editor Play Mode, supports an Inspector test toggle on the scene component.
/// </summary>
public class GRLClientRole : MonoBehaviour
{
    public enum Role
    {
        Contestant,
        Spectator
    }

    public const string SpectatorConnectionToken = "SPECTATOR";

    private static Role _currentRole = Role.Contestant;

    public static GRLClientRole Instance { get; private set; }
    public static Role CurrentRole
    {
        get => _currentRole;
        set => SetRole(value);
    }
    public static bool IsSpectator => _currentRole == Role.Spectator;
    public static bool IsUrlSpectatorOverrideActive { get; private set; }

    public static event Action<Role> OnRoleChanged;

    [Header("Editor Play Mode Testing")]
    [Tooltip("In Unity Editor Play Mode, automatically enables Pure Spectator mode on startup to simulate ?mode=spectator / ?spectate=1.")]
    [SerializeField] private bool editorForceSpectatorMode = false;

    public bool EditorForceSpectatorMode => editorForceSpectatorMode;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void InitializeOnLoad()
    {
        _currentRole = Role.Contestant;
        IsUrlSpectatorOverrideActive = false;
        ApplyWebGLUrlQueryOverride();
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            // Keep the latest scene instance as active inspector bridge without destroying RoomManager
            Instance = this;
        }
        else
        {
            Instance = this;
        }

        ApplyWebGLUrlQueryOverride();

#if UNITY_EDITOR
        if (editorForceSpectatorMode && CurrentRole != Role.Spectator)
        {
            SetRole(Role.Spectator, "Editor Inspector Test Toggle");
        }
#endif
    }

    private void OnDestroy()
    {
        if (Instance == this)
        {
            Instance = null;
        }
    }

#if UNITY_EDITOR
    private void OnValidate()
    {
        if (Application.isPlaying)
        {
            Role target = editorForceSpectatorMode ? Role.Spectator : Role.Contestant;
            if (CurrentRole != target)
            {
                SetRole(target, "Editor Inspector Live Toggle");
            }
        }
    }
#endif

    public static void SetRole(Role role, string reason = null)
    {
        bool changed = _currentRole != role;
        _currentRole = role;

#if UNITY_EDITOR
        if (Instance != null)
        {
            Instance.editorForceSpectatorMode = role == Role.Spectator;
        }
#endif

        if (changed)
        {
            string suffix = string.IsNullOrEmpty(reason) ? string.Empty : $" ({reason})";
            Debug.Log($"[GRLClientRole] Client role set to {_currentRole}{suffix}.");
            OnRoleChanged?.Invoke(_currentRole);
        }
    }

    public static Role ToggleRole(string reason = null)
    {
        Role next = IsSpectator ? Role.Contestant : Role.Spectator;
        SetRole(next, reason);
        return next;
    }

    /// <summary>
    /// Builds the GRL2027-reconciled Photon Fusion ConnectionToken string:
    /// "WEBXR" / "WEBXR_SPECTATOR" on WebGL & WebXR Editor Play Mode,
    /// "QUEST" / "QUEST_SPECTATOR" on Quest builds.
    /// </summary>
    public static string GetConnectionTokenString()
    {
        string basePlatform = "QUEST";
#if UNITY_WEBGL || UNITY_EDITOR
        basePlatform = "WEBXR";
#endif
        return IsSpectator ? $"{basePlatform}_SPECTATOR" : basePlatform;
    }

    public static byte[] GetSpectatorConnectionTokenBytes()
    {
        return Encoding.UTF8.GetBytes(GetConnectionTokenString());
    }

    public static bool IsSpectatorConnectionToken(byte[] tokenBytes)
    {
        if (tokenBytes == null || tokenBytes.Length == 0)
        {
            return false;
        }

        string decoded = Encoding.UTF8.GetString(tokenBytes).Trim();
        return string.Equals(decoded, SpectatorConnectionToken, StringComparison.OrdinalIgnoreCase)
            || decoded.EndsWith("_SPECTATOR", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ApplyWebGLUrlQueryOverride()
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        string url = Application.absoluteURL;
        if (string.IsNullOrEmpty(url))
        {
            return false;
        }

        string modeParam = ExtractQueryParameter(url, "mode");
        string spectateParam = ExtractQueryParameter(url, "spectate");

        bool matchMode = string.Equals(modeParam, "spectator", StringComparison.OrdinalIgnoreCase);
        bool matchSpectate = spectateParam == "1" || string.Equals(spectateParam, "true", StringComparison.OrdinalIgnoreCase);

        if (matchMode || matchSpectate)
        {
            IsUrlSpectatorOverrideActive = true;
            SetRole(Role.Spectator, $"WebGL URL query ({(matchMode ? "mode=spectator" : "spectate=" + spectateParam)})");
            return true;
        }
#endif
        return false;
    }

#if UNITY_WEBGL && !UNITY_EDITOR
    private static string ExtractQueryParameter(string url, string key)
    {
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        int qIndex = url.IndexOf('?');
        if (qIndex < 0 || qIndex >= url.Length - 1)
        {
            return string.Empty;
        }

        string query = url.Substring(qIndex + 1);
        int hashIndex = query.IndexOf('#');
        if (hashIndex >= 0)
        {
            query = query.Substring(0, hashIndex);
        }

        string[] pairs = query.Split('&');
        for (int i = 0; i < pairs.Length; i++)
        {
            int eq = pairs[i].IndexOf('=');
            if (eq <= 0) continue;

            string paramKey = Uri.UnescapeDataString(pairs[i].Substring(0, eq)).Trim();
            if (string.Equals(paramKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return eq < pairs[i].Length - 1
                    ? Uri.UnescapeDataString(pairs[i].Substring(eq + 1)).Trim()
                    : string.Empty;
            }
        }

        return string.Empty;
    }
#endif
}
