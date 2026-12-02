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

        public float CurrentSteeringInput => steeringInput;
        public float CurrentThrottleInput => throttleInput;

        public float MoveSpeed = 15f;
        public float TurnSpeed = 100f;

        private CarState _carState;

        public override void Spawned()
        {
            _carState = GetComponent<CarState>();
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

        public override void FixedUpdateNetwork()
        {
            // Ignore input while pooled/inactive, held at start-line staging, or locked post-run
            if ((_carState != null && (!_carState.IsActive || _carState.IsHoldingAtStartLine)) || IsDrivingLocked)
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
