using Fusion;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// WebGL/WebXR client-side NetworkBehaviour contract stub matching the server's
    /// SimulatedCarTelemetryPublisher index in SimCar.prefab NetworkedBehaviours.
    /// Zero MQTT or raw socket dependencies; server publishes telemetry authoritatively.
    /// </summary>
    public class SimulatedCarTelemetryPublisher : NetworkBehaviour
    {
        [SerializeField] private CarInputManagerLive _inputManager;
        public CarInputManagerLive InputManager => _inputManager;
        public string RoomName = "default_race";
        public string Vid = "sim_car_01";
        public float PublishRate = 0.033f;
    }
}
