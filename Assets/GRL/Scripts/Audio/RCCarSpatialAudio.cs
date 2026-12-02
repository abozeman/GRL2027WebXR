using Fusion;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Rendering;

namespace GRL.Audio
{
    /// <summary>
    /// Client-safe multi-car 3D spatial + explicit radial Doppler audio controller for 1/18-scale RC race cars.
    /// Pure MonoBehaviour (zero XR/MRUK/MQTT dependencies) so it compiles identically in Meta Quest (GRL2027)
    /// and WebXR/WebGL (GRL2027WebXR) without altering Photon Fusion [Networked] layouts.
    ///
    /// Headless / dedicated server instances (Application.isBatchMode, GraphicsDeviceType.Null, or
    /// Fusion Runner.IsServer without local client audio) disable both AudioSources and early-return.
    /// </summary>
    [DisallowMultipleComponent]
    public class RCCarSpatialAudio : MonoBehaviour
    {
        public const string DrivetrainChildName = "RCDrivetrainAudio";
        public const string TireScrubChildName = "RCTireScrubAudio";
        public const string DefaultMixerGroupName = "MachineSFX";

        [Header("Audio Clips")]
        [SerializeField] private AudioClip drivetrainClip;
        [SerializeField] private AudioClip tireScrubClip;

        [Header("3D Audio Sources (Auto-created as children if unassigned)")]
        [SerializeField] private AudioSource drivetrainSource;
        [SerializeField] private AudioSource tireScrubSource;

        [Header("Mixer Routing")]
        [Tooltip("Optional AudioMixer fallback used to resolve 'MachineSFX' if Output Mixer Group is unset.")]
        [SerializeField] private AudioMixer targetMixer;
        [SerializeField] private AudioMixerGroup outputMixerGroup;
        [SerializeField] private string mixerGroupName = DefaultMixerGroupName;

        [Header("3D Spatial Attenuation")]
        [SerializeField, Min(0.05f)] private float minDistance = 0.35f;
        [SerializeField, Min(0.5f)] private float maxDistance = 6.5f;

        [Header("1/18-Scale Speed & Corner Scrub Envelope")]
        [Tooltip("Reference top speed in m/s for normalizing drivetrain & scrub envelopes (0 - 1.5 m/s RC scale).")]
        [SerializeField, Min(0.25f)] private float referenceTopSpeed = 1.45f;
        [Tooltip("Speed below this threshold (m/s) smoothly silences the car (parked on grid / finished).")]
        [SerializeField, Min(0.001f)] private float parkedSpeedThreshold = 0.03f;
        [Tooltip("Instantaneous speeds above this (m/s) are treated as spawn/grid teleport snaps and clamped to 0.")]
        [SerializeField, Min(1.0f)] private float teleportSpeedClamp = 4.0f;
        [SerializeField, Min(0.5f)] private float velocitySmoothing = 14.0f;
        [SerializeField, Min(0.5f)] private float yawSmoothing = 12.0f;
        [SerializeField, Min(0.5f)] private float volumeSmoothing = 12.0f;
        [SerializeField, Min(0.5f)] private float pitchSmoothing = 16.0f;

        [Header("Explicit Cross-Platform Radial Doppler")]
        [Tooltip("Amplified 1/18-scale broadcast speed of sound (m/s). 18.0 gives ~15% pitch drop at 1.4 m/s fly-by.")]
        [SerializeField, Min(5.0f)] private float effectiveSoundSpeed = 18.0f;
        [SerializeField, Range(0f, 2f)] private float dopplerIntensity = 1.0f;
        [SerializeField, Min(0.5f)] private float dopplerSmoothing = 18.0f;

        [Header("Mix & Safety")]
        [SerializeField, Range(0f, 1.5f)] private float masterVolume = 1.0f;
        [Tooltip("Allow local audio when running as a local Fusion Host with a local player. Dedicated Server always stays silent.")]
        [SerializeField] private bool allowHostClientAudio = true;

        private NetworkObject _networkObject;
        private Renderer[] _cachedVisualRenderers;
        private AudioListener _cachedAudioListener;
        private float _nextListenerLookupTime;

        private bool _isPermanentlyHeadless;
        private bool _sourcesSuppressed;
        private bool _hasPrevPose;
        private Vector3 _prevPos;
        private float _prevYaw;

        private Vector3 _smoothedVelocity;
        private float _smoothedYawRate;
        private float _smoothedDoppler = 1.0f;
        private float _drivetrainVolume;
        private float _tireScrubVolume;
        private float _drivetrainPitch = 0.68f;
        private float _tireScrubPitch = 0.80f;

        private bool _drivetrainOffsetRandomized;
        private bool _tireScrubOffsetRandomized;

        public AudioSource DrivetrainSource => drivetrainSource;
        public AudioSource TireScrubSource => tireScrubSource;

        /// <summary>
        /// Builds the default 3D Custom Rolloff curve (normalized X in [0..1] over maxDistance = 6.5m)
        /// so close wall fly-by cameras (0.05m-0.20m) roar at full gain while far-side cars across the
        /// 3.7m x 4.3m arena attenuate smoothly without vanishing completely.
        /// </summary>
        public static AnimationCurve CreateArenaRolloffCurve(float minDist = 0.35f, float maxDist = 6.5f)
        {
            float safeMax = Mathf.Max(0.5f, maxDist);
            float tMin = Mathf.Clamp(minDist / safeMax, 0.01f, 0.5f);

            AnimationCurve curve = new AnimationCurve(
                new Keyframe(0.0f, 1.0f, 0f, 0f),
                new Keyframe(tMin, 1.0f, 0f, -2.5f),
                new Keyframe(Mathf.Clamp01(1.0f / safeMax), 0.56f),
                new Keyframe(Mathf.Clamp01(2.0f / safeMax), 0.33f),
                new Keyframe(Mathf.Clamp01(3.5f / safeMax), 0.19f),
                new Keyframe(Mathf.Clamp01(5.0f / safeMax), 0.12f),
                new Keyframe(1.0f, 0.07f, -0.15f, 0f)
            );

            for (int i = 2; i < curve.length - 1; i++)
            {
                curve.SmoothTangents(i, 0.35f);
            }

            return curve;
        }

        private void Awake()
        {
            _networkObject = GetComponentInParent<NetworkObject>();
            _cachedVisualRenderers = GetComponentsInChildren<Renderer>(true);

            if (Application.isBatchMode || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                _isPermanentlyHeadless = true;
                SuppressAndDisableSources();
                enabled = false;
                return;
            }

            if (IsServerWithoutLocalAudio())
            {
                SuppressAndDisableSources();
                return;
            }

            EnsureAudioSourcesAndConfigure();
        }

        private void OnEnable()
        {
            _hasPrevPose = false;
            _smoothedVelocity = Vector3.zero;
            _smoothedYawRate = 0f;
            _smoothedDoppler = 1.0f;
            _drivetrainVolume = 0f;
            _tireScrubVolume = 0f;
            _drivetrainOffsetRandomized = false;
            _tireScrubOffsetRandomized = false;

            if (CheckAndEnforceHeadlessGuard())
            {
                return;
            }

            EnsureAudioSourcesAndConfigure();
        }

        private void Start()
        {
            if (CheckAndEnforceHeadlessGuard())
            {
                return;
            }

            EnsureAudioSourcesAndConfigure();
            RandomizeInitialOffsetsIfNeeded();
            _prevPos = transform.position;
            _prevYaw = transform.eulerAngles.y;
            _hasPrevPose = true;
        }

        private void OnDisable()
        {
            StopSourceClean(drivetrainSource);
            StopSourceClean(tireScrubSource);
            _drivetrainVolume = 0f;
            _tireScrubVolume = 0f;
        }

        private void Update()
        {
            if (CheckAndEnforceHeadlessGuard())
            {
                return;
            }

            if (_sourcesSuppressed)
            {
                RestoreSourcesAfterSuppression();
            }
        }

        private void LateUpdate()
        {
            if (CheckAndEnforceHeadlessGuard())
            {
                return;
            }

            if (_sourcesSuppressed)
            {
                RestoreSourcesAfterSuppression();
            }

            float dt = Time.deltaTime;
            if (dt <= 0.0001f)
            {
                return;
            }

            Vector3 currentPos = transform.position;
            float currentYaw = transform.eulerAngles.y;

            if (!_hasPrevPose)
            {
                _prevPos = currentPos;
                _prevYaw = currentYaw;
                _hasPrevPose = true;
                return;
            }

            Vector3 rawVelocity = (currentPos - _prevPos) / dt;
            float rawSpeed = rawVelocity.magnitude;
            bool isTeleportSpike = rawSpeed > teleportSpeedClamp;

            if (isTeleportSpike)
            {
                rawVelocity = Vector3.zero;
                _smoothedVelocity = Vector3.zero;
                _smoothedYawRate = 0f;
            }
            else
            {
                float velAlpha = 1f - Mathf.Exp(-velocitySmoothing * dt);
                _smoothedVelocity = Vector3.Lerp(_smoothedVelocity, rawVelocity, velAlpha);

                float rawYawRate = Mathf.Abs(Mathf.DeltaAngle(_prevYaw, currentYaw)) / dt;
                float yawAlpha = 1f - Mathf.Exp(-yawSmoothing * dt);
                _smoothedYawRate = Mathf.Lerp(_smoothedYawRate, rawYawRate, yawAlpha);
            }

            _prevPos = currentPos;
            _prevYaw = currentYaw;

            float speed = _smoothedVelocity.magnitude;
            float speed01 = Mathf.Clamp01(speed / Mathf.Max(0.1f, referenceTopSpeed));
            float scrub01 = Mathf.Clamp01((_smoothedYawRate / 180f) * Mathf.Clamp01(speed / 0.4f));

            // Explicit cross-platform radial Doppler relative to active AudioListener (or Camera.main fallback)
            float dopplerFactor = ComputeDopplerFactor(currentPos, dt);

            bool carVisibleAndMoving = IsCarVisuallyActive() && speed >= parkedSpeedThreshold;

            float targetDriveVol = carVisibleAndMoving
                ? Mathf.Lerp(0.18f, 0.85f, speed01) * masterVolume
                : 0f;

            float targetScrubVol = carVisibleAndMoving
                ? Mathf.Clamp01(speed01 * 0.28f + scrub01 * 0.55f) * masterVolume
                : 0f;

            float targetDrivePitch = Mathf.Clamp(
                (Mathf.Lerp(0.68f, 1.48f, speed01) - (scrub01 * 0.06f)) * dopplerFactor,
                0.35f,
                2.25f);

            float targetScrubPitch = Mathf.Clamp(
                Mathf.Lerp(0.80f, 1.30f, speed01) * dopplerFactor,
                0.40f,
                2.10f);

            float volAlpha = 1f - Mathf.Exp(-volumeSmoothing * dt);
            float pitchAlpha = 1f - Mathf.Exp(-pitchSmoothing * dt);

            _drivetrainVolume = Mathf.Lerp(_drivetrainVolume, targetDriveVol, volAlpha);
            _tireScrubVolume = Mathf.Lerp(_tireScrubVolume, targetScrubVol, volAlpha);
            _drivetrainPitch = Mathf.Lerp(_drivetrainPitch, targetDrivePitch, pitchAlpha);
            _tireScrubPitch = Mathf.Lerp(_tireScrubPitch, targetScrubPitch, pitchAlpha);

            if (!carVisibleAndMoving && _drivetrainVolume < 0.002f) _drivetrainVolume = 0f;
            if (!carVisibleAndMoving && _tireScrubVolume < 0.002f) _tireScrubVolume = 0f;

            UpdateSourcePlayback(drivetrainSource, drivetrainClip, _drivetrainVolume, _drivetrainPitch, carVisibleAndMoving, ref _drivetrainOffsetRandomized);
            UpdateSourcePlayback(tireScrubSource, tireScrubClip, _tireScrubVolume, _tireScrubPitch, carVisibleAndMoving, ref _tireScrubOffsetRandomized);
        }

        private bool CheckAndEnforceHeadlessGuard()
        {
            if (_isPermanentlyHeadless || Application.isBatchMode || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                _isPermanentlyHeadless = true;
                SuppressAndDisableSources();
                enabled = false;
                return true;
            }

            if (IsServerWithoutLocalAudio())
            {
                SuppressAndDisableSources();
                return true;
            }

            return false;
        }

        private bool IsServerWithoutLocalAudio()
        {
            if (_networkObject == null)
            {
                _networkObject = GetComponentInParent<NetworkObject>();
            }

            if (_networkObject != null && _networkObject.Runner != null)
            {
                NetworkRunner runner = _networkObject.Runner;
                if (runner.IsServer)
                {
                    bool isLocalHost = allowHostClientAudio && runner.GameMode == GameMode.Host && runner.IsPlayer;
                    if (!isLocalHost)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private void SuppressAndDisableSources()
        {
            _sourcesSuppressed = true;
            DisableSource(drivetrainSource);
            DisableSource(tireScrubSource);
        }

        private void RestoreSourcesAfterSuppression()
        {
            _sourcesSuppressed = false;
            EnsureAudioSourcesAndConfigure();
        }

        private static void DisableSource(AudioSource src)
        {
            if (src == null) return;
            if (src.isPlaying)
            {
                src.Stop();
            }
            src.volume = 0f;
            src.enabled = false;
        }

        private static void StopSourceClean(AudioSource src)
        {
            if (src == null) return;
            if (src.isPlaying)
            {
                src.Stop();
            }
            src.volume = 0f;
        }

        private void EnsureAudioSourcesAndConfigure()
        {
            ResolveMixerGroupIfNeeded();

            if (drivetrainSource == null)
            {
                drivetrainSource = GetOrCreateChildAudioSource(DrivetrainChildName);
            }
            if (tireScrubSource == null)
            {
                tireScrubSource = GetOrCreateChildAudioSource(TireScrubChildName);
            }

            AnimationCurve rolloffCurve = CreateArenaRolloffCurve(minDistance, maxDistance);
            ConfigureSpatialAudioSource(drivetrainSource, drivetrainClip, rolloffCurve);
            ConfigureSpatialAudioSource(tireScrubSource, tireScrubClip, rolloffCurve);
        }

        private AudioSource GetOrCreateChildAudioSource(string childName)
        {
            Transform existing = transform.Find(childName);
            GameObject childGo;
            if (existing != null)
            {
                childGo = existing.gameObject;
            }
            else
            {
                childGo = new GameObject(childName);
                childGo.transform.SetParent(transform, false);
                childGo.transform.localPosition = Vector3.zero;
                childGo.transform.localRotation = Quaternion.identity;
                childGo.transform.localScale = Vector3.one;
            }

            AudioSource src = childGo.GetComponent<AudioSource>();
            if (src == null)
            {
                src = childGo.AddComponent<AudioSource>();
            }
            return src;
        }

        private void ConfigureSpatialAudioSource(AudioSource src, AudioClip clip, AnimationCurve rolloffCurve)
        {
            if (src == null) return;

            src.enabled = true;
            src.playOnAwake = false;
            src.loop = true;
            src.spatialBlend = 1.0f;
            src.dopplerLevel = 0.0f; // Cross-platform Doppler computed explicitly in C#
            src.minDistance = Mathf.Max(0.05f, minDistance);
            src.maxDistance = Mathf.Max(src.minDistance + 0.25f, maxDistance);
            src.rolloffMode = AudioRolloffMode.Custom;
            src.SetCustomCurve(AudioSourceCurveType.CustomRolloff, rolloffCurve);
            src.volume = 0f;

            if (clip != null)
            {
                src.clip = clip;
            }

            if (outputMixerGroup != null)
            {
                src.outputAudioMixerGroup = outputMixerGroup;
            }
        }

        private void ResolveMixerGroupIfNeeded()
        {
            if (outputMixerGroup != null) return;

            if (targetMixer != null && !string.IsNullOrEmpty(mixerGroupName))
            {
                AudioMixerGroup[] matches = targetMixer.FindMatchingGroups(mixerGroupName);
                if (matches != null && matches.Length > 0)
                {
                    outputMixerGroup = matches[0];
                }
            }
        }

        private void RandomizeInitialOffsetsIfNeeded()
        {
            RandomizeOffset(drivetrainSource, ref _drivetrainOffsetRandomized);
            RandomizeOffset(tireScrubSource, ref _tireScrubOffsetRandomized);
        }

        private static void RandomizeOffset(AudioSource src, ref bool alreadyRandomized)
        {
            if (alreadyRandomized || src == null || src.clip == null) return;

            float length = src.clip.length;
            if (length > 0.05f)
            {
                src.time = Random.Range(0f, Mathf.Max(0f, length - 0.02f));
            }
            alreadyRandomized = true;
        }

        private float ComputeDopplerFactor(Vector3 carPosition, float dt)
        {
            Transform listener = ResolveListenerTransform();
            float targetDoppler = 1.0f;

            if (listener != null && dopplerIntensity > 0.0001f)
            {
                Vector3 toListener = listener.position - carPosition;
                float dist = toListener.magnitude;
                if (dist > 0.05f)
                {
                    float vRadial = Vector3.Dot(_smoothedVelocity, toListener / dist);
                    float safeSoundSpeed = Mathf.Max(5.0f, effectiveSoundSpeed);
                    float denom = Mathf.Max(4.0f, safeSoundSpeed - vRadial * dopplerIntensity);
                    targetDoppler = Mathf.Clamp(safeSoundSpeed / denom, 0.72f, 1.38f);
                }
            }

            float dopplerAlpha = 1f - Mathf.Exp(-dopplerSmoothing * dt);
            _smoothedDoppler = Mathf.Lerp(_smoothedDoppler, targetDoppler, dopplerAlpha);
            return _smoothedDoppler;
        }

        private Transform ResolveListenerTransform()
        {
            if (_cachedAudioListener != null && _cachedAudioListener.isActiveAndEnabled)
            {
                return _cachedAudioListener.transform;
            }

            if (Time.unscaledTime >= _nextListenerLookupTime)
            {
                _nextListenerLookupTime = Time.unscaledTime + 0.5f;
                _cachedAudioListener = FindAnyObjectByType<AudioListener>(FindObjectsInactive.Exclude);
                if (_cachedAudioListener != null && _cachedAudioListener.isActiveAndEnabled)
                {
                    return _cachedAudioListener.transform;
                }
            }

            Camera mainCam = Camera.main;
            return mainCam != null ? mainCam.transform : null;
        }

        private bool IsCarVisuallyActive()
        {
            if (!gameObject.activeInHierarchy) return false;

            if (_cachedVisualRenderers == null || _cachedVisualRenderers.Length == 0)
            {
                return true;
            }

            for (int i = 0; i < _cachedVisualRenderers.Length; i++)
            {
                Renderer r = _cachedVisualRenderers[i];
                if (r != null && r.enabled && r.gameObject.activeInHierarchy)
                {
                    return true;
                }
            }

            return false;
        }

        private static void UpdateSourcePlayback(
            AudioSource src,
            AudioClip clip,
            float volume,
            float pitch,
            bool shouldPlay,
            ref bool offsetRandomized)
        {
            if (src == null) return;

            if (clip != null && src.clip != clip)
            {
                src.clip = clip;
                offsetRandomized = false;
            }

            if (src.clip == null) return;

            src.pitch = pitch;
            src.volume = Mathf.Clamp01(volume);

            // WebGL autoplay resilience: cleanly start playback once moving and AudioListener is unpaused
            if (shouldPlay && !src.isPlaying && !AudioListener.pause)
            {
                if (!src.enabled) src.enabled = true;
                RandomizeOffset(src, ref offsetRandomized);
                src.Play();
            }
            else if (!shouldPlay && volume <= 0.0005f && src.isPlaying)
            {
                src.Stop();
            }
        }
    }
}
