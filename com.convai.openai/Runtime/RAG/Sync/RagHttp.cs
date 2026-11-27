using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace OpenAI.RAG
{
    /// <summary>A request header row editable in the Inspector.</summary>
    [Serializable]
    public sealed class RagHttpHeader
    {
        public string name;
        [Tooltip("Header value. Avoid shipping long-lived secrets in builds; prefer short-lived device tokens.")]
        public string value;
    }

    /// <summary>Minimal awaitable UnityWebRequest helper used by the sync plugins (main thread only).</summary>
    public static class RagHttp
    {
        public struct Response
        {
            public long Status;
            public string Body;
            public string Error;
            /// <summary>True for 2xx.</summary>
            public bool Ok => Status >= 200 && Status < 300 && string.IsNullOrEmpty(Error);
            /// <summary>True for a 4xx that retrying will not fix (everything except 408 and 429).</summary>
            public bool PermanentFailure => Status >= 400 && Status < 500 && Status != 408 && Status != 429;
        }

        public static async Task<Response> SendAsync(string method, string url, string jsonBody, IEnumerable<RagHttpHeader> headers, int timeoutSeconds, CancellationToken ct)
        {
            using (var req = new UnityWebRequest(url, method))
            {
                if (jsonBody != null)
                {
                    req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
                    req.SetRequestHeader("Content-Type", "application/json");
                }
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Accept", "application/json");
                if (headers != null)
                {
                    foreach (var h in headers)
                    {
                        if (h != null && !string.IsNullOrWhiteSpace(h.name) && h.value != null) req.SetRequestHeader(h.name.Trim(), h.value.Trim());
                    }
                }
                req.timeout = Mathf.Max(1, timeoutSeconds);

                var op = req.SendWebRequest();
                while (!op.isDone)
                {
                    if (ct.IsCancellationRequested)
                    {
                        req.Abort();
                        ct.ThrowIfCancellationRequested();
                    }
                    await Task.Yield();
                }

                bool transportError = req.result == UnityWebRequest.Result.ConnectionError || req.result == UnityWebRequest.Result.DataProcessingError;
                return new Response
                {
                    Status = req.responseCode,
                    Body = req.downloadHandler?.text,
                    Error = transportError ? (req.error ?? "connection error") : (req.responseCode >= 200 && req.responseCode < 300 ? null : $"HTTP {req.responseCode}: {Truncate(req.downloadHandler?.text, 300)}")
                };
            }
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }
}
