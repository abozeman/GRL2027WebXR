using System;
using System.Collections;
using System.Collections.Generic;
using Assets.Scripts.Config;
using Racing.Playables;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Events;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.Serialization;

namespace GRL.Audio
{
    /// <summary>
    /// Client-only (!Runner.IsServer) HTTP WAV/MP3 FIFO queue announcer player for WebXR/WebGL & headset clients.
    /// Architecture rules:
    ///   - NEVER connects to MQTT; binds strictly to Photon Fusion GRL.Audio.NetworkAnnouncerRelay (5-param RPC).
    ///   - Filters incoming broadcasts by userLanguage ("en" or "es", supporting WebGL ?lang=xx URL query override)
    ///     and drops stale events older than staleThresholdSeconds (8s).
    ///   - Enforces WebGL AudioDataLoadState.Loaded checks and browser AudioContext autoplay-blocked guards
    ///     so the FIFO queue NEVER hangs before first user click, while still firing live subtitles.
    ///   - Smoothly ducks BackgroundMusic (-8 dB) and MachineSFX (-3 dB) via cooperative
    ///     TrackDrawMachineAudioController, AudioMixer ("AnnouncerVoice", "BackgroundMusic", "MachineSFX"),
    ///     or linear AudioSource.volume fallback without interrupting PlayableGraph.
    /// </summary>
    public class RaceAnnouncerClientPlayer : MonoBehaviour
    {
        [Serializable]
        public class SubtitleUpdatedEvent : UnityEvent<string, string> { }

        public readonly struct AnnouncementItem
        {
            public readonly string Lang;
            public readonly string EventType;
            public readonly string AudioUrl;
            public readonly string SubtitleText;
            public readonly double UnixTimestamp;

            public AnnouncementItem(string lang, string eventType, string audioUrl, string subtitleText, double unixTimestamp)
            {
                Lang = lang ?? string.Empty;
                EventType = eventType ?? string.Empty;
                AudioUrl = audioUrl ?? string.Empty;
                SubtitleText = subtitleText ?? string.Empty;
                UnixTimestamp = unixTimestamp;
            }
        }

        [Header("Fusion Relay Binding (No Client MQTT)")]
        [Tooltip("Sibling or same-scene NetworkAnnouncerRelay. Auto-resolved if blank.")]
        [SerializeField] private NetworkAnnouncerRelay announcerRelay;

        [Header("Language, Freshness & Queue Settings")]
        [Tooltip("Preferred announcer language code (e.g., \"en\" or \"es\"). Overridden by ?lang=xx in WebGL builds.")]
        [SerializeField] private string userLanguage = "en";
        [FormerlySerializedAs("maxEventAgeSeconds")]
        [SerializeField, Min(1f)] private double staleThresholdSeconds = 8.0;
        [FormerlySerializedAs("postClipPaddingSeconds")]
        [SerializeField, Min(0f)] private float interClipGap = 0.12f;
        [SerializeField, Min(1)] private int maxQueueCapacity = 12;
        [FormerlySerializedAs("webGlClipDecodeTimeoutSeconds")]
        [SerializeField, Min(0.5f)] private float clipLoadTimeoutSeconds = 3.0f;
        [SerializeField, Min(2)] private int downloadTimeoutSeconds = 10;
        [Tooltip("WebGL browser autoplay-blocked grace timeout so FIFO queue never hangs before first user click.")]
        [SerializeField, Min(0.05f)] private float autoplayBlockedGraceSeconds = 0.30f;

        [Header("2D Race-Radio AudioSource")]
        [SerializeField] private AudioSource announcerAudioSource;
        [SerializeField, Range(0f, 1f)] private float announcerVolume = 1.0f;

        [Header("AudioMixer & Ducking (PlayableGraph-Safe)")]
        [Tooltip("Optional AudioMixer containing AnnouncerVoice, BackgroundMusic, and MachineSFX groups.")]
        [FormerlySerializedAs("audioMixer")]
        [SerializeField] private AudioMixer targetMixer;
        [FormerlySerializedAs("announcerVoiceMixerGroup")]
        [SerializeField] private AudioMixerGroup announcerVoiceGroup;
        [SerializeField] private string announcerGroupName = "AnnouncerVoice";
        [FormerlySerializedAs("announcerMixerVolumeParam")]
        [SerializeField] private string announcerVolumeExposedParam = "AnnouncerVoiceVolume";
        [FormerlySerializedAs("musicMixerVolumeParam")]
        [SerializeField] private string musicVolumeExposedParam = "BackgroundMusicVolume";
        [FormerlySerializedAs("machineMixerVolumeParam")]
        [SerializeField] private string machineVolumeExposedParam = "MachineSFXVolume";
        [SerializeField, Range(-6f, 3f)] private float announcerVoiceTargetDb = 1.5f;
        [SerializeField, Range(-24f, 0f)] private float backgroundMusicDuckDb = -8.0f;
        [SerializeField, Range(-12f, 0f)] private float machineSfxDuckDb = -3.0f;
        [SerializeField, Min(0.05f)] private float duckFadeInSeconds = 0.15f;
        [SerializeField, Min(0.05f)] private float duckRestoreSeconds = 0.25f;

        [Header("Subtitle Callback (eventType, subtitleText)")]
        public SubtitleUpdatedEvent OnSubtitleUpdated = new SubtitleUpdatedEvent();

        /// <summary>
        /// UI event raised right as an announcement begins playing (even if browser autoplay is blocked).
        /// </summary>
        public event Action<AnnouncementItem> OnAnnouncementPlaybackStarted;

        /// <summary>
        /// UI event raised once an announcement finishes playing (or is skipped after autoplay grace timeout).
        /// </summary>
        public event Action<AnnouncementItem> OnAnnouncementPlaybackFinished;

        private readonly Queue<AnnouncementItem> _queue = new Queue<AnnouncementItem>();
        private Coroutine _queueCoroutine;
        private bool _isPlaying;
        private float _duckBlend; // 0 = restored, 1 = fully ducked
        private bool _isHeadless;

        private TrackDrawMachineAudioController _machineAudioController;
        private AudioSource _fallbackMusicSource;
        private float _fallbackMusicBaselineVolume = -1f;
        private float _mixerMusicBaselineDb;
        private bool _hasCapturedMixerMusicBaseline;
        private float _mixerMachineBaselineDb;
        private bool _hasCapturedMixerMachineBaseline;

        public string UserLanguage
        {
            get => userLanguage;
            set => userLanguage = NormalizeBaseLanguage(value);
        }

        public bool IsPlaying => _isPlaying;
        public int QueuedCount => _queue.Count;

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || Application.isBatchMode;
            userLanguage = NormalizeBaseLanguage(userLanguage);

#if UNITY_WEBGL && !UNITY_EDITOR
            ApplyWebGlUrlLanguageOverride();
#endif

            if (!_isHeadless)
            {
                EnsureBrowserAudioUnlocked();
                ResolveReferences();
                ConfigureAnnouncerAudioSource();
                ConfigureMixerGroupRouting();
            }
        }

        private void OnEnable()
        {
            if (_isHeadless) return;

            EnsureBrowserAudioUnlocked();
            ResolveReferences();
            ConfigureAnnouncerAudioSource();
            ConfigureMixerGroupRouting();
            SubscribeToRelay();
        }

        private void OnDisable()
        {
            UnsubscribeFromRelay();
            StopAndClearPlayback();
            ResetDuckingImmediate();
        }

        private void Update()
        {
            if (_isHeadless) return;

            float targetBlend = _isPlaying ? 1f : 0f;
            float fadeSeconds = _isPlaying ? duckFadeInSeconds : duckRestoreSeconds;
            float step = fadeSeconds > 0.001f ? Time.unscaledDeltaTime / fadeSeconds : 1f;

            if (!Mathf.Approximately(_duckBlend, targetBlend))
            {
                _duckBlend = Mathf.MoveTowards(_duckBlend, targetBlend, step);
                ApplyDucking(_duckBlend);
            }
            else if (_duckBlend > 0.0001f)
            {
                ApplyDucking(_duckBlend);
            }
        }

        private static void EnsureBrowserAudioUnlocked()
        {
            if (AudioListener.pause)
            {
                AudioListener.pause = false;
            }
            if (AudioListener.volume <= 0.001f)
            {
                AudioListener.volume = 1f;
            }
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private void ApplyWebGlUrlLanguageOverride()
        {
            string url = Application.absoluteURL;
            if (string.IsNullOrEmpty(url)) return;

            string queryLang = ExtractQueryParameter(url, "lang");
            if (!string.IsNullOrWhiteSpace(queryLang))
            {
                userLanguage = NormalizeBaseLanguage(queryLang);
                Debug.Log($"[RaceAnnouncerClientPlayer] WebGL URL query language override applied: lang='{userLanguage}'");
            }
        }

        private static string ExtractQueryParameter(string url, string key)
        {
            int qIndex = url.IndexOf('?');
            if (qIndex < 0 || qIndex >= url.Length - 1) return string.Empty;

            string query = url.Substring(qIndex + 1);
            int hashIndex = query.IndexOf('#');
            if (hashIndex >= 0) query = query.Substring(0, hashIndex);

            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string pair = pairs[i];
                if (string.IsNullOrEmpty(pair)) continue;

                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;

                string k = Uri.UnescapeDataString(pair.Substring(0, eq)).Trim();
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                {
                    return eq < pair.Length - 1 ? Uri.UnescapeDataString(pair.Substring(eq + 1)).Trim() : string.Empty;
                }
            }

            return string.Empty;
        }
#endif

        private static string NormalizeBaseLanguage(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "en";
            string trimmed = raw.Trim().ToLowerInvariant();
            int sep = trimmed.IndexOfAny(new[] { '-', '_' });
            string baseCode = sep > 0 ? trimmed.Substring(0, sep) : trimmed;
            return string.IsNullOrEmpty(baseCode) ? "en" : baseCode;
        }

        private void ResolveReferences()
        {
            if (announcerRelay == null)
            {
                announcerRelay = GetComponent<NetworkAnnouncerRelay>()
                    ?? FindInOwnScene<NetworkAnnouncerRelay>();
            }

            if (_machineAudioController == null || _machineAudioController.gameObject.scene != gameObject.scene)
            {
                _machineAudioController = GetComponentInChildren<TrackDrawMachineAudioController>(true)
                    ?? FindInOwnScene<TrackDrawMachineAudioController>();
            }

            if (_fallbackMusicSource == null || _fallbackMusicSource.gameObject.scene != gameObject.scene)
            {
                RaceMusicController musicController = GetComponent<RaceMusicController>()
                    ?? FindInOwnScene<RaceMusicController>();
                if (musicController != null)
                {
                    _fallbackMusicSource = musicController.GetComponent<AudioSource>();
                }
            }
        }

        private void ConfigureAnnouncerAudioSource()
        {
            if (announcerAudioSource == null)
            {
                Transform existing = transform.Find("AnnouncerVoiceAudio");
                GameObject audioGo;
                if (existing != null)
                {
                    audioGo = existing.gameObject;
                    announcerAudioSource = audioGo.GetComponent<AudioSource>();
                }
                else
                {
                    audioGo = new GameObject("AnnouncerVoiceAudio");
                    audioGo.transform.SetParent(transform, false);
                    audioGo.transform.localPosition = Vector3.zero;
                }

                if (announcerAudioSource == null)
                {
                    announcerAudioSource = audioGo.AddComponent<AudioSource>();
                }
            }

            // Dedicated 2D race-radio audio regardless of spatial camera/headset position
            announcerAudioSource.playOnAwake = false;
            announcerAudioSource.loop = false;
            announcerAudioSource.spatialBlend = 0.0f;
            announcerAudioSource.dopplerLevel = 0.0f;
            announcerAudioSource.volume = Mathf.Clamp01(announcerVolume);
        }

        private void ConfigureMixerGroupRouting()
        {
            if (targetMixer == null || announcerAudioSource == null) return;

            if (announcerVoiceGroup == null && !string.IsNullOrEmpty(announcerGroupName))
            {
                AudioMixerGroup[] matches = targetMixer.FindMatchingGroups(announcerGroupName);
                if (matches != null && matches.Length > 0)
                {
                    announcerVoiceGroup = matches[0];
                }
            }

            if (announcerVoiceGroup != null)
            {
                announcerAudioSource.outputAudioMixerGroup = announcerVoiceGroup;
            }

#if !UNITY_WEBGL || UNITY_EDITOR
            if (!string.IsNullOrEmpty(announcerVolumeExposedParam))
            {
                targetMixer.SetFloat(announcerVolumeExposedParam, announcerVoiceTargetDb);
            }
#endif
        }

        private void SubscribeToRelay()
        {
            if (announcerRelay != null)
            {
                announcerRelay.OnAnnouncementReceived -= HandleAnnouncement;
                announcerRelay.OnAnnouncementReceived += HandleAnnouncement;
            }
            else
            {
                NetworkAnnouncerRelay.OnAnyAnnouncementReceived -= HandleAnyAnnouncement;
                NetworkAnnouncerRelay.OnAnyAnnouncementReceived += HandleAnyAnnouncement;
            }
        }

        private void UnsubscribeFromRelay()
        {
            if (announcerRelay != null)
            {
                announcerRelay.OnAnnouncementReceived -= HandleAnnouncement;
            }

            NetworkAnnouncerRelay.OnAnyAnnouncementReceived -= HandleAnyAnnouncement;
        }

        private void HandleAnyAnnouncement(
            NetworkAnnouncerRelay sourceRelay,
            string lang,
            string eventType,
            string audioUrl,
            string subtitleText,
            double unixTimestamp)
        {
            if (sourceRelay != null && sourceRelay.gameObject.scene != gameObject.scene)
            {
                return;
            }

            HandleAnnouncement(lang, eventType, audioUrl, subtitleText, unixTimestamp);
        }

        private void HandleAnnouncement(
            string lang,
            string eventType,
            string audioUrl,
            string subtitleText,
            double unixTimestamp)
        {
            // Strict client-only guard: never download or play audio on headless/server instances
            if (_isHeadless || Application.isBatchMode) return;
            if (announcerRelay != null && announcerRelay.Runner != null && announcerRelay.Runner.IsServer) return;

            if (string.IsNullOrWhiteSpace(audioUrl) && string.IsNullOrWhiteSpace(subtitleText))
            {
                return;
            }

            // 1. Language filter (lang == userLanguage, case-insensitive + locale prefix safe)
            if (!MatchesUserLanguage(lang))
            {
                return;
            }

            // 2. Stale event guard against UTC Unix epoch (or Fusion SimulationTime fallback)
            if (IsTimestampStale(unixTimestamp, out double ageSeconds))
            {
                Debug.Log($"[RaceAnnouncerClientPlayer] Skipped stale announcement (age={ageSeconds:F1}s > {staleThresholdSeconds:F1}s | event={eventType}).");
                return;
            }

            // 3. Enqueue into FIFO queue
            while (_queue.Count >= maxQueueCapacity)
            {
                _queue.Dequeue();
            }

            _queue.Enqueue(new AnnouncementItem(lang, eventType, audioUrl, subtitleText, unixTimestamp));

            if (_queueCoroutine == null && isActiveAndEnabled)
            {
                _queueCoroutine = StartCoroutine(ProcessQueueCoroutine());
            }
        }

        private bool MatchesUserLanguage(string incomingLang)
        {
            if (string.IsNullOrWhiteSpace(incomingLang)) return true;

            string preferred = NormalizeBaseLanguage(userLanguage);
            string candidate = NormalizeBaseLanguage(incomingLang);
            return string.Equals(candidate, preferred, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsTimestampStale(double unixTimestamp, out double ageSeconds)
        {
            ageSeconds = 0.0;
            if (unixTimestamp <= 0.0) return false;

            if (unixTimestamp > 1_000_000_000.0)
            {
                double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                ageSeconds = nowUnix - unixTimestamp;
                return ageSeconds > staleThresholdSeconds;
            }

            if (announcerRelay != null && announcerRelay.Runner != null)
            {
                ageSeconds = announcerRelay.Runner.SimulationTime - unixTimestamp;
                return ageSeconds > staleThresholdSeconds;
            }

            return false;
        }

        private IEnumerator ProcessQueueCoroutine()
        {
            while (_queue.Count > 0)
            {
                AnnouncementItem item = _queue.Dequeue();

                // Subtitle-only callout (no audio URL)
                if (string.IsNullOrWhiteSpace(item.AudioUrl))
                {
                    RaiseSubtitleUpdatedSafe(item.EventType, item.SubtitleText);
                    OnAnnouncementPlaybackStarted?.Invoke(item);
                    yield return new WaitForSecondsRealtime(Mathf.Max(0.25f, interClipGap));
                    OnAnnouncementPlaybackFinished?.Invoke(item);
                    continue;
                }

                string resolvedAudioUrl = WebOriginResolver.RewriteForBrowser(WebRuntimeEndpoints.ResolveUrl(item.AudioUrl));
                if (string.IsNullOrWhiteSpace(resolvedAudioUrl))
                {
                    Debug.LogWarning($"[RaceAnnouncerClientPlayer] Could not resolve announcer URL '{item.AudioUrl}'.");
                    continue;
                }

                AudioType audioType = ResolveAudioType(resolvedAudioUrl);
                AudioClip downloadedClip = null;

                using (UnityWebRequest request = UnityWebRequestMultimedia.GetAudioClip(resolvedAudioUrl, audioType))
                {
                    request.timeout = downloadTimeoutSeconds;
                    yield return request.SendWebRequest();

                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        Debug.LogWarning($"[RaceAnnouncerClientPlayer] Download failed for '{resolvedAudioUrl}' ({audioType}): {request.error}");
                        if (!string.IsNullOrWhiteSpace(item.SubtitleText))
                        {
                            RaiseSubtitleUpdatedSafe(item.EventType, item.SubtitleText);
                            OnAnnouncementPlaybackStarted?.Invoke(item);
                            OnAnnouncementPlaybackFinished?.Invoke(item);
                        }
                        continue;
                    }

                    downloadedClip = DownloadHandlerAudioClip.GetContent(request);
                }

                if (downloadedClip == null)
                {
                    Debug.LogWarning($"[RaceAnnouncerClientPlayer] DownloadHandlerAudioClip returned null for '{item.AudioUrl}'.");
                    continue;
                }

                try
                {
                    // WebGL / async decode guard: wait until AudioDataLoadState.Loaded and clip.length > 0.01s
                    float loadWait = 0f;
                    while ((downloadedClip.loadState == AudioDataLoadState.Loading || downloadedClip.length <= 0.01f)
                        && downloadedClip.loadState != AudioDataLoadState.Failed
                        && loadWait < clipLoadTimeoutSeconds)
                    {
                        loadWait += Time.unscaledDeltaTime;
                        yield return null;
                    }

                    if (downloadedClip.loadState != AudioDataLoadState.Loaded || downloadedClip.length <= 0.01f)
                    {
                        Debug.LogWarning($"[RaceAnnouncerClientPlayer] AudioClip did not reach Loaded state within {clipLoadTimeoutSeconds:F1}s (state={downloadedClip.loadState}, len={downloadedClip.length:F2}s) for '{item.AudioUrl}'.");
                        if (!string.IsNullOrWhiteSpace(item.SubtitleText))
                        {
                            RaiseSubtitleUpdatedSafe(item.EventType, item.SubtitleText);
                            OnAnnouncementPlaybackStarted?.Invoke(item);
                        }
                        continue;
                    }

                    EnsureBrowserAudioUnlocked();
                    ConfigureAnnouncerAudioSource();
                    ConfigureMixerGroupRouting();

                    _isPlaying = true;
                    announcerAudioSource.clip = downloadedClip;
                    announcerAudioSource.volume = Mathf.Clamp01(announcerVolume);
                    announcerAudioSource.Play();

                    Debug.Log($"[RaceAnnouncerClientPlayer] Playing [{item.Lang}] {item.EventType} ({downloadedClip.length:F2}s): \"{item.SubtitleText}\"");
                    RaiseSubtitleUpdatedSafe(item.EventType, item.SubtitleText);
                    OnAnnouncementPlaybackStarted?.Invoke(item);

                    float clipLen = Mathf.Max(downloadedClip.length, 0.2f);
                    float targetWait = clipLen + Mathf.Max(0f, interClipGap);
                    float safetyMaxWait = targetWait + 2.0f;
                    float elapsed = 0f;
                    bool everObservedPlaying = announcerAudioSource.isPlaying;

                    // Browser AudioContext autoplay-safe wait loop: never hangs FIFO queue if autoplay is blocked before first click
                    while (elapsed < targetWait && elapsed < safetyMaxWait)
                    {
                        elapsed += Time.unscaledDeltaTime;

                        if (announcerAudioSource.isPlaying)
                        {
                            everObservedPlaying = true;
                        }
                        else if (!everObservedPlaying && elapsed >= autoplayBlockedGraceSeconds)
                        {
                            Debug.LogWarning($"[RaceAnnouncerClientPlayer] AudioSource did not start within {autoplayBlockedGraceSeconds:F2}s (likely browser autoplay policy before user gesture). Subtitle shown; advancing FIFO queue cleanly.");
                            break;
                        }

                        yield return null;
                    }
                }
                finally
                {
                    if (announcerAudioSource != null)
                    {
                        if (announcerAudioSource.isPlaying)
                        {
                            announcerAudioSource.Stop();
                        }
                        if (announcerAudioSource.clip == downloadedClip)
                        {
                            announcerAudioSource.clip = null;
                        }
                    }

                    // Always destroy downloaded AudioClip after playback so WebGL WASM heap / headset RAM never leaks
                    if (downloadedClip != null)
                    {
                        Destroy(downloadedClip);
                    }

                    OnAnnouncementPlaybackFinished?.Invoke(item);
                }
            }

            _isPlaying = false;
            _queueCoroutine = null;
        }

        private void RaiseSubtitleUpdatedSafe(string eventType, string subtitleText)
        {
            if (string.IsNullOrWhiteSpace(subtitleText) || OnSubtitleUpdated == null) return;

            try
            {
                OnSubtitleUpdated.Invoke(eventType ?? string.Empty, subtitleText);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[RaceAnnouncerClientPlayer] OnSubtitleUpdated listener threw: {ex.Message}");
            }
        }

        private static AudioType ResolveAudioType(string audioUrl)
        {
            if (!string.IsNullOrWhiteSpace(audioUrl))
            {
                string pathOnly = audioUrl;
                int qIdx = pathOnly.IndexOf('?');
                if (qIdx >= 0) pathOnly = pathOnly.Substring(0, qIdx);

                if (pathOnly.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                {
                    return AudioType.MPEG;
                }
            }

            return AudioType.WAV;
        }

        private void ApplyDucking(float blend)
        {
            float clamped = Mathf.Clamp01(blend);
            float musicDuckOffsetDb = backgroundMusicDuckDb * clamped; // -8 dB at full duck
            float machineDuckOffsetDb = machineSfxDuckDb * clamped;    // -3 dB at full duck

            ResolveReferences();

            // 1. Cooperative ducking via TrackDrawMachineAudioController (handles both AudioMixer & WebGL linear fallback
            //    without ever fighting TrackDrawMachineAudioController or touching RaceMusicController PlayableGraph)
            if (_machineAudioController != null)
            {
                _machineAudioController.SetExternalAnnouncerDucking(musicDuckOffsetDb, machineDuckOffsetDb);
                return;
            }

            // 2. Direct targetMixer exposed parameter fallback (non-WebGL / Editor)
            bool usedMixer = false;
#if !UNITY_WEBGL || UNITY_EDITOR
            if (targetMixer != null)
            {
                if (!string.IsNullOrEmpty(musicVolumeExposedParam))
                {
                    if (!_hasCapturedMixerMusicBaseline && targetMixer.GetFloat(musicVolumeExposedParam, out float curMusicDb))
                    {
                        _mixerMusicBaselineDb = curMusicDb;
                        _hasCapturedMixerMusicBaseline = true;
                    }
                    if (_hasCapturedMixerMusicBaseline)
                    {
                        targetMixer.SetFloat(musicVolumeExposedParam, _mixerMusicBaselineDb + musicDuckOffsetDb);
                        usedMixer = true;
                    }
                }

                if (!string.IsNullOrEmpty(machineVolumeExposedParam))
                {
                    if (!_hasCapturedMixerMachineBaseline && targetMixer.GetFloat(machineVolumeExposedParam, out float curMachineDb))
                    {
                        _mixerMachineBaselineDb = curMachineDb;
                        _hasCapturedMixerMachineBaseline = true;
                    }
                    if (_hasCapturedMixerMachineBaseline)
                    {
                        targetMixer.SetFloat(machineVolumeExposedParam, _mixerMachineBaselineDb + machineDuckOffsetDb);
                    }
                }
            }
#endif
            if (usedMixer) return;

            // 3. Direct AudioSource.volume fallback on RaceMusicController's AudioSource (PlayableGraph untouched)
            if (_fallbackMusicSource != null)
            {
                if (_fallbackMusicBaselineVolume < 0f)
                {
                    _fallbackMusicBaselineVolume = _fallbackMusicSource.volume;
                }

                float gainMult = Mathf.Pow(10f, musicDuckOffsetDb / 20f);
                _fallbackMusicSource.volume = Mathf.Clamp01(_fallbackMusicBaselineVolume * gainMult);
            }
        }

        private void ResetDuckingImmediate()
        {
            _duckBlend = 0f;

            if (_machineAudioController != null)
            {
                _machineAudioController.SetExternalAnnouncerDucking(0f, 0f);
            }
            else
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                if (targetMixer != null)
                {
                    if (_hasCapturedMixerMusicBaseline && !string.IsNullOrEmpty(musicVolumeExposedParam))
                    {
                        targetMixer.SetFloat(musicVolumeExposedParam, _mixerMusicBaselineDb);
                    }
                    if (_hasCapturedMixerMachineBaseline && !string.IsNullOrEmpty(machineVolumeExposedParam))
                    {
                        targetMixer.SetFloat(machineVolumeExposedParam, _mixerMachineBaselineDb);
                    }
                }
#endif
                if (_fallbackMusicSource != null && _fallbackMusicBaselineVolume >= 0f)
                {
                    _fallbackMusicSource.volume = _fallbackMusicBaselineVolume;
                }
            }
        }

        public void StopAndClearPlayback()
        {
            _queue.Clear();

            if (_queueCoroutine != null)
            {
                StopCoroutine(_queueCoroutine);
                _queueCoroutine = null;
            }

            if (announcerAudioSource != null)
            {
                AudioClip activeClip = announcerAudioSource.clip;
                if (announcerAudioSource.isPlaying)
                {
                    announcerAudioSource.Stop();
                }
                announcerAudioSource.clip = null;
                if (activeClip != null)
                {
                    Destroy(activeClip);
                }
            }

            _isPlaying = false;
        }

        private T FindInOwnScene<T>() where T : Component
        {
            if (!gameObject.scene.IsValid() || !gameObject.scene.isLoaded) return null;
            foreach (GameObject rootObj in gameObject.scene.GetRootGameObjects())
            {
                if (rootObj == null) continue;
                T found = rootObj.GetComponentInChildren<T>(true);
                if (found != null) return found;
            }
            return null;
        }
    }
}
