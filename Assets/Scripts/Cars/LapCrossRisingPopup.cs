using TMPro;
using UnityEngine;
using UnityEngine.Rendering;

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// World-space rising lap-cross indicator that floats upward above a car with smooth
    /// pop-in scale, ease-out vertical rise, fade-out, camera billboarding (WebXR Main Camera
    /// or Quest CenterEyeAnchor), and automatic self-cleanup. Headless-server safe.
    /// </summary>
    public class LapCrossRisingPopup : MonoBehaviour
    {
        private const string FallbackFontResourcePath = "Fonts & Materials/LiberationSans SDF";

        private Transform _anchorCar;
        private Vector3 _lastAnchorWorldPos;
        private float _startHeightOffset;
        private float _riseDistance;
        private float _duration;
        private float _elapsed;
        private Vector3 _baseScale;

        private TextMeshPro _titleText;
        private TextMeshPro _subtitleText;
        private Color _titleBaseColor;
        private Color _subtitleBaseColor;
        private Transform _cachedCameraTransform;

        /// <summary>
        /// Spawns and initializes a rising lap-cross popup just above the given car.
        /// </summary>
        public static LapCrossRisingPopup Spawn(
            Transform carTransform,
            string title,
            string subtitle,
            Color titleColor,
            Color subtitleColor,
            float startHeightAboveCar = 0.14f,
            float riseDistanceMeters = 0.42f,
            float durationSeconds = 1.4f,
            float worldScale = 0.085f)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || carTransform == null)
            {
                return null;
            }

            var root = new GameObject("LapCrossRisingPopup");
            Vector3 initialPos = carTransform.position + Vector3.up * startHeightAboveCar;
            root.transform.position = initialPos;

            var popup = root.AddComponent<LapCrossRisingPopup>();
            popup.Initialize(
                carTransform,
                title,
                subtitle,
                titleColor,
                subtitleColor,
                startHeightAboveCar,
                riseDistanceMeters,
                Mathf.Max(0.4f, durationSeconds),
                Mathf.Max(0.02f, worldScale));
            return popup;
        }

        private void Initialize(
            Transform carTransform,
            string title,
            string subtitle,
            Color titleColor,
            Color subtitleColor,
            float startHeightAboveCar,
            float riseDistanceMeters,
            float durationSeconds,
            float worldScale)
        {
            _anchorCar = carTransform;
            _lastAnchorWorldPos = carTransform != null ? carTransform.position : transform.position;
            _startHeightOffset = startHeightAboveCar;
            _riseDistance = riseDistanceMeters;
            _duration = durationSeconds;
            _elapsed = 0f;
            _baseScale = Vector3.one * worldScale;
            _titleBaseColor = titleColor;
            _subtitleBaseColor = subtitleColor;

            TMP_FontAsset font = Resources.Load<TMP_FontAsset>(FallbackFontResourcePath);

            // Title text (e.g. "LAP 1 START" or "+1 LAP")
            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(transform, worldPositionStays: false);
            titleGo.transform.localPosition = new Vector3(0f, 0.32f, 0f);
            _titleText = titleGo.AddComponent<TextMeshPro>();
            ConfigureText(_titleText, font, title, fontSize: 5.4f, FontStyles.Bold, titleColor);

            // Subtitle text (e.g. formatted start/elapsed time or lap split time)
            if (!string.IsNullOrEmpty(subtitle))
            {
                var subGo = new GameObject("Subtitle");
                subGo.transform.SetParent(transform, worldPositionStays: false);
                subGo.transform.localPosition = new Vector3(0f, -0.26f, 0f);
                _subtitleText = subGo.AddComponent<TextMeshPro>();
                ConfigureText(_subtitleText, font, subtitle, fontSize: 3.8f, FontStyles.Bold, subtitleColor);
            }

            transform.localScale = _baseScale * 0.65f;
            UpdateBillboardOrientation();
        }

        private static void ConfigureText(
            TextMeshPro tmp,
            TMP_FontAsset font,
            string text,
            float fontSize,
            FontStyles style,
            Color color)
        {
            if (font != null)
            {
                tmp.font = font;
            }

            tmp.text = text;
            tmp.fontSize = fontSize;
            tmp.fontStyle = style;
            tmp.color = color;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.extraPadding = true;
            tmp.sortingOrder = 50;

            var rect = tmp.rectTransform;
            if (rect != null)
            {
                rect.sizeDelta = new Vector2(12f, 2f);
            }
        }

        private void LateUpdate()
        {
            _elapsed += Time.deltaTime;
            float t = _duration > 0.001f ? Mathf.Clamp01(_elapsed / _duration) : 1f;

            if (_anchorCar != null && _anchorCar.gameObject.activeInHierarchy)
            {
                _lastAnchorWorldPos = _anchorCar.position;
            }

            // Smooth ease-out cubic vertical rise above the car
            float inv = 1f - t;
            float riseEase = 1f - (inv * inv * inv);
            float y = _lastAnchorWorldPos.y + _startHeightOffset + (_riseDistance * riseEase);
            transform.position = new Vector3(_lastAnchorWorldPos.x, y, _lastAnchorWorldPos.z);

            // Crisp scale pop-in over first 18%, settling cleanly to 1.0x
            float scaleMul;
            if (t < 0.14f)
            {
                float st = Mathf.SmoothStep(0f, 1f, t / 0.14f);
                scaleMul = Mathf.Lerp(0.65f, 1.08f, st);
            }
            else if (t < 0.26f)
            {
                float st = Mathf.SmoothStep(0f, 1f, (t - 0.14f) / 0.12f);
                scaleMul = Mathf.Lerp(1.08f, 1.0f, st);
            }
            else
            {
                scaleMul = 1.0f;
            }
            transform.localScale = _baseScale * scaleMul;

            // Smooth alpha fade-out over the final 35% of the rise
            float alpha = t < 0.65f ? 1f : Mathf.SmoothStep(1f, 0f, (t - 0.65f) / 0.35f);
            ApplyAlpha(alpha);

            UpdateBillboardOrientation();

            if (t >= 1f)
            {
                Destroy(gameObject);
            }
        }

        private void ApplyAlpha(float alpha)
        {
            if (_titleText != null)
            {
                Color c = _titleBaseColor;
                c.a = _titleBaseColor.a * alpha;
                _titleText.color = c;
            }

            if (_subtitleText != null)
            {
                Color c = _subtitleBaseColor;
                c.a = _subtitleBaseColor.a * alpha;
                _subtitleText.color = c;
            }
        }

        private void UpdateBillboardOrientation()
        {
            Transform camTransform = ResolveBillboardCamera();
            if (camTransform == null) return;

            Vector3 awayFromCam = transform.position - camTransform.position;
            if (awayFromCam.sqrMagnitude > 0.0001f)
            {
                transform.rotation = Quaternion.LookRotation(awayFromCam.normalized, Vector3.up);
            }
        }

        private Transform ResolveBillboardCamera()
        {
            if (_cachedCameraTransform != null && _cachedCameraTransform.gameObject.activeInHierarchy)
            {
                return _cachedCameraTransform;
            }

            if (Camera.main != null && Camera.main.isActiveAndEnabled)
            {
                _cachedCameraTransform = Camera.main.transform;
                return _cachedCameraTransform;
            }

            // Quest / OVR CenterEyeAnchor fallback if Camera.main tag is absent on the active XR eye camera
            GameObject centerEye = GameObject.Find("CenterEyeAnchor");
            if (centerEye != null && centerEye.activeInHierarchy)
            {
                _cachedCameraTransform = centerEye.transform;
                return _cachedCameraTransform;
            }

            Camera fallbackCam = FindAnyObjectByType<Camera>();
            if (fallbackCam != null && fallbackCam.isActiveAndEnabled)
            {
                _cachedCameraTransform = fallbackCam.transform;
                return _cachedCameraTransform;
            }

            return null;
        }
    }
}
