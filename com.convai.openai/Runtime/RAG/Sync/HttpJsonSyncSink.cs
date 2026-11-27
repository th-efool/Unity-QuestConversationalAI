using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OpenAI.RAG
{
    /// <summary>
    /// No-code push sink: POSTs batches of app-owned record changes to your backend.
    /// <para>Request body:
    /// <c>{ "items": [ { "opId", "op": "upsert"|"delete", "sourceId", "id", "changedAt", "record": { ... } } ] }</c></para>
    /// <para>Respond 2xx to accept the whole batch, or return <c>{ "acceptedOpIds": [...], "rejectedOpIds": [...] }</c>
    /// for per-item results. A permanent 4xx on a batch is retried item by item so one bad record never blocks the rest.
    /// Use <c>opId</c> for idempotency: the same op can be delivered more than once after a timeout.</para>
    /// </summary>
    [AddComponentMenu("OpenAI/RAG/HTTP JSON Knowledge Sink")]
    public sealed class HttpJsonSyncSink : KnowledgeSyncSinkComponent
    {
        [Tooltip("POST endpoint. Empty disables the sink (changes stay safely queued on the device).")]
        public string url = "";

        public List<RagHttpHeader> headers = new List<RagHttpHeader>();

        [Range(5, 120)] public int timeoutSeconds = 20;

        [Tooltip("Include the embedding vector in each upserted record (lets the backend skip re-embedding).")]
        public bool includeEmbeddings = false;

        public override bool Accepts(string source)
        {
            return !string.IsNullOrWhiteSpace(url) && base.Accepts(source);
        }

        public override async Task<KnowledgePushResult> PushAsync(IReadOnlyList<KnowledgeOutboxItem> items, CancellationToken cancellationToken)
        {
            var result = new KnowledgePushResult();
            if (string.IsNullOrWhiteSpace(url) || items == null || items.Count == 0) return result;

            var response = await PostAsync(items, cancellationToken);
            if (response.Ok)
            {
                ApplyResponse(response.Body, items, result);
                return result;
            }

            if (!response.PermanentFailure)
            {
                result.Error = response.Error;
                return result;
            }

            if (items.Count == 1)
            {
                result.RejectedOpIds.Add(items[0].OpId);
                Debug.LogWarning($"[OpenAI.RAG] {SinkId} rejected record '{items[0].RecordId}': {response.Error}");
                return result;
            }

            // Isolate the bad record(s).
            foreach (var item in items)
            {
                var single = await PostAsync(new[] { item }, cancellationToken);
                if (single.Ok) ApplyResponse(single.Body, new[] { item }, result);
                else if (single.PermanentFailure)
                {
                    result.RejectedOpIds.Add(item.OpId);
                    Debug.LogWarning($"[OpenAI.RAG] {SinkId} rejected record '{item.RecordId}': {single.Error}");
                }
                else
                {
                    result.Error = single.Error;
                    break;
                }
            }
            return result;
        }

        private Task<RagHttp.Response> PostAsync(IReadOnlyList<KnowledgeOutboxItem> items, CancellationToken ct)
        {
            var array = new JArray();
            foreach (var item in items) array.Add(Serialize(item));
            string body = new JObject { ["items"] = array }.ToString(Formatting.None);
            return RagHttp.SendAsync("POST", url.Trim(), body, headers, timeoutSeconds, ct);
        }

        private JObject Serialize(KnowledgeOutboxItem item)
        {
            var obj = new JObject
            {
                ["opId"] = item.OpId,
                ["op"] = item.Kind == KnowledgeOutboxItem.OpKind.Delete ? "delete" : "upsert",
                ["sourceId"] = item.SourceId,
                ["id"] = item.RecordId,
                ["changedAt"] = item.ChangedAtUtc.ToString("o", CultureInfo.InvariantCulture)
            };

            var c = item.Record;
            if (c != null)
            {
                JToken metadata;
                try { metadata = string.IsNullOrWhiteSpace(c.metadataJson) ? new JObject() : JToken.Parse(c.metadataJson); }
                catch (JsonException) { metadata = new JValue(c.metadataJson); }

                var record = new JObject
                {
                    ["id"] = c.id,
                    ["documentId"] = c.documentId,
                    ["sourceName"] = c.sourceName,
                    ["chunkIndex"] = c.chunkIndex,
                    ["text"] = c.text,
                    ["corporationCode"] = c.corporationCode,
                    ["factoryCode"] = c.factoryCode,
                    ["machineName"] = c.machineName,
                    ["tags"] = c.tags,
                    ["documentSummary"] = c.documentSummary,
                    ["metadata"] = metadata
                };
                if (includeEmbeddings && c.embedding != null) record["embedding"] = new JArray(c.embedding);
                obj["record"] = record;
            }
            return obj;
        }

        private static void ApplyResponse(string body, IReadOnlyList<KnowledgeOutboxItem> items, KnowledgePushResult result)
        {
            JObject parsed = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try { parsed = JToken.Parse(body) as JObject; }
                catch (JsonException) { }
            }

            var accepted = parsed?["acceptedOpIds"] as JArray;
            var rejected = parsed?["rejectedOpIds"] as JArray;
            if (accepted == null && rejected == null)
            {
                foreach (var i in items) result.AcceptedOpIds.Add(i.OpId);
                return;
            }
            if (accepted != null) foreach (var t in accepted) result.AcceptedOpIds.Add(t.ToString());
            if (rejected != null) foreach (var t in rejected) result.RejectedOpIds.Add(t.ToString());
        }
    }
}
