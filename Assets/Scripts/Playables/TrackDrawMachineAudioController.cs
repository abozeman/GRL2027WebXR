using System;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Rendering;

namespace Racing.Playables
{
    /// <summary>
    /// Synchronizes the 10-second track-draw machine whirring/whizzing AudioSource with TrackDrawOrbRig's
    /// 10-second draw sequence and keeps machine SFX balanced slightly louder than background music
    /// across both WebXR/WebGL (linear AudioSource ducking) and Quest/headset (AudioMixer + AudioSource).
    /// Client-safe: automatically no-ops on headless servers (GraphicsDeviceType.Null).
    /// </summary>
    public class TrackDrawMachineAudioController : MonoBehaviour
    {
        private const string DefaultDrawStateName = "TrackOrbDraw_10s";

        [Header("Audio Sources & Clip")]
        [SerializeField] private AudioSource machineAudioSource;
        [SerializeField] private AudioClip machineDrawClip;
        [Tooltip("Optional explicit reference to the scene/track background music AudioSource. Auto-resolved from RaceTrackShell if empty.")]
        [SerializeField] private AudioSource backgroundMusicSource;

        [Header("AudioMixer Balance (Quest / Desktop / Editor)")]
        [SerializeField] private AudioMixer audioMixer = null;
        [SerializeField] private string machineVolumeParam = "MachineSFXVolume";
        [SerializeField] private string musicVolumeParam = "BackgroundMusicVolume";
        [SerializeField, Range(-20f, 6f)] private float machineMixerDb = 1.0f;
        [SerializeField, Range(-20f, 0f)] private float musicNormalMixerDb = -4.0f;
        [SerializeField, Range(-20f, 0f)] private float musicDuckedMixerDb = -5.5f;

        [Header("Direct Volume Balance (WebGL/WebXR Safe Fallback + Headroom)")]
        [SerializeField, Range(0f, 1f)] private float machineSourceVolume = 0.95f;
        [SerializeField, Range(0f, 1f)] private float musicNormalSourceVolume = 0.78f;
        [SerializeField, Range(0f, 1f)] private float musicDuckedSourceVolumeWebGL = 0.62f;

        [Header("10s Draw Synchronization")]
        [SerializeField] private Animator rigAnimator;
        [SerializeField] private bool syncWithRigAnimator = true;
        [SerializeField] private string drawAnimatorStateName = DefaultDrawStateName;
        [SerializeField, Min(0.1f)] private float drawDurationSeconds = 10.0f;
        [SerializeField, Min(0.01f)] private float fadeInSeconds = 0.15f;
        [SerializeField, Min(0.01f)] private float fadeOutSeconds = 0.60f;
        [SerializeField, Min(0.05f)] private float musicDuckFadeSeconds = 0.45f;

        private bool _isHeadless;
        private bool _isPlayingDrawAudio;
        private bool _externalPlaybackControlled;
        private double _externalStartTime;
        private double _externalDuration;
        private float _currentDuckBlend;
        private float _externalMusicDuckDb;
        private float _externalMachineDuckDb;
        private int _drawStateHash;
        private float _lastAnimatorNormalizedTime = -1f;

        public bool IsPlayingDrawAudio => _isPlayingDrawAudio;
        public float MachineMixerDb => machineMixerDb;
        public float MusicNormalMixerDb => musicNormalMixerDb;
        public float MusicDuckedMixerDb => musicDuckedMixerDb;

        /// <summary>
        /// Cooperative hook for RaceAnnouncerClientPlayer to smoothly duck BackgroundMusic (~-8 dB)
        /// and MachineSFX (~-3 dB) without fighting or resetting PlayableGraph.
        /// </summary>
        public void SetExternalAnnouncerDucking(float musicDuckDbOffset, float machineDuckDbOffset)
        {
            _externalMusicDuckDb = Mathf.Min(0f, musicDuckDbOffset);
            _externalMachineDuckDb = Mathf.Min(0f, machineDuckDbOffset);
            if (!_isHeadless)
            {
                ApplyBaseBalance(_currentDuckBlend);
            }
        }

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null;
            _drawStateHash = Animator.StringToHash(string.IsNullOrEmpty(drawAnimatorStateName) ? DefaultDrawStateName : drawAnimatorStateName);

            ResolveReferences();
            ConfigureAudioSourceDefaults();
            ApplyBaseBalance(duckAmount: 0f);
        }

        private void OnDisable()
        {
            StopAndReset();
        }

        private void Update()
        {
            if (_isHeadless) return;

            ResolveReferences();

            if (_externalPlaybackControlled)
            {
                UpdateExternalPlayback(Time.timeAsDouble);
            }
            else if (syncWithRigAnimator)
            {
                UpdateAnimatorSyncedPlayback();
            }

            UpdateMusicDuckBlend(Time.deltaTime);
        }

        public void ResolveReferences()
        {
            if (rigAnimator == null)
            {
                rigAnimator = GetComponent<Animator>();
            }

            if (machineAudioSource == null)
            {
                machineAudioSource = GetComponent<AudioSource>();
            }

            if (machineDrawClip == null && machineAudioSource != null)
            {
                machineDrawClip = machineAudioSource.clip;
            }

            if (backgroundMusicSource == null)
            {
                RaceMusicController musicController = GetComponentInParent<RaceMusicController>();
                if (musicController != null)
                {
                    backgroundMusicSource = musicController.GetComponent<AudioSource>();
                }
            }
        }

        private void ConfigureAudioSourceDefaults()
        {
            if (machineAudioSource == null) return;

            machineAudioSource.playOnAwake = false;
            machineAudioSource.loop = false;
            machineAudioSource.spatialBlend = 0f;
            if (machineDrawClip != null)
            {
                machineAudioSource.clip = machineDrawClip;
            }
            machineAudioSource.volume = 0f;
        }

        /// <summary>
        /// Explicitly starts or seeks the 10-second machine draw audio relative to drawStartTime
        /// (matches TrackDrawPlayableController / StartLightLiftController PlayOrSeek pattern).
        /// </summary>
        public void PlayOrSeekDrawAudio(double drawStartTime, double currentClockTime, double? durationOverride = null)
        {
            if (_isHeadless) return;

            ResolveReferences();
            ConfigureAudioSourceDefaults();

            double duration = Math.Max(0.1, durationOverride ?? drawDurationSeconds);
            double elapsed = Math.Max(0.0, currentClockTime - drawStartTime);

            _externalPlaybackControlled = true;
            _externalStartTime = drawStartTime;
            _externalDuration = duration;

            if (elapsed >= duration)
            {
                StopAudioImmediate();
                return;
            }

            StartOrSeekClipAt((float)elapsed, (float)duration);
        }

        /// <summary>
        /// Stops machine audio and restores background music level cleanly.
        /// </summary>
        public void StopAndReset()
        {
            _externalPlaybackControlled = false;
            _lastAnimatorNormalizedTime = -1f;
            StopAudioImmediate();
            _currentDuckBlend = 0f;
            ApplyBaseBalance(duckAmount: 0f);
        }

        private void UpdateExternalPlayback(double currentClockTime)
        {
            double elapsed = Math.Max(0.0, currentClockTime - _externalStartTime);
            if (elapsed >= _externalDuration)
            {
                _externalPlaybackControlled = false;
                StopAudioImmediate();
                return;
            }

            ApplyMachineVolumeEnvelope((float)elapsed, (float)_externalDuration);
        }

        private void UpdateAnimatorSyncedPlayback()
        {
            if (rigAnimator == null || !rigAnimator.isActiveAndEnabled || rigAnimator.runtimeAnimatorController == null)
            {
                if (_isPlayingDrawAudio) StopAudioImmediate();
                return;
            }

            AnimatorStateInfo state = rigAnimator.GetCurrentAnimatorStateInfo(0);
            bool inDrawState = state.shortNameHash == _drawStateHash || state.IsName(drawAnimatorStateName);

            if (!inDrawState)
            {
                _lastAnimatorNormalizedTime = -1f;
                if (_isPlayingDrawAudio) StopAudioImmediate();
                return;
            }

            float normTime = state.normalizedTime;
            float duration = Mathf.Max(0.1f, state.length > 0.01f ? state.length : drawDurationSeconds);
            float elapsed = Mathf.Clamp(normTime * duration, 0f, duration);

            // Detect fresh start or rewind
            bool restarted = _lastAnimatorNormalizedTime < 0f || normTime < _lastAnimatorNormalizedTime - 0.05f;
            _lastAnimatorNormalizedTime = normTime;

            if (normTime >= 0.999f)
            {
                if (_isPlayingDrawAudio) StopAudioImmediate();
                return;
            }

            if (!_isPlayingDrawAudio || restarted)
            {
                StartOrSeekClipAt(elapsed, duration);
            }
            else if (machineAudioSource != null && machineAudioSource.isPlaying && machineDrawClip != null)
            {
                // Resync only if noticeable drift (> 0.18s) occurs (e.g., tab hitch in WebGL)
                float clipTargetTime = Mathf.Clamp(elapsed, 0f, Mathf.Max(0f, machineDrawClip.length - 0.02f));
                if (Mathf.Abs(machineAudioSource.time - clipTargetTime) > 0.18f)
                {
                    machineAudioSource.time = clipTargetTime;
                }
            }

            ApplyMachineVolumeEnvelope(elapsed, duration);
        }

        private void StartOrSeekClipAt(float elapsedSeconds, float durationSeconds)
        {
            if (machineAudioSource == null || machineDrawClip == null) return;

            machineAudioSource.clip = machineDrawClip;
            float clampedTime = Mathf.Clamp(elapsedSeconds, 0f, Mathf.Max(0f, machineDrawClip.length - 0.02f));
            machineAudioSource.time = clampedTime;
            ApplyMachineVolumeEnvelope(elapsedSeconds, durationSeconds);
            machineAudioSource.Play();
            _isPlayingDrawAudio = true;
        }

        private void StopAudioImmediate()
        {
            _isPlayingDrawAudio = false;
            if (machineAudioSource != null)
            {
                if (machineAudioSource.isPlaying)
                {
                    machineAudioSource.Stop();
                }
                machineAudioSource.volume = 0f;
            }
        }

        private void ApplyMachineVolumeEnvelope(float elapsedSeconds, float durationSeconds)
        {
            if (machineAudioSource == null) return;

            float fadeIn = fadeInSeconds > 0.001f ? Mathf.Clamp01(elapsedSeconds / fadeInSeconds) : 1f;
            float remaining = Mathf.Max(0f, durationSeconds - elapsedSeconds);
            float fadeOut = fadeOutSeconds > 0.001f ? Mathf.Clamp01(remaining / fadeOutSeconds) : 1f;
            float envelope = Mathf.Min(fadeIn, fadeOut);
            float announcerMachineGain = _externalMachineDuckDb < -0.01f ? Mathf.Pow(10f, _externalMachineDuckDb / 20f) : 1f;

            machineAudioSource.volume = machineSourceVolume * envelope * announcerMachineGain;
        }

        private void UpdateMusicDuckBlend(float deltaTime)
        {
            float targetDuck = _isPlayingDrawAudio ? 1f : 0f;
            float step = musicDuckFadeSeconds > 0.001f ? (deltaTime / musicDuckFadeSeconds) : 1f;
            float nextDuck = Mathf.MoveTowards(_currentDuckBlend, targetDuck, step);

            if (!Mathf.Approximately(nextDuck, _currentDuckBlend))
            {
                _currentDuckBlend = nextDuck;
                ApplyBaseBalance(_currentDuckBlend);
            }
        }

        private void ApplyBaseBalance(float duckAmount)
        {
            float t = Mathf.Clamp01(duckAmount);
            bool useMixerDsp = audioMixer != null;
#if UNITY_WEBGL && !UNITY_EDITOR
            // Unity WebGL WebAudio bypasses AudioMixer DSP groups, so rely on linear source volume ducking.
            useMixerDsp = false;
#endif

            if (useMixerDsp)
            {
                if (!string.IsNullOrEmpty(machineVolumeParam))
                {
                    audioMixer.SetFloat(machineVolumeParam, machineMixerDb + _externalMachineDuckDb);
                }

                if (!string.IsNullOrEmpty(musicVolumeParam))
                {
                    float targetMusicDb = Mathf.Lerp(musicNormalMixerDb, musicDuckedMixerDb, t) + _externalMusicDuckDb;
                    audioMixer.SetFloat(musicVolumeParam, targetMusicDb);
                }

                if (backgroundMusicSource != null)
                {
                    backgroundMusicSource.volume = musicNormalSourceVolume;
                }
            }
            else if (backgroundMusicSource != null)
            {
                float baseVol = Mathf.Lerp(musicNormalSourceVolume, musicDuckedSourceVolumeWebGL, t);
                float announcerMusicGain = _externalMusicDuckDb < -0.01f ? Mathf.Pow(10f, _externalMusicDuckDb / 20f) : 1f;
                backgroundMusicSource.volume = Mathf.Clamp01(baseVol * announcerMusicGain);
            }
        }
    }
}
