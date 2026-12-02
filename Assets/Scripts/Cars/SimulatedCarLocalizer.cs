using Fusion;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// WebGL/WebXR client-side NetworkBehaviour contract stub matching the server's
    /// SimulatedCarLocalizer index in SimCar.prefab NetworkedBehaviours.
    /// Zero MQTT or raw socket dependencies; server runs authoritative localization.
    /// </summary>
    public class SimulatedCarLocalizer : NetworkBehaviour
    {
        [SerializeField] private CarInputManagerLive _inputManager;
        public CarInputManagerLive InputManager => _inputManager;
        public string RaceId = "default_race";
        public string Vid = "sim_car_01";
        public float CarWidth = 0.20f;
        public float CarLength = 0.36f;
    }
}
