using System;
using UnityEngine;

namespace Assets.Scripts.Config
{
    /// <summary>
    /// Zero-hardcoded-IP runtime endpoint resolver for GRL2027WebXR.
    ///
    /// - In WebGL builds (#if UNITY_WEBGL && !UNITY_EDITOR):
    ///     * NEVER uses any serialized Inspector IP, GRLNetworkConfig serverHost, or :8001 port.
    ///     * Derives the runtime origin dynamically from Application.absoluteURL
    ///       (new Uri(Application.absoluteURL).GetLeftPart(UriPartial.Authority)).
    ///     * Rewrites ANY incoming absolute URL (such as server-relayed audio_url values containing
    ///       an internal LAN IP or :8001/audio/...) so its scheme+host+port is replaced with the
    ///       current host's runtime origin, routing cleanly through the reverse proxy.
    ///
    /// - In Unity Editor / non-WebGL:
    ///     * Reads GRL_API_BASE_URL from Environment.GetEnvironmentVariable("GRL_API_BASE_URL") first,
    ///       falling back to an optional local Editor playtesting Inspector override.
    /// </summary>
    public static class WebRuntimeEndpoints
    {
        public const string EnvApiBaseUrl = "GRL_API_BASE_URL";

        /// <summary>
        /// Returns the active runtime origin without trailing slash.
        /// In WebGL runtime, always derived from Application.absoluteURL.
        /// In Unity Editor, reads GRL_API_BASE_URL env var or optional local Editor override.
        /// </summary>
        public static string ResolveOrigin(string editorInspectorOverride = null)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            string absUrl = Application.absoluteURL;
            if (!string.IsNullOrWhiteSpace(absUrl) && Uri.TryCreate(absUrl, UriKind.Absolute, out Uri pageUri))
            {
                return pageUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            }

            Debug.LogWarning("[WebRuntimeEndpoints] Application.absoluteURL was empty or invalid in WebGL; falling back to root-relative paths.");
            return string.Empty;
#else
            string envUrl = TryGetEnv(EnvApiBaseUrl);
            if (!string.IsNullOrWhiteSpace(envUrl))
            {
                return envUrl.Trim().TrimEnd('/');
            }

            if (!string.IsNullOrWhiteSpace(editorInspectorOverride))
            {
                return editorInspectorOverride.Trim().TrimEnd('/');
            }

            return string.Empty;
#endif
        }

        /// <summary>
        /// Resolves a relative proxy path (e.g. "/api/auth/login", "api/racelist", "getTrackDefinition")
        /// OR rewrites an incoming absolute URL (e.g. server-relayed audio_url) for the current runtime host.
        /// </summary>
        public static string ResolveUrl(string pathOrUrl, string editorInspectorOverride = null)
        {
            if (string.IsNullOrWhiteSpace(pathOrUrl))
            {
                return string.Empty;
            }

            string trimmed = pathOrUrl.Trim();

#if UNITY_WEBGL && !UNITY_EDITOR
            string origin = ResolveOrigin();

            // Always rewrite ANY incoming absolute URL (including server-relayed LAN IP / :8001 URLs)
            // to the current browser origin so requests route through the hosting reverse proxy.
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri incomingUri) &&
                (incomingUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 incomingUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                string pathAndQuery = incomingUri.PathAndQuery;
                if (string.IsNullOrEmpty(pathAndQuery))
                {
                    pathAndQuery = "/";
                }

                return string.IsNullOrEmpty(origin) ? pathAndQuery : origin + pathAndQuery;
            }

            string relativePath = trimmed.StartsWith("/") ? trimmed : "/" + trimmed;
            return string.IsNullOrEmpty(origin) ? relativePath : origin + relativePath;
#else
            // In Editor, preserve an already-absolute URL unless it's relative
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri absoluteUri) &&
                (absoluteUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 absoluteUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                return trimmed;
            }

            string relativePath = trimmed.StartsWith("/") ? trimmed : "/" + trimmed;
            string editorOrigin = ResolveOrigin(editorInspectorOverride);
            if (!string.IsNullOrWhiteSpace(editorOrigin))
            {
                return editorOrigin + relativePath;
            }

            // Last-resort Editor fallback: GRLNetworkConfig if user configured GRL_SERVER_HOST / grl_config.json locally
            string cfgBase = GRLNetworkConfig.ResolveApiBaseUrl();
            if (!string.IsNullOrWhiteSpace(cfgBase))
            {
                return cfgBase.TrimEnd('/') + relativePath;
            }

            Debug.LogError($"[WebRuntimeEndpoints] Unable to resolve '{relativePath}' in Unity Editor. Set the {EnvApiBaseUrl} environment variable for local playtesting.");
            return string.Empty;
#endif
        }

        public static bool IsValidResolvedUrl(string url, out string error)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                error = $"Resolved URL is empty. In Unity Editor, set {EnvApiBaseUrl}; in WebGL, serve the build over HTTP(S).";
                return false;
            }

            if (url.StartsWith("/"))
            {
                error = string.Empty;
                return true;
            }

            if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri) &&
                (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                error = string.Empty;
                return true;
            }

            error = $"Invalid URL '{url}'.";
            return false;
        }

        private static string TryGetEnv(string name)
        {
            try
            {
                string val = Environment.GetEnvironmentVariable(name);
                return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
            }
            catch
            {
                return null;
            }
        }
    }
}
