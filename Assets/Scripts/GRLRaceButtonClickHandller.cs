using Assets.GRL.Scripts.Managers;
using Assets.Scripts.Models;
using System.Collections;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

public class GRLRaceButtonClickHandller : MonoBehaviour
{
    private Button button;
    public Race _raceInfo { get; set; }
    public bool IsInteractable => button != null && button.interactable;

    void Awake()
    {
        button = transform.GetComponent<Button>();
        button.onClick.AddListener(HandleClick);
    }

    public void HandleClick()
    {
        // 1. DEBOUNCE: If already clicked or join in progress, ignore. Otherwise, disable instantly.
        if (button == null || !button.interactable) return;
        if (_raceInfo == null)
        {
            Debug.LogWarning("[RaceButton] Race info is null; ignoring click.");
            return;
        }

        // Delegate through RoomSetupManager's single-click debounce guard when present
        var roomManager = FindAnyObjectByType<RoomSetupManager>();
        if (roomManager != null)
        {
            if (!roomManager.TryJoinSpecificRace(_raceInfo, GRLClientRole.CurrentRole, "Race Card Click"))
            {
                return;
            }
            return;
        }

        button.interactable = false;

        // Unlock WebAudio AudioContext on user gesture (Chrome / Safari / Quest Browser)
        AudioListener.pause = false;
        AudioListener.volume = 1f;

        Debug.Log($"[RaceButton] Joining Lobby='{_raceInfo.lobby_name}' | Room='{_raceInfo.room_name}' | Role={GRLClientRole.CurrentRole}");

        StartCoroutine(StartClientRoutine());
    }

    private IEnumerator StartClientRoutine()
    {
        // FIX: Search the entire scene for the ClientManager instead of just looking on the button
        var clientManager = FindAnyObjectByType<ClientManager>();

        // Safety check to ensure it was actually found in the scene hierarchy
        if (clientManager != null)
        {
            var joinTask = clientManager.StartClient(_raceInfo.lobby_name, _raceInfo.room_name);
            while (!joinTask.IsCompleted)
            {
                yield return null;
            }

            if (joinTask.IsFaulted || joinTask.IsCanceled || !joinTask.Result.Ok)
            {
                if (button != null)
                {
                    button.interactable = true;
                }
            }
        }
        else
        {
            Debug.LogError("[RaceButton] CRITICAL: ClientManager could not be found anywhere in the scene!");
            if (button != null)
            {
                button.interactable = true;
            }
        }
    }

    void OnDestroy()
    {
        button.onClick.RemoveListener(HandleClick);
    }
}