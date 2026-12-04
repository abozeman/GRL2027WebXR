using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.GRL.Scripts.Models;
using Assets.GRL.Scripts.Player;
using Assets.Scripts.Cars;
using Assets.Scripts.Managers;
using Fusion;
using Racing.Playables;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.UI;
using UnityEngine.XR;

namespace GRL.BroadcastCamera
{
    /// <summary>
    /// Client-side FOX NASCAR broadcast camera director for Pure Spectator mode
    /// with 12 parametric camera shots, 4 Broadcast Schemes (including clean Promo/Shorts capture),
    /// weighted-random event-driven switching, and full XR-safe Spectator Comfort Adaptation for
    /// immersive WebXR VR and Meta Quest HMDs.
    /// Strictly client-side (!Runner.IsServer, non-headless):
    /// - 2D Browser / Desktop Mode:
    ///     * 12 parametric NASCAR shots derived from GRLTrackVisualsManagerV2 geometry (OuterBoundary,
    ///       InnerBoundary, StartLine transformed through RaceTrackShell) + live vehicle transforms + [F] Free Orbit.
    ///     * 4 Broadcast Schemes (FOX_Sunday_Live, Crank_It_Up, Promo_Shorts_Reel, Tactical_PitWall) with
    ///       weighted-random roulette switching, 3-cut non-repeat memory, category contrast rules,
    ///       close-battle action interrupts, multi-car chasing target selection, and optional 9:16 vertical-safe framing.
    /// - Immersive XR Mode (XRSettings.isDeviceActive / WebXRManager VR / OVRCameraRig / [Local_XR_Environment]):
    ///     * Strictly excludes Onboard, CableCam, and MegalodonHero motion, plus ALL artificial HMD rotation,
    ///       FOV animation, rail-dolly translation, and proximity shake.
    ///     * Uses only 4 stationary snap-cut trackside Spectator Perches with comfortable eye-level offsets
    ///       and instant inverse-snap rig repositioning (optional 120ms comfort fade).
    /// </summary>
    [DefaultExecutionOrder(250)]
    public class NascarBroadcastDirector : MonoBehaviour
    {
        public const int ShotCount = 12;

        public enum CameraMode
        {
            FreeOrbit = 0,
            ApexBlimpCrane = 1,
            FenceWhipFlyBy = 2,
            SaferWallRailDolly = 3,
            ApronGopherCam = 4,
            StartFinishSniper = 5,
            InfieldCornerPan = 6,
            RoofCam = 7,
            RearBumperTailgate = 8,
            SplitterNoseCam = 9,
            BackstretchCableCam = 10,
            SideBySideBattleZoom = 11,
            MegalodonHero = 12
        }

        public enum ShotCategory
        {
            Elevated,
            BarrierFlyBy,
            TrackingPan,
            Onboard,
            HeroClose
        }

        public enum BroadcastScheme
        {
            FOX_Sunday_Live,
            Crank_It_Up,
            Promo_Shorts_Reel,
            Tactical_PitWall
        }

        [Serializable]
        public class BroadcastSchemeProfile
        {
            public BroadcastScheme scheme;
            public string displayName;
            public string shortHudLabel;
            [Min(0.5f)] public float minHold = 3.2f;
            [Min(1.0f)] public float maxHold = 5.8f;
            [Min(0f)] public float shakeMultiplier = 1.0f;
            public bool autoHideHud;
            public bool verticalSafeFraming;
            [Range(0.5f, 1.0f)] public float verticalSafeFovMultiplier = 0.85f;
            [Tooltip("Per-shot selection weights indexed 0..11 for CameraMode 1..12.")]
            public float[] shotWeights = new float[ShotCount];
        }

        public enum XrSpectatorPerch
        {
            StartFinishWallPerch = 0,
            TurnApexTowerPerch = 1,
            InfieldApronLowPerch = 2,
            BackstretchBarrierPerch = 3
        }

        private enum BroadcastPhase
        {
            PreRaceDefer,
            PromoPreBeat,
            InProgress,
            Finished
        }

        private struct TrackSample
        {
            public Vector3 Position;
            public Vector3 Tangent;       // Normalized XZ along vertex index order
            public Vector3 OutwardNormal; // Normalized XZ pointing away from track interior
            public Vector3 InwardNormal;  // Normalized XZ pointing toward track interior
            public float ArcLength;
            public float Curvature;       // Smoothed radians/meter
        }

        private struct BroadcastStation
        {
            public CameraMode Mode;
            public ShotCategory Category;
            public string DisplayName;
            public string ShortLabel;
            public Vector3 BasePosition;
            public Vector3 Tangent;         // Aligned with driving direction
            public Vector3 OutwardNormal;
            public Vector3 AimTarget;
            public float FieldOfView;
            public float TrackArcS;
            public bool SupportsProximityShake;
            public Vector3 RailStart;       // Used by SaferWallRailDolly & BackstretchCableCam (2D only)
            public Vector3 RailEnd;         // Used by SaferWallRailDolly & BackstretchCableCam (2D only)
        }

        private struct SpectatorPerchData
        {
            public XrSpectatorPerch Perch;
            public string DisplayName;
            public string ShortLabel;
            public Vector3 EyeWorldPosition;
            public Vector3 LookDirectionXZ; // Normalized horizontal facing toward racing line
            public Vector3 Tangent;         // Aligned with driving direction
            public float TrackArcS;
        }

        private sealed class TrackedCar
        {
            public Transform Transform;
            public CarState CarState;
            public NetworkObject NetworkObject;
            public bool IsGhost;
            public Vector3 LastPosition;
            public Vector3 SmoothedVelocity;
            public float Speed;
            public float TrackArcS;
            public float LastSeenTime;
            public float LastShakeTriggerTime;
            public bool HasPreviousPosition;
        }

        public static NascarBroadcastDirector Instance { get; private set; }

        /// <summary>
        /// True whenever this director is actively driving the client camera / XR rig perch
        /// (causes DynamicCameraFollow and PostDrawCameraFramingController to yield cleanly).
        /// </summary>
        public static bool IsControllingCamera => Instance != null && Instance._isActivelyControllingCamera;

        /// <summary>
        /// True whenever stereoscopic XR rendering (WebXR VR, Unity XR, or Quest OVRCameraRig) is active.
        /// </summary>
        public bool IsImmersiveXrActive => _isImmersiveXrActive;

        [Header("Scene References (Auto-Resolved if Empty)")]
        [SerializeField] private Camera targetCamera;
        [SerializeField] private GRLTrackVisualsManagerV2 trackVisualsManager;
        [SerializeField] private RaceAnimationController raceAnimationController;
        [SerializeField] private PostDrawCameraFramingController postDrawCameraController;
        [SerializeField] private Transform raceTrackShellTransform;

        [Header("Activation & Mode")]
        [Tooltip("Automatically engages during InProgress/Finished when GRLClientRole.IsSpectator is true.")]
        [SerializeField] private bool activateAutomaticallyInSpectatorMode = true;
        [Tooltip("Automatically engages during InProgress/Finished when a running client has no spawned vehicle with HasInputAuthority after the grace delay (e.g., championship/physical race Gatekeeper).")]
        [SerializeField] private bool autoActivateWhenNoLocalCarAuthority = true;
        [Tooltip("Seconds in GRLGame with a running NetworkRunner and zero local InputAuthority vehicles before auto-activating Forced Championship Spectator mode.")]
        [SerializeField, Min(0.2f)] private float forcedSpectatorGraceSeconds = 1.0f;
        [Tooltip("Optional Inspector/QA toggle to force Spectator Broadcast Director ON even outside Pure Spectator mode.")]
        [SerializeField] private bool forceDirectorActive = false;
        [Tooltip("When true, automatically switches between broadcast stations (2D) or stationary perches (XR) during InProgress.")]
        [SerializeField] private bool autoTvEnabled = true;

        [Header("Broadcast Scheme & Promo Capture")]
        [Tooltip("Active 2D Broadcast Scheme preset (overridden in WebGL builds by ?scheme=live|crank|promo|tactical).")]
        [SerializeField] private BroadcastScheme activeScheme = BroadcastScheme.FOX_Sunday_Live;
        [Tooltip("Optional global override applying 0.85x FOV multiplier + centered target framing for 9:16 YouTube Shorts crops (also enabled by Promo_Shorts_Reel preset).")]
        [SerializeField] private bool verticalSafeFraming = false;
        [Tooltip("Serialized preset profiles for FOX_Sunday_Live, Crank_It_Up, Promo_Shorts_Reel, and Tactical_PitWall.")]
        [SerializeField] private BroadcastSchemeProfile[] schemeProfiles = CreateDefaultSchemeProfiles();

        [Header("2D Broadcast Switcher & Director Brain Timing")]
        [SerializeField, Min(0.2f)] private float leadAheadMinMeters = 1.2f;
        [SerializeField, Min(0.5f)] private float leadAheadMaxMeters = 2.2f;
        [SerializeField, Min(0.05f)] private float postPassCutDelaySeconds = 0.45f;
        [SerializeField, Min(0.5f)] private float actionInterruptMinLockSeconds = 1.2f;
        [SerializeField, Min(0.1f)] private float battleInterruptDistanceMeters = 0.55f;
        [SerializeField, Range(0f, 1f)] private float battleInterruptChance = 0.65f;
        [SerializeField, Range(0f, 1f)] private float chasingCarTargetChance = 0.30f;
        [SerializeField, Min(0.1f)] private float rearBumperChaserBoostRadiusMeters = 0.85f;
        [SerializeField, Min(1f)] private float rearBumperChaserWeightMultiplier = 3.0f;

        [Header("2D Station Tuning (Shots 1-6)")]
        [SerializeField, Min(0.1f)] private float apexBlimpHeightMeters = 1.35f;
        [SerializeField] private float apexBlimpFov = 50f;
        [SerializeField] private float fenceWhipOutsideOffsetMeters = 0.06f;
        [SerializeField] private float fenceWhipHeightMeters = 0.09f;
        [SerializeField] private float fenceWhipFov = 26f;
        [SerializeField] private float fenceWhipTriggerRadiusMeters = 0.15f;
        [SerializeField] private float railDollyOutsideOffsetMeters = 0.10f;
        [SerializeField] private float railDollyHeightMeters = 0.16f;
        [SerializeField] private float railDollyFov = 44f;
        [SerializeField] private float railDollyTravelMeters = 0.60f;
        [SerializeField] private float gopherInsideOffsetMeters = 0.03f;
        [SerializeField] private float gopherHeightMeters = 0.025f;
        [SerializeField] private float gopherFov = 72f;
        [SerializeField] private float gopherUpwardPitchDegrees = 10f;
        [SerializeField] private float startFinishOutsideOffsetMeters = 0.05f;
        [SerializeField] private float startFinishPastLineMeters = 0.35f;
        [SerializeField] private float startFinishHeightMeters = 0.11f;
        [SerializeField] private float startFinishFov = 28f;
        [SerializeField] private float infieldInsideOffsetMeters = 0.25f;
        [SerializeField] private float infieldHeightMeters = 0.14f;
        [SerializeField] private float infieldFov = 36f;

        [Header("2D Expanded Camera Bank Tuning (Shots 7-12)")]
        [SerializeField] private float roofCamHeightMeters = 0.085f;
        [Tooltip("Pitch angle along car forward in degrees (negative pitches downward, e.g. -4°).")]
        [SerializeField] private float roofCamPitchDegrees = -4f;
        [SerializeField] private float roofCamFov = 58f;
        [SerializeField] private Vector3 rearBumperLocalOffset = new Vector3(0f, 0.045f, -0.18f);
        [SerializeField] private float rearBumperFov = 62f;
        [SerializeField] private Vector3 splitterNoseLocalOffset = new Vector3(0f, 0.03f, 0.18f);
        [SerializeField] private float splitterNoseFov = 68f;
        [SerializeField, Min(0.1f)] private float backstretchCableHeightMeters = 0.45f;
        [SerializeField, Min(0.05f)] private float backstretchCableOutsideOffsetMeters = 0.30f;
        [SerializeField, Min(0.5f)] private float backstretchCableSpeedMultiplier = 1.12f;
        [SerializeField] private float backstretchCableFov = 44f;
        [SerializeField, Min(0.05f)] private float sideBySideHeightMeters = 0.22f;
        [SerializeField] private float sideBySideMinFov = 24f;
        [SerializeField] private float sideBySideMaxFov = 36f;
        [SerializeField, Min(0.04f)] private float megalodonHeroHeightMeters = 0.12f;
        [SerializeField, Min(0.15f)] private float megalodonHeroOrbitRadiusMeters = 0.45f;
        [SerializeField] private float megalodonHeroOrbitSpeedDegPerSec = 24f;
        [SerializeField] private float megalodonHeroFov = 32f;

        [Header("Crank It Up Proximity Shake (2D Screen-Mode Only)")]
        [SerializeField, Min(0.05f)] private float proximityShakeRadiusMeters = 0.30f;
        [SerializeField, Min(0f)] private float proximityShakeAmplitudeMeters = 0.005f;
        [SerializeField, Min(0.05f)] private float proximityShakeDecaySeconds = 0.25f;
        [SerializeField, Min(5f)] private float proximityShakeFrequencyHz = 44f;

        [Header("2D Post-Race Podium Orbit & Free Orbit")]
        [SerializeField, Min(0.5f)] private float finishSniperHoldSeconds = 2.5f;
        [SerializeField, Min(0.5f)] private float finishHeroBeatSeconds = 4.0f;
        [SerializeField, Min(0.4f)] private float podiumOrbitRadiusMeters = 1.45f;
        [SerializeField, Min(0.3f)] private float podiumOrbitHeightMeters = 1.05f;
        [SerializeField] private float podiumOrbitSpeedDegPerSec = 18f;
        [SerializeField] private float podiumOrbitFov = 46f;
        [SerializeField] private float freeOrbitFov = 54f;

        [Header("XR Comfort Adaptation (WebXR VR & Meta Quest)")]
        [Tooltip("Optional explicit XR root container (auto-resolves [Local_XR_Environment] / OVRCameraRig / WebXRCameraSet if empty).")]
        [SerializeField] private Transform explicitXrRigRoot;
        [Tooltip("Optional explicit HMD eye anchor (auto-resolves CenterEyeAnchor / stereoscopic camera if empty).")]
        [SerializeField] private Transform explicitXrEyeAnchor;
        [Tooltip("Editor-only QA toggle to simulate immersive XR Perch mode without an attached HMD.")]
        [SerializeField] private bool editorSimulateImmersiveXr = false;
        [Tooltip("Minimum stationary perch hold duration in XR (seconds) to avoid rapid cuts.")]
        [SerializeField, Min(3.0f)] private float xrPerchMinHoldSeconds = 6.0f;
        [Tooltip("Maximum stationary perch hold duration in XR (seconds) before snapping to next perch.")]
        [SerializeField, Min(4.0f)] private float xrPerchMaxHoldSeconds = 8.0f;
        [Tooltip("Total duration of the optional comfort blink fade during XR perch snap-cuts (0.12s = 120ms).")]
        [SerializeField, Range(0f, 0.35f)] private float xrComfortFadeDurationSeconds = 0.12f;

        [Header("XR Perch Eye-Level Offsets (Meters Relative to Track Floor)")]
        [SerializeField, Min(0.2f)] private float xrStartFinishWallOutwardOffset = 0.40f;
        [SerializeField, Min(0.2f)] private float xrStartFinishWallEyeHeight = 0.65f;
        [SerializeField, Min(0.2f)] private float xrTurnApexTowerOutwardOffset = 0.45f;
        [SerializeField, Min(0.3f)] private float xrTurnApexTowerEyeHeight = 1.05f;
        [SerializeField, Min(0.05f)] private float xrInfieldApronInwardOffset = 0.22f;
        [SerializeField, Min(0.2f)] private float xrInfieldApronEyeHeight = 0.42f;
        [SerializeField, Min(0.2f)] private float xrBackstretchOutwardOffset = 0.38f;
        [SerializeField, Min(0.2f)] private float xrBackstretchEyeHeight = 0.58f;

        [Header("XR Spatial Panel Placement")]
        [SerializeField, Min(0.5f)] private float xrSpatialPanelDistanceMeters = 1.15f;
        [SerializeField] private float xrSpatialPanelVerticalOffsetMeters = -0.30f;
        [SerializeField] private float xrSpatialPanelUpwardTiltDegrees = 16f;

        [Header("2D Spectator Broadcast HUD References (Screen Space - Overlay)")]
        [SerializeField] private Canvas hudCanvas;
        [SerializeField] private GameObject hudPanelRoot;
        [SerializeField] private TextMeshProUGUI statusLabel;
        [SerializeField] private Button autoTvButton;
        [SerializeField] private Image autoTvButtonImage;
        [SerializeField] private TextMeshProUGUI autoTvButtonLabel;
        [SerializeField] private Button schemeCycleButton;
        [SerializeField] private Image schemeCycleButtonImage;
        [SerializeField] private TextMeshProUGUI schemeCycleButtonLabel;
        [SerializeField] private Button rerollCutButton;
        [SerializeField] private Button hideHudButton;
        [SerializeField] private Button[] cameraButtons = new Button[ShotCount + 1]; // Index 0 = FreeOrbit, 1..12 = Shots 1..12
        [SerializeField] private Image[] cameraButtonImages = new Image[ShotCount + 1];

        [Header("Optional Driver [TV Cam] Toggle (Practice SimCar Drivers)")]
        [Tooltip("Compact corner toggle shown only when the local player has HasInputAuthority on a vehicle, allowing opt-in broadcast viewing.")]
        [SerializeField] private Button driverTvCamToggleButton;
        [SerializeField] private Image driverTvCamToggleImage;
        [SerializeField] private TextMeshProUGUI driverTvCamToggleLabel;

        [Header("XR Comfort Fade & World-Space Spatial Panel (>= 56dp Targets)")]
        [SerializeField] private Canvas xrComfortFadeCanvas;
        [SerializeField] private CanvasGroup xrComfortFadeGroup;
        [SerializeField] private Canvas xrSpatialHudCanvas;
        [SerializeField] private GameObject xrSpatialPanelRoot;
        [SerializeField] private TextMeshProUGUI xrSpatialStatusLabel;
        [SerializeField] private Button xrSpatialAutoTvButton;
        [SerializeField] private Image xrSpatialAutoTvButtonImage;
        [SerializeField] private TextMeshProUGUI xrSpatialAutoTvButtonLabel;
        [SerializeField] private Button[] xrPerchButtons = new Button[4]; // Index 0..3 = XrSpectatorPerch
        [SerializeField] private Image[] xrPerchButtonImages = new Image[4];

        private static readonly Color HudBtnIdleColor = new Color(0.11f, 0.14f, 0.20f, 0.92f);
        private static readonly Color HudBtnActiveColor = new Color(0.07f, 0.56f, 0.74f, 0.98f);
        private static readonly Color HudAutoOnColor = new Color(0.76f, 0.14f, 0.18f, 0.98f);
        private static readonly Color HudAutoOffColor = new Color(0.18f, 0.22f, 0.30f, 0.92f);
        private static readonly Color HudSchemeLiveColor = new Color(0.12f, 0.36f, 0.72f, 0.96f);
        private static readonly Color HudSchemeCrankColor = new Color(0.84f, 0.30f, 0.08f, 0.96f);
        private static readonly Color HudSchemePromoColor = new Color(0.72f, 0.12f, 0.56f, 0.96f);
        private static readonly Color HudSchemeTacticalColor = new Color(0.10f, 0.52f, 0.42f, 0.96f);

        // Reflection cache for De-Panther WebXRManager & Meta Quest OVRCameraRig (zero hard assembly dependency)
        private static bool _xrReflectionInitialized;
        private static PropertyInfo _webXrInstanceProp;
        private static PropertyInfo _webXrStateProp;
        private static Type _ovrCameraRigType;

        private bool _isHeadless;
        private bool _isActivelyControllingCamera;
        private bool _hasSavedCameraDefaults;
        private float _defaultCameraFov = 60f;
        private float _defaultCameraNearClip = 0.03f;

        // Immersive XR runtime state
        private bool _isImmersiveXrActive;
        private bool _wasImmersiveXrActive;
        private Transform _resolvedXrRigRoot;
        private Transform _resolvedXrEyeAnchor;
        private XrSpectatorPerch _activeXrPerch = XrSpectatorPerch.StartFinishWallPerch;
        private bool _hasSnappedInitialXrPerch;
        private float _xrPerchHoldElapsed;
        private bool _xrPerchPassDetected;
        private float _xrPrevSignedAlongPerch;
        private bool _xrHasPrevSignedAlongPerch;

        // 120ms XR comfort blink fade state machine
        private bool _xrFadeActive;
        private bool _xrFadeSnapExecuted;
        private float _xrFadeElapsed;
        private XrSpectatorPerch _xrFadeTargetPerch;

        // Track geometry cache
        private bool _stationsBuilt;
        private TrackSample[] _outerSamples;
        private TrackSample[] _innerSamples;
        private float _outerPerimeter;
        private float _innerPerimeter;
        private Vector3 _trackCenterWorld;
        private Vector3 _innerCentroidWorld;
        private float _trackFloorY;
        private float _trackBoundingRadius = 2.0f;
        private Vector3 _startLineMidWorld;
        private Vector3 _startLineDirWorld = Vector3.right;
        private Vector3 _startLineForwardWorld = Vector3.forward;
        private float _startLineOuterArcS;
        private int _drivingSign = 1; // +1 or -1 along OuterBoundary vertex index order
        private float _drivingDirectionConfidence;
        private bool _drivingDirectionLockedFromCars;

        // 12 procedural 2D broadcast stations (index 0..11 correspond to CameraMode 1..12)
        private readonly BroadcastStation[] _stations = new BroadcastStation[ShotCount];
        // 4 stationary XR Spectator Perches (index 0..3 correspond to XrSpectatorPerch 0..3)
        private readonly SpectatorPerchData[] _xrPerches = new SpectatorPerchData[4];

        // Dynamic car tracking
        private readonly List<TrackedCar> _trackedCars = new List<TrackedCar>(16);
        private readonly List<TrackedCar> _chasingCars = new List<TrackedCar>(16);
        private readonly Dictionary<Transform, TrackedCar> _carLookup = new Dictionary<Transform, TrackedCar>(16);
        private readonly List<Transform> _seenBuffer = new List<Transform>(16);
        private TrackedCar _leadCar;
        private TrackedCar _activeTargetCar;
        private Vector3 _packCentroid;
        private int _activeCarCount;
        private float _nextSceneResolveTime;
        private float _nextCarScanTime;

        // Active 2D camera, scheme & weighted-random director brain state
        private CameraMode _activeMode = CameraMode.ApexBlimpCrane;
        private BroadcastPhase _lastPhase = BroadcastPhase.PreRaceDefer;
        private readonly Queue<int> _recentShots = new Queue<int>(4);
        private readonly float[] _candidateWeightsBuffer = new float[ShotCount];
        private float _shotElapsed;
        private float _currentShotTargetHold = 4.0f;
        private bool _stationPassDetected;
        private float _postPassTimer;
        private float _prevSignedAlongStation;
        private bool _hasPrevSignedAlongStation;
        private bool _battleInterruptRolledForCurrentShot;
        private bool _hudHiddenByUser;

        // Per-station dynamic motion state (2D mode only)
        private Quaternion _currentStationRot = Quaternion.identity;
        private bool _hasStationRot;
        private bool _fenceWhipTriggered;
        private float _railDollyProgress;
        private bool _railDollyLocked;
        private float _cableCamAlongDist;
        private float _currentDynamicFov = 30f;
        private bool _hasDynamicFov;
        private float _megalodonOrbitAngleDeg;

        // Proximity aerodynamic buffeting shake (2D mode only)
        private float _shakeRemaining;
        private float _shakeSeedX;
        private float _shakeSeedY;
        private float _shakeSeedZ;

        // 2D Finished & Free Orbit state
        private float _finishedElapsed;
        private float _podiumOrbitAngleDeg;
        private float _freeOrbitYawDeg = 25f;
        private float _freeOrbitPitchDeg = 32f;
        private float _freeOrbitDistanceMeters = 3.2f;

        // Forced championship spectator & optional driver [TV Cam] opt-in state
        private NetworkRunner _cachedRunner;
        private float _runningClientElapsed;
        private bool _localPlayerHasCarInputAuthority;
        private bool _hadLocalCarInputAuthority;
        private bool _isForcedChampionshipSpectator;
        private bool _loggedForcedSpectatorActivation;
        private bool _driverTvCamOptIn;

        // Cached HUD refresh state
        private string _lastStatusText;
        private string _lastXrStatusText;
        private BroadcastScheme _lastValidatedScheme;

        public CameraMode ActiveMode => _activeMode;
        public BroadcastScheme ActiveScheme => activeScheme;
        public XrSpectatorPerch ActiveXrPerch => _activeXrPerch;
        public bool IsAutoTvEnabled => autoTvEnabled;
        public bool IsHudHidden => _hudHiddenByUser;
        public bool IsVerticalSafeFramingActive => verticalSafeFraming || GetActiveSchemeProfile().verticalSafeFraming;
        public bool AreStationsBuilt => _stationsBuilt;
        public bool IsForcedChampionshipSpectator => _isForcedChampionshipSpectator;
        public bool LocalPlayerHasCarInputAuthority => _localPlayerHasCarInputAuthority;

        /// <summary>
        /// Builds the 4 canonical NASCAR Broadcast Scheme preset profiles with per-shot weights (indices 0..11 = Shots 1..12).
        /// </summary>
        public static BroadcastSchemeProfile[] CreateDefaultSchemeProfiles()
        {
            return new BroadcastSchemeProfile[]
            {
                // 1. FOX_Sunday_Live (Default): Elevated+TrackingPan 55%, BarrierFlyBy 30%, Onboard 15%, shake 1.0x
                new BroadcastSchemeProfile
                {
                    scheme = BroadcastScheme.FOX_Sunday_Live,
                    displayName = "FOX SUNDAY LIVE",
                    shortHudLabel = "FOX LIVE",
                    minHold = 3.2f,
                    maxHold = 5.8f,
                    shakeMultiplier = 1.0f,
                    autoHideHud = false,
                    verticalSafeFraming = false,
                    verticalSafeFovMultiplier = 0.85f,
                    shotWeights = new float[ShotCount]
                    {
                        16f, // [1] ApexBlimpCrane (Elevated)
                         8f, // [2] FenceWhipFlyBy (BarrierFlyBy)
                         8f, // [3] SaferWallRailDolly (BarrierFlyBy)
                         6f, // [4] ApronGopherCam (BarrierFlyBy)
                         8f, // [5] StartFinishSniper (BarrierFlyBy)
                        13f, // [6] InfieldCornerPan (TrackingPan)
                         6f, // [7] RoofCam (Onboard)
                         5f, // [8] RearBumperTailgate (Onboard)
                         4f, // [9] SplitterNoseCam (Onboard)
                        14f, // [10] BackstretchCableCam (Elevated)
                        12f, // [11] SideBySideBattleZoom (TrackingPan)
                         0f  // [12] MegalodonHero (HeroClose)
                    }
                },
                // 2. Crank_It_Up: Heavy BarrierFlyBy + ApronGopherCam + SplitterNoseCam (75%), shake 1.4x
                new BroadcastSchemeProfile
                {
                    scheme = BroadcastScheme.Crank_It_Up,
                    displayName = "CRANK IT UP",
                    shortHudLabel = "CRANK UP",
                    minHold = 1.8f,
                    maxHold = 3.4f,
                    shakeMultiplier = 1.4f,
                    autoHideHud = false,
                    verticalSafeFraming = false,
                    verticalSafeFovMultiplier = 0.85f,
                    shotWeights = new float[ShotCount]
                    {
                         2f, // [1] ApexBlimpCrane (Elevated)
                        20f, // [2] FenceWhipFlyBy (BarrierFlyBy)
                        12f, // [3] SaferWallRailDolly (BarrierFlyBy)
                        18f, // [4] ApronGopherCam (BarrierFlyBy)
                        10f, // [5] StartFinishSniper (BarrierFlyBy)
                         3f, // [6] InfieldCornerPan (TrackingPan)
                         5f, // [7] RoofCam (Onboard)
                         6f, // [8] RearBumperTailgate (Onboard)
                        15f, // [9] SplitterNoseCam (Onboard)
                         3f, // [10] BackstretchCableCam (Elevated)
                         6f, // [11] SideBySideBattleZoom (TrackingPan)
                         0f  // [12] MegalodonHero (HeroClose)
                    }
                },
                // 3. Promo_Shorts_Reel: Fast cuts, aggressive onboard/battle/hero weights, auto-hides HUD, 9:16 verticalSafeFraming
                new BroadcastSchemeProfile
                {
                    scheme = BroadcastScheme.Promo_Shorts_Reel,
                    displayName = "PROMO / SHORTS REEL",
                    shortHudLabel = "PROMO 9:16",
                    minHold = 1.1f,
                    maxHold = 2.3f,
                    shakeMultiplier = 1.25f,
                    autoHideHud = true,
                    verticalSafeFraming = true,
                    verticalSafeFovMultiplier = 0.85f,
                    shotWeights = new float[ShotCount]
                    {
                         2f, // [1] ApexBlimpCrane (Elevated)
                        15f, // [2] FenceWhipFlyBy (BarrierFlyBy)
                         4f, // [3] SaferWallRailDolly (BarrierFlyBy)
                         6f, // [4] ApronGopherCam (BarrierFlyBy)
                         0f, // [5] StartFinishSniper (BarrierFlyBy)
                         2f, // [6] InfieldCornerPan (TrackingPan)
                         5f, // [7] RoofCam (Onboard)
                        16f, // [8] RearBumperTailgate (Onboard)
                        18f, // [9] SplitterNoseCam (Onboard)
                         6f, // [10] BackstretchCableCam (Elevated)
                        16f, // [11] SideBySideBattleZoom (TrackingPan)
                        10f  // [12] MegalodonHero (HeroClose)
                    }
                },
                // 4. Tactical_PitWall: Long holds, exclusively ApexBlimpCrane, BackstretchCableCam & InfieldCornerPan, zero shake
                new BroadcastSchemeProfile
                {
                    scheme = BroadcastScheme.Tactical_PitWall,
                    displayName = "TACTICAL PIT WALL",
                    shortHudLabel = "TACTICAL",
                    minHold = 5.0f,
                    maxHold = 8.0f,
                    shakeMultiplier = 0f,
                    autoHideHud = false,
                    verticalSafeFraming = false,
                    verticalSafeFovMultiplier = 0.85f,
                    shotWeights = new float[ShotCount]
                    {
                        35f, // [1] ApexBlimpCrane (Elevated)
                         0f, // [2] FenceWhipFlyBy
                         0f, // [3] SaferWallRailDolly
                         0f, // [4] ApronGopherCam
                         0f, // [5] StartFinishSniper
                        30f, // [6] InfieldCornerPan (TrackingPan)
                         0f, // [7] RoofCam
                         0f, // [8] RearBumperTailgate
                         0f, // [9] SplitterNoseCam
                        35f, // [10] BackstretchCableCam (Elevated)
                         0f, // [11] SideBySideBattleZoom
                         0f  // [12] MegalodonHero
                    }
                }
            };
        }

        private void Reset()
        {
            schemeProfiles = CreateDefaultSchemeProfiles();
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            EnsureSchemeProfilesInitialized();
            if (Application.isPlaying && _lastValidatedScheme != activeScheme)
            {
                _lastValidatedScheme = activeScheme;
                ApplySchemeRuntimeSideEffects(activeScheme, triggerImmediateCut: _stationsBuilt && autoTvEnabled && !_isImmersiveXrActive);
            }
        }
#endif

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || Application.isBatchMode;
            if (_isHeadless)
            {
                enabled = false;
                return;
            }

            if (Instance == null || Instance == this)
            {
                Instance = this;
            }

            EnsureSchemeProfilesInitialized();
            ApplyWebGLSchemeUrlQueryOverride();
            _lastValidatedScheme = activeScheme;
            _hudHiddenByUser = GetActiveSchemeProfile().autoHideHud;

            _shakeSeedX = UnityEngine.Random.Range(1f, 97f);
            _shakeSeedY = UnityEngine.Random.Range(101f, 197f);
            _shakeSeedZ = UnityEngine.Random.Range(201f, 297f);

            ResolveCameraReference();
            SetComfortFadeAlpha(0f);
            BindHudButtons(true);
            RefreshHudVisibilityAndState(force: true);
        }

        private void OnEnable()
        {
            if (_isHeadless) return;
            GRLClientRole.OnRoleChanged += HandleClientRoleChanged;
            BindHudButtons(true);
            RefreshHudVisibilityAndState(force: true);
        }

        private void OnDisable()
        {
            GRLClientRole.OnRoleChanged -= HandleClientRoleChanged;
            BindHudButtons(false);
            ReleaseCameraControl();
            SetComfortFadeAlpha(0f);
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
            ReleaseCameraControl();
        }

        private void Update()
        {
            if (_isHeadless || IsRunningOnAuthoritativeServer())
            {
                ReleaseCameraControl();
                SetAllHudsHidden();
                return;
            }

            if (!IsDirectorEligible())
            {
                return;
            }

            HandleHotkeys();
        }

        private void LateUpdate()
        {
            if (_isHeadless || IsRunningOnAuthoritativeServer())
            {
                ReleaseCameraControl();
                SetAllHudsHidden();
                return;
            }

            if (Time.unscaledTime >= _nextSceneResolveTime)
            {
                _nextSceneResolveTime = Time.unscaledTime + 0.5f;
                ResolveSceneManagers();
            }

            float dt = Mathf.Clamp(Time.deltaTime, 0.0001f, 0.1f);

            // Evaluate local vehicle InputAuthority & 1.0s Forced Championship Spectator auto-activation
            UpdateLocalAuthorityAndForcedSpectatorState(dt);

            if (!IsDirectorEligible())
            {
                ReleaseCameraControl();
                RefreshHudVisibilityAndState(force: false);
                return;
            }

            ResolveCameraReference();
            if (targetCamera == null && _resolvedXrEyeAnchor == null)
            {
                ReleaseCameraControl();
                return;
            }

            // Build 12 parametric 2D stations + 4 stationary XR Spectator Perches once track geometry renders
            if (!_stationsBuilt)
            {
                TryBuildStationsFromTrackGeometry();
            }

            // Detect live immersive HMD state (2D browser <-> immersive WebXR VR / Meta Quest runtime transition)
            _isImmersiveXrActive = DetectImmersiveXrState(out _resolvedXrRigRoot, out _resolvedXrEyeAnchor);
            if (_isImmersiveXrActive != _wasImmersiveXrActive)
            {
                HandleXrModeTransition(_wasImmersiveXrActive, _isImmersiveXrActive);
                _wasImmersiveXrActive = _isImmersiveXrActive;
            }

            // Refresh active cars and track lead car / chasing cars / pack centroid
            if (Time.unscaledTime >= _nextCarScanTime)
            {
                _nextCarScanTime = Time.unscaledTime + 0.35f;
                RefreshTrackedCars();
            }
            UpdateTrackedCarKinematics(dt);

            BroadcastPhase phase = ResolveBroadcastPhase();
            if (phase != _lastPhase)
            {
                HandlePhaseChanged(_lastPhase, phase);
                _lastPhase = phase;
            }

            // During PreRace / AcceptingContestants / Countdown / FinalCountdown:
            // defer cleanly to existing start-line & ~2x start-lights framing (except Promo_Shorts_Reel staged hero pre-beat).
            if (phase == BroadcastPhase.PreRaceDefer)
            {
                ReleaseCameraControl();
                CancelComfortFade();
                RefreshHudVisibilityAndState(force: false);
                return;
            }

            if (!_stationsBuilt)
            {
                ReleaseCameraControl();
                RefreshHudVisibilityAndState(force: false);
                return;
            }

            // Take camera / XR perch control cleanly (DynamicCameraFollow & PostDrawCameraFramingController yield)
            _isActivelyControllingCamera = true;
            if (postDrawCameraController != null)
            {
                postDrawCameraController.SuppressPreRaceAutoTriggers();
            }

            if (_isImmersiveXrActive)
            {
                // IMMERSIVE XR COMFORT MODE (XR Safety Guard):
                // Strictly excludes Onboard, CableCam, MegalodonHero, HMD rotation override, FOV animation, rail-dolly, and shake.
                _shakeRemaining = 0f;
                StepImmersiveXrBroadcast(phase, dt);
            }
            else
            {
                // 2D BROWSER / DESKTOP MODE:
                // Full 12-shot NASCAR Broadcast Director with 4 Broadcast Schemes and weighted-random event-driven switching.
                CancelComfortFade();
                if (phase == BroadcastPhase.PromoPreBeat)
                {
                    StepPromoPreBeatBroadcast2D(dt);
                }
                else if (phase == BroadcastPhase.InProgress)
                {
                    StepInProgressBroadcast2D(dt);
                }
                else
                {
                    StepFinishedBroadcast2D(dt);
                }
            }

            RefreshHudVisibilityAndState(force: false);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Public HUD, Scheme & Director Controls (2D & XR)
        // ──────────────────────────────────────────────────────────────────────────

        public void ToggleAutoTv()
        {
            SetAutoTv(!autoTvEnabled);
        }

        /// <summary>
        /// Cycles active Broadcast Scheme: FOX_Sunday_Live -> Crank_It_Up -> Promo_Shorts_Reel -> Tactical_PitWall.
        /// </summary>
        public void CycleBroadcastScheme()
        {
            int next = ((int)activeScheme + 1) % 4;
            SetBroadcastScheme((BroadcastScheme)next);
        }

        public void SetBroadcastScheme(BroadcastScheme scheme, bool triggerImmediateCut = true)
        {
            EnsureSchemeProfilesInitialized();
            activeScheme = scheme;
            _lastValidatedScheme = scheme;
            ApplySchemeRuntimeSideEffects(scheme, triggerImmediateCut);
            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void ToggleHudVisibility()
        {
            SetHudHidden(!_hudHiddenByUser);
        }

        public void SetHudHidden(bool hidden)
        {
            _hudHiddenByUser = hidden;
            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void SetVerticalSafeFraming(bool enabledState)
        {
            verticalSafeFraming = enabledState;
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            if (profile != null)
            {
                profile.verticalSafeFraming = enabledState;
            }
            RefreshHudVisibilityAndState(force: true);
        }

        /// <summary>
        /// Immediately re-rolls a weighted-random camera cut in the active Broadcast Scheme
        /// (or snaps to another stationary XR Perch when immersive XR is active).
        /// </summary>
        public void RerollRandomCut()
        {
            if (!_stationsBuilt) return;

            if (_isImmersiveXrActive)
            {
                RequestXrPerchSnap(SelectBestLeadAheadXrPerch(excludeCurrent: true), useComfortFade: true);
            }
            else
            {
                CameraMode nextMode = SelectWeightedRandomStation(excludeCurrent: true, enforceCategoryContrast: true);
                HardCutToStation(nextMode);
            }

            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        /// <summary>
        /// Optional opt-in broadcast camera toggle for practice drivers who have HasInputAuthority
        /// on a SimCar (keeps chase camera active by default until toggled ON).
        /// </summary>
        public void ToggleDriverTvCam()
        {
            SetDriverTvCam(!_driverTvCamOptIn);
        }

        public void SetDriverTvCam(bool enabledState)
        {
            _driverTvCamOptIn = enabledState;
            if (!_driverTvCamOptIn && !GRLClientRole.IsSpectator && !_isForcedChampionshipSpectator)
            {
                ReleaseCameraControl();
                CancelComfortFade();
            }
            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void SetAutoTv(bool enabledState)
        {
            autoTvEnabled = enabledState;
            if (autoTvEnabled && _stationsBuilt)
            {
                if (_isImmersiveXrActive)
                {
                    RequestXrPerchSnap(SelectBestLeadAheadXrPerch(excludeCurrent: false), useComfortFade: true);
                }
                else if (_activeMode == CameraMode.FreeOrbit)
                {
                    HardCutToStation(SelectWeightedRandomStation(excludeCurrent: false, enforceCategoryContrast: false));
                }
            }
            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void SelectCameraMode(CameraMode mode, bool disableAutoTv = true)
        {
            if (_isImmersiveXrActive || !IsShotAllowedInCurrentRuntime(mode))
            {
                // XR Safety Guard: never activate Onboard, CableCam, or MegalodonHero motion in immersive XR
                SelectXrPerch(MapCameraModeToXrPerch(mode), disableAutoTv);
                return;
            }

            if (disableAutoTv)
            {
                autoTvEnabled = false;
            }

            if (mode == CameraMode.FreeOrbit)
            {
                _activeMode = CameraMode.FreeOrbit;
                _shotElapsed = 0f;
                _shakeRemaining = 0f;
            }
            else
            {
                HardCutToStation(mode);
            }

            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void SelectCameraModeByIndex(int index)
        {
            int clamped = Mathf.Clamp(index, 0, ShotCount);
            SelectCameraMode((CameraMode)clamped, disableAutoTv: true);
        }

        public void SelectXrPerch(XrSpectatorPerch perch, bool disableAutoTv = true)
        {
            if (disableAutoTv)
            {
                autoTvEnabled = false;
            }

            _activeMode = MapXrPerchToCameraMode(perch);
            if (_stationsBuilt && _isImmersiveXrActive)
            {
                RequestXrPerchSnap(perch, useComfortFade: true);
            }
            else
            {
                _activeXrPerch = perch;
            }

            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void SelectXrPerchByIndex(int perchIndex)
        {
            int clamped = Mathf.Clamp(perchIndex, 0, 3);
            SelectXrPerch((XrSpectatorPerch)clamped, disableAutoTv: true);
        }

        public static bool TryParseBroadcastScheme(string rawValue, out BroadcastScheme parsed)
        {
            parsed = BroadcastScheme.FOX_Sunday_Live;
            if (string.IsNullOrWhiteSpace(rawValue)) return false;

            string token = rawValue.Trim().ToLowerInvariant();
            switch (token)
            {
                case "live":
                case "fox":
                case "sunday":
                case "fox_sunday_live":
                    parsed = BroadcastScheme.FOX_Sunday_Live;
                    return true;
                case "crank":
                case "crankitup":
                case "crank_it_up":
                    parsed = BroadcastScheme.Crank_It_Up;
                    return true;
                case "promo":
                case "shorts":
                case "reel":
                case "promo_shorts_reel":
                    parsed = BroadcastScheme.Promo_Shorts_Reel;
                    return true;
                case "tactical":
                case "pitwall":
                case "tactical_pitwall":
                    parsed = BroadcastScheme.Tactical_PitWall;
                    return true;
                default:
                    return false;
            }
        }

        private void EnsureSchemeProfilesInitialized()
        {
            BroadcastSchemeProfile[] defaults = CreateDefaultSchemeProfiles();
            if (schemeProfiles == null || schemeProfiles.Length != defaults.Length)
            {
                schemeProfiles = defaults;
                return;
            }

            for (int i = 0; i < defaults.Length; i++)
            {
                if (schemeProfiles[i] == null)
                {
                    schemeProfiles[i] = defaults[i];
                    continue;
                }

                if (schemeProfiles[i].shotWeights == null || schemeProfiles[i].shotWeights.Length != ShotCount)
                {
                    schemeProfiles[i].shotWeights = defaults[i].shotWeights;
                }

                if (string.IsNullOrEmpty(schemeProfiles[i].displayName))
                {
                    schemeProfiles[i].displayName = defaults[i].displayName;
                }

                if (string.IsNullOrEmpty(schemeProfiles[i].shortHudLabel))
                {
                    schemeProfiles[i].shortHudLabel = defaults[i].shortHudLabel;
                }

                if (schemeProfiles[i].minHold < 0.5f)
                {
                    schemeProfiles[i].minHold = defaults[i].minHold;
                }

                if (schemeProfiles[i].maxHold < schemeProfiles[i].minHold)
                {
                    schemeProfiles[i].maxHold = Mathf.Max(schemeProfiles[i].minHold + 0.5f, defaults[i].maxHold);
                }

                if (schemeProfiles[i].verticalSafeFovMultiplier < 0.5f || schemeProfiles[i].verticalSafeFovMultiplier > 1.0f)
                {
                    schemeProfiles[i].verticalSafeFovMultiplier = defaults[i].verticalSafeFovMultiplier;
                }
            }
        }

        private BroadcastSchemeProfile GetActiveSchemeProfile()
        {
            EnsureSchemeProfilesInitialized();
            for (int i = 0; i < schemeProfiles.Length; i++)
            {
                if (schemeProfiles[i] != null && schemeProfiles[i].scheme == activeScheme)
                {
                    return schemeProfiles[i];
                }
            }

            int idx = Mathf.Clamp((int)activeScheme, 0, schemeProfiles.Length - 1);
            return schemeProfiles[idx];
        }

        private void ApplySchemeRuntimeSideEffects(BroadcastScheme scheme, bool triggerImmediateCut)
        {
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            _hudHiddenByUser = profile.autoHideHud;

            if (profile.shakeMultiplier <= 0.0001f)
            {
                _shakeRemaining = 0f;
            }

            if (triggerImmediateCut && _stationsBuilt && !_isImmersiveXrActive && _activeMode != CameraMode.FreeOrbit)
            {
                float currentWeight = GetSchemeShotWeight(profile, _activeMode);
                if (currentWeight <= 0f || autoTvEnabled)
                {
                    HardCutToStation(SelectWeightedRandomStation(excludeCurrent: false, enforceCategoryContrast: false));
                }
                else
                {
                    _currentShotTargetHold = UnityEngine.Random.Range(profile.minHold, profile.maxHold);
                }
            }

            Debug.Log(
                $"[NascarBroadcastDirector] Broadcast Scheme -> {scheme} " +
                $"(hold={profile.minHold:F1}s-{profile.maxHold:F1}s, shake={profile.shakeMultiplier:F2}x, " +
                $"autoHideHud={profile.autoHideHud}, verticalSafe={IsVerticalSafeFramingActive}).");
        }

        private void ApplyWebGLSchemeUrlQueryOverride()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            string url = Application.absoluteURL;
            if (string.IsNullOrEmpty(url)) return;

            string schemeParam = ExtractUrlQueryParameter(url, "scheme");
            if (TryParseBroadcastScheme(schemeParam, out BroadcastScheme parsed))
            {
                activeScheme = parsed;
                Debug.Log($"[NascarBroadcastDirector] WebGL URL query ?scheme={schemeParam} -> BroadcastScheme.{activeScheme}.");
            }

            string verticalParam = ExtractUrlQueryParameter(url, "vertical");
            if (!string.IsNullOrEmpty(verticalParam))
            {
                bool enableVert = verticalParam == "1" || string.Equals(verticalParam, "true", StringComparison.OrdinalIgnoreCase);
                bool disableVert = verticalParam == "0" || string.Equals(verticalParam, "false", StringComparison.OrdinalIgnoreCase);
                if (enableVert || disableVert)
                {
                    verticalSafeFraming = enableVert;
                    BroadcastSchemeProfile profile = GetActiveSchemeProfile();
                    if (profile != null) profile.verticalSafeFraming = enableVert;
                }
            }
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private static string ExtractUrlQueryParameter(string url, string key)
        {
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key)) return string.Empty;

            int qIndex = url.IndexOf('?');
            if (qIndex < 0 || qIndex >= url.Length - 1) return string.Empty;

            string query = url.Substring(qIndex + 1);
            int hashIndex = query.IndexOf('#');
            if (hashIndex >= 0) query = query.Substring(0, hashIndex);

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

        private bool IsShotAllowedInCurrentRuntime(CameraMode mode)
        {
            if (!_isImmersiveXrActive) return true;

            // XR Safety Guard: strictly exclude Onboard, CableCam, and MegalodonHero motion in immersive XR
            switch (mode)
            {
                case CameraMode.RoofCam:
                case CameraMode.RearBumperTailgate:
                case CameraMode.SplitterNoseCam:
                case CameraMode.BackstretchCableCam:
                case CameraMode.MegalodonHero:
                    return false;
                default:
                    return false;
            }
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Immersive HMD Detection & Runtime 2D <-> XR Transition
        // ──────────────────────────────────────────────────────────────────────────

        private bool DetectImmersiveXrState(out Transform rigRoot, out Transform eyeTransform)
        {
            rigRoot = null;
            eyeTransform = null;

            bool hmdActive = XRSettings.isDeviceActive || IsWebXrImmersiveActive() || IsOvrCameraRigActive();

#if UNITY_EDITOR
            if (editorSimulateImmersiveXr)
            {
                hmdActive = true;
            }
#endif

            if (!hmdActive)
            {
                return false;
            }

            ResolveXrRigAndEye(out rigRoot, out eyeTransform);
            return true;
        }

        private static void EnsureXrReflectionInitialized()
        {
            if (_xrReflectionInitialized) return;
            _xrReflectionInitialized = true;

            Type webXrType = Type.GetType("WebXR.WebXRManager, WebXR")
                ?? Type.GetType("WebXR.WebXRManager, Assembly-CSharp");
            if (webXrType != null)
            {
                _webXrInstanceProp = webXrType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                _webXrStateProp = webXrType.GetProperty("XRState", BindingFlags.Public | BindingFlags.Instance);
            }

            _ovrCameraRigType = Type.GetType("OVRCameraRig, Oculus.VR")
                ?? Type.GetType("OVRCameraRig, Meta.XR.Core")
                ?? Type.GetType("OVRCameraRig, Assembly-CSharp");
        }

        private static bool IsWebXrImmersiveActive()
        {
            EnsureXrReflectionInitialized();
            if (_webXrInstanceProp == null || _webXrStateProp == null) return false;

            object instance = _webXrInstanceProp.GetValue(null);
            if (instance == null) return false;

            object stateVal = _webXrStateProp.GetValue(instance);
            return stateVal != null && !string.Equals(stateVal.ToString(), "NORMAL", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOvrCameraRigActive()
        {
            EnsureXrReflectionInitialized();
            if (_ovrCameraRigType != null)
            {
                UnityEngine.Object rigObj = FindAnyObjectByType(_ovrCameraRigType);
                if (rigObj is UnityEngine.Behaviour b && b.isActiveAndEnabled)
                {
                    return true;
                }
            }

            GameObject questRoot = GameObject.Find("[Local_XR_Environment]");
            if (questRoot != null && questRoot.activeInHierarchy)
            {
                Transform centerEye = FindDeepChildByName(questRoot.transform, "CenterEyeAnchor");
                if (centerEye != null && centerEye.gameObject.activeInHierarchy)
                {
                    return true;
                }
            }

            return false;
        }

        private void ResolveXrRigAndEye(out Transform rigRoot, out Transform eyeTransform)
        {
            rigRoot = explicitXrRigRoot;
            eyeTransform = explicitXrEyeAnchor;

            // 1. Prefer Quest [Local_XR_Environment] container when present (Inverse Snap Architecture root)
            if (rigRoot == null)
            {
                GameObject questEnv = GameObject.Find("[Local_XR_Environment]") ?? GameObject.Find("Local_XR_Environment");
                if (questEnv != null && questEnv.activeInHierarchy)
                {
                    rigRoot = questEnv.transform;
                }
            }

            // 2. Resolve HMD Eye Anchor (Quest CenterEyeAnchor preferred, else active stereo/target camera)
            if (eyeTransform == null && rigRoot != null)
            {
                eyeTransform = FindDeepChildByName(rigRoot, "CenterEyeAnchor");
            }
            if (eyeTransform == null)
            {
                GameObject centerEyeGo = GameObject.Find("CenterEyeAnchor");
                if (centerEyeGo != null && centerEyeGo.activeInHierarchy)
                {
                    eyeTransform = centerEyeGo.transform;
                }
            }
            if (eyeTransform == null && targetCamera != null)
            {
                eyeTransform = targetCamera.transform;
            }

            // 3. Resolve WebXR / OpenXR / OVR rig root walking up from eyeTransform if not yet resolved
            if (rigRoot == null && eyeTransform != null)
            {
                Transform current = eyeTransform.parent;
                Transform highestRigCandidate = null;
                while (current != null)
                {
                    string n = current.name;
                    if (n.IndexOf("Local_XR_Environment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("OVRCameraRig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("WebXRCameraSet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("XR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("OVR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("CameraRig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Origin", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        highestRigCandidate = current;
                    }
                    current = current.parent;
                }

                rigRoot = highestRigCandidate != null ? highestRigCandidate : eyeTransform.parent;
            }
        }

        private void HandleXrModeTransition(bool wasXr, bool nowXr)
        {
            _shakeRemaining = 0f;
            CancelComfortFade();

            if (nowXr)
            {
                // Entering immersive XR: restore default camera FOV/nearClip so we NEVER alter stereo projection
                RestoreCameraProjectionDefaults();
                _hasSnappedInitialXrPerch = false;
                _activeXrPerch = MapCameraModeToXrPerch(_activeMode);
                _xrPerchHoldElapsed = 0f;
                _xrPerchPassDetected = false;
                _xrHasPrevSignedAlongPerch = false;
                Debug.Log(
                    $"[NascarBroadcastDirector] Switched to IMMERSIVE XR COMFORT MODE " +
                    $"(rigRoot='{(_resolvedXrRigRoot != null ? _resolvedXrRigRoot.name : "none")}', " +
                    $"eye='{(_resolvedXrEyeAnchor != null ? _resolvedXrEyeAnchor.name : "none")}', perch={_activeXrPerch}).");
            }
            else
            {
                // Returning to 2D browser/desktop mode: map current perch back to a 2D NASCAR station
                _activeMode = MapXrPerchToCameraMode(_activeXrPerch);
                HardCutToStation(_activeMode);
                Debug.Log($"[NascarBroadcastDirector] Switched to 2D BROADCAST MODE (station={_activeMode}).");
            }

            RefreshHudVisibilityAndState(force: true);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Immersive XR Stationary Perch Director & Inverse Snap Architecture
        // ──────────────────────────────────────────────────────────────────────────

        private void StepImmersiveXrBroadcast(BroadcastPhase phase, float dt)
        {
            // Advance 120ms comfort blink fade if an XR perch snap is in flight
            if (_xrFadeActive)
            {
                StepXrComfortFade(dt);
                return;
            }

            if (phase == BroadcastPhase.Finished)
            {
                // Stationary celebratory perch at Start/Finish (NEVER continuous podium orbit in XR!)
                if (autoTvEnabled && (!_hasSnappedInitialXrPerch || _activeXrPerch != XrSpectatorPerch.StartFinishWallPerch))
                {
                    RequestXrPerchSnap(XrSpectatorPerch.StartFinishWallPerch, useComfortFade: _hasSnappedInitialXrPerch);
                }
                return;
            }

            // Initial snap upon entering InProgress in XR
            if (!_hasSnappedInitialXrPerch)
            {
                XrSpectatorPerch openingPerch = autoTvEnabled
                    ? (_leadCar != null && _leadCar.Speed > 0.25f ? SelectBestLeadAheadXrPerch(excludeCurrent: false) : XrSpectatorPerch.StartFinishWallPerch)
                    : _activeXrPerch;
                ExecuteInstantXrPerchSnap(openingPerch);
                return;
            }

            _xrPerchHoldElapsed += dt;

            // Keep stationary perch completely motionless until next 6-8s Auto TV snap-cut
            if (!autoTvEnabled) return;

            int idx = (int)_activeXrPerch;
            if (idx < 0 || idx >= _xrPerches.Length) return;
            SpectatorPerchData currentPerch = _xrPerches[idx];

            if (_leadCar != null && _leadCar.Speed > 0.12f)
            {
                Vector3 toCar = _leadCar.Transform.position - currentPerch.EyeWorldPosition;
                toCar.y = 0f;
                float signedAlong = Vector3.Dot(toCar, currentPerch.Tangent);

                if (_xrHasPrevSignedAlongPerch && _xrPrevSignedAlongPerch <= 0.15f && signedAlong > 0.15f && toCar.magnitude < 2.5f)
                {
                    _xrPerchPassDetected = true;
                }
                _xrPrevSignedAlongPerch = signedAlong;
                _xrHasPrevSignedAlongPerch = true;
            }

            bool readyAfterMinHold = _xrPerchPassDetected && _xrPerchHoldElapsed >= xrPerchMinHoldSeconds;
            bool hitMaxHold = _xrPerchHoldElapsed >= xrPerchMaxHoldSeconds;

            if (readyAfterMinHold || hitMaxHold)
            {
                XrSpectatorPerch nextPerch = SelectBestLeadAheadXrPerch(excludeCurrent: true);
                RequestXrPerchSnap(nextPerch, useComfortFade: true);
            }
        }

        private void RequestXrPerchSnap(XrSpectatorPerch targetPerch, bool useComfortFade)
        {
            bool hasFadeUi = xrComfortFadeCanvas != null && xrComfortFadeGroup != null && xrComfortFadeDurationSeconds > 0.01f;
            if (!useComfortFade || !hasFadeUi)
            {
                ExecuteInstantXrPerchSnap(targetPerch);
                return;
            }

            _xrFadeActive = true;
            _xrFadeSnapExecuted = false;
            _xrFadeElapsed = 0f;
            _xrFadeTargetPerch = targetPerch;
        }

        private void StepXrComfortFade(float dt)
        {
            float totalDuration = Mathf.Max(0.02f, xrComfortFadeDurationSeconds);
            float halfDuration = totalDuration * 0.5f;
            _xrFadeElapsed += dt;

            if (_xrFadeElapsed < halfDuration)
            {
                // First 60ms: fade smoothly to black
                float t = Mathf.Clamp01(_xrFadeElapsed / halfDuration);
                SetComfortFadeAlpha(t);
                return;
            }

            if (!_xrFadeSnapExecuted)
            {
                // Peak black (60ms): instant inverse-snap rig to new stationary trackside perch
                _xrFadeSnapExecuted = true;
                SetComfortFadeAlpha(1f);
                ExecuteInstantXrPerchSnap(_xrFadeTargetPerch);
            }

            // Second 60ms: fade smoothly back from black
            float outT = Mathf.Clamp01((_xrFadeElapsed - halfDuration) / halfDuration);
            SetComfortFadeAlpha(1f - outT);

            if (_xrFadeElapsed >= totalDuration)
            {
                _xrFadeActive = false;
                _xrFadeSnapExecuted = false;
                SetComfortFadeAlpha(0f);
            }
        }

        private void CancelComfortFade()
        {
            if (_xrFadeActive)
            {
                _xrFadeActive = false;
                _xrFadeSnapExecuted = false;
            }
            SetComfortFadeAlpha(0f);
        }

        private void SetComfortFadeAlpha(float alpha)
        {
            float clamped = Mathf.Clamp01(alpha);
            if (xrComfortFadeGroup != null)
            {
                xrComfortFadeGroup.alpha = clamped;
            }
            if (xrComfortFadeCanvas != null)
            {
                bool needCanvas = clamped > 0.001f;
                if (xrComfortFadeCanvas.enabled != needCanvas)
                {
                    xrComfortFadeCanvas.enabled = needCanvas;
                }
            }
        }

        /// <summary>
        /// Applies the Quest / WebXR Inverse Snap Architecture:
        /// Computes a pure Y-axis yaw and world-space translation on [Local_XR_Environment] / rigRoot
        /// (relative to RaceTrackShell at (0,0,0)) so CenterEyeAnchor lands at the exact trackside
        /// Spectator Perch vantage point facing the racing line without ever modifying HMD local rotation,
        /// FOV, or networked RaceTrackShell transforms.
        /// </summary>
        private void ExecuteInstantXrPerchSnap(XrSpectatorPerch perch)
        {
            int idx = (int)perch;
            if (idx < 0 || idx >= _xrPerches.Length) return;

            SpectatorPerchData data = _xrPerches[idx];
            _activeXrPerch = perch;
            _activeMode = MapXrPerchToCameraMode(perch);
            _hasSnappedInitialXrPerch = true;
            _xrPerchHoldElapsed = 0f;
            _xrPerchPassDetected = false;
            _xrHasPrevSignedAlongPerch = false;

            Transform rigRoot = _resolvedXrRigRoot;
            Transform eyeTransform = _resolvedXrEyeAnchor;

            Vector3 desiredLookXZ = data.LookDirectionXZ;
            desiredLookXZ.y = 0f;
            if (desiredLookXZ.sqrMagnitude < 0.0001f) desiredLookXZ = Vector3.forward;
            desiredLookXZ.Normalize();
            float desiredWorldYawDeg = Mathf.Atan2(desiredLookXZ.x, desiredLookXZ.z) * Mathf.Rad2Deg;

            if (rigRoot != null && eyeTransform != null && rigRoot != eyeTransform)
            {
                // Inverse world offset + pure Y-axis yaw snap on [Local_XR_Environment] / XR rig root
                // NEVER touches eyeTransform.localPosition, eyeTransform.localRotation, or RaceTrackShell.
                Vector3 eyeLocalPos = rigRoot.InverseTransformPoint(eyeTransform.position);
                Vector3 eyeLocalFwd = rigRoot.InverseTransformDirection(eyeTransform.forward);
                eyeLocalFwd.y = 0f;
                if (eyeLocalFwd.sqrMagnitude < 0.0001f) eyeLocalFwd = Vector3.forward;
                eyeLocalFwd.Normalize();

                float eyeLocalYawDeg = Mathf.Atan2(eyeLocalFwd.x, eyeLocalFwd.z) * Mathf.Rad2Deg;
                float targetRigYawDeg = desiredWorldYawDeg - eyeLocalYawDeg;

                // Pure horizontal yaw only (0 pitch, 0 roll) to guarantee zero VR horizon tilt
                Quaternion targetRigRot = Quaternion.Euler(0f, targetRigYawDeg, 0f);
                Vector3 scaledEyeLocal = Vector3.Scale(rigRoot.lossyScale, eyeLocalPos);
                Vector3 targetRigPos = data.EyeWorldPosition - (targetRigRot * scaledEyeLocal);

                rigRoot.SetPositionAndRotation(targetRigPos, targetRigRot);
            }
            else if (rigRoot != null)
            {
                Quaternion targetRigRot = Quaternion.Euler(0f, desiredWorldYawDeg, 0f);
                rigRoot.SetPositionAndRotation(data.EyeWorldPosition, targetRigRot);
            }
            else if (editorSimulateImmersiveXr && targetCamera != null)
            {
                // Editor-only simulation fallback when no XR rig root exists in scene:
                // snaps position + horizontal yaw once on perch switch (still locks out FOV, dolly, shake, continuous rotation).
                Quaternion targetYawRot = Quaternion.Euler(0f, desiredWorldYawDeg, 0f);
                targetCamera.transform.SetPositionAndRotation(data.EyeWorldPosition, targetYawRot);
            }

            PositionXrSpatialPanelForPerch(data);
        }

        private void PositionXrSpatialPanelForPerch(SpectatorPerchData perch)
        {
            if (xrSpatialHudCanvas == null) return;

            Vector3 fwdXZ = perch.LookDirectionXZ;
            fwdXZ.y = 0f;
            if (fwdXZ.sqrMagnitude < 0.0001f) fwdXZ = Vector3.forward;
            fwdXZ.Normalize();

            Vector3 panelPos = perch.EyeWorldPosition
                + (fwdXZ * xrSpatialPanelDistanceMeters)
                + (Vector3.up * xrSpatialPanelVerticalOffsetMeters);
            panelPos.y = Mathf.Max(_trackFloorY + 0.18f, panelPos.y);

            // Face the spectator cleanly, tilted slightly upward like a broadcast console
            Quaternion panelRot = Quaternion.LookRotation(fwdXZ, Vector3.up) * Quaternion.Euler(xrSpatialPanelUpwardTiltDegrees, 0f, 0f);
            xrSpatialHudCanvas.transform.SetPositionAndRotation(panelPos, panelRot);
        }

        private XrSpectatorPerch SelectBestLeadAheadXrPerch(bool excludeCurrent)
        {
            if (_leadCar == null || _outerPerimeter <= 0.01f)
            {
                int nextIdx = ((int)_activeXrPerch + 1) % _xrPerches.Length;
                return (XrSpectatorPerch)nextIdx;
            }

            float targetMid = Mathf.Max(1.8f, _outerPerimeter * 0.25f);
            XrSpectatorPerch best = XrSpectatorPerch.StartFinishWallPerch;
            float bestErr = float.MaxValue;

            for (int i = 0; i < _xrPerches.Length; i++)
            {
                XrSpectatorPerch candidate = _xrPerches[i].Perch;
                if (excludeCurrent && candidate == _activeXrPerch) continue;

                float aheadDist = ComputeForwardArcDistance(_leadCar.TrackArcS, _xrPerches[i].TrackArcS);
                float err = Mathf.Abs(aheadDist - targetMid);
                if (err < bestErr)
                {
                    bestErr = err;
                    best = candidate;
                }
            }

            return best;
        }

        private static XrSpectatorPerch MapCameraModeToXrPerch(CameraMode mode)
        {
            switch (mode)
            {
                case CameraMode.StartFinishSniper:
                case CameraMode.MegalodonHero:
                    return XrSpectatorPerch.StartFinishWallPerch;
                case CameraMode.ApexBlimpCrane:
                case CameraMode.SaferWallRailDolly:
                case CameraMode.RoofCam:
                    return XrSpectatorPerch.TurnApexTowerPerch;
                case CameraMode.ApronGopherCam:
                case CameraMode.InfieldCornerPan:
                case CameraMode.SideBySideBattleZoom:
                    return XrSpectatorPerch.InfieldApronLowPerch;
                case CameraMode.FenceWhipFlyBy:
                case CameraMode.BackstretchCableCam:
                case CameraMode.RearBumperTailgate:
                case CameraMode.SplitterNoseCam:
                case CameraMode.FreeOrbit:
                default:
                    return XrSpectatorPerch.BackstretchBarrierPerch;
            }
        }

        private static CameraMode MapXrPerchToCameraMode(XrSpectatorPerch perch)
        {
            switch (perch)
            {
                case XrSpectatorPerch.StartFinishWallPerch:
                    return CameraMode.StartFinishSniper;
                case XrSpectatorPerch.TurnApexTowerPerch:
                    return CameraMode.ApexBlimpCrane;
                case XrSpectatorPerch.InfieldApronLowPerch:
                    return CameraMode.ApronGopherCam;
                case XrSpectatorPerch.BackstretchBarrierPerch:
                default:
                    return CameraMode.FenceWhipFlyBy;
            }
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Phase Transitions & Weighted-Random + Event-Driven 2D Director Brain
        // ──────────────────────────────────────────────────────────────────────────

        private void HandlePhaseChanged(BroadcastPhase previous, BroadcastPhase next)
        {
            if (next == BroadcastPhase.PreRaceDefer)
            {
                ReleaseCameraControl();
                CancelComfortFade();
                _finishedElapsed = 0f;
                _hasSnappedInitialXrPerch = false;
                return;
            }

            if (next == BroadcastPhase.PromoPreBeat)
            {
                _finishedElapsed = 0f;
                if (_stationsBuilt && !_isImmersiveXrActive)
                {
                    HardCutToStation(CameraMode.MegalodonHero);
                }
                return;
            }

            if (next == BroadcastPhase.InProgress)
            {
                _finishedElapsed = 0f;
                _hasSnappedInitialXrPerch = false;
                _recentShots.Clear();
                if (_stationsBuilt && !_isImmersiveXrActive)
                {
                    CameraMode opening;
                    if (!autoTvEnabled)
                    {
                        opening = _activeMode;
                    }
                    else if (activeScheme == BroadcastScheme.Promo_Shorts_Reel && _leadCar != null && _leadCar.Speed < 0.25f)
                    {
                        // Promo Shorts opening hero beat before green-flag speed picks up
                        opening = CameraMode.MegalodonHero;
                    }
                    else if (_leadCar != null && _leadCar.Speed > 0.25f)
                    {
                        opening = SelectWeightedRandomStation(excludeCurrent: false, enforceCategoryContrast: false);
                    }
                    else
                    {
                        BroadcastSchemeProfile profile = GetActiveSchemeProfile();
                        opening = GetSchemeShotWeight(profile, CameraMode.StartFinishSniper) > 0f
                            ? CameraMode.StartFinishSniper
                            : SelectWeightedRandomStation(excludeCurrent: false, enforceCategoryContrast: false);
                    }

                    HardCutToStation(opening);
                }
            }
            else if (next == BroadcastPhase.Finished)
            {
                _finishedElapsed = 0f;
                _podiumOrbitAngleDeg = 0f;
                if (_stationsBuilt && autoTvEnabled)
                {
                    if (_isImmersiveXrActive)
                    {
                        RequestXrPerchSnap(XrSpectatorPerch.StartFinishWallPerch, useComfortFade: _hasSnappedInitialXrPerch);
                    }
                    else if (activeScheme == BroadcastScheme.Promo_Shorts_Reel)
                    {
                        HardCutToStation(CameraMode.MegalodonHero);
                    }
                    else
                    {
                        HardCutToStation(CameraMode.StartFinishSniper);
                    }
                }
            }
        }

        private void StepPromoPreBeatBroadcast2D(float dt)
        {
            if (_activeMode != CameraMode.MegalodonHero)
            {
                HardCutToStation(CameraMode.MegalodonHero);
            }
            ApplyActiveStationCamera2D(dt);
        }

        private void StepInProgressBroadcast2D(float dt)
        {
            _shotElapsed += dt;

            if (autoTvEnabled && _activeMode != CameraMode.FreeOrbit)
            {
                EvaluateAutoTvSwitch2D(dt);
            }

            if (_activeMode == CameraMode.FreeOrbit)
            {
                ApplyFreeOrbitCamera2D(dt);
            }
            else
            {
                ApplyActiveStationCamera2D(dt);
            }
        }

        private void StepFinishedBroadcast2D(float dt)
        {
            _finishedElapsed += dt;

            if (!autoTvEnabled)
            {
                if (_activeMode == CameraMode.FreeOrbit)
                {
                    ApplyFreeOrbitCamera2D(dt);
                }
                else
                {
                    ApplyActiveStationCamera2D(dt);
                }
                return;
            }

            // Promo_Shorts_Reel uses MegalodonHero close gimbal orbit around the winning car throughout IsFinished
            if (activeScheme == BroadcastScheme.Promo_Shorts_Reel)
            {
                if (_activeMode != CameraMode.MegalodonHero)
                {
                    HardCutToStation(CameraMode.MegalodonHero);
                }
                ApplyActiveStationCamera2D(dt);
                return;
            }

            if (_finishedElapsed < finishSniperHoldSeconds)
            {
                if (_activeMode != CameraMode.StartFinishSniper)
                {
                    HardCutToStation(CameraMode.StartFinishSniper);
                }
                ApplyActiveStationCamera2D(dt);
                return;
            }

            // Follow StartFinishSniper with a MegalodonHero close-up on the winning car (non-Tactical schemes)
            if (activeScheme != BroadcastScheme.Tactical_PitWall
                && _leadCar != null
                && _finishedElapsed < (finishSniperHoldSeconds + finishHeroBeatSeconds))
            {
                if (_activeMode != CameraMode.MegalodonHero)
                {
                    HardCutToStation(CameraMode.MegalodonHero);
                }
                ApplyActiveStationCamera2D(dt);
                return;
            }

            ApplyPostRacePodiumOrbit2D(dt);
        }

        private void EvaluateAutoTvSwitch2D(float dt)
        {
            int stationIdx = (int)_activeMode - 1;
            if (stationIdx < 0 || stationIdx >= _stations.Length)
            {
                HardCutToStation(SelectWeightedRandomStation(excludeCurrent: false, enforceCategoryContrast: false));
                return;
            }

            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            BroadcastStation current = _stations[stationIdx];

            // 1. Action Interrupts (strictly respects 1.2s minimum cut lock so cuts never strobe)
            if (_shotElapsed >= actionInterruptMinLockSeconds)
            {
                if (TryTriggerBattleActionInterrupt(profile))
                {
                    return;
                }
            }

            // 2. Trackside pass detection for static/rail trackside shots (not car-attached Onboard/Hero/BattleZoom/CableCam)
            bool usesTracksidePass = !IsCarAttachedOrDynamicTrackingShot(_activeMode);
            TrackedCar focusCar = GetCurrentTargetCar();
            if (usesTracksidePass && focusCar != null && focusCar.Speed > 0.12f)
            {
                Vector3 toCar = focusCar.Transform.position - current.BasePosition;
                toCar.y = 0f;
                float signedAlong = Vector3.Dot(toCar, current.Tangent);
                float horizontalDist = toCar.magnitude;

                if (_hasPrevSignedAlongStation)
                {
                    if (_prevSignedAlongStation <= 0.10f && signedAlong > 0.10f && horizontalDist < 2.2f)
                    {
                        _stationPassDetected = true;
                    }
                }
                _prevSignedAlongStation = signedAlong;
                _hasPrevSignedAlongStation = true;

                if (!_stationPassDetected && _shotElapsed >= profile.minHold * 0.65f)
                {
                    float aheadDist = ComputeForwardArcDistance(focusCar.TrackArcS, current.TrackArcS);
                    if (aheadDist > _outerPerimeter * 0.65f && horizontalDist > 0.45f)
                    {
                        _stationPassDetected = true;
                    }
                }
            }

            if (_stationPassDetected)
            {
                _postPassTimer += dt;
            }

            bool readyAfterPass = usesTracksidePass
                && _stationPassDetected
                && _postPassTimer >= postPassCutDelaySeconds
                && _shotElapsed >= profile.minHold;

            bool hitRandomizedHold = _shotElapsed >= _currentShotTargetHold;

            if (readyAfterPass || hitRandomizedHold)
            {
                CameraMode nextStation = SelectWeightedRandomStation(excludeCurrent: true, enforceCategoryContrast: true);
                HardCutToStation(nextStation);
            }
        }

        private bool TryTriggerBattleActionInterrupt(BroadcastSchemeProfile profile)
        {
            if (_isImmersiveXrActive || _activeCarCount < 2) return false;

            if (!FindClosestCarPair(out TrackedCar _, out TrackedCar _, out float pairDist))
            {
                return false;
            }

            // Re-arm battle interrupt roll once cars separate past hysteresis margin
            if (pairDist > battleInterruptDistanceMeters + 0.20f)
            {
                _battleInterruptRolledForCurrentShot = false;
                return false;
            }

            if (pairDist > battleInterruptDistanceMeters) return false;
            if (_activeMode == CameraMode.SideBySideBattleZoom || _activeMode == CameraMode.RearBumperTailgate) return false;
            if (_battleInterruptRolledForCurrentShot) return false;

            _battleInterruptRolledForCurrentShot = true;

            bool allowBattleZoom = GetSchemeShotWeight(profile, CameraMode.SideBySideBattleZoom) > 0f;
            bool allowRearBumper = GetSchemeShotWeight(profile, CameraMode.RearBumperTailgate) > 0f;
            if (!allowBattleZoom && !allowRearBumper)
            {
                // Respect Tactical_PitWall exclusivity (neither battle shot is in scheme)
                return false;
            }

            if (UnityEngine.Random.value >= battleInterruptChance)
            {
                return false;
            }

            CameraMode chosen;
            if (allowBattleZoom && allowRearBumper)
            {
                bool currentIsOnboard = GetShotCategory(_activeMode) == ShotCategory.Onboard;
                bool chaserRightBehind = HasChasingCarBehindLead(rearBumperChaserBoostRadiusMeters, out _);
                if (currentIsOnboard)
                {
                    // Maintain Category Contrast: never pick two Onboard cuts back-to-back
                    chosen = CameraMode.SideBySideBattleZoom;
                }
                else
                {
                    chosen = (chaserRightBehind && UnityEngine.Random.value < 0.55f)
                        ? CameraMode.RearBumperTailgate
                        : CameraMode.SideBySideBattleZoom;
                }
            }
            else
            {
                chosen = allowBattleZoom ? CameraMode.SideBySideBattleZoom : CameraMode.RearBumperTailgate;
            }

            HardCutToStation(chosen);
            return true;
        }

        private CameraMode SelectWeightedRandomStation(bool excludeCurrent, bool enforceCategoryContrast)
        {
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();

            // Count how many shots have non-zero weight in this scheme so 3-shot schemes (Tactical_PitWall) never deadlock
            int eligibleSchemeShotCount = 0;
            for (int i = 0; i < ShotCount; i++)
            {
                if (GetSchemeShotWeight(profile, (CameraMode)(i + 1)) > 0f)
                {
                    eligibleSchemeShotCount++;
                }
            }

            bool applyRecentQueueExclusion = eligibleSchemeShotCount > 3;

            // Pass 1: Strict (_recentShots exclusion + Category Contrast)
            if (TryRollWeightedCandidate(profile, excludeCurrent, applyRecentQueueExclusion, enforceCategoryContrast, out CameraMode chosen))
            {
                return chosen;
            }

            // Pass 2: Relax Category Contrast while preserving recent-shot exclusion
            if (enforceCategoryContrast
                && TryRollWeightedCandidate(profile, excludeCurrent, applyRecentQueueExclusion, enforceCategoryContrast: false, out chosen))
            {
                return chosen;
            }

            // Pass 3: Relax recent-shot queue to only exclude current active mode (used by 3-shot Tactical_PitWall)
            if (TryRollWeightedCandidate(profile, excludeCurrent: true, excludeRecentQueue: false, enforceCategoryContrast: false, out chosen))
            {
                return chosen;
            }

            // Final fallback: any weighted shot in scheme
            if (TryRollWeightedCandidate(profile, excludeCurrent: false, excludeRecentQueue: false, enforceCategoryContrast: false, out chosen))
            {
                return chosen;
            }

            return CameraMode.ApexBlimpCrane;
        }

        private bool TryRollWeightedCandidate(
            BroadcastSchemeProfile profile,
            bool excludeCurrent,
            bool excludeRecentQueue,
            bool enforceCategoryContrast,
            out CameraMode chosen)
        {
            chosen = CameraMode.ApexBlimpCrane;
            float totalWeight = 0f;

            ShotCategory currentCat = GetShotCategory(_activeMode);
            bool currentIsIntenseCloseOrOnboard =
                currentCat == ShotCategory.Onboard
                || currentCat == ShotCategory.HeroClose
                || _activeMode == CameraMode.ApronGopherCam;

            for (int i = 0; i < ShotCount; i++)
            {
                _candidateWeightsBuffer[i] = 0f;
                CameraMode candidate = _stations[i].Mode;

                float schemeWeight = GetSchemeShotWeight(profile, candidate);
                if (schemeWeight <= 0f) continue;

                if (excludeCurrent && candidate == _activeMode) continue;
                if (excludeRecentQueue && IsInRecentShots((int)candidate)) continue;

                if (enforceCategoryContrast)
                {
                    ShotCategory candCat = _stations[i].Category;

                    // Rule 1: Never pick two Onboard or two ultra-low (ApronGopherCam) cuts back-to-back
                    if (currentCat == ShotCategory.Onboard && candCat == ShotCategory.Onboard) continue;
                    if (_activeMode == CameraMode.ApronGopherCam && candidate == CameraMode.ApronGopherCam) continue;

                    // Rule 2: Follow an intense close/onboard cut with an Elevated or TrackingPan shot
                    if (currentIsIntenseCloseOrOnboard
                        && candCat != ShotCategory.Elevated
                        && candCat != ShotCategory.TrackingPan)
                    {
                        continue;
                    }
                }

                float readiness = ComputeShotReadinessScore(_stations[i]);
                if (readiness <= 0f) continue;

                float jitter = UnityEngine.Random.Range(0.75f, 1.25f);
                float finalWeight = schemeWeight * readiness * jitter;
                if (finalWeight <= 0f) continue;

                _candidateWeightsBuffer[i] = finalWeight;
                totalWeight += finalWeight;
            }

            if (totalWeight <= 0.0001f)
            {
                return false;
            }

            float roll = UnityEngine.Random.Range(0f, totalWeight);
            float accum = 0f;
            for (int i = 0; i < ShotCount; i++)
            {
                if (_candidateWeightsBuffer[i] <= 0f) continue;
                accum += _candidateWeightsBuffer[i];
                if (roll <= accum)
                {
                    chosen = _stations[i].Mode;
                    return true;
                }
            }

            for (int i = ShotCount - 1; i >= 0; i--)
            {
                if (_candidateWeightsBuffer[i] > 0f)
                {
                    chosen = _stations[i].Mode;
                    return true;
                }
            }

            return false;
        }

        private float ComputeShotReadinessScore(BroadcastStation station)
        {
            TrackedCar lead = _leadCar;

            switch (station.Mode)
            {
                case CameraMode.RoofCam:
                    return lead != null ? 1.20f : 0f;

                case CameraMode.RearBumperTailgate:
                {
                    if (lead == null) return 0f;
                    float score = 1.0f;
                    // Boost selection weight by 3x when a chasing car is within 0.85m behind lead car
                    if (HasChasingCarBehindLead(rearBumperChaserBoostRadiusMeters, out _))
                    {
                        score *= rearBumperChaserWeightMultiplier;
                    }
                    return score;
                }

                case CameraMode.SplitterNoseCam:
                {
                    if (lead == null) return 0f;
                    if (_chasingCars.Count > 0)
                    {
                        if (FindClosestCarPair(out _, out _, out float closestPair) && closestPair <= 1.2f)
                        {
                            return 1.80f;
                        }
                        return 1.35f;
                    }
                    return 0.80f;
                }

                case CameraMode.SideBySideBattleZoom:
                {
                    if (_activeCarCount >= 2 && FindClosestCarPair(out _, out _, out float pairDist))
                    {
                        if (pairDist <= 0.85f) return 2.10f;
                        if (pairDist <= 1.50f) return 1.40f;
                        return 0.90f;
                    }
                    return lead != null ? 0.55f : 0.40f;
                }

                case CameraMode.MegalodonHero:
                {
                    if (lead == null) return 0f;
                    return (lead.Speed < 0.35f || activeScheme == BroadcastScheme.Promo_Shorts_Reel) ? 1.45f : 0.90f;
                }

                default:
                {
                    if (lead == null || _outerPerimeter <= 0.01f) return 1.0f;

                    float targetMid = 0.5f * (leadAheadMinMeters + leadAheadMaxMeters);
                    float aheadDist = ComputeForwardArcDistance(lead.TrackArcS, station.TrackArcS);
                    float err = Mathf.Abs(aheadDist - targetMid);
                    float normErr = err / Mathf.Max(0.75f, _outerPerimeter * 0.25f);
                    float windowScore = Mathf.Exp(-normErr * normErr * 1.35f);

                    if (station.Category == ShotCategory.Elevated || station.Category == ShotCategory.TrackingPan)
                    {
                        // Elevated & TrackingPan cameras maintain strong readiness across the whole lap for category contrast
                        return Mathf.Lerp(0.70f, 1.85f, windowScore);
                    }

                    if (aheadDist >= leadAheadMinMeters && aheadDist <= leadAheadMaxMeters)
                    {
                        return Mathf.Lerp(1.25f, 2.0f, windowScore);
                    }

                    return Mathf.Lerp(0.25f, 1.05f, windowScore);
                }
            }
        }

        private float GetSchemeShotWeight(BroadcastSchemeProfile profile, CameraMode mode)
        {
            int idx = (int)mode - 1;
            if (profile == null || profile.shotWeights == null || idx < 0 || idx >= profile.shotWeights.Length)
            {
                return 0f;
            }
            return Mathf.Max(0f, profile.shotWeights[idx]);
        }

        private ShotCategory GetShotCategory(CameraMode mode)
        {
            int idx = (int)mode - 1;
            if (idx >= 0 && idx < _stations.Length && _stations[idx].Mode == mode)
            {
                return _stations[idx].Category;
            }

            switch (mode)
            {
                case CameraMode.ApexBlimpCrane:
                case CameraMode.BackstretchCableCam:
                    return ShotCategory.Elevated;
                case CameraMode.InfieldCornerPan:
                case CameraMode.SideBySideBattleZoom:
                    return ShotCategory.TrackingPan;
                case CameraMode.RoofCam:
                case CameraMode.RearBumperTailgate:
                case CameraMode.SplitterNoseCam:
                    return ShotCategory.Onboard;
                case CameraMode.MegalodonHero:
                    return ShotCategory.HeroClose;
                default:
                    return ShotCategory.BarrierFlyBy;
            }
        }

        private static bool IsCarAttachedOrDynamicTrackingShot(CameraMode mode)
        {
            switch (mode)
            {
                case CameraMode.RoofCam:
                case CameraMode.RearBumperTailgate:
                case CameraMode.SplitterNoseCam:
                case CameraMode.BackstretchCableCam:
                case CameraMode.SideBySideBattleZoom:
                case CameraMode.MegalodonHero:
                    return true;
                default:
                    return false;
            }
        }

        private bool IsInRecentShots(int modeIndex)
        {
            foreach (int recent in _recentShots)
            {
                if (recent == modeIndex) return true;
            }
            return false;
        }

        private void RecordRecentShot(int modeIndex)
        {
            if (modeIndex < 1 || modeIndex > ShotCount) return;
            _recentShots.Enqueue(modeIndex);
            while (_recentShots.Count > 3)
            {
                _recentShots.Dequeue();
            }
        }

        private void SelectTargetCarForCut(CameraMode mode)
        {
            if (mode == CameraMode.RearBumperTailgate)
            {
                _activeTargetCar = _leadCar;
                return;
            }

            if (mode == CameraMode.SplitterNoseCam)
            {
                if (_chasingCars.Count > 0)
                {
                    // Prefer closest chasing car behind P1 for intense bumper-to-bumper nose view
                    if (HasChasingCarBehindLead(2.5f, out TrackedCar closestChaser))
                    {
                        _activeTargetCar = closestChaser;
                    }
                    else
                    {
                        _activeTargetCar = _chasingCars[UnityEngine.Random.Range(0, _chasingCars.Count)];
                    }
                }
                else
                {
                    _activeTargetCar = _leadCar;
                }
                return;
            }

            // Standard cuts: 30% chance to highlight a chasing car when multiple cars are active so P1 isn't the only car shown
            if (_chasingCars.Count > 0 && UnityEngine.Random.value < chasingCarTargetChance)
            {
                _activeTargetCar = _chasingCars[UnityEngine.Random.Range(0, _chasingCars.Count)];
            }
            else
            {
                _activeTargetCar = _leadCar;
            }
        }

        private TrackedCar GetCurrentTargetCar()
        {
            if (_activeTargetCar != null
                && _activeTargetCar.Transform != null
                && _activeTargetCar.Transform.gameObject.activeInHierarchy
                && (_activeTargetCar.CarState == null || IsCarStateActive(_activeTargetCar.CarState)))
            {
                return _activeTargetCar;
            }
            return _leadCar;
        }

        private bool HasChasingCarBehindLead(float maxDistanceMeters, out TrackedCar closestChaser)
        {
            closestChaser = null;
            if (_leadCar == null || _leadCar.Transform == null) return false;

            Vector3 leadPos = _leadCar.Transform.position;
            Vector3 leadBack = -_leadCar.Transform.forward;
            leadBack.y = 0f;
            if (leadBack.sqrMagnitude < 0.0001f) leadBack = -Vector3.forward;
            leadBack.Normalize();

            float bestDistSq = maxDistanceMeters * maxDistanceMeters;

            for (int i = 0; i < _trackedCars.Count; i++)
            {
                TrackedCar c = _trackedCars[i];
                if (c == null || c == _leadCar || c.Transform == null || !c.Transform.gameObject.activeInHierarchy) continue;
                if (c.CarState != null && !IsCarStateActive(c.CarState)) continue;

                Vector3 delta = c.Transform.position - leadPos;
                float distSq = delta.sqrMagnitude;
                if (distSq > bestDistSq) continue;

                Vector3 flatDelta = new Vector3(delta.x, 0f, delta.z);
                if (Vector3.Dot(flatDelta, leadBack) > 0f)
                {
                    bestDistSq = distSq;
                    closestChaser = c;
                }
            }

            return closestChaser != null;
        }

        private void ResolveChasingCarAndCarAhead(out TrackedCar chaser, out TrackedCar carAhead)
        {
            chaser = GetCurrentTargetCar();
            carAhead = null;

            if (chaser == _leadCar && _chasingCars.Count > 0)
            {
                chaser = HasChasingCarBehindLead(3.0f, out TrackedCar rearChaser)
                    ? rearChaser
                    : _chasingCars[0];
            }

            if (chaser == null || chaser.Transform == null) return;

            Vector3 chaserPos = chaser.Transform.position;
            Vector3 chaserFwd = chaser.Transform.forward;
            chaserFwd.y = 0f;
            if (chaserFwd.sqrMagnitude < 0.0001f) chaserFwd = Vector3.forward;
            chaserFwd.Normalize();

            float bestDistSq = 9.0f; // 3.0m max look-ahead lock
            for (int i = 0; i < _trackedCars.Count; i++)
            {
                TrackedCar other = _trackedCars[i];
                if (other == null || other == chaser || other.Transform == null || !other.Transform.gameObject.activeInHierarchy) continue;
                if (other.CarState != null && !IsCarStateActive(other.CarState)) continue;

                Vector3 delta = other.Transform.position - chaserPos;
                float distSq = delta.sqrMagnitude;
                if (distSq < 0.001f || distSq > bestDistSq) continue;

                Vector3 flatDir = new Vector3(delta.x, 0f, delta.z).normalized;
                if (Vector3.Dot(flatDir, chaserFwd) > 0.35f)
                {
                    bestDistSq = distSq;
                    carAhead = other;
                }
            }
        }

        private bool FindClosestCarPair(out TrackedCar carA, out TrackedCar carB, out float minDistance)
        {
            carA = null;
            carB = null;
            minDistance = float.MaxValue;

            int count = _trackedCars.Count;
            if (count < 2) return false;

            float minDistSq = float.MaxValue;
            for (int i = 0; i < count; i++)
            {
                TrackedCar a = _trackedCars[i];
                if (a == null || a.Transform == null || !a.Transform.gameObject.activeInHierarchy) continue;
                if (a.CarState != null && !IsCarStateActive(a.CarState)) continue;

                for (int j = i + 1; j < count; j++)
                {
                    TrackedCar b = _trackedCars[j];
                    if (b == null || b.Transform == null || !b.Transform.gameObject.activeInHierarchy) continue;
                    if (b.CarState != null && !IsCarStateActive(b.CarState)) continue;

                    float distSq = (a.Transform.position - b.Transform.position).sqrMagnitude;
                    if (distSq < minDistSq)
                    {
                        minDistSq = distSq;
                        carA = a;
                        carB = b;
                    }
                }
            }

            if (carA != null && carB != null)
            {
                minDistance = Mathf.Sqrt(minDistSq);
                return true;
            }
            return false;
        }

        private void HardCutToStation(CameraMode mode)
        {
            if (_isImmersiveXrActive)
            {
                RequestXrPerchSnap(MapCameraModeToXrPerch(mode), useComfortFade: true);
                return;
            }

            if (mode == CameraMode.FreeOrbit)
            {
                _activeMode = CameraMode.FreeOrbit;
                return;
            }

            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            _activeMode = mode;
            RecordRecentShot((int)mode);
            SelectTargetCarForCut(mode);

            _shotElapsed = 0f;
            _currentShotTargetHold = UnityEngine.Random.Range(profile.minHold, profile.maxHold);
            _stationPassDetected = false;
            _postPassTimer = 0f;
            _hasPrevSignedAlongStation = false;
            _battleInterruptRolledForCurrentShot = false;
            _hasStationRot = false;
            _hasDynamicFov = false;
            _fenceWhipTriggered = false;
            _railDollyProgress = 0f;
            _railDollyLocked = false;
            _shakeRemaining = 0f;

            // Initialize dynamic shot state on hard cut
            if (mode == CameraMode.BackstretchCableCam)
            {
                int idx = (int)CameraMode.BackstretchCableCam - 1;
                BroadcastStation cableStation = _stations[idx];
                Vector3 railVec = cableStation.RailEnd - cableStation.RailStart;
                float railLen = Mathf.Max(0.01f, railVec.magnitude);
                TrackedCar target = GetCurrentTargetCar();
                if (target != null && target.Transform != null)
                {
                    float proj = Vector3.Dot(target.Transform.position - cableStation.RailStart, railVec / railLen);
                    _cableCamAlongDist = Mathf.Clamp(proj - 0.15f, 0f, railLen * 0.75f);
                }
                else
                {
                    _cableCamAlongDist = 0f;
                }
            }
            else if (mode == CameraMode.MegalodonHero)
            {
                TrackedCar target = GetCurrentTargetCar();
                if (target != null && target.Transform != null)
                {
                    // Start at dramatic front-3/4 angle relative to car heading
                    Vector3 fwd = target.Transform.forward;
                    float headingDeg = Mathf.Atan2(fwd.z, fwd.x) * Mathf.Rad2Deg;
                    _megalodonOrbitAngleDeg = (headingDeg + 35f) % 360f;
                }
                else
                {
                    _megalodonOrbitAngleDeg = 35f;
                }
            }
            else if (mode == CameraMode.SideBySideBattleZoom)
            {
                _currentDynamicFov = 0.5f * (sideBySideMinFov + sideBySideMaxFov);
                _hasDynamicFov = true;
            }
        }

        // ──────────────────────────────────────────────────────────────────────────
        // 2D Per-Station Camera Execution (Shots 1-12) & Proximity Shake
        // ──────────────────────────────────────────────────────────────────────────

        private void ApplyActiveStationCamera2D(float dt)
        {
            if (_isImmersiveXrActive) return;

            int idx = (int)_activeMode - 1;
            if (idx < 0 || idx >= _stations.Length) return;

            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            bool useVerticalSafe = IsVerticalSafeFramingActive;

            BroadcastStation station = _stations[idx];
            Vector3 camPos = station.BasePosition;
            Quaternion camRot;
            float desiredFov = station.FieldOfView;
            float desiredNearClip = (_activeMode == CameraMode.ApronGopherCam || station.Category == ShotCategory.Onboard || _activeMode == CameraMode.MegalodonHero)
                ? 0.01f
                : _defaultCameraNearClip;

            TrackedCar targetCar = GetCurrentTargetCar();
            bool allowPackBlend = !useVerticalSafe && (_activeMode == CameraMode.ApexBlimpCrane || _activeMode == CameraMode.InfieldCornerPan);
            Vector3 primaryFocus = GetPrimaryCarFocusPoint(blendPack: allowPackBlend);

            switch (_activeMode)
            {
                case CameraMode.ApexBlimpCrane:
                {
                    float carBlend = _activeCarCount > 0 ? (useVerticalSafe ? 0.85f : 0.42f) : 0f;
                    Vector3 apexFocus = Vector3.Lerp(station.AimTarget, primaryFocus, carBlend);
                    Vector3 dir = apexFocus - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = Vector3.down - station.OutwardNormal;
                    Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);

                    Vector3 euler = targetRot.eulerAngles;
                    float pitch = NormalizePitch(euler.x);
                    euler.x = Mathf.Clamp(pitch, 45f, 72f);
                    euler.z = 0f;
                    targetRot = Quaternion.Euler(euler);

                    camRot = DampRotation(targetRot, useVerticalSafe ? 7.5f : 4.5f, dt);
                    break;
                }

                case CameraMode.FenceWhipFlyBy:
                {
                    Vector3 upstreamTarget = station.AimTarget;
                    if (targetCar != null)
                    {
                        Vector3 carPos = targetCar.Transform.position + Vector3.up * 0.05f;
                        float distToLens = Vector3.Distance(carPos, camPos);
                        float along = Vector3.Dot(carPos - camPos, station.Tangent);

                        if (!_fenceWhipTriggered && (distToLens <= fenceWhipTriggerRadiusMeters || (along > 0.02f && distToLens < 0.9f)))
                        {
                            _fenceWhipTriggered = true;
                        }

                        float aimBlend = useVerticalSafe ? 0.94f : 0.72f;
                        Vector3 aimPoint = _fenceWhipTriggered
                            ? carPos
                            : Vector3.Lerp(upstreamTarget, carPos, aimBlend);

                        Vector3 dir = aimPoint - camPos;
                        if (dir.sqrMagnitude < 0.0001f) dir = -station.Tangent;
                        Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                        float sharpness = _fenceWhipTriggered ? 20f : (useVerticalSafe ? 11f : 7f);
                        camRot = DampRotation(targetRot, sharpness, dt);
                    }
                    else
                    {
                        Vector3 dir = upstreamTarget - camPos;
                        camRot = dir.sqrMagnitude > 0.0001f
                            ? Quaternion.LookRotation(dir.normalized, Vector3.up)
                            : Quaternion.LookRotation(-station.Tangent, Vector3.up);
                        _currentStationRot = camRot;
                        _hasStationRot = true;
                    }
                    break;
                }

                case CameraMode.SaferWallRailDolly:
                {
                    if (targetCar != null && !_railDollyLocked)
                    {
                        Vector3 carPos = targetCar.Transform.position;
                        Vector3 railVec = station.RailEnd - station.RailStart;
                        float railLen = Mathf.Max(0.01f, railVec.magnitude);
                        float proj = Vector3.Dot(carPos - station.RailStart, railVec / railLen);
                        float normalizedAlongRail = Mathf.Clamp01((proj + 0.35f) / (railLen + 0.35f));

                        if (normalizedAlongRail > _railDollyProgress)
                        {
                            float alpha = 1f - Mathf.Exp(-7.5f * dt);
                            _railDollyProgress = Mathf.Lerp(_railDollyProgress, normalizedAlongRail, alpha);
                        }

                        if (_railDollyProgress >= 0.96f || proj > railLen + 0.05f)
                        {
                            _railDollyProgress = 1f;
                            _railDollyLocked = true;
                        }
                    }

                    camPos = Vector3.Lerp(station.RailStart, station.RailEnd, _railDollyProgress);

                    if (!_railDollyLocked || !_hasStationRot || useVerticalSafe)
                    {
                        Vector3 aimTarget = targetCar != null
                            ? targetCar.Transform.position + Vector3.up * 0.05f
                            : station.AimTarget;
                        Vector3 dir = aimTarget - camPos;
                        if (dir.sqrMagnitude < 0.0001f) dir = station.Tangent;
                        Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                        camRot = DampRotation(targetRot, 9f, dt);
                    }
                    else
                    {
                        camRot = _currentStationRot;
                    }
                    break;
                }

                case CameraMode.ApronGopherCam:
                {
                    Vector3 flatAcross = (useVerticalSafe && targetCar != null)
                        ? (targetCar.Transform.position - camPos)
                        : (station.AimTarget - camPos);
                    flatAcross.y = 0f;
                    if (flatAcross.sqrMagnitude < 0.0001f) flatAcross = station.OutwardNormal;
                    Quaternion yawRot = Quaternion.LookRotation(flatAcross.normalized, Vector3.up);
                    Quaternion targetRot = yawRot * Quaternion.Euler(-gopherUpwardPitchDegrees, 0f, 0f);
                    camRot = useVerticalSafe ? DampRotation(targetRot, 12f, dt) : targetRot;
                    if (!useVerticalSafe)
                    {
                        _currentStationRot = camRot;
                        _hasStationRot = true;
                    }
                    break;
                }

                case CameraMode.StartFinishSniper:
                {
                    Vector3 aimPoint = (useVerticalSafe && targetCar != null)
                        ? Vector3.Lerp(station.AimTarget, targetCar.Transform.position + Vector3.up * 0.05f, 0.70f)
                        : station.AimTarget;
                    Vector3 dir = aimPoint - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = -station.Tangent;
                    Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                    camRot = useVerticalSafe ? DampRotation(targetRot, 10f, dt) : targetRot;
                    if (!useVerticalSafe)
                    {
                        _currentStationRot = camRot;
                        _hasStationRot = true;
                    }
                    break;
                }

                case CameraMode.InfieldCornerPan:
                {
                    Vector3 aimTarget = _activeCarCount > 0 ? primaryFocus : station.AimTarget;
                    Vector3 dir = aimTarget - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = station.OutwardNormal;
                    Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                    camRot = DampRotation(targetRot, useVerticalSafe ? 10f : 6.5f, dt);
                    break;
                }

                // ── Shot 7: RoofCam (Onboard)
                case CameraMode.RoofCam:
                {
                    desiredFov = roofCamFov;
                    if (targetCar != null && targetCar.Transform != null)
                    {
                        Transform tf = targetCar.Transform;
                        camPos = tf.position + (tf.rotation * new Vector3(0f, roofCamHeightMeters, 0f));
                        Vector3 fwd = FlatDirection(tf.forward, Vector3.forward);
                        // roofCamPitchDegrees = -4f => positive Euler X (+4°) pitches camera downward by 4°
                        Quaternion targetRot = Quaternion.LookRotation(fwd, Vector3.up) * Quaternion.Euler(-roofCamPitchDegrees, 0f, 0f);
                        camRot = DampRotation(targetRot, 22f, dt);
                    }
                    else
                    {
                        Vector3 fallbackDir = _stations[0].AimTarget - _stations[0].BasePosition;
                        camPos = _stations[0].BasePosition;
                        camRot = Quaternion.LookRotation(fallbackDir.sqrMagnitude > 0.0001f ? fallbackDir.normalized : Vector3.down, Vector3.up);
                    }
                    break;
                }

                // ── Shot 8: RearBumperTailgate (Onboard - attached to lead car rear, looking backward)
                case CameraMode.RearBumperTailgate:
                {
                    desiredFov = rearBumperFov;
                    TrackedCar lead = _leadCar ?? targetCar;
                    if (lead != null && lead.Transform != null)
                    {
                        Transform tf = lead.Transform;
                        camPos = tf.position + (tf.rotation * rearBumperLocalOffset);
                        Vector3 backDir = FlatDirection(-tf.forward, -Vector3.forward);

                        if (useVerticalSafe && HasChasingCarBehindLead(1.6f, out TrackedCar chaserBehind) && chaserBehind.Transform != null)
                        {
                            Vector3 toChaser = FlatDirection(chaserBehind.Transform.position - camPos, backDir);
                            if (Vector3.Dot(toChaser, backDir) > 0.5f)
                            {
                                backDir = Vector3.Slerp(backDir, toChaser, 0.35f).normalized;
                            }
                        }

                        Quaternion targetRot = Quaternion.LookRotation(backDir, Vector3.up);
                        camRot = DampRotation(targetRot, 20f, dt);
                    }
                    else
                    {
                        camPos = _stations[4].BasePosition;
                        camRot = Quaternion.LookRotation(FlatDirection(_stations[4].AimTarget - camPos, -Vector3.forward), Vector3.up);
                    }
                    break;
                }

                // ── Shot 9: SplitterNoseCam (Onboard - attached to chasing car nose, looking forward at car ahead)
                case CameraMode.SplitterNoseCam:
                {
                    desiredFov = splitterNoseFov;
                    ResolveChasingCarAndCarAhead(out TrackedCar chaser, out TrackedCar carAhead);
                    if (chaser != null && chaser.Transform != null)
                    {
                        Transform tf = chaser.Transform;
                        camPos = tf.position + (tf.rotation * splitterNoseLocalOffset);
                        Vector3 fwdDir = FlatDirection(tf.forward, Vector3.forward);

                        if (carAhead != null && carAhead.Transform != null)
                        {
                            Vector3 toAhead = (carAhead.Transform.position + Vector3.up * 0.04f) - camPos;
                            if (toAhead.sqrMagnitude > 0.0025f)
                            {
                                Vector3 aheadDir = toAhead.normalized;
                                if (Vector3.Dot(FlatDirection(aheadDir, fwdDir), fwdDir) > 0.35f)
                                {
                                    float aheadBias = useVerticalSafe ? 0.85f : 0.60f;
                                    fwdDir = Vector3.Slerp(fwdDir, aheadDir, aheadBias).normalized;
                                }
                            }
                        }

                        Quaternion targetRot = Quaternion.LookRotation(fwdDir, Vector3.up);
                        camRot = DampRotation(targetRot, 18f, dt);
                    }
                    else
                    {
                        camPos = _stations[1].BasePosition;
                        camRot = Quaternion.LookRotation(FlatDirection(_stations[1].AimTarget - camPos, Vector3.forward), Vector3.up);
                    }
                    break;
                }

                // ── Shot 10: BackstretchCableCam (Elevated - glides parallel at 1.12x target car speed)
                case CameraMode.BackstretchCableCam:
                {
                    desiredFov = backstretchCableFov;
                    Vector3 railVec = station.RailEnd - station.RailStart;
                    float railLen = Mathf.Max(0.01f, railVec.magnitude);
                    Vector3 railDir = railVec / railLen;

                    float targetSpeed = targetCar != null ? Mathf.Max(0.25f, targetCar.Speed) : 0.65f;
                    _cableCamAlongDist = Mathf.Clamp(
                        _cableCamAlongDist + (targetSpeed * backstretchCableSpeedMultiplier * dt),
                        0f,
                        railLen);
                    camPos = station.RailStart + (railDir * _cableCamAlongDist);

                    Vector3 aimTarget = targetCar != null
                        ? (targetCar.Transform.position + Vector3.up * 0.05f)
                        : station.AimTarget;
                    Vector3 dir = aimTarget - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = -station.OutwardNormal;
                    Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                    camRot = DampRotation(targetRot, useVerticalSafe ? 8.5f : 6.0f, dt);
                    break;
                }

                // ── Shot 11: SideBySideBattleZoom (TrackingPan - InnerBoundary centroid, auto-FOV 24-36)
                case CameraMode.SideBySideBattleZoom:
                {
                    Vector3 aimPoint;
                    float targetFov;

                    if (FindClosestCarPair(out TrackedCar carA, out TrackedCar carB, out float pairDist))
                    {
                        aimPoint = 0.5f * (carA.Transform.position + carB.Transform.position) + (Vector3.up * 0.05f);
                        float distToMid = Mathf.Max(0.35f, Vector3.Distance(camPos, aimPoint));
                        float halfSpan = (pairDist * 0.5f) + 0.26f;
                        float halfAngleRad = Mathf.Atan2(halfSpan, distToMid);
                        float aspect = targetCamera != null ? Mathf.Max(0.45f, targetCamera.aspect) : 1.777f;
                        float vertFromWidth = 2f * Mathf.Atan(Mathf.Tan(halfAngleRad) / aspect) * Mathf.Rad2Deg * 1.20f;
                        float vertDirect = 2f * halfAngleRad * Mathf.Rad2Deg * 1.15f;
                        targetFov = Mathf.Clamp(Mathf.Max(vertFromWidth, vertDirect), sideBySideMinFov, sideBySideMaxFov);
                    }
                    else
                    {
                        aimPoint = targetCar != null
                            ? (targetCar.Transform.position + Vector3.up * 0.05f)
                            : station.AimTarget;
                        targetFov = Mathf.Clamp(30f, sideBySideMinFov, sideBySideMaxFov);
                    }

                    if (!_hasDynamicFov)
                    {
                        _currentDynamicFov = targetFov;
                        _hasDynamicFov = true;
                    }
                    else
                    {
                        float fovAlpha = 1f - Mathf.Exp(-5.5f * dt);
                        _currentDynamicFov = Mathf.Lerp(_currentDynamicFov, targetFov, fovAlpha);
                    }
                    desiredFov = _currentDynamicFov;

                    Vector3 dir = aimPoint - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = station.OutwardNormal;
                    Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                    camRot = DampRotation(targetRot, 8.5f, dt);
                    break;
                }

                // ── Shot 12: MegalodonHero (HeroClose - low 0.12m height, 32 FOV slow 0.45m gimbal orbit)
                case CameraMode.MegalodonHero:
                default:
                {
                    desiredFov = megalodonHeroFov;
                    _megalodonOrbitAngleDeg = (_megalodonOrbitAngleDeg + (megalodonHeroOrbitSpeedDegPerSec * dt)) % 360f;
                    Vector3 pivot = targetCar != null
                        ? targetCar.Transform.position
                        : _startLineMidWorld;

                    float rad = _megalodonOrbitAngleDeg * Mathf.Deg2Rad;
                    camPos = new Vector3(
                        pivot.x + Mathf.Cos(rad) * megalodonHeroOrbitRadiusMeters,
                        Mathf.Max(_trackFloorY + megalodonHeroHeightMeters, pivot.y + megalodonHeroHeightMeters),
                        pivot.z + Mathf.Sin(rad) * megalodonHeroOrbitRadiusMeters);

                    Vector3 lookTarget = pivot + (Vector3.up * 0.045f);
                    Vector3 dir = lookTarget - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = Vector3.forward;
                    Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                    camRot = DampRotation(targetRot, 10f, dt);
                    break;
                }
            }

            // Apply optional 9:16 verticalSafeFraming FOV multiplier (0.85x) for YouTube Shorts crops
            if (useVerticalSafe)
            {
                float mult = profile != null ? Mathf.Clamp(profile.verticalSafeFovMultiplier, 0.5f, 1.0f) : 0.85f;
                desiredFov = Mathf.Clamp(desiredFov * mult, 18f, 85f);
            }

            Vector3 shakeOffset = Vector3.zero;
            float shakeMult = profile != null ? profile.shakeMultiplier : 1.0f;
            if (station.SupportsProximityShake && shakeMult > 0.0001f)
            {
                CheckProximityShakeTrigger(camPos);
                shakeOffset = EvaluateProximityShake(dt, shakeMult);
            }
            else
            {
                _shakeRemaining = 0f;
            }

            Apply2DCameraPose(camPos + shakeOffset, camRot, desiredFov, desiredNearClip);
        }

        private void ApplyPostRacePodiumOrbit2D(float dt)
        {
            _podiumOrbitAngleDeg = (_podiumOrbitAngleDeg + podiumOrbitSpeedDegPerSec * dt) % 360f;
            Vector3 pivot = _leadCar != null
                ? Vector3.Lerp(_startLineMidWorld, _leadCar.Transform.position, 0.5f)
                : _startLineMidWorld;
            pivot.y = _trackFloorY + 0.08f;

            float rad = _podiumOrbitAngleDeg * Mathf.Deg2Rad;
            Vector3 camPos = new Vector3(
                pivot.x + Mathf.Cos(rad) * podiumOrbitRadiusMeters,
                _trackFloorY + podiumOrbitHeightMeters,
                pivot.z + Mathf.Sin(rad) * podiumOrbitRadiusMeters);

            Vector3 lookDir = pivot - camPos;
            Quaternion camRot = lookDir.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(lookDir.normalized, Vector3.up)
                : Quaternion.identity;

            Apply2DCameraPose(camPos, camRot, podiumOrbitFov, _defaultCameraNearClip);
        }

        private void ApplyFreeOrbitCamera2D(float dt)
        {
            bool pointerOverUi = EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();
            bool dragged = false;

            if (Mouse.current != null && !pointerOverUi)
            {
                if (Mouse.current.leftButton.isPressed || Mouse.current.rightButton.isPressed)
                {
                    Vector2 delta = Mouse.current.delta.ReadValue();
                    _freeOrbitYawDeg += delta.x * 0.28f;
                    _freeOrbitPitchDeg = Mathf.Clamp(_freeOrbitPitchDeg - delta.y * 0.22f, 8f, 82f);
                    dragged = true;
                }

                float scrollY = Mouse.current.scroll.ReadValue().y;
                if (Mathf.Abs(scrollY) > 0.01f)
                {
                    _freeOrbitDistanceMeters = Mathf.Clamp(
                        _freeOrbitDistanceMeters - scrollY * 0.0025f,
                        1.0f,
                        Mathf.Max(5.5f, _trackBoundingRadius * 3.2f));
                }
            }

            if (Keyboard.current != null && !IsTextInputFocused())
            {
                float yawInput = 0f;
                if (Keyboard.current.leftArrowKey.isPressed) yawInput -= 1f;
                if (Keyboard.current.rightArrowKey.isPressed) yawInput += 1f;
                if (Mathf.Abs(yawInput) > 0.01f)
                {
                    _freeOrbitYawDeg += yawInput * 55f * dt;
                    dragged = true;
                }
            }

            if (!dragged)
            {
                _freeOrbitYawDeg = (_freeOrbitYawDeg + 6f * dt) % 360f;
            }

            Vector3 pivot = _trackCenterWorld;
            pivot.y = _trackFloorY + 0.06f;

            Quaternion orbitRot = Quaternion.Euler(_freeOrbitPitchDeg, _freeOrbitYawDeg, 0f);
            Vector3 camPos = pivot - (orbitRot * Vector3.forward * _freeOrbitDistanceMeters);
            camPos.y = Mathf.Max(_trackFloorY + 0.15f, camPos.y);

            Vector3 lookDir = pivot - camPos;
            Quaternion camRot = lookDir.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(lookDir.normalized, Vector3.up)
                : orbitRot;

            Apply2DCameraPose(camPos, camRot, freeOrbitFov, _defaultCameraNearClip);
        }

        private void Apply2DCameraPose(Vector3 worldPos, Quaternion worldRot, float fov, float nearClip)
        {
            // Hard safety lock: NEVER execute 2D camera pose/FOV writes while immersive XR is active
            if (targetCamera == null || _isImmersiveXrActive) return;

            targetCamera.transform.position = worldPos;
            targetCamera.transform.rotation = worldRot;
            targetCamera.fieldOfView = fov;
            targetCamera.nearClipPlane = nearClip;
        }

        private Quaternion DampRotation(Quaternion targetRot, float sharpness, float dt)
        {
            if (!_hasStationRot)
            {
                _currentStationRot = targetRot;
                _hasStationRot = true;
                return targetRot;
            }

            float alpha = 1f - Mathf.Exp(-sharpness * dt);
            _currentStationRot = Quaternion.Slerp(_currentStationRot, targetRot, alpha);
            return _currentStationRot;
        }

        private void CheckProximityShakeTrigger(Vector3 lensWorldPos)
        {
            if (_isImmersiveXrActive) return;

            float now = Time.unscaledTime;
            float radiusSq = proximityShakeRadiusMeters * proximityShakeRadiusMeters;

            for (int i = 0; i < _trackedCars.Count; i++)
            {
                TrackedCar car = _trackedCars[i];
                if (car == null || car.Transform == null || car.Speed < 0.12f) continue;

                float distSq = (car.Transform.position - lensWorldPos).sqrMagnitude;
                if (distSq <= radiusSq && (now - car.LastShakeTriggerTime) > 0.55f)
                {
                    car.LastShakeTriggerTime = now;
                    _shakeRemaining = proximityShakeDecaySeconds;
                }
            }
        }

        private Vector3 EvaluateProximityShake(float dt, float schemeShakeMultiplier)
        {
            if (_isImmersiveXrActive || _shakeRemaining <= 0f || proximityShakeAmplitudeMeters <= 0f || schemeShakeMultiplier <= 0.0001f)
            {
                _shakeRemaining = 0f;
                return Vector3.zero;
            }

            _shakeRemaining = Mathf.Max(0f, _shakeRemaining - dt);
            float normalized = proximityShakeDecaySeconds > 0.001f
                ? (_shakeRemaining / proximityShakeDecaySeconds)
                : 0f;
            float envelope = normalized * normalized;
            float t = Time.unscaledTime * proximityShakeFrequencyHz;

            float ox = (Mathf.PerlinNoise(_shakeSeedX, t) - 0.5f) * 2f;
            float oy = (Mathf.PerlinNoise(_shakeSeedY, t * 1.13f) - 0.5f) * 2f;
            float oz = (Mathf.PerlinNoise(_shakeSeedZ, t * 0.91f) - 0.5f) * 2f;

            return new Vector3(ox, oy, oz) * (proximityShakeAmplitudeMeters * schemeShakeMultiplier * envelope);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Track Geometry Parsing: 6 2D Stations + 4 Stationary XR Spectator Perches
        // ──────────────────────────────────────────────────────────────────────────

        private void TryBuildStationsFromTrackGeometry()
        {
            if (trackVisualsManager == null || !trackVisualsManager.trackIsRendered)
            {
                return;
            }

            TrackDefinition def = trackVisualsManager.m_trackDefinition;
            if (def == null
                || def.OuterBoundary == null || def.OuterBoundary.Length < 3
                || def.InnerBoundary == null || def.InnerBoundary.Length < 3
                || def.StartLine == null || def.StartLine.Length < 2)
            {
                return;
            }

            Transform basis = ResolveTrackTransformBasis();
            if (basis == null) return;

            _outerSamples = BuildClosedLoopSamples(def.OuterBoundary, basis, out _outerPerimeter, out Vector3 outerCentroid);
            _innerSamples = BuildClosedLoopSamples(def.InnerBoundary, basis, out _innerPerimeter, out Vector3 innerCentroid);

            if (_outerSamples == null || _outerSamples.Length < 3 || _innerSamples == null || _innerSamples.Length < 3)
            {
                return;
            }

            _trackCenterWorld = (outerCentroid + innerCentroid) * 0.5f;
            _innerCentroidWorld = innerCentroid;
            _trackFloorY = _outerSamples[0].Position.y;

            float maxRadiusSq = 0.25f;
            for (int i = 0; i < _outerSamples.Length; i++)
            {
                Vector3 d = _outerSamples[i].Position - _trackCenterWorld;
                d.y = 0f;
                if (d.sqrMagnitude > maxRadiusSq) maxRadiusSq = d.sqrMagnitude;
            }
            _trackBoundingRadius = Mathf.Sqrt(maxRadiusSq);
            _freeOrbitDistanceMeters = Mathf.Clamp(_trackBoundingRadius * 1.45f, 1.8f, 4.5f);

            Vector3 s0 = TransformTrackPoint2D(def.StartLine[0], basis);
            Vector3 s1 = TransformTrackPoint2D(def.StartLine[1], basis);
            _startLineMidWorld = (s0 + s1) * 0.5f;
            Vector3 slDir = s1 - s0;
            slDir.y = 0f;
            _startLineDirWorld = slDir.sqrMagnitude > 0.0001f ? slDir.normalized : Vector3.right;

            Vector3 slFwd = Vector3.Cross(Vector3.up, _startLineDirWorld);
            _startLineForwardWorld = slFwd.sqrMagnitude > 0.0001f ? slFwd.normalized : Vector3.forward;

            int startOuterIdx = FindNearestSampleIndex(_outerSamples, _startLineMidWorld);
            _startLineOuterArcS = _outerSamples[startOuterIdx].ArcLength;
            float alignDot = Vector3.Dot(_outerSamples[startOuterIdx].Tangent, _startLineForwardWorld);
            _drivingSign = alignDot >= 0f ? 1 : -1;

            RebuildBroadcastStationsAndXrPerches();
            _stationsBuilt = true;

            Debug.Log(
                $"[NascarBroadcastDirector] Built {ShotCount} 2D NASCAR stations + 4 XR Spectator Perches " +
                $"(outerPts={_outerSamples.Length}, innerPts={_innerSamples.Length}, perimeter={_outerPerimeter:F2}m, drivingSign={_drivingSign}).");
        }

        private void RebuildBroadcastStationsAndXrPerches()
        {
            if (_outerSamples == null || _innerSamples == null) return;

            float minSpacing = Mathf.Max(0.4f, _outerPerimeter * 0.14f);

            // ── Station 5: StartFinishSniper
            float sniperArcS = PositiveMod(_startLineOuterArcS + (_drivingSign * startFinishPastLineMeters), _outerPerimeter);
            TrackSample sniperSample = SampleLoopAtArcLength(_outerSamples, _outerPerimeter, sniperArcS);
            Vector3 sniperDriveTangent = sniperSample.Tangent * _drivingSign;
            Vector3 sniperPos = sniperSample.Position
                + (sniperSample.OutwardNormal * startFinishOutsideOffsetMeters)
                + (Vector3.up * startFinishHeightMeters);
            Vector3 sniperAim = _startLineMidWorld + (Vector3.up * 0.06f);

            // ── Station 1: ApexBlimpCrane
            int apexIdx = FindHighestCurvatureIndex(_outerSamples, avoidArcS: -1f, avoidRadius: 0f);
            TrackSample apexSample = _outerSamples[apexIdx];
            Vector3 apexPos = apexSample.Position + (Vector3.up * apexBlimpHeightMeters);
            Vector3 apexAim = Vector3.Lerp(apexSample.Position, _trackCenterWorld, 0.35f) + (Vector3.up * 0.04f);

            // ── Station 2: FenceWhipFlyBy (Backstretch straight)
            int straightIdx = FindBestStraightIndex(_outerSamples, _outerPerimeter, _startLineOuterArcS, minSpacing);
            TrackSample straightSample = _outerSamples[straightIdx];
            Vector3 straightDriveTangent = straightSample.Tangent * _drivingSign;
            Vector3 fencePos = straightSample.Position
                + (straightSample.OutwardNormal * fenceWhipOutsideOffsetMeters)
                + (Vector3.up * fenceWhipHeightMeters);
            Vector3 fenceUpstreamAim = straightSample.Position
                - (straightDriveTangent * 1.15f)
                + (straightSample.InwardNormal * 0.22f)
                + (Vector3.up * 0.05f);

            // ── Station 3: SaferWallRailDolly
            int turnCornerIdx = FindHighestCurvatureIndex(_outerSamples, avoidArcS: apexSample.ArcLength, avoidRadius: minSpacing);
            if (turnCornerIdx < 0) turnCornerIdx = apexIdx;
            float turnEntryArcS = PositiveMod(_outerSamples[turnCornerIdx].ArcLength - (_drivingSign * 0.45f), _outerPerimeter);
            TrackSample railSample = SampleLoopAtArcLength(_outerSamples, _outerPerimeter, turnEntryArcS);
            Vector3 railDriveTangent = railSample.Tangent * _drivingSign;
            Vector3 railCenter = railSample.Position
                + (railSample.OutwardNormal * railDollyOutsideOffsetMeters)
                + (Vector3.up * railDollyHeightMeters);
            float halfTravel = railDollyTravelMeters * 0.5f;
            Vector3 railStart = railCenter - (railDriveTangent * halfTravel);
            Vector3 railEnd = railCenter + (railDriveTangent * halfTravel);
            Vector3 railAim = railSample.Position + (railSample.InwardNormal * 0.25f) + (Vector3.up * 0.05f);

            // ── Station 6: InfieldCornerPan
            int infieldCornerIdx = FindHighestCurvatureIndex(_innerSamples, avoidArcS: -1f, avoidRadius: 0f);
            TrackSample infieldSample = _innerSamples[infieldCornerIdx];
            float distToCenter = Vector3.Distance(
                new Vector3(infieldSample.Position.x, 0f, infieldSample.Position.z),
                new Vector3(_trackCenterWorld.x, 0f, _trackCenterWorld.z));
            float safeInfieldOffset = Mathf.Min(infieldInsideOffsetMeters, Mathf.Max(0.08f, distToCenter * 0.85f));
            Vector3 infieldPos = infieldSample.Position
                + (infieldSample.InwardNormal * safeInfieldOffset)
                + (Vector3.up * infieldHeightMeters);
            int infieldOuterMatch = FindNearestSampleIndex(_outerSamples, infieldSample.Position);
            Vector3 infieldAim = Vector3.Lerp(infieldSample.Position, _outerSamples[infieldOuterMatch].Position, 0.5f) + (Vector3.up * 0.05f);

            // ── Station 4: ApronGopherCam
            int gopherIdx = FindWellSpacedInnerIndex(_innerSamples, _innerPerimeter, infieldSample.ArcLength, _outerSamples[straightIdx].Position);
            TrackSample gopherSample = _innerSamples[gopherIdx];
            Vector3 gopherPos = gopherSample.Position + (gopherSample.InwardNormal * gopherInsideOffsetMeters);
            gopherPos.y = _trackFloorY + gopherHeightMeters;
            int gopherOuterMatch = FindNearestSampleIndex(_outerSamples, gopherSample.Position);
            Vector3 gopherDriveTangent = _outerSamples[gopherOuterMatch].Tangent * _drivingSign;
            Vector3 gopherAcross = _outerSamples[gopherOuterMatch].Position - gopherSample.Position;
            gopherAcross.y = 0f;
            Vector3 gopherAcrossDir = gopherAcross.sqrMagnitude > 0.0001f ? gopherAcross.normalized : gopherSample.OutwardNormal;
            Vector3 gopherAim = gopherPos + (gopherAcrossDir * 0.65f) - (gopherDriveTangent * 0.35f);

            // ── Station 10: BackstretchCableCam (longest straight segment of OuterBoundary)
            FindLongestStraightSegment(
                _outerSamples,
                _outerPerimeter,
                straightIdx,
                out float cableStartArcS,
                out float cableEndArcS,
                out float cableMidArcS);
            float upstreamCableArcS = _drivingSign >= 0 ? cableStartArcS : cableEndArcS;
            float downstreamCableArcS = _drivingSign >= 0 ? cableEndArcS : cableStartArcS;
            TrackSample cableStartSample = SampleLoopAtArcLength(_outerSamples, _outerPerimeter, upstreamCableArcS);
            TrackSample cableEndSample = SampleLoopAtArcLength(_outerSamples, _outerPerimeter, downstreamCableArcS);
            TrackSample cableMidSample = SampleLoopAtArcLength(_outerSamples, _outerPerimeter, cableMidArcS);

            Vector3 cableStartPos = cableStartSample.Position + (cableStartSample.OutwardNormal * backstretchCableOutsideOffsetMeters);
            cableStartPos.y = _trackFloorY + backstretchCableHeightMeters;
            Vector3 cableEndPos = cableEndSample.Position + (cableEndSample.OutwardNormal * backstretchCableOutsideOffsetMeters);
            cableEndPos.y = _trackFloorY + backstretchCableHeightMeters;
            if ((cableEndPos - cableStartPos).sqrMagnitude < 0.64f)
            {
                Vector3 fallbackDir = cableMidSample.Tangent * _drivingSign;
                Vector3 fallbackBase = cableMidSample.Position + (cableMidSample.OutwardNormal * backstretchCableOutsideOffsetMeters);
                fallbackBase.y = _trackFloorY + backstretchCableHeightMeters;
                cableStartPos = fallbackBase - (fallbackDir * 0.85f);
                cableEndPos = fallbackBase + (fallbackDir * 0.85f);
            }
            Vector3 cableBasePos = 0.5f * (cableStartPos + cableEndPos);
            Vector3 cableTangent = FlatDirection(cableEndPos - cableStartPos, cableMidSample.Tangent * _drivingSign);
            Vector3 cableAim = cableMidSample.Position + (cableMidSample.InwardNormal * 0.25f) + (Vector3.up * 0.05f);

            // ── Station 11: SideBySideBattleZoom (0.22m high inside InnerBoundary centroid)
            Vector3 battleZoomPos = new Vector3(_innerCentroidWorld.x, _trackFloorY + sideBySideHeightMeters, _innerCentroidWorld.z);
            Vector3 battleZoomAim = _startLineMidWorld + (Vector3.up * 0.05f);

            // Populate all 12 2D broadcast stations (index 0..11 = CameraMode 1..12)
            _stations[0] = new BroadcastStation
            {
                Mode = CameraMode.ApexBlimpCrane,
                Category = ShotCategory.Elevated,
                DisplayName = "APEX BLIMP CRANE",
                ShortLabel = "[1] Blimp",
                BasePosition = apexPos,
                Tangent = apexSample.Tangent * _drivingSign,
                OutwardNormal = apexSample.OutwardNormal,
                AimTarget = apexAim,
                FieldOfView = apexBlimpFov,
                TrackArcS = apexSample.ArcLength,
                SupportsProximityShake = false
            };

            _stations[1] = new BroadcastStation
            {
                Mode = CameraMode.FenceWhipFlyBy,
                Category = ShotCategory.BarrierFlyBy,
                DisplayName = "FENCE WHIP FLY-BY",
                ShortLabel = "[2] Fence",
                BasePosition = fencePos,
                Tangent = straightDriveTangent,
                OutwardNormal = straightSample.OutwardNormal,
                AimTarget = fenceUpstreamAim,
                FieldOfView = fenceWhipFov,
                TrackArcS = straightSample.ArcLength,
                SupportsProximityShake = true
            };

            _stations[2] = new BroadcastStation
            {
                Mode = CameraMode.SaferWallRailDolly,
                Category = ShotCategory.BarrierFlyBy,
                DisplayName = "SAFER WALL RAIL DOLLY",
                ShortLabel = "[3] Rail",
                BasePosition = railCenter,
                Tangent = railDriveTangent,
                OutwardNormal = railSample.OutwardNormal,
                AimTarget = railAim,
                FieldOfView = railDollyFov,
                TrackArcS = railSample.ArcLength,
                SupportsProximityShake = false,
                RailStart = railStart,
                RailEnd = railEnd
            };

            _stations[3] = new BroadcastStation
            {
                Mode = CameraMode.ApronGopherCam,
                Category = ShotCategory.BarrierFlyBy,
                DisplayName = "APRON GOPHER CAM",
                ShortLabel = "[4] Gopher",
                BasePosition = gopherPos,
                Tangent = gopherDriveTangent,
                OutwardNormal = gopherAcrossDir,
                AimTarget = gopherAim,
                FieldOfView = gopherFov,
                TrackArcS = _outerSamples[gopherOuterMatch].ArcLength,
                SupportsProximityShake = true
            };

            _stations[4] = new BroadcastStation
            {
                Mode = CameraMode.StartFinishSniper,
                Category = ShotCategory.BarrierFlyBy,
                DisplayName = "START/FINISH SNIPER",
                ShortLabel = "[5] Finish",
                BasePosition = sniperPos,
                Tangent = sniperDriveTangent,
                OutwardNormal = sniperSample.OutwardNormal,
                AimTarget = sniperAim,
                FieldOfView = startFinishFov,
                TrackArcS = sniperSample.ArcLength,
                SupportsProximityShake = true
            };

            _stations[5] = new BroadcastStation
            {
                Mode = CameraMode.InfieldCornerPan,
                Category = ShotCategory.TrackingPan,
                DisplayName = "INFIELD CORNER PAN",
                ShortLabel = "[6] Infield",
                BasePosition = infieldPos,
                Tangent = _outerSamples[infieldOuterMatch].Tangent * _drivingSign,
                OutwardNormal = infieldSample.OutwardNormal,
                AimTarget = infieldAim,
                FieldOfView = infieldFov,
                TrackArcS = _outerSamples[infieldOuterMatch].ArcLength,
                SupportsProximityShake = false
            };

            _stations[6] = new BroadcastStation
            {
                Mode = CameraMode.RoofCam,
                Category = ShotCategory.Onboard,
                DisplayName = "ROOF CAM (ONBOARD)",
                ShortLabel = "[7] Roof",
                BasePosition = _startLineMidWorld + (Vector3.up * roofCamHeightMeters),
                Tangent = sniperDriveTangent,
                OutwardNormal = sniperSample.OutwardNormal,
                AimTarget = _startLineMidWorld + (sniperDriveTangent * 1.0f),
                FieldOfView = roofCamFov,
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = true
            };

            _stations[7] = new BroadcastStation
            {
                Mode = CameraMode.RearBumperTailgate,
                Category = ShotCategory.Onboard,
                DisplayName = "REAR BUMPER TAILGATE",
                ShortLabel = "[8] Bumper",
                BasePosition = _startLineMidWorld + (Vector3.up * rearBumperLocalOffset.y),
                Tangent = sniperDriveTangent,
                OutwardNormal = sniperSample.OutwardNormal,
                AimTarget = _startLineMidWorld - (sniperDriveTangent * 1.0f),
                FieldOfView = rearBumperFov,
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = true
            };

            _stations[8] = new BroadcastStation
            {
                Mode = CameraMode.SplitterNoseCam,
                Category = ShotCategory.Onboard,
                DisplayName = "SPLITTER NOSE CAM",
                ShortLabel = "[9] Nose",
                BasePosition = _startLineMidWorld + (Vector3.up * splitterNoseLocalOffset.y),
                Tangent = sniperDriveTangent,
                OutwardNormal = sniperSample.OutwardNormal,
                AimTarget = _startLineMidWorld + (sniperDriveTangent * 1.0f),
                FieldOfView = splitterNoseFov,
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = true
            };

            _stations[9] = new BroadcastStation
            {
                Mode = CameraMode.BackstretchCableCam,
                Category = ShotCategory.Elevated,
                DisplayName = "BACKSTRETCH CABLE CAM",
                ShortLabel = "[0] Cable",
                BasePosition = cableBasePos,
                Tangent = cableTangent,
                OutwardNormal = cableMidSample.OutwardNormal,
                AimTarget = cableAim,
                FieldOfView = backstretchCableFov,
                TrackArcS = cableMidArcS,
                SupportsProximityShake = false,
                RailStart = cableStartPos,
                RailEnd = cableEndPos
            };

            _stations[10] = new BroadcastStation
            {
                Mode = CameraMode.SideBySideBattleZoom,
                Category = ShotCategory.TrackingPan,
                DisplayName = "SIDE-BY-SIDE BATTLE ZOOM",
                ShortLabel = "[-] Battle",
                BasePosition = battleZoomPos,
                Tangent = sniperDriveTangent,
                OutwardNormal = FlatDirection(_startLineMidWorld - battleZoomPos, Vector3.forward),
                AimTarget = battleZoomAim,
                FieldOfView = 0.5f * (sideBySideMinFov + sideBySideMaxFov),
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = false
            };

            _stations[11] = new BroadcastStation
            {
                Mode = CameraMode.MegalodonHero,
                Category = ShotCategory.HeroClose,
                DisplayName = "MEGALODON HERO ORBIT",
                ShortLabel = "[=] Hero",
                BasePosition = _startLineMidWorld + (Vector3.up * megalodonHeroHeightMeters),
                Tangent = sniperDriveTangent,
                OutwardNormal = sniperSample.OutwardNormal,
                AimTarget = _startLineMidWorld + (Vector3.up * 0.045f),
                FieldOfView = megalodonHeroFov,
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = false
            };

            // ── Populate 4 Stationary XR Spectator Perches (comfortable eye-level trackside vantage points)
            // Perch 0: StartFinishWallPerch
            Vector3 sfPerchPos = sniperSample.Position
                + (sniperSample.OutwardNormal * xrStartFinishWallOutwardOffset);
            sfPerchPos.y = _trackFloorY + xrStartFinishWallEyeHeight;
            Vector3 sfPerchLook = FlatDirection(_startLineMidWorld - sfPerchPos, -sniperDriveTangent);

            // Perch 1: TurnApexTowerPerch
            Vector3 apexPerchPos = apexSample.Position
                + (apexSample.OutwardNormal * xrTurnApexTowerOutwardOffset);
            apexPerchPos.y = _trackFloorY + xrTurnApexTowerEyeHeight;
            Vector3 apexPerchLook = FlatDirection(apexAim - apexPerchPos, apexSample.InwardNormal);

            // Perch 2: InfieldApronLowPerch
            float safeApronOffset = Mathf.Min(xrInfieldApronInwardOffset, Mathf.Max(0.08f, distToCenter * 0.75f));
            Vector3 apronPerchPos = gopherSample.Position
                + (gopherSample.InwardNormal * safeApronOffset);
            apronPerchPos.y = _trackFloorY + xrInfieldApronEyeHeight;
            Vector3 apronPerchLook = FlatDirection(gopherAcrossDir - (gopherDriveTangent * 0.25f), gopherSample.OutwardNormal);

            // Perch 3: BackstretchBarrierPerch
            Vector3 backPerchPos = straightSample.Position
                + (straightSample.OutwardNormal * xrBackstretchOutwardOffset);
            backPerchPos.y = _trackFloorY + xrBackstretchEyeHeight;
            Vector3 backPerchLook = FlatDirection((straightSample.InwardNormal * 0.80f) - (straightDriveTangent * 0.55f), straightSample.InwardNormal);

            _xrPerches[0] = new SpectatorPerchData
            {
                Perch = XrSpectatorPerch.StartFinishWallPerch,
                DisplayName = "START/FINISH WALL PERCH",
                ShortLabel = "[1] START WALL",
                EyeWorldPosition = sfPerchPos,
                LookDirectionXZ = sfPerchLook,
                Tangent = sniperDriveTangent,
                TrackArcS = sniperSample.ArcLength
            };

            _xrPerches[1] = new SpectatorPerchData
            {
                Perch = XrSpectatorPerch.TurnApexTowerPerch,
                DisplayName = "TURN APEX TOWER PERCH",
                ShortLabel = "[2] APEX TOWER",
                EyeWorldPosition = apexPerchPos,
                LookDirectionXZ = apexPerchLook,
                Tangent = apexSample.Tangent * _drivingSign,
                TrackArcS = apexSample.ArcLength
            };

            _xrPerches[2] = new SpectatorPerchData
            {
                Perch = XrSpectatorPerch.InfieldApronLowPerch,
                DisplayName = "INFIELD APRON LOW PERCH",
                ShortLabel = "[3] APRON LOW",
                EyeWorldPosition = apronPerchPos,
                LookDirectionXZ = apronPerchLook,
                Tangent = gopherDriveTangent,
                TrackArcS = _outerSamples[gopherOuterMatch].ArcLength
            };

            _xrPerches[3] = new SpectatorPerchData
            {
                Perch = XrSpectatorPerch.BackstretchBarrierPerch,
                DisplayName = "BACKSTRETCH BARRIER PERCH",
                ShortLabel = "[4] BACKSTRETCH",
                EyeWorldPosition = backPerchPos,
                LookDirectionXZ = backPerchLook,
                Tangent = straightDriveTangent,
                TrackArcS = straightSample.ArcLength
            };
        }

        private static Vector3 FlatDirection(Vector3 v, Vector3 fallback)
        {
            v.y = 0f;
            if (v.sqrMagnitude > 0.0001f) return v.normalized;
            fallback.y = 0f;
            return fallback.sqrMagnitude > 0.0001f ? fallback.normalized : Vector3.forward;
        }

        private static TrackSample[] BuildClosedLoopSamples(
            Vector2[] boundary2D,
            Transform basis,
            out float totalPerimeter,
            out Vector3 centroidWorld)
        {
            totalPerimeter = 0f;
            centroidWorld = Vector3.zero;

            var cleaned = new List<Vector3>(boundary2D.Length);
            for (int i = 0; i < boundary2D.Length; i++)
            {
                Vector3 wp = TransformTrackPoint2D(boundary2D[i], basis);
                if (cleaned.Count > 0 && (wp - cleaned[cleaned.Count - 1]).sqrMagnitude < 0.000025f)
                {
                    continue;
                }
                cleaned.Add(wp);
            }

            while (cleaned.Count > 3 && (cleaned[0] - cleaned[cleaned.Count - 1]).sqrMagnitude < 0.0001f)
            {
                cleaned.RemoveAt(cleaned.Count - 1);
            }

            int n = cleaned.Count;
            if (n < 3) return null;

            double signedArea2 = 0.0;
            Vector3 sum = Vector3.zero;
            for (int i = 0; i < n; i++)
            {
                Vector3 a = cleaned[i];
                Vector3 b = cleaned[(i + 1) % n];
                sum += a;
                signedArea2 += (double)a.x * b.z - (double)b.x * a.z;
            }
            centroidWorld = sum / n;
            bool isCcwInXZ = signedArea2 >= 0.0;

            TrackSample[] samples = new TrackSample[n];
            float runningS = 0f;

            for (int i = 0; i < n; i++)
            {
                Vector3 prev = cleaned[(i - 1 + n) % n];
                Vector3 curr = cleaned[i];
                Vector3 next = cleaned[(i + 1) % n];

                if (i > 0)
                {
                    runningS += Vector3.Distance(cleaned[i - 1], curr);
                }

                Vector3 segIn = curr - prev;
                segIn.y = 0f;
                Vector3 segOut = next - curr;
                segOut.y = 0f;

                float lenIn = segIn.magnitude;
                float lenOut = segOut.magnitude;
                Vector3 tIn = lenIn > 0.0001f ? segIn / lenIn : Vector3.forward;
                Vector3 tOut = lenOut > 0.0001f ? segOut / lenOut : tIn;

                Vector3 avgT = tIn + tOut;
                Vector3 tangent = avgT.sqrMagnitude > 0.0001f ? avgT.normalized : tOut;

                Vector3 leftNormal = new Vector3(-tangent.z, 0f, tangent.x);
                Vector3 inwardNormal = isCcwInXZ ? leftNormal : -leftNormal;
                Vector3 outwardNormal = -inwardNormal;

                float turnAngleRad = Vector3.Angle(tIn, tOut) * Mathf.Deg2Rad;
                float ds = Mathf.Max(0.02f, 0.5f * (lenIn + lenOut));
                float rawCurvature = turnAngleRad / ds;

                samples[i] = new TrackSample
                {
                    Position = curr,
                    Tangent = tangent,
                    OutwardNormal = outwardNormal,
                    InwardNormal = inwardNormal,
                    ArcLength = runningS,
                    Curvature = rawCurvature
                };
            }

            totalPerimeter = runningS + Vector3.Distance(cleaned[n - 1], cleaned[0]);

            float[] smoothed = new float[n];
            for (int i = 0; i < n; i++)
            {
                int prev = (i - 1 + n) % n;
                int next = (i + 1) % n;
                smoothed[i] = 0.25f * samples[prev].Curvature + 0.50f * samples[i].Curvature + 0.25f * samples[next].Curvature;
            }
            for (int i = 0; i < n; i++)
            {
                samples[i].Curvature = smoothed[i];
            }

            return samples;
        }

        private static Vector3 TransformTrackPoint2D(Vector2 pt, Transform basis)
        {
            return basis.TransformPoint(new Vector3(pt.x, 0f, pt.y));
        }

        private static int FindHighestCurvatureIndex(TrackSample[] samples, float avoidArcS, float avoidRadius)
        {
            int bestIdx = -1;
            float bestCurv = -1f;
            float perimeter = samples[samples.Length - 1].ArcLength +
                              Vector3.Distance(samples[samples.Length - 1].Position, samples[0].Position);

            for (int i = 0; i < samples.Length; i++)
            {
                if (avoidArcS >= 0f && avoidRadius > 0f)
                {
                    float arcDist = CircularArcDistance(samples[i].ArcLength, avoidArcS, perimeter);
                    if (arcDist < avoidRadius) continue;
                }

                if (samples[i].Curvature > bestCurv)
                {
                    bestCurv = samples[i].Curvature;
                    bestIdx = i;
                }
            }

            return bestIdx >= 0 ? bestIdx : 0;
        }

        private static int FindBestStraightIndex(TrackSample[] samples, float perimeter, float startArcS, float avoidStartRadius)
        {
            int n = samples.Length;
            int bestIdx = 0;
            float bestScore = float.MaxValue;

            for (int i = 0; i < n; i++)
            {
                int prev = (i - 1 + n) % n;
                int next = (i + 1) % n;
                float localWindowCurv = (samples[prev].Curvature + samples[i].Curvature + samples[next].Curvature) / 3f;

                float distFromStart = CircularArcDistance(samples[i].ArcLength, startArcS, perimeter);
                float startPenalty = distFromStart < avoidStartRadius ? 2.5f : 0f;

                float score = localWindowCurv + startPenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        private static void FindLongestStraightSegment(
            TrackSample[] samples,
            float perimeter,
            int fallbackCenterIdx,
            out float startArcS,
            out float endArcS,
            out float midArcS)
        {
            int n = samples.Length;
            float minCurv = float.MaxValue;
            float maxCurv = 0f;
            for (int i = 0; i < n; i++)
            {
                if (samples[i].Curvature < minCurv) minCurv = samples[i].Curvature;
                if (samples[i].Curvature > maxCurv) maxCurv = samples[i].Curvature;
            }

            float straightThreshold = Mathf.Clamp(minCurv + ((maxCurv - minCurv) * 0.25f), 0.12f, 0.65f);
            bool[] isStraight = new bool[n];
            int straightCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (samples[i].Curvature <= straightThreshold)
                {
                    isStraight[i] = true;
                    straightCount++;
                }
            }

            if (straightCount == 0 || straightCount == n)
            {
                float fallbackMid = samples[Mathf.Clamp(fallbackCenterIdx, 0, n - 1)].ArcLength;
                float halfSpan = Mathf.Clamp(perimeter * 0.14f, 0.65f, 2.2f);
                startArcS = PositiveMod(fallbackMid - halfSpan, perimeter);
                endArcS = PositiveMod(fallbackMid + halfSpan, perimeter);
                midArcS = fallbackMid;
                return;
            }

            // Start scan immediately after a non-straight sample so circular runs aren't split across index 0
            int scanStart = 0;
            for (int i = 0; i < n; i++)
            {
                if (!isStraight[i])
                {
                    scanStart = (i + 1) % n;
                    break;
                }
            }

            float bestRunLen = -1f;
            float bestStartArcS = samples[fallbackCenterIdx].ArcLength;
            float bestMidArcS = bestStartArcS;

            int offset = 0;
            while (offset < n)
            {
                int idx = (scanStart + offset) % n;
                if (!isStraight[idx])
                {
                    offset++;
                    continue;
                }

                int runStartIdx = idx;
                float runLen = 0f;
                int runEndIdx = idx;

                while (offset < n)
                {
                    int cur = (scanStart + offset) % n;
                    if (!isStraight[cur]) break;
                    int next = (cur + 1) % n;
                    runLen += Vector3.Distance(samples[cur].Position, samples[next].Position);
                    runEndIdx = cur;
                    offset++;
                }

                if (runLen > bestRunLen && runEndIdx != runStartIdx)
                {
                    bestRunLen = runLen;
                    bestStartArcS = samples[runStartIdx].ArcLength;
                    bestMidArcS = PositiveMod(bestStartArcS + (runLen * 0.5f), perimeter);
                }
            }

            if (bestRunLen < 0.6f)
            {
                float fallbackMid = samples[Mathf.Clamp(fallbackCenterIdx, 0, n - 1)].ArcLength;
                float halfSpan = Mathf.Clamp(perimeter * 0.14f, 0.65f, 2.2f);
                startArcS = PositiveMod(fallbackMid - halfSpan, perimeter);
                endArcS = PositiveMod(fallbackMid + halfSpan, perimeter);
                midArcS = fallbackMid;
                return;
            }

            float clampedLen = Mathf.Clamp(bestRunLen, 1.0f, perimeter * 0.40f);
            float halfClamped = clampedLen * 0.5f;
            startArcS = PositiveMod(bestMidArcS - halfClamped, perimeter);
            endArcS = PositiveMod(bestMidArcS + halfClamped, perimeter);
            midArcS = bestMidArcS;
        }

        private static int FindWellSpacedInnerIndex(TrackSample[] innerSamples, float innerPerimeter, float infieldCornerArcS, Vector3 straightWorldPos)
        {
            int n = innerSamples.Length;
            int bestIdx = 0;
            float bestScore = float.MaxValue;
            float minCornerSep = Mathf.Max(0.35f, innerPerimeter * 0.20f);

            for (int i = 0; i < n; i++)
            {
                float sep = CircularArcDistance(innerSamples[i].ArcLength, infieldCornerArcS, innerPerimeter);
                float sepPenalty = sep < minCornerSep ? 5f : 0f;

                float distToStraight = Vector3.Distance(innerSamples[i].Position, straightWorldPos);
                float score = innerSamples[i].Curvature * 1.5f + distToStraight * 0.15f + sepPenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        private static int FindNearestSampleIndex(TrackSample[] samples, Vector3 worldPos)
        {
            int bestIdx = 0;
            float bestDistSq = float.MaxValue;
            for (int i = 0; i < samples.Length; i++)
            {
                Vector3 d = samples[i].Position - worldPos;
                d.y = 0f;
                float sq = d.sqrMagnitude;
                if (sq < bestDistSq)
                {
                    bestDistSq = sq;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private static TrackSample SampleLoopAtArcLength(TrackSample[] samples, float perimeter, float targetArcS)
        {
            int n = samples.Length;
            float s = PositiveMod(targetArcS, perimeter);

            for (int i = 0; i < n; i++)
            {
                int next = (i + 1) % n;
                float s0 = samples[i].ArcLength;
                float s1 = next == 0 ? perimeter : samples[next].ArcLength;

                if (s >= s0 && s <= s1)
                {
                    float segLen = Mathf.Max(0.0001f, s1 - s0);
                    float t = Mathf.Clamp01((s - s0) / segLen);

                    Vector3 tangent = Vector3.Slerp(samples[i].Tangent, samples[next].Tangent, t);
                    tangent.y = 0f;
                    tangent = tangent.sqrMagnitude > 0.0001f ? tangent.normalized : samples[i].Tangent;

                    Vector3 outward = Vector3.Slerp(samples[i].OutwardNormal, samples[next].OutwardNormal, t);
                    outward.y = 0f;
                    outward = outward.sqrMagnitude > 0.0001f ? outward.normalized : samples[i].OutwardNormal;

                    return new TrackSample
                    {
                        Position = Vector3.Lerp(samples[i].Position, samples[next].Position, t),
                        Tangent = tangent,
                        OutwardNormal = outward,
                        InwardNormal = -outward,
                        ArcLength = s,
                        Curvature = Mathf.Lerp(samples[i].Curvature, samples[next].Curvature, t)
                    };
                }
            }

            return samples[0];
        }

        private float ComputeForwardArcDistance(float fromArcS, float toArcS)
        {
            if (_outerPerimeter <= 0.001f) return 0f;
            float rawDelta = (toArcS - fromArcS) * _drivingSign;
            return PositiveMod(rawDelta, _outerPerimeter);
        }

        private static float CircularArcDistance(float a, float b, float perimeter)
        {
            if (perimeter <= 0.001f) return Mathf.Abs(a - b);
            float diff = Mathf.Abs(a - b) % perimeter;
            return Mathf.Min(diff, perimeter - diff);
        }

        private static float PositiveMod(float value, float modulus)
        {
            if (modulus <= 0.0001f) return 0f;
            float r = value % modulus;
            return r < 0f ? r + modulus : r;
        }

        private static float NormalizePitch(float eulerX)
        {
            return eulerX > 180f ? eulerX - 360f : eulerX;
        }

        private static Transform FindDeepChildByName(Transform parent, string targetName)
        {
            if (parent == null) return null;
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (child.name == targetName) return child;
                Transform found = FindDeepChildByName(child, targetName);
                if (found != null) return found;
            }
            return null;
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Dynamic Networked Race Car Discovery & Kinematics
        // ──────────────────────────────────────────────────────────────────────────

        private void RefreshTrackedCars()
        {
            _seenBuffer.Clear();
            float now = Time.unscaledTime;

            CarState[] carStates = FindObjectsByType<CarState>(FindObjectsInactive.Exclude);
            for (int i = 0; i < carStates.Length; i++)
            {
                CarState cs = carStates[i];
                if (!IsCarStateActive(cs)) continue;

                bool isGhost = cs.GetComponent<GhostCarSpawnManager>() != null
                    || cs.name.IndexOf("Ghost", StringComparison.OrdinalIgnoreCase) >= 0;
                RegisterOrTouchCar(cs.transform, cs, cs.Object, isGhost, now);
            }

            if (_seenBuffer.Count == 0)
            {
                LiveCarSpawnManager[] liveCars = FindObjectsByType<LiveCarSpawnManager>(FindObjectsInactive.Exclude);
                for (int i = 0; i < liveCars.Length; i++)
                {
                    if (liveCars[i] != null && liveCars[i].gameObject.activeInHierarchy)
                    {
                        RegisterOrTouchCar(liveCars[i].transform, null, liveCars[i].Object, isGhost: false, now);
                    }
                }

                SimulatedCarSpawnManager[] simCars = FindObjectsByType<SimulatedCarSpawnManager>(FindObjectsInactive.Exclude);
                for (int i = 0; i < simCars.Length; i++)
                {
                    if (simCars[i] != null && simCars[i].gameObject.activeInHierarchy)
                    {
                        RegisterOrTouchCar(simCars[i].transform, null, simCars[i].Object, isGhost: false, now);
                    }
                }

                GhostCarSpawnManager[] ghostCars = FindObjectsByType<GhostCarSpawnManager>(FindObjectsInactive.Exclude);
                for (int i = 0; i < ghostCars.Length; i++)
                {
                    if (ghostCars[i] != null && ghostCars[i].gameObject.activeInHierarchy)
                    {
                        RegisterOrTouchCar(ghostCars[i].transform, null, ghostCars[i].Object, isGhost: true, now);
                    }
                }
            }

            for (int i = _trackedCars.Count - 1; i >= 0; i--)
            {
                TrackedCar tc = _trackedCars[i];
                if (tc == null || tc.Transform == null || !tc.Transform.gameObject.activeInHierarchy || tc.LastSeenTime < now - 0.05f)
                {
                    if (tc != null && tc.Transform != null)
                    {
                        _carLookup.Remove(tc.Transform);
                    }
                    _trackedCars.RemoveAt(i);
                }
            }
        }

        private void RegisterOrTouchCar(Transform tf, CarState carState, NetworkObject netObj, bool isGhost, float now)
        {
            if (tf == null) return;
            _seenBuffer.Add(tf);

            if (!_carLookup.TryGetValue(tf, out TrackedCar tracked))
            {
                tracked = new TrackedCar
                {
                    Transform = tf,
                    CarState = carState,
                    NetworkObject = netObj,
                    IsGhost = isGhost,
                    LastPosition = tf.position,
                    HasPreviousPosition = true,
                    LastSeenTime = now,
                    LastShakeTriggerTime = -10f
                };
                _carLookup[tf] = tracked;
                _trackedCars.Add(tracked);
            }
            else
            {
                tracked.CarState = carState;
                tracked.NetworkObject = netObj;
                tracked.IsGhost = isGhost;
                tracked.LastSeenTime = now;
            }
        }

        private void UpdateTrackedCarKinematics(float dt)
        {
            _leadCar = null;
            _activeCarCount = 0;
            Vector3 centroidAccum = Vector3.zero;
            TrackedCar bestNonGhost = null;
            float bestNonGhostScore = -1f;
            TrackedCar bestGhost = null;
            float bestGhostScore = -1f;

            float invDt = 1f / Mathf.Max(0.0001f, dt);
            float velAlpha = 1f - Mathf.Exp(-10f * dt);

            for (int i = _trackedCars.Count - 1; i >= 0; i--)
            {
                TrackedCar car = _trackedCars[i];
                if (car == null || car.Transform == null || !car.Transform.gameObject.activeInHierarchy)
                {
                    if (car != null && car.Transform != null) _carLookup.Remove(car.Transform);
                    _trackedCars.RemoveAt(i);
                    continue;
                }

                if (car.CarState != null && !IsCarStateActive(car.CarState))
                {
                    continue;
                }

                Vector3 pos = car.Transform.position;
                if (car.HasPreviousPosition)
                {
                    Vector3 instantVel = (pos - car.LastPosition) * invDt;
                    instantVel.y = 0f;
                    if (instantVel.sqrMagnitude < 324f)
                    {
                        car.SmoothedVelocity = Vector3.Lerp(car.SmoothedVelocity, instantVel, velAlpha);
                    }
                }

                car.LastPosition = pos;
                car.HasPreviousPosition = true;
                car.Speed = car.SmoothedVelocity.magnitude;

                if (_outerSamples != null && _outerSamples.Length >= 3)
                {
                    int nearestIdx = FindNearestSampleIndex(_outerSamples, pos);
                    car.TrackArcS = _outerSamples[nearestIdx].ArcLength;

                    if (!_drivingDirectionLockedFromCars && car.Speed > 0.20f)
                    {
                        float dot = Vector3.Dot(car.SmoothedVelocity / car.Speed, _outerSamples[nearestIdx].Tangent);
                        if (Mathf.Abs(dot) > 0.45f)
                        {
                            _drivingDirectionConfidence += Mathf.Sign(dot) * dt;
                            if (Mathf.Abs(_drivingDirectionConfidence) >= 0.45f)
                            {
                                int detectedSign = _drivingDirectionConfidence >= 0f ? 1 : -1;
                                _drivingDirectionLockedFromCars = true;
                                if (detectedSign != _drivingSign)
                                {
                                    _drivingSign = detectedSign;
                                    RebuildBroadcastStationsAndXrPerches();
                                    Debug.Log($"[NascarBroadcastDirector] Auto-aligned driving direction from car velocity -> drivingSign={_drivingSign}.");
                                }
                            }
                        }
                    }
                }

                _activeCarCount++;
                centroidAccum += pos;

                float score = car.Speed + (car.Speed > 0.10f ? 2.0f : 0f);
                if (!car.IsGhost)
                {
                    // Prioritize SimCar_0 during Turn 0 (House AI) and multi-turn human runs so watch cameras lock cleanly onto SimCar_0
                    if (string.Equals(car.Transform.name, "SimCar_0", StringComparison.OrdinalIgnoreCase))
                    {
                        score += 5.0f;
                    }

                    if (score > bestNonGhostScore)
                    {
                        bestNonGhostScore = score;
                        bestNonGhost = car;
                    }
                }
                else if (score > bestGhostScore)
                {
                    bestGhostScore = score;
                    bestGhost = car;
                }
            }

            _leadCar = bestNonGhost ?? bestGhost;
            _packCentroid = _activeCarCount > 0 ? (centroidAccum / _activeCarCount) : _trackCenterWorld;

            // Populate chasing cars list for 30% multi-car target selection and SplitterNoseCam
            _chasingCars.Clear();
            if (_leadCar != null)
            {
                for (int i = 0; i < _trackedCars.Count; i++)
                {
                    TrackedCar c = _trackedCars[i];
                    if (c == null || c == _leadCar || c.Transform == null || !c.Transform.gameObject.activeInHierarchy) continue;
                    if (c.CarState != null && !IsCarStateActive(c.CarState)) continue;
                    _chasingCars.Add(c);
                }
            }
        }

        private Vector3 GetPrimaryCarFocusPoint(bool blendPack)
        {
            TrackedCar target = GetCurrentTargetCar();
            if (target == null || target.Transform == null)
            {
                return _trackCenterWorld + Vector3.up * 0.05f;
            }

            Vector3 targetPos = target.Transform.position;
            Vector3 focus = blendPack && _activeCarCount > 1
                ? Vector3.Lerp(targetPos, _packCentroid, 0.35f)
                : targetPos;
            focus.y += 0.05f;
            return focus;
        }

        private static bool IsCarStateActive(CarState cs)
        {
            if (cs == null || !cs.gameObject.activeInHierarchy) return false;
            if (cs.Object != null && cs.Object.IsValid)
            {
                return cs.IsActive;
            }
            return true;
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Scene / Runner / Phase / HUD Resolution
        // ──────────────────────────────────────────────────────────────────────────

        private bool IsDirectorEligible()
        {
            if (forceDirectorActive) return true;
            if (activateAutomaticallyInSpectatorMode && GRLClientRole.IsSpectator) return true;
            if (autoActivateWhenNoLocalCarAuthority && _isForcedChampionshipSpectator) return true;
            if (_localPlayerHasCarInputAuthority && _driverTvCamOptIn) return true;
            return false;
        }

        private bool ShouldShowDriverTvToggle()
        {
            return !GRLClientRole.IsSpectator
                && !forceDirectorActive
                && !_isForcedChampionshipSpectator
                && _localPlayerHasCarInputAuthority
                && !_isImmersiveXrActive;
        }

        private NetworkRunner ResolveActiveRunner()
        {
            if (_cachedRunner != null && _cachedRunner.IsRunning)
            {
                return _cachedRunner;
            }

            if (trackVisualsManager != null && trackVisualsManager.Runner != null && trackVisualsManager.Runner.IsRunning)
            {
                _cachedRunner = trackVisualsManager.Runner;
                return _cachedRunner;
            }

            if (raceAnimationController != null && raceAnimationController.Runner != null && raceAnimationController.Runner.IsRunning)
            {
                _cachedRunner = raceAnimationController.Runner;
                return _cachedRunner;
            }

            NetworkRunner found = FindAnyObjectByType<NetworkRunner>();
            if (found != null && found.IsRunning)
            {
                _cachedRunner = found;
                return _cachedRunner;
            }

            return null;
        }

        private bool IsAITurnActive()
        {
            if (raceAnimationController != null
                && raceAnimationController.Object != null
                && raceAnimationController.Object.IsValid
                && raceAnimationController.IsAITurn)
            {
                return true;
            }

            for (int i = 0; i < _trackedCars.Count; i++)
            {
                TrackedCar tc = _trackedCars[i];
                if (tc == null || tc.Transform == null) continue;
                CarInputManagerLive inputMgr = tc.Transform.GetComponent<CarInputManagerLive>();
                if (inputMgr != null && inputMgr.Object != null && inputMgr.Object.IsValid && inputMgr.IsAIControlled)
                {
                    return true;
                }
            }

            return false;
        }

        private void UpdateLocalAuthorityAndForcedSpectatorState(float dt)
        {
            NetworkRunner runner = ResolveActiveRunner();
            if (runner == null || !runner.IsRunning || runner.IsServer)
            {
                _runningClientElapsed = 0f;
                _localPlayerHasCarInputAuthority = false;
                _hadLocalCarInputAuthority = false;
                _isForcedChampionshipSpectator = false;
                return;
            }

            _runningClientElapsed += dt;
            bool isAiTurn = IsAITurnActive();
            Transform localCarTransform = null;
            bool hasLocalAuth = !isAiTurn && HasLocalPlayerVehicleInputAuthority(runner, out localCarTransform);
            _localPlayerHasCarInputAuthority = hasLocalAuth;

            if (GRLClientRole.IsSpectator)
            {
                _isForcedChampionshipSpectator = false;
                _hadLocalCarInputAuthority = false;
                return;
            }

            if (_localPlayerHasCarInputAuthority)
            {
                // Local player owns SimCar_0 / LiveCar -> immediately release Broadcast Director and switch camera behind SimCar_0 facing start lights
                bool justAcquiredAuthority = !_hadLocalCarInputAuthority;
                _isForcedChampionshipSpectator = false;
                _loggedForcedSpectatorActivation = false;

                if (justAcquiredAuthority)
                {
                    _driverTvCamOptIn = false;
                    ReleaseCameraControl();
                    RefreshHudVisibilityAndState(force: true);

                    if (DynamicCameraFollow.Instance != null && localCarTransform != null)
                    {
                        DynamicCameraFollow.Instance.EnterDriverBehindCarStartCamera(localCarTransform, snapImmediate: true);
                    }

                    Debug.Log($"[NascarBroadcastDirector] SimCar_0 InputAuthority transferred to LocalPlayer ({runner.LocalPlayer}) -> released broadcast camera to behind-car driver view.");
                }
            }
            else if (autoActivateWhenNoLocalCarAuthority)
            {
                // During Turn 0 (House AI) or while another player is driving (!SimCar_0.HasInputAuthority),
                // engage broadcast watch immediately on AI/active turns (or after grace delay otherwise) so browser/mobile players watch SimCar_0 cleanly.
                bool activeMultiTurnWatch = isAiTurn
                    || (raceAnimationController != null
                        && raceAnimationController.Object != null
                        && raceAnimationController.Object.IsValid
                        && (raceAnimationController.ActiveTurnIndex >= 1 || raceAnimationController.ActiveDriverPlayerId >= 0));

                if (activeMultiTurnWatch || _runningClientElapsed >= forcedSpectatorGraceSeconds)
                {
                    _isForcedChampionshipSpectator = true;
                    if (!_loggedForcedSpectatorActivation)
                    {
                        _loggedForcedSpectatorActivation = true;
                        int activeTurnForLog = (raceAnimationController != null
                            && raceAnimationController.Object != null
                            && raceAnimationController.Object.IsValid)
                            ? raceAnimationController.ActiveTurnIndex
                            : 0;
                        Debug.Log(
                            $"[NascarBroadcastDirector] LocalPlayer ({runner.LocalPlayer}) watching Turn {activeTurnForLog} " +
                            $"(isAiTurn={isAiTurn}, no local HasInputAuthority) -> activating watch broadcast mode following SimCar_0.");
                    }
                }
            }

            _hadLocalCarInputAuthority = _localPlayerHasCarInputAuthority;
        }

        private bool HasLocalPlayerVehicleInputAuthority(NetworkRunner runner, out Transform localCarTransform)
        {
            localCarTransform = null;

            if (PlayerInputProvider.TryGetLocalActiveDriverCar(out Transform providerCar))
            {
                localCarTransform = providerCar;
                return true;
            }

            PlayerRef localPlayer = runner != null ? runner.LocalPlayer : PlayerRef.None;

            CarState[] states = FindObjectsByType<CarState>(FindObjectsInactive.Exclude);
            for (int i = 0; i < states.Length; i++)
            {
                CarState cs = states[i];
                if (cs == null || cs.Object == null || !cs.Object.IsValid) continue;
                bool ownsInput = cs.Object.HasInputAuthority || (localPlayer != PlayerRef.None && cs.Object.InputAuthority == localPlayer);
                if (ownsInput && cs.IsActive)
                {
                    CarInputManagerLive inputMgr = cs.GetComponent<CarInputManagerLive>();
                    if (inputMgr != null && inputMgr.Object != null && inputMgr.Object.IsValid && inputMgr.IsAIControlled) continue;
                    localCarTransform = cs.transform;
                    return true;
                }
            }

            SimulatedCarSpawnManager[] simCars = FindObjectsByType<SimulatedCarSpawnManager>(FindObjectsInactive.Exclude);
            for (int i = 0; i < simCars.Length; i++)
            {
                SimulatedCarSpawnManager sc = simCars[i];
                if (sc == null || sc.Object == null || !sc.Object.IsValid) continue;
                bool ownsInput = sc.Object.HasInputAuthority || (localPlayer != PlayerRef.None && sc.Object.InputAuthority == localPlayer);
                if (ownsInput && sc.gameObject.activeInHierarchy)
                {
                    CarState cs = sc.GetComponent<CarState>();
                    CarInputManagerLive inputMgr = sc.GetComponent<CarInputManagerLive>();
                    bool isActiveOk = cs == null || (cs.Object != null && cs.Object.IsValid && cs.IsActive);
                    bool isAiControlled = inputMgr != null && inputMgr.Object != null && inputMgr.Object.IsValid && inputMgr.IsAIControlled;
                    if (isActiveOk && !isAiControlled)
                    {
                        localCarTransform = sc.transform;
                        return true;
                    }
                }
            }

            LiveCarSpawnManager[] liveCars = FindObjectsByType<LiveCarSpawnManager>(FindObjectsInactive.Exclude);
            for (int i = 0; i < liveCars.Length; i++)
            {
                LiveCarSpawnManager lc = liveCars[i];
                if (lc == null || lc.Object == null || !lc.Object.IsValid) continue;
                bool ownsInput = lc.Object.HasInputAuthority || (localPlayer != PlayerRef.None && lc.Object.InputAuthority == localPlayer);
                if (ownsInput && lc.gameObject.activeInHierarchy)
                {
                    CarState cs = lc.GetComponent<CarState>();
                    CarInputManagerLive inputMgr = lc.GetComponent<CarInputManagerLive>();
                    bool isActiveOk = cs == null || (cs.Object != null && cs.Object.IsValid && cs.IsActive);
                    bool isAiControlled = inputMgr != null && inputMgr.Object != null && inputMgr.Object.IsValid && inputMgr.IsAIControlled;
                    if (isActiveOk && !isAiControlled)
                    {
                        localCarTransform = lc.transform;
                        return true;
                    }
                }
            }

            return false;
        }

        private bool IsRunningOnAuthoritativeServer()
        {
            if (_cachedRunner != null && _cachedRunner.IsRunning && _cachedRunner.IsServer)
            {
                return true;
            }
            if (trackVisualsManager != null && trackVisualsManager.Runner != null && trackVisualsManager.Runner.IsServer)
            {
                return true;
            }
            if (raceAnimationController != null && raceAnimationController.Runner != null && raceAnimationController.Runner.IsServer)
            {
                return true;
            }
            return false;
        }

        private BroadcastPhase ResolveBroadcastPhase()
        {
            if (raceAnimationController != null && raceAnimationController.Object != null && raceAnimationController.Object.IsValid)
            {
                RaceAnimationController.RaceStateBools states = raceAnimationController.AnimationStates;
                if (states.IsFinished) return BroadcastPhase.Finished;
                if (states.IsInProgress) return BroadcastPhase.InProgress;

                // Promo_Shorts_Reel pre-race hero beat on staged car (strictly 2D; defers during Countdown/FinalCountdown so start lights stay clear)
                if ((states.IsPreRace || states.IsAcceptingContestants)
                    && activeScheme == BroadcastScheme.Promo_Shorts_Reel
                    && !_isImmersiveXrActive
                    && autoTvEnabled
                    && _stationsBuilt
                    && _leadCar != null)
                {
                    return BroadcastPhase.PromoPreBeat;
                }

                if (states.IsPreRace || states.IsAcceptingContestants || states.IsCountdown || states.IsFinalCountdown || states.IsScheduled)
                {
                    return BroadcastPhase.PreRaceDefer;
                }
            }

            if (_stationsBuilt && _leadCar != null)
            {
                if (_leadCar.Speed > 0.25f) return BroadcastPhase.InProgress;
                if (activeScheme == BroadcastScheme.Promo_Shorts_Reel && !_isImmersiveXrActive && autoTvEnabled)
                {
                    return BroadcastPhase.PromoPreBeat;
                }
            }

            return BroadcastPhase.PreRaceDefer;
        }

        private void ResolveCameraReference()
        {
            if (targetCamera == null || !targetCamera.isActiveAndEnabled)
            {
                targetCamera = GetComponent<Camera>();
                if (targetCamera == null || !targetCamera.isActiveAndEnabled)
                {
                    targetCamera = Camera.main ?? FindAnyObjectByType<Camera>();
                }
            }

            if (targetCamera != null && !_hasSavedCameraDefaults)
            {
                _defaultCameraFov = targetCamera.fieldOfView;
                _defaultCameraNearClip = targetCamera.nearClipPlane;
                _hasSavedCameraDefaults = true;
            }
        }

        private void ResolveSceneManagers()
        {
            if (trackVisualsManager == null)
            {
                trackVisualsManager = FindAnyObjectByType<GRLTrackVisualsManagerV2>(FindObjectsInactive.Include);
            }

            if (raceAnimationController == null)
            {
                raceAnimationController = FindAnyObjectByType<RaceAnimationController>(FindObjectsInactive.Include);
            }

            if (postDrawCameraController == null)
            {
                postDrawCameraController = FindAnyObjectByType<PostDrawCameraFramingController>(FindObjectsInactive.Include);
            }

            if (raceTrackShellTransform == null && trackVisualsManager != null)
            {
                raceTrackShellTransform = trackVisualsManager.transform;
            }
        }

        private Transform ResolveTrackTransformBasis()
        {
            Transform shell = raceTrackShellTransform != null
                ? raceTrackShellTransform
                : (trackVisualsManager != null ? trackVisualsManager.transform : null);

            if (shell == null) return null;

            Transform visualsRoot = shell.Find("TrackVisualsRoot");
            return visualsRoot != null ? visualsRoot : shell;
        }

        private void RestoreCameraProjectionDefaults()
        {
            if (targetCamera != null && _hasSavedCameraDefaults && !XRSettings.isDeviceActive && !IsWebXrImmersiveActive())
            {
                targetCamera.fieldOfView = _defaultCameraFov;
                targetCamera.nearClipPlane = _defaultCameraNearClip;
            }
        }

        private void ReleaseCameraControl()
        {
            if (!_isActivelyControllingCamera) return;
            _isActivelyControllingCamera = false;
            _shakeRemaining = 0f;
            RestoreCameraProjectionDefaults();
        }

        private void HandleClientRoleChanged(GRLClientRole.Role _)
        {
            if (!IsDirectorEligible())
            {
                ReleaseCameraControl();
                SetAllHudsHidden();
            }
            else
            {
                RefreshHudVisibilityAndState(force: true);
            }
        }

        private void HandleHotkeys()
        {
            if (Keyboard.current == null || IsTextInputFocused()) return;

            Keyboard kb = Keyboard.current;

            if (kb.hKey.wasPressedThisFrame)
            {
                ToggleHudVisibility();
                return;
            }

            if (kb.rKey.wasPressedThisFrame)
            {
                RerollRandomCut();
                return;
            }

            if (_isImmersiveXrActive)
            {
                // XR Safety Guard: strictly stationary snap-cut XR Spectator Perches only
                if (kb.digit1Key.wasPressedThisFrame || kb.numpad1Key.wasPressedThisFrame)
                    SelectXrPerch(XrSpectatorPerch.StartFinishWallPerch, disableAutoTv: true);
                else if (kb.digit2Key.wasPressedThisFrame || kb.numpad2Key.wasPressedThisFrame)
                    SelectXrPerch(XrSpectatorPerch.TurnApexTowerPerch, disableAutoTv: true);
                else if (kb.digit3Key.wasPressedThisFrame || kb.numpad3Key.wasPressedThisFrame)
                    SelectXrPerch(XrSpectatorPerch.InfieldApronLowPerch, disableAutoTv: true);
                else if (kb.digit4Key.wasPressedThisFrame || kb.numpad4Key.wasPressedThisFrame)
                    SelectXrPerch(XrSpectatorPerch.BackstretchBarrierPerch, disableAutoTv: true);
                return;
            }

            if (kb.tabKey.wasPressedThisFrame)
            {
                CycleBroadcastScheme();
                return;
            }

            // Manual override for all 12 parametric shots: [1]-[9], [0], [-], [=], plus [F] Free Orbit
            if (kb.digit1Key.wasPressedThisFrame || kb.numpad1Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.ApexBlimpCrane, disableAutoTv: true);
            else if (kb.digit2Key.wasPressedThisFrame || kb.numpad2Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.FenceWhipFlyBy, disableAutoTv: true);
            else if (kb.digit3Key.wasPressedThisFrame || kb.numpad3Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.SaferWallRailDolly, disableAutoTv: true);
            else if (kb.digit4Key.wasPressedThisFrame || kb.numpad4Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.ApronGopherCam, disableAutoTv: true);
            else if (kb.digit5Key.wasPressedThisFrame || kb.numpad5Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.StartFinishSniper, disableAutoTv: true);
            else if (kb.digit6Key.wasPressedThisFrame || kb.numpad6Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.InfieldCornerPan, disableAutoTv: true);
            else if (kb.digit7Key.wasPressedThisFrame || kb.numpad7Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.RoofCam, disableAutoTv: true);
            else if (kb.digit8Key.wasPressedThisFrame || kb.numpad8Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.RearBumperTailgate, disableAutoTv: true);
            else if (kb.digit9Key.wasPressedThisFrame || kb.numpad9Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.SplitterNoseCam, disableAutoTv: true);
            else if (kb.digit0Key.wasPressedThisFrame || kb.numpad0Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.BackstretchCableCam, disableAutoTv: true);
            else if (kb.minusKey.wasPressedThisFrame || kb.numpadMinusKey.wasPressedThisFrame)
                SelectCameraMode(CameraMode.SideBySideBattleZoom, disableAutoTv: true);
            else if (kb.equalsKey.wasPressedThisFrame || kb.numpadPlusKey.wasPressedThisFrame)
                SelectCameraMode(CameraMode.MegalodonHero, disableAutoTv: true);
            else if (kb.fKey.wasPressedThisFrame)
                SelectCameraMode(CameraMode.FreeOrbit, disableAutoTv: true);
        }

        private void BindHudButtons(bool subscribe)
        {
            // 2D HUD bindings
            if (autoTvButton != null)
            {
                autoTvButton.onClick.RemoveListener(ToggleAutoTv);
                if (subscribe) autoTvButton.onClick.AddListener(ToggleAutoTv);
            }

            if (schemeCycleButton != null)
            {
                schemeCycleButton.onClick.RemoveListener(CycleBroadcastScheme);
                if (subscribe) schemeCycleButton.onClick.AddListener(CycleBroadcastScheme);
            }

            if (rerollCutButton != null)
            {
                rerollCutButton.onClick.RemoveListener(RerollRandomCut);
                if (subscribe) rerollCutButton.onClick.AddListener(RerollRandomCut);
            }

            if (hideHudButton != null)
            {
                hideHudButton.onClick.RemoveListener(ToggleHudVisibility);
                if (subscribe) hideHudButton.onClick.AddListener(ToggleHudVisibility);
            }

            if (driverTvCamToggleButton != null)
            {
                driverTvCamToggleButton.onClick.RemoveListener(ToggleDriverTvCam);
                if (subscribe) driverTvCamToggleButton.onClick.AddListener(ToggleDriverTvCam);
            }

            if (cameraButtons != null)
            {
                for (int i = 0; i < cameraButtons.Length; i++)
                {
                    Button btn = cameraButtons[i];
                    if (btn == null) continue;
                    int capturedIndex = i;
                    btn.onClick.RemoveAllListeners();
                    if (subscribe)
                    {
                        btn.onClick.AddListener(() => SelectCameraModeByIndex(capturedIndex));
                    }
                }
            }

            // XR World-Space Spatial Panel bindings
            if (xrSpatialAutoTvButton != null)
            {
                xrSpatialAutoTvButton.onClick.RemoveListener(ToggleAutoTv);
                if (subscribe) xrSpatialAutoTvButton.onClick.AddListener(ToggleAutoTv);
            }

            if (xrPerchButtons != null)
            {
                for (int i = 0; i < xrPerchButtons.Length; i++)
                {
                    Button btn = xrPerchButtons[i];
                    if (btn == null) continue;
                    int capturedPerch = i;
                    btn.onClick.RemoveAllListeners();
                    if (subscribe)
                    {
                        btn.onClick.AddListener(() => SelectXrPerchByIndex(capturedPerch));
                    }
                }
            }
        }

        private void SetAllHudsHidden()
        {
            Set2DHudVisible(false, showDriverToggle: false);
            SetXrSpatialHudVisible(false);
            CancelComfortFade();
        }

        private void Set2DHudVisible(bool showDock, bool showDriverToggle)
        {
            if (hudPanelRoot != null && hudPanelRoot.activeSelf != showDock)
            {
                hudPanelRoot.SetActive(showDock);
            }
            if (driverTvCamToggleButton != null && driverTvCamToggleButton.gameObject.activeSelf != showDriverToggle)
            {
                driverTvCamToggleButton.gameObject.SetActive(showDriverToggle);
            }
            bool needCanvas = showDock || showDriverToggle;
            if (hudCanvas != null && hudCanvas.enabled != needCanvas)
            {
                hudCanvas.enabled = needCanvas;
            }
        }

        private void SetXrSpatialHudVisible(bool visible)
        {
            if (xrSpatialPanelRoot != null && xrSpatialPanelRoot.activeSelf != visible)
            {
                xrSpatialPanelRoot.SetActive(visible);
            }
            if (xrSpatialHudCanvas != null && xrSpatialHudCanvas.enabled != visible)
            {
                xrSpatialHudCanvas.enabled = visible;
            }
        }

        private void RefreshHudVisibilityAndState(bool force)
        {
            bool eligible = IsDirectorEligible();
            bool showDriverToggle = ShouldShowDriverTvToggle() && !_hudHiddenByUser;

            if (!eligible && !showDriverToggle)
            {
                SetAllHudsHidden();
                return;
            }

            bool show2DDock = eligible && !_isImmersiveXrActive && !_hudHiddenByUser;
            bool showXrSpatial = eligible && _isImmersiveXrActive && _isActivelyControllingCamera && _stationsBuilt && !_hudHiddenByUser;

            Set2DHudVisible(show2DDock, showDriverToggle);
            SetXrSpatialHudVisible(showXrSpatial);

            if (showDriverToggle)
            {
                if (driverTvCamToggleImage != null)
                {
                    driverTvCamToggleImage.color = _driverTvCamOptIn ? HudBtnActiveColor : HudBtnIdleColor;
                }
                if (driverTvCamToggleLabel != null)
                {
                    driverTvCamToggleLabel.text = _driverTvCamOptIn ? "[TV Cam: ON]" : "[TV Cam]";
                }
            }

            if (show2DDock)
            {
                if (autoTvButtonImage != null)
                {
                    autoTvButtonImage.color = autoTvEnabled ? HudAutoOnColor : HudAutoOffColor;
                }
                if (autoTvButtonLabel != null)
                {
                    autoTvButtonLabel.text = autoTvEnabled ? "AUTO TV: ON" : "AUTO TV: OFF";
                }

                BroadcastSchemeProfile profile = GetActiveSchemeProfile();
                if (schemeCycleButtonImage != null)
                {
                    schemeCycleButtonImage.color = GetSchemeBadgeColor(activeScheme);
                }
                if (schemeCycleButtonLabel != null)
                {
                    string shortName = profile != null && !string.IsNullOrEmpty(profile.shortHudLabel)
                        ? profile.shortHudLabel
                        : activeScheme.ToString();
                    schemeCycleButtonLabel.text = $"[Tab] {shortName}";
                }

                if (cameraButtonImages != null)
                {
                    for (int i = 0; i < cameraButtonImages.Length; i++)
                    {
                        if (cameraButtonImages[i] == null) continue;
                        bool isSelected = _isActivelyControllingCamera && (int)_activeMode == i;
                        cameraButtonImages[i].color = isSelected ? HudBtnActiveColor : HudBtnIdleColor;
                    }
                }
                if (statusLabel != null)
                {
                    string nextStatus = Build2DStatusText();
                    if (force || nextStatus != _lastStatusText)
                    {
                        _lastStatusText = nextStatus;
                        statusLabel.text = nextStatus;
                    }
                }
            }

            if (showXrSpatial)
            {
                if (xrSpatialAutoTvButtonImage != null)
                {
                    xrSpatialAutoTvButtonImage.color = autoTvEnabled ? HudAutoOnColor : HudAutoOffColor;
                }
                if (xrSpatialAutoTvButtonLabel != null)
                {
                    xrSpatialAutoTvButtonLabel.text = autoTvEnabled ? "AUTO TV\nON" : "AUTO TV\nOFF";
                }
                if (xrPerchButtonImages != null)
                {
                    for (int i = 0; i < xrPerchButtonImages.Length; i++)
                    {
                        if (xrPerchButtonImages[i] == null) continue;
                        bool isSelected = (int)_activeXrPerch == i;
                        xrPerchButtonImages[i].color = isSelected ? HudBtnActiveColor : HudBtnIdleColor;
                    }
                }
                if (xrSpatialStatusLabel != null)
                {
                    string nextXrStatus = BuildXrStatusText();
                    if (force || nextXrStatus != _lastXrStatusText)
                    {
                        _lastXrStatusText = nextXrStatus;
                        xrSpatialStatusLabel.text = nextXrStatus;
                    }
                }
            }
        }

        private static Color GetSchemeBadgeColor(BroadcastScheme scheme)
        {
            switch (scheme)
            {
                case BroadcastScheme.Crank_It_Up:
                    return HudSchemeCrankColor;
                case BroadcastScheme.Promo_Shorts_Reel:
                    return HudSchemePromoColor;
                case BroadcastScheme.Tactical_PitWall:
                    return HudSchemeTacticalColor;
                case BroadcastScheme.FOX_Sunday_Live:
                default:
                    return HudSchemeLiveColor;
            }
        }

        private string Build2DStatusText()
        {
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            string schemeTag = profile != null && !string.IsNullOrEmpty(profile.displayName)
                ? profile.displayName
                : activeScheme.ToString();
            string vertTag = IsVerticalSafeFramingActive ? " • 9:16" : string.Empty;

            if (_lastPhase == BroadcastPhase.PreRaceDefer)
            {
                return $"SPECTATOR TV [{schemeTag}{vertTag}]  •  PRE-RACE / START LIGHTS";
            }

            if (_lastPhase == BroadcastPhase.PromoPreBeat)
            {
                return $"PROMO PRE-BEAT [{schemeTag}{vertTag}]  •  [=] MEGALODON HERO ORBIT";
            }

            if (_lastPhase == BroadcastPhase.Finished && autoTvEnabled)
            {
                if (activeScheme == BroadcastScheme.Promo_Shorts_Reel)
                {
                    return $"POST-RACE HERO [{schemeTag}{vertTag}]  •  [=] MEGALODON HERO ORBIT";
                }
                if (_finishedElapsed >= finishSniperHoldSeconds + finishHeroBeatSeconds
                    || (activeScheme == BroadcastScheme.Tactical_PitWall && _finishedElapsed >= finishSniperHoldSeconds))
                {
                    return $"SPECTATOR TV [{schemeTag}]  •  POST-RACE PODIUM ORBIT";
                }
            }

            string prefix = autoTvEnabled ? "AUTO TV" : "MANUAL";
            if (_activeMode == CameraMode.FreeOrbit)
            {
                return $"{prefix} [{schemeTag}{vertTag}]  •  [F] FREE ORBIT";
            }

            int idx = (int)_activeMode - 1;
            if (idx >= 0 && idx < _stations.Length && !string.IsNullOrEmpty(_stations[idx].DisplayName))
            {
                string keyTag = GetShotKeyHint(_activeMode);
                return $"{prefix} [{schemeTag}{vertTag}]  •  {keyTag} {_stations[idx].DisplayName}";
            }

            return $"{prefix} [{schemeTag}{vertTag}]  •  WAITING FOR TRACK";
        }

        private static string GetShotKeyHint(CameraMode mode)
        {
            switch (mode)
            {
                case CameraMode.BackstretchCableCam: return "[0]";
                case CameraMode.SideBySideBattleZoom: return "[-]";
                case CameraMode.MegalodonHero: return "[=]";
                case CameraMode.FreeOrbit: return "[F]";
                default: return $"[{(int)mode}]";
            }
        }

        private string BuildXrStatusText()
        {
            string prefix = autoTvEnabled ? "XR AUTO PERCH" : "XR MANUAL PERCH";
            int idx = (int)_activeXrPerch;
            if (idx >= 0 && idx < _xrPerches.Length && !string.IsNullOrEmpty(_xrPerches[idx].DisplayName))
            {
                return $"{prefix}  •  {_xrPerches[idx].DisplayName}";
            }
            return $"{prefix}  •  TRACKSIDE";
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

        private static void ClearUiSelection()
        {
            if (EventSystem.current != null)
            {
                EventSystem.current.SetSelectedGameObject(null);
            }
        }
    }
}
