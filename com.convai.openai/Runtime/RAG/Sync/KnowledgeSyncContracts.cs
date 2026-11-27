using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace OpenAI.RAG
{
    /// <summary>
    /// Who owns a record in the offline knowledge store.
    /// </summary>
    public enum RagRecordAuthority
    {
        /// <summary>
        /// The remote system of record owns it (manuals, machine data, specs). The device only mirrors it:
        /// every pull overwrites the local copy and records missing from a full snapshot are deleted.
        /// </summary>
        Remote = 0,

        /// <summary>
        /// The app owns it (notes, observations, readings captured on the device). Local writes win and are
        /// queued in a durable outbox that sinks push to your backend for backup. A pull never overwrites a
        /// record that still has an unpushed local change, so nothing captured offline is lost.
        /// </summary>
        Local = 1
    }

    /// <summary>Input handed to <see cref="IKnowledgeSyncSource.PullAsync"/>.</summary>
    public sealed class KnowledgePullRequest
    {
        /// <summary>Opaque cursor returned by the previous successful pull of this source (null on first run or full resync).</summary>
        public string Cursor;

        /// <summary>True when the caller wants everything (first run, manual full refresh, or tenant change).</summary>
        public bool FullResync;

        /// <summary>Active corporation/factory scope, or null when tenant filtering is off.</summary>
        public RagTenantFilter Tenant;
    }

    /// <summary>Output of <see cref="IKnowledgeSyncSource.PullAsync"/>.</summary>
    public sealed class KnowledgePullResult
    {
        /// <summary>Records that were created or changed. Chunk ids only need to be unique within the source.</summary>
        public List<DocumentChunk> Upserts = new List<DocumentChunk>();

        /// <summary>Ids (as used in <see cref="Upserts"/>) that were deleted remotely. Ignored when <see cref="IsFullSnapshot"/> is true.</summary>
        public List<string> DeletedIds = new List<string>();

        /// <summary>
        /// True when <see cref="Upserts"/> is the complete set of records for this source; anything the store holds
        /// for the source that is not in the list is removed (except Local-authority records with unpushed changes).
        /// </summary>
        public bool IsFullSnapshot;

        /// <summary>Cursor to hand back on the next pull (e.g. max updatedAt). Null keeps the previous cursor.</summary>
        public string NextCursor;

        /// <summary>Non-empty when the pull failed. The store is left untouched and the source is retried with backoff.</summary>
        public string Error;

        public static KnowledgePullResult Failed(string error) => new KnowledgePullResult { Error = string.IsNullOrEmpty(error) ? "unknown error" : error };
    }

    /// <summary>
    /// Pluggable pull source for the offline knowledge store. Implement this (or derive from
    /// <see cref="KnowledgeSyncSourceComponent"/>) to mirror any system into the local index: a vector DB,
    /// a REST API, a CMS, machine telemetry, scene data. Called on the Unity main thread.
    /// </summary>
    public interface IKnowledgeSyncSource
    {
        /// <summary>Stable namespace for this source's records (e.g. "kb", "machines"). Must be unique per store.</summary>
        string SourceId { get; }

        /// <summary>Who owns the records this source returns.</summary>
        RagRecordAuthority Authority { get; }

        /// <summary>Minimum seconds between pulls. Zero or negative uses <see cref="RagConfig.syncIntervalSeconds"/>.</summary>
        float PullIntervalSeconds { get; }

        /// <summary>Fetches new/changed records. Should not throw for network problems; return <see cref="KnowledgePullResult.Failed"/>.</summary>
        Task<KnowledgePullResult> PullAsync(KnowledgePullRequest request, CancellationToken cancellationToken);
    }

    /// <summary>A pending change to a Local-authority record, waiting to be pushed to the system of record.</summary>
    public sealed class KnowledgeOutboxItem
    {
        public enum OpKind : byte { Upsert = 0, Delete = 1 }

        /// <summary>Unique id of this operation (stable across retries; use it for server-side idempotency).</summary>
        public string OpId;
        public OpKind Kind;
        /// <summary>Source namespace of the record.</summary>
        public string SourceId;
        /// <summary>Record id within the source.</summary>
        public string RecordId;
        /// <summary>Current record contents for upserts (null for deletes). Embedding is included when available.</summary>
        public DocumentChunk Record;
        /// <summary>UTC time the change was made on the device.</summary>
        public DateTime ChangedAtUtc;
        /// <summary>How many push attempts have failed so far.</summary>
        public int Attempts;
    }

    /// <summary>Output of <see cref="IKnowledgeSyncSink.PushAsync"/>.</summary>
    public sealed class KnowledgePushResult
    {
        /// <summary>OpIds the backend stored. They are removed from the outbox.</summary>
        public List<string> AcceptedOpIds = new List<string>();

        /// <summary>OpIds the backend refused permanently (validation error). Dropped from the outbox with a warning; the local record is kept.</summary>
        public List<string> RejectedOpIds = new List<string>();

        /// <summary>Non-empty when the push failed transiently (offline, 5xx, timeout). Items not accepted/rejected are retried later.</summary>
        public string Error;
    }

    /// <summary>
    /// Pluggable push target used to back up Local-authority records to your system of record.
    /// Implement this (or derive from <see cref="KnowledgeSyncSinkComponent"/>). Called on the Unity main thread.
    /// </summary>
    public interface IKnowledgeSyncSink
    {
        /// <summary>Stable name, used to track which sinks already stored an outbox item.</summary>
        string SinkId { get; }

        /// <summary>True when this sink stores records from <paramref name="sourceId"/>.</summary>
        bool Accepts(string sourceId);

        /// <summary>Pushes a batch. Should not throw for network problems; set <see cref="KnowledgePushResult.Error"/>.</summary>
        Task<KnowledgePushResult> PushAsync(IReadOnlyList<KnowledgeOutboxItem> items, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Inspector-friendly base class for pull sources. Drop a subclass on any GameObject; a
    /// <see cref="RagConversationBridge"/> with <c>discoverSceneSyncPlugins</c> enabled picks it up automatically,
    /// or register it yourself with <see cref="RagLocalCache.AddSource"/>.
    /// </summary>
    public abstract class KnowledgeSyncSourceComponent : MonoBehaviour, IKnowledgeSyncSource
    {
        [Tooltip("Stable namespace for this source's records. Must be unique among sources.")]
        [SerializeField] protected string sourceId = "";

        [Tooltip("Remote: mirrored from the system of record. Local: the app owns these records and pushes changes up.")]
        [SerializeField] protected RagRecordAuthority authority = RagRecordAuthority.Remote;

        [Tooltip("Seconds between pulls. 0 uses RagConfig.syncIntervalSeconds.")]
        [SerializeField] protected float pullIntervalSeconds = 0f;

        public virtual string SourceId => string.IsNullOrWhiteSpace(sourceId) ? GetType().Name : sourceId.Trim();
        public virtual RagRecordAuthority Authority => authority;
        public virtual float PullIntervalSeconds => pullIntervalSeconds;

        /// <summary>
        /// Code-side setup. Call while the GameObject is inactive (or before OnEnable) so the source registers
        /// under its final id.
        /// </summary>
        public void Configure(string id, RagRecordAuthority recordAuthority, float intervalSeconds = 0f)
        {
            sourceId = id;
            authority = recordAuthority;
            pullIntervalSeconds = intervalSeconds;
        }

        protected virtual void OnEnable() => KnowledgeSyncPlugins.Add(this);
        protected virtual void OnDisable() => KnowledgeSyncPlugins.Remove(this);

        public abstract Task<KnowledgePullResult> PullAsync(KnowledgePullRequest request, CancellationToken cancellationToken);
    }

    /// <summary>Inspector-friendly base class for push sinks. See <see cref="KnowledgeSyncSourceComponent"/>.</summary>
    public abstract class KnowledgeSyncSinkComponent : MonoBehaviour, IKnowledgeSyncSink
    {
        [Tooltip("Stable sink name. Changing it re-pushes every pending outbox item to this sink.")]
        [SerializeField] protected string sinkId = "";

        [Tooltip("Source namespaces this sink backs up. Empty = every Local-authority source.")]
        [SerializeField] protected string[] sourceIds = Array.Empty<string>();

        public virtual string SinkId => string.IsNullOrWhiteSpace(sinkId) ? GetType().Name : sinkId.Trim();

        /// <summary>Code-side setup (call while the GameObject is inactive). Empty <paramref name="sources"/> = every Local source.</summary>
        public void Configure(string id, params string[] sources)
        {
            sinkId = id;
            sourceIds = sources ?? Array.Empty<string>();
        }

        protected virtual void OnEnable() => KnowledgeSyncPlugins.Add(this);
        protected virtual void OnDisable() => KnowledgeSyncPlugins.Remove(this);

        public virtual bool Accepts(string source)
        {
            if (sourceIds == null || sourceIds.Length == 0) return true;
            foreach (var s in sourceIds)
            {
                if (string.Equals(s?.Trim(), source, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public abstract Task<KnowledgePushResult> PushAsync(IReadOnlyList<KnowledgeOutboxItem> items, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Live set of enabled source/sink components. <see cref="RagConversationBridge"/> (with
    /// <c>discoverSceneSyncPlugins</c>) attaches everything here, including plugins enabled later.
    /// </summary>
    public static class KnowledgeSyncPlugins
    {
        private static readonly List<object> Enabled = new List<object>();

        public static event Action<object> Added;
        public static event Action<object> Removed;

        public static IReadOnlyList<object> All => Enabled;

        public static void Add(object plugin)
        {
            if (plugin == null || Enabled.Contains(plugin)) return;
            Enabled.Add(plugin);
            Added?.Invoke(plugin);
        }

        public static void Remove(object plugin)
        {
            if (plugin != null && Enabled.Remove(plugin)) Removed?.Invoke(plugin);
        }

#if UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForDomainReloadOff()
        {
            Enabled.Clear();
            Added = null;
            Removed = null;
        }
#endif
    }

    /// <summary>Summary of one sync pass, raised by <see cref="RagLocalCache.OnSyncCompleted"/>.</summary>
    public sealed class KnowledgeSyncReport
    {
        public DateTime CompletedAtUtc;
        public long ElapsedMs;
        public int SourcesPulled;
        public int SourcesFailed;
        public int RecordsUpserted;
        public int RecordsDeleted;
        public int OutboxPushed;
        public int OutboxRejected;
        public int OutboxPending;
        public int Embedded;
        public bool IndexChanged;
        public List<string> Errors = new List<string>();

        public override string ToString()
        {
            return $"pulled {SourcesPulled} source(s) ({SourcesFailed} failed), +{RecordsUpserted}/-{RecordsDeleted} record(s), " +
                   $"pushed {OutboxPushed} (rejected {OutboxRejected}, pending {OutboxPending}), embedded {Embedded} in {ElapsedMs} ms";
        }
    }
}
