using System;
using Fusion;
using Racing.Playables;
using UnityEngine;
using UnityEngine.Rendering;

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// Client-side (!Runner.IsServer) lap-crossing visual & audio feedback component attached to each
    /// vehicle (LiveCar, SimCar, GhostCar) as a plain MonoBehaviour so Fusion NetworkedBehaviour layout
    /// stays 100% identical to the headless server.
    ///
    /// Differentiates:
    /// - First start-line crossing during IN_PROGRESS -> "LAP 1 START" + formatted launch/elapsed time.
    /// - Subsequent lap crossings -> "+1 LAP" + "LAP {N}  •  mm:ss.ff" split time.
    /// Includes a crisp confirmation tone (Play On Awake disabled), 0.5s per-car cooldown,
    /// late-joiner timestamp/spawn guard, and automatic race-cycle reset.
    /// </summary>
    public class CarLapCrossFeedback : MonoBehaviour
    {
        [Header("Audio Confirmation Tone")]
        [SerializeField] private AudioSource lapAudioSource;
        [SerializeField] private AudioClip lapCrossChimeClip;
        [SerializeField, Range(0f, 1f)] private float chimeVolume = 0.85f;
        [SerializeField] private float firstCrossPitch = 1.0f;
        [SerializeField] private float subsequentLapBasePitch = 1.08f;
        [SerializeField] private float subsequentLapPitchStep = 0.04f;

        [Header("Rising Popup Settings")]
        [SerializeField, Min(0.05f)] private float popupStartHeightAboveCar = 0.14f;
        [SerializeField, Min(0.1f)] private float popupRiseDistanceMeters = 0.42f;
        [SerializeField, Min(0.5f)] private float popupDurationSeconds = 1.4f;
        [SerializeField, Min(0.02f)] private float popupWorldScale = 0.085f;

        [Header("Colors")]
        [SerializeField] private Color firstCrossTitleColor = new Color(0.29f, 0.95f, 1.0f, 1f);
        [SerializeField] private Color lapCompleteTitleColor = new Color(0.38f, 1.0f, 0.48f, 1f);
        [SerializeField] private Color timeSubtitleColor = new Color(1.0f, 0.96f, 0.82f, 1f);

        [Header("Guards & Cooldown")]
        [Tooltip("Minimum seconds between lap-cross triggers on the same car to prevent double-triggers.")]
        [SerializeField, Min(0.1f)] private float perCarCooldownSeconds = 0.5f;
        [Tooltip("Maximum age (in Runner.SimulationTime seconds) for an explicit lap event; older events are skipped for late joiners.")]
        [SerializeField, Min(0.2f)] private double maxLateJoinEventAgeSeconds = 1.25;
        [Tooltip("Grace delay after client spawn before geometric crossings can fire so initial Fusion snapshot snaps never false-trigger.")]
        [SerializeField, Min(0.1f)] private float clientSpawnGuardSeconds = 0.45f;
        [Tooltip("Extra half-width padding added to the start-line segment endpoints in meters.")]
        [SerializeField, Min(0f)] private float startLineEndpointPaddingMeters = 0.12f;

        private bool _isHeadless;
        private float _enableRealtime;
        private CarState _carState;
        private NetworkObject _networkObject;
        private DynamicRaceGraphManager _raceGraphManager;
        private RaceAnimationController _raceAnimationController;
        private TrackDefinitionManager _trackDefinitionManager;
        private Transform _trackVisualsRoot;

        // Cached start-line segment in world XZ plane
        private bool _hasStartLineSegment;
        private Vector2 _startP0XZ;
        private Vector2 _startP1XZ;
        private Vector2 _startMidXZ;
        private Vector2 _startForwardXZ;
        private float _nextTrackResolveTime;

        // Per-race lap crossing state
        private bool _hasCrossedStartFirstTime;
        private int _completedLaps;
        private double _lapStartSimTime;
        private float _lastTriggerUnscaledTime = -10f;
        private bool _wasInProgress;
        private bool _wasCarActive;

        // Geometric crossing tracking
        private bool _hasPrevPos;
        private Vector2 _prevPosXZ;
        private float _prevSignedSide;

        private static AudioClip _fallbackProceduralChime;

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null;
            _carState = GetComponent<CarState>();
            _networkObject = GetComponent<NetworkObject>();
            ConfigureAudioSource();
        }

        private void OnEnable()
        {
            _enableRealtime = Time.unscaledTime;
            ResetLapState();
        }

        private void ConfigureAudioSource()
        {
            if (_isHeadless) return;

            if (lapAudioSource == null)
            {
                lapAudioSource = GetComponent<AudioSource>();
            }
            if (lapAudioSource == null)
            {
                lapAudioSource = gameObject.AddComponent<AudioSource>();
            }

            lapAudioSource.playOnAwake = false;
            lapAudioSource.loop = false;
            lapAudioSource.spatialBlend = 0f; // Crisp 2D confirmation tone audible in both WebXR & Quest
            lapAudioSource.volume = chimeVolume;
            if (lapCrossChimeClip != null)
            {
                lapAudioSource.clip = lapCrossChimeClip;
            }
        }

        private bool IsServerRunner()
        {
            NetworkRunner runner = GetActiveRunner();
            return runner != null && runner.IsServer;
        }

        private NetworkRunner GetActiveRunner()
        {
            if (_carState != null && _carState.Runner != null) return _carState.Runner;
            if (_networkObject != null && _networkObject.Runner != null) return _networkObject.Runner;
            return null;
        }

        private double GetCurrentRaceSimTime()
        {
            NetworkRunner runner = GetActiveRunner();
            if (runner != null && runner.IsRunning)
            {
                return runner.SimulationTime;
            }
            return Time.timeAsDouble;
        }

        private void LateUpdate()
        {
            if (_isHeadless || IsServerRunner()) return;

            bool isInProgress = ResolveIsRaceInProgress(out double inProgressStartSimTime);
            if (!isInProgress)
            {
                if (_wasInProgress)
                {
                    ResetLapState();
                }
                _wasInProgress = false;
                return;
            }

            if (!_wasInProgress)
            {
                // Entering IN_PROGRESS: reset lap counter cleanly and capture current position
                ResetLapState();
                _wasInProgress = true;
                _lapStartSimTime = inProgressStartSimTime;
            }

            bool carActive = IsCarCurrentlyActive();
            if (!carActive)
            {
                if (_wasCarActive)
                {
                    ResetLapState();
                }
                _wasCarActive = false;
                return;
            }

            if (!_wasCarActive)
            {
                _wasCarActive = true;
                _hasPrevPos = false;
            }

            if (!_hasStartLineSegment && Time.unscaledTime >= _nextTrackResolveTime)
            {
                TryResolveStartLineSegment();
            }

            if (!_hasStartLineSegment) return;

            Vector3 worldPos = transform.position;
            Vector2 currPosXZ = new Vector2(worldPos.x, worldPos.z);
            float currSignedSide = Vector2.Dot(currPosXZ - _startMidXZ, _startForwardXZ);

            // Late-joiner / spawn guard: seed previous position without firing on initial snapshot snaps
            if (!_hasPrevPos || (Time.unscaledTime - _enableRealtime) < clientSpawnGuardSeconds)
            {
                _prevPosXZ = currPosXZ;
                _prevSignedSide = currSignedSide;
                _hasPrevPos = true;
                return;
            }

            // Detect genuine forward start-line segment crossing in XZ plane
            Vector2 deltaXZ = currPosXZ - _prevPosXZ;
            float moveSq = deltaXZ.sqrMagnitude;
            if (moveSq > 0.000004f && moveSq < 1.5f) // Ignore stationary jitter and large teleport snaps
            {
                bool crossedSegment = SegmentsIntersect2D(_prevPosXZ, currPosXZ, _startP0XZ, _startP1XZ);
                bool crossedForward = _prevSignedSide <= 0.01f && currSignedSide > 0.0f;

                if (crossedSegment && crossedForward)
                {
                    double nowSim = GetCurrentRaceSimTime();
                    HandleGeometricStartLineCrossing(nowSim, inProgressStartSimTime);
                }
            }

            _prevPosXZ = currPosXZ;
            _prevSignedSide = currSignedSide;
        }

        private void HandleGeometricStartLineCrossing(double nowSimTime, double inProgressStartSimTime)
        {
            if ((Time.unscaledTime - _lastTriggerUnscaledTime) < perCarCooldownSeconds)
            {
                return;
            }

            if (!_hasCrossedStartFirstTime)
            {
                // First crossing: car launched from behind the start line into Lap 1
                _hasCrossedStartFirstTime = true;
                _completedLaps = 0;
                _lapStartSimTime = nowSimTime;

                double launchElapsed = Math.Max(0.0, nowSimTime - inProgressStartSimTime);
                TriggerFeedbackVisualAndAudio(isFirstCrossing: true, lapNumber: 1, displayTimeSeconds: launchElapsed);
            }
            else
            {
                // Subsequent crossing: completed Lap N
                _completedLaps++;
                double lapSplit = Math.Max(0.0, nowSimTime - _lapStartSimTime);
                _lapStartSimTime = nowSimTime;

                TriggerFeedbackVisualAndAudio(isFirstCrossing: false, lapNumber: _completedLaps, displayTimeSeconds: lapSplit);
            }
        }

        /// <summary>
        /// Public event hook for external or replicated lap-crossing events.
        /// Enforces client-only execution (!Runner.IsServer), late-joiner staleness guard
        /// against Runner.SimulationTime, and per-car 0.5s anti-double-trigger cooldown.
        /// </summary>
        public void TriggerLapCrossEvent(int lapNumber, double eventTimestampSimTime, double? lapSplitSeconds = null)
        {
            if (_isHeadless || IsServerRunner()) return;

            double nowSim = GetCurrentRaceSimTime();
            if (eventTimestampSimTime > 0.0 && (nowSim - eventTimestampSimTime) > maxLateJoinEventAgeSeconds)
            {
                // Late-joiner guard: skip stale historical crossings
                return;
            }

            if ((Time.unscaledTime - _lastTriggerUnscaledTime) < perCarCooldownSeconds)
            {
                return;
            }

            bool isFirst = !_hasCrossedStartFirstTime || lapNumber <= 0;
            if (isFirst)
            {
                _hasCrossedStartFirstTime = true;
                _completedLaps = 0;
                _lapStartSimTime = nowSim;
                double elapsed = lapSplitSeconds ?? 0.0;
                TriggerFeedbackVisualAndAudio(isFirstCrossing: true, lapNumber: 1, displayTimeSeconds: Math.Max(0.0, elapsed));
            }
            else
            {
                _hasCrossedStartFirstTime = true;
                _completedLaps = Math.Max(_completedLaps + 1, lapNumber);
                double split = lapSplitSeconds ?? Math.Max(0.0, nowSim - _lapStartSimTime);
                _lapStartSimTime = nowSim;
                TriggerFeedbackVisualAndAudio(isFirstCrossing: false, lapNumber: _completedLaps, displayTimeSeconds: split);
            }
        }

        private void TriggerFeedbackVisualAndAudio(bool isFirstCrossing, int lapNumber, double displayTimeSeconds)
        {
            _lastTriggerUnscaledTime = Time.unscaledTime;

            string formattedTime = FormatRaceTime(displayTimeSeconds);
            string title;
            string subtitle;
            Color titleColor;
            float pitch;

            if (isFirstCrossing)
            {
                title = "LAP 1 START";
                subtitle = formattedTime;
                titleColor = firstCrossTitleColor;
                pitch = firstCrossPitch;
            }
            else
            {
                title = "+1 LAP";
                subtitle = $"LAP {lapNumber}  •  {formattedTime}";
                titleColor = lapCompleteTitleColor;
                pitch = Mathf.Min(1.30f, subsequentLapBasePitch + Mathf.Max(0, lapNumber - 1) * subsequentLapPitchStep);
            }

            LapCrossRisingPopup.Spawn(
                carTransform: transform,
                title: title,
                subtitle: subtitle,
                titleColor: titleColor,
                subtitleColor: timeSubtitleColor,
                startHeightAboveCar: popupStartHeightAboveCar,
                riseDistanceMeters: popupRiseDistanceMeters,
                durationSeconds: popupDurationSeconds,
                worldScale: popupWorldScale);

            PlayConfirmationTone(pitch);
        }

        private void PlayConfirmationTone(float pitch)
        {
            if (_isHeadless) return;

            ConfigureAudioSource();
            if (lapAudioSource == null) return;

            AudioClip clip = lapCrossChimeClip != null ? lapCrossChimeClip : GetOrCreateFallbackChime();
            if (clip == null) return;

            lapAudioSource.pitch = Mathf.Clamp(pitch, 0.75f, 1.4f);
            lapAudioSource.PlayOneShot(clip, chimeVolume);
        }

        public void ResetLapState()
        {
            _hasCrossedStartFirstTime = false;
            _completedLaps = 0;
            _lapStartSimTime = 0.0;
            _lastTriggerUnscaledTime = -10f;
            _hasPrevPos = false;
            _prevSignedSide = 0f;
        }

        private bool ResolveIsRaceInProgress(out double inProgressStartSimTime)
        {
            inProgressStartSimTime = 0.0;

            if (_raceGraphManager == null)
            {
                _raceGraphManager = GetComponentInParent<DynamicRaceGraphManager>()
                    ?? FindAnyObjectByType<DynamicRaceGraphManager>(FindObjectsInactive.Exclude);
            }

            if (_raceGraphManager != null && _raceGraphManager.CurrentPhase != RacePhase.None)
            {
                inProgressStartSimTime = _raceGraphManager.CurrentPhaseStartTime;
                return _raceGraphManager.CurrentPhase == RacePhase.InProgress;
            }

            if (_raceAnimationController == null)
            {
                _raceAnimationController = FindAnyObjectByType<RaceAnimationController>(FindObjectsInactive.Exclude);
            }

            if (_raceAnimationController != null && _raceAnimationController.Object != null && _raceAnimationController.Object.IsValid)
            {
                inProgressStartSimTime = _raceAnimationController.StateStartTime;
                return _raceAnimationController.AnimationStates.IsInProgress && !_raceAnimationController.AnimationStates.IsFinished;
            }

            return false;
        }

        private bool IsCarCurrentlyActive()
        {
            if (!gameObject.activeInHierarchy) return false;
            if (_carState != null)
            {
                if (_carState.Object != null && _carState.Object.IsValid)
                {
                    return _carState.IsActive;
                }
                if (_carState.VisualMeshes != null)
                {
                    for (int i = 0; i < _carState.VisualMeshes.Length; i++)
                    {
                        if (_carState.VisualMeshes[i] != null && _carState.VisualMeshes[i].activeInHierarchy)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }
            return true;
        }

        private void TryResolveStartLineSegment()
        {
            _nextTrackResolveTime = Time.unscaledTime + 0.5f;

            if (_trackDefinitionManager == null)
            {
                _trackDefinitionManager = GetComponentInParent<TrackDefinitionManager>()
                    ?? FindAnyObjectByType<TrackDefinitionManager>(FindObjectsInactive.Exclude);
            }

            if (_trackVisualsRoot == null && _trackDefinitionManager != null)
            {
                Transform found = _trackDefinitionManager.transform.Find("TrackVisualsRoot");
                _trackVisualsRoot = found != null ? found : _trackDefinitionManager.transform;
            }

            Vector3 p0World = Vector3.zero;
            Vector3 p1World = Vector3.zero;
            bool gotPoints = false;

            // Preferred source: TrackDefinitionManager replicated StartLine coordinates
            if (_trackDefinitionManager != null && _trackDefinitionManager.m_trackDefinition?.StartLine != null
                && _trackDefinitionManager.m_trackDefinition.StartLine.Length >= 2)
            {
                Vector2[] sl = _trackDefinitionManager.m_trackDefinition.StartLine;
                Vector3 local0 = new Vector3(sl[0].x, 0f, sl[0].y);
                Vector3 local1 = new Vector3(sl[1].x, 0f, sl[1].y);
                Transform basis = _trackVisualsRoot != null ? _trackVisualsRoot : _trackDefinitionManager.transform;
                p0World = basis.TransformPoint(local0);
                p1World = basis.TransformPoint(local1);
                gotPoints = true;
            }
            else if (_trackVisualsRoot != null)
            {
                // Fallback: TrackStartline LineRenderer points
                Transform startLineTf = _trackVisualsRoot.Find("TrackStartline");
                LineRenderer lr = startLineTf != null ? startLineTf.GetComponent<LineRenderer>() : null;
                if (lr != null && lr.positionCount >= 2)
                {
                    Vector3 a = lr.GetPosition(0);
                    Vector3 b = lr.GetPosition(1);
                    p0World = lr.useWorldSpace ? a : lr.transform.TransformPoint(a);
                    p1World = lr.useWorldSpace ? b : lr.transform.TransformPoint(b);
                    gotPoints = true;
                }
            }

            if (!gotPoints) return;

            Vector2 a2 = new Vector2(p0World.x, p0World.z);
            Vector2 b2 = new Vector2(p1World.x, p1World.z);
            Vector2 segDir = b2 - a2;
            if (segDir.sqrMagnitude < 0.0004f) return;

            Vector2 segUnit = segDir.normalized;
            _startP0XZ = a2 - segUnit * startLineEndpointPaddingMeters;
            _startP1XZ = b2 + segUnit * startLineEndpointPaddingMeters;
            _startMidXZ = (a2 + b2) * 0.5f;

            // Match GRLTrackVisualsManagerV2.AlignStartLightRigToStartLine forward normal: Cross(Up, lineDir)
            Vector3 lineDir3 = new Vector3(segUnit.x, 0f, segUnit.y);
            Vector3 fwd3 = Vector3.Cross(Vector3.up, lineDir3).normalized;
            _startForwardXZ = new Vector2(fwd3.x, fwd3.z);

            // If a car is already staged/moving with a clear forward facing opposite to the geometric normal, align normal to car's forward
            Vector3 carFwd3 = transform.forward;
            Vector2 carFwd2 = new Vector2(carFwd3.x, carFwd3.z);
            if (carFwd2.sqrMagnitude > 0.01f && Vector2.Dot(_startForwardXZ, carFwd2.normalized) < -0.25f)
            {
                _startForwardXZ = -_startForwardXZ;
            }

            _hasStartLineSegment = true;
        }

        private static bool SegmentsIntersect2D(Vector2 a1, Vector2 a2, Vector2 b1, Vector2 b2)
        {
            Vector2 r = a2 - a1;
            Vector2 s = b2 - b1;
            float denom = r.x * s.y - r.y * s.x;
            if (Mathf.Abs(denom) < 1e-6f) return false;

            Vector2 qp = b1 - a1;
            float t = (qp.x * s.y - qp.y * s.x) / denom;
            float u = (qp.x * r.y - qp.y * r.x) / denom;
            return t >= 0f && t <= 1f && u >= 0f && u <= 1f;
        }

        private static string FormatRaceTime(double seconds)
        {
            double clamped = Math.Max(0.0, seconds);
            int mins = (int)(clamped / 60.0);
            double secs = clamped - (mins * 60.0);
            return mins > 0
                ? $"{mins:00}:{secs:00.00}"
                : $"{secs:00.00}s";
        }

        private static AudioClip GetOrCreateFallbackChime()
        {
            if (_fallbackProceduralChime != null) return _fallbackProceduralChime;

            const int sampleRate = 44100;
            const float duration = 0.36f;
            int count = Mathf.CeilToInt(sampleRate * duration);
            float[] data = new float[count];

            for (int i = 0; i < count; i++)
            {
                float t = i / (float)sampleRate;
                float val = 0f;
                if (t < 0.16f)
                {
                    float env1 = Mathf.Min(1f, t / 0.006f) * Mathf.Exp(-t * 22f);
                    val += env1 * (0.62f * Mathf.Sin(2f * Mathf.PI * 1318.51f * t) + 0.18f * Mathf.Sin(2f * Mathf.PI * 2637.02f * t));
                }
                if (t >= 0.085f)
                {
                    float t2 = t - 0.085f;
                    float env2 = Mathf.Min(1f, t2 / 0.006f) * Mathf.Exp(-t2 * 13.5f);
                    if (t > duration - 0.02f) env2 *= Mathf.Max(0f, (duration - t) / 0.02f);
                    val += env2 * (0.72f * Mathf.Sin(2f * Mathf.PI * 1760f * t2) + 0.20f * Mathf.Sin(2f * Mathf.PI * 3520f * t2));
                }
                data[i] = Mathf.Clamp(val * 0.85f, -0.95f, 0.95f);
            }

            _fallbackProceduralChime = AudioClip.Create("LapCrossChime_Fallback", count, 1, sampleRate, false);
            _fallbackProceduralChime.SetData(data, 0);
            return _fallbackProceduralChime;
        }
    }
}
