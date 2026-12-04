using System;
using System.Runtime.InteropServices;
using Assets.GRL.Scripts.Player;
using Assets.Scripts.Cars;
using Fusion;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace Assets.Scripts.UI
{
    public enum JoystickHandedness
    {
        Left = 0,
        Right = 1
    }

    /// <summary>
    /// Procedural anti-aliased SDF circular and pill UI sprites generated once at runtime:
    /// - FilledCircleSprite: crisp solid disc for pad backing and draggable thumb puck
    /// - JoystickRingWithGuidesSprite: crisp outer translucent ring border + subtle crosshair + upward forward chevron
    /// - PillSprite: smooth rounded pill for the live Left/Right switcher and Desktop [Touch UI] button
    /// Zero external sprite asset dependencies and zero square boxes.
    /// </summary>
    internal static class WebXRCircularUiSprites
    {
        private static Sprite _filledCircleSprite;
        private static Sprite _joystickRingWithGuidesSprite;
        private static Sprite _pillSprite;

        public static Sprite FilledCircleSprite
        {
            get
            {
                if (_filledCircleSprite == null)
                {
                    _filledCircleSprite = CreateFilledCircleSprite(256, 0.96f, 0.018f);
                }
                return _filledCircleSprite;
            }
        }

        public static Sprite JoystickRingWithGuidesSprite
        {
            get
            {
                if (_joystickRingWithGuidesSprite == null)
                {
                    _joystickRingWithGuidesSprite = CreateJoystickRingWithGuidesSprite(256);
                }
                return _joystickRingWithGuidesSprite;
            }
        }

        public static Sprite PillSprite
        {
            get
            {
                if (_pillSprite == null)
                {
                    _pillSprite = CreatePillSprite(256, 72);
                }
                return _pillSprite;
            }
        }

        private static Sprite CreateFilledCircleSprite(int size, float radiusNorm, float featherNorm)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };

            Color32[] pixels = new Color32[size * size];
            float invHalf = 2f / size;
            float innerEdge = radiusNorm - featherNorm;

            for (int y = 0; y < size; y++)
            {
                float ny = (y + 0.5f) * invHalf - 1f;
                int row = y * size;
                for (int x = 0; x < size; x++)
                {
                    float nx = (x + 0.5f) * invHalf - 1f;
                    float dist = Mathf.Sqrt(nx * nx + ny * ny);
                    float alpha = 1f - SmoothStep(innerEdge, radiusNorm, dist);
                    byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * 255f), 0, 255);
                    pixels[row + x] = new Color32(255, 255, 255, a);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);

            Sprite sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }

        private static Sprite CreateJoystickRingWithGuidesSprite(int size)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };

            Color32[] pixels = new Color32[size * size];
            float invHalf = 2f / size;
            const float feather = 0.016f;

            // Forward chevron line segments in normalized [-1, 1] coordinates (top of ring)
            Vector2 chevApex = new Vector2(0f, 0.80f);
            Vector2 chevLeft = new Vector2(-0.14f, 0.65f);
            Vector2 chevRight = new Vector2(0.14f, 0.65f);

            for (int y = 0; y < size; y++)
            {
                float ny = (y + 0.5f) * invHalf - 1f;
                int row = y * size;
                for (int x = 0; x < size; x++)
                {
                    float nx = (x + 0.5f) * invHalf - 1f;
                    float dist = Mathf.Sqrt(nx * nx + ny * ny);

                    // 1. Crisp outer ring border (0.89..0.965)
                    float outerMask = 1f - SmoothStep(0.965f - feather, 0.965f, dist);
                    float innerMask = SmoothStep(0.89f - feather, 0.89f, dist);
                    float ringAlpha = outerMask * innerMask;

                    // 2. Subtle inner deadzone circle (0.14..0.165)
                    float dzOuter = 1f - SmoothStep(0.168f - feather, 0.168f, dist);
                    float dzInner = SmoothStep(0.140f - feather, 0.140f, dist);
                    float dzAlpha = dzOuter * dzInner * 0.34f;

                    // 3. Subtle crosshair arms (within 0.18..0.82 radius, skipping center deadzone)
                    float crossAlpha = 0f;
                    if (dist >= 0.18f && dist <= 0.82f)
                    {
                        float hLine = 1f - SmoothStep(0.008f, 0.018f, Mathf.Abs(ny));
                        float vLine = 1f - SmoothStep(0.008f, 0.018f, Mathf.Abs(nx));
                        // Fade gently near outer edge and skip right on top of forward chevron
                        float radialFade = 1f - SmoothStep(0.60f, 0.82f, dist);
                        crossAlpha = Mathf.Max(hLine, vLine) * 0.22f * radialFade;
                    }

                    // 4. Crisp upward forward chevron (^ at top of joystick)
                    Vector2 p = new Vector2(nx, ny);
                    float dChev = Mathf.Min(DistanceToSegment(p, chevLeft, chevApex), DistanceToSegment(p, chevApex, chevRight));
                    float chevAlpha = (1f - SmoothStep(0.018f, 0.032f, dChev)) * 0.85f;

                    float combinedAlpha = Mathf.Clamp01(Mathf.Max(Mathf.Max(ringAlpha, dzAlpha), Mathf.Max(crossAlpha, chevAlpha)));
                    byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(combinedAlpha * 255f), 0, 255);
                    pixels[row + x] = new Color32(255, 255, 255, a);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);

            Sprite sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }

        private static Sprite CreatePillSprite(int width, int height)
        {
            Texture2D tex = new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };

            Color32[] pixels = new Color32[width * height];
            float halfW = width * 0.5f;
            float halfH = height * 0.5f;
            float radius = halfH - 2f;
            float boxHalfX = Mathf.Max(0f, halfW - radius - 2f);
            const float feather = 1.5f;

            for (int y = 0; y < height; y++)
            {
                float py = Mathf.Abs((y + 0.5f) - halfH);
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    float px = Mathf.Abs((x + 0.5f) - halfW);
                    float dx = Mathf.Max(0f, px - boxHalfX);
                    float dist = Mathf.Sqrt(dx * dx + py * py);
                    float alpha = 1f - SmoothStep(radius - feather, radius, dist);
                    byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * 255f), 0, 255);
                    pixels[row + x] = new Color32(255, 255, 255, a);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);

            Sprite sprite = Sprite.Create(tex, new Rect(0, 0, width, height), new Vector2(0.5f, 0.5f), 100f);
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }

        private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float lenSq = Vector2.Dot(ab, ab);
            if (lenSq < 0.000001f) return Vector2.Distance(p, a);
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / lenSq);
            return Vector2.Distance(p, a + ab * t);
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(0.0001f, edge1 - edge0));
            return t * t * (3f - 2f * t);
        }
    }

    /// <summary>
    /// Single-thumb 2D Circular Virtual Joystick controlling BOTH Steering (X: -1..+1)
    /// and Throttle/Brake (Y: -1..+1) simultaneously with pointerId isolation, radial deadzone,
    /// and circle-to-square diagonal compensation for full throttle while cornering.
    /// </summary>
    public class SingleThumbCircularJoystick : MonoBehaviour,
        IPointerDownHandler,
        IDragHandler,
        IPointerUpHandler,
        ICancelHandler
    {
        [Header("Joystick Visual References")]
        [SerializeField] private RectTransform padRect;
        [SerializeField] private RectTransform thumbPuck;
        [SerializeField] private Image basePlateImage;
        [SerializeField] private Image outerRingImage;
        [SerializeField] private Image puckImage;

        [Header("Tuning")]
        [SerializeField, Range(0f, 0.25f)] private float deadzone = 0.08f;
        [Tooltip("Scales diagonal rim pushes smoothly so upper-left/upper-right still achieve 100% forward throttle while turning.")]
        [SerializeField] private bool useCircleToSquareCompensation = true;
        [SerializeField, Range(0.85f, 1.20f)] private float activePuckScale = 1.06f;

        [Header("Color Feedback")]
        [SerializeField] private Color plateIdleColor = new Color(0.06f, 0.10f, 0.18f, 0.56f);
        [SerializeField] private Color plateActiveColor = new Color(0.09f, 0.15f, 0.26f, 0.72f);
        [SerializeField] private Color ringIdleColor = new Color(0.74f, 0.88f, 1.0f, 0.50f);
        [SerializeField] private Color ringActiveColor = new Color(0.24f, 0.78f, 1.0f, 0.92f);
        [SerializeField] private Color ringGasColor = new Color(0.18f, 0.92f, 0.52f, 0.96f);
        [SerializeField] private Color ringBrakeColor = new Color(0.98f, 0.30f, 0.34f, 0.96f);
        [SerializeField] private Color puckIdleColor = new Color(0.90f, 0.95f, 1.0f, 0.90f);
        [SerializeField] private Color puckActiveColor = new Color(0.32f, 0.84f, 1.0f, 1.0f);

        private int _activePointerId = int.MinValue;
        private Vector2 _currentDriveVector;
        private Vector3 _basePuckScale = Vector3.one;

        public bool IsActive => _activePointerId != int.MinValue;
        public Vector2 CurrentDriveVector => _currentDriveVector;
        public event Action OnDriveVectorChanged;

        private void Awake()
        {
            if (padRect == null) padRect = transform as RectTransform;
            if (thumbPuck != null) _basePuckScale = thumbPuck.localScale;
            ApplyProceduralSprites();
            ApplyVisuals(Vector2.zero, Vector2.zero, false);
        }

        private void OnDisable()
        {
            ResetJoystick();
        }

        public void ApplyProceduralSprites()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || Application.isBatchMode)
            {
                return;
            }

            if (basePlateImage != null) basePlateImage.sprite = WebXRCircularUiSprites.FilledCircleSprite;
            if (outerRingImage != null) outerRingImage.sprite = WebXRCircularUiSprites.JoystickRingWithGuidesSprite;
            if (puckImage != null) puckImage.sprite = WebXRCircularUiSprites.FilledCircleSprite;
        }

        public void ResetJoystick()
        {
            bool changed = _activePointerId != int.MinValue || _currentDriveVector.sqrMagnitude > 0.0001f;
            _activePointerId = int.MinValue;
            _currentDriveVector = Vector2.zero;
            ApplyVisuals(Vector2.zero, Vector2.zero, false);
            if (changed) OnDriveVectorChanged?.Invoke();
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (eventData == null) return;
            // Strict pointerId lock: stray taps elsewhere (e.g. Left/Right swap button) never hijack an active thumb
            if (_activePointerId != int.MinValue && _activePointerId != eventData.pointerId) return;

            UnlockBrowserAudio();
            _activePointerId = eventData.pointerId;
            UpdateFromPointer(eventData);
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (eventData == null || eventData.pointerId != _activePointerId) return;
            UpdateFromPointer(eventData);
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            if (eventData == null || eventData.pointerId != _activePointerId) return;
            ResetJoystick();
        }

        public void OnCancel(BaseEventData eventData)
        {
            ResetJoystick();
        }

        private void UpdateFromPointer(PointerEventData eventData)
        {
            if (padRect == null) return;

            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    padRect,
                    eventData.position,
                    eventData.pressEventCamera,
                    out Vector2 localPoint))
            {
                return;
            }

            float maxRadius = GetMaxRadius();
            Vector2 delta = Vector2.ClampMagnitude(localPoint, maxRadius);
            Vector2 norm = delta / maxRadius;
            float mag = norm.magnitude;

            Vector2 output;
            if (mag < deadzone)
            {
                output = Vector2.zero;
            }
            else
            {
                float scaledMag = Mathf.Clamp01((mag - deadzone) / Mathf.Max(0.01f, 1f - deadzone));
                Vector2 vec = (norm / Mathf.Max(0.0001f, mag)) * scaledMag;

                if (useCircleToSquareCompensation)
                {
                    float maxAxis = Mathf.Max(Mathf.Abs(vec.x), Mathf.Abs(vec.y));
                    if (maxAxis > 0.0001f)
                    {
                        vec *= scaledMag / maxAxis;
                    }
                }

                output = new Vector2(Mathf.Clamp(vec.x, -1f, 1f), Mathf.Clamp(vec.y, -1f, 1f));
            }

            _currentDriveVector = output;
            ApplyVisuals(delta, output, true);
            OnDriveVectorChanged?.Invoke();
        }

        private float GetMaxRadius()
        {
            float padRadius = padRect != null ? Mathf.Min(padRect.rect.width, padRect.rect.height) * 0.5f : 150f;
            float puckRadius = thumbPuck != null ? Mathf.Min(thumbPuck.rect.width, thumbPuck.rect.height) * 0.45f : 48f;
            return Mathf.Max(28f, padRadius - puckRadius - 6f);
        }

        private void ApplyVisuals(Vector2 clampedDelta, Vector2 outputValue, bool active)
        {
            if (basePlateImage != null)
            {
                basePlateImage.color = active ? plateActiveColor : plateIdleColor;
            }

            if (outerRingImage != null)
            {
                if (!active)
                {
                    outerRingImage.color = ringIdleColor;
                }
                else if (outputValue.y > 0.15f)
                {
                    outerRingImage.color = Color.Lerp(ringActiveColor, ringGasColor, Mathf.Clamp01((outputValue.y - 0.15f) / 0.65f));
                }
                else if (outputValue.y < -0.15f)
                {
                    outerRingImage.color = Color.Lerp(ringActiveColor, ringBrakeColor, Mathf.Clamp01((-outputValue.y - 0.15f) / 0.65f));
                }
                else
                {
                    outerRingImage.color = ringActiveColor;
                }
            }

            if (puckImage != null)
            {
                if (!active)
                {
                    puckImage.color = puckIdleColor;
                }
                else if (outputValue.y > 0.15f)
                {
                    puckImage.color = Color.Lerp(puckActiveColor, ringGasColor, Mathf.Clamp01((outputValue.y - 0.15f) / 0.75f));
                }
                else if (outputValue.y < -0.15f)
                {
                    puckImage.color = Color.Lerp(puckActiveColor, ringBrakeColor, Mathf.Clamp01((-outputValue.y - 0.15f) / 0.75f));
                }
                else
                {
                    puckImage.color = puckActiveColor;
                }
            }

            if (thumbPuck != null)
            {
                thumbPuck.anchoredPosition = clampedDelta;
                thumbPuck.localScale = active ? (_basePuckScale * activePuckScale) : _basePuckScale;
            }
        }

        private static void UnlockBrowserAudio()
        {
            if (AudioListener.pause) AudioListener.pause = false;
            if (AudioListener.volume <= 0.001f) AudioListener.volume = 1f;
        }
    }

    /// <summary>
    /// Automatic Mobile/Tablet vs. Desktop PC WebXR driving HUD for GRL2027WebXR:
    /// - Mobile/Touch browsers: auto-detects via WebXRDeviceBridge.jslib, locks browser touch gestures,
    ///   displays ONE 2D Circular Thumb-Stick (steering X + throttle/brake Y simultaneously) and a live
    ///   top-center Left-Hand / Right-Hand side switcher pill (persisted in PlayerPrefs "GRL_JoystickSide")
    ///   that works mid-race whenever the local player has an active car (HasInputAuthority).
    /// - Desktop PC browsers: keeps touch controls hidden by default with a small top-left [Touch UI]
    ///   QA toggle button, enables WebGLInput.captureAllKeyboardInput = true, and keeps WASD/Arrows unobstructed.
    /// </summary>
    public class WebXRMobileDriveHUD : MonoBehaviour
    {
        private const string JoystickSidePrefsKey = "GRL_JoystickSide";

        public const string TurnBannerHouseAI = "HOUSE AI (1.5 m/s) SETTING TARGET TIME";
        public const string TurnBannerQueued = "UP NEXT — QUEUED FOR YOUR RUN";
        public const string TurnBannerYourTurn = "YOUR TURN — RACE THE AI GHOST!";

        private static readonly Color BannerBgAiColor = new Color(0.11f, 0.08f, 0.03f, 0.88f);
        private static readonly Color BannerTextAiColor = new Color(1.00f, 0.84f, 0.28f, 1.00f);
        private static readonly Color BannerBgQueuedColor = new Color(0.06f, 0.11f, 0.19f, 0.88f);
        private static readonly Color BannerTextQueuedColor = new Color(0.68f, 0.89f, 1.00f, 1.00f);
        private static readonly Color BannerBgYourTurnColor = new Color(0.05f, 0.20f, 0.12f, 0.92f);
        private static readonly Color BannerTextYourTurnColor = new Color(0.32f, 1.00f, 0.62f, 1.00f);

        private enum TurnHudMode
        {
            None = 0,
            HouseAIWatch = 1,
            QueuedWatch = 2,
            LocalDriverTurn = 3
        }

        public static WebXRMobileDriveHUD Instance { get; private set; }
        public static Vector2 CurrentDriveInput { get; private set; }
        public static bool HasActiveTouchInput { get; private set; }
        public static bool IsMobileBrowserDetected { get; private set; }

        [Header("Detection & Visibility")]
        [Tooltip("Enable in Unity Editor Play Mode to preview touch controls immediately.")]
        [SerializeField] private bool forceShowInEditor = false;
        [Tooltip("On mobile browsers, only show driving controls while the local player owns an active car (HasInputAuthority).")]
        [SerializeField] private bool requireActiveLocalCarOnMobile = true;
        [SerializeField] private bool respectSafeArea = true;
        [Tooltip("Default side when no saved GRL_JoystickSide preference exists yet.")]
        [SerializeField] private JoystickHandedness defaultHandedness = JoystickHandedness.Right;

        [Header("Joystick Anchoring (1920x1080 Reference Space)")]
        [SerializeField] private Vector2 leftSideAnchoredPos = new Vector2(220f, 220f);
        [SerializeField] private Vector2 rightSideAnchoredPos = new Vector2(-220f, 220f);

        [Header("UI References")]
        [SerializeField] private Canvas hudCanvas;
        [SerializeField] private RectTransform safeAreaRoot;
        [SerializeField] private GameObject controlsContainer;
        [SerializeField] private RectTransform joystickAnchorContainer;
        [SerializeField] private SingleThumbCircularJoystick circularJoystick;
        [SerializeField] private Button handednessToggleButton;
        [SerializeField] private Image handednessToggleImage;
        [SerializeField] private TextMeshProUGUI handednessToggleLabel;
        [SerializeField] private GameObject rotatePhoneBanner;
        [SerializeField] private Button desktopTouchToggleButton;
        [SerializeField] private Image desktopTouchToggleImage;
        [SerializeField] private TextMeshProUGUI desktopTouchToggleLabel;

        [Header("Multi-Turn Status Banner (Top-Center)")]
        [SerializeField] private GameObject turnStatusBannerRoot;
        [SerializeField] private Image turnStatusBannerBackground;
        [SerializeField] private TextMeshProUGUI turnStatusBannerLabel;

        private bool _isHeadless;
        private bool _isMobileBrowser;
        private bool _manualDesktopToggleOn;
        private bool _urlForcedTouchOn;
        private bool _urlForcedTouchOff;
        private bool _gestureLockApplied;
        private JoystickHandedness _handedness = JoystickHandedness.Right;
        private Rect _lastSafeArea;
        private Vector2Int _lastScreenSize;

        // Cached multi-turn runtime references (zero per-frame scene searches)
        private RaceAnimationController _raceAnimationController;
        private CarState _simCar0State;
        private CarInputManagerLive _simCar0Input;
        private float _nextTurnRefResolveTime;
        private TurnHudMode _lastTurnMode = TurnHudMode.None;
        private bool _hadLocalTurnAuthority;

        public Vector2 CurrentDriveVector { get; private set; }
        public bool IsTouchControlsVisible => controlsContainer != null && controlsContainer.activeSelf;
        public JoystickHandedness CurrentHandedness => _handedness;

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")]
        private static extern int GRL_IsMobileOrTouchBrowser();

        [DllImport("__Internal")]
        private static extern void GRL_LockBrowserTouchGestures();
#endif

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || Application.isBatchMode;
            if (Instance == null || Instance == this)
            {
                Instance = this;
            }

            if (hudCanvas == null) hudCanvas = GetComponent<Canvas>();

            if (_isHeadless)
            {
                if (hudCanvas != null) hudCanvas.enabled = false;
                if (controlsContainer != null) controlsContainer.SetActive(false);
                if (rotatePhoneBanner != null) rotatePhoneBanner.SetActive(false);
                return;
            }

            ApplyProceduralButtonSprites();
            EnsureTurnStatusBanner();
            _isMobileBrowser = DetectMobileOrTouchDevice();
            IsMobileBrowserDetected = _isMobileBrowser;
            _handedness = LoadInitialHandedness();

#if UNITY_WEBGL && !UNITY_EDITOR
            if (!_isMobileBrowser)
            {
                // Desktop PC WebGL: capture keyboard input so Arrow keys steer instead of scrolling the page
                WebGLInput.captureAllKeyboardInput = true;
            }
#endif

            if (desktopTouchToggleButton != null)
            {
                desktopTouchToggleButton.onClick.RemoveListener(ToggleDesktopTouchUi);
                desktopTouchToggleButton.onClick.AddListener(ToggleDesktopTouchUi);
                desktopTouchToggleButton.gameObject.SetActive(!_isMobileBrowser);
            }

            if (handednessToggleButton != null)
            {
                handednessToggleButton.onClick.RemoveListener(ToggleHandedness);
                handednessToggleButton.onClick.AddListener(ToggleHandedness);
            }

            if (_isMobileBrowser || _urlForcedTouchOn)
            {
                ApplyBrowserTouchGestureLock();
            }

            ApplySafeArea(force: true);
            ApplyHandednessLayout(_handedness);
            RefreshVisibility();
        }

        private void OnEnable()
        {
            BindControlEvents(true);
            if (!_isHeadless)
            {
                ApplySafeArea(force: true);
                ApplyHandednessLayout(_handedness);
                RefreshVisibility();
            }
        }

        private void OnDisable()
        {
            BindControlEvents(false);
            ResetAllTouchInputs();
        }

        private void OnDestroy()
        {
            if (desktopTouchToggleButton != null)
            {
                desktopTouchToggleButton.onClick.RemoveListener(ToggleDesktopTouchUi);
            }
            if (handednessToggleButton != null)
            {
                handednessToggleButton.onClick.RemoveListener(ToggleHandedness);
            }
            if (Instance == this) Instance = null;
            CurrentDriveVector = Vector2.zero;
            CurrentDriveInput = Vector2.zero;
            HasActiveTouchInput = false;
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus)
            {
                ResetAllTouchInputs();
            }
        }

        private void Update()
        {
            if (_isHeadless)
            {
                CurrentDriveVector = Vector2.zero;
                CurrentDriveInput = Vector2.zero;
                HasActiveTouchInput = false;
                return;
            }

            if (respectSafeArea)
            {
                ApplySafeArea(force: false);
            }

            RefreshVisibility();

            if (IsTouchControlsVisible)
            {
                UpdateDriveInput();
            }
            else if (HasActiveTouchInput || CurrentDriveVector.sqrMagnitude > 0.0001f)
            {
                ResetAllTouchInputs();
            }
        }

        public void ToggleDesktopTouchUi()
        {
            _manualDesktopToggleOn = !_manualDesktopToggleOn;
            if (_manualDesktopToggleOn)
            {
                ApplyBrowserTouchGestureLock();
            }
            else
            {
                ResetAllTouchInputs();
            }

            ClearUiSelection();
            RefreshVisibility();
        }

        /// <summary>
        /// Live mid-race toggle swapping the 2D circular virtual joystick between Bottom-Left and Bottom-Right.
        /// Cleanly resets any active pointer state on swap so touch input works immediately at the new side
        /// on the very next frame without interrupting Photon Fusion input authority.
        /// </summary>
        public void ToggleHandedness()
        {
            JoystickHandedness next = _handedness == JoystickHandedness.Left
                ? JoystickHandedness.Right
                : JoystickHandedness.Left;

            SetHandedness(next, savePreference: true);
            ClearUiSelection();
        }

        public void SetHandedness(JoystickHandedness side, bool savePreference = true)
        {
            _handedness = side;
            ResetAllTouchInputs();
            ApplyHandednessLayout(_handedness);

            if (savePreference)
            {
                try
                {
                    PlayerPrefs.SetInt(JoystickSidePrefsKey, (int)_handedness);
                    PlayerPrefs.Save();
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[WebXRMobileDriveHUD] Could not persist {JoystickSidePrefsKey}: {ex.Message}");
                }
            }

            Debug.Log($"[WebXRMobileDriveHUD] Live joystick handedness switched -> {_handedness}");
        }

        private void ApplyHandednessLayout(JoystickHandedness side)
        {
            bool isLeft = side == JoystickHandedness.Left;

            if (joystickAnchorContainer != null)
            {
                float anchorX = isLeft ? 0f : 1f;
                joystickAnchorContainer.anchorMin = new Vector2(anchorX, 0f);
                joystickAnchorContainer.anchorMax = new Vector2(anchorX, 0f);
                joystickAnchorContainer.pivot = new Vector2(0.5f, 0.5f);
                joystickAnchorContainer.anchoredPosition = isLeft ? leftSideAnchoredPos : rightSideAnchoredPos;
            }

            if (handednessToggleLabel != null)
            {
                handednessToggleLabel.text = isLeft ? "[ Stick: LEFT > ]" : "[ < Stick: RIGHT ]";
            }
        }

        private void ApplyProceduralButtonSprites()
        {
            if (handednessToggleImage != null)
            {
                handednessToggleImage.sprite = WebXRCircularUiSprites.PillSprite;
            }
            if (desktopTouchToggleImage != null)
            {
                desktopTouchToggleImage.sprite = WebXRCircularUiSprites.PillSprite;
            }
            if (turnStatusBannerBackground != null)
            {
                turnStatusBannerBackground.sprite = WebXRCircularUiSprites.PillSprite;
            }
        }

        private void EnsureTurnStatusBanner()
        {
            if (_isHeadless || turnStatusBannerRoot != null) return;

            Transform parent = safeAreaRoot != null ? safeAreaRoot : transform;
            GameObject bannerGo = new GameObject("TurnStatusBanner", typeof(RectTransform));
            bannerGo.layer = 5;
            bannerGo.transform.SetParent(parent, false);

            RectTransform rt = bannerGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -16f);
            rt.sizeDelta = new Vector2(720f, 54f);

            Image bg = bannerGo.AddComponent<Image>();
            bg.sprite = WebXRCircularUiSprites.PillSprite;
            bg.color = BannerBgAiColor;
            bg.raycastTarget = false;

            GameObject textGo = new GameObject("BannerLabel", typeof(RectTransform));
            textGo.layer = 5;
            textGo.transform.SetParent(bannerGo.transform, false);
            RectTransform textRt = textGo.GetComponent<RectTransform>();
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = new Vector2(24f, 4f);
            textRt.offsetMax = new Vector2(-24f, -4f);

            TextMeshProUGUI label = textGo.AddComponent<TextMeshProUGUI>();
            if (handednessToggleLabel != null && handednessToggleLabel.font != null)
            {
                label.font = handednessToggleLabel.font;
            }
            else if (TMP_Settings.defaultFontAsset != null)
            {
                label.font = TMP_Settings.defaultFontAsset;
            }
            label.text = string.Empty;
            label.fontSize = 23f;
            label.fontStyle = FontStyles.Bold;
            label.color = BannerTextAiColor;
            label.alignment = TextAlignmentOptions.Center;
            label.raycastTarget = false;

            turnStatusBannerRoot = bannerGo;
            turnStatusBannerBackground = bg;
            turnStatusBannerLabel = label;
            turnStatusBannerRoot.SetActive(false);
        }

        private void ResolveTurnReferencesIfNeeded()
        {
            if (Time.unscaledTime < _nextTurnRefResolveTime
                && _raceAnimationController != null
                && _simCar0State != null)
            {
                return;
            }

            _nextTurnRefResolveTime = Time.unscaledTime + 0.5f;

            if (_raceAnimationController == null)
            {
                _raceAnimationController = FindAnyObjectByType<RaceAnimationController>(FindObjectsInactive.Include);
            }

            if (_simCar0State == null)
            {
                CarState[] allCars = FindObjectsByType<CarState>(FindObjectsInactive.Include);
                for (int i = 0; i < allCars.Length; i++)
                {
                    CarState candidate = allCars[i];
                    if (candidate == null) continue;
                    if (string.Equals(candidate.name, "SimCar_0", StringComparison.OrdinalIgnoreCase))
                    {
                        _simCar0State = candidate;
                        _simCar0Input = candidate.GetComponent<CarInputManagerLive>();
                        break;
                    }
                }
            }
            else if (_simCar0Input == null)
            {
                _simCar0Input = _simCar0State.GetComponent<CarInputManagerLive>();
            }
        }

        private TurnHudMode EvaluateTurnHudMode(out string bannerText, out bool localHasDrivingAuthority)
        {
            ResolveTurnReferencesIfNeeded();

            bool racValid = _raceAnimationController != null
                && _raceAnimationController.Object != null
                && _raceAnimationController.Object.IsValid;

            bool sim0Valid = _simCar0State != null
                && _simCar0State.Object != null
                && _simCar0State.Object.IsValid;

            bool isAiTurn = (racValid && _raceAnimationController.IsAITurn)
                || (_simCar0Input != null && _simCar0Input.Object != null && _simCar0Input.Object.IsValid && _simCar0Input.IsAIControlled);

            bool localOwnsSim0 = sim0Valid
                && _simCar0State.Object.HasInputAuthority
                && _simCar0State.IsActive
                && !isAiTurn;

            localHasDrivingAuthority = !GRLClientRole.IsSpectator
                && !isAiTurn
                && (localOwnsSim0 || PlayerInputProvider.HasLocalActiveCarInputAuthority);

            if (isAiTurn)
            {
                bannerText = TurnBannerHouseAI;
                return TurnHudMode.HouseAIWatch;
            }

            if (localHasDrivingAuthority)
            {
                bannerText = TurnBannerYourTurn;
                return TurnHudMode.LocalDriverTurn;
            }

            // Another human driver is active (or SimCar_0 is active without local InputAuthority)
            bool otherPlayerActive = (racValid && (_raceAnimationController.ActiveDriverPlayerId >= 0 || _raceAnimationController.ActiveTurnIndex >= 1))
                || (sim0Valid && _simCar0State.IsActive && !_simCar0State.Object.HasInputAuthority);

            if (otherPlayerActive)
            {
                if (GRLClientRole.IsSpectator)
                {
                    int driverId = racValid ? _raceAnimationController.ActiveDriverPlayerId : -1;
                    bannerText = driverId >= 0
                        ? $"DRIVER #{driverId} RACING THE AI GHOST"
                        : "LIVE DRIVER RUN IN PROGRESS";
                }
                else
                {
                    bannerText = TurnBannerQueued;
                }
                return TurnHudMode.QueuedWatch;
            }

            bannerText = string.Empty;
            return TurnHudMode.None;
        }

        private void ApplyTurnStatusBanner(TurnHudMode mode, string bannerText)
        {
            bool showBanner = mode != TurnHudMode.None && !string.IsNullOrEmpty(bannerText);
            if (turnStatusBannerRoot == null)
            {
                if (showBanner) EnsureTurnStatusBanner();
                else return;
            }

            if (turnStatusBannerRoot.activeSelf != showBanner)
            {
                turnStatusBannerRoot.SetActive(showBanner);
            }

            if (!showBanner) return;

            if (turnStatusBannerLabel != null && turnStatusBannerLabel.text != bannerText)
            {
                turnStatusBannerLabel.text = bannerText;
            }

            if (mode != _lastTurnMode)
            {
                switch (mode)
                {
                    case TurnHudMode.HouseAIWatch:
                        if (turnStatusBannerBackground != null) turnStatusBannerBackground.color = BannerBgAiColor;
                        if (turnStatusBannerLabel != null) turnStatusBannerLabel.color = BannerTextAiColor;
                        break;
                    case TurnHudMode.QueuedWatch:
                        if (turnStatusBannerBackground != null) turnStatusBannerBackground.color = BannerBgQueuedColor;
                        if (turnStatusBannerLabel != null) turnStatusBannerLabel.color = BannerTextQueuedColor;
                        break;
                    case TurnHudMode.LocalDriverTurn:
                        if (turnStatusBannerBackground != null) turnStatusBannerBackground.color = BannerBgYourTurnColor;
                        if (turnStatusBannerLabel != null) turnStatusBannerLabel.color = BannerTextYourTurnColor;
                        break;
                }
            }
        }

        private void RefreshVisibility()
        {
            TurnHudMode turnMode = EvaluateTurnHudMode(out string bannerText, out bool localHasDrivingAuthority);
            ApplyTurnStatusBanner(turnMode, bannerText);
            bool showTurnBanner = turnMode != TurnHudMode.None && !string.IsNullOrEmpty(bannerText);

            // On instant transition into local player's turn, unlock keyboard focus for WASD/Arrows immediately
            if (localHasDrivingAuthority && !_hadLocalTurnAuthority)
            {
                ClearUiSelection();
#if UNITY_WEBGL && !UNITY_EDITOR
                if (!_isMobileBrowser)
                {
                    WebGLInput.captureAllKeyboardInput = true;
                }
#endif
                Debug.Log("[WebXRMobileDriveHUD] Local InputAuthority acquired on SimCar_0 -> YOUR TURN driving controls active.");
            }
            _hadLocalTurnAuthority = localHasDrivingAuthority;
            _lastTurnMode = turnMode;

            if (GRLClientRole.IsSpectator)
            {
                if (controlsContainer != null && controlsContainer.activeSelf)
                {
                    controlsContainer.SetActive(false);
                    ResetAllTouchInputs();
                }
                if (rotatePhoneBanner != null && rotatePhoneBanner.activeSelf)
                {
                    rotatePhoneBanner.SetActive(false);
                }
                if (desktopTouchToggleButton != null && desktopTouchToggleButton.gameObject.activeSelf)
                {
                    desktopTouchToggleButton.gameObject.SetActive(false);
                }
                if (hudCanvas != null && hudCanvas.enabled != showTurnBanner)
                {
                    hudCanvas.enabled = showTurnBanner;
                }
                return;
            }

            // During Turn 0 (House AI) or while another player is driving (!SimCar_0.HasInputAuthority),
            // automatically hide touch steering/pedals so browser/mobile players watch SimCar_0 cleanly.
            bool inWatchMode = turnMode == TurnHudMode.HouseAIWatch || turnMode == TurnHudMode.QueuedWatch;

            bool showTouchControls = false;
            if (_urlForcedTouchOff || inWatchMode)
            {
                showTouchControls = false;
            }
            else if (_urlForcedTouchOn || _manualDesktopToggleOn)
            {
                showTouchControls = true;
            }
            else if (_isMobileBrowser)
            {
                showTouchControls = !requireActiveLocalCarOnMobile || localHasDrivingAuthority;
            }
#if UNITY_EDITOR
            else if (forceShowInEditor)
            {
                showTouchControls = true;
            }
#endif

            if (controlsContainer != null && controlsContainer.activeSelf != showTouchControls)
            {
                controlsContainer.SetActive(showTouchControls);
                if (!showTouchControls) ResetAllTouchInputs();
            }

            // Show non-blocking "Rotate phone sideways" banner on mobile browsers while in portrait
            bool showRotateBanner = _isMobileBrowser && !_urlForcedTouchOff && Screen.height > Screen.width;
            if (rotatePhoneBanner != null && rotatePhoneBanner.activeSelf != showRotateBanner)
            {
                rotatePhoneBanner.SetActive(showRotateBanner);
            }

            if (desktopTouchToggleButton != null)
            {
                bool showDesktopToggle = !_isMobileBrowser && !inWatchMode;
                if (desktopTouchToggleButton.gameObject.activeSelf != showDesktopToggle)
                {
                    desktopTouchToggleButton.gameObject.SetActive(showDesktopToggle);
                }
            }

            if (desktopTouchToggleLabel != null)
            {
                desktopTouchToggleLabel.text = _manualDesktopToggleOn ? "[Touch UI: ON]" : "[Touch UI]";
            }

            if (hudCanvas != null)
            {
                bool needCanvas = showTouchControls
                    || showRotateBanner
                    || showTurnBanner
                    || (desktopTouchToggleButton != null && desktopTouchToggleButton.gameObject.activeSelf);
                if (hudCanvas.enabled != needCanvas)
                {
                    hudCanvas.enabled = needCanvas;
                }
            }
        }

        private void UpdateDriveInput()
        {
            if (circularJoystick != null)
            {
                Vector2 v = circularJoystick.CurrentDriveVector;
                Vector2 clamped = new Vector2(Mathf.Clamp(v.x, -1f, 1f), Mathf.Clamp(v.y, -1f, 1f));
                CurrentDriveVector = clamped;
                CurrentDriveInput = clamped;
                HasActiveTouchInput = circularJoystick.IsActive;
            }
            else
            {
                CurrentDriveVector = Vector2.zero;
                CurrentDriveInput = Vector2.zero;
                HasActiveTouchInput = false;
            }
        }

        private void HandleInputChanged()
        {
            if (!_isHeadless && IsTouchControlsVisible)
            {
                UpdateDriveInput();
            }
        }

        private void BindControlEvents(bool subscribe)
        {
            if (circularJoystick != null)
            {
                circularJoystick.OnDriveVectorChanged -= HandleInputChanged;
                if (subscribe) circularJoystick.OnDriveVectorChanged += HandleInputChanged;
            }
        }

        private void ResetAllTouchInputs()
        {
            if (circularJoystick != null) circularJoystick.ResetJoystick();
            CurrentDriveVector = Vector2.zero;
            CurrentDriveInput = Vector2.zero;
            HasActiveTouchInput = false;
        }

        private static void ClearUiSelection()
        {
            if (EventSystem.current != null)
            {
                EventSystem.current.SetSelectedGameObject(null);
            }
        }

        private JoystickHandedness LoadInitialHandedness()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            string handQuery = ExtractQueryParameter(Application.absoluteURL, "hand");
            if (string.Equals(handQuery, "right", StringComparison.OrdinalIgnoreCase) || handQuery == "1")
            {
                return JoystickHandedness.Right;
            }
            if (string.Equals(handQuery, "left", StringComparison.OrdinalIgnoreCase) || handQuery == "0")
            {
                return JoystickHandedness.Left;
            }
#endif
            try
            {
                if (PlayerPrefs.HasKey(JoystickSidePrefsKey))
                {
                    int saved = PlayerPrefs.GetInt(JoystickSidePrefsKey, (int)defaultHandedness);
                    return saved == (int)JoystickHandedness.Left ? JoystickHandedness.Left : JoystickHandedness.Right;
                }
            }
            catch
            {
                // Ignore WebGL PlayerPrefs read issues in restricted/private browser storage contexts
            }

            return defaultHandedness;
        }

        private bool DetectMobileOrTouchDevice()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            string queryOverride = ExtractQueryParameter(Application.absoluteURL, "touch");
            if (queryOverride == "1" || string.Equals(queryOverride, "true", StringComparison.OrdinalIgnoreCase))
            {
                _urlForcedTouchOn = true;
                return true;
            }
            if (queryOverride == "0" || string.Equals(queryOverride, "false", StringComparison.OrdinalIgnoreCase))
            {
                _urlForcedTouchOff = true;
                return false;
            }

            bool jsDetected = false;
            try
            {
                jsDetected = GRL_IsMobileOrTouchBrowser() != 0;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[WebXRMobileDriveHUD] GRL_IsMobileOrTouchBrowser failed: {ex.Message}");
                jsDetected = Application.isMobilePlatform;
            }

            bool detected = jsDetected || Application.isMobilePlatform;
            Debug.Log($"[WebXRMobileDriveHUD] WebGL hardware detection -> isMobileOrTouch={detected} (js={jsDetected}, unityMobile={Application.isMobilePlatform})");
            return detected;
#else
            return Application.isMobilePlatform;
#endif
        }

        private void ApplyBrowserTouchGestureLock()
        {
            if (_gestureLockApplied) return;
            _gestureLockApplied = true;

#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                GRL_LockBrowserTouchGestures();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[WebXRMobileDriveHUD] GRL_LockBrowserTouchGestures failed: {ex.Message}");
            }
#endif
        }

        private void ApplySafeArea(bool force)
        {
            if (safeAreaRoot == null) return;

            Rect safe = Screen.safeArea;
            Vector2Int screenSize = new Vector2Int(Screen.width, Screen.height);
            if (!force && safe == _lastSafeArea && screenSize == _lastScreenSize) return;
            if (screenSize.x <= 0 || screenSize.y <= 0) return;

            _lastSafeArea = safe;
            _lastScreenSize = screenSize;

            safeAreaRoot.anchorMin = new Vector2(Mathf.Clamp01(safe.xMin / screenSize.x), Mathf.Clamp01(safe.yMin / screenSize.y));
            safeAreaRoot.anchorMax = new Vector2(Mathf.Clamp01(safe.xMax / screenSize.x), Mathf.Clamp01(safe.yMax / screenSize.y));
            safeAreaRoot.offsetMin = Vector2.zero;
            safeAreaRoot.offsetMax = Vector2.zero;
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private static string ExtractQueryParameter(string url, string key)
        {
            if (string.IsNullOrEmpty(url)) return string.Empty;
            int qIndex = url.IndexOf('?');
            if (qIndex < 0 || qIndex >= url.Length - 1) return string.Empty;

            string query = url.Substring(qIndex + 1);
            int hashIndex = query.IndexOf('#');
            if (hashIndex >= 0) query = query.Substring(0, hashIndex);

            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                int eq = pairs[i].IndexOf('=');
                if (eq <= 0) continue;
                string k = Uri.UnescapeDataString(pairs[i].Substring(0, eq)).Trim();
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                {
                    return eq < pairs[i].Length - 1 ? Uri.UnescapeDataString(pairs[i].Substring(eq + 1)).Trim() : string.Empty;
                }
            }
            return string.Empty;
        }
#endif
    }
}
