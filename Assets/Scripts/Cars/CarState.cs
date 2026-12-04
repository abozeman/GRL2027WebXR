using Fusion;
using System.Collections.Generic;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// Controls active/pooled state for baked Fusion vehicle Scene Objects without
    /// calling GameObject.SetActive(false) on the NetworkObject root.
    /// </summary>
    public class CarState : NetworkBehaviour
    {
        [Header("Pooled Visuals & Colliders")]
        [SerializeField] public GameObject[] VisualMeshes;
        [SerializeField] public Collider[] CarColliders;

        [Networked, OnChangedRender(nameof(OnActiveStateChanged))]
        public NetworkBool IsActive { get; set; }

        [Networked]
        public NetworkBool IsHoldingAtStartLine { get; set; }

        private bool _hasAppliedInitialState;
        private bool _lastAppliedActive;

        private void Awake()
        {
            EnsureComponentArrays();
            // Hide pooled visuals/colliders on scene load while keeping root GameObject active for Fusion baking.
            ToggleVisibility(false);
        }

        public override void Spawned()
        {
            Debug.Log($"[Fusion Attach] {name} Spawned! IsValid={Object.IsValid} HasInputAuth={Object.HasInputAuthority}");
            EnsureComponentArrays();
            _hasAppliedInitialState = false;
            // Apply initial snapshot state on clients (including late joiners).
            ToggleVisibility(IsActive);
            Debug.Log($"[CarState] Spawned '{name}' | IsActive={IsActive} | HasInputAuthority={(Object != null && Object.IsValid && Object.HasInputAuthority)}");
        }

        public override void Render()
        {
            if (Object == null || !Object.IsValid) return;

            bool current = IsActive;
            if (!_hasAppliedInitialState || _lastAppliedActive != current)
            {
                ToggleVisibility(current);
            }
        }

        private void OnActiveStateChanged()
        {
            ToggleVisibility(IsActive);
        }

        /// <summary>
        /// Hub Node Ghost Car rule: returns true if vehicleType == 2, or vid starts with "ghost"
        /// or contains "echoghost" (case-insensitive), or the scene object is named "GhostCar*".
        /// </summary>
        public static bool IsGhostVehicle(string vid, int vehicleType = 1, string objectName = null)
        {
            if (vehicleType == 2) return true;

            if (!string.IsNullOrWhiteSpace(vid))
            {
                string trimmed = vid.Trim();
                if (trimmed.StartsWith("ghost", System.StringComparison.OrdinalIgnoreCase)
                    || trimmed.IndexOf("echoghost", System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(objectName)
                && objectName.StartsWith("GhostCar", System.StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Returns true when this pooled vehicle is an active, non-ghost Simulation Car (SimCar).
        /// </summary>
        public bool IsActiveContestantSimCar(out string resolvedVid)
        {
            resolvedVid = string.Empty;
            if (Object == null || !Object.IsValid || !IsActive) return false;

            var inputManager = GetComponent<CarInputManagerLive>();
            if (inputManager == null || inputManager.Object == null || !inputManager.Object.IsValid || !inputManager.IsSimulated) return false;

            var carData = GetComponent<CarDataNetwork>();
            string vid = (carData != null && carData.Object != null && carData.Object.IsValid) ? carData.Vid : string.Empty;
            if (string.IsNullOrWhiteSpace(vid))
            {
                var pub = GetComponent<SimulatedCarTelemetryPublisher>();
                if (pub != null) vid = pub.Vid;
            }

            if (IsGhostVehicle(vid, vehicleType: 1, objectName: name))
            {
                return false;
            }

            resolvedVid = string.IsNullOrWhiteSpace(vid) ? name.ToLowerInvariant() : vid.Trim();
            return true;
        }

        /// <summary>
        /// StateAuthority hook matching GRL2027 CarState contract.
        /// </summary>
        public void LockForPostRun()
        {
            if (Object != null && Object.IsValid && !HasStateAuthority) return;

            var inputManager = GetComponent<CarInputManagerLive>();
            if (inputManager != null)
            {
                inputManager.LockDrivingForPostRun();
            }

            if (Object != null && Object.IsValid && Object.InputAuthority != PlayerRef.None)
            {
                Object.RemoveInputAuthority();
            }
        }

        /// <summary>
        /// Releases legacy start-line hold flag on StateAuthority (matching GRL2027 CarState contract).
        /// </summary>
        public void ReleaseStartLineHold()
        {
            if (Object != null && Object.IsValid && !HasStateAuthority) return;

            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsHoldingAtStartLine = false;
            }
        }

        /// <summary>
        /// Sets networked IsActive (when StateAuthority) and updates local visual/collider visibility.
        /// </summary>
        public void SetActiveState(bool active)
        {
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsActive = active;
            }

            ToggleVisibility(active);
        }

        /// <summary>
        /// Toggles VisualMeshes (SetActive), their Renderers, and CarColliders (enabled)
        /// without ever disabling the root NetworkObject GameObject.
        /// </summary>
        public void ToggleVisibility(bool state)
        {
            EnsureComponentArrays();

            if (VisualMeshes != null)
            {
                for (int i = 0; i < VisualMeshes.Length; i++)
                {
                    GameObject visualGo = VisualMeshes[i];
                    if (visualGo != null && visualGo != gameObject)
                    {
                        if (state)
                        {
                            // Ensure intermediate hierarchy parents (e.g. Visuals/Wheels/Meshes) are active
                            Transform parent = visualGo.transform.parent;
                            while (parent != null && parent != transform)
                            {
                                if (!parent.gameObject.activeSelf)
                                {
                                    parent.gameObject.SetActive(true);
                                }
                                parent = parent.parent;
                            }
                        }

                        visualGo.SetActive(state);

                        var childRenderers = visualGo.GetComponentsInChildren<Renderer>(true);
                        for (int r = 0; r < childRenderers.Length; r++)
                        {
                            if (childRenderers[r] != null)
                            {
                                childRenderers[r].enabled = state;
                            }
                        }
                    }
                }
            }

            if (CarColliders != null)
            {
                for (int i = 0; i < CarColliders.Length; i++)
                {
                    if (CarColliders[i] != null)
                    {
                        CarColliders[i].enabled = state;
                    }
                }
            }

            bool changed = !_hasAppliedInitialState || _lastAppliedActive != state;
            _hasAppliedInitialState = true;
            _lastAppliedActive = state;

            if (changed && Object != null && Object.IsValid)
            {
                Debug.Log($"[CarState] '{name}' visibility -> {state} (IsActive={IsActive}, Meshes={VisualMeshes?.Length ?? 0}, Colliders={CarColliders?.Length ?? 0})");
            }
        }

        private void EnsureComponentArrays()
        {
            if (VisualMeshes == null || VisualMeshes.Length == 0)
            {
                Transform visualsChild = transform.Find("Visuals");
                if (visualsChild != null)
                {
                    VisualMeshes = new[] { visualsChild.gameObject };
                }
                else
                {
                    var renderers = GetComponentsInChildren<Renderer>(true);
                    var visualList = new List<GameObject>(renderers.Length);
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        if (renderers[i] != null && renderers[i].gameObject != gameObject && !visualList.Contains(renderers[i].gameObject))
                        {
                            visualList.Add(renderers[i].gameObject);
                        }
                    }
                    VisualMeshes = visualList.ToArray();
                }
            }

            if (CarColliders == null || CarColliders.Length == 0)
            {
                CarColliders = GetComponentsInChildren<Collider>(true);
            }
        }
    }
}
