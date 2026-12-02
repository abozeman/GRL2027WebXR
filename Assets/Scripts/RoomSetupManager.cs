using Assets.GRL.Scripts.Managers;
using Assets.Scripts.Config;
using Assets.Scripts.Models;
using Newtonsoft.Json;
using RestClient.Core;
using RestClient.Core.Models;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

public class RoomSetupManager : MonoBehaviour
{
    private const string DefaultEditorRaceListUrl = "http://192.168.2.49:8001/api/racelist";

    [Header("API Configuration")]
    [Tooltip("Optional REST API base URL override (ignored in WebGL builds, which always use relative /api/racelist).")]
    [SerializeField]
    private string baseUrl = "";

    [Tooltip("Fallback Editor-only racelist URL used when neither GRL_API_BASE_URL nor baseUrl is configured.")]
    [SerializeField]
    private string editorFallbackRaceListUrl = DefaultEditorRaceListUrl;

    [Header("UI References")]
    public GameObject raceUIButtonContainer;
    public GameObject raceButtonPrefab;

    [Header("Lobby Entry Mode UI (DRIVE PRACTICE vs. WATCH LIVE PURE SPECTATOR)")]
    [Tooltip("One-click button that sets Role.Contestant and joins the first active race for Practice driving.")]
    [SerializeField] private Button drivePracticeButton;
    [SerializeField] private TextMeshProUGUI drivePracticeButtonLabel;
    [SerializeField] private Image drivePracticeButtonImage;

    [Tooltip("One-click button that sets Role.Spectator and joins the first active race immediately.")]
    [SerializeField] private Button watchLiveSpectatorButton;
    [SerializeField] private TextMeshProUGUI watchLiveSpectatorButtonLabel;
    [SerializeField] private Image watchLiveSpectatorButtonImage;

    [Tooltip("Optional role toggle allowing users to choose Pure Spectator mode before clicking any specific race card.")]
    [SerializeField] private Toggle spectatorModeToggle;
    [SerializeField] private TextMeshProUGUI spectatorModeToggleLabel;
    [SerializeField] private Image spectatorModeToggleBackground;

    [Header("Keyboard Shortcuts (Editor / Desktop)")]
    [Tooltip("Bind [S] in Editor/Desktop mode to immediately enter the first active race as a Pure Spectator.")]
    [SerializeField] private bool enableSpectatorKeyboardShortcut = true;

    private static readonly Color SpectatorActiveColor = new Color(0.08f, 0.56f, 0.72f, 0.96f);
    private static readonly Color ContestantIdleColor = new Color(0.17f, 0.21f, 0.29f, 0.94f);
    private static readonly Color DriveButtonColor = new Color(0.12f, 0.52f, 0.28f, 0.96f);
    private static readonly Color WatchButtonIdleColor = new Color(0.06f, 0.44f, 0.64f, 0.96f);
    private static readonly Color WatchButtonActiveColor = new Color(0.08f, 0.62f, 0.78f, 0.98f);

    private ClientManager _clientManager;
    private readonly List<Race> _activeRaces = new List<Race>();
    private bool _raceListLoaded;
    private bool _isJoiningSession;
    private bool _hasPendingAutoJoin;
    private GRLClientRole.Role _pendingAutoJoinRole = GRLClientRole.Role.Spectator;
    private string _pendingAutoJoinSource = string.Empty;
    private bool _suppressToggleCallback;

    public bool IsJoiningSession => _isJoiningSession;

    private void Awake()
    {
        _clientManager = GetComponent<ClientManager>() ?? FindAnyObjectByType<ClientManager>();
    }

    private void OnEnable()
    {
        GRLClientRole.OnRoleChanged += HandleClientRoleChanged;

        if (drivePracticeButton != null)
        {
            drivePracticeButton.onClick.RemoveListener(HandleDrivePracticeClicked);
            drivePracticeButton.onClick.AddListener(HandleDrivePracticeClicked);
        }

        if (watchLiveSpectatorButton != null)
        {
            watchLiveSpectatorButton.onClick.RemoveListener(HandleWatchLiveSpectatorClicked);
            watchLiveSpectatorButton.onClick.AddListener(HandleWatchLiveSpectatorClicked);
        }

        if (spectatorModeToggle != null)
        {
            spectatorModeToggle.onValueChanged.RemoveListener(HandleSpectatorToggleChanged);
            spectatorModeToggle.onValueChanged.AddListener(HandleSpectatorToggleChanged);
        }

        RefreshSpectatorUiState();
    }

    private void OnDisable()
    {
        GRLClientRole.OnRoleChanged -= HandleClientRoleChanged;

        if (drivePracticeButton != null)
        {
            drivePracticeButton.onClick.RemoveListener(HandleDrivePracticeClicked);
        }

        if (watchLiveSpectatorButton != null)
        {
            watchLiveSpectatorButton.onClick.RemoveListener(HandleWatchLiveSpectatorClicked);
        }

        if (spectatorModeToggle != null)
        {
            spectatorModeToggle.onValueChanged.RemoveListener(HandleSpectatorToggleChanged);
        }
    }

    private void Start()
    {
        if (_clientManager == null)
        {
            _clientManager = GetComponent<ClientManager>() ?? FindAnyObjectByType<ClientManager>();
        }

        // Re-check WebGL URL query flags (?spectate=1 or ?mode=spectator) for seamless Spectator auto-join
        GRLClientRole.ApplyWebGLUrlQueryOverride();
        if (GRLClientRole.IsUrlSpectatorOverrideActive)
        {
            GRLClientRole.CurrentRole = GRLClientRole.Role.Spectator;
            _hasPendingAutoJoin = true;
            _pendingAutoJoinRole = GRLClientRole.Role.Spectator;
            _pendingAutoJoinSource = "WebGL URL Auto-Join";
            Debug.Log("[RoomSetupManager] WebGL spectator URL parameter detected; arming seamless auto-join into first active race.");
        }

        RefreshSpectatorUiState();

        string apiUrl = ResolveRaceListApiUrl();
        if (!WebRuntimeEndpoints.IsValidResolvedUrl(apiUrl, out string validationError))
        {
            Debug.LogError($"[WebXR Simulator] Invalid active-races API URL: {validationError}");
            return;
        }

        Debug.Log($"[WebXR Simulator] Fetching active races from {apiUrl}...");
        StartCoroutine(RestWebClient.Instance.HttpGet(apiUrl, (r) => OnRequestComplete(r)));
    }

    private string ResolveRaceListApiUrl()
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        // Always use relative /api/racelist in WebGL builds so requests route through same-origin proxy
        // and never trigger cross-port COEP / CORS blocks.
        return "/api/racelist";
#else
        string resolved = WebRuntimeEndpoints.ResolveUrl("/api/racelist", baseUrl);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return resolved;
        }

        return string.IsNullOrWhiteSpace(editorFallbackRaceListUrl)
            ? DefaultEditorRaceListUrl
            : editorFallbackRaceListUrl.Trim();
#endif
    }

    private void Update()
    {
        if (!enableSpectatorKeyboardShortcut || _isJoiningSession)
        {
            return;
        }

        // Bind [S] in Editor / Desktop mode to immediately enter as a Pure Spectator
        if (Keyboard.current != null && Keyboard.current.sKey.wasPressedThisFrame && !IsTextInputFocused())
        {
            EnterAsPureSpectator("Keyboard Shortcut [S]");
        }
    }

    private void HandleDrivePracticeClicked()
    {
        EnterAsContestant("Lobby DRIVE PRACTICE Button");
    }

    private void HandleWatchLiveSpectatorClicked()
    {
        EnterAsPureSpectator("Lobby WATCH LIVE Button");
    }

    private void HandleSpectatorToggleChanged(bool isSpectator)
    {
        if (_suppressToggleCallback)
        {
            return;
        }

        GRLClientRole.SetRole(
            isSpectator ? GRLClientRole.Role.Spectator : GRLClientRole.Role.Contestant,
            "Lobby Spectator Toggle");
        RefreshSpectatorUiState();
    }

    private void HandleClientRoleChanged(GRLClientRole.Role _)
    {
        RefreshSpectatorUiState();
    }

    public void EnterAsContestant(string source = "UI")
    {
        JoinFirstActiveRaceWithRole(GRLClientRole.Role.Contestant, source);
    }

    public void EnterAsPureSpectator(string source = "UI")
    {
        JoinFirstActiveRaceWithRole(GRLClientRole.Role.Spectator, source);
    }

    /// <summary>
    /// Single-click debounced entry point for joining a specific race card with the active role.
    /// Guarantees ClientManager.StartClient(lobbyName, raceName) can never fire concurrently.
    /// </summary>
    public bool TryJoinSpecificRace(Race raceInfo, GRLClientRole.Role role, string source = "Race Card")
    {
        if (_isJoiningSession)
        {
            Debug.Log($"[RoomSetupManager] Join already in progress; ignoring duplicate request ({source}).");
            return false;
        }

        if (raceInfo == null || string.IsNullOrWhiteSpace(raceInfo.room_name))
        {
            Debug.LogWarning($"[RoomSetupManager] Cannot join null/unnamed race ({source}).");
            return false;
        }

        GRLClientRole.SetRole(role, source);
        RefreshSpectatorUiState();
        StartCoroutine(JoinRaceRoutine(raceInfo, source));
        return true;
    }

    private void JoinFirstActiveRaceWithRole(GRLClientRole.Role role, string source)
    {
        if (_isJoiningSession)
        {
            Debug.Log($"[RoomSetupManager] Join already in progress; ignoring duplicate request ({source}).");
            return;
        }

        GRLClientRole.SetRole(role, source);
        RefreshSpectatorUiState();

        Race activeRace = ResolveFirstActiveRace();
        if (activeRace != null)
        {
            _hasPendingAutoJoin = false;
            StartCoroutine(JoinRaceRoutine(activeRace, source));
            return;
        }

        if (!_raceListLoaded)
        {
            _hasPendingAutoJoin = true;
            _pendingAutoJoinRole = role;
            _pendingAutoJoinSource = source;
            RefreshSpectatorUiState();
            Debug.Log($"[RoomSetupManager] {role} entry queued via {source}; waiting for active races to finish loading.");
            return;
        }

        Debug.LogWarning($"[RoomSetupManager] {role} mode selected via {source}, but no active races are currently available to join.");
    }

    private Race ResolveFirstActiveRace()
    {
        List<GRLRaceButtonClickHandller> activeButtons = GetActiveRaceButtons();
        for (int i = 0; i < activeButtons.Count; i++)
        {
            if (activeButtons[i] != null && activeButtons[i]._raceInfo != null)
            {
                return activeButtons[i]._raceInfo;
            }
        }

        for (int i = 0; i < _activeRaces.Count; i++)
        {
            if (_activeRaces[i] != null)
            {
                return _activeRaces[i];
            }
        }

        return null;
    }

    private IEnumerator JoinRaceRoutine(Race targetRace, string source)
    {
        if (_isJoiningSession) yield break;
        _isJoiningSession = true;
        SetAllJoinButtonsInteractable(false);
        RefreshSpectatorUiState();

        // Unlock WebAudio AudioContext on user join gesture
        AudioListener.pause = false;
        AudioListener.volume = 1f;

        if (_clientManager == null)
        {
            _clientManager = GetComponent<ClientManager>() ?? FindAnyObjectByType<ClientManager>();
        }

        if (_clientManager == null)
        {
            Debug.LogError("[RoomSetupManager] CRITICAL: ClientManager could not be found anywhere in the scene!");
            _isJoiningSession = false;
            SetAllJoinButtonsInteractable(true);
            RefreshSpectatorUiState();
            yield break;
        }

        Debug.Log(
            $"[RoomSetupManager] Starting client via {source} -> " +
            $"Lobby='{targetRace.lobby_name}' | Room='{targetRace.room_name}' | Role={GRLClientRole.CurrentRole}");

        var joinTask = _clientManager.StartClient(targetRace.lobby_name, targetRace.room_name);
        while (!joinTask.IsCompleted)
        {
            yield return null;
        }

        if (joinTask.IsFaulted || joinTask.IsCanceled || !joinTask.Result.Ok)
        {
            _isJoiningSession = false;
            SetAllJoinButtonsInteractable(true);
            RefreshSpectatorUiState();
        }
    }

    private void SetAllJoinButtonsInteractable(bool interactable)
    {
        if (drivePracticeButton != null) drivePracticeButton.interactable = interactable;
        if (watchLiveSpectatorButton != null) watchLiveSpectatorButton.interactable = interactable;
        if (spectatorModeToggle != null) spectatorModeToggle.interactable = interactable;

        if (raceUIButtonContainer != null)
        {
            Button[] cardButtons = raceUIButtonContainer.GetComponentsInChildren<Button>(true);
            for (int i = 0; i < cardButtons.Length; i++)
            {
                if (cardButtons[i] != null) cardButtons[i].interactable = interactable;
            }
        }
    }

    private void RefreshSpectatorUiState()
    {
        bool isSpectator = GRLClientRole.IsSpectator;

        if (spectatorModeToggle != null && spectatorModeToggle.isOn != isSpectator)
        {
            _suppressToggleCallback = true;
            spectatorModeToggle.isOn = isSpectator;
            _suppressToggleCallback = false;
        }

        if (spectatorModeToggleLabel != null)
        {
            spectatorModeToggleLabel.text = isSpectator
                ? "SPECTATOR: ON"
                : "SPECTATOR: OFF";
        }

        if (spectatorModeToggleBackground != null)
        {
            spectatorModeToggleBackground.color = isSpectator ? SpectatorActiveColor : ContestantIdleColor;
        }

        if (drivePracticeButtonLabel != null)
        {
            drivePracticeButtonLabel.text = (_isJoiningSession && !isSpectator)
                ? "JOINING PRACTICE..."
                : "DRIVE PRACTICE";
        }

        if (drivePracticeButtonImage != null)
        {
            drivePracticeButtonImage.color = DriveButtonColor;
        }

        if (watchLiveSpectatorButtonLabel != null)
        {
            if (_isJoiningSession && isSpectator)
            {
                watchLiveSpectatorButtonLabel.text = "JOINING AS PURE SPECTATOR...";
            }
            else if (_hasPendingAutoJoin && _pendingAutoJoinRole == GRLClientRole.Role.Spectator)
            {
                watchLiveSpectatorButtonLabel.text = "AUTO-JOINING PURE SPECTATOR...";
            }
            else
            {
                watchLiveSpectatorButtonLabel.text = "WATCH LIVE (PURE SPECTATOR)  [S]";
            }
        }

        if (watchLiveSpectatorButtonImage != null)
        {
            watchLiveSpectatorButtonImage.color = isSpectator ? WatchButtonActiveColor : WatchButtonIdleColor;
        }
    }

    private static bool IsTextInputFocused()
    {
        if (EventSystem.current == null || EventSystem.current.currentSelectedGameObject == null)
        {
            return false;
        }

        return EventSystem.current.currentSelectedGameObject.GetComponent<TMP_InputField>() != null
            || EventSystem.current.currentSelectedGameObject.GetComponent<InputField>() != null;
    }

    private void OnRequestComplete(Response response)
    {
        if (!string.IsNullOrEmpty(response.Error))
        {
            _raceListLoaded = true;
            _hasPendingAutoJoin = false;
            RefreshSpectatorUiState();
            Debug.LogError($"[WebXR Simulator] API Error: {response.Error}");
            return;
        }

        if (!string.IsNullOrEmpty(response.Data))
        {
            _ = PopulateUIButtons(response.Data);
        }
    }

    private async Task PopulateUIButtons(string responseData)
    {
        RaceList raceList = JsonConvert.DeserializeObject<RaceList>(responseData);
        _activeRaces.Clear();

        if (raceList != null && raceList.result == "success" && raceList.data != null)
        {
            Debug.Log($"[WebXR Simulator] Successfully deserialized {raceList.data.Length} races.");

            if (raceUIButtonContainer == null || raceButtonPrefab == null)
            {
                Debug.LogError("[WebXR Simulator] raceUIButtonContainer or raceButtonPrefab is not assigned.");
                return;
            }

            foreach (Transform child in raceUIButtonContainer.transform)
            {
                Destroy(child.gameObject);
            }

            foreach (Race race in raceList.data)
            {
                // Only load buttons for active, non-finished races
                if (race == null || string.Equals(race.status, "FINISHED", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _activeRaces.Add(race);
                Debug.Log($"Rendering Active Race Button -> Lobby: {race.lobby_name} | Room: {race.room_name} | Status: {race.status}");

                GameObject raceButton = Instantiate(raceButtonPrefab, raceUIButtonContainer.transform);
                raceButton.transform.localScale = Vector3.one;

                var clickHandler = raceButton.GetComponent<GRLRaceButtonClickHandller>();
                if (clickHandler != null)
                {
                    clickHandler._raceInfo = race;
                }

                TMPro.TextMeshProUGUI[] buttonTexts = raceButton.GetComponentsInChildren<TMPro.TextMeshProUGUI>();
                foreach (TMPro.TextMeshProUGUI textItem in buttonTexts)
                {
                    switch (textItem.gameObject.name)
                    {
                        case "Session":
                            textItem.text = race.lobby_name;
                            break;
                        case "Name":
                            textItem.text = race.room_name;
                            break;
                        case "Status":
                            textItem.text = race.status;
                            break;
                    }
                }
            }
        }

        _raceListLoaded = true;

        if (_hasPendingAutoJoin && !_isJoiningSession)
        {
            GRLClientRole.Role role = _pendingAutoJoinRole;
            string source = string.IsNullOrEmpty(_pendingAutoJoinSource) ? "Queued Auto-Join" : _pendingAutoJoinSource;
            _hasPendingAutoJoin = false;
            RefreshSpectatorUiState();
            JoinFirstActiveRaceWithRole(role, source);
        }

        await Task.CompletedTask;
    }

    public List<GRLRaceButtonClickHandller> GetActiveRaceButtons()
    {
        var activeButtons = new List<GRLRaceButtonClickHandller>();
        if (raceUIButtonContainer == null) return activeButtons;

        GRLRaceButtonClickHandller[] buttons =
            raceUIButtonContainer.GetComponentsInChildren<GRLRaceButtonClickHandller>(true);

        foreach (var btn in buttons)
        {
            if (btn != null && btn._raceInfo != null &&
                !string.Equals(btn._raceInfo.status, "FINISHED", StringComparison.OrdinalIgnoreCase))
            {
                activeButtons.Add(btn);
            }
        }

        return activeButtons;
    }
}
