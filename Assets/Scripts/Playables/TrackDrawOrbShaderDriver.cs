using UnityEngine;

namespace Racing.Playables
{
    /// <summary>
    /// Bridges normalized draw progress fields animated on TrackDrawOrbRig's Animator
    /// onto sibling TrackExterior, TrackInterior, and TrackStartline renderers via MaterialPropertyBlock,
    /// and aims LightBeam from the ~0.75 m horizontal blimp (DrawOrbCapsule) down to the active track leading edge.
    /// Works in both Edit Mode (Animation window scrubbing) and Play Mode regardless of track shell placement.
    /// </summary>
    [ExecuteAlways]
    public class TrackDrawOrbShaderDriver : MonoBehaviour
    {
        private static readonly int DefaultDrawAmountId = Shader.PropertyToID("_Draw_Amount");
        private const float NominalBeamVerticalSpanMeters = 0.707f;
        private const float BlimpBellyRadiusUnits = 0.5f;
        private const float TrackSurfaceOffsetMeters = 0.003f;

        [Header("Animated Draw Progress (Driven by AnimationClip)")]
        [Range(0f, 1f)] public float outerBorderDrawAmount = 1f;
        [Range(0f, 1f)] public float innerBorderDrawAmount = 1f;
        [Range(0f, 1f)] public float startLineDrawAmount = 1f;

        [Header("Rig References (Auto-Resolved if Empty)")]
        [SerializeField] private Transform drawOrbCapsule;
        [SerializeField] private LineRenderer lightBeamRenderer;

        [Header("Track Renderer Targets (Auto-Resolved from Sibling TrackVisualsRoot if Empty)")]
        [SerializeField] private Renderer outerBorderRenderer;
        [SerializeField] private Renderer innerBorderRenderer;
        [SerializeField] private Renderer startLineRenderer;

        [Header("Shader & Beam Settings")]
        [SerializeField] private string drawAmountPropertyName = "_Draw_Amount";
        [SerializeField] private bool applyDrawProperties = true;
        [SerializeField] private bool aimBeamAtTrackLeadingEdge = true;

        private MaterialPropertyBlock _outerBlock;
        private MaterialPropertyBlock _innerBlock;
        private MaterialPropertyBlock _startBlock;
        private Vector3[] _linePointsBuffer;
        private int _cachedPropertyId = -1;
        private string _cachedPropertyName;

        private void OnEnable()
        {
            ResolveReferences();
            ApplyAll();
        }

        private void LateUpdate()
        {
            ApplyAll();
        }

        private void OnDidApplyAnimationProperties()
        {
            ApplyAll();
        }

        public void ResolveReferences()
        {
            if (drawOrbCapsule == null)
            {
                drawOrbCapsule = transform.Find("DrawOrbCapsule");
            }

            if (lightBeamRenderer == null && drawOrbCapsule != null)
            {
                Transform beamTransform = drawOrbCapsule.Find("LightBeam");
                if (beamTransform != null)
                {
                    lightBeamRenderer = beamTransform.GetComponent<LineRenderer>();
                }
            }

            Transform parent = transform.parent;
            if (parent == null) return;

            if (outerBorderRenderer == null)
            {
                Transform t = parent.Find("TrackExterior");
                if (t != null) outerBorderRenderer = t.GetComponent<Renderer>();
            }

            if (innerBorderRenderer == null)
            {
                Transform t = parent.Find("TrackInterior");
                if (t != null) innerBorderRenderer = t.GetComponent<Renderer>();
            }

            if (startLineRenderer == null)
            {
                Transform t = parent.Find("TrackStartline");
                if (t != null) startLineRenderer = t.GetComponent<Renderer>();
            }
        }

        public void ApplyAll()
        {
            if (drawOrbCapsule == null || lightBeamRenderer == null ||
                outerBorderRenderer == null || innerBorderRenderer == null || startLineRenderer == null)
            {
                ResolveReferences();
            }

            if (applyDrawProperties)
            {
                int propId = GetPropertyId();
                ApplyToRenderer(outerBorderRenderer, ref _outerBlock, propId, outerBorderDrawAmount);
                ApplyToRenderer(innerBorderRenderer, ref _innerBlock, propId, innerBorderDrawAmount);
                ApplyToRenderer(startLineRenderer, ref _startBlock, propId, startLineDrawAmount);
            }

            if (aimBeamAtTrackLeadingEdge)
            {
                UpdateLightBeamToLeadingEdge();
            }
        }

        private void UpdateLightBeamToLeadingEdge()
        {
            if (lightBeamRenderer == null || drawOrbCapsule == null) return;

            Transform beamTransform = lightBeamRenderer.transform;
            // For horizontal blimp (Euler(90, yaw, 0)), local +Z points straight world-down from the blimp belly.
            float beamScaleZ = beamTransform.localScale.z;
            if (beamScaleZ <= 0.0001f || !lightBeamRenderer.enabled)
            {
                if (lightBeamRenderer.positionCount != 2) lightBeamRenderer.positionCount = 2;
                lightBeamRenderer.SetPosition(0, Vector3.zero);
                lightBeamRenderer.SetPosition(1, Vector3.zero);
                return;
            }

            // Determine active track leading edge in world space (falls back to point directly beneath blimp on track surface)
            Vector3 targetWorldPos;
            if (!TrySampleActiveLeadingEdgeWorld(out targetWorldPos))
            {
                Vector3 rigLocalPos = drawOrbCapsule.localPosition;
                Vector3 surfaceLocalPos = new Vector3(rigLocalPos.x, TrackSurfaceOffsetMeters, rigLocalPos.z);
                targetWorldPos = transform.TransformPoint(surfaceLocalPos);
            }

            // Compute smooth extend/retract factor from animated LightBeam.localScale.z
            float blimpBellyLocalY = drawOrbCapsule.localPosition.y - (drawOrbCapsule.localScale.z * BlimpBellyRadiusUnits);
            float expectedFullScale = Mathf.Max(0.001f, (blimpBellyLocalY - TrackSurfaceOffsetMeters) / NominalBeamVerticalSpanMeters);
            float extendFactor = Mathf.Clamp01(beamScaleZ / expectedFullScale);

            Vector3 beamOriginWorld = beamTransform.position;
            Vector3 clampedEndWorld = Vector3.Lerp(beamOriginWorld, targetWorldPos, extendFactor);

            if (lightBeamRenderer.useWorldSpace)
            {
                if (lightBeamRenderer.positionCount != 2) lightBeamRenderer.positionCount = 2;
                lightBeamRenderer.SetPosition(0, beamOriginWorld);
                lightBeamRenderer.SetPosition(1, clampedEndWorld);
            }
            else
            {
                Vector3 localEnd = beamTransform.InverseTransformPoint(clampedEndWorld);
                if (lightBeamRenderer.positionCount != 2) lightBeamRenderer.positionCount = 2;
                lightBeamRenderer.SetPosition(0, Vector3.zero);
                lightBeamRenderer.SetPosition(1, localEnd);
            }
        }

        private bool TrySampleActiveLeadingEdgeWorld(out Vector3 worldPoint)
        {
            worldPoint = Vector3.zero;

            // Phase 1 (0.0s - 4.0s): Outer Border active
            if (outerBorderDrawAmount > 0.0001f && outerBorderDrawAmount < 0.9999f)
            {
                return TrySampleLineRendererAtNormalizedDistance(outerBorderRenderer as LineRenderer, outerBorderDrawAmount, out worldPoint);
            }

            // Phase 2 (4.0s - 7.5s): Inner Border active
            if (innerBorderDrawAmount > 0.0001f && innerBorderDrawAmount < 0.9999f)
            {
                return TrySampleLineRendererAtNormalizedDistance(innerBorderRenderer as LineRenderer, innerBorderDrawAmount, out worldPoint);
            }

            // Phase 3 (7.5s - 9.2s): Start Line active
            if (startLineDrawAmount > 0.0001f && startLineDrawAmount < 0.9999f)
            {
                return TrySampleLineRendererAtNormalizedDistance(startLineRenderer as LineRenderer, startLineDrawAmount, out worldPoint);
            }

            // Endpoint lock at exact boundary frames
            if (startLineDrawAmount >= 0.9999f && TrySampleLineRendererAtNormalizedDistance(startLineRenderer as LineRenderer, 1f, out worldPoint))
            {
                return true;
            }

            if (innerBorderDrawAmount >= 0.9999f && TrySampleLineRendererAtNormalizedDistance(innerBorderRenderer as LineRenderer, 1f, out worldPoint))
            {
                return true;
            }

            if (outerBorderDrawAmount >= 0.9999f && TrySampleLineRendererAtNormalizedDistance(outerBorderRenderer as LineRenderer, 1f, out worldPoint))
            {
                return true;
            }

            return false;
        }

        private bool TrySampleLineRendererAtNormalizedDistance(LineRenderer lr, float normalizedT, out Vector3 worldPoint)
        {
            worldPoint = Vector3.zero;
            if (lr == null || !lr.gameObject.activeInHierarchy) return false;

            int count = lr.positionCount;
            if (count < 2) return false;

            if (_linePointsBuffer == null || _linePointsBuffer.Length < count)
            {
                _linePointsBuffer = new Vector3[count];
            }

            int fetched = lr.GetPositions(_linePointsBuffer);
            if (fetched < 2) return false;

            bool loop = lr.loop;
            int segmentCount = loop ? fetched : (fetched - 1);
            float totalLength = 0f;

            for (int i = 0; i < segmentCount; i++)
            {
                Vector3 a = _linePointsBuffer[i];
                Vector3 b = _linePointsBuffer[(i + 1) % fetched];
                totalLength += Vector3.Distance(a, b);
            }

            if (totalLength <= 0.00001f)
            {
                Vector3 p0 = _linePointsBuffer[0];
                worldPoint = lr.useWorldSpace ? p0 : lr.transform.TransformPoint(p0);
                return true;
            }

            float targetDist = Mathf.Clamp01(normalizedT) * totalLength;
            float accum = 0f;
            Vector3 sampled = _linePointsBuffer[fetched - 1];

            for (int i = 0; i < segmentCount; i++)
            {
                Vector3 a = _linePointsBuffer[i];
                Vector3 b = _linePointsBuffer[(i + 1) % fetched];
                float segLen = Vector3.Distance(a, b);

                if (accum + segLen >= targetDist || i == segmentCount - 1)
                {
                    float segT = segLen > 0.00001f ? Mathf.Clamp01((targetDist - accum) / segLen) : 0f;
                    sampled = Vector3.Lerp(a, b, segT);
                    break;
                }

                accum += segLen;
            }

            worldPoint = lr.useWorldSpace ? sampled : lr.transform.TransformPoint(sampled);
            return true;
        }

        private int GetPropertyId()
        {
            if (string.IsNullOrEmpty(drawAmountPropertyName))
            {
                return DefaultDrawAmountId;
            }

            if (_cachedPropertyId == -1 || _cachedPropertyName != drawAmountPropertyName)
            {
                _cachedPropertyName = drawAmountPropertyName;
                _cachedPropertyId = Shader.PropertyToID(drawAmountPropertyName);
            }

            return _cachedPropertyId;
        }

        private static void ApplyToRenderer(Renderer target, ref MaterialPropertyBlock block, int propertyId, float value)
        {
            if (target == null) return;

            Material sharedMat = target.sharedMaterial;
            if (sharedMat != null && !sharedMat.HasProperty(propertyId)) return;

            block ??= new MaterialPropertyBlock();
            target.GetPropertyBlock(block);
            block.SetFloat(propertyId, Mathf.Clamp01(value));
            target.SetPropertyBlock(block);
        }
    }
}
