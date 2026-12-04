using Assets.GRL.Scripts.Player;
using Fusion;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    public class CarInputManagerLive : NetworkBehaviour
    {
        private float steeringInput;
        private float throttleInput;

        // THE MOTION GATE: Flag to detach MQTT and use Unity physics for Simulation Cars (SimCar)
        [Networked] public NetworkBool IsSimulated { get; set; }

        // Post-run driving lock: set on server when the SimCar finishes its final target lap
        // so the vehicle stops racing immediately while clients enter "How I Get Better" replay.
        [Networked] public NetworkBool IsDrivingLocked { get; set; }

        // Multi-Turn RL-First Race Flow (byte-for-byte Fusion contract match with GRL2027):
        // - IsAIControlled == true on Turn 0 (House AI driving 1.5 m/s kinematic bicycle model)
        // - MotionLocked == true during any race state other than IN_PROGRESS
        [Networked] public NetworkBool IsAIControlled { get; set; }
        [Networked] public NetworkBool MotionLocked { get; set; }

        public float CurrentSteeringInput => steeringInput;
        public float CurrentThrottleInput => throttleInput;

        public float MoveSpeed = 15f;
        public float TurnSpeed = 100f;

        private CarState _carState;

        public override void Spawned()
        {
            _carState = GetComponent<CarState>();
        }

        public void SetMotionLocked(bool locked)
        {
            if (Runner != null && !Runner.IsServer) return;

            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                MotionLocked = locked;
                if (!locked)
                {
                    IsDrivingLocked = false;
                }
            }

            if (locked)
            {
                steeringInput = 0f;
                throttleInput = 0f;
            }
            else if (_carState != null)
            {
                _carState.ReleaseStartLineHold();
            }
        }

        public void LockDrivingForPostRun()
        {
            steeringInput = 0f;
            throttleInput = 0f;
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsDrivingLocked = true;
            }
        }

        public void UnlockDrivingForRun()
        {
            steeringInput = 0f;
            throttleInput = 0f;
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsDrivingLocked = false;
            }
        }

        public void ResetTurnControlState()
        {
            steeringInput = 0f;
            throttleInput = 0f;
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsAIControlled = false;
                MotionLocked = false;
                IsDrivingLocked = false;
            }
        }

        public override void FixedUpdateNetwork()
        {
            if (Object == null || !Object.IsValid) return;
            if (_carState == null) _carState = GetComponent<CarState>();

            bool carStateValid = _carState != null && _carState.Object != null && _carState.Object.IsValid;

            // Ignore input while pooled/inactive, motion-locked between turns, held at start-line staging, or locked post-run
            if ((carStateValid && (!_carState.IsActive || _carState.IsHoldingAtStartLine))
                || MotionLocked
                || IsDrivingLocked)
            {
                steeringInput = 0f;
                throttleInput = 0f;
                return;
            }

            // AI turns never consume human input on clients or server
            if (IsAIControlled)
            {
                steeringInput = 0f;
                throttleInput = 0f;
                return;
            }

            // Keep input contract consumption aligned with server
            if (GetInput<PlayerInputProvider.CarInput>(out var input) == false) return;

            throttleInput = input.carControlValue.y;
            steeringInput = input.carControlValue.x;

            // Server owns authoritative vehicle motion and physical hardware MQTT routing;
            // WebXR clients only provide input and render replicated Fusion state.
        }
    }
}
