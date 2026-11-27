using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace OpenAI.RAG
{
    /// <summary>
    /// Vector store provider implementation for Pinecone Serverless vector database.
    /// Interacts directly with Pinecone Data Plane REST APIs using UnityWebRequest.
    /// Supports Upsert, Similarity Query with metadata, Clear/Delete, and Connection Testing.
    /// </summary>
    public class PineconeVectorProvider : IVectorStoreProvider, IBulkExportProvider
    {
        private const string PineconeApiVersion = "2024-07";

        private readonly RagConfig _config;

        /// <summary>
        /// The vector database backend type represented by this provider.
        /// </summary>
        public VectorBackendType BackendType => VectorBackendType.Pinecone;

        /// <summary>
        /// Initializes a new instance of the PineconeVectorProvider with the specified RAG configuration.
        /// </summary>
        /// <param name="config">RAG configuration asset supplying endpoint URI, namespace, and credentials.</param>
        public PineconeVectorProvider(RagConfig config)
        {
            _config = config;
        }

        /// <summary>
        /// Upserts a batch of document chunks and their embedding vectors into the Pinecone index.
        /// Endpoint: POST {databaseUri}/vectors/upsert
        /// </summary>
        /// <param name="chunks">List of document chunks with pre-computed embedding vectors.</param>
        /// <param name="apiKeyOverride">Optional API key override (e.g. editor admin key).</param>
        /// <returns>Tuple indicating success and error description if failed.</returns>
        public async Task<(bool ok, string error)> UpsertChunksAsync(IReadOnlyList<DocumentChunk> chunks, string apiKeyOverride = null)
        {
            if (chunks == null || chunks.Count == 0)
            {
                return (true, null);
            }

            // Pinecone rejects upsert requests larger than 2 MB; 1536-d vectors plus text metadata
            // can approach that at ~100 records, so send in smaller sub-batches.
            for (int start = 0; start < chunks.Count; start += MaxUpsertBatchSize)
            {
                int count = Math.Min(MaxUpsertBatchSize, chunks.Count - start);
                var sub = new List<DocumentChunk>(count);
                for (int k = 0; k < count; k++)
                {
                    sub.Add(chunks[start + k]);
                }

                var (ok, error) = await UpsertBatchAsync(sub, apiKeyOverride);
                if (!ok)
                {
                    return (false, error);
                }
            }

            return (true, null);
        }

        private const int MaxUpsertBatchSize = 40;

        private async Task<(bool ok, string error)> UpsertBatchAsync(IReadOnlyList<DocumentChunk> chunks, string apiKeyOverride)
        {
            if (chunks == null || chunks.Count == 0)
            {
                return (true, null);
            }

            string apiKey = ResolveApiKey(apiKeyOverride);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return (false, "Pinecone API key is missing. Set runtimeApiKey in RagConfig or provide apiKeyOverride.");
            }

            string baseUri = ResolveBaseUri(out string uriError);
            if (!string.IsNullOrEmpty(uriError))
            {
                return (false, uriError);
            }

            string ns = _config != null ? _config.GetEffectiveCollectionOrTable() : string.Empty;
            var vectorsArray = new JArray();

            for (int i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                if (chunk == null) continue;

                if (chunk.embedding == null || chunk.embedding.Length == 0)
                {
                    return (false, $"Chunk '{chunk.id ?? $"index_{i}"}' has no embedding vector. Generate embeddings before upserting.");
                }

                var valuesArray = new JArray();
                for (int v = 0; v < chunk.embedding.Length; v++)
                {
                    valuesArray.Add(chunk.embedding[v]);
                }

                chunk.HydrateTenantFromMetadataJson();
                var metadata = new JObject
                {
                    ["document_id"] = chunk.documentId ?? string.Empty,
                    ["source_name"] = chunk.sourceName ?? string.Empty,
                    ["chunk_index"] = chunk.chunkIndex,
                    ["text"] = chunk.text ?? string.Empty,
                    ["corporation_code"] = (chunk.corporationCode ?? string.Empty).Trim().ToUpperInvariant(),
                    ["factory_code"] = (chunk.factoryCode ?? string.Empty).Trim().ToUpperInvariant(),
                    ["machine_name"] = chunk.machineName ?? string.Empty,
                    ["tags"] = chunk.tags ?? string.Empty,
                    ["document_summary"] = chunk.documentSummary ?? string.Empty,
                    ["metadata_json"] = chunk.BuildMergedMetadataJson()
                };

                var vectorObj = new JObject
                {
                    ["id"] = !string.IsNullOrEmpty(chunk.id) ? chunk.id : Guid.NewGuid().ToString("N"),
                    ["values"] = valuesArray,
                    ["metadata"] = metadata
                };

                vectorsArray.Add(vectorObj);
            }

            if (vectorsArray.Count == 0)
            {
                return (true, null);
            }

            var requestBody = new JObject
            {
                ["namespace"] = ns ?? string.Empty,
                ["vectors"] = vectorsArray
            };

            string url = $"{baseUri}/vectors/upsert";
            string jsonString = requestBody.ToString(Formatting.None);
            byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonString);

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Api-Key", apiKey);
                request.SetRequestHeader("X-Pinecone-API-Version", PineconeApiVersion);
                request.timeout = 60;

                try
                {
                    await SendWebRequestAsync(request);
                }
                catch (Exception ex)
                {
                    return (false, $"Pinecone upsert network request failed: {ex.Message}");
                }

                long responseCode = request.responseCode;
                string responseText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;

                if (request.result != UnityWebRequest.Result.Success)
                {
                    if (!string.IsNullOrEmpty(responseText) && responseText.IndexOf("document schema", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return await UpsertDocumentsAsync(chunks, baseUri, ns, apiKey);
                    }
                    return (false, FormatHttpError(request, responseCode, responseText));
                }

                return (true, null);
            }
        }

        /// <summary>
        /// Queries the Pinecone vector index for chunks nearest to the query embedding.
        /// Endpoint: POST {databaseUri}/query
        /// </summary>
        /// <param name="queryEmbedding">The query embedding vector.</param>
        /// <param name="topK">Maximum number of results to retrieve.</param>
        /// <param name="minScore">Minimum similarity score threshold (0.0 to 1.0).</param>
        /// <param name="apiKeyOverride">Optional API key override.</param>
        /// <returns>Ranked search results and error description if failed.</returns>
        public async Task<(List<RagSearchResult> results, string error)> QueryAsync(float[] queryEmbedding, int topK, float minScore, string apiKeyOverride = null, RagTenantFilter filter = null)
        {
            if (queryEmbedding == null || queryEmbedding.Length == 0)
            {
                return (null, "Query embedding cannot be null or empty.");
            }

            string apiKey = ResolveApiKey(apiKeyOverride);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return (null, "Pinecone API key is missing. Set runtimeApiKey in RagConfig or provide apiKeyOverride.");
            }

            string baseUri = ResolveBaseUri(out string uriError);
            if (!string.IsNullOrEmpty(uriError))
            {
                return (null, uriError);
            }

            int effectiveTopK = topK > 0 ? topK : (_config != null ? _config.topK : 3);
            if (effectiveTopK <= 0) effectiveTopK = 3;

            string ns = _config != null ? _config.GetEffectiveCollectionOrTable() : string.Empty;

            var vectorArray = new JArray();
            for (int i = 0; i < queryEmbedding.Length; i++)
            {
                vectorArray.Add(queryEmbedding[i]);
            }

            var requestBody = new JObject
            {
                ["namespace"] = ns ?? string.Empty,
                ["vector"] = vectorArray,
                ["topK"] = effectiveTopK,
                ["includeMetadata"] = true,
                ["includeValues"] = false
            };

            if (filter != null && !filter.IsEmpty)
            {
                var filterObj = new JObject();
                // "" = untagged chunk, shared with every tenant (ingestion always writes the field).
                if (!string.IsNullOrWhiteSpace(filter.corporationCode))
                    filterObj["corporation_code"] = new JObject { ["$in"] = new JArray(filter.corporationCode.Trim().ToUpperInvariant(), string.Empty) };
                if (!string.IsNullOrWhiteSpace(filter.factoryCode))
                    filterObj["factory_code"] = new JObject { ["$in"] = new JArray(filter.factoryCode.Trim().ToUpperInvariant(), string.Empty) };
                if (filterObj.Count > 0) requestBody["filter"] = filterObj;
            }

            string url = $"{baseUri}/query";
            string jsonString = requestBody.ToString(Formatting.None);
            byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonString);

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Api-Key", apiKey);
                request.SetRequestHeader("X-Pinecone-API-Version", PineconeApiVersion);
                request.timeout = 30;

                try
                {
                    await SendWebRequestAsync(request);
                }
                catch (Exception ex)
                {
                    return (null, $"Pinecone query network request failed: {ex.Message}");
                }

                long responseCode = request.responseCode;
                string responseText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;

                if (request.result != UnityWebRequest.Result.Success)
                {
                    if (!string.IsNullOrEmpty(responseText) && responseText.IndexOf("document schema", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        int docTopK = (filter != null && !filter.IsEmpty)
                            ? Math.Min(200, Math.Max(effectiveTopK * 10, effectiveTopK))
                            : effectiveTopK;
                        var docSearch = await SearchDocumentsAsync(queryEmbedding, docTopK, minScore, baseUri, ns, apiKey);
                        if (docSearch.results != null && filter != null && !filter.IsEmpty)
                        {
                            docSearch.results.RemoveAll(r => r?.chunk == null || !filter.Matches(r.chunk));
                            if (docSearch.results.Count > effectiveTopK) docSearch.results.RemoveRange(effectiveTopK, docSearch.results.Count - effectiveTopK);
                        }
                        return docSearch;
                    }
                    return (null, FormatHttpError(request, responseCode, responseText));
                }

                if (string.IsNullOrWhiteSpace(responseText))
                {
                    return (new List<RagSearchResult>(), null);
                }

                return ParseQueryResponse(responseText, minScore);
            }
        }

        /// <summary>
        /// Deletes all vectors within the configured namespace in the Pinecone index.
        /// Endpoint: POST {databaseUri}/vectors/delete
        /// </summary>
        /// <param name="apiKeyOverride">Optional API key override (e.g. editor admin key).</param>
        /// <returns>Tuple indicating success and error description if failed.</returns>
        public async Task<(bool ok, string error)> ClearAllAsync(string apiKeyOverride = null)
        {
            string apiKey = ResolveApiKey(apiKeyOverride);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return (false, "Pinecone API key is missing. Set runtimeApiKey in RagConfig or provide apiKeyOverride.");
            }

            string baseUri = ResolveBaseUri(out string uriError);
            if (!string.IsNullOrEmpty(uriError))
            {
                return (false, uriError);
            }

            string ns = _config != null ? _config.GetEffectiveCollectionOrTable() : string.Empty;

            var requestBody = new JObject
            {
                ["deleteAll"] = true,
                ["namespace"] = ns ?? string.Empty
            };

            string url = $"{baseUri}/vectors/delete";
            string jsonString = requestBody.ToString(Formatting.None);
            byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonString);

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Api-Key", apiKey);
                request.SetRequestHeader("X-Pinecone-API-Version", PineconeApiVersion);
                request.timeout = 30;

                try
                {
                    await SendWebRequestAsync(request);
                }
                catch (Exception ex)
                {
                    return (false, $"Pinecone clear network request failed: {ex.Message}");
                }

                long responseCode = request.responseCode;
                string responseText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;

                if (request.result != UnityWebRequest.Result.Success)
                {
                    return (false, FormatHttpError(request, responseCode, responseText));
                }

                return (true, null);
            }
        }

        /// <summary>
        /// Tests connectivity and credentials against the Pinecone index by requesting index statistics.
        /// Endpoint: POST {databaseUri}/describe_index_stats
        /// </summary>
        /// <param name="apiKeyOverride">Optional API key override.</param>
        /// <returns>Tuple indicating success and status/diagnostic message.</returns>
        public async Task<(bool ok, string message)> TestConnectionAsync(string apiKeyOverride = null)
        {
            string apiKey = ResolveApiKey(apiKeyOverride);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return (false, "Pinecone API key is missing. Set runtimeApiKey in RagConfig or provide apiKeyOverride.");
            }

            string baseUri = ResolveBaseUri(out string uriError);
            if (!string.IsNullOrEmpty(uriError))
            {
                return (false, uriError);
            }

            string url = $"{baseUri}/describe_index_stats";
            byte[] bodyRaw = Encoding.UTF8.GetBytes("{}");

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Api-Key", apiKey);
                request.SetRequestHeader("X-Pinecone-API-Version", PineconeApiVersion);
                request.timeout = 20;

                try
                {
                    await SendWebRequestAsync(request);
                }
                catch (Exception ex)
                {
                    return (false, $"Pinecone connection test failed to connect: {ex.Message}");
                }

                long responseCode = request.responseCode;
                string responseText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;

                if (request.result != UnityWebRequest.Result.Success)
                {
                    return (false, FormatHttpError(request, responseCode, responseText));
                }

                try
                {
                    var root = JObject.Parse(responseText);
                    int totalVectors = (int?)root["totalVectorCount"] ?? 0;
                    int dimension = (int?)root["dimension"] ?? 0;
                    string ns = _config != null ? _config.GetEffectiveCollectionOrTable() : string.Empty;

                    string nsInfo = string.Empty;
                    if (!string.IsNullOrEmpty(ns) && root["namespaces"] is JObject nsDict && nsDict[ns] is JObject targetNs)
                    {
                        int nsCount = (int?)targetNs["vectorCount"] ?? 0;
                        nsInfo = $" (Namespace '{ns}' contains {nsCount} vectors)";
                    }

                    return (true, $"Pinecone connection successful! Dimension: {dimension}, Total vectors in index: {totalVectors}{nsInfo}.");
                }
                catch (Exception ex)
                {
                    return (true, $"Pinecone connection successful (HTTP {responseCode}), but could not parse stats JSON: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Downloads every vector or document (metadata, text, and embedding values) from the configured Pinecone
        /// namespace so the knowledge base can be mirrored into <see cref="RagLocalIndex"/>.
        /// Supports both standard vector indexes (2024-07) and document-schema indexes (2026-07).
        /// </summary>
        public async Task<(List<DocumentChunk> chunks, string error)> ExportAllAsync(string apiKeyOverride = null, RagTenantFilter filter = null)
        {
            var all = new List<DocumentChunk>();
            string apiKey = ResolveApiKey(apiKeyOverride);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return (all, "Pinecone API key is missing. Set runtimeApiKey in RagConfig or provide apiKeyOverride.");
            }

            string baseUri = ResolveBaseUri(out string uriError);
            if (!string.IsNullOrEmpty(uriError))
            {
                return (all, uriError);
            }

            string ns = _config != null ? _config.GetEffectiveCollectionOrTable() : string.Empty;
            var allIds = new List<string>();
            string nextToken = null;
            const int maxListPages = 100;
            bool listExhausted = false;

            for (int page = 0; page < maxListPages; page++)
            {
                var sbUrl = new StringBuilder($"{baseUri}/vectors/list?limit=100");
                if (!string.IsNullOrEmpty(ns))
                {
                    sbUrl.Append("&namespace=").Append(Uri.EscapeDataString(ns));
                }
                if (!string.IsNullOrEmpty(nextToken))
                {
                    sbUrl.Append("&paginationToken=").Append(Uri.EscapeDataString(nextToken));
                }

                string responseText;
                using (var request = UnityWebRequest.Get(sbUrl.ToString()))
                {
                    request.downloadHandler = new DownloadHandlerBuffer();
                    request.SetRequestHeader("Api-Key", apiKey);
                    request.SetRequestHeader("X-Pinecone-API-Version", PineconeApiVersion);
                    request.timeout = 30;

                    try
                    {
                        await SendWebRequestAsync(request);
                    }
                    catch (Exception ex)
                    {
                        return (all, $"Pinecone list network request failed: {ex.Message}");
                    }

                    responseText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        if (!string.IsNullOrEmpty(responseText) && responseText.IndexOf("document schema", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return await ExportAllDocumentsAsync(baseUri, ns, apiKey, filter);
                        }
                        return (all, FormatHttpError(request, request.responseCode, responseText));
                    }
                }

                try
                {
                    var (pageIds, next) = ParseListIds(responseText);
                    if (pageIds.Count > 0) allIds.AddRange(pageIds);
                    nextToken = next;
                }
                catch (Exception ex)
                {
                    return (all, $"Failed to parse Pinecone list response: {ex.Message}");
                }

                if (string.IsNullOrEmpty(nextToken))
                {
                    listExhausted = true;
                    break;
                }
            }

            if (!listExhausted)
            {
                return (all, $"Pinecone export truncated: list page cap ({maxListPages} pages) reached with more vectors remaining.");
            }

            if (allIds.Count == 0)
            {
                return (all, null);
            }

            const int fetchBatchSize = 100;
            for (int i = 0; i < allIds.Count; i += fetchBatchSize)
            {
                int count = Math.Min(fetchBatchSize, allIds.Count - i);
                var sbFetch = new StringBuilder($"{baseUri}/vectors/fetch?");
                if (!string.IsNullOrEmpty(ns))
                {
                    sbFetch.Append("namespace=").Append(Uri.EscapeDataString(ns)).Append('&');
                }
                for (int j = 0; j < count; j++)
                {
                    if (j > 0) sbFetch.Append('&');
                    sbFetch.Append("ids=").Append(Uri.EscapeDataString(allIds[i + j]));
                }

                string fetchText;
                using (var request = UnityWebRequest.Get(sbFetch.ToString()))
                {
                    request.downloadHandler = new DownloadHandlerBuffer();
                    request.SetRequestHeader("Api-Key", apiKey);
                    request.SetRequestHeader("X-Pinecone-API-Version", PineconeApiVersion);
                    request.timeout = 60;

                    try
                    {
                        await SendWebRequestAsync(request);
                    }
                    catch (Exception ex)
                    {
                        return (all, $"Pinecone fetch network request failed: {ex.Message}");
                    }

                    fetchText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        return (all, FormatHttpError(request, request.responseCode, fetchText));
                    }
                }

                try
                {
                    var batchChunks = await Task.Run(() => ParseFetchRecords(fetchText));
                    if (filter != null && !filter.IsEmpty) batchChunks.RemoveAll(c => !filter.Matches(c));
                    all.AddRange(batchChunks);
                }
                catch (Exception ex)
                {
                    return (all, $"Failed to parse Pinecone fetch response: {ex.Message}");
                }
            }

            return (all, null);
        }

        private async Task<(List<DocumentChunk> chunks, string error)> ExportAllDocumentsAsync(string baseUri, string ns, string apiKey, RagTenantFilter filter)
        {
            var all = new List<DocumentChunk>();
            string listUrl = string.IsNullOrEmpty(ns)
                ? $"{baseUri}/documents/list"
                : $"{baseUri}/namespaces/{Uri.EscapeDataString(ns)}/documents/list";
            string fetchUrl = string.IsNullOrEmpty(ns)
                ? $"{baseUri}/documents/fetch"
                : $"{baseUri}/namespaces/{Uri.EscapeDataString(ns)}/documents/fetch";

            var allIds = new List<string>();
            string nextToken = null;
            const int maxListPages = 100;
            bool listExhausted = false;

            for (int page = 0; page < maxListPages; page++)
            {
                var listBody = new JObject { ["limit"] = 100 };
                if (!string.IsNullOrEmpty(nextToken))
                {
                    listBody["pagination_token"] = nextToken;
                }

                byte[] bodyRaw = Encoding.UTF8.GetBytes(listBody.ToString(Formatting.None));
                string responseText;
                using (var request = new UnityWebRequest(listUrl, UnityWebRequest.kHttpVerbPOST))
                {
                    request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                    request.downloadHandler = new DownloadHandlerBuffer();
                    request.SetRequestHeader("Content-Type", "application/json");
                    request.SetRequestHeader("Api-Key", apiKey);
                    request.SetRequestHeader("X-Pinecone-API-Version", "2026-07");
                    request.timeout = 30;

                    try
                    {
                        await SendWebRequestAsync(request);
                    }
                    catch (Exception ex)
                    {
                        return (all, $"Pinecone documents/list network request failed: {ex.Message}");
                    }

                    responseText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        return (all, FormatHttpError(request, request.responseCode, responseText));
                    }
                }

                try
                {
                    var (pageIds, next) = ParseListIds(responseText);
                    if (pageIds.Count > 0) allIds.AddRange(pageIds);
                    nextToken = next;
                }
                catch (Exception ex)
                {
                    return (all, $"Failed to parse Pinecone documents/list response: {ex.Message}");
                }

                if (string.IsNullOrEmpty(nextToken))
                {
                    listExhausted = true;
                    break;
                }
            }

            if (!listExhausted)
            {
                return (all, $"Pinecone export truncated: documents/list page cap ({maxListPages} pages) reached with more documents remaining.");
            }

            if (allIds.Count == 0)
            {
                return (all, null);
            }

            const int fetchBatchSize = 100;
            for (int i = 0; i < allIds.Count; i += fetchBatchSize)
            {
                int count = Math.Min(fetchBatchSize, allIds.Count - i);
                var idsArray = new JArray();
                for (int j = 0; j < count; j++)
                {
                    idsArray.Add(allIds[i + j]);
                }

                var fetchBody = new JObject { ["ids"] = idsArray };
                byte[] bodyRaw = Encoding.UTF8.GetBytes(fetchBody.ToString(Formatting.None));
                string fetchText;

                using (var request = new UnityWebRequest(fetchUrl, UnityWebRequest.kHttpVerbPOST))
                {
                    request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                    request.downloadHandler = new DownloadHandlerBuffer();
                    request.SetRequestHeader("Content-Type", "application/json");
                    request.SetRequestHeader("Api-Key", apiKey);
                    request.SetRequestHeader("X-Pinecone-API-Version", "2026-07");
                    request.timeout = 60;

                    try
                    {
                        await SendWebRequestAsync(request);
                    }
                    catch (Exception ex)
                    {
                        return (all, $"Pinecone documents/fetch network request failed: {ex.Message}");
                    }

                    fetchText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        return (all, FormatHttpError(request, request.responseCode, fetchText));
                    }
                }

                try
                {
                    var batchChunks = await Task.Run(() => ParseFetchRecords(fetchText));
                    if (filter != null && !filter.IsEmpty) batchChunks.RemoveAll(c => !filter.Matches(c));
                    all.AddRange(batchChunks);
                }
                catch (Exception ex)
                {
                    return (all, $"Failed to parse Pinecone documents/fetch response: {ex.Message}");
                }
            }

            return (all, null);
        }

        private static (List<string> ids, string nextToken) ParseListIds(string json)
        {
            var ids = new List<string>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return (ids, null);
            }

            var root = JObject.Parse(json);
            var items = (root["vectors"] as JArray) ?? (root["documents"] as JArray);
            if (items != null)
            {
                foreach (var item in items)
                {
                    string id = item?["id"]?.ToString() ?? item?["_id"]?.ToString();
                    if (!string.IsNullOrEmpty(id))
                    {
                        ids.Add(id);
                    }
                }
            }

            string next = root["pagination"]?["next"]?.ToString();
            return (ids, string.IsNullOrWhiteSpace(next) ? null : next);
        }

        private static List<DocumentChunk> ParseFetchRecords(string json)
        {
            var chunks = new List<DocumentChunk>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return chunks;
            }

            var root = JObject.Parse(json);
            var map = (root["vectors"] as JObject) ?? (root["documents"] as JObject);
            if (map == null)
            {
                return chunks;
            }

            foreach (var prop in map.Properties())
            {
                var obj = prop.Value as JObject;
                if (obj == null) continue;

                var meta = (obj["metadata"] as JObject) ?? (obj["fields"] as JObject);
                string id = obj["id"]?.ToString() ?? obj["_id"]?.ToString() ?? prop.Name;
                string text = meta?["text"]?.ToString() ?? meta?["content"]?.ToString()
                              ?? obj["text"]?.ToString() ?? obj["content"]?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                string docId = meta?["document_id"]?.ToString() ?? obj["document_id"]?.ToString() ?? string.Empty;
                string source = meta?["source_name"]?.ToString() ?? obj["source_name"]?.ToString() ?? string.Empty;
                int chunkIndex = (int?)meta?["chunk_index"] ?? (int?)obj["chunk_index"] ?? 0;

                float[] vector = null;
                var vecArr = (obj["values"] as JArray) ?? (obj["embedding"] as JArray) ?? (meta?["embedding"] as JArray);
                if (vecArr != null && vecArr.Count > 0)
                {
                    vector = new float[vecArr.Count];
                    for (int i = 0; i < vecArr.Count; i++)
                    {
                        vector[i] = (float)vecArr[i];
                    }
                }

                string metadataJson = meta != null
                    ? ResolveStoredMetadataJson(meta)
                    : (obj["metadata_json"]?.Type == JTokenType.String ? obj["metadata_json"].ToString() : "{}");
                chunks.Add(new DocumentChunk(id, docId, source, chunkIndex, text, vector, metadataJson));
            }

            return chunks;
        }

        /// <summary>
        /// Returns the original merged metadata JSON stored under <c>metadata_json</c> (which carries machine_name,
        /// tenant codes, tags, etc.), falling back to the raw Pinecone metadata/fields object when absent.
        /// </summary>
        private static string ResolveStoredMetadataJson(JObject meta)
        {
            if (meta == null) return "{}";
            string nested = meta["metadata_json"]?.Type == JTokenType.String ? meta["metadata_json"].ToString() : null;
            if (!string.IsNullOrWhiteSpace(nested))
            {
                try
                {
                    var parsed = JObject.Parse(nested);
                    // Fill in top-level keys the nested JSON may be missing (older records).
                    foreach (var key in new[] { "corporation_code", "factory_code", "machine_name", "tags", "document_summary" })
                    {
                        if (parsed[key] == null && meta[key] != null && meta[key].Type == JTokenType.String && !string.IsNullOrWhiteSpace(meta[key].ToString()))
                        {
                            parsed[key] = meta[key].ToString();
                        }
                    }
                    return parsed.ToString(Formatting.None);
                }
                catch
                {
                    // Malformed nested JSON; fall through to the raw metadata object.
                }
            }

            return meta.ToString(Formatting.None);
        }

        /// <summary>
        /// Resolves the effective API key for Pinecone requests (override key takes precedence over RagConfig).
        /// </summary>
        private string ResolveApiKey(string apiKeyOverride)
        {
            if (!string.IsNullOrWhiteSpace(apiKeyOverride))
            {
                return apiKeyOverride.Trim();
            }

            return _config != null ? _config.GetEffectiveBackendApiKey()?.Trim() ?? string.Empty : string.Empty;
        }

        /// <summary>
        /// Resolves and normalizes the Pinecone database base URI from RagConfig.
        /// </summary>
        private string ResolveBaseUri(out string error)
        {
            error = null;
            string uri = _config != null ? _config.GetEffectiveDatabaseUri()?.Trim() : null;

            if (string.IsNullOrWhiteSpace(uri))
            {
                error = "Pinecone database URI is missing. Set it in RagConfig (e.g. 'https://my-index-xxxx.svc.aped-4627-b74a.pinecone.io').";
                return null;
            }

            if (!uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                uri = "https://" + uri;
            }

            return uri.TrimEnd('/');
        }

        private async Task<(bool ok, string error)> UpsertDocumentsAsync(IReadOnlyList<DocumentChunk> chunks, string baseUri, string ns, string apiKey)
        {
            string url = string.IsNullOrEmpty(ns)
                ? $"{baseUri}/documents/upsert"
                : $"{baseUri}/namespaces/{Uri.EscapeDataString(ns)}/documents/upsert";

            var docsArray = new JArray();
            for (int i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                if (chunk == null) continue;

                var embArray = new JArray();
                if (chunk.embedding != null)
                {
                    for (int v = 0; v < chunk.embedding.Length; v++)
                    {
                        embArray.Add(chunk.embedding[v]);
                    }
                }

                chunk.HydrateTenantFromMetadataJson();
                var doc = new JObject
                {
                    ["_id"] = !string.IsNullOrEmpty(chunk.id) ? chunk.id : Guid.NewGuid().ToString("N"),
                    ["text"] = chunk.text ?? string.Empty,
                    ["document_id"] = chunk.documentId ?? string.Empty,
                    ["source_name"] = chunk.sourceName ?? string.Empty,
                    ["chunk_index"] = chunk.chunkIndex,
                    ["corporation_code"] = chunk.corporationCode ?? string.Empty,
                    ["factory_code"] = chunk.factoryCode ?? string.Empty,
                    ["tags"] = chunk.tags ?? string.Empty,
                    ["document_summary"] = chunk.documentSummary ?? string.Empty,
                    ["metadata_json"] = chunk.BuildMergedMetadataJson(),
                    ["embedding"] = embArray
                };
                docsArray.Add(doc);
            }

            var bodyObj = new JObject { ["documents"] = docsArray };
            byte[] bodyRaw = Encoding.UTF8.GetBytes(bodyObj.ToString(Formatting.None));

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Api-Key", apiKey);
                request.SetRequestHeader("X-Pinecone-API-Version", "2026-07");
                request.timeout = 60;

                try
                {
                    await SendWebRequestAsync(request);
                }
                catch (Exception ex)
                {
                    return (false, $"Pinecone document upsert failed: {ex.Message}");
                }

                if (request.result != UnityWebRequest.Result.Success)
                {
                    return (false, FormatHttpError(request, request.responseCode, request.downloadHandler?.text));
                }
                return (true, null);
            }
        }

        private async Task<(List<RagSearchResult> results, string error)> SearchDocumentsAsync(float[] queryEmbedding, int topK, float minScore, string baseUri, string ns, string apiKey)
        {
            string url = string.IsNullOrEmpty(ns)
                ? $"{baseUri}/documents/search"
                : $"{baseUri}/namespaces/{Uri.EscapeDataString(ns)}/documents/search";

            var valuesArray = new JArray();
            for (int v = 0; v < queryEmbedding.Length; v++)
            {
                valuesArray.Add(queryEmbedding[v]);
            }

            var searchBody = new JObject
            {
                ["top_k"] = topK,
                ["score_by"] = new JArray
                {
                    new JObject
                    {
                        ["type"] = "dense_vector",
                        ["fields"] = new JArray("embedding"),
                        ["values"] = valuesArray
                    }
                },
                ["fields"] = new JArray("text", "source_name", "document_id", "chunk_index", "corporation_code", "factory_code", "tags", "document_summary", "metadata_json")
            };

            byte[] bodyRaw = Encoding.UTF8.GetBytes(searchBody.ToString(Formatting.None));

            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Api-Key", apiKey);
                request.SetRequestHeader("X-Pinecone-API-Version", "2026-07");
                request.timeout = 30;

                try
                {
                    await SendWebRequestAsync(request);
                }
                catch (Exception ex)
                {
                    return (null, $"Pinecone document search failed: {ex.Message}");
                }

                if (request.result != UnityWebRequest.Result.Success)
                {
                    return (null, FormatHttpError(request, request.responseCode, request.downloadHandler?.text));
                }

                return ParseQueryResponse(request.downloadHandler?.text, minScore);
            }
        }

        /// <summary>
        /// Parses the JSON response from Pinecone query endpoint and returns matching chunks sorted by score.
        /// </summary>
        private static (List<RagSearchResult> results, string error) ParseQueryResponse(string json, float minScore)
        {
            try
            {
                var root = JObject.Parse(json);
                if (root["error"] != null)
                {
                    string errorMsg = root["error"]?["message"]?.ToString() ?? root["error"]?.ToString();
                    return (null, $"Pinecone Query Error: {errorMsg}");
                }

                var matches = root["matches"] as JArray;
                var results = new List<RagSearchResult>();

                if (matches == null || matches.Count == 0)
                {
                    return (results, null);
                }

                foreach (var item in matches)
                {
                    float score = (float?)item["score"] ?? (float?)item["_score"] ?? 0f;
                    if (score < minScore)
                    {
                        continue;
                    }

                    string id = item["id"]?.ToString() ?? item["_id"]?.ToString() ?? string.Empty;
                    var metadata = (item["metadata"] as JObject) ?? (item["fields"] as JObject);

                    string docId = metadata?["document_id"]?.ToString() ?? string.Empty;
                    string source = metadata?["source_name"]?.ToString() ?? string.Empty;
                    int chunkIndex = (int?)metadata?["chunk_index"] ?? 0;
                    string text = metadata?["text"]?.ToString() ?? item["text"]?.ToString() ?? string.Empty;

                    var chunk = new DocumentChunk(
                        id: id,
                        documentId: docId,
                        sourceName: source,
                        chunkIndex: chunkIndex,
                        text: text,
                        embedding: null,
                        metadataJson: metadata != null ? ResolveStoredMetadataJson(metadata) : null
                    );

                    results.Add(new RagSearchResult(chunk, score));
                }

                results.Sort((a, b) => b.score.CompareTo(a.score));
                return (results, null);
            }
            catch (Exception ex)
            {
                return (null, $"Failed to parse Pinecone query response: {ex.Message}");
            }
        }

        /// <summary>
        /// Formats error information from a failed UnityWebRequest, extracting Pinecone error details if available.
        /// </summary>
        private static string FormatHttpError(UnityWebRequest request, long responseCode, string responseBody)
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                try
                {
                    var json = JObject.Parse(responseBody);
                    string msg = json["message"]?.ToString();
                    if (string.IsNullOrEmpty(msg) && json["error"] != null)
                    {
                        msg = json["error"]?["message"]?.ToString() ?? json["error"]?.ToString();
                    }

                    if (!string.IsNullOrEmpty(msg))
                    {
                        return $"Pinecone Error ({responseCode}): {msg}";
                    }
                }
                catch
                {
                    // Fall back if response is not valid JSON
                }
            }

            string details = !string.IsNullOrWhiteSpace(responseBody) ? responseBody : request.error;
            return $"Pinecone HTTP Error ({responseCode}): {details}";
        }

        /// <summary>
        /// Wraps UnityWebRequestAsyncOperation using TaskCompletionSource so it executes cleanly
        /// both in Editor outside Play Mode and at runtime without blocking the calling thread.
        /// </summary>
        private static Task<bool> SendWebRequestAsync(UnityWebRequest request)
        {
            var tcs = new TaskCompletionSource<bool>();
            var asyncOp = request.SendWebRequest();

            if (asyncOp.isDone)
            {
                tcs.TrySetResult(true);
                return tcs.Task;
            }

#if UNITY_EDITOR
            UnityEditor.EditorApplication.CallbackFunction editorUpdate = null;
            editorUpdate = () =>
            {
                if (asyncOp.isDone)
                {
                    UnityEditor.EditorApplication.update -= editorUpdate;
                    tcs.TrySetResult(true);
                }
            };
            UnityEditor.EditorApplication.update += editorUpdate;
#endif

            asyncOp.completed += _ =>
            {
#if UNITY_EDITOR
                if (editorUpdate != null)
                {
                    UnityEditor.EditorApplication.update -= editorUpdate;
                }
#endif
                tcs.TrySetResult(true);
            };

            return tcs.Task;
        }
    }
}
