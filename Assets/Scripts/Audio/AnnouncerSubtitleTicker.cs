using GRL.Audio;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace Assets.Scripts.Audio
{
    /// <summary>
    /// Non-blocking bottom-center Screen Space - Overlay HUD subtitle bar for WebXR / WebGL spectators.
    /// Displays live announcer commentary from RaceAnnouncerClientPlayer.OnSubtitleUpdated and smoothly
    /// fades out 1.5s after the clip finishes. All Graphic raycastTarget flags are disabled so it never
    /// blocks mouse or WebXR laser interactions.
    /// </summary>
    public class AnnouncerSubtitleTicker : MonoBehaviour
    {
        [Header("UI References")]
        [SerializeField] private CanvasGroup canvasGroup;
        [SerializeField] private TextMeshProUGUI subtitleText;

        [Header("Fade Timing")]
        [SerializeField, Min(0.05f)] private float fadeInSeconds = 0.2f;
        [Tooltip("Delay after the announcer clip finishes before fading out the subtitle ticker.")]
        [SerializeField, Min(0.1f)] private float holdAfterClipSeconds = 1.5f;
        [SerializeField, Min(0.05f)] private float fadeOutSeconds = 0.35f;
        [Tooltip("Fallback auto-fade hold if ShowSubtitle is called without a clip-finished signal (e.g. muted/blocked).")]
        [SerializeField, Min(1f)] private float fallbackHoldSeconds = 4.5f;

        private bool _isHeadless;
        private RaceAnnouncerClientPlayer _boundPlayer;
        private float _targetAlpha;
        private float _fadeOutAtUnscaledTime = -1f;
        private float _nextPlayerLookupTime;

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || Application.isBatchMode;
            if (_isHeadless) return;

            EnsureNonBlockingUiState();
            if (canvasGroup != null)
            {
                canvasGroup.alpha = 0f;
            }
            _targetAlpha = 0f;
        }

        private void OnEnable()
        {
            if (_isHeadless) return;
            EnsureNonBlockingUiState();
            TryBindAnnouncerPlayer();
        }

        private void OnDisable()
        {
            UnbindAnnouncerPlayer();
        }

        private void Update()
        {
            if (_isHeadless) return;

            if (_boundPlayer == null && Time.unscaledTime >= _nextPlayerLookupTime)
            {
                TryBindAnnouncerPlayer();
            }

            if (_fadeOutAtUnscaledTime > 0f && Time.unscaledTime >= _fadeOutAtUnscaledTime)
            {
                _fadeOutAtUnscaledTime = -1f;
                _targetAlpha = 0f;
            }

            if (canvasGroup != null && !Mathf.Approximately(canvasGroup.alpha, _targetAlpha))
            {
                float duration = _targetAlpha > canvasGroup.alpha ? fadeInSeconds : fadeOutSeconds;
                float step = duration > 0.001f ? (Time.unscaledDeltaTime / duration) : 1f;
                canvasGroup.alpha = Mathf.MoveTowards(canvasGroup.alpha, _targetAlpha, step);
            }
        }

        /// <summary>
        /// Bound to RaceAnnouncerClientPlayer.OnSubtitleUpdated (UnityEvent&lt;string, string&gt;).
        /// </summary>
        public void ShowSubtitle(string eventType, string text)
        {
            ShowSubtitle(text);
        }

        /// <summary>
        /// Displays live announcer subtitle text and arms fallback auto-fade hold.
        /// </summary>
        public void ShowSubtitle(string text)
        {
            if (_isHeadless) return;

            if (string.IsNullOrWhiteSpace(text))
            {
                _fadeOutAtUnscaledTime = Time.unscaledTime + holdAfterClipSeconds;
                return;
            }

            if (subtitleText != null)
            {
                subtitleText.text = text.Trim();
            }

            _targetAlpha = 1f;
            // Set a fallback hold; once clip finishes, HandlePlaybackFinished resets it to exact holdAfterClipSeconds (1.5s)
            _fadeOutAtUnscaledTime = Time.unscaledTime + fallbackHoldSeconds;
        }

        private void HandlePlaybackStarted(RaceAnnouncerClientPlayer.AnnouncementItem item)
        {
            ShowSubtitle(item.SubtitleText);
        }

        private void HandlePlaybackFinished(RaceAnnouncerClientPlayer.AnnouncementItem item)
        {
            if (_boundPlayer != null && _boundPlayer.QueuedCount > 0)
            {
                // Next callout is already queued; keep ticker smoothly visible until queue drains
                return;
            }

            _fadeOutAtUnscaledTime = Time.unscaledTime + holdAfterClipSeconds;
        }

        private void TryBindAnnouncerPlayer()
        {
            _nextPlayerLookupTime = Time.unscaledTime + 0.5f;
            RaceAnnouncerClientPlayer player = FindAnyObjectByType<RaceAnnouncerClientPlayer>(FindObjectsInactive.Exclude);
            if (player == null || player == _boundPlayer) return;

            UnbindAnnouncerPlayer();
            _boundPlayer = player;
            _boundPlayer.OnAnnouncementPlaybackStarted += HandlePlaybackStarted;
            _boundPlayer.OnAnnouncementPlaybackFinished += HandlePlaybackFinished;
        }

        private void UnbindAnnouncerPlayer()
        {
            if (_boundPlayer != null)
            {
                _boundPlayer.OnAnnouncementPlaybackStarted -= HandlePlaybackStarted;
                _boundPlayer.OnAnnouncementPlaybackFinished -= HandlePlaybackFinished;
                _boundPlayer = null;
            }
        }

        private void EnsureNonBlockingUiState()
        {
            if (canvasGroup == null)
            {
                canvasGroup = GetComponentInChildren<CanvasGroup>(true);
            }
            if (canvasGroup != null)
            {
                canvasGroup.interactable = false;
                canvasGroup.blocksRaycasts = false;
            }

            if (subtitleText == null)
            {
                subtitleText = GetComponentInChildren<TextMeshProUGUI>(true);
            }

            Graphic[] graphics = GetComponentsInChildren<Graphic>(true);
            for (int i = 0; i < graphics.Length; i++)
            {
                if (graphics[i] != null)
                {
                    graphics[i].raycastTarget = false;
                }
            }
        }
    }
}
