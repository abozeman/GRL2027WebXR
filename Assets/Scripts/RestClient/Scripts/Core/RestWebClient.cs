using System.Collections;
using System.Collections.Generic;
using Assets.Scripts.Config;
using RestClient.Core.Models;
using RestClient.Core.Singletons;
using UnityEngine;
using UnityEngine.Networking;

namespace RestClient.Core
{
    public class RestWebClient : Singleton<RestWebClient>
    {
        private const string DefaultContentType = "application/json";

        private static string SafeGetResponseBody(UnityWebRequest webRequest)
        {
            if (webRequest == null || webRequest.downloadHandler == null)
            {
                return string.Empty;
            }

            byte[] raw = webRequest.downloadHandler.data;
            if (raw == null || raw.Length == 0)
            {
                return string.Empty;
            }

            return System.Text.Encoding.UTF8.GetString(raw);
        }

        /// <summary>
        /// HTTP GET request (WebGL-safe null-byte downloadHandler guard).
        /// </summary>
        public IEnumerator HttpGet(string url, System.Action<Response> callback)
        {
            string resolvedUrl = WebOriginResolver.RewriteForBrowser(url);
            using (UnityWebRequest webRequest = UnityWebRequest.Get(resolvedUrl))
            {
                yield return webRequest.SendWebRequest();

                string data = SafeGetResponseBody(webRequest);
                if (webRequest.result == UnityWebRequest.Result.ConnectionError ||
                    webRequest.result == UnityWebRequest.Result.DataProcessingError)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Data = data
                    });
                }
                else if (webRequest.isDone)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Data = data
                    });
                }
            }
        }

        /// <summary>
        /// HTTP DELETE request (WebGL-safe).
        /// </summary>
        public IEnumerator HttpDelete(string url, System.Action<Response> callback)
        {
            string resolvedUrl = WebOriginResolver.RewriteForBrowser(url);
            using (UnityWebRequest webRequest = UnityWebRequest.Delete(resolvedUrl))
            {
                webRequest.downloadHandler = new DownloadHandlerBuffer();
                yield return webRequest.SendWebRequest();

                string data = SafeGetResponseBody(webRequest);
                if (webRequest.result == UnityWebRequest.Result.ConnectionError ||
                    webRequest.result == UnityWebRequest.Result.DataProcessingError)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Data = data
                    });
                }
                else if (webRequest.isDone)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Data = data
                    });
                }
            }
        }

        /// <summary>
        /// HTTP POST request with raw UTF-8 JSON body and WebGL-safe null-byte response guard.
        /// </summary>
        public IEnumerator HttpPost(string url, string body, System.Action<Response> callback, IEnumerable<RequestHeader> headers = null)
        {
            string resolvedUrl = WebOriginResolver.RewriteForBrowser(url);
            byte[] bodyBytes = string.IsNullOrEmpty(body)
                ? System.Array.Empty<byte>()
                : System.Text.Encoding.UTF8.GetBytes(body);

            using (UnityWebRequest webRequest = new UnityWebRequest(resolvedUrl, UnityWebRequest.kHttpVerbPOST))
            {
                webRequest.uploadHandler = new UploadHandlerRaw(bodyBytes)
                {
                    contentType = DefaultContentType
                };
                webRequest.downloadHandler = new DownloadHandlerBuffer();

                bool hasContentTypeHeader = false;
                if (headers != null)
                {
                    foreach (RequestHeader header in headers)
                    {
                        if (header == null || string.IsNullOrWhiteSpace(header.Key)) continue;
                        if (string.Equals(header.Key, "Content-Type", System.StringComparison.OrdinalIgnoreCase))
                        {
                            hasContentTypeHeader = true;
                        }
                        webRequest.SetRequestHeader(header.Key, header.Value ?? string.Empty);
                    }
                }

                if (!hasContentTypeHeader)
                {
                    webRequest.SetRequestHeader("Content-Type", DefaultContentType);
                }

                yield return webRequest.SendWebRequest();

                string data = SafeGetResponseBody(webRequest);
                if (webRequest.result == UnityWebRequest.Result.ConnectionError ||
                    webRequest.result == UnityWebRequest.Result.DataProcessingError)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Data = data
                    });
                }
                else if (webRequest.isDone)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Data = data
                    });
                }
            }
        }

        /// <summary>
        /// HTTP PUT request with raw UTF-8 JSON body and WebGL-safe null-byte response guard.
        /// </summary>
        public IEnumerator HttpPut(string url, string body, System.Action<Response> callback, IEnumerable<RequestHeader> headers = null)
        {
            string resolvedUrl = WebOriginResolver.RewriteForBrowser(url);
            byte[] bodyBytes = string.IsNullOrEmpty(body)
                ? System.Array.Empty<byte>()
                : System.Text.Encoding.UTF8.GetBytes(body);

            using (UnityWebRequest webRequest = new UnityWebRequest(resolvedUrl, UnityWebRequest.kHttpVerbPUT))
            {
                webRequest.uploadHandler = new UploadHandlerRaw(bodyBytes)
                {
                    contentType = DefaultContentType
                };
                webRequest.downloadHandler = new DownloadHandlerBuffer();

                bool hasContentTypeHeader = false;
                if (headers != null)
                {
                    foreach (RequestHeader header in headers)
                    {
                        if (header == null || string.IsNullOrWhiteSpace(header.Key)) continue;
                        if (string.Equals(header.Key, "Content-Type", System.StringComparison.OrdinalIgnoreCase))
                        {
                            hasContentTypeHeader = true;
                        }
                        webRequest.SetRequestHeader(header.Key, header.Value ?? string.Empty);
                    }
                }

                if (!hasContentTypeHeader)
                {
                    webRequest.SetRequestHeader("Content-Type", DefaultContentType);
                }

                yield return webRequest.SendWebRequest();

                string data = SafeGetResponseBody(webRequest);
                if (webRequest.result == UnityWebRequest.Result.ConnectionError ||
                    webRequest.result == UnityWebRequest.Result.DataProcessingError)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Data = data
                    });
                }
                else if (webRequest.isDone)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Data = data
                    });
                }
            }
        }

        /// <summary>
        /// HTTP HEAD request (WebGL-safe).
        /// </summary>
        public IEnumerator HttpHead(string url, System.Action<Response> callback)
        {
            string resolvedUrl = WebOriginResolver.RewriteForBrowser(url);
            using (UnityWebRequest webRequest = UnityWebRequest.Head(resolvedUrl))
            {
                yield return webRequest.SendWebRequest();

                if (webRequest.result == UnityWebRequest.Result.ConnectionError ||
                    webRequest.result == UnityWebRequest.Result.DataProcessingError)
                {
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error
                    });
                }
                else if (webRequest.isDone)
                {
                    var responseHeaders = webRequest.GetResponseHeaders();
                    callback?.Invoke(new Response
                    {
                        StatusCode = webRequest.responseCode,
                        Error = webRequest.error,
                        Headers = responseHeaders
                    });
                }
            }
        }
    }
}
