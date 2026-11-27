using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Events;
using OpenAI;

namespace OpenAI.RAG
{
    /// <summary>
    /// Bridges the RAG vector retrieval system with OpenAI Realtime conversations (<see cref="RealtimeConversationManager"/>).
    /// Supports two operating modes:
    /// 1. <see cref="RagRetrievalMode.AgenticToolCall"/>: Registers a tool in <see cref="AgentToolRegistry"/> so the LLM
    ///    autonomously triggers semantic search during conversation when technical context is needed.
    /// 2. <see cref="RagRetrievalMode.ProactiveContextInjection"/>: Listens to user speech transcription and automatically
    ///    injects relevant domain knowledge context into the Realtime conversation stream before model generation.
    /// Also provides <see cref="SearchAsync(string)"/> for direct programmatic vector queries from custom AR/VR gameplay scripts.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public class RagConversationBridge : MonoBehaviour
    {
        #region Inspector Fields

        [Header("Configuration")]
        [Tooltip("The RAG configuration asset defining embeddings, backend provider, similarity threshold, and tool metadata.")]
        public RagConfig ragConfig;

        [Tooltip("Reference to the RealtimeConversationManager. Automatically located on this GameObject or scene if unassigned.")]
        public RealtimeConversationManager conversationManager;

        [Tooltip("Whether to automatically register the tool or subscribe proactive injection during Awake().")]
        public bool registerOnAwake = true;

        [Header("Offline Store Sync Plugins (optional)")]
        [Tooltip("Automatically attach every enabled KnowledgeSyncSourceComponent / KnowledgeSyncSinkComponent in the scene (including ones enabled later).")]
        public bool discoverSceneSyncPlugins = true;

        [Tooltip("Extra pull sources to attach explicitly (useful when discovery is off).")]
        public List<KnowledgeSyncSourceComponent> syncSources = new List<KnowledgeSyncSourceComponent>();

        [Tooltip("Extra push sinks to attach explicitly (useful when discovery is off).")]
        public List<KnowledgeSyncSinkComponent> syncSinks = new List<KnowledgeSyncSinkComponent>();

        [Header("Events")]
        [Tooltip("Fired when a RAG search query starts, passing the search query string.")]
        public UnityEvent<string> onRagQueryStarted = new UnityEvent<string>();

        [Tooltip("Fired when relevant context is retrieved, passing the formatted citation context string.")]
        public UnityEvent<string> onRagContextRetrieved = new UnityEvent<string>();

        [Tooltip("Fired when vector similarity search completes, passing the list of raw search results.")]
        public UnityEvent<List<RagSearchResult>> onRagResultsReceived = new UnityEvent<List<RagSearchResult>>();

        #endregion

        #region Internal State

        private OpenAIEmbeddingClient _embeddingClient;
        private IVectorStoreProvider _provider;
        private RagLocalCache _cache;

        public event Action<IReadOnlyList<RagDocumentManifestEntry>> OnKnowledgeManifestReady;

        /// <summary>
        /// Instant in-memory retrieval cache. Null until Register() runs or when the backend cannot be mirrored.
        /// </summary>
        public RagLocalCache LocalCache => _cache;

        public IReadOnlyList<RagDocumentManifestEntry> GetKnowledgeManifest()
        {
            return _cache != null ? _cache.GetDocumentManifest() : (IReadOnlyList<RagDocumentManifestEntry>)Array.Empty<RagDocumentManifestEntry>();
        }
        private bool _isRegistered;
        private string _registeredToolName;
        private readonly List<IKnowledgeSyncSource> _pendingSources = new List<IKnowledgeSyncSource>();
        private readonly List<IKnowledgeSyncSink> _pendingSinks = new List<IKnowledgeSyncSink>();
        private string _lastUserTranscript = string.Empty;
        private Coroutine _proactiveDebounceCoroutine;

        /// <summary>
        /// Indicates whether the bridge has completed registration into <see cref="AgentToolRegistry"/> or events.
        /// </summary>
        public bool IsRegistered => _isRegistered;

        /// <summary>
        /// The active vector store provider initialized from <see cref="ragConfig"/>.
        /// </summary>
        public IVectorStoreProvider ActiveProvider => _provider;

        /// <summary>
        /// The active embedding client initialized from <see cref="ragConfig"/>.
        /// </summary>
        public OpenAIEmbeddingClient ActiveEmbeddingClient => _embeddingClient;

        #endregion

        #region Unity Lifecycle

        private void Awake()
        {
            ResolveConversationManager();

            if (ragConfig == null)
            {
                if (conversationManager != null && conversationManager.Config != null && conversationManager.Config.vectorDbConfig != null)
                {
                    ragConfig = conversationManager.Config.vectorDbConfig;
                }
                if (ragConfig == null)
                {
                    ragConfig = Resources.Load<RagConfig>("RagConfig") ?? Resources.Load<RagConfig>("VectorDBConfig");
                }
            }

            if (registerOnAwake && ragConfig != null)
            {
                Register();
            }
        }

        private void Update()
        {
            _cache?.Tick();
        }

        private void OnApplicationPause(bool paused)
        {
            // Mobile/Quest apps can be killed while paused: make sure unsynced local work is on disk.
            if (paused) _cache?.FlushToDisk();
        }

        private void OnApplicationQuit()
        {
            _cache?.FlushToDisk();
        }

        private void OnDestroy()
        {
            Unregister();
            DisposeCache();
        }

        #endregion

        #region Registration & Setup

        /// <summary>
        /// Automatically resolves the <see cref="RealtimeConversationManager"/> if not assigned in Inspector.
        /// </summary>
        public void ResolveConversationManager()
        {
            if (conversationManager != null) return;

            conversationManager = GetComponent<RealtimeConversationManager>();
            if (conversationManager == null)
            {
#if UNITY_2023_1_OR_NEWER
                conversationManager = FindAnyObjectByType<RealtimeConversationManager>();
#else
                conversationManager = FindObjectOfType<RealtimeConversationManager>();
#endif
            }
        }

        /// <summary>
        /// Registers the RAG bridge with the conversation system according to the configured <see cref="RagRetrievalMode"/>.
        /// Safe to call multiple times (idempotent).
        /// </summary>
        public void Register()
        {
            if (ragConfig == null)
            {
                if (conversationManager != null && conversationManager.Config != null && conversationManager.Config.vectorDbConfig != null)
                {
                    ragConfig = conversationManager.Config.vectorDbConfig;
                }
                if (ragConfig == null)
                {
                    ragConfig = Resources.Load<RagConfig>("RagConfig") ?? Resources.Load<RagConfig>("VectorDBConfig");
                }
            }

            if (ragConfig == null)
            {
                Debug.LogWarning("[OpenAI.RAG] Cannot register RagConversationBridge: ragConfig is null.");
                return;
            }

            if (_isRegistered) return;
            _isRegistered = true;
            StartLocalCache();

            EnsureInitialized();

            switch (ragConfig.retrievalMode)
            {
                case RagRetrievalMode.AgenticToolCall:
                    RegisterAgenticTool();
                    break;

                case RagRetrievalMode.ProactiveContextInjection:
                    RegisterProactiveInjection();
                    break;
            }
        }

        /// <summary>
        /// Unregisters event listeners and halts any active debounce coroutines.
        /// </summary>
        public void Unregister()
        {
            if (conversationManager != null)
            {
                conversationManager.onUserTranscript.RemoveListener(OnUserTranscriptReceived);
            }

            if (_proactiveDebounceCoroutine != null)
            {
                StopCoroutine(_proactiveDebounceCoroutine);
                _proactiveDebounceCoroutine = null;
            }

            if (!string.IsNullOrEmpty(_registeredToolName))
            {
                AgentToolRegistry.Unregister(_registeredToolName);
                _registeredToolName = null;
            }

            _isRegistered = false;
        }

        /// <summary>
        /// Forces re-initialization of the embedding client, vector provider and offline store from the current
        /// <see cref="ragConfig"/>. Useful if configuration, credentials or the active tenant changed at runtime.
        /// </summary>
        public void RefreshProvider()
        {
            DisposeCache();
            if (ragConfig != null)
            {
                _embeddingClient = new OpenAIEmbeddingClient(ragConfig);
                _provider = VectorProviderFactory.Create(ragConfig);
                if (_isRegistered) StartLocalCache();
            }
            else
            {
                _embeddingClient = null;
                _provider = null;
            }
        }

        /// <summary>
        /// Stores a record the app owns (field note, observation, reading). Searchable immediately, persisted
        /// offline, embedded when online, and pushed to every registered sink that accepts <paramref name="sourceId"/>.
        /// Returns the record id, or null when the local store is disabled.
        /// </summary>
        public string UpsertLocalKnowledge(DocumentChunk chunk, string sourceId = RagLocalCache.DefaultLocalSourceId)
        {
            if (_cache == null)
            {
                Debug.LogWarning("[OpenAI.RAG] UpsertLocalKnowledge ignored: enableLocalCache is off or the bridge is not registered.");
                return null;
            }
            return _cache.UpsertLocal(chunk, sourceId);
        }

        /// <summary>Deletes an app-owned record (and pushes the delete to sinks).</summary>
        public bool DeleteLocalKnowledge(string id, string sourceId = RagLocalCache.DefaultLocalSourceId)
        {
            return _cache != null && _cache.DeleteLocal(id, sourceId);
        }

        /// <summary>Pulls every source and pushes pending local changes now.</summary>
        public Task SyncKnowledgeNowAsync(bool fullResync = false)
        {
            return _cache != null ? _cache.SyncNowAsync(fullResync) : Task.CompletedTask;
        }

        /// <summary>Attaches a code-defined pull source (no MonoBehaviour needed).</summary>
        public void AddSyncSource(IKnowledgeSyncSource source)
        {
            if (source == null) return;
            if (!_pendingSources.Contains(source)) _pendingSources.Add(source);
            _cache?.AddSource(source);
        }

        /// <summary>Attaches a code-defined push sink (no MonoBehaviour needed).</summary>
        public void AddSyncSink(IKnowledgeSyncSink sink)
        {
            if (sink == null) return;
            if (!_pendingSinks.Contains(sink)) _pendingSinks.Add(sink);
            _cache?.AddSink(sink);
        }

        private void DisposeCache()
        {
            KnowledgeSyncPlugins.Added -= HandlePluginAdded;
            KnowledgeSyncPlugins.Removed -= HandlePluginRemoved;
            if (_cache != null)
            {
                _cache.OnManifestChanged -= RaiseManifestReady;
                _cache.Dispose();
                _cache = null;
            }
        }

        private void RaiseManifestReady()
        {
            OnKnowledgeManifestReady?.Invoke(GetKnowledgeManifest());
        }

        private void HandlePluginAdded(object plugin)
        {
            if (_cache == null) return;
            if (plugin is IKnowledgeSyncSource s) _cache.AddSource(s);
            if (plugin is IKnowledgeSyncSink k) _cache.AddSink(k);
        }

        private void HandlePluginRemoved(object plugin)
        {
            if (_cache == null) return;
            if (plugin is IKnowledgeSyncSource s && !_pendingSources.Contains(s)) _cache.RemoveSource(s);
            if (plugin is IKnowledgeSyncSink k && !_pendingSinks.Contains(k)) _cache.RemoveSink(k);
        }

        private void EnsureInitialized()
        {
            if (ragConfig == null) return;

            if (_embeddingClient == null)
            {
                _embeddingClient = new OpenAIEmbeddingClient(ragConfig);
            }

            if (_provider == null)
            {
                _provider = VectorProviderFactory.Create(ragConfig);
            }
        }

        #endregion

        #region Agentic Tool Calling Mode

        private void RegisterAgenticTool()
        {
            string toolName = !string.IsNullOrWhiteSpace(ragConfig.toolName)
                ? ragConfig.toolName.Trim()
                : "search_knowledge_base";

            string toolDesc = !string.IsNullOrWhiteSpace(ragConfig.toolDescription)
                ? ragConfig.toolDescription.Trim()
                : "Searches the domain knowledge base for technical documentation, troubleshooting procedures, manuals, and factual reference context.";

            var toolSpec = new JObject
            {
                ["type"] = "function",
                ["name"] = toolName,
                ["description"] = toolDesc,
                ["parameters"] = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = new JObject
                    {
                        ["query"] = new JObject
                        {
                            ["type"] = "string",
                            ["description"] = "Search query to look up relevant facts, manuals, or technical context in the knowledge base."
                        }
                    },
                    ["required"] = new JArray("query")
                }
            };

            AgentToolRegistry.Register(toolName, HandleAgentToolCallAsync, toolSpec);
            _registeredToolName = toolName;
            Debug.Log($"[OpenAI.RAG] Registered agentic RAG tool '{toolName}' into AgentToolRegistry.");
        }

        private async Task<JObject> HandleAgentToolCallAsync(JObject args)
        {
            string query = args?.Value<string>("query") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(query))
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["results_count"] = 0,
                    ["context"] = "Empty or missing search query parameter."
                };
            }

            try
            {
                var results = await SearchCoreAsync(query, true);
                results = LimitForTool(results);
                string formattedContext = FormatContext(results);

                return new JObject
                {
                    ["ok"] = true,
                    ["status"] = results.Count == 0 ? "no_sources" : "retrieved",
                    ["results_count"] = results.Count,
                    ["context"] = formattedContext
                };
            }
            catch (Exception ex)
            {
                Debug.LogError($"[OpenAI.RAG] Error executing knowledge base tool call: {ex.Message}");
                return new JObject
                {
                    ["ok"] = false,
                    ["results_count"] = 0,
                    ["status"] = "unavailable",
                    ["context"] = "The knowledge lookup failed. Please retry."
                };
            }
        }

        #endregion

        #region Local Cache (instant retrieval)

        private async void StartLocalCache()
        {
            if (ragConfig == null || !ragConfig.enableLocalCache || _cache != null) return;

            EnsureInitialized();
            if (!(_provider is IBulkExportProvider))
            {
                Debug.Log($"[OpenAI.RAG] Backend {ragConfig.backendType} cannot be mirrored; it is queried live while other sources stay offline.");
            }

            var cache = new RagLocalCache(ragConfig);
            cache.OnManifestChanged += RaiseManifestReady;
            _cache = cache;

            foreach (var s in _pendingSources) cache.AddSource(s);
            foreach (var k in _pendingSinks) cache.AddSink(k);
            if (syncSources != null) foreach (var s in syncSources) if (s != null) cache.AddSource(s);
            if (syncSinks != null) foreach (var k in syncSinks) if (k != null) cache.AddSink(k);
            if (discoverSceneSyncPlugins)
            {
                foreach (var p in KnowledgeSyncPlugins.All) HandlePluginAdded(p);
                KnowledgeSyncPlugins.Added -= HandlePluginAdded;
                KnowledgeSyncPlugins.Removed -= HandlePluginRemoved;
                KnowledgeSyncPlugins.Added += HandlePluginAdded;
                KnowledgeSyncPlugins.Removed += HandlePluginRemoved;
            }

            try
            {
                await cache.InitializeAsync(_provider, _embeddingClient);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[OpenAI.RAG] Offline knowledge store initialisation failed; using live remote search. {ex.Message}");
            }
        }

        private List<RagSearchResult> LimitForTool(List<RagSearchResult> results)
        {
            if (results == null) return new List<RagSearchResult>();

            int maxResults = Mathf.Max(1, ragConfig.toolMaxResults);
            int maxChars = Mathf.Max(100, ragConfig.toolMaxCharsPerChunk);
            var limited = new List<RagSearchResult>(Mathf.Min(maxResults, results.Count));
            for (int i = 0; i < results.Count && i < maxResults; i++)
            {
                var r = results[i];
                var c = r.chunk;
                string text = c != null && c.text != null ? c.text.Trim() : string.Empty;
                if (text.Length > maxChars) text = text.Substring(0, maxChars).TrimEnd() + "...";
                var copy = new DocumentChunk(c?.id, c?.documentId, c?.sourceName, c != null ? c.chunkIndex : 0, text, null, c?.metadataJson,
                    c?.corporationCode, c?.factoryCode, c?.tags, c?.documentSummary, c?.machineName);
                limited.Add(new RagSearchResult(copy, r.score));
            }
            return limited;
        }

        #endregion

        #region Proactive Context Injection Mode

        private void RegisterProactiveInjection()
        {
            ResolveConversationManager();

            if (conversationManager != null)
            {
                conversationManager.onUserTranscript.RemoveListener(OnUserTranscriptReceived);
                conversationManager.onUserTranscript.AddListener(OnUserTranscriptReceived);
                Debug.Log("[OpenAI.RAG] Registered proactive context injection on conversationManager.onUserTranscript.");
            }
            else
            {
                Debug.LogWarning("[OpenAI.RAG] ProactiveContextInjection mode requires a valid RealtimeConversationManager reference.");
            }
        }

        private void OnUserTranscriptReceived(string transcript)
        {
            if (string.IsNullOrWhiteSpace(transcript)) return;
            string trimmed = transcript.Trim();
            if (trimmed.Length < 3) return;

            _lastUserTranscript = trimmed;

            if (_proactiveDebounceCoroutine != null)
            {
                StopCoroutine(_proactiveDebounceCoroutine);
            }
            _proactiveDebounceCoroutine = StartCoroutine(DebouncedProactiveQueryCoroutine());
        }

        private System.Collections.IEnumerator DebouncedProactiveQueryCoroutine()
        {
            // Debounce to allow user speech to finish or pause before executing vector query
            yield return new WaitForSeconds(0.45f);
            _proactiveDebounceCoroutine = null;

            string query = _lastUserTranscript;
            if (string.IsNullOrWhiteSpace(query)) yield break;

            _ = ExecuteProactiveSearchAndInjectAsync(query);
        }

        private async Task ExecuteProactiveSearchAndInjectAsync(string query)
        {
            try
            {
                var results = await SearchAsync(query);
                if (this == null) return; // destroyed while the search was in flight
                if (results != null && results.Count > 0)
                {
                    string context = FormatContext(results);
                    if (conversationManager != null && !string.IsNullOrWhiteSpace(context))
                    {
                        conversationManager.SendContextMessage(context);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[OpenAI.RAG] Proactive context injection search error: {ex.Message}");
            }
        }

        #endregion

        #region Public Search API

        /// <summary>
        /// Executes an asynchronous semantic vector search against the configured vector database.
        /// Embeds the query string, queries the provider, triggers Unity events, and returns the list of matched results.
        /// </summary>
        /// <param name="query">The text query to embed and search for.</param>
        /// <returns>A list of ranked <see cref="RagSearchResult"/> objects matching the query above the similarity threshold.</returns>
        public Task<List<RagSearchResult>> SearchAsync(string query) => SearchCoreAsync(query, false);

        private async Task<List<RagSearchResult>> SearchCoreAsync(string query, bool reportFailure)
        {
            if (ragConfig == null)
            {
                Debug.LogWarning("[OpenAI.RAG] SearchAsync called but ragConfig is null.");
                if (reportFailure) throw new InvalidOperationException("[OpenAI.RAG] SearchAsync called but ragConfig is null.");
                return new List<RagSearchResult>();
            }

            if (string.IsNullOrWhiteSpace(query))
            {
                return new List<RagSearchResult>();
            }

            EnsureInitialized();

            onRagQueryStarted?.Invoke(query);

            if (_cache != null && _cache.IsReady)
            {
                var cacheTimer = System.Diagnostics.Stopwatch.StartNew();
                var (cachedResults, cacheMode) = await _cache.SearchAsync(query, ragConfig.topK, ragConfig.similarityThreshold, _embeddingClient);
                // An empty local answer is only authoritative when the vector DB itself is mirrored;
                // otherwise fall through to the live provider.
                if (cachedResults != null && (cachedResults.Count > 0 || _cache.MirrorsKnowledgeBase))
                {
                    Debug.Log($"[Latency] RAG '{query}' -> {cachedResults.Count} chunk(s) via local cache ({cacheMode}) in {cacheTimer.ElapsedMilliseconds} ms");
                    onRagResultsReceived?.Invoke(cachedResults);
                    onRagContextRetrieved?.Invoke(FormatContext(cachedResults));
                    return cachedResults;
                }
            }

            if (_embeddingClient == null)
            {
                Debug.LogError("[OpenAI.RAG] OpenAIEmbeddingClient could not be initialized.");
                if (reportFailure) throw new InvalidOperationException("[OpenAI.RAG] OpenAIEmbeddingClient could not be initialized.");
                return new List<RagSearchResult>();
            }

            var (embedding, embedErr) = await _embeddingClient.GetEmbeddingAsync(query);
            if (!string.IsNullOrEmpty(embedErr) || embedding == null)
            {
                Debug.LogWarning($"[OpenAI.RAG] Failed to generate embedding for query '{query}': {embedErr}");
                if (reportFailure) throw new InvalidOperationException($"[OpenAI.RAG] Failed to generate embedding for query '{query}': {embedErr}");
                return new List<RagSearchResult>();
            }

            if (_provider == null)
            {
                Debug.LogError("[OpenAI.RAG] Vector store provider could not be created.");
                if (reportFailure) throw new InvalidOperationException("[OpenAI.RAG] Vector store provider could not be created.");
                return new List<RagSearchResult>();
            }

            var (results, queryErr) = await _provider.QueryAsync(
                embedding,
                ragConfig.topK,
                ragConfig.similarityThreshold,
                null,
                ragConfig.GetEffectiveTenantFilter()
            );

            if (!string.IsNullOrEmpty(queryErr))
            {
                Debug.LogWarning($"[OpenAI.RAG] Vector store query returned error: {queryErr}");
                if (reportFailure) throw new InvalidOperationException($"[OpenAI.RAG] Vector store query returned error: {queryErr}");
                return new List<RagSearchResult>();
            }

            if (results == null)
            {
                results = new List<RagSearchResult>();
            }

            onRagResultsReceived?.Invoke(results);

            string formatted = FormatContext(results);
            onRagContextRetrieved?.Invoke(formatted);

            return results;
        }

        /// <summary>
        /// Formats a list of search results into a clean, structured context string with source citations
        /// and relevance scores, suitable for injection into LLM prompts or realtime context items.
        /// </summary>
        /// <param name="results">List of search results.</param>
        /// <returns>Formatted knowledge context text.</returns>
        public static string FormatContext(List<RagSearchResult> results)
        {
            if (results == null || results.Count == 0)
            {
                return "No relevant documentation or knowledge passages were found in the knowledge base.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("Relevant Knowledge Base Context:");
            for (int i = 0; i < results.Count; i++)
            {
                var res = results[i];
                var chunk = res.chunk;
                var source = !string.IsNullOrEmpty(chunk?.sourceName) ? chunk.sourceName : "Unknown Source";
                var index = chunk != null ? chunk.chunkIndex : i;
                var text = chunk?.text?.Trim() ?? string.Empty;

                sb.AppendLine($"[Reference {i + 1}: {source} (Chunk #{index}) | Score: {res.score:F2}]");
                sb.AppendLine(text);
                if (i < results.Count - 1)
                {
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                }
            }

            return sb.ToString().TrimEnd();
        }

        #endregion
    }
}
