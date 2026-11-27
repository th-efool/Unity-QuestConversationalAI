using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OpenAI.RAG
{
    /// <summary>
    /// No-code pull source for any JSON REST endpoint (machine registry, CMMS work orders, sensor summaries, FAQ
    /// CMS...). Each JSON object becomes one searchable record. Configure the field mapping in the Inspector.
    /// Supports full snapshots or incremental pulls via a "since" query parameter.
    /// </summary>
    [AddComponentMenu("OpenAI/RAG/HTTP JSON Knowledge Source")]
    public sealed class HttpJsonSyncSource : KnowledgeSyncSourceComponent
    {
        [Header("Endpoint")]
        [Tooltip("GET endpoint returning JSON. Empty disables this source.")]
        public string url = "";

        public List<RagHttpHeader> headers = new List<RagHttpHeader>();

        [Range(5, 120)] public int timeoutSeconds = 20;

        [Tooltip("Append corporationCode/factoryCode query parameters from the active tenant.")]
        public bool sendTenantQuery = true;

        [Header("Response Mapping")]
        [Tooltip("Dot path to the array of items (e.g. 'machines' or 'data.items'). Empty = the response itself is the array.")]
        public string itemsPath = "";

        [Tooltip("Field holding the unique id (dot paths allowed).")]
        public string idField = "id";

        [Tooltip("Field used as the record title / citation source name.")]
        public string titleField = "name";

        [Tooltip("Optional fixed citation source name for every record (e.g. 'Maintenance log'). Overrides titleField for citations.")]
        public string documentTitle = "";

        [Tooltip("Optional template, e.g. '{name} ({assetCode}) is {status} at {location}.' Empty = 'field: value' lines of textFields.")]
        [TextArea(2, 5)] public string textTemplate = "";

        [Tooltip("Fields rendered as 'field: value' lines when no template is set. Empty = every scalar field.")]
        public string[] textFields = Array.Empty<string>();

        [Tooltip("Optional field copied into machineName (helps BM25 and the manifest).")]
        public string machineNameField = "";

        [Tooltip("Optional field copied into tags.")]
        public string tagsField = "";

        [Tooltip("Optional field; when truthy the record is treated as deleted (soft deletes / archivedAt).")]
        public string deletedField = "";

        [Header("Change Tracking")]
        [Tooltip("True when every response contains the complete set (records missing from it are removed locally).")]
        public bool fullSnapshot = true;

        [Tooltip("Field with the last-modified timestamp. Used to build the cursor for incremental pulls.")]
        public string updatedAtField = "updatedAt";

        [Tooltip("Query parameter for incremental pulls (e.g. 'since'). Only used when fullSnapshot is false.")]
        public string incrementalQueryParam = "since";

        [Tooltip("Maximum characters of the raw item JSON kept as metadata.")]
        [Range(0, 8000)] public int maxMetadataChars = 2000;

        public override async Task<KnowledgePullResult> PullAsync(KnowledgePullRequest request, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(url)) return new KnowledgePullResult { IsFullSnapshot = false }; // disabled: no-op success

            string requestUrl = BuildUrl(request);
            var response = await RagHttp.SendAsync("GET", requestUrl, null, headers, timeoutSeconds, cancellationToken);
            if (!response.Ok) return KnowledgePullResult.Failed(response.Error);

            JToken root;
            try { root = JToken.Parse(string.IsNullOrWhiteSpace(response.Body) ? "[]" : response.Body); }
            catch (JsonException ex) { return KnowledgePullResult.Failed("invalid JSON: " + ex.Message); }

            var items = string.IsNullOrWhiteSpace(itemsPath) ? root : root.SelectToken(itemsPath.Trim());
            if (!(items is JArray array)) return KnowledgePullResult.Failed($"'{(string.IsNullOrWhiteSpace(itemsPath) ? "<root>" : itemsPath)}' is not a JSON array");

            var result = new KnowledgePullResult { IsFullSnapshot = fullSnapshot || request == null || request.FullResync && string.IsNullOrWhiteSpace(incrementalQueryParam) };
            string maxCursor = request?.Cursor;

            foreach (var token in array)
            {
                if (!(token is JObject item)) continue;
                string id = Scalar(item, idField) ?? Scalar(item, "_id") ?? Scalar(item, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;

                string updated = Scalar(item, updatedAtField);
                if (!string.IsNullOrEmpty(updated) && CompareCursor(updated, maxCursor) > 0) maxCursor = updated;

                if (!string.IsNullOrWhiteSpace(deletedField) && IsTruthy(item.SelectToken(deletedField)))
                {
                    result.DeletedIds.Add(id);
                    continue;
                }

                string text = Render(item);
                if (string.IsNullOrWhiteSpace(text)) continue;

                string meta = item.ToString(Formatting.None);
                if (maxMetadataChars <= 0) meta = string.Empty;
                else if (meta.Length > maxMetadataChars) meta = string.Empty; // never store truncated (invalid) JSON

                string citation = !string.IsNullOrWhiteSpace(documentTitle) ? documentTitle.Trim() : (Scalar(item, titleField) ?? SourceId);
                var chunk = new DocumentChunk(id, id, citation, 0, text, null, meta,
                    machineName: Scalar(item, machineNameField), tags: Scalar(item, tagsField));
                if (string.IsNullOrWhiteSpace(chunk.corporationCode)) chunk.corporationCode = Scalar(item, "corporationCode") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(chunk.factoryCode)) chunk.factoryCode = Scalar(item, "factoryCode") ?? string.Empty;

                // Records from other tenants never enter this device's store.
                if (request?.Tenant != null && !request.Tenant.IsEmpty
                    && (!string.IsNullOrWhiteSpace(chunk.corporationCode) || !string.IsNullOrWhiteSpace(chunk.factoryCode))
                    && !request.Tenant.Matches(chunk))
                {
                    if (!result.IsFullSnapshot) result.DeletedIds.Add(id);
                    continue;
                }

                result.Upserts.Add(chunk);
            }

            result.NextCursor = maxCursor;
            return result;
        }

        private string BuildUrl(KnowledgePullRequest request)
        {
            var sb = new StringBuilder(url.Trim());
            char sep = url.Contains("?") ? '&' : '?';
            void Add(string k, string v)
            {
                if (string.IsNullOrWhiteSpace(v)) return;
                sb.Append(sep).Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));
                sep = '&';
            }

            if (sendTenantQuery && request?.Tenant != null)
            {
                Add("corporationCode", request.Tenant.corporationCode);
                Add("factoryCode", request.Tenant.factoryCode);
            }
            if (!fullSnapshot && !string.IsNullOrWhiteSpace(incrementalQueryParam) && request != null && !request.FullResync)
            {
                Add(incrementalQueryParam.Trim(), request.Cursor);
            }
            return sb.ToString();
        }

        private string Render(JObject item)
        {
            if (!string.IsNullOrWhiteSpace(textTemplate))
            {
                var sb = new StringBuilder();
                int i = 0;
                while (i < textTemplate.Length)
                {
                    int open = textTemplate.IndexOf('{', i);
                    if (open < 0) { sb.Append(textTemplate, i, textTemplate.Length - i); break; }
                    int close = textTemplate.IndexOf('}', open + 1);
                    if (close < 0) { sb.Append(textTemplate, i, textTemplate.Length - i); break; }
                    sb.Append(textTemplate, i, open - i);
                    sb.Append(Scalar(item, textTemplate.Substring(open + 1, close - open - 1)) ?? string.Empty);
                    i = close + 1;
                }
                return sb.ToString().Trim();
            }

            var lines = new StringBuilder();
            string title = Scalar(item, titleField);
            if (!string.IsNullOrWhiteSpace(title)) lines.AppendLine(title);

            if (textFields != null && textFields.Length > 0)
            {
                foreach (var f in textFields)
                {
                    string v = Scalar(item, f);
                    if (!string.IsNullOrWhiteSpace(v)) lines.Append(f.Trim()).Append(": ").AppendLine(v);
                }
            }
            else
            {
                foreach (var p in item.Properties())
                {
                    if (p.Value is JValue v && v.Type != JTokenType.Null && p.Name != titleField)
                    {
                        string s = ScalarToString(v);
                        if (!string.IsNullOrWhiteSpace(s)) lines.Append(p.Name).Append(": ").AppendLine(s);
                    }
                }
            }
            return lines.ToString().Trim();
        }

        private static string Scalar(JObject item, string path)
        {
            if (item == null || string.IsNullOrWhiteSpace(path)) return null;
            JToken t;
            try { t = item.SelectToken(path.Trim()); }
            catch (JsonException) { return null; }
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t is JValue v) return ScalarToString(v);
            if (t is JObject o && o["$oid"] != null) return o["$oid"].ToString(); // Mongo extended JSON ids
            if (t is JArray a)
            {
                var parts = new List<string>();
                foreach (var x in a) if (x is JValue xv) parts.Add(ScalarToString(xv));
                return parts.Count > 0 ? string.Join(", ", parts) : null;
            }
            return null;
        }

        private static string ScalarToString(JValue v)
        {
            switch (v.Type)
            {
                case JTokenType.Date: return ((DateTime)v.Value).ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
                case JTokenType.Float: return Convert.ToDouble(v.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                default: return Convert.ToString(v.Value, CultureInfo.InvariantCulture);
            }
        }

        private static bool IsTruthy(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null || t.Type == JTokenType.Undefined) return false;
            if (t.Type == JTokenType.Boolean) return (bool)t;
            if (t.Type == JTokenType.String) return !string.IsNullOrWhiteSpace((string)t) && !string.Equals((string)t, "false", StringComparison.OrdinalIgnoreCase);
            return true; // a timestamp/number such as archivedAt
        }

        private static int CompareCursor(string a, string b)
        {
            if (b == null) return 1;
            if (DateTime.TryParse(a, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var da)
                && DateTime.TryParse(b, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var db))
                return da.CompareTo(db);
            if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var na) && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var nb))
                return na.CompareTo(nb);
            return string.CompareOrdinal(a, b);
        }
    }
}
