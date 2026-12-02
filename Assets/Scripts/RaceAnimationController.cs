using Fusion;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using Racing.Playables;

public class RaceAnimationController : NetworkBehaviour
{
    [System.Serializable]
    public struct RaceStateBools : INetworkStruct
    {
        public NetworkBool IsScheduled;
        public NetworkBool IsPreRace;
        public NetworkBool IsAcceptingContestants;
        public NetworkBool IsCountdown;
        public NetworkBool IsFinalCountdown;
        public NetworkBool IsInProgress;
        public NetworkBool IsFinished;
    }

    [Networked] public RaceStateBools AnimationStates { get; set; }

    // The exact Fusion simulation time when the server changed the race state
    [Networked] public double StateStartTime { get; set; }

    private ChangeDetector _changes;

    [Header("Timeline Orchestrator")]
    [SerializeField] private PlayableDirector _sequenceDirector;

    [Header("Dynamic Race Graph & Start Lights")]
    [SerializeField] private DynamicRaceGraphManager _dynamicRaceGraphManager;
    [SerializeField] private StartLightLiftController _startLightLiftController;

    [Header("Pre-Race Timing Floor")]
    [Tooltip("Minimum enforced Pre-Race duration in seconds (always clamped to at least 15.0s).")]
    [SerializeField, Min(15f)] private double _minPreRaceDurationSeconds = PlayableTimeMath.DefaultMinPreRaceDurationSeconds;

    [Header("Cinematic Chunks (Playable Assets)")]
    [SerializeField] private PlayableAsset _preRaceChunk;
    [SerializeField] private PlayableAsset _acceptContestantsChunk;
    [SerializeField] private PlayableAsset _countdownChunk;
    [SerializeField] private PlayableAsset _finalCountdownChunk;
    [SerializeField] private PlayableAsset _inProgressChunk;

    // Local caches for the dynamic durations
    private int _preRaceSecs = 18;
    private int _acceptContestantsSecs = 60;
    private int _countdownSecs = 30;

    // State reconciliation tracking (prevents missed ChangeDetector updates or late-spawned track shells)
    private bool _hasAppliedState;
    private RacePhase _lastAppliedPhase = RacePhase.None;
    private bool _lastAppliedFinalCountdown;
    private double _lastAppliedStateStartTime = -1.0;
    private bool _lastApplyHadControllers;

    public int EffectivePreRaceSeconds => _preRaceSecs;

    private void OnValidate()
    {
        _minPreRaceDurationSeconds = PlayableTimeMath.ClampPreRaceFloor(_minPreRaceDurationSeconds);
    }

    public override void Spawned()
    {
        _changes = GetChangeDetector(ChangeDetector.Source.SnapshotFrom);
        _hasAppliedState = false;
        _lastAppliedPhase = RacePhase.None;
        _lastAppliedFinalCountdown = false;
        _lastAppliedStateStartTime = -1.0;
        _lastApplyHadControllers = false;

        // Retrieve the dynamic phase durations assigned by the session and enforce the Pre-Race floor
        double requestedPreRace = _preRaceSecs;
        if (Runner.SessionInfo.Properties.TryGetValue("preRaceSecs", out var preRaceProp))
            requestedPreRace = (int)preRaceProp;

        double effectivePreRace = PlayableTimeMath.EnforceMinPreRaceDuration(requestedPreRace, _minPreRaceDurationSeconds);
        _preRaceSecs = Mathf.CeilToInt((float)effectivePreRace);

        if (Runner.SessionInfo.Properties.TryGetValue("acceptContestantsSecs", out var acceptProp))
            _acceptContestantsSecs = acceptProp;

        if (Runner.SessionInfo.Properties.TryGetValue("countdownSecs", out var countdownProp))
            _countdownSecs = countdownProp;

        Debug.Log($"[RaceAnimationController] Loaded Dynamic Phase Durations -> PreRace: {_preRaceSecs}s (requested={requestedPreRace}s, floor={PlayableTimeMath.ClampPreRaceFloor(_minPreRaceDurationSeconds):F1}s) | Accept: {_acceptContestantsSecs}s | Countdown: {_countdownSecs}s");

        // LATE JOINER CATCH: Evaluate immediately upon entering the room (client-side only)
        EvaluateAndPlayCurrentState(force: true);
    }

    public override void Render()
    {
        if (Runner == null || Runner.IsServer) return;
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
        if (Object == null || !Object.IsValid) return;

        bool changeDetected = false;
        if (_changes != null)
        {
            foreach (string propertyName in _changes.DetectChanges(this))
            {
                if (propertyName == nameof(AnimationStates) || propertyName == nameof(StateStartTime))
                {
                    changeDetected = true;
                }
            }
        }

        RacePhase resolvedPhase = ResolveHighestPriorityPhase(AnimationStates, out bool isFinalCountdown);
        bool stateMismatch = !_hasAppliedState
            || resolvedPhase != _lastAppliedPhase
            || isFinalCountdown != _lastAppliedFinalCountdown
            || System.Math.Abs(StateStartTime - _lastAppliedStateStartTime) > 0.0001;

        // Also retry if RaceTrackShell / controllers were not yet spawned when Spawned() first ran
        bool needControllerRetry = !_lastApplyHadControllers && resolvedPhase != RacePhase.None;

        if (changeDetected || stateMismatch || needControllerRetry)
        {
            EvaluateAndPlayCurrentState(force: changeDetected || stateMismatch);
        }
    }

    /// <summary>
    /// Resolves the highest-precedence active race phase from AnimationStates.
    /// Checking latest phases first (Finished -> InProgress -> FinalCountdown -> ...) ensures
    /// a sticky earlier boolean flag can never mask IN_PROGRESS.
    /// </summary>
    private static RacePhase ResolveHighestPriorityPhase(RaceStateBools states, out bool isFinalCountdown)
    {
        isFinalCountdown = false;
        if (states.IsFinished) return RacePhase.Finished;
        if (states.IsInProgress) return RacePhase.InProgress;
        if (states.IsFinalCountdown)
        {
            isFinalCountdown = true;
            return RacePhase.Countdown;
        }
        if (states.IsCountdown) return RacePhase.Countdown;
        if (states.IsAcceptingContestants) return RacePhase.AcceptingContestants;
        if (states.IsPreRace) return RacePhase.PreRace;
        if (states.IsScheduled) return RacePhase.Scheduled;
        return RacePhase.None;
    }

    private void EvaluateAndPlayCurrentState(bool force = false)
    {
        // Client-side visual/camera/start-light transitions only (never execute on headless server)
        if (Runner == null || Runner.IsServer) return;
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
        if (Object == null || !Object.IsValid) return;

        RacePhase phase = ResolveHighestPriorityPhase(AnimationStates, out bool isFinalCountdown);
        bool controllersFound = SyncDynamicRaceGraphForCurrentState(phase, isFinalCountdown);

        _hasAppliedState = true;
        _lastAppliedPhase = phase;
        _lastAppliedFinalCountdown = isFinalCountdown;
        _lastAppliedStateStartTime = StateStartTime;
        _lastApplyHadControllers = controllersFound;

        if (force)
        {
            Debug.Log($"[RaceAnimationController] Client applied phase={phase} (finalCountdown={isFinalCountdown}) | stateStartTime={StateStartTime:F2}s | simTime={Runner.SimulationTime:F2}s | controllersFound={controllersFound}");
        }

        // Stop any previous timeline chunk on InProgress/Finished when no replacement chunk is configured,
        // preventing Hold post-extrapolation from pinning start lights or camera transforms.
        switch (phase)
        {
            case RacePhase.PreRace:
                PlaySyncedTimelineChunk(_preRaceChunk);
                break;
            case RacePhase.AcceptingContestants:
                PlaySyncedTimelineChunk(_acceptContestantsChunk);
                break;
            case RacePhase.Countdown:
                PlaySyncedTimelineChunk(isFinalCountdown ? _finalCountdownChunk : _countdownChunk);
                break;
            case RacePhase.InProgress:
                if (_inProgressChunk != null)
                {
                    PlaySyncedTimelineChunk(_inProgressChunk);
                }
                else
                {
                    StopSequenceDirector();
                }
                break;
            case RacePhase.Finished:
            case RacePhase.Scheduled:
            case RacePhase.None:
                StopSequenceDirector();
                break;
        }
    }

    private bool SyncDynamicRaceGraphForCurrentState(RacePhase phase, bool isFinalCountdown)
    {
        if (Runner == null || Runner.IsServer) return false;

        if (_dynamicRaceGraphManager == null)
        {
            _dynamicRaceGraphManager = FindComponentInOwnScene<DynamicRaceGraphManager>()
                ?? FindAnyObjectByType<DynamicRaceGraphManager>(FindObjectsInactive.Include);
        }

        double simTime = Runner.SimulationTime;

        if (_dynamicRaceGraphManager != null)
        {
            _dynamicRaceGraphManager.SetClockProvider(() => Runner != null ? Runner.SimulationTime : Time.timeAsDouble);

            switch (phase)
            {
                case RacePhase.Scheduled:
                    _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Scheduled, StateStartTime, simTime);
                    break;
                case RacePhase.PreRace:
                    _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.PreRace, StateStartTime, simTime, _preRaceSecs);
                    break;
                case RacePhase.AcceptingContestants:
                    _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.AcceptingContestants, StateStartTime, simTime, _acceptContestantsSecs);
                    break;
                case RacePhase.Countdown:
                    _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Countdown, StateStartTime, simTime, _countdownSecs, isFinalCountdown: isFinalCountdown);
                    break;
                case RacePhase.InProgress:
                    _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.InProgress, StateStartTime, simTime);
                    break;
                case RacePhase.Finished:
                    _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Finished, StateStartTime, simTime);
                    break;
            }
            return true;
        }

        // Fallback if no DynamicRaceGraphManager exists in the scene
        if (_startLightLiftController == null)
        {
            _startLightLiftController = FindComponentInOwnScene<StartLightLiftController>()
                ?? FindAnyObjectByType<StartLightLiftController>(FindObjectsInactive.Include);
        }

        if (_startLightLiftController != null)
        {
            switch (phase)
            {
                case RacePhase.Scheduled:
                    _startLightLiftController.ApplyRacePhase(RacePhase.Scheduled, StateStartTime, simTime);
                    break;
                case RacePhase.PreRace:
                    _startLightLiftController.ApplyRacePhase(RacePhase.PreRace, StateStartTime, simTime);
                    break;
                case RacePhase.AcceptingContestants:
                    _startLightLiftController.ApplyRacePhase(RacePhase.AcceptingContestants, StateStartTime, simTime);
                    break;
                case RacePhase.Countdown:
                    if (isFinalCountdown)
                    {
                        if (!_startLightLiftController.IsRaised || _startLightLiftController.IsHidden || _startLightLiftController.IsDropping)
                        {
                            _startLightLiftController.SnapRaised();
                        }
                        _startLightLiftController.SetBulbStateTrigger("FinalCountdown");
                    }
                    else
                    {
                        _startLightLiftController.ApplyRacePhase(RacePhase.Countdown, StateStartTime, simTime);
                    }
                    break;
                case RacePhase.InProgress:
                    _startLightLiftController.ApplyRacePhase(RacePhase.InProgress, StateStartTime, simTime);
                    break;
                case RacePhase.Finished:
                    _startLightLiftController.ApplyRacePhase(RacePhase.Finished, StateStartTime, simTime);
                    break;
            }
        }

        if (phase == RacePhase.InProgress)
        {
            bool lateJoin = PlayableTimeMath.ComputeElapsed(StateStartTime, simTime) > 0.25;
            var cameraController = FindComponentInOwnScene<PostDrawCameraFramingController>()
                ?? FindAnyObjectByType<PostDrawCameraFramingController>(FindObjectsInactive.Include);
            if (cameraController != null)
            {
                cameraController.EnterInProgressCarFollow(snapImmediate: lateJoin);
            }
            else if (DynamicCameraFollow.Instance != null)
            {
                DynamicCameraFollow.Instance.BeginInProgressFollow(snapImmediate: lateJoin);
            }
        }
        else if (phase == RacePhase.PreRace || phase == RacePhase.Scheduled || phase == RacePhase.None)
        {
            var cameraController = FindComponentInOwnScene<PostDrawCameraFramingController>()
                ?? FindAnyObjectByType<PostDrawCameraFramingController>(FindObjectsInactive.Include);
            if (cameraController != null)
            {
                cameraController.ResetFramingState();
            }
            else if (DynamicCameraFollow.Instance != null)
            {
                DynamicCameraFollow.Instance.StopInProgressFollow(clearTarget: true);
            }
        }

        return _startLightLiftController != null;
    }

    private T FindComponentInOwnScene<T>() where T : Component
    {
        if (!gameObject.scene.IsValid() || !gameObject.scene.isLoaded) return null;
        var roots = gameObject.scene.GetRootGameObjects();
        for (int i = 0; i < roots.Length; i++)
        {
            if (roots[i] == null) continue;
            T found = roots[i].GetComponentInChildren<T>(true);
            if (found != null) return found;
        }
        return null;
    }

    private void StopSequenceDirector()
    {
        if (_sequenceDirector != null && _sequenceDirector.state == PlayState.Playing)
        {
            _sequenceDirector.Stop();
        }
    }

    private void PlaySyncedTimelineChunk(PlayableAsset timelineChunk)
    {
        if (timelineChunk == null || _sequenceDirector == null) return;

        if (_sequenceDirector.state == PlayState.Playing)
        {
            _sequenceDirector.Stop();
        }

        _sequenceDirector.playableAsset = timelineChunk;

        // Calculate exact time elapsed since the server broadcast the state change
        double elapsedTime = Runner.SimulationTime - StateStartTime;
        if (elapsedTime < 0) elapsedTime = 0;

        // 1. If the late-joiner missed the cinematic entirely, snap to the final visual state
        if (elapsedTime >= timelineChunk.duration)
        {
            Debug.Log($"[Playables] Chunk {timelineChunk.name} already finished. Snapping to final holding frame.");

            _sequenceDirector.time = timelineChunk.duration;
            _sequenceDirector.Evaluate();
            return;
        }

        // 2. Play the cinematic from the perfectly synchronized timestamp
        _sequenceDirector.time = elapsedTime;
        _sequenceDirector.Play();
        Debug.Log($"[Playables] Executing {timelineChunk.name} chunk dynamically at {elapsedTime:F2}s");
    }
}
