using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace OpenAI.RAG
{
    /// <summary>
    /// On-device knowledge store + instant retrieval index, kept in sync with your systems of record.
    /// <para>
    /// Retrieval never waits on the network: keyword (BM25) hits answer in well under a millisecond and semantic
    /// hits need at most one query embedding (cached for repeats). The store lives on disk so the app is ready
    /// instantly and fully offline on the next launch.
    /// </para>
    /// <para>
    /// Sync is pluggable and optional:
    /// <list type="bullet">
    /// <item><b>Pull sources</b> (<see cref="IKnowledgeSyncSource"/>) mirror remote data on an interval: the configured
    /// vector DB is registered automatically, and you can add REST APIs, machine/telemetry data, anything.</item>
    /// <item><b>Local writes</b> (<see cref="UpsertLocal"/>) are searchable immediately and queued in a durable outbox.</item>
    /// <item><b>Push sinks</b> (<see cref="IKnowledgeSyncSink"/>) back the outbox up to your backend when online.</item>
    /// </list>
    /// All members must be called from the Unity main thread. Drive it with <see cref="Tick"/> (the bridge does this).
    /// </para>
    /// </summary>
    public sealed class RagLocalCache : IDisposable
    {
        /// <summary>Default namespace for records written through <see cref="UpsertLocal"/>.</summary>
        public const string DefaultLocalSourceId = "local";

        private const int MaxCachedQueries = 256;
        private const int PushBatchSize = 50;
        private const int MaxEmbedBatchesPerPass = 4;
        private const string StoreFilePrefix = "rag_store_";

        private sealed class Schedule
        {
            public double NextDue;
            public int Failures;
        }

        private readonly RagConfig _config;
        private readonly Dictionary<string, float[]> _queryEmbeddings = new Dictionary<string, float[]>(StringComparer.Ordinal);
        private readonly List<IKnowledgeSyncSource> _sources = new List<IKnowledgeSyncSource>();
        private readonly List<IKnowledgeSyncSink> _sinks = new List<IKnowledgeSyncSink>();
        private readonly Dictionary<string, Schedule> _schedule = new Dictionary<string, Schedule>(StringComparer.Ordinal);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private OfflineKnowledgeStore _store = new OfflineKnowledgeStore();
        private RagLocalIndex _index;
        private long _indexRevision = -1;
        private long _savedRevision = -1;
        private string _fingerprint;
        private string _storePath;
        private string _kbSourceId;
        private OpenAIEmbeddingClient _embedder;
        private bool _initialized;
        private bool _loadCompleted; // nothing may sync or save before the disk copy is merged in
        private bool _disposed;

        private Task _syncTask;
        private bool _syncAgain;
        private bool _forceAllSources;
        private bool _fullResyncRequested;
        private double _nextPushAt;
        private int _pushFailures;
        private double _nextEmbedAt;

        private Task _indexTask;
        private bool _indexAgain;
        private Task _saveTask;
        private bool _saveAgain;
        private string _manifestSignature = string.Empty;

        /// <summary>Fired on the main thread whenever the searchable index changes (disk load, sync, local write).</summary>
        public event Action OnCacheReady;

        /// <summary>Fired only when the set of documents (the manifest) actually changed; use it to refresh prompts.</summary>
        public event Action OnManifestChanged;

        /// <summary>Fired after every sync pass with what happened.</summary>
        public event Action<KnowledgeSyncReport> OnSyncCompleted;

        /// <summary>Human readable state: idle, loading, ready (disk), ready, ready (sync failed), empty.</summary>
        public string Status { get; private set; } = "idle";

        /// <summary>True when an index with at least one chunk is loaded.</summary>
        public bool IsReady { get { var i = _index; return i != null && i.Count > 0; } }

        /// <summary>Number of chunks currently searchable.</summary>
        public int Count { get { var i = _index; return i != null ? i.Count : 0; } }

        /// <summary>True when the configured vector DB is mirrored locally (so an empty local result is authoritative).</summary>
        public bool MirrorsKnowledgeBase => _kbSourceId != null;

        /// <summary>Local changes not yet stored by every sink.</summary>
        public int PendingOutboxCount => _store.PendingOutboxCount;

        /// <summary>UTC time the last sync pass finished (MinValue before the first).</summary>
        public DateTime LastSyncUtc { get; private set; } = DateTime.MinValue;

        /// <summary>The underlying durable store (advanced use: purge a source, read a record).</summary>
        public OfflineKnowledgeStore Store => _store;

        /// <summary>Registered pull sources.</summary>
        public IReadOnlyList<IKnowledgeSyncSource> Sources => _sources;

        /// <summary>Registered push sinks.</summary>
        public IReadOnlyList<IKnowledgeSyncSink> Sinks => _sinks;

        public RagLocalCache(RagConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        private double Now => _clock.Elapsed.TotalSeconds;

        // ================================================================== lifecycle

        /// <summary>
        /// Loads the on-device store (instant, offline), registers the vector DB as a pull source when it supports
        /// bulk export, runs the first sync and primes the embedding connection. Never throws for network problems.
        /// </summary>
        public async Task InitializeAsync(IVectorStoreProvider provider, OpenAIEmbeddingClient embedder)
        {
            if (_initialized) return;
            _initialized = true;
            _embedder = embedder;

            var tenant = _config.GetEffectiveTenantFilter();
            string tenantKey = tenant != null ? tenant.FingerprintKey : "ALL";
            // Vectors are only comparable within one embedding model/size, and tenants never share a store.
            _fingerprint = "v1|" + _config.embeddingModel + "|" + _config.dimensions + "|" + tenantKey;
            _storePath = Path.Combine(Application.persistentDataPath, StoreFilePrefix + HashHex(_fingerprint) + ".bin");

            if (provider is IBulkExportProvider exporter)
            {
                _kbSourceId = "kb:" + _config.backendType + ":" + HashHex(_config.GetEffectiveDatabaseUri() + "|" + _config.GetEffectiveCollectionOrTable());
                AddSource(new BulkExportSyncSource(_kbSourceId, exporter));
            }

            Status = "loading";
            var sw = Stopwatch.StartNew();
            string path = _storePath, fp = _fingerprint;
            bool persist = _config.persistLocalCacheToDisk;

            if (persist)
            {
                OfflineKnowledgeStore loaded = null;
                try { loaded = await Task.Run(() => OfflineKnowledgeStore.Load(path, fp)); }
                catch (Exception ex) { Debug.LogWarning($"[OpenAI.RAG] Could not read knowledge store: {ex.Message}"); }
                if (_disposed) return;

                if (loaded != null)
                {
                    MergeLoadedStore(loaded);
                    _savedRevision = _store.PersistRevision;
                }

                _ = Task.Run(() => CleanUpOtherStores(path));
            }

            PurgeRetiredKnowledgeBases();
            _loadCompleted = true;

            if (_store.Count > 0)
            {
                await RebuildIndexAsync();
                if (_disposed) return;
                Status = "ready (disk)";
                Debug.Log($"[OpenAI.RAG] Knowledge store loaded from disk ({tenantKey}): {Count} chunk(s), {PendingOutboxCount} unsynced change(s) in {sw.ElapsedMilliseconds} ms.");
            }

            await SyncNowAsync();
            if (_disposed) return;
            await WarmUpAsync(embedder);
        }

        /// <summary>
        /// Call every frame (or every few seconds) from the main thread. Starts a background sync pass when a source
        /// is due, the outbox has work, or vectors are missing. Cheap when idle.
        /// </summary>
        public void Tick()
        {
            if (!_loadCompleted || _disposed || !_config.enableBackgroundSync) return;
            if (_syncTask != null && !_syncTask.IsCompleted) return;

            double now = Now;
            bool due = false;
            foreach (var s in _sources)
            {
                if (GetSchedule(s.SourceId).NextDue <= now) { due = true; break; }
            }
            if (!due && _sinks.Count > 0 && _store.PendingOutboxCount > 0 && _nextPushAt <= now) due = true;
            if (due) EnsureSyncRunning();
        }

        /// <summary>Runs a sync pass now for every source (not just the due ones). Awaits completion.</summary>
        public Task SyncNowAsync(bool fullResync = false)
        {
            _forceAllSources = true;
            _fullResyncRequested |= fullResync;
            _nextPushAt = 0;
            return EnsureSyncRunning();
        }

        /// <summary>Non-blocking variant of <see cref="SyncNowAsync"/>.</summary>
        public void RequestSync(bool fullResync = false)
        {
            _ = SyncNowAsync(fullResync);
        }

        /// <summary>Synchronously writes unsaved changes. Call from OnApplicationPause/Quit; the bridge does this.</summary>
        public void FlushToDisk()
        {
            if (!_config.persistLocalCacheToDisk || string.IsNullOrEmpty(_storePath) || !_loadCompleted) return;
            long rev = _store.PersistRevision;
            if (rev == _savedRevision) return;
            try
            {
                _store.Save(_storePath, _fingerprint);
                _savedRevision = rev;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[OpenAI.RAG] Could not flush knowledge store: {ex.Message}");
            }
        }

        /// <summary>Stops background work and flushes the store to disk.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            FlushToDisk();
        }

        // ================================================================== plugins

        /// <summary>Registers (or replaces, by SourceId) a pull source. It is pulled on the next <see cref="Tick"/>.</summary>
        public void AddSource(IKnowledgeSyncSource source)
        {
            if (source == null || string.IsNullOrWhiteSpace(source.SourceId)) return;
            for (int i = 0; i < _sources.Count; i++)
            {
                if (string.Equals(_sources[i].SourceId, source.SourceId, StringComparison.Ordinal))
                {
                    if (!ReferenceEquals(_sources[i], source)) _sources[i] = source;
                    return;
                }
            }
            _sources.Add(source);
            GetSchedule(source.SourceId).NextDue = 0;
        }

        /// <summary>Unregisters a source. Its records stay searchable; call <see cref="OfflineKnowledgeStore.PurgeSource"/> to drop them.</summary>
        public bool RemoveSource(IKnowledgeSyncSource source)
        {
            return source != null && _sources.Remove(source);
        }

        /// <summary>Registers (or replaces, by SinkId) a push sink. Pending outbox items are pushed on the next <see cref="Tick"/>.</summary>
        public void AddSink(IKnowledgeSyncSink sink)
        {
            if (sink == null || string.IsNullOrWhiteSpace(sink.SinkId)) return;
            for (int i = 0; i < _sinks.Count; i++)
            {
                if (string.Equals(_sinks[i].SinkId, sink.SinkId, StringComparison.Ordinal))
                {
                    _sinks[i] = sink;
                    _nextPushAt = 0;
                    return;
                }
            }
            _sinks.Add(sink);
            _nextPushAt = 0;
        }

        public bool RemoveSink(IKnowledgeSyncSink sink)
        {
            return sink != null && _sinks.Remove(sink);
        }

        // ================================================================== local (app-authoritative) writes

        /// <summary>
        /// Stores a record the app owns (a note, an observation, a reading). It is searchable within milliseconds,
        /// survives restarts, gets an embedding when online, and is pushed to every sink that accepts
        /// <paramref name="sourceId"/>. Assigns <c>chunk.id</c> when empty. Returns the record id.
        /// </summary>
        public string UpsertLocal(DocumentChunk chunk, string sourceId = DefaultLocalSourceId)
        {
            if (chunk != null)
            {
                var tenant = _config.GetEffectiveTenantFilter();
                if (tenant != null)
                {
                    if (string.IsNullOrWhiteSpace(chunk.corporationCode)) chunk.corporationCode = tenant.corporationCode;
                    if (string.IsNullOrWhiteSpace(chunk.factoryCode)) chunk.factoryCode = tenant.factoryCode;
                }
            }
            _store.UpsertLocal(sourceId, chunk);
            AfterLocalChange();
            return chunk.id;
        }

        /// <summary>Deletes a record the app owns and queues the delete for the sinks.</summary>
        public bool DeleteLocal(string id, string sourceId = DefaultLocalSourceId)
        {
            bool removed = _store.DeleteLocal(sourceId, id);
            if (removed) AfterLocalChange();
            return removed;
        }

        private void AfterLocalChange()
        {
            _nextPushAt = 0;
            _nextEmbedAt = 0;
            _ = RebuildIndexAsync();
            _ = SaveAsync();
        }

        // ================================================================== search

        /// <summary>
        /// Searches the local index. Returns (null, reason) when the cache cannot answer, so the caller
        /// can fall back to the live remote path.
        /// </summary>
        public async Task<(List<RagSearchResult> results, string mode)> SearchAsync(string query, int topK, float minScore, OpenAIEmbeddingClient embedder)
        {
            var index = _index;
            if (index == null || index.Count == 0 || string.IsNullOrWhiteSpace(query))
            {
                return (null, "not-ready");
            }

            int k = Mathf.Max(1, topK);

            // 1) Keyword path: no network, no embedding.
            var lexical = index.SearchLexical(query, k);
            if (lexical.Count > 0)
            {
                var best = lexical[0];
                if (best.matched >= Math.Min(2, best.queryTerms) && best.Coverage >= _config.lexicalConfidence)
                {
                    return (ToResults(index, lexical, true), "lexical");
                }
            }

            // 2) Semantic path: one embedding call (skipped when the query embedding is cached), then local cosine.
            string key = NormalizeQuery(query);
            bool cached = _queryEmbeddings.TryGetValue(key, out var queryVector);
            if (!cached)
            {
                if (embedder == null)
                {
                    return lexical.Count > 0 ? (ToResults(index, lexical, true), "lexical (no embedder)") : (null, "no-embedder");
                }

                var (vector, error) = await embedder.GetEmbeddingAsync(query);
                if (!string.IsNullOrEmpty(error) || vector == null)
                {
                    Debug.LogWarning($"[OpenAI.RAG] Query embedding failed: {error}");
                    // Offline: a partial keyword match beats nothing.
                    return lexical.Count > 0 ? (ToResults(index, lexical, true), "lexical (offline)") : (null, "embed-error");
                }

                Remember(query, vector);
                queryVector = vector;
            }

            index = _index ?? index; // the index may have been swapped by a sync while we awaited
            var semantic = index.SearchSemantic(queryVector, k, minScore);
            if (semantic.Count == 0 && lexical.Count > 0)
            {
                // Records without vectors (fresh local notes, REST data not yet embedded) are still reachable by keyword.
                return (ToResults(index, index.SearchLexical(query, k), true), "lexical (no semantic match)");
            }
            return (ToResults(index, semantic, false), cached ? "semantic, cached embedding" : "semantic");
        }

        /// <summary>Returns the manifest of documents currently loaded for this corporation + factory.</summary>
        public IReadOnlyList<RagDocumentManifestEntry> GetDocumentManifest()
        {
            var i = _index;
            return i != null ? i.GetDocumentManifest() : (IReadOnlyList<RagDocumentManifestEntry>)Array.Empty<RagDocumentManifestEntry>();
        }

        // ================================================================== sync engine

        private Task EnsureSyncRunning()
        {
            if (_disposed || !_loadCompleted) return Task.CompletedTask; // InitializeAsync runs the first pass itself
            if (_syncTask != null && !_syncTask.IsCompleted)
            {
                _syncAgain = true;
                return _syncTask;
            }
            _syncTask = SyncLoopAsync();
            return _syncTask;
        }

        private async Task SyncLoopAsync()
        {
            do
            {
                _syncAgain = false;
                try
                {
                    await SyncPassAsync();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[OpenAI.RAG] Knowledge sync pass failed: {ex}");
                }
            } while (_syncAgain && !_disposed);
        }

        private async Task SyncPassAsync()
        {
            var ct = _cts.Token;
            var sw = Stopwatch.StartNew();
            var report = new KnowledgeSyncReport();
            bool forceAll = _forceAllSources;
            bool full = _fullResyncRequested;
            _forceAllSources = false;
            _fullResyncRequested = false;

            // 1) Push app-owned changes first so a pull can never resurrect stale server copies over them.
            await PushOutboxAsync(report, ct);

            // 2) Pull every due source.
            var tenant = _config.GetEffectiveTenantFilter();
            var sources = new List<IKnowledgeSyncSource>(_sources);
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                string id = source.SourceId;
                var schedule = GetSchedule(id);
                if (!forceAll && schedule.NextDue > Now) continue;

                string cursor = full ? null : _store.GetCursor(id);
                var request = new KnowledgePullRequest { Cursor = cursor, FullResync = full || cursor == null, Tenant = tenant };

                KnowledgePullResult result;
                try
                {
                    result = await source.PullAsync(request, ct) ?? KnowledgePullResult.Failed("source returned null");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    result = KnowledgePullResult.Failed(ex.Message);
                }
                if (_disposed) return;

                float interval = source.PullIntervalSeconds > 0f ? source.PullIntervalSeconds : Mathf.Max(10f, _config.syncIntervalSeconds);
                if (!string.IsNullOrEmpty(result.Error))
                {
                    schedule.Failures++;
                    schedule.NextDue = Now + Backoff(schedule.Failures, interval);
                    report.SourcesFailed++;
                    report.Errors.Add($"{id}: {result.Error}");
                    continue;
                }

                _store.ApplyPull(id, source.Authority, result, out int up, out int del);
                schedule.Failures = 0;
                schedule.NextDue = Now + interval;
                report.SourcesPulled++;
                report.RecordsUpserted += up;
                report.RecordsDeleted += del;
            }

            // 3) Embed records that arrived without vectors (local notes, REST/scene data) so they are semantically searchable.
            await EmbedMissingAsync(report, ct);

            // 4) Swap the index and persist if anything changed.
            if (_store.Revision != _indexRevision)
            {
                await RebuildIndexAsync();
                report.IndexChanged = true;
            }
            await SaveAsync();

            report.OutboxPending = _store.PendingOutboxCount;
            report.ElapsedMs = sw.ElapsedMilliseconds;
            report.CompletedAtUtc = DateTime.UtcNow;
            LastSyncUtc = report.CompletedAtUtc;

            if (_store.Count == 0) Status = report.SourcesFailed > 0 ? "unavailable" : "empty";
            else Status = report.SourcesFailed > 0 ? "ready (sync failed)" : "ready";

            if (report.SourcesFailed > 0) Debug.LogWarning($"[OpenAI.RAG] Knowledge sync: {report}. Errors: {string.Join("; ", report.Errors)}");
            else if (report.IndexChanged || report.OutboxPushed > 0) Debug.Log($"[OpenAI.RAG] Knowledge sync: {report}.");

            OnSyncCompleted?.Invoke(report);
        }

        private async Task PushOutboxAsync(KnowledgeSyncReport report, CancellationToken ct)
        {
            if (_sinks.Count == 0 || _store.PendingOutboxCount == 0 || _nextPushAt > Now) return;

            bool failed = false;
            var sinks = new List<IKnowledgeSyncSink>(_sinks);
            foreach (var sink in sinks)
            {
                for (int guard = 0; guard < 100; guard++)
                {
                    ct.ThrowIfCancellationRequested();
                    var batch = _store.PeekOutbox(sink.SinkId, sink.Accepts, PushBatchSize);
                    if (batch.Count == 0) break;

                    KnowledgePushResult result;
                    try
                    {
                        result = await sink.PushAsync(batch, ct) ?? new KnowledgePushResult { Error = "sink returned null" };
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        result = new KnowledgePushResult { Error = ex.Message };
                    }
                    if (_disposed) return;

                    _store.CompleteOutbox(sink.SinkId, result, batch, RequiredSinksFor);
                    report.OutboxPushed += result.AcceptedOpIds.Count;
                    report.OutboxRejected += result.RejectedOpIds.Count;
                    if (result.RejectedOpIds.Count > 0)
                        Debug.LogWarning($"[OpenAI.RAG] Sink '{sink.SinkId}' permanently rejected {result.RejectedOpIds.Count} change(s); they were dropped from the outbox (local copies kept).");

                    if (!string.IsNullOrEmpty(result.Error))
                    {
                        failed = true;
                        report.Errors.Add($"push {sink.SinkId}: {result.Error}");
                        break;
                    }
                    if (result.AcceptedOpIds.Count + result.RejectedOpIds.Count == 0) break; // no progress; avoid spinning
                }
            }

            float interval = Mathf.Max(10f, _config.syncIntervalSeconds);
            if (failed)
            {
                _pushFailures++;
                _nextPushAt = Now + Backoff(_pushFailures, interval);
            }
            else
            {
                _pushFailures = 0;
                _nextPushAt = 0;
            }
        }

        private IList<string> RequiredSinksFor(string sourceId)
        {
            var list = new List<string>();
            foreach (var s in _sinks)
            {
                if (s.Accepts(sourceId)) list.Add(s.SinkId);
            }
            return list;
        }

        private async Task EmbedMissingAsync(KnowledgeSyncReport report, CancellationToken ct)
        {
            if (!_config.embedRecordsWithoutVectors || _embedder == null || _nextEmbedAt > Now) return;
            int batchSize = Mathf.Clamp(_config.embeddingBatchSize, 1, 100);

            for (int b = 0; b < MaxEmbedBatchesPerPass; b++)
            {
                ct.ThrowIfCancellationRequested();
                var missing = _store.GetMissingEmbeddings(batchSize);
                if (missing.Count == 0) return;

                var texts = new List<string>(missing.Count);
                foreach (var m in missing) texts.Add(m.text);

                var (vectors, error) = await _embedder.GetEmbeddingsBatchAsync(texts);
                if (_disposed) return;
                if (!string.IsNullOrEmpty(error) || vectors == null || vectors.Count != missing.Count)
                {
                    _nextEmbedAt = Now + Mathf.Max(30f, _config.syncIntervalSeconds);
                    report.Errors.Add("embed: " + (error ?? "count mismatch"));
                    return;
                }

                for (int i = 0; i < missing.Count; i++)
                {
                    if (_store.SetEmbedding(missing[i].sourceId, missing[i].id, missing[i].text, vectors[i])) report.Embedded++;
                }
            }
        }

        private static double Backoff(int failures, float interval)
        {
            // 15s, 30s, 60s ... capped at the normal interval (but never below 60s once failing repeatedly).
            double delay = 15.0 * Math.Pow(2, Math.Min(10, Math.Max(0, failures - 1)));
            return Math.Min(delay, Math.Max(60.0, interval));
        }

        private Schedule GetSchedule(string sourceId)
        {
            if (!_schedule.TryGetValue(sourceId, out var s)) _schedule[sourceId] = s = new Schedule();
            return s;
        }

        // ================================================================== index & persistence

        private Task RebuildIndexAsync()
        {
            if (_indexTask != null && !_indexTask.IsCompleted)
            {
                _indexAgain = true;
                return _indexTask;
            }
            _indexTask = RebuildIndexLoopAsync();
            return _indexTask;
        }

        private async Task RebuildIndexLoopAsync()
        {
            do
            {
                _indexAgain = false;
                var entries = _store.SnapshotEntries(out long revision);
                if (revision == _indexRevision) continue;

                RagLocalIndex index;
                try
                {
                    index = await Task.Run(() => new RagLocalIndex(entries, true));
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[OpenAI.RAG] Index rebuild failed: {ex.Message}");
                    return;
                }
                if (_disposed) return;
                if (revision <= _indexRevision) continue;

                _index = index.Count > 0 ? index : null;
                _indexRevision = revision;
                if (Status == "idle" || Status == "loading" || Status == "empty") Status = index.Count > 0 ? "ready" : "empty";

                OnCacheReady?.Invoke();
                string signature = ManifestSignature();
                if (signature != _manifestSignature)
                {
                    _manifestSignature = signature;
                    OnManifestChanged?.Invoke();
                }
            } while (_indexAgain && !_disposed);
        }

        private Task SaveAsync()
        {
            if (!_config.persistLocalCacheToDisk || string.IsNullOrEmpty(_storePath) || !_loadCompleted) return Task.CompletedTask;
            if (_saveTask != null && !_saveTask.IsCompleted)
            {
                _saveAgain = true;
                return _saveTask;
            }
            _saveTask = SaveLoopAsync();
            return _saveTask;
        }

        private async Task SaveLoopAsync()
        {
            do
            {
                _saveAgain = false;
                long rev = _store.PersistRevision;
                if (rev == _savedRevision) continue;
                var store = _store;
                string path = _storePath, fp = _fingerprint;
                try
                {
                    await Task.Run(() => store.Save(path, fp));
                    _savedRevision = rev;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[OpenAI.RAG] Could not write knowledge store: {ex.Message}");
                    return;
                }
            } while (_saveAgain && !_disposed);
        }

        private void MergeLoadedStore(OfflineKnowledgeStore loaded)
        {
            // Local writes may have happened while the file was loading; replay them onto the loaded store.
            if (_store.Count == 0 && _store.PendingOutboxCount == 0)
            {
                _store = loaded;
                return;
            }
            var pending = _store.PeekOutbox("\u0000merge", null, int.MaxValue);
            foreach (var item in pending)
            {
                if (item.Kind == KnowledgeOutboxItem.OpKind.Upsert && item.Record != null) loaded.UpsertLocal(item.SourceId, item.Record);
                else loaded.DeleteLocal(item.SourceId, item.RecordId);
            }
            _store = loaded;
        }

        private void PurgeRetiredKnowledgeBases()
        {
            // A vector-DB source is identified by backend + endpoint; switching backends retires the old mirror.
            foreach (var sourceId in _store.KnownSourceIds())
            {
                if (sourceId.StartsWith("kb:", StringComparison.Ordinal) && sourceId != _kbSourceId)
                {
                    int n = _store.PurgeSource(sourceId);
                    if (n > 0) Debug.Log($"[OpenAI.RAG] Removed {n} chunk(s) mirrored from a previously configured vector DB.");
                }
            }
        }

        private static void CleanUpOtherStores(string currentPath)
        {
            try
            {
                string dir = Path.GetDirectoryName(currentPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

                // Legacy cache files from the pre-sync format are plain mirrors and safe to delete.
                foreach (var file in Directory.GetFiles(dir, "rag_cache_*.bin"))
                {
                    try { File.Delete(file); } catch { }
                }

                // Compare file names, not paths: persistentDataPath uses '/' while GetFiles returns '\' on Windows
                // (and Mono's GetFullPath doesn't reliably normalise), which made the ACTIVE store look like
                // another tenant's and get deleted. All store files live in the same directory.
                string current = Path.GetFileName(currentPath);
                foreach (var file in Directory.GetFiles(dir, StoreFilePrefix + "*.bin"))
                {
                    if (string.Equals(Path.GetFileName(file), current, StringComparison.OrdinalIgnoreCase)) continue;
                    int pending = OfflineKnowledgeStore.PeekPendingOutbox(file);
                    if (pending == 0 || pending == -1)
                    {
                        try { File.Delete(file); } catch { }
                    }
                    else
                    {
                        Debug.LogWarning($"[OpenAI.RAG] Keeping '{Path.GetFileName(file)}': it holds {pending} unsynced change(s) from another tenant/model. They sync when that tenant is active again.");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[OpenAI.RAG] Store cleanup skipped: {ex.Message}");
            }
        }

        private string ManifestSignature()
        {
            var manifest = GetDocumentManifest();
            var sb = new StringBuilder();
            foreach (var m in manifest)
            {
                sb.Append(m.sourceName).Append('|').Append(m.machineName).Append('|').Append(m.tags).Append('|')
                  .Append(m.summary).Append('|').Append(m.chunkCount).Append('\n');
            }
            return HashHex(sb.ToString());
        }

        // ================================================================== warm-up & helpers

        private async Task WarmUpAsync(OpenAIEmbeddingClient embedder)
        {
            if (embedder == null || !_config.warmUpEmbeddingsOnStart) return;

            var queries = new List<string>();
            if (_config.warmupQueries != null)
            {
                foreach (var q in _config.warmupQueries)
                {
                    if (!string.IsNullOrWhiteSpace(q)) queries.Add(q.Trim());
                }
            }
            if (queries.Count == 0) queries.Add("ready");

            var sw = Stopwatch.StartNew();
            var (vectors, error) = await embedder.GetEmbeddingsBatchAsync(queries);
            if (!string.IsNullOrEmpty(error) || vectors == null || vectors.Count != queries.Count)
            {
                Debug.LogWarning($"[OpenAI.RAG] Embedding warm-up skipped: {error}");
                return;
            }

            for (int i = 0; i < queries.Count; i++) Remember(queries[i], vectors[i]);
            Debug.Log($"[OpenAI.RAG] Embedding warm-up: {queries.Count} quer(ies) cached, connection primed in {sw.ElapsedMilliseconds} ms.");
        }

        private void Remember(string query, float[] vector)
        {
            if (_queryEmbeddings.Count >= MaxCachedQueries) _queryEmbeddings.Clear();
            _queryEmbeddings[NormalizeQuery(query)] = vector;
        }

        private static string NormalizeQuery(string query)
        {
            var parts = query.Trim().ToLowerInvariant().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" ", parts);
        }

        private static List<RagSearchResult> ToResults(RagLocalIndex index, List<RagIndexHit> hits, bool lexical)
        {
            var results = new List<RagSearchResult>(hits.Count);
            foreach (var h in hits)
            {
                var e = index.GetEntry(h.index);
                var chunk = new DocumentChunk(e.id, e.documentId, e.sourceName, e.chunkIndex, e.text, null, e.metadataJson, e.corporationCode, e.factoryCode, e.tags, e.documentSummary, e.machineName);
                results.Add(new RagSearchResult(chunk, lexical ? Mathf.Clamp01(h.Coverage) : h.score));
            }
            return results;
        }

        private static string HashHex(string value)
        {
            using (var sha = SHA1.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty));
                var sb = new StringBuilder();
                for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
