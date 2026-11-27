# 02 — Multi-Backend RAG Engine & `<2ms` Local Vector Cache

> **Scope**: `com.convai.openai/Runtime/RAG/**`.
> **Update Rule**: If you modify vector providers, `IBulkExportProvider`, `RagLocalCache`, `RagLocalIndex`, `RagConversationBridge`, `RagConfig`, or `OpenAIEmbeddingClient`, update this file before completing your turn.

---

## 1. Architectural Overview (Offline Knowledge Store + Pluggable Sync)

Retrieval never waits on a remote database. Everything the model searches lives in an on-device store, and pluggable sources and sinks keep that store in sync with the systems of record.

```text
RagConversationBridge.Register -> StartLocalCache -> RagLocalCache.InitializeAsync
   │
   ├─ 1. Load OfflineKnowledgeStore from persistentDataPath/rag_store_<sha1(v1|model|dims|tenant)>.bin
   │     (a few ms; records + per-source cursors + outbox) -> RagLocalIndex built on a worker thread -> ready offline.
   ├─ 2. Register the configured vector DB as a source "kb:<backend>:<hash(uri|collection)>" via
   │     BulkExportSyncSource. Stale kb:* sources from a previous backend are purged.
   │     Attach plugins: bridge.syncSources/syncSinks, AddSyncSource/AddSyncSink, and every enabled
   │     KnowledgeSyncSource/SinkComponent in KnowledgeSyncPlugins (discoverSceneSyncPlugins).
   ├─ 3. First sync pass, then embedding warm-up (warmUpEmbeddingsOnStart).
   └─ 4. Every frame: bridge.Update -> cache.Tick() starts a pass when a source is due or the outbox has work.

Sync pass (single-flight; reruns if a new request arrives mid-pass):
   push outbox -> pull due sources (cursor, FullResync, Tenant) -> embed records with no vector
   -> rebuild index off-thread and swap it in -> save the store atomically
   -> OnSyncCompleted(report); OnManifestChanged only when the document set changed.
   A failed source backs off at 15s, 30s, 60s... capped at its interval. App pause/quit -> FlushToDisk().

Authority (RagRecordAuthority):
   Remote = mirrored; each pull overwrites; IsFullSnapshot deletes missing records.
   Local  = app-owned (UpsertLocal/DeleteLocal); changes are queued in the outbox (coalesced per record,
            fresh OpId). An op leaves the outbox once every sink that Accepts(sourceId) accepts it, or any sink
            rejects it permanently. Pulls never overwrite or delete a record with a pending op.

Query (RagConversationBridge.SearchCoreAsync -> RagLocalCache.SearchAsync):
   A. BM25 fast path (<0.5 ms, no network) when the top hit covers >= lexicalConfidence of the query terms.
   B. Cosine search over normalized vectors (<2 ms with a cached query embedding).
      Offline / no embedder / no semantic hit -> fall back to the lexical results.
   C. Live provider query, only when the cache is not ready, or when it returned nothing and the vector DB
      is not mirrored (!MirrorsKnowledgeBase).
```

---

## 2. Core RAG Runtime Files & Exact Responsibilities

| File Path (under `com.convai.openai/Runtime/RAG/`) | Class / Interface | Exact Responsibility |
| :--- | :--- | :--- |
| `Models/RagConfig.cs` | `RagConfig : ScriptableObject` | Stores active `backendType` (`LocalBakedAsset`, `SupabasePgVector`, `Pinecone`, `Qdrant`), per-provider credential slots (`qdrant*`, `pinecone*`, `supabase*`), optional tenant overrides (`corporationCodeOverride`, `factoryCodeOverride`, `GetEffectiveTenantFilter()`), retrieval mode (`AgenticToolCall` vs `ProactiveContextInjection`), and local store settings (`enableLocalCache`, `persistLocalCacheToDisk`, `warmUpEmbeddingsOnStart`, `lexicalConfidence`) and sync settings (`enableBackgroundSync`, `syncIntervalSeconds`, `embedRecordsWithoutVectors`). Per-backend profile fields ship empty and win over `databaseUri`/`collectionOrTableName` when set (`GetEffective*`). |
| `Models/RagModels.cs` | `RagBackendType`, `RagRetrievalMode`, `RagTenantFilter`, `RagDocumentManifestEntry`, `DocumentChunk`, `RagSearchResult` | Core serializable data models and enums. `RagTenantFilter` scopes queries and exports by `corporationCode` and `factoryCode` (`FingerprintKey`, `Matches()`). `RagDocumentManifestEntry` summarizes ingested manuals (`sourceName`, `corporationCode`, `factoryCode`, `tags`, `documentSummary`) for session memory. |
| `Models/LocalVectorDatabaseSO.cs` | `LocalVectorDatabaseSO : ScriptableObject` | Offline ScriptableObject asset storing baked `List<DocumentChunk>` vectors inside the Unity project/build. |
| `Core/IVectorStoreProvider.cs` | `IVectorStoreProvider` | Base provider contract: `ProviderName`, `InitializeAsync`, `UpsertChunksAsync`, `DeleteAllAsync`, `QueryAsync(..., RagTenantFilter tenantFilter = null)`, `TestConnectionAsync`. |
| `Interfaces/IBulkExportProvider.cs` | `IBulkExportProvider` | Bulk sync contract: `Task<(List<DocumentChunk> chunks, string error)> ExportAllAsync(string apiKeyOverride = null, RagTenantFilter tenantFilter = null)`. Implemented by **all 4 providers** with tenant filtering. |
| `Core/VectorMath.cs` | `VectorMath` | SIMD-friendly cosine similarity, dot product, and L2 normalization utilities. |
| `Core/OpenAIEmbeddingClient.cs` | `OpenAIEmbeddingClient` | Calls `POST https://api.openai.com/v1/embeddings` (`text-embedding-3-small`, 1536 dims) for single (`GetEmbeddingAsync`) or batched (`GetEmbeddingsBatchAsync`) texts using `UnityWebRequest`. |
| `Providers/RagLocalIndex.cs` | `RagLocalIndex`, `RagIndexEntry` | Thread-safe, zero-dependency in-memory index (binary `FileVersion = 2` with `corporationCode`, `factoryCode`, `tags`, `documentSummary`). L2-normalizes vectors on construction for fast dot-product cosine similarity (`SearchSemantic`) and builds an inverted token dictionary with IDF weights for `<0.5 ms` BM25 search (`SearchLexical`). |
| `RuntimeBridge/RagLocalCache.cs` | `RagLocalCache : IDisposable` | Sync engine and search front-end over `OfflineKnowledgeStore`. Loads and saves `rag_store_<hash>.bin`. Deletes legacy `rag_cache_*.bin` files and other tenants' store files, except ones with a pending outbox. Auto-registers the vector DB through `BulkExportSyncSource`. Runs single-flight passes with `Tick()`, `SyncNowAsync` and `RequestSync` (push, pull, embed, index swap, save), with per-source schedules and backoff. Also provides `UpsertLocal`, `DeleteLocal`, `AddSource`/`AddSink`, `FlushToDisk`, `Dispose`, the events `OnCacheReady`, `OnManifestChanged` and `OnSyncCompleted`, a 256-entry query embedding cache, `WarmUpAsync`, and `SearchAsync` (lexical, then semantic, then lexical-offline fallback). |
| `Sync/KnowledgeSyncContracts.cs` | `RagRecordAuthority`, `KnowledgePullRequest`, `KnowledgePullResult`, `IKnowledgeSyncSource`, `KnowledgeOutboxItem`, `KnowledgePushResult`, `IKnowledgeSyncSink`, `KnowledgeSyncSourceComponent`, `KnowledgeSyncSinkComponent`, `KnowledgeSyncPlugins`, `KnowledgeSyncReport` | The plugin contracts. The component base classes add themselves to the static `KnowledgeSyncPlugins` registry in `OnEnable` and remove themselves in `OnDisable`. |
| `Sync/OfflineKnowledgeStore.cs` | `OfflineKnowledgeStore` | Thread-safe store with no Unity dependency. Holds records keyed by `sourceId\u001f id`, cursors, and the outbox (coalesced per record, with a `DoneSinks` list per op). Provides `ApplyPull`, `UpsertLocal`/`DeleteLocal`, `PeekOutbox`/`CompleteOutbox`, `GetMissingEmbeddings`/`SetEmbedding` (rejected if the text changed), `SnapshotEntries`, and `PurgeSource`. Binary format `KSTR` v1 with the pending-outbox count in the header (`PeekPendingOutbox`). Writes go to a temp file that then replaces the original, under a static file lock. |
| `Sync/BulkExportSyncSource.cs` | `BulkExportSyncSource` | Adapts any `IBulkExportProvider` as a Remote full-snapshot source. |
| `Sync/HttpJsonSyncSource.cs` | `HttpJsonSyncSource : KnowledgeSyncSourceComponent` | No-code REST/JSON source. Maps fields to records (`itemsPath`, `idField`, `titleField`, `textTemplate`/`textFields`, `machineNameField`, `tagsField`, `deletedField`). Supports full snapshot or incremental pulls (`?since=<max updatedAt>`) and drops records that belong to another tenant. |
| `Sync/HttpJsonSyncSink.cs` | `HttpJsonSyncSink : KnowledgeSyncSinkComponent` | No-code backup sink that POSTs `{items:[{opId, op, sourceId, id, changedAt, record}]}`. A 2xx accepts all items, or the response can list `acceptedOpIds`/`rejectedOpIds`. On a permanent 4xx it retries each item alone to isolate the bad one. |
| `Sync/RagHttp.cs` | `RagHttp`, `RagHttpHeader` | Awaitable `UnityWebRequest` helper (main thread) with cancellation. `PermanentFailure` is true for a 4xx other than 408/429. |
| `RuntimeBridge/RagConversationBridge.cs` | `RagConversationBridge : MonoBehaviour` | Bridges `RealtimeConversationManager` and the RAG engine. Registers `search_knowledge_base` in `AgentToolRegistry` (Agentic mode) or hooks `onUserTranscript` with debounce (Proactive mode). Fires `OnKnowledgeManifestReady` and exposes `GetKnowledgeManifest()`. Logs `[Latency] RAG search_knowledge_base: X ms`. |
| `Providers/VectorProviderFactory.cs` | `VectorProviderFactory` | Instantiates the active `IVectorStoreProvider` based on `RagConfig.backendType`. |
| `Providers/QdrantVectorProvider.cs` | `QdrantVectorProvider` | REST client for Qdrant Cloud (`/collections/{name}/points/scroll` with `with_vector: true` for `ExportAllAsync`, `/points/search` for live query). |
| `Providers/PineconeVectorProvider.cs` | `PineconeVectorProvider` | Dual-schema REST client for Pinecone Serverless: supports both standard Vector API (`2024-07`: `/vectors/list` + `/vectors/fetch`) and Document Schema API (`2026-07`: `/namespaces/{ns}/documents/list` + `/documents/fetch`). |
| `Providers/SupabaseVectorProvider.cs` | `SupabaseVectorProvider` | PostgREST + RPC client for Supabase `pgvector`. `ExportAllAsync` paginates `GET /rest/v1/{table}?select=...&limit=500&offset=...` and parses both `pgvector` text strings (`"[0.1,-0.2,...]"`) and `JArray` embeddings. |
| `Providers/LocalAssetVectorProvider.cs` | `LocalAssetVectorProvider` | Reads offline `LocalVectorDatabaseSO` assets. `ExportAllAsync` clones each `float[]` vector (`(float[])c.embedding.Clone()`) so `RagLocalIndex` in-place L2 normalization never mutates the Unity asset. |

---

## 3. Hard RAG Invariants (DO NOT BREAK)

1. **All Providers Must Implement `IBulkExportProvider`**:
   - Every `IVectorStoreProvider` registered in `VectorProviderFactory` must also implement `IBulkExportProvider.ExportAllAsync` returning `DocumentChunk` items with non-empty `embedding` arrays so `RagLocalCache` works identically across all backends.
2. **Never Mutate `LocalVectorDatabaseSO` Vectors In Place**:
   - `RagLocalIndex` L2-normalizes `chunk.embedding` in place during index construction. `LocalAssetVectorProvider.ExportAllAsync` must always clone `(float[])c.embedding.Clone()` so the serialized Unity asset is never modified at runtime.
3. **Pinecone Dual API-Version Support**:
   - Newer Pinecone indexes created with the `2026-07` Document Schema return `404` on `/vectors/list` and require `/namespaces/{ns}/documents/list` + `/documents/fetch` with `X-Pinecone-Api-Version: 2026-07`. Keep the automatic `2024-07` ➔ `2026-07` fallback in `PineconeVectorProvider.ExportAllAsync`.

---

### Offline Store & Sync Invariants (DO NOT BREAK)
1. **Never block a query on sync.** Searches read whichever `RagLocalIndex` is current. A new index is built in `Task.Run` from `SnapshotEntries` and swapped in afterwards. Entries in the store are immutable: replace them, never modify them in place. They are already normalized, so build with `new RagLocalIndex(entries, vectorsAlreadyNormalized: true)` and never re-normalize arrays that a live index shares.
2. **Never mutate caller or asset vectors.** `OfflineKnowledgeStore` clones and normalizes every incoming `embedding`.
3. **Unpushed local work is never dropped.** `ApplyPull` (including full snapshots), `PurgeSource` and the cleanup of other tenants' store files all skip records and files that have a pending outbox op. An ack only counts when its `OpId` is still the current op for that record.
4. **Push before pull** in every pass, so a pull cannot bring back a stale server copy over a local edit.
5. **All `RagLocalCache` and plugin calls happen on the Unity main thread.** Only index builds and file IO go to worker threads. Sources and sinks return errors in their result instead of throwing.
6. **The store fingerprint is `v1|embeddingModel|dimensions|tenant`.** Changing the model or dimensions creates a new store, because vectors from different models are not comparable. Changing the backend only retires the old `kb:*` source.
7. **`OnManifestChanged` and the bridge's `OnKnowledgeManifestReady` fire only when the document set changes.** Consumers resend `session.update` on that event, so firing it on every sync would spam the realtime session.
8. **Nothing syncs or saves before the disk load finishes.** `_loadCompleted` gates `Tick`, `EnsureSyncRunning`, `SaveAsync` and `FlushToDisk`. Without this gate, an early pass saved the still-empty in-memory store over the file on disk, losing the offline knowledge base on the next launch. Local writes made before the load finishes are replayed by `MergeLoadedStore`.
9. **When cleaning up other store files, compare file names, not paths.** `persistentDataPath` uses `/`, `GetFiles` returns backslashes, and Mono's `GetFullPath` does not normalize them, so the active store was mistaken for another tenant's file and deleted.
10. **Untagged = shared.** A chunk or machine with no corporation/factory code is visible to every tenant at that level; tagged data must match exactly. This holds everywhere: `RagTenantFilter.Matches`, the Qdrant `should` clause (match code | "" | is_empty), the Pinecone `$in [code, ""]`, the Supabase `and=(or(...))` filter, and arture-appsite `machineScope`. Never reintroduce a strict equality filter, because untagged legacy data would disappear.
11. **Qdrant strict mode.** A cluster without payload indexes rejects filtered requests with `400 Index required`. `QdrantVectorProvider` then sets `_serverFilterUnsupported`, retries without the server filter (over-fetching ×10 on search), and filters on the client. Ingestion (`EnsureCollectionExistsAsync`) creates keyword indexes on `corporation_code`/`factory_code`, which restores server-side filtering.

## 4. Where to Butt In (Extension Points for Agents)

### Hook A: Adding a 5th Vector Store Backend (e.g., `Weaviate`, `Milvus`, `Chroma`)
1. Add the enum value to `RagBackendType` in `com.convai.openai/Runtime/RAG/Models/RagModels.cs`.
2. Create `com.convai.openai/Runtime/RAG/Providers/YourVectorProvider.cs` implementing **both** `IVectorStoreProvider` and `IBulkExportProvider`.
3. Register the new enum case in `com.convai.openai/Runtime/RAG/Providers/VectorProviderFactory.cs`.
4. Add credential fields and slot save/load logic in `com.convai.openai/Runtime/RAG/Models/RagConfig.cs`.
5. Expose the new fields in `com.convai.openai/Editor/RAG/RagConfigEditor.cs` and `RagKnowledgeBaseWindow.cs`.

### Hook B: Tuning BM25 vs. Semantic Search Thresholds
- Adjust `lexicalConfidence` on `RagConfig` (0.2-1, default `0.6`: fraction of query terms the top BM25 hit must cover):
  - Lower values (`0.4`) favor `<0.5 ms` zero-network BM25 keyword matches.
  - Higher values (`0.9`) force semantic cosine vector search.


### Hook C: Mirroring Another System Into the Offline Store (Pull Source)
- **No code:** add `HttpJsonSyncSource` to any GameObject and set `sourceId`, `url`, the headers and the field mapping (`documentTitle` gives a fixed citation name). To set it up from code, call `Configure(id, authority, interval)` on an inactive GameObject, set the fields, then activate it.
- **Code:** subclass `KnowledgeSyncSourceComponent`, or implement `IKnowledgeSyncSource` and call `ragBridge.AddSyncSource(...)`.
- Return `IsFullSnapshot = true` only when the result is the complete set. Return `NextCursor` for incremental pulls.
- Set `Authority = Local` only for records the app owns.

### Hook D: Backing Up App-Owned Records (Push Sink)
- Write records with `ragBridge.UpsertLocalKnowledge(chunk, "notes")` and remove them with `DeleteLocalKnowledge`.
- To push them somewhere, add `HttpJsonSyncSink` (restrict it with `sourceIds`), or implement `IKnowledgeSyncSink`.
- Use `opId` server-side for idempotency.
- With no sink, changes stay queued on the device and are pushed once a sink appears.

### Conversation and walkthrough behavior

RagConversationBridge agent tool results distinguish retrieved, no_sources and unavailable. Existing public SearchAsync callers retain list semantics. Use a source name and section only for a claim supported by the returned passage.
