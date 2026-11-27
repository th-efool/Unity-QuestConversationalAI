using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;
using OpenAI.RAG;

namespace OpenAI
{
    /// <summary>
    /// Buffers conversation transcripts, tool executions, and RAG lookups in Direct OpenAI mode
    /// and uploads them periodically (plus on shutdown) to serverless arture-appsite /api/conversations/ingest.
    /// Failed/offline payloads are spooled to persistentDataPath and retried in the background and on next startup.
    /// Payloads the server rejects permanently (4xx other than 408/429) are moved to a "rejected" folder so they
    /// can never block the queue.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ConversationTranscriptUploader : MonoBehaviour
    {
        private const int MaxEventsPerBatch = 400; // server accepts at most 500 events per request
        private const float SpoolRetrySeconds = 60f;

        private RealtimeConversationManager _manager;
        private RagConversationBridge _ragBridge;

        private string _conversationId;
        private DateTime _startedAtUtc;
        private int _sequence;
        private readonly List<JObject> _pendingEvents = new List<JObject>();
        private float _nextSyncTime;
        private float _nextSpoolRetryTime;
        private bool _flushing;
        private bool _retrying;
        private bool _completedSent;
        private string _pendingDir;
        private string _rejectedDir;

        private void Awake()
        {
            _manager = GetComponent<RealtimeConversationManager>();
            if (_manager == null) _manager = FindAnyObjectByType<RealtimeConversationManager>();
            _conversationId = Guid.NewGuid().ToString();
            _startedAtUtc = DateTime.UtcNow;
            _pendingDir = Path.Combine(Application.persistentDataPath, "pending_transcripts");
            _rejectedDir = Path.Combine(_pendingDir, "rejected");
        }

        private void OnEnable()
        {
            // Coroutines die with the component; never leave a flag stuck from a previous enable cycle.
            _flushing = false;
            _retrying = false;

            if (_ragBridge == null)
            {
                _ragBridge = GetComponent<RagConversationBridge>();
                if (_ragBridge == null) _ragBridge = FindAnyObjectByType<RagConversationBridge>();
            }

            if (_completedSent)
            {
                // Re-enabled after a completed upload: continue as a new conversation record.
                _conversationId = Guid.NewGuid().ToString();
                _startedAtUtc = DateTime.UtcNow;
                _sequence = 0;
                _completedSent = false;
            }

            if (_manager != null)
            {
                _manager.onUserTranscript.AddListener(HandleUserTranscript);
                _manager.AgentItemFinished += HandleAgentItemFinished;
                _manager.ToolCallCompleted += HandleToolCallCompleted;
            }
            if (_ragBridge != null)
            {
                _ragBridge.onRagQueryStarted.AddListener(HandleRagQueryStarted);
                _ragBridge.onRagResultsReceived.AddListener(HandleRagResults);
            }
            _nextSyncTime = Time.realtimeSinceStartup + SyncInterval;
            _nextSpoolRetryTime = 0f;
        }

        private void OnDisable()
        {
            if (_manager != null)
            {
                _manager.onUserTranscript.RemoveListener(HandleUserTranscript);
                _manager.AgentItemFinished -= HandleAgentItemFinished;
                _manager.ToolCallCompleted -= HandleToolCallCompleted;
            }
            if (_ragBridge != null)
            {
                _ragBridge.onRagQueryStarted.RemoveListener(HandleRagQueryStarted);
                _ragBridge.onRagResultsReceived.RemoveListener(HandleRagResults);
            }
            FlushSyncOrSpool("session_disabled");
        }

        private void OnApplicationQuit()
        {
            FlushSyncOrSpool("application_quit");
        }

        private void OnApplicationPause(bool paused)
        {
            // Mobile OSes may kill a paused app without OnApplicationQuit: persist what we have (session stays active).
            if (paused && _pendingEvents.Count > 0 && Enabled)
            {
                foreach (var json in BuildPayloads("active", null)) SaveSpoolFile(json);
                _pendingEvents.Clear();
            }
        }

        private bool Enabled => _manager != null && _manager.Config != null && !string.IsNullOrWhiteSpace(_manager.Config.websiteApiBaseUrl);

        private float SyncInterval => _manager != null && _manager.Config != null ? Mathf.Max(15f, _manager.Config.transcriptSyncIntervalSeconds) : 120f;

        private void Update()
        {
            if (!Enabled) return;
            float now = Time.realtimeSinceStartup;

            if (now >= _nextSyncTime && _pendingEvents.Count > 0 && !_flushing)
            {
                _nextSyncTime = now + SyncInterval;
                StartCoroutine(UploadBatchesCoroutine(BuildPayloads("active", null)));
                _pendingEvents.Clear();
            }

            if (now >= _nextSpoolRetryTime && !_retrying && !_flushing)
            {
                _nextSpoolRetryTime = now + SpoolRetrySeconds;
                StartCoroutine(RetrySpooledBatchesCoroutine());
            }
        }

        private void HandleUserTranscript(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            QueueEvent(new JObject
            {
                ["eventKey"] = $"user:{++_sequence}",
                ["sequence"] = _sequence,
                ["kind"] = "transcript",
                ["occurredAt"] = DateTime.UtcNow.ToString("o"),
                ["status"] = "completed",
                ["role"] = "user",
                ["text"] = text.Trim()
            });
        }

        private void HandleAgentItemFinished(string itemId, string transcript, bool incomplete)
        {
            if (string.IsNullOrWhiteSpace(transcript)) return;
            int seq = ++_sequence;
            string key = !string.IsNullOrWhiteSpace(itemId) ? $"assistant:{itemId}" : $"assistant:{seq}";
            QueueEvent(new JObject
            {
                ["eventKey"] = key,
                ["sequence"] = seq,
                ["kind"] = "transcript",
                ["occurredAt"] = DateTime.UtcNow.ToString("o"),
                ["status"] = incomplete ? "interrupted" : "completed",
                ["role"] = "assistant",
                ["text"] = transcript.Trim()
            });
        }

        private void HandleToolCallCompleted(string callId, string toolName, string argsJson, string resultJson)
        {
            int seq = ++_sequence;
            QueueEvent(new JObject
            {
                ["eventKey"] = $"tool:{(!string.IsNullOrEmpty(callId) ? callId : seq.ToString())}",
                ["sequence"] = seq,
                ["kind"] = "tool",
                ["occurredAt"] = DateTime.UtcNow.ToString("o"),
                ["status"] = "succeeded",
                ["name"] = toolName ?? "unknown",
                ["callId"] = callId ?? string.Empty,
                ["arguments"] = ParseOrString(argsJson),
                ["result"] = ParseOrString(resultJson)
            });
        }

        private void HandleRagQueryStarted(string query)
        {
            QueueEvent(new JObject
            {
                ["eventKey"] = $"rag_q:{_conversationId}:{++_sequence}",
                ["sequence"] = _sequence,
                ["kind"] = "knowledge",
                ["occurredAt"] = DateTime.UtcNow.ToString("o"),
                ["status"] = "searching",
                ["query"] = query ?? string.Empty,
                ["backend"] = _ragBridge != null && _ragBridge.ragConfig != null ? _ragBridge.ragConfig.backendType.ToString() : "local"
            });
        }

        private void HandleRagResults(List<RagSearchResult> results)
        {
            var names = new JArray();
            if (results != null)
            {
                foreach (var r in results)
                {
                    if (r?.chunk != null) names.Add($"{r.chunk.sourceName} (#{r.chunk.chunkIndex}, score {r.score:F2})");
                }
            }
            QueueEvent(new JObject
            {
                ["eventKey"] = $"rag_r:{_conversationId}:{++_sequence}",
                ["sequence"] = _sequence,
                ["kind"] = "knowledge",
                ["occurredAt"] = DateTime.UtcNow.ToString("o"),
                ["status"] = (results != null && results.Count > 0) ? "retrieved" : "no_sources",
                ["mode"] = _ragBridge != null && _ragBridge.LocalCache != null && _ragBridge.LocalCache.IsReady ? "local_cache" : "remote_vector",
                ["sources"] = names
            });
        }

        private void QueueEvent(JObject evt)
        {
            _pendingEvents.Add(evt);
        }

        /// <summary>Splits buffered events into server-sized payloads (an empty list still yields one status payload).</summary>
        private List<string> BuildPayloads(string status, string endReason)
        {
            var payloads = new List<string>();
            int total = _pendingEvents.Count;
            int start = 0;
            do
            {
                int count = Math.Min(MaxEventsPerBatch, total - start);
                bool last = start + count >= total;
                var batch = new JArray();
                for (int i = start; i < start + count; i++) batch.Add(_pendingEvents[i]);
                payloads.Add(BuildPayload(last ? status : "active", last ? endReason : null, batch).ToString(Formatting.None));
                start += count;
            } while (start < total);
            return payloads;
        }

        private JObject BuildPayload(string status, string endReason, JArray batch)
        {
            var cfg = _manager != null ? _manager.Config : null;
            return new JObject
            {
                ["conversationId"] = _conversationId,
                ["assetCode"] = !string.IsNullOrWhiteSpace(cfg?.assetCode) ? cfg.assetCode.Trim() : "ATR-DEMO-PUMP-001",
                ["model"] = "gpt-realtime-2.1-mini",
                ["status"] = status,
                ["startedAt"] = _startedAtUtc.ToString("o"),
                ["lastSeenAt"] = DateTime.UtcNow.ToString("o"),
                ["endedAt"] = status == "completed" ? DateTime.UtcNow.ToString("o") : null,
                ["endReason"] = endReason,
                ["corporationCode"] = !string.IsNullOrWhiteSpace(cfg?.corporationCode) ? cfg.corporationCode.Trim() : "CORP-ARTURE-MFG",
                ["factoryCode"] = !string.IsNullOrWhiteSpace(cfg?.factoryCode) ? cfg.factoryCode.Trim() : "FAC-PUNE-01",
                ["workerPhone"] = cfg?.workerPhone ?? string.Empty,
                ["workerName"] = cfg?.workerName ?? string.Empty,
                ["taskType"] = !string.IsNullOrWhiteSpace(cfg?.defaultTaskType) ? cfg.defaultTaskType.Trim() : "Maintenance",
                ["events"] = batch
            };
        }

        private string IngestUrl => _manager.Config.websiteApiBaseUrl.TrimEnd('/') + "/api/conversations/ingest";

        private UnityWebRequest CreateRequest(string json)
        {
            var cfg = _manager.Config;
            var req = new UnityWebRequest(IngestUrl, UnityWebRequest.kHttpVerbPOST)
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = 15
            };
            req.SetRequestHeader("Content-Type", "application/json");
            if (!string.IsNullOrWhiteSpace(cfg.websiteIngestKey))
                req.SetRequestHeader("x-arture-ingest-key", cfg.websiteIngestKey.Trim());
            return req;
        }

        private static bool IsPermanentFailure(UnityWebRequest req)
        {
            long c = req.responseCode;
            return req.result == UnityWebRequest.Result.ProtocolError && c >= 400 && c < 500 && c != 408 && c != 429;
        }

        private IEnumerator UploadBatchesCoroutine(List<string> payloads)
        {
            if (!Enabled) yield break;
            _flushing = true;
            try
            {
                for (int i = 0; i < payloads.Count; i++)
                {
                    string json = payloads[i];
                    using (var req = CreateRequest(json))
                    {
                        yield return req.SendWebRequest();
                        if (req.result == UnityWebRequest.Result.Success) continue;

                        if (IsPermanentFailure(req))
                        {
                            Debug.LogWarning($"[Arture.Sync] Transcript batch rejected ({req.responseCode}): {req.downloadHandler?.text}. Saved under pending_transcripts/rejected.");
                            SaveSpoolFile(json, _rejectedDir);
                        }
                        else
                        {
                            Debug.LogWarning($"[Arture.Sync] Transcript batch upload failed ({req.responseCode}): {req.error}. Spooling remaining batch(es) for retry.");
                            for (int j = i; j < payloads.Count; j++) SaveSpoolFile(payloads[j]);
                            yield break;
                        }
                    }
                }
            }
            finally
            {
                _flushing = false;
            }
        }

        private void FlushSyncOrSpool(string reason)
        {
            if (!Enabled) return;
            // Nothing new since the session was already closed out: don't write empty duplicate "completed" records.
            if (_pendingEvents.Count == 0 && (_completedSent || _sequence == 0)) return;

            foreach (var json in BuildPayloads("completed", reason)) SaveSpoolFile(json);
            _pendingEvents.Clear();
            _completedSent = true;
            // On quit/disable we cannot rely on a coroutine finishing; the spool is retried on next tick/startup.
        }

        private void SaveSpoolFile(string json, string dir = null)
        {
            try
            {
                dir = dir ?? _pendingDir;
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}.json");
                File.WriteAllText(file, json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Arture.Sync] Could not spool transcript batch: {ex.Message}");
            }
        }

        private IEnumerator RetrySpooledBatchesCoroutine()
        {
            if (!Enabled || !Directory.Exists(_pendingDir)) yield break;
            _retrying = true;
            try
            {
                string[] files = Directory.GetFiles(_pendingDir, "*.json");
                Array.Sort(files, StringComparer.Ordinal);

                foreach (var file in files)
                {
                    string json;
                    try { json = File.ReadAllText(file, Encoding.UTF8); }
                    catch { continue; }

                    using (var req = CreateRequest(json))
                    {
                        yield return req.SendWebRequest();

                        if (req.result == UnityWebRequest.Result.Success)
                        {
                            TryDelete(file);
                        }
                        else if (IsPermanentFailure(req))
                        {
                            // A payload the server will never accept must not block every newer batch.
                            Debug.LogWarning($"[Arture.Sync] Spooled transcript rejected ({req.responseCode}); moved to pending_transcripts/rejected.");
                            try
                            {
                                Directory.CreateDirectory(_rejectedDir);
                                File.Move(file, Path.Combine(_rejectedDir, Path.GetFileName(file)));
                            }
                            catch { TryDelete(file); }
                        }
                        else
                        {
                            break; // still offline; try again later
                        }
                    }
                }
            }
            finally
            {
                _retrying = false;
            }
        }

        private static void TryDelete(string file)
        {
            try { File.Delete(file); } catch { }
        }

        private static JToken ParseOrString(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return JValue.CreateNull();
            try { return JToken.Parse(raw); }
            catch { return new JValue(raw); }
        }
    }
}
