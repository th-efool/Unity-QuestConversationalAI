using System.Threading;
using System.Threading.Tasks;

namespace OpenAI.RAG
{
    /// <summary>
    /// Mirrors any <see cref="IBulkExportProvider"/> (Qdrant, Pinecone, Supabase, local asset, or your own) as a
    /// Remote-authority full-snapshot source. <see cref="RagLocalCache"/> registers the configured vector DB with
    /// this automatically; you can add more (e.g. a second collection) yourself.
    /// </summary>
    public sealed class BulkExportSyncSource : IKnowledgeSyncSource
    {
        private readonly IBulkExportProvider _exporter;
        private readonly string _apiKeyOverride;

        public string SourceId { get; }
        public RagRecordAuthority Authority => RagRecordAuthority.Remote;
        public float PullIntervalSeconds { get; set; }

        public BulkExportSyncSource(string sourceId, IBulkExportProvider exporter, float pullIntervalSeconds = 0f, string apiKeyOverride = null)
        {
            SourceId = sourceId;
            _exporter = exporter;
            _apiKeyOverride = apiKeyOverride;
            PullIntervalSeconds = pullIntervalSeconds;
        }

        public async Task<KnowledgePullResult> PullAsync(KnowledgePullRequest request, CancellationToken cancellationToken)
        {
            if (_exporter == null) return KnowledgePullResult.Failed("no exporter");
            var (chunks, error) = await _exporter.ExportAllAsync(_apiKeyOverride, request?.Tenant);
            if (!string.IsNullOrEmpty(error)) return KnowledgePullResult.Failed(error);
            return new KnowledgePullResult { Upserts = chunks ?? new System.Collections.Generic.List<DocumentChunk>(), IsFullSnapshot = true };
        }
    }
}
