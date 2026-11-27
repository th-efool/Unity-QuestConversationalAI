# Changelog

## 1.0.0 - Initial release

## 1.1.0 - 2025.11.13

- Adding assembly definitions for open ai library.
- Fixing samples for open ai conv ai
- Fixing tools sample

## 1.2.0 - 2026.10.26

- Support OpenAI Realtime GA schema (`gpt-realtime`, `gpt-realtime-mini`):
  - Added required `session.type = "realtime"` parameter.
  - Omitted legacy top-level `modalities` and `voice` fields on GA sessions.
  - Replaced flat audio properties with structured `session.audio.input` (PCM 24kHz, server VAD, whisper-1) and `session.audio.output` (PCM 24kHz, voice).
- Added backward-compatible dual schema support for legacy beta/preview models (`gpt-4o-realtime-preview`).
- Conditionally apply `OpenAI-Beta: realtime=v1` handshake header only for preview models.
- Added event listeners for GA server events: `response.output_audio.delta`, `response.output_audio.done`, `response.output_audio_transcript.delta`, `response.output_audio_transcript.done`, and `conversation.item.added`.

## 1.3.0 - 2026.10.26

- Native RAG (Retrieval-Augmented Generation) Architecture:
  - Vector database provider abstraction (`IVectorStoreProvider`) supporting:
    - **Local Baked Asset**: In-memory cosine search via `LocalVectorDatabaseSO` ScriptableObject (zero external network calls, runs offline on Quest/Android).
    - **Supabase pgvector**: PostgREST upsert and `match_documents` RPC vector similarity search.
    - **Pinecone Serverless**: Dual support for standard vector endpoints and 2026-07 Document-Schema endpoints.
    - **Qdrant Cloud & Self-Hosted**: REST API with automatic collection creation and vector payload search.
- Unity Editor Knowledge Base Tooling:
  - Dedicated Drag & Drop Ingestion Window (`Window > OpenAI > RAG Knowledge Base`).
  - Native document parsing for `.txt`, `.md`, `.json`, `.csv`, `.docx`, and `.pdf` without third-party binary dependencies.
  - Hierarchical `RecursiveTextSplitter` with configurable chunk size and overlap.
  - Batch embedding generation via OpenAI `text-embedding-3-small`.
  - In-Editor live query tester with latency diagnostics and similarity score inspectability.
  - 1-click PostgreSQL / pgvector SQL setup generator for Supabase.
- Realtime Conversation Integration:
  - `RagConversationBridge` component supporting Agentic Tool Calling (registered into `AgentToolRegistry`) and Proactive Context Injection.
  - Added `SendContextMessage` to `RealtimeConversationManager`.

## 1.4.0 - 2026-11-27

### Added: offline knowledge store with pluggable sync (optional)
- `OfflineKnowledgeStore`: a durable on-device store, one per tenant and embedding model. It holds records, per-source pull cursors, and an outbox of app-owned changes. Files are written atomically.
- Record ownership through `RagRecordAuthority`:
  - `Remote` records are mirrored; full snapshots delete records that are no longer present.
  - `Local` records are app-owned; local edits win, and a pull never overwrites a change that hasn't been pushed yet.
- Plugin contracts: `IKnowledgeSyncSource` and `IKnowledgeSyncSink`, plus the Inspector base classes `KnowledgeSyncSourceComponent` and `KnowledgeSyncSinkComponent`, which register themselves through `KnowledgeSyncPlugins`.
- Ready-made plugins:
  - `BulkExportSyncSource` wraps any `IBulkExportProvider`; the configured vector DB is registered automatically.
  - `HttpJsonSyncSource` is a no-code source for any REST/JSON endpoint, with full or incremental pulls and tenant filtering.
  - `HttpJsonSyncSink` is a no-code backup sink, with idempotent `opId`s and isolation of poison records.
- `RagLocalCache` is now the sync engine:
  - Background interval sync with backoff.
  - On-device embedding of records that arrive without vectors.
  - Index rebuilds on a worker thread, swapped in atomically.
  - Disk flush on pause and quit.
  - New events: `OnSyncCompleted` and `OnManifestChanged`.
  - When the network is down, search falls back to a keyword match.
- `RagConversationBridge` adds: `UpsertLocalKnowledge`, `DeleteLocalKnowledge`, `SyncKnowledgeNowAsync`, `AddSyncSource` and `AddSyncSink`, plus the `discoverSceneSyncPlugins` setting.
- `RagConfig` adds: `enableBackgroundSync`, `syncIntervalSeconds`, `embedRecordsWithoutVectors` and `warmUpEmbeddingsOnStart`.
- `AgentToolRegistry` adds: `Unregister`, `IsRegistered` and `ToolsChanged`.

### Fixed
- `AgentToolRegistry` added a duplicate tool spec every time a tool was re-registered, which made the Realtime API reject `session.update`.
- The manifest-ready event fired on every cache load. It now fires only when the set of documents changes.
- The local cache returned an empty result even when the vector DB was not mirrored. It now falls back to a live query.
- Running the local cache refresh twice could race on the same file.
- `ConversationTranscriptUploader`:
  - A missing component was not detected, because `??` was used on `UnityEngine.Object`.
  - A disabled coroutine could leave `_flushing` stuck.
  - Empty duplicate "completed" batches were sent.
  - A file the server rejected with 4xx blocked the spool queue forever.
  - Spooled files were not retried during the session.
  - Batches could exceed the server limit of 500 events.
- `RagConfig` no longer ships third-party endpoints or keys as defaults.
- Providers and editor:
  - The editor's connection fields now match what the providers actually use.
  - Chunk ids are tenant-scoped, so they no longer collide across tenants.
  - Qdrant filters by tenant on the server.
  - Exports no longer stop early, and they report when a page cap truncates them.
  - Stale chunks are deleted on re-ingest (Qdrant, Supabase, local).
  - Pinecone keeps `machine_name` and sends upserts in sub-batches.
  - `dimensions` is sent for `text-embedding-3*`.
  - A failed Qdrant clear no longer drops the collection.
  - Null `chunk_index` values and malformed PDF hex strings no longer abort parsing.
- Realtime voice:
  - Relay fallback now resets only when `session.updated` arrives.
  - Socket events are isolated per event.
  - Audio, transcripts and tool calls from a cancelled response are ignored.
  - Incomplete function calls are not executed.
  - Shutdown and re-enable of the socket are handled.
  - Knowledge citations are reset each turn.
  - `response.cancel` is only sent while a response is active.
  - Audio playback is gapless.
  - `voice` is only sent before the first assistant audio.
  - Realtime DTOs have `[Preserve]` so IL2CPP stripping keeps them.
- Tenant filtering now treats untagged chunks as shared across tenants, consistently in `RagTenantFilter.Matches`, Qdrant, Pinecone and Supabase. Previously, data without tenant tags disappeared whenever tenant filtering was enabled.
- Qdrant: on strict-mode clusters with no payload index (`400 Index required`), search and export fall back to client-side filtering. Ingestion creates keyword indexes on `corporation_code` and `factory_code`.
- `RagLocalCache`: sync and save now wait until the disk load completes. Before this, an early pass could overwrite the saved store with an empty one. Store cleanup now compares file names rather than paths, because mixed `/` and `\` separators on Windows caused the active store to be deleted.
- Sync plugins: added `KnowledgeSyncSourceComponent.Configure`, `KnowledgeSyncSinkComponent.Configure`, and `HttpJsonSyncSource.documentTitle`.
