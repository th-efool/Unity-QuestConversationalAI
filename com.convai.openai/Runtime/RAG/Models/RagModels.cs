using System;
using UnityEngine;

namespace OpenAI.RAG
{
    /// <summary>
    /// Supported vector database backends for RAG knowledge retrieval.
    /// </summary>
    public enum VectorBackendType
    {
        /// <summary>
        /// Offline vector store baked directly into a Unity ScriptableObject asset.
        /// Zero network dependencies; works fully offline on mobile / Quest.
        /// </summary>
        LocalBakedAsset = 0,

        /// <summary>
        /// Cloud PostgreSQL database using pgvector extension via Supabase PostgREST RPC.
        /// </summary>
        SupabasePgVector = 1,

        /// <summary>
        /// Pinecone serverless vector index via REST API.
        /// </summary>
        Pinecone = 2,

        /// <summary>
        /// Qdrant vector database via HTTP REST API.
        /// </summary>
        Qdrant = 3
    }

    /// <summary>
    /// Operating mode for how retrieved RAG context is supplied to the OpenAI Realtime model.
    /// </summary>
    public enum RagRetrievalMode
    {
        /// <summary>
        /// Registers a client-side tool (e.g. search_knowledge_base) with OpenAI Realtime.
        /// The model decides autonomously when to call the tool based on user queries.
        /// </summary>
        AgenticToolCall = 0,

        /// <summary>
        /// Proactively runs vector search when user finishes speaking (speech transcript done)
        /// and injects the retrieved context directly into the conversation stream.
        /// </summary>
        ProactiveContextInjection = 1
    }

    /// <summary>
    /// Tenant scope filter used when syncing or querying vectors for a specific corporation and factory.
    /// Empty fields act as wildcards.
    /// </summary>
    [Serializable]
    public sealed class RagTenantFilter
    {
        public string corporationCode = string.Empty;
        public string factoryCode = string.Empty;

        public bool IsEmpty => string.IsNullOrWhiteSpace(corporationCode) && string.IsNullOrWhiteSpace(factoryCode);

        public RagTenantFilter() { }

        public RagTenantFilter(string corporationCode, string factoryCode)
        {
            this.corporationCode = corporationCode?.Trim().ToUpperInvariant() ?? string.Empty;
            this.factoryCode = factoryCode?.Trim().ToUpperInvariant() ?? string.Empty;
        }

        public bool Matches(DocumentChunk chunk)
        {
            if (chunk == null) return false;
            return Matches(chunk.corporationCode, chunk.factoryCode);
        }

        /// <summary>
        /// True when the chunk is visible to this tenant. A chunk with no corporation (or no factory) tag is
        /// shared across tenants at that level; a tagged chunk must match exactly.
        /// </summary>
        public bool Matches(string chunkCorp, string chunkFactory)
        {
            if (!string.IsNullOrWhiteSpace(corporationCode) && !string.IsNullOrWhiteSpace(chunkCorp))
            {
                if (!string.Equals(chunkCorp.Trim(), corporationCode.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            if (!string.IsNullOrWhiteSpace(factoryCode) && !string.IsNullOrWhiteSpace(chunkFactory))
            {
                if (!string.Equals(chunkFactory.Trim(), factoryCode.Trim(), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        public string FingerprintKey => $"{corporationCode?.Trim().ToUpperInvariant() ?? "*"}|{factoryCode?.Trim().ToUpperInvariant() ?? "*"}";
    }

    /// <summary>
    /// Compact document summary entry extracted from synced chunks so the voice model knows what manuals exist.
    /// </summary>
    [Serializable]
    public sealed class RagDocumentManifestEntry
    {
        public string sourceName;
        public string corporationCode;
        public string factoryCode;
        public string machineName;
        public string tags;
        public string summary;
        public int chunkCount;
    }

    /// <summary>
    /// Represents an individual ingested chunk of text with its corresponding embedding vector and metadata.
    /// </summary>
    [Serializable]
    public class DocumentChunk
    {
        [Tooltip("Unique identifier for this chunk (e.g. documentId_chunkIndex).")]
        public string id;

        [Tooltip("Identifier for the parent document.")]
        public string documentId;

        [Tooltip("Original file name or URI source of this chunk.")]
        public string sourceName;

        [Tooltip("Zero-based index of this chunk within the source document.")]
        public int chunkIndex;

        [TextArea(3, 8)]
        [Tooltip("Extracted text content of the chunk.")]
        public string text;

        [Tooltip("Normalized embedding vector for this chunk.")]
        public float[] embedding;

        [Tooltip("Owning corporation code for multi-tenant filtering.")]
        public string corporationCode;

        [Tooltip("Owning factory code for multi-tenant filtering.")]
        public string factoryCode;

        [Tooltip("Optional (recommended) machine or asset name associated with this manual.")]
        public string machineName;

        [Tooltip("Comma-separated semantic tags for this manual (e.g. pump, maintenance, torque).")]
        public string tags;

        [Tooltip("Short summary describing what data this manual contains.")]
        public string documentSummary;

        [TextArea(1, 3)]
        [Tooltip("Optional serialized JSON metadata (page numbers, section headers, tenant codes, tags, timestamps).")]
        public string metadataJson;

        public DocumentChunk()
        {
        }

        public DocumentChunk(
            string id,
            string documentId,
            string sourceName,
            int chunkIndex,
            string text,
            float[] embedding = null,
            string metadataJson = null,
            string corporationCode = null,
            string factoryCode = null,
            string tags = null,
            string documentSummary = null,
            string machineName = null)
        {
            this.id = id;
            this.documentId = documentId;
            this.sourceName = sourceName;
            this.chunkIndex = chunkIndex;
            this.text = text;
            this.embedding = embedding;
            this.corporationCode = corporationCode ?? string.Empty;
            this.factoryCode = factoryCode ?? string.Empty;
            this.machineName = machineName ?? string.Empty;
            this.tags = tags ?? string.Empty;
            this.documentSummary = documentSummary ?? string.Empty;
            this.metadataJson = metadataJson ?? string.Empty;
            HydrateTenantFromMetadataJson();
        }

        public void HydrateTenantFromMetadataJson()
        {
            if (string.IsNullOrWhiteSpace(metadataJson)) return;
            try
            {
                var obj = Newtonsoft.Json.Linq.JObject.Parse(metadataJson);
                if (string.IsNullOrWhiteSpace(corporationCode))
                    corporationCode = obj["corporation_code"]?.ToString() ?? obj["corporationCode"]?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(factoryCode))
                    factoryCode = obj["factory_code"]?.ToString() ?? obj["factoryCode"]?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(machineName))
                    machineName = obj["machine_name"]?.ToString() ?? obj["machineName"]?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(tags))
                    tags = obj["tags"]?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(documentSummary))
                    documentSummary = obj["document_summary"]?.ToString() ?? obj["documentSummary"]?.ToString() ?? string.Empty;
            }
            catch
            {
                // Ignore malformed optional metadataJson
            }
        }

        public string BuildMergedMetadataJson()
        {
            Newtonsoft.Json.Linq.JObject obj;
            try
            {
                obj = !string.IsNullOrWhiteSpace(metadataJson)
                    ? Newtonsoft.Json.Linq.JObject.Parse(metadataJson)
                    : new Newtonsoft.Json.Linq.JObject();
            }
            catch
            {
                obj = new Newtonsoft.Json.Linq.JObject { ["raw"] = metadataJson };
            }

            if (!string.IsNullOrWhiteSpace(corporationCode)) obj["corporation_code"] = corporationCode.Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(factoryCode)) obj["factory_code"] = factoryCode.Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(machineName)) obj["machine_name"] = machineName.Trim();
            if (!string.IsNullOrWhiteSpace(tags)) obj["tags"] = tags.Trim();
            if (!string.IsNullOrWhiteSpace(documentSummary)) obj["document_summary"] = documentSummary.Trim();
            return obj.ToString(Newtonsoft.Json.Formatting.None);
        }

        public override string ToString()
        {
            var preview = !string.IsNullOrEmpty(text)
                ? text.Substring(0, Math.Min(60, text.Length)).Replace("\n", " ")
                : string.Empty;
            return $"[{sourceName} #{chunkIndex}] {preview}...";
        }
    }

    /// <summary>
    /// Represents a similarity search match returned from a vector database query.
    /// </summary>
    [Serializable]
    public class RagSearchResult
    {
        [Tooltip("The matched document chunk.")]
        public DocumentChunk chunk;

        [Tooltip("Similarity score (typically cosine similarity between 0.0 and 1.0).")]
        public float score;

        public RagSearchResult()
        {
        }

        public RagSearchResult(DocumentChunk chunk, float score)
        {
            this.chunk = chunk;
            this.score = score;
        }

        public override string ToString()
        {
            return $"[Score: {score:F3}] {chunk?.sourceName} (#{chunk?.chunkIndex})";
        }
    }
}
