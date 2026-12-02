using Assets.GRL.Scripts.managers;
using Fusion;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Assets.GRL.Scripts.Managers
{
    public class ClientManager : ClientManagerBase
    {
        public async Task<StartGameResult> StartClient(string lobbyName, string raceName)
        {
            // Ensure WebAudio AudioContext is unlocked on user join gesture
            AudioListener.pause = false;
            AudioListener.volume = 1f;

            SceneRef sRef = GetSceneRefFromPath("Assets/Scenes/GRLGame.unity");

            // 1. Instantiate the Client Runner (always named "Client" to match GRL2027)
            NetworkRunner runnerClient = GetRunner("Client");

            // Set ProvideInput AFTER GetRunner("Client") returns so GetRunner's default true never overrides Spectator mode
            runnerClient.ProvideInput = !GRLClientRole.IsSpectator;

            // 2. Stamp ConnectionToken identically to GRL2027 ("WEBXR" / "WEBXR_SPECTATOR" in WebGL & WebXR Editor)
            string basePlatform = "QUEST";
#if UNITY_WEBGL || UNITY_EDITOR
            basePlatform = "WEBXR";
#endif
            string tokenString = GRLClientRole.IsSpectator ? $"{basePlatform}_SPECTATOR" : basePlatform;
            byte[] tokenBytes = System.Text.Encoding.UTF8.GetBytes(tokenString);

            // Reuse existing NetworkSceneManagerDefault on the prefab to avoid duplicate scene managers
            var sceneManager = runnerClient.GetComponent<NetworkSceneManagerDefault>();
            if (sceneManager == null)
            {
                sceneManager = runnerClient.gameObject.AddComponent<NetworkSceneManagerDefault>();
            }

            Debug.Log($"[ClientManager] Joining lobby '{lobbyName}' session '{raceName}' as {tokenString} (ProvideInput={runnerClient.ProvideInput}, SceneRef={sRef}).");

            // 3. Start the game natively. Fusion handles the scene load and connection automatically.
            var result = await runnerClient.StartGame(new StartGameArgs()
            {
                CustomLobbyName = lobbyName,
                SessionName = raceName,
                GameMode = GameMode.Client, // Strictly Client mode
                SceneManager = sceneManager,
                Scene = sRef,
                ConnectionToken = tokenBytes // Inject the token here
            });

            if (result.Ok)
            {
                Debug.Log($"[ClientManager] Successfully joined session {raceName} as {tokenString}.");
            }
            else
            {
                Debug.LogError($"[ClientManager] Failed to join session '{raceName}': ShutdownReason={result.ShutdownReason} | ErrorMessage={result.ErrorMessage}");
                if (runnerClient != null)
                {
                    Destroy(runnerClient.gameObject);
                }
            }

            return result;
        }

        private NetworkRunner GetRunner(string name)
        {
            // Ensure _runnerClientPrefab does not have a NetworkObject attached to it in the inspector
            var runner = Instantiate(_runnerClientPrefab);
            runner.name = name;
            runner.ProvideInput = true;
            return runner;
        }

        public SceneRef GetSceneRefFromPath(string scenePath)
        {
            int buildIndex = SceneUtility.GetBuildIndexByScenePath(scenePath);
            if (buildIndex >= 0)
            {
                return SceneRef.FromIndex(buildIndex);
            }
            else
            {
                Debug.LogError($"Failed to create SceneRef: '{scenePath}' is not in the Build Settings.");
                return default;
            }
        }
    }
}