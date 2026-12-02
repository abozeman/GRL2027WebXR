using System;
using UnityEngine;

namespace Assets.Scripts.Config
{
    /// <summary>
    /// Root-level browser URL rewriter for GRL2027WebXR.
    /// Called directly inside RestWebClient (before UnityWebRequest creation) and
    /// RaceAnnouncerClientPlayer (before UnityWebRequestMultimedia.GetAudioClip) so NO serialized
    /// Inspector IP/port (e.g. :8001 or LAN IP) can ever leak in WebGL builds.
    /// </summary>
    public static class WebOriginResolver
    {
        public static string RewriteForBrowser(string urlOrPath)
        {
            if (string.IsNullOrWhiteSpace(urlOrPath))
            {
                return string.Empty;
            }

            string trimmed = urlOrPath.Trim();

#if UNITY_WEBGL && !UNITY_EDITOR
            string sameOrigin = string.Empty;
            string absUrl = Application.absoluteURL;
            if (!string.IsNullOrWhiteSpace(absUrl) && Uri.TryCreate(absUrl, UriKind.Absolute, out Uri pageUri))
            {
                sameOrigin = pageUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            }

            if (trimmed.StartsWith("/"))
            {
                return string.IsNullOrEmpty(sameOrigin) ? trimmed : sameOrigin + trimmed;
            }

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri parsedTargetUri) &&
                (parsedTargetUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 parsedTargetUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                string pathAndQuery = parsedTargetUri.PathAndQuery;
                if (string.IsNullOrEmpty(pathAndQuery))
                {
                    pathAndQuery = "/";
                }

                return string.IsNullOrEmpty(sameOrigin) ? pathAndQuery : sameOrigin + pathAndQuery;
            }

            string rel = "/" + trimmed;
            return string.IsNullOrEmpty(sameOrigin) ? rel : sameOrigin + rel;
#else
            return trimmed;
#endif
        }
    }
}
