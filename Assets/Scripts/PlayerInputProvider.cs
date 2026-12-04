using System.Collections.Generic;
using Assets.Scripts.Cars;
using Assets.Scripts.UI;
using Fusion;
using Fusion.Sockets;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

namespace Assets.GRL.Scripts.Player
{
    public class PlayerInputProvider : NetworkBehaviour, INetworkRunnerCallbacks, IBeforeUpdate
    {
        public struct CarInput : INetworkInput
        {
            public Vector2 carControlValue;
        }

        private static readonly HashSet<PlayerInputProvider> ActiveLocalAuthorityProviders = new HashSet<PlayerInputProvider>();

        /// <summary>
        /// True whenever the local client owns InputAuthority on an active, non-AI vehicle in the scene.
        /// Used by WebXRMobileDriveHUD, DynamicCameraFollow, and NascarBroadcastDirector for instant
        /// Turn 0 Watch -> Turn 1+ Drive switching.
        /// </summary>
        public static bool HasLocalActiveCarInputAuthority => TryGetLocalActiveDriverCar(out _);

        /// <summary>
        /// Resolves the active, non-AI vehicle Transform currently owned by Runner.LocalPlayer (e.g. SimCar_0).
        /// </summary>
        public static bool TryGetLocalActiveDriverCar(out Transform carTransform)
        {
            carTransform = null;
            if (GRLClientRole.IsSpectator)
            {
                return false;
            }

            foreach (PlayerInputProvider provider in ActiveLocalAuthorityProviders)
            {
                if (provider == null || provider.Object == null || !provider.Object.IsValid || !provider.Object.HasInputAuthority)
                {
                    continue;
                }

                if (provider._carState != null
                    && provider._carState.Object != null
                    && provider._carState.Object.IsValid
                    && !provider._carState.IsActive)
                {
                    continue;
                }

                if (provider._inputManager != null
                    && provider._inputManager.Object != null
                    && provider._inputManager.Object.IsValid
                    && provider._inputManager.IsAIControlled)
                {
                    continue;
                }

                carTransform = provider.transform;
                return true;
            }

            return false;
        }

        private CarInput _carInput = new CarInput();
        private bool _callbacksRegistered;
        private CarState _carState;
        private CarInputManagerLive _inputManager;
        public InputActionReference ERLLeftStick;
        public InputActionReference ERLRightStick;

        public override void Spawned()
        {
            _carState = GetComponent<CarState>();
            _inputManager = GetComponent<CarInputManagerLive>();
            SyncInputCallbackRegistration();
        }

        public override void FixedUpdateNetwork()
        {
            SyncInputCallbackRegistration();
        }

        public override void Render()
        {
            SyncInputCallbackRegistration();
        }

        public override void Despawned(NetworkRunner runner, bool hasState)
        {
            UnregisterCallbacks(runner);
        }

        private void OnDisable()
        {
            UnregisterCallbacks(Runner);
        }

        private void SyncInputCallbackRegistration()
        {
            if (GRLClientRole.IsSpectator)
            {
                if (_callbacksRegistered)
                {
                    UnregisterCallbacks(Runner);
                }
                return;
            }

            if (Runner == null || Object == null || !Object.IsValid)
            {
                return;
            }

            if (_carState == null) _carState = GetComponent<CarState>();
            if (_inputManager == null) _inputManager = GetComponent<CarInputManagerLive>();

            bool isAiTurnOnThisCar = _inputManager != null
                && _inputManager.Object != null
                && _inputManager.Object.IsValid
                && _inputManager.IsAIControlled;
            bool shouldBeRegistered = Object.HasInputAuthority && !isAiTurnOnThisCar;

            if (shouldBeRegistered && !_callbacksRegistered)
            {
                Runner.AddCallbacks(this);
                _callbacksRegistered = true;
                ActiveLocalAuthorityProviders.Add(this);
                Debug.Log($"[PlayerInputProvider] Registered input callbacks for '{name}' (InputAuthority={Object.InputAuthority}).");
            }
            else if (!shouldBeRegistered && _callbacksRegistered)
            {
                UnregisterCallbacks(Runner);
            }
        }

        private void UnregisterCallbacks(NetworkRunner runner)
        {
            ActiveLocalAuthorityProviders.Remove(this);
            if (_callbacksRegistered && runner != null)
            {
                runner.RemoveCallbacks(this);
            }
            _callbacksRegistered = false;
        }

        public void BeforeUpdate()
        {
            if (GRLClientRole.IsSpectator) return;
            if (Object == null || !Object.IsValid || !Object.HasInputAuthority) return;
            if (_inputManager != null && _inputManager.Object != null && _inputManager.Object.IsValid && _inputManager.IsAIControlled)
            {
                _carInput.carControlValue = Vector2.zero;
                return;
            }

            Vector2 inputVector = Vector2.zero;

            // 1. Check XR Controllers / WebXR InputActions
            if (ERLLeftStick != null && ERLLeftStick.action != null)
            {
                inputVector = ERLLeftStick.action.ReadValue<Vector2>();
            }

            if (inputVector == Vector2.zero && ERLRightStick != null && ERLRightStick.action != null)
            {
                inputVector = ERLRightStick.action.ReadValue<Vector2>();
            }

            // 2. Standard Gamepad (browser Gamepad API / desktop controller)
            if (Gamepad.current != null && inputVector.sqrMagnitude < 0.0025f)
            {
                Vector2 stick = Gamepad.current.leftStick.ReadValue();
                float rt = Gamepad.current.rightTrigger.ReadValue();
                float lt = Gamepad.current.leftTrigger.ReadValue();
                float padX = Mathf.Abs(stick.x) > 0.08f ? stick.x : 0f;
                float padY = (rt > 0.05f || lt > 0.05f) ? (rt - lt) : (Mathf.Abs(stick.y) > 0.08f ? stick.y : 0f);
                if (Mathf.Abs(padX) > 0.001f || Mathf.Abs(padY) > 0.001f)
                {
                    inputVector = new Vector2(Mathf.Clamp(padX, -1f, 1f), Mathf.Clamp(padY, -1f, 1f));
                }
            }

            // 3. Desktop PC Browser Keyboard (WASD or Arrow keys)
            if (Keyboard.current != null && !IsTextInputFocused())
            {
                float x = 0f;
                float y = 0f;

                if (Keyboard.current.wKey.isPressed || Keyboard.current.upArrowKey.isPressed) y += 1f;
                if (Keyboard.current.sKey.isPressed || Keyboard.current.downArrowKey.isPressed) y -= 1f;
                if (Keyboard.current.aKey.isPressed || Keyboard.current.leftArrowKey.isPressed) x -= 1f;
                if (Keyboard.current.dKey.isPressed || Keyboard.current.rightArrowKey.isPressed) x += 1f;

                if (x != 0f || y != 0f)
                {
#if UNITY_WEBGL && !UNITY_EDITOR
                    WebGLInput.captureAllKeyboardInput = true;
#endif
                    if (EventSystem.current != null && EventSystem.current.currentSelectedGameObject != null)
                    {
                        EventSystem.current.SetSelectedGameObject(null);
                    }
                    inputVector = new Vector2(x, y);
                }
            }

            // 4. Mobile / Tablet Single-Thumb 2D Circular Virtual Joystick (X = steer, Y = throttle/brake)
            if (WebXRMobileDriveHUD.Instance != null && WebXRMobileDriveHUD.HasActiveTouchInput)
            {
                Vector2 touchInput = WebXRMobileDriveHUD.Instance.CurrentDriveVector;
                inputVector = new Vector2(Mathf.Clamp(touchInput.x, -1f, 1f), Mathf.Clamp(touchInput.y, -1f, 1f));
            }

            _carInput.carControlValue = inputVector;
        }

        private static bool IsTextInputFocused()
        {
            if (EventSystem.current == null || EventSystem.current.currentSelectedGameObject == null)
            {
                return false;
            }
            return EventSystem.current.currentSelectedGameObject.GetComponent<TMP_InputField>() != null;
        }

        void INetworkRunnerCallbacks.OnInput(NetworkRunner runner, NetworkInput input)
        {
            if (GRLClientRole.IsSpectator) return;

            if (Object.HasInputAuthority)
            {
                input.Set(_carInput);
            }
        }

        #region Unused Callbacks
        public void OnObjectExitAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }
        public void OnObjectEnterAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }
        public void OnPlayerJoined(NetworkRunner runner, PlayerRef player) { }
        public void OnPlayerLeft(NetworkRunner runner, PlayerRef player) { }
        public void OnInputMissing(NetworkRunner runner, PlayerRef player, NetworkInput input) { }
        public void OnShutdown(NetworkRunner runner, ShutdownReason shutdownReason) { }
        public void OnConnectedToServer(NetworkRunner runner) { }
        public void OnDisconnectedFromServer(NetworkRunner runner, NetDisconnectReason reason) { }
        public void OnConnectRequest(NetworkRunner runner, NetworkRunnerCallbackArgs.ConnectRequest request, byte[] token) { }
        public void OnConnectFailed(NetworkRunner runner, NetAddress remoteAddress, NetConnectFailedReason reason) { }
        public void OnUserSimulationMessage(NetworkRunner runner, SimulationMessagePtr message) { }
        public void OnSessionListUpdated(NetworkRunner runner, System.Collections.Generic.List<SessionInfo> sessionList) { }
        public void OnCustomAuthenticationResponse(NetworkRunner runner, System.Collections.Generic.Dictionary<string, object> data) { }
        public void OnHostMigration(NetworkRunner runner, HostMigrationToken hostMigrationToken) { }
        public void OnReliableDataProgress(NetworkRunner runner, PlayerRef player, ReliableKey key, float progress) { }
        public void OnSceneLoadDone(NetworkRunner runner) { }
        public void OnSceneLoadStart(NetworkRunner runner) { }
        public void OnReliableDataReceived(NetworkRunner runner, PlayerRef player, ReliableKey key, System.ArraySegment<byte> data) { }
        void INetworkRunnerCallbacks.OnReliableDataReceived(NetworkRunner runner, PlayerRef player, ReliableKey key, System.ReadOnlySpan<byte> data) { }
        #endregion
    }
}
