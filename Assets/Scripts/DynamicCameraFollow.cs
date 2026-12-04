using System;
using System.Collections.Generic;
using Assets.GRL.Scripts.Player;
using Assets.Scripts.Cars;
using Racing.Playables;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;

/// <summary>
/// Dynamic IN_PROGRESS car-following camera controller for both WebXR/desktop spectator cameras
/// and active VR/Quest XR rigs.
/// Transitions smoothly from start-line framing into an elevated, god's-eye-friendly trailing
/// chase perspective following active live/sim/ghost car(s) (or blended pack centroid when multiple
/// cars are racing). In active XR mode, translates only the local XR rig root smoothly without
/// fighting HMD head-tracking orientation. Headless-server safe.
/// </summary>
[DefaultExecutionOrder(200)]
public class DynamicCameraFollow : MonoBehaviour
{
    // Singleton instance so network/playable controllers can find this script instantly
    public static DynamicCameraFollow Instance;

    [Header("Target & Base Offset (Inspector Compatible)")]
    public Transform targetVehicle;
    public Vector3 offset = new Vector3(0f, 1.65f, -1.45f);
    public float smoothSpeed = 6f;

    [Header("Elevated Tactical / God's-Eye Chase Framing")]
    [Tooltip("Minimum camera height above the car/track surface to keep a clear tactical view without ground rush.")]
    [SerializeField, Min(0.5f)] private float elevatedHeightMeters = 1.65f;
    [Tooltip("Horizontal trailing distance behind the target car/pack.")]
    [SerializeField, Min(0.4f)] private float trailingDistanceMeters = 1.45f;
    [Tooltip("Look-ahead distance along smoothed chase heading so upcoming track corners stay visible.")]
    [SerializeField, Min(0f)] private float lookAheadMeters = 0.35f;
    [Tooltip("Vertical aim offset above target car(s) center.")]
    [SerializeField] private float lookTargetHeightOffsetMeters = 0.08f;
    [Tooltip("Blend weight toward the active pack centroid when multiple cars are racing (0 = solo car, 1 = full pack centroid).")]
    [SerializeField, Range(0f, 1f)] private float multiCarCentroidBlend = 0.35f;
    [Tooltip("Extra altitude added per meter of multi-car spread (clamped) to keep pack battles framed.")]
    [SerializeField, Min(0f)] private float packSpreadAltitudeFactor = 0.25f;
    [SerializeField, Min(0f)] private float maxPackSpreadAltitudeBonus = 0.75f;

    [Header("Smoothing & Entry Blend")]
    [Tooltip("Duration in seconds to smoothly blend from start-line framing into dynamic follow on IN_PROGRESS.")]
    [SerializeField, Min(0.1f)] private float entryBlendDurationSeconds = 1.15f;
    [SerializeField, Min(0.5f)] private float positionFollowSharpness = 4.5f;
    [SerializeField, Min(0.5f)] private float rotationFollowSharpness = 5.5f;
    [SerializeField, Min(0.5f)] private float headingSmoothSharpness = 2.8f;

    [Header("VR / WebXR Rig Follow (Translation-Only Comfort Mode)")]
    [Tooltip("Optional explicit XR rig/environment container (auto-resolves WebXRCameraSet / XR Origin if empty).")]
    [SerializeField] private Transform explicitXrRigRoot = null;
    [Tooltip("Gentle vertical offset for XR rig root relative to track surface during IN_PROGRESS.")]
    [SerializeField] private float xrRigFloorHeightOffsetMeters = 0.35f;
    [Tooltip("Trailing pullback behind the target car/pack for XR rig translation.")]
    [SerializeField, Min(0f)] private float xrRigTrailingOffsetMeters = 0.95f;
    [Tooltip("Gentle translation damping for XR rig root to avoid VR motion discomfort.")]
    [SerializeField, Min(0.2f)] private float xrPositionFollowSharpness = 1.8f;
    [Tooltip("Maximum horizontal XR rig translation speed (m/s) to prevent jarring motion in headset.")]
    [SerializeField, Min(0.2f)] private float xrMaxFollowSpeedMetersPerSec = 1.6f;

    private bool _isHeadless;
    private bool _inProgressFollowActive;
    private bool _driverTurnLockActive;
    private Transform _driverTurnCar;
    private Transform _vehiclePoolRoot;
    private Transform _trackVisualsRoot;
    private Transform _resolvedXrRigRoot;
    private Camera _activeCamera;
    private PostDrawCameraFramingController _cachedPostDrawCamera;
    private float _nextDriverAuthorityScanTime;

    // Entry blend state from start-line pose
    private bool _isBlendingEntry;
    private float _entryBlendElapsed;
    private Vector3 _entryStartPos;
    private Quaternion _entryStartRot;

    // Smoothed heading & velocity tracking
    private Vector3 _smoothedChaseHeading = Vector3.forward;
    private bool _hasChaseHeading;
    private Transform _lastTrackedTarget;
    private Vector3 _lastTargetWorldPos;
    private bool _hasLastTargetPos;
    private float _nextTargetScanTime;

    private readonly List<Transform> _activeCarBuffer = new List<Transform>(16);

    public bool IsInProgressFollowActive => _inProgressFollowActive || _driverTurnLockActive;
    public bool IsDriverTurnLockActive => _driverTurnLockActive;

    private void Awake()
    {
        _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null;
        if (Instance == null || Instance == this)
        {
            Instance = this;
        }
    }

    private void OnDestroy()
    {
        if (Instance == this)
        {
            Instance = null;
        }
    }

    /// <summary>
    /// Enters dynamic IN_PROGRESS car-following perspective, smoothly transitioning away from
    /// the static start-line/lights framing. Safe for WebXR/desktop spectator and active Quest/VR rigs.
    /// </summary>
    public void BeginInProgressFollow(
        Transform vehiclePoolRoot = null,
        Transform trackVisualsRoot = null,
        bool snapImmediate = false)
    {
        if (_isHeadless) return;

        if (vehiclePoolRoot != null) _vehiclePoolRoot = vehiclePoolRoot;
        if (trackVisualsRoot != null) _trackVisualsRoot = trackVisualsRoot;

        _activeCamera = ResolveActiveCamera();
        _resolvedXrRigRoot = null;
        _inProgressFollowActive = true;
        _hasLastTargetPos = false;
        _nextTargetScanTime = 0f;

        ResolveActiveTargets(forceScan: true);

        Transform camTransform = GetActiveCameraTransform();
        bool xrActive = IsXrRigFollowActive(camTransform, out Transform xrRigRoot);
        if (snapImmediate)
        {
            _isBlendingEntry = false;
            _entryBlendElapsed = entryBlendDurationSeconds;
            StepFollow(dt: 0.016f, snapImmediate: true, camTransform: camTransform, xrActive: xrActive, xrRigRoot: xrRigRoot);
        }
        else
        {
            _isBlendingEntry = true;
            _entryBlendElapsed = 0f;
            if (xrActive && xrRigRoot != null)
            {
                _entryStartPos = xrRigRoot.position;
                _entryStartRot = xrRigRoot.rotation;
            }
            else if (camTransform != null)
            {
                _entryStartPos = camTransform.position;
                _entryStartRot = camTransform.rotation;
            }
        }
    }

    /// <summary>
    /// Immediately switches the camera behind the local player's SimCar_0 facing forward toward the start lights
    /// the instant InputAuthority transfers to Runner.LocalPlayer on their turn (Turn 1+).
    /// </summary>
    public void EnterDriverBehindCarStartCamera(Transform driverCar, bool snapImmediate = true)
    {
        if (_isHeadless || driverCar == null) return;

        _driverTurnLockActive = true;
        _driverTurnCar = driverCar;
        targetVehicle = driverCar;
        _inProgressFollowActive = true;
        _activeCamera = ResolveActiveCamera();
        _resolvedXrRigRoot = null;
        _hasLastTargetPos = false;
        _isBlendingEntry = false;
        _entryBlendElapsed = entryBlendDurationSeconds;

        // Suppress track-center pre-race framing so it never fights the behind-SimCar_0 driver camera
        if (_cachedPostDrawCamera == null)
        {
            _cachedPostDrawCamera = FindAnyObjectByType<PostDrawCameraFramingController>(FindObjectsInactive.Include);
        }
        if (_cachedPostDrawCamera != null)
        {
            _cachedPostDrawCamera.SuppressPreRaceAutoTriggers();
        }

        // Initialize heading strictly along SimCar_0.forward so the camera sits behind the car facing the start lights
        Vector3 carForward = driverCar.forward;
        carForward.y = 0f;
        if (carForward.sqrMagnitude > 0.0001f)
        {
            _smoothedChaseHeading = carForward.normalized;
            _hasChaseHeading = true;
        }

        if (snapImmediate && !GRL.BroadcastCamera.NascarBroadcastDirector.IsControllingCamera)
        {
            Transform camTransform = GetActiveCameraTransform();
            if (camTransform != null)
            {
                bool xrActive = IsXrRigFollowActive(camTransform, out Transform xrRigRoot);
                StepFollow(dt: 0.016f, snapImmediate: true, camTransform: camTransform, xrActive: xrActive, xrRigRoot: xrRigRoot);
            }
        }

        Debug.Log($"[DynamicCameraFollow] Driver InputAuthority acquired -> camera switched behind '{driverCar.name}' facing start lights (snap={snapImmediate}).");
    }

    public void ExitDriverBehindCarStartCamera()
    {
        _driverTurnLockActive = false;
        _driverTurnCar = null;
    }

    /// <summary>
    /// Exits IN_PROGRESS dynamic car follow cleanly (e.g. on PRE_RACE / reset) so pre-race
    /// camera framing has unobstructed control for the next race cycle.
    /// </summary>
    public void StopInProgressFollow(bool clearTarget = true)
    {
        _inProgressFollowActive = false;
        _driverTurnLockActive = false;
        _driverTurnCar = null;
        _isBlendingEntry = false;
        _hasChaseHeading = false;
        _hasLastTargetPos = false;

        if (clearTarget)
        {
            targetVehicle = null;
        }
    }

    private void LateUpdate()
    {
        if (_isHeadless) return;

        // Detect instant Turn 1+ local InputAuthority transfer on SimCar_0 (even during Countdown before IN_PROGRESS)
        SyncDriverTurnAuthorityCamera();

        // Yield cleanly whenever the Pure Spectator NASCAR Broadcast Director is controlling the camera
        if (GRL.BroadcastCamera.NascarBroadcastDirector.IsControllingCamera)
        {
            return;
        }

        // Activate automatically if an external script manually sets targetVehicle, or when driver turn / IN_PROGRESS follow is active
        if (!_inProgressFollowActive && !_driverTurnLockActive && targetVehicle == null)
        {
            return;
        }

        Transform camTransform = GetActiveCameraTransform();
        if (camTransform == null) return;

        bool xrActive = IsXrRigFollowActive(camTransform, out Transform xrRigRoot);
        StepFollow(Time.deltaTime, snapImmediate: false, camTransform: camTransform, xrActive: xrActive, xrRigRoot: xrRigRoot);
    }

    private void SyncDriverTurnAuthorityCamera()
    {
        if (GRLClientRole.IsSpectator)
        {
            if (_driverTurnLockActive)
            {
                ExitDriverBehindCarStartCamera();
            }
            return;
        }

        Transform localDriverCar = null;
        if (PlayerInputProvider.TryGetLocalActiveDriverCar(out Transform providerCar))
        {
            localDriverCar = providerCar;
        }
        else if (_driverTurnCar != null && HasLocalNonAiAuthority(_driverTurnCar))
        {
            localDriverCar = _driverTurnCar;
        }
        else if (Time.unscaledTime >= _nextDriverAuthorityScanTime)
        {
            _nextDriverAuthorityScanTime = Time.unscaledTime + 0.25f;
            CarState[] states = FindObjectsByType<CarState>(FindObjectsInactive.Exclude);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i] != null && HasLocalNonAiAuthority(states[i].transform))
                {
                    localDriverCar = states[i].transform;
                    break;
                }
            }
        }

        if (localDriverCar != null)
        {
            if (!_driverTurnLockActive || _driverTurnCar != localDriverCar)
            {
                EnterDriverBehindCarStartCamera(localDriverCar, snapImmediate: true);
            }
        }
        else if (_driverTurnLockActive)
        {
            ExitDriverBehindCarStartCamera();
        }
    }

    private static bool HasLocalNonAiAuthority(Transform carTransform)
    {
        if (carTransform == null || !carTransform.gameObject.activeInHierarchy) return false;
        CarState cs = carTransform.GetComponent<CarState>();
        if (cs == null || cs.Object == null || !cs.Object.IsValid) return false;
        if (!cs.IsActive || !cs.Object.HasInputAuthority) return false;
        CarInputManagerLive inputMgr = carTransform.GetComponent<CarInputManagerLive>();
        if (inputMgr != null && inputMgr.Object != null && inputMgr.Object.IsValid && inputMgr.IsAIControlled) return false;
        return true;
    }

    private Camera ResolveActiveCamera()
    {
        if (Camera.main != null && Camera.main.isActiveAndEnabled) return Camera.main;
        Camera ownCam = GetComponent<Camera>();
        if (ownCam != null && ownCam.isActiveAndEnabled) return ownCam;
        return FindAnyObjectByType<Camera>();
    }

    private Transform GetActiveCameraTransform()
    {
        if (_activeCamera == null || !_activeCamera.isActiveAndEnabled)
        {
            _activeCamera = ResolveActiveCamera();
        }
        return _activeCamera != null ? _activeCamera.transform : transform;
    }

    private void StepFollow(float dt, bool snapImmediate, Transform camTransform, bool xrActive, Transform xrRigRoot)
    {
        float safeDt = Mathf.Max(0.0001f, dt);

        if (_inProgressFollowActive)
        {
            bool targetMissingOrInactive = targetVehicle == null || !IsTransformCarActiveSafe(targetVehicle);
            if (targetMissingOrInactive || Time.unscaledTime >= _nextTargetScanTime)
            {
                ResolveActiveTargets(forceScan: targetMissingOrInactive);
            }
        }

        if (!TryComputeFollowAnchorAndHeading(
            safeDt,
            out Vector3 focalWorldPos,
            out Vector3 chaseHeading,
            out float packSpreadMeters,
            out float trackFloorY))
        {
            return;
        }

        float spreadBonus = Mathf.Clamp(packSpreadMeters * packSpreadAltitudeFactor, 0f, maxPackSpreadAltitudeBonus);
        float heightAboveTrack = Mathf.Max(elevatedHeightMeters, offset.y) + spreadBonus;
        float trailDist = Mathf.Max(trailingDistanceMeters, Mathf.Abs(offset.z));

        if (xrActive && xrRigRoot != null)
        {
            // VR / Quest comfort mode: translate ONLY the local XR rig / play-area root smoothly so the user's HMD
            // stays comfortably framed over/behind the active car(s) without ever fighting HMD head-tracking rotation.
            Vector3 headOffsetFromRig = camTransform.position - xrRigRoot.position;
            Vector3 desiredHeadXZ = focalWorldPos - (chaseHeading * xrRigTrailingOffsetMeters);
            float desiredRigY = trackFloorY + xrRigFloorHeightOffsetMeters;
            Vector3 desiredRigPos = new Vector3(
                desiredHeadXZ.x - headOffsetFromRig.x,
                desiredRigY,
                desiredHeadXZ.z - headOffsetFromRig.z);

            if (snapImmediate)
            {
                xrRigRoot.position = desiredRigPos;
                return;
            }

            if (_isBlendingEntry)
            {
                _entryBlendElapsed += safeDt;
                float blendT = entryBlendDurationSeconds > 0.01f
                    ? Mathf.Clamp01(_entryBlendElapsed / entryBlendDurationSeconds)
                    : 1f;
                float smooth = Mathf.SmoothStep(0f, 1f, blendT);
                xrRigRoot.position = Vector3.Lerp(_entryStartPos, desiredRigPos, smooth);
                if (blendT >= 1f) _isBlendingEntry = false;
            }
            else
            {
                float alpha = 1f - Mathf.Exp(-xrPositionFollowSharpness * safeDt);
                Vector3 nextPos = Vector3.Lerp(xrRigRoot.position, desiredRigPos, alpha);
                Vector3 delta = nextPos - xrRigRoot.position;
                float maxStep = xrMaxFollowSpeedMetersPerSec * safeDt;
                if (delta.magnitude > maxStep)
                {
                    nextPos = xrRigRoot.position + delta.normalized * maxStep;
                }
                xrRigRoot.position = nextPos;
            }
            return;
        }

        // Non-VR / WebXR spectator camera: elevated god's-eye-friendly trailing perspective
        Vector3 desiredCamPos = new Vector3(
            focalWorldPos.x - (chaseHeading.x * trailDist),
            Mathf.Max(trackFloorY + heightAboveTrack, focalWorldPos.y + heightAboveTrack),
            focalWorldPos.z - (chaseHeading.z * trailDist));

        Vector3 lookTarget = focalWorldPos + (chaseHeading * lookAheadMeters) + (Vector3.up * lookTargetHeightOffsetMeters);
        Vector3 lookDir = lookTarget - desiredCamPos;
        if (lookDir.sqrMagnitude < 0.0001f) lookDir = chaseHeading;
        Quaternion desiredCamRot = Quaternion.LookRotation(lookDir.normalized, Vector3.up);

        if (snapImmediate)
        {
            camTransform.position = desiredCamPos;
            camTransform.rotation = desiredCamRot;
            return;
        }

        if (_isBlendingEntry)
        {
            _entryBlendElapsed += safeDt;
            float blendT = entryBlendDurationSeconds > 0.01f
                ? Mathf.Clamp01(_entryBlendElapsed / entryBlendDurationSeconds)
                : 1f;
            float smooth = Mathf.SmoothStep(0f, 1f, blendT);
            camTransform.position = Vector3.Lerp(_entryStartPos, desiredCamPos, smooth);
            camTransform.rotation = Quaternion.Slerp(_entryStartRot, desiredCamRot, smooth);
            if (blendT >= 1f) _isBlendingEntry = false;
        }
        else
        {
            float posSharpness = Mathf.Max(0.5f, positionFollowSharpness > 0f ? positionFollowSharpness : smoothSpeed);
            float posAlpha = 1f - Mathf.Exp(-posSharpness * safeDt);
            float rotAlpha = 1f - Mathf.Exp(-rotationFollowSharpness * safeDt);
            camTransform.position = Vector3.Lerp(camTransform.position, desiredCamPos, posAlpha);
            camTransform.rotation = Quaternion.Slerp(camTransform.rotation, desiredCamRot, rotAlpha);
        }
    }

    private void ResolveActiveTargets(bool forceScan)
    {
        _nextTargetScanTime = Time.unscaledTime + 0.35f;
        _activeCarBuffer.Clear();

        Transform localPlayerLiveCar = null;
        Transform bestLiveCar = null;
        Transform bestSimCar = null;
        Transform bestGhostCar = null;
        Transform fallbackActiveCar = null;

        // 1. Scan baked vehicle pool (if assigned) AND active scene CarState objects (handles both pooled & dynamically spawned cars)
        CarState[] poolStates = _vehiclePoolRoot != null ? _vehiclePoolRoot.GetComponentsInChildren<CarState>(true) : null;
        CarState[] sceneStates = FindObjectsByType<CarState>(FindObjectsInactive.Exclude);

        CollectFromCarStates(poolStates, ref localPlayerLiveCar, ref bestLiveCar, ref bestSimCar, ref bestGhostCar, ref fallbackActiveCar);
        CollectFromCarStates(sceneStates, ref localPlayerLiveCar, ref bestLiveCar, ref bestSimCar, ref bestGhostCar, ref fallbackActiveCar);

        // 2. Also scan spawn managers directly in case a dynamically spawned car prefab lacks a CarState component
        if (_activeCarBuffer.Count == 0)
        {
            var liveCars = FindObjectsByType<LiveCarSpawnManager>(FindObjectsInactive.Exclude);
            for (int i = 0; i < liveCars.Length; i++)
            {
                if (liveCars[i] == null || !IsTransformCarActiveSafe(liveCars[i].transform)) continue;
                RegisterActiveTransform(liveCars[i].transform);
                if (bestLiveCar == null) bestLiveCar = liveCars[i].transform;
                if (localPlayerLiveCar == null && liveCars[i].Object != null && liveCars[i].Object.IsValid && liveCars[i].Object.HasInputAuthority)
                {
                    localPlayerLiveCar = liveCars[i].transform;
                }
            }

            var simCars = FindObjectsByType<SimulatedCarSpawnManager>(FindObjectsInactive.Exclude);
            for (int i = 0; i < simCars.Length; i++)
            {
                if (simCars[i] == null || !IsTransformCarActiveSafe(simCars[i].transform)) continue;
                RegisterActiveTransform(simCars[i].transform);
                if (bestSimCar == null) bestSimCar = simCars[i].transform;
            }

            var ghostCars = FindObjectsByType<GhostCarSpawnManager>(FindObjectsInactive.Exclude);
            for (int i = 0; i < ghostCars.Length; i++)
            {
                if (ghostCars[i] == null || !IsTransformCarActiveSafe(ghostCars[i].transform)) continue;
                RegisterActiveTransform(ghostCars[i].transform);
                if (bestGhostCar == null) bestGhostCar = ghostCars[i].transform;
            }
        }

        // Priority: Local InputAuthority Car (SimCar_0 or LiveCar) -> Active SimCar -> Any Live Car -> Ghost Car -> Any Active Car
        Transform chosen = localPlayerLiveCar ?? bestSimCar ?? bestLiveCar ?? bestGhostCar ?? fallbackActiveCar;
        if (chosen != null)
        {
            if (targetVehicle != chosen)
            {
                targetVehicle = chosen;
                _hasLastTargetPos = false;
            }
        }
        else if (forceScan && targetVehicle != null && !IsTransformCarActiveSafe(targetVehicle))
        {
            targetVehicle = null;
            _hasLastTargetPos = false;
        }
    }

    private void CollectFromCarStates(
        CarState[] candidates,
        ref Transform localPlayerLiveCar,
        ref Transform bestLiveCar,
        ref Transform bestSimCar,
        ref Transform bestGhostCar,
        ref Transform fallbackActiveCar)
    {
        if (candidates == null) return;

        for (int i = 0; i < candidates.Length; i++)
        {
            CarState car = candidates[i];
            if (!IsCarActiveSafe(car)) continue;

            Transform carTransform = car.transform;
            RegisterActiveTransform(carTransform);
            if (fallbackActiveCar == null) fallbackActiveCar = carTransform;

            CarInputManagerLive carInputMgr = car.GetComponent<CarInputManagerLive>();
            bool isCarAiControlled = carInputMgr != null && carInputMgr.Object != null && carInputMgr.Object.IsValid && carInputMgr.IsAIControlled;
            bool isLocalOwnedNonAi = car.Object != null
                && car.Object.IsValid
                && car.Object.HasInputAuthority
                && !isCarAiControlled;

            if (isLocalOwnedNonAi && localPlayerLiveCar == null)
            {
                localPlayerLiveCar = carTransform;
            }

            if (car.GetComponent<SimulatedCarSpawnManager>() != null)
            {
                if (bestSimCar == null || string.Equals(car.name, "SimCar_0", StringComparison.OrdinalIgnoreCase))
                {
                    bestSimCar = carTransform;
                }
            }
            else if (car.GetComponent<LiveCarSpawnManager>() != null)
            {
                if (bestLiveCar == null) bestLiveCar = carTransform;
            }
            else if (car.GetComponent<GhostCarSpawnManager>() != null)
            {
                if (bestGhostCar == null) bestGhostCar = carTransform;
            }
        }
    }

    private void RegisterActiveTransform(Transform t)
    {
        if (t != null && !_activeCarBuffer.Contains(t))
        {
            _activeCarBuffer.Add(t);
        }
    }

    private bool TryComputeFollowAnchorAndHeading(
        float dt,
        out Vector3 focalWorldPos,
        out Vector3 chaseHeading,
        out float packSpreadMeters,
        out float trackFloorY)
    {
        trackFloorY = _trackVisualsRoot != null ? _trackVisualsRoot.position.y : 0f;
        packSpreadMeters = 0f;

        // Clean up any destroyed/deactivated references in _activeCarBuffer
        int validCount = 0;
        Vector3 centroidSum = Vector3.zero;
        Bounds packBounds = default;

        for (int i = 0; i < _activeCarBuffer.Count; i++)
        {
            Transform t = _activeCarBuffer[i];
            if (!IsTransformCarActiveSafe(t)) continue;
            Vector3 p = t.position;
            centroidSum += p;
            if (validCount == 0) packBounds = new Bounds(p, Vector3.zero);
            else packBounds.Encapsulate(p);
            validCount++;
        }

        if (targetVehicle != null)
        {
            Vector3 primaryPos = targetVehicle.position;

            // When the local player is driving their own car (e.g. Turn 1+ SimCar_0 racing the AI Ghost),
            // keep the camera locked 100% on their own vehicle without drifting toward the Ghost Car.
            bool localDrivingOwnCar = _driverTurnLockActive || HasLocalNonAiAuthority(targetVehicle);
            float effectiveCentroidBlend = localDrivingOwnCar ? 0f : multiCarCentroidBlend;

            if (validCount > 1 && effectiveCentroidBlend > 0.001f)
            {
                Vector3 centroid = centroidSum / validCount;
                focalWorldPos = Vector3.Lerp(primaryPos, centroid, effectiveCentroidBlend);
                packSpreadMeters = packBounds.size.magnitude;
            }
            else
            {
                focalWorldPos = primaryPos;
            }

            // Compute smooth horizontal chase heading from motion velocity (preferred) or car forward
            Vector3 rawHeading = targetVehicle.forward;
            if (_lastTrackedTarget == targetVehicle && _hasLastTargetPos)
            {
                Vector3 vel = (primaryPos - _lastTargetWorldPos) / dt;
                vel.y = 0f;
                if (vel.sqrMagnitude > 0.02f)
                {
                    rawHeading = vel.normalized;
                }
            }
            _lastTrackedTarget = targetVehicle;
            _lastTargetWorldPos = primaryPos;
            _hasLastTargetPos = true;

            rawHeading.y = 0f;
            if (rawHeading.sqrMagnitude < 0.0001f)
            {
                rawHeading = _hasChaseHeading ? _smoothedChaseHeading : Vector3.forward;
            }
            else
            {
                rawHeading.Normalize();
            }

            if (!_hasChaseHeading)
            {
                _smoothedChaseHeading = rawHeading;
                _hasChaseHeading = true;
            }
            else
            {
                float headingAlpha = 1f - Mathf.Exp(-headingSmoothSharpness * dt);
                _smoothedChaseHeading = Vector3.Slerp(_smoothedChaseHeading, rawHeading, headingAlpha);
                _smoothedChaseHeading.y = 0f;
                if (_smoothedChaseHeading.sqrMagnitude > 0.0001f) _smoothedChaseHeading.Normalize();
            }

            chaseHeading = _smoothedChaseHeading;
            return true;
        }

        if (validCount > 0)
        {
            focalWorldPos = centroidSum / validCount;
            packSpreadMeters = validCount > 1 ? packBounds.size.magnitude : 0f;
            chaseHeading = _hasChaseHeading ? _smoothedChaseHeading : Vector3.forward;
            return true;
        }

        // Safe fallback while waiting for active vehicles to spawn/activate in IN_PROGRESS
        if (_trackVisualsRoot != null)
        {
            focalWorldPos = _trackVisualsRoot.position;
            Vector3 fallbackDir = -_trackVisualsRoot.forward;
            fallbackDir.y = 0f;
            chaseHeading = fallbackDir.sqrMagnitude > 0.0001f ? fallbackDir.normalized : Vector3.forward;
            return true;
        }

        focalWorldPos = Vector3.zero;
        chaseHeading = Vector3.forward;
        return false;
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

    private bool IsXrRigFollowActive(Transform camTransform, out Transform xrRigRoot)
    {
        xrRigRoot = null;
        if (!XRSettings.isDeviceActive && !IsWebXrImmersiveActive()) return false;

        if (_resolvedXrRigRoot == null)
        {
            _resolvedXrRigRoot = ResolveXrRigRoot(camTransform);
        }

        xrRigRoot = _resolvedXrRigRoot;
        return xrRigRoot != null && xrRigRoot != camTransform;
    }

    private Transform ResolveXrRigRoot(Transform camTransform)
    {
        if (explicitXrRigRoot != null) return explicitXrRigRoot;
        if (camTransform == null) return null;

        Transform current = camTransform.parent;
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

        return highestRigCandidate != null ? highestRigCandidate : camTransform.parent;
    }

    private static bool IsTransformCarActiveSafe(Transform candidate)
    {
        if (candidate == null || !candidate.gameObject.activeInHierarchy) return false;
        CarState carState = candidate.GetComponent<CarState>();
        return carState != null ? IsCarActiveSafe(carState) : true;
    }

    private static bool IsCarActiveSafe(CarState carState)
    {
        if (carState == null || !carState.gameObject.activeInHierarchy) return false;
        if (carState.Object != null && carState.Object.IsValid)
        {
            return carState.IsActive;
        }

        if (carState.VisualMeshes != null)
        {
            for (int i = 0; i < carState.VisualMeshes.Length; i++)
            {
                if (carState.VisualMeshes[i] != null && carState.VisualMeshes[i].activeInHierarchy)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
