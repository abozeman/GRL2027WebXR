using UnityEngine;
using UnityEngine.Rendering;

namespace Racing.Playables
{
    /// <summary>
    /// Coordinates the 10x-scale horizontal blimp intro showcasing the tiled icon.png side panel,
    /// followed by the smooth 10x -> 1x shrink into TrackOrbDraw_10s.
    /// Zero VideoPlayer, RenderTexture, XR, MRUK, or MQTT dependencies; client-safe for WebXR/WebGL and Quest.
    /// </summary>
    public class TrackDrawBlimpIntroController : MonoBehaviour
    {
        private const string DefaultIntroStateName = "BlimpLogoIntro_Shrink";
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

        [Header("Rig & Tiled Icon Side Panel")]
        [SerializeField] private Animator rigAnimator;
        [SerializeField] private GameObject logoPanelObject;
        [SerializeField] private Renderer logoPanelRenderer;
        [SerializeField] private Texture2D blimpSideIconTexture;
        [SerializeField] private Vector2 iconTiling = new Vector2(4f, 2f);

        [Header("Animator State Sync")]
        [SerializeField] private string introStateName = DefaultIntroStateName;

        private bool _isHeadless;
        private int _introStateHash;

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null;
            _introStateHash = Animator.StringToHash(string.IsNullOrEmpty(introStateName) ? DefaultIntroStateName : introStateName);

            ResolveReferences();
            ApplyTiledIconMaterial();
        }

        private void OnEnable()
        {
            ResolveReferences();
            ApplyTiledIconMaterial();
        }

        public void ResolveReferences()
        {
            if (rigAnimator == null)
            {
                rigAnimator = GetComponent<Animator>();
            }

            if (logoPanelObject == null)
            {
                Transform panel = transform.Find("DrawOrbCapsule/BlimpSideLogoPanel");
                if (panel != null) logoPanelObject = panel.gameObject;
            }

            if (logoPanelRenderer == null && logoPanelObject != null)
            {
                logoPanelRenderer = logoPanelObject.GetComponent<Renderer>();
            }
        }

        private void ApplyTiledIconMaterial()
        {
            if (_isHeadless || logoPanelRenderer == null) return;

            Material mat = Application.isPlaying ? logoPanelRenderer.material : logoPanelRenderer.sharedMaterial;
            if (mat == null) return;

            if (blimpSideIconTexture != null)
            {
                if (mat.HasProperty(BaseMapId))
                {
                    mat.SetTexture(BaseMapId, blimpSideIconTexture);
                    mat.SetTextureScale(BaseMapId, iconTiling);
                }
                if (mat.HasProperty(MainTexId))
                {
                    mat.SetTexture(MainTexId, blimpSideIconTexture);
                    mat.SetTextureScale(MainTexId, iconTiling);
                }
            }

            if (mat.HasProperty(BaseColorId))
            {
                mat.SetColor(BaseColorId, Color.white);
            }
        }

        /// <summary>
        /// Explicitly starts the full 10x blimp intro -> shrink -> 10s track draw sequence from t = 0.
        /// </summary>
        public void PlayLogoIntroSequence()
        {
            if (_isHeadless) return;

            ResolveReferences();
            ApplyTiledIconMaterial();

            if (logoPanelObject != null && !logoPanelObject.activeSelf)
            {
                logoPanelObject.SetActive(true);
            }

            if (rigAnimator != null && rigAnimator.runtimeAnimatorController != null)
            {
                rigAnimator.Play(_introStateHash, 0, 0f);
                rigAnimator.Update(0f);
            }
        }
    }
}
