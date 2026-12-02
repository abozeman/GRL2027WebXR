using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;

namespace Racing.Playables
{
    /// <summary>
    /// Smoothly moves the camera into the center of the track looking toward/down at the start line
    /// and ~2x scaled start lights right after track drawing finishes, then signals/triggers the
    /// start lights lift once framing is complete.
    /// Supports both non-VR/WebXR spectator Camera.main and active XR/Quest headset rigs without
    /// fighting HMD head-tracking rotation. Headless-server safe.
    /// </summary>
    public class PostDrawCameraFramingController : MonoBehaviour
    {
        private const string DefaultDrawStateName = "TrackOrbDraw_10s";

        [Header("Framing Geometry (Relative to TrackVisualsRoot)")]
        [Tooltip("Height of the camera above the track surface once positioned near track center.")]
        [SerializeField, Min(0.3f)] private float cameraHeightAboveTrackMeters = 1.15f;
        [Tooltip("Optional offset from track center away from start line so start line + 2x start lights sit comfortably in frame.")]
        [SerializeField] private float pullbackFromStartLineMeters = 0.25f;
        [Tooltip("Vertical aim offset above the start line so both the track surface start line and raised ~2x start lights are framed together.")]
        [SerializeField] private float focalTargetHeightMeters = 0.34f;
        [Tooltip("Fallback start-line local position relative to TrackVisualsRoot if TrackStartline LineRenderer has no runtime points yet.")]
        [SerializeField] private Vector3 fallbackStartLineLocalPos = new Vector3(-1.20f, 0.005f, 0f);

        [Header("Transition Timing")]
        [SerializeField, Min(0.1f)] private float cameraMoveDurationSeconds = 1.75f;
        [Tooltip("When true and no DynamicRaceGraphManager externally triggers framing, auto-runs once TrackOrbDraw_10s completes and then lifts start lights.")]
        [SerializeField] private bool autoTriggerAfterDrawClip = true;
        [SerializeField] private string drawAnimatorStateName = DefaultDrawStateName;

        [Header("Optional Explicit References (Auto-Resolved if Empty)")]
        [SerializeField] private Animator drawRigAnimator;
        [SerializeField] private Transform trackVisualsRoot;
        [SerializeField] private LineRenderer trackExteriorLine;
        [SerializeField] private LineRenderer trackStartLine;
        [SerializeField] private Transform startLightRig;
        [SerializeField] private StartLightLiftController startLightLiftController;
        [SerializeField] private Transform explicitXrRigRoot;

        private bool _isHeadless;
        private int _drawStateHash;
        private bool _hasTriggeredForCurrentDraw;
        private bool _externalControlActive;
        private bool _isMovingCamera;
        private bool _hasCompletedFraming;
        private bool _liftPendingAfterMove;
        private float _moveElapsed;
        private float _moveDuration;

        // Non-XR smooth transition endpoints
        private Camera _activeCamera;
        private Vector3 _camStartPos;
        private Quaternion _camStartRot;
        private Vector3 _camTargetPos;
        private Quaternion _camTargetRot;

        // XR rig smooth transition endpoints (rig root moved/yawed only; never fights HMD pitch/roll/local tracking)
        private bool _usingXrRigMode;
        private Transform _xrRigRoot;
        private Vector3 _xrStartPos;
        private Quaternion _xrStartRot;
        private Vector3 _xrTargetPos;
        private Quaternion _xrTargetRot;

        private Vector3[] _linePointsBuffer;

        public float CameraMoveDurationSeconds => Mathf.Max(0.1f, cameraMoveDurationSeconds);
        public bool IsMovingCamera => _isMovingCamera;
        public bool HasCompletedFraming => _hasCompletedFraming;

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null;
            _drawStateHash = Animator.StringToHash(string.IsNullOrEmpty(drawAnimatorStateName) ? DefaultDrawStateName : drawAnimatorStateName);
            ResolveReferences();
        }

        private void LateUpdate()
        {
            if (_isHeadless) return;

            // Never override camera or re-lift start lights once IN_PROGRESS dynamic car follow or Spectator Broadcast Director is active
            if ((DynamicCameraFollow.Instance != null && DynamicCameraFollow.Instance.IsInProgressFollowActive)
                || GRL.BroadcastCamera.NascarBroadcastDirector.IsControllingCamera)
            {
                _isMovingCamera = false;
                _liftPendingAfterMove = false;
                return;
            }

            if (autoTriggerAfterDrawClip && !_externalControlActive && !_hasTriggeredForCurrentDraw && !_isMovingCamera)
            {
                CheckDrawClipCompletion();
            }

            if (_isMovingCamera)
            {
                StepCameraTransition(Time.deltaTime);
            }
        }

        public void ResolveReferences()
        {
            if (drawRigAnimator == null)
            {
                drawRigAnimator = GetComponent<Animator>();
            }

            if (trackVisualsRoot == null)
            {
                Transform parent = transform.parent;
                if (parent != null && parent.name == "TrackVisualsRoot")
                {
                    trackVisualsRoot = parent;
                }
                else
                {
                    Transform found = transform.Find("TrackVisualsRoot");
                    trackVisualsRoot = found != null ? found : (parent != null ? parent : transform);
                }
            }

            if (trackVisualsRoot != null)
            {
                if (trackExteriorLine == null)
                {
                    Transform t = trackVisualsRoot.Find("TrackExterior");
                    if (t != null) trackExteriorLine = t.GetComponent<LineRenderer>();
                }

                if (trackStartLine == null)
                {
                    Transform t = trackVisualsRoot.Find("TrackStartline");
                    if (t != null) trackStartLine = t.GetComponent<LineRenderer>();
                }

                if (startLightRig == null)
                {
                    startLightRig = trackVisualsRoot.Find("StartLightRig");
                }
            }

            if (startLightLiftController == null && startLightRig != null)
            {
                startLightLiftController = startLightRig.GetComponent<StartLightLiftController>();
            }

            if (startLightLiftController == null)
            {
                startLightLiftController = GetComponentInChildren<StartLightLiftController>(true);
            }
        }

        /// <summary>
        /// Resets camera framing state cleanly for a new race cycle and exits any active IN_PROGRESS car follow.
        /// </summary>
        public void ResetFramingState()
        {
            _hasTriggeredForCurrentDraw = false;
            _externalControlActive = false;
            _isMovingCamera = false;
            _hasCompletedFraming = false;
            _liftPendingAfterMove = false;
            _moveElapsed = 0f;

            ExitInProgressCarFollow();
        }

        /// <summary>
        /// Suppresses standalone TrackOrbDraw_10s completion auto-triggers (used on AcceptingContestants,
        /// Countdown, InProgress, and Finished so a late-finishing draw clip can never hijack the camera
        /// back to the start line or re-lift start lights mid-race).
        /// </summary>
        public void SuppressPreRaceAutoTriggers()
        {
            _externalControlActive = true;
            _hasTriggeredForCurrentDraw = true;
            _isMovingCamera = false;
            _liftPendingAfterMove = false;
        }

        /// <summary>
        /// Transitions smoothly from start-line/lights framing into dynamic IN_PROGRESS car-following mode
        /// (elevated tactical chase on WebXR/spectator; translation-only comfort follow on active Quest/XR rigs).
        /// </summary>
        public void EnterInProgressCarFollow(Transform vehiclePoolRoot = null, bool snapImmediate = false)
        {
            if (_isHeadless) return;

            ResolveReferences();

            // Permanently suppress Pre-Race auto-triggers and cancel any pending start-line move
            // so TrackOrbDraw_10s completion can never fight IN_PROGRESS car follow or re-lift start lights.
            SuppressPreRaceAutoTriggers();

            DynamicCameraFollow follow = DynamicCameraFollow.Instance;
            Camera activeCam = Camera.main ?? FindAnyObjectByType<Camera>();
            if (follow == null && activeCam != null)
            {
                follow = activeCam.GetComponent<DynamicCameraFollow>();
                if (follow == null)
                {
                    follow = activeCam.gameObject.AddComponent<DynamicCameraFollow>();
                }
            }

            if (follow != null)
            {
                if (vehiclePoolRoot == null && trackVisualsRoot != null && trackVisualsRoot.parent != null)
                {
                    vehiclePoolRoot = trackVisualsRoot.parent.Find("BakedVehiclePool");
                }
                follow.BeginInProgressFollow(vehiclePoolRoot, trackVisualsRoot, snapImmediate);
            }
        }

        /// <summary>
        /// Stops dynamic IN_PROGRESS car follow cleanly when resetting or starting a new race cycle.
        /// </summary>
        public void ExitInProgressCarFollow()
        {
            if (_isHeadless) return;

            if (DynamicCameraFollow.Instance != null)
            {
                DynamicCameraFollow.Instance.StopInProgressFollow(clearTarget: true);
            }
        }

        /// <summary>
        /// Starts or seeks the post-draw camera move to track center framing the start line and ~2x start lights.
        /// Called by DynamicRaceGraphManager immediately after track draw completes and before start lights lift.
        /// </summary>
        public void PlayOrSeekCameraMove(
            double moveStartTime,
            double currentClockTime,
            double? durationOverride = null,
            bool triggerStartLightsLiftOnComplete = false)
        {
            if (_isHeadless) return;

            ResolveReferences();
            _externalControlActive = true;
            _hasTriggeredForCurrentDraw = true;
            _liftPendingAfterMove = triggerStartLightsLiftOnComplete;

            float duration = Mathf.Max(0.1f, (float)(durationOverride ?? cameraMoveDurationSeconds));
            float elapsed = Mathf.Max(0f, (float)(currentClockTime - moveStartTime));

            if (!PrepareCameraTransitionTargets())
            {
                _isMovingCamera = false;
                _hasCompletedFraming = true;
                TryTriggerDeferredStartLightsLift();
                return;
            }

            _moveDuration = duration;
            _moveElapsed = elapsed;

            if (elapsed >= duration)
            {
                ApplyTransitionAtNormalizedT(1f);
                _isMovingCamera = false;
                _hasCompletedFraming = true;
                TryTriggerDeferredStartLightsLift();
                return;
            }

            _isMovingCamera = true;
            _hasCompletedFraming = false;
            ApplyTransitionAtNormalizedT(Mathf.Clamp01(elapsed / duration));
        }

        private void CheckDrawClipCompletion()
        {
            if (drawRigAnimator == null || !drawRigAnimator.isActiveAndEnabled || drawRigAnimator.runtimeAnimatorController == null)
            {
                return;
            }

            AnimatorStateInfo state = drawRigAnimator.GetCurrentAnimatorStateInfo(0);
            bool inDrawState = state.shortNameHash == _drawStateHash || state.IsName(drawAnimatorStateName);
            if (!inDrawState) return;

            if (state.normalizedTime >= 0.99f)
            {
                _hasTriggeredForCurrentDraw = true;
                BeginStandaloneCameraMoveThenLift();
            }
        }

        private void BeginStandaloneCameraMoveThenLift()
        {
            ResolveReferences();
            _liftPendingAfterMove = true;

            if (!PrepareCameraTransitionTargets())
            {
                _isMovingCamera = false;
                _hasCompletedFraming = true;
                TryTriggerDeferredStartLightsLift();
                return;
            }

            _moveDuration = CameraMoveDurationSeconds;
            _moveElapsed = 0f;
            _isMovingCamera = true;
            _hasCompletedFraming = false;
        }

        private bool PrepareCameraTransitionTargets()
        {
            _activeCamera = Camera.main;
            if (_activeCamera == null)
            {
                _activeCamera = FindAnyObjectByType<Camera>();
            }

            if (_activeCamera == null) return false;

            ComputeTrackCenterAndStartTargetWorld(out Vector3 trackCenterWorld, out Vector3 startLineWorld, out Vector3 focalTargetWorld);

            Vector3 toStartHorizontal = startLineWorld - trackCenterWorld;
            toStartHorizontal.y = 0f;
            if (toStartHorizontal.sqrMagnitude < 0.0001f)
            {
                toStartHorizontal = trackVisualsRoot != null ? -trackVisualsRoot.right : Vector3.left;
                toStartHorizontal.y = 0f;
            }
            Vector3 horizontalDir = toStartHorizontal.normalized;

            // Camera sits cleanly inside track center, slightly pulled back from start line, elevated looking toward/down at start line & 2x start lights
            _camTargetPos = trackCenterWorld - (horizontalDir * pullbackFromStartLineMeters) + (Vector3.up * cameraHeightAboveTrackMeters);
            Vector3 lookDir = focalTargetWorld - _camTargetPos;
            if (lookDir.sqrMagnitude < 0.0001f) lookDir = horizontalDir;
            _camTargetRot = Quaternion.LookRotation(lookDir.normalized, Vector3.up);

            bool isXrActive = XRSettings.isDeviceActive || IsWebXrImmersiveActive();
            _xrRigRoot = ResolveXrRigRoot(_activeCamera);
            _usingXrRigMode = isXrActive && _xrRigRoot != null && _xrRigRoot != _activeCamera.transform;

            if (_usingXrRigMode)
            {
                // Align XR rig root horizontally (yaw-only + translation) so the user's HMD arrives at track center
                // facing the start line & 2x start lights without overriding HMD head-tracking pitch/roll.
                _xrStartPos = _xrRigRoot.position;
                _xrStartRot = _xrRigRoot.rotation;

                Vector3 headForwardXZ = _activeCamera.transform.forward;
                headForwardXZ.y = 0f;
                if (headForwardXZ.sqrMagnitude < 0.0001f) headForwardXZ = _xrRigRoot.forward;
                headForwardXZ.y = 0f;
                headForwardXZ.Normalize();

                float yawDelta = Vector3.SignedAngle(headForwardXZ, horizontalDir, Vector3.up);
                Quaternion yawAdjustment = Quaternion.AngleAxis(yawDelta, Vector3.up);
                _xrTargetRot = yawAdjustment * _xrStartRot;

                Vector3 headOffsetFromRig = _activeCamera.transform.position - _xrStartPos;
                Vector3 rotatedHeadOffset = yawAdjustment * headOffsetFromRig;

                // Keep user's natural standing/seated eye height relative to track floor (align rig Y to track surface Y)
                Vector3 desiredHeadPos = new Vector3(_camTargetPos.x, trackCenterWorld.y + headOffsetFromRig.y, _camTargetPos.z);
                _xrTargetPos = desiredHeadPos - rotatedHeadOffset;
            }
            else
            {
                _camStartPos = _activeCamera.transform.position;
                _camStartRot = _activeCamera.transform.rotation;
            }

            return true;
        }

        private static bool _webXrReflectionInitialized;
        private static PropertyInfo _webXrInstanceProp;
        private static PropertyInfo _webXrStateProp;

        private static bool IsWebXrImmersiveActive()
        {
            if (!_webXrReflectionInitialized)
            {
                _webXrReflectionInitialized = true;
                Type mgrType = Type.GetType("WebXR.WebXRManager, WebXR") ?? Type.GetType("WebXR.WebXRManager, Assembly-CSharp");
                if (mgrType != null)
                {
                    _webXrInstanceProp = mgrType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                    _webXrStateProp = mgrType.GetProperty("XRState", BindingFlags.Public | BindingFlags.Instance);
                }
            }

            if (_webXrInstanceProp == null || _webXrStateProp == null) return false;
            object instance = _webXrInstanceProp.GetValue(null);
            if (instance == null) return false;
            object stateVal = _webXrStateProp.GetValue(instance);
            return stateVal != null && !string.Equals(stateVal.ToString(), "NORMAL", StringComparison.OrdinalIgnoreCase);
        }

        private void StepCameraTransition(float deltaTime)
        {
            if (_activeCamera == null)
            {
                _isMovingCamera = false;
                return;
            }

            // If DynamicCameraFollow has locked onto a spawned live vehicle, yield smoothly to gameplay follow
            if (!_usingXrRigMode && DynamicCameraFollow.Instance != null && DynamicCameraFollow.Instance.targetVehicle != null)
            {
                _isMovingCamera = false;
                _hasCompletedFraming = true;
                TryTriggerDeferredStartLightsLift();
                return;
            }

            _moveElapsed += Mathf.Max(0f, deltaTime);
            float t = _moveDuration > 0.001f ? Mathf.Clamp01(_moveElapsed / _moveDuration) : 1f;
            ApplyTransitionAtNormalizedT(t);

            if (t >= 1f)
            {
                _isMovingCamera = false;
                _hasCompletedFraming = true;
                TryTriggerDeferredStartLightsLift();
            }
        }

        private void ApplyTransitionAtNormalizedT(float normalizedT)
        {
            float smooth = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(normalizedT));

            if (_usingXrRigMode && _xrRigRoot != null)
            {
                _xrRigRoot.position = Vector3.Lerp(_xrStartPos, _xrTargetPos, smooth);
                _xrRigRoot.rotation = Quaternion.Slerp(_xrStartRot, _xrTargetRot, smooth);
            }
            else if (_activeCamera != null)
            {
                _activeCamera.transform.position = Vector3.Lerp(_camStartPos, _camTargetPos, smooth);
                _activeCamera.transform.rotation = Quaternion.Slerp(_camStartRot, _camTargetRot, smooth);
            }
        }

        private void TryTriggerDeferredStartLightsLift()
        {
            if (!_liftPendingAfterMove) return;
            _liftPendingAfterMove = false;

            if (startLightLiftController != null && !startLightLiftController.IsRaised)
            {
                double now = Time.timeAsDouble;
                startLightLiftController.PlayOrSeekLift(now, now);
                startLightLiftController.SetBulbStateTrigger("PreRace");
            }
        }

        private void ComputeTrackCenterAndStartTargetWorld(
            out Vector3 trackCenterWorld,
            out Vector3 startLineWorld,
            out Vector3 focalTargetWorld)
        {
            Transform basis = trackVisualsRoot != null ? trackVisualsRoot : transform;
            trackCenterWorld = basis.position;

            // Compute actual track bounds center from populated TrackExterior LineRenderer when available
            if (TryComputeLineBoundsCenterWorld(trackExteriorLine, out Vector3 boundsCenter))
            {
                trackCenterWorld = new Vector3(boundsCenter.x, basis.position.y, boundsCenter.z);
            }

            // Compute start line midpoint from TrackStartline LineRenderer, StartLightRig, or authored fallback
            if (TryComputeLineBoundsCenterWorld(trackStartLine, out Vector3 startCenter))
            {
                startLineWorld = new Vector3(startCenter.x, basis.position.y, startCenter.z);
            }
            else if (startLightRig != null && (startLightRig.position - trackCenterWorld).sqrMagnitude > 0.05f)
            {
                startLineWorld = new Vector3(startLightRig.position.x, basis.position.y, startLightRig.position.z);
            }
            else
            {
                startLineWorld = basis.TransformPoint(fallbackStartLineLocalPos);
            }

            // Aim slightly above start line so both track surface start line and lifted ~2x start lights sit in frame
            Vector3 lightsCenter = startLightRig != null
                ? new Vector3(startLightRig.position.x, basis.position.y, startLightRig.position.z)
                : startLineWorld;
            Vector3 blendedXZ = Vector3.Lerp(startLineWorld, lightsCenter, 0.35f);
            focalTargetWorld = blendedXZ + (Vector3.up * focalTargetHeightMeters);
        }

        private bool TryComputeLineBoundsCenterWorld(LineRenderer lr, out Vector3 centerWorld)
        {
            centerWorld = Vector3.zero;
            if (lr == null || !lr.gameObject.activeInHierarchy || lr.positionCount < 2)
            {
                return false;
            }

            int count = lr.positionCount;
            if (_linePointsBuffer == null || _linePointsBuffer.Length < count)
            {
                _linePointsBuffer = new Vector3[count];
            }

            int fetched = lr.GetPositions(_linePointsBuffer);
            if (fetched < 2) return false;

            Vector3 first = lr.useWorldSpace ? _linePointsBuffer[0] : lr.transform.TransformPoint(_linePointsBuffer[0]);
            Bounds b = new Bounds(first, Vector3.zero);
            for (int i = 1; i < fetched; i++)
            {
                Vector3 wp = lr.useWorldSpace ? _linePointsBuffer[i] : lr.transform.TransformPoint(_linePointsBuffer[i]);
                b.Encapsulate(wp);
            }

            centerWorld = b.center;
            return true;
        }

        private Transform ResolveXrRigRoot(Camera cam)
        {
            if (explicitXrRigRoot != null) return explicitXrRigRoot;
            if (cam == null) return null;

            Transform current = cam.transform.parent;
            Transform highestRigCandidate = null;
            while (current != null)
            {
                string n = current.name;
                if (n.IndexOf("XR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("OVR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("CameraRig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Origin", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    highestRigCandidate = current;
                }
                current = current.parent;
            }

            return highestRigCandidate != null ? highestRigCandidate : cam.transform.parent;
        }
    }
}
