using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OpenAI.RAG
{
    /// <summary>
    /// Durable on-device knowledge store behind <see cref="RagLocalCache"/>. Holds every mirrored and locally
    /// authored record (text + metadata + embedding), per-source pull cursors and the outbox of local changes
    /// waiting to be pushed. Thread-safe; Unity-free so it can be unit tested and used from worker threads.
    /// </summary>
    public sealed class OfflineKnowledgeStore
    {
        private const int FileMagic = 0x5254534B; // "KSTR"
        private const int FileVersion = 1;
        private const char KeySeparator = '\u001f';

        private sealed class StoredRecord
        {
            public string SourceId;
            public RagRecordAuthority Authority;
            public long UpdatedTicks;
            public RagIndexEntry Entry; // treated as immutable once stored; replaced, never edited
        }

        private sealed class SourceState
        {
            public string Cursor;
            public long LastPullTicks;
        }

        private sealed class OutboxOp
        {
            public string OpId;
            public KnowledgeOutboxItem.OpKind Kind;
            public string SourceId;
            public string RecordId;
            public long ChangedTicks;
            public int Attempts;
            public List<string> DoneSinks = new List<string>();
        }

        private readonly object _gate = new object();
        private readonly Dictionary<string, StoredRecord> _records = new Dictionary<string, StoredRecord>(StringComparer.Ordinal);
        private readonly Dictionary<string, SourceState> _sources = new Dictionary<string, SourceState>(StringComparer.Ordinal);
        private readonly Dictionary<string, OutboxOp> _outbox = new Dictionary<string, OutboxOp>(StringComparer.Ordinal); // by record key
        private long _revision;

        /// <summary>Incremented on every change to records (drives index rebuilds and saves).</summary>
        public long Revision { get { lock (_gate) return _revision; } }

        /// <summary>Incremented on any change at all, including cursors and outbox bookkeeping.</summary>
        public long PersistRevision { get; private set; }

        public int Count { get { lock (_gate) return _records.Count; } }

        public int PendingOutboxCount { get { lock (_gate) return _outbox.Count; } }

        private static string Key(string sourceId, string id) => sourceId + KeySeparator + id;

        // ------------------------------------------------------------------ pulls

        /// <summary>Applies a successful pull. Returns true when record contents changed.</summary>
        public bool ApplyPull(string sourceId, RagRecordAuthority authority, KnowledgePullResult result, out int upserted, out int deleted)
        {
            upserted = 0;
            deleted = 0;
            if (string.IsNullOrEmpty(sourceId) || result == null) return false;

            lock (_gate)
            {
                bool changed = false;
                long now = DateTime.UtcNow.Ticks;
                HashSet<string> seen = result.IsFullSnapshot ? new HashSet<string>(StringComparer.Ordinal) : null;

                if (result.Upserts != null)
                {
                    foreach (var chunk in result.Upserts)
                    {
                        if (chunk == null || string.IsNullOrWhiteSpace(chunk.text)) continue;
                        string id = string.IsNullOrWhiteSpace(chunk.id) ? DeriveId(chunk) : chunk.id.Trim();
                        string key = Key(sourceId, id);
                        seen?.Add(key);

                        // A local change that has not reached the backend yet always wins over the remote copy.
                        if (authority == RagRecordAuthority.Local && _outbox.ContainsKey(key)) continue;

                        _records.TryGetValue(key, out var existing);
                        var entry = ToEntry(chunk, id, existing?.Entry);
                        if (existing != null && SameContent(existing.Entry, entry)) continue;

                        _records[key] = new StoredRecord { SourceId = sourceId, Authority = authority, UpdatedTicks = now, Entry = entry };
                        upserted++;
                        changed = true;
                    }
                }

                if (result.IsFullSnapshot)
                {
                    var stale = new List<string>();
                    foreach (var kv in _records)
                    {
                        if (kv.Value.SourceId != sourceId || seen.Contains(kv.Key)) continue;
                        if (_outbox.ContainsKey(kv.Key)) continue; // unpushed local work is never dropped
                        stale.Add(kv.Key);
                    }
                    foreach (var k in stale) _records.Remove(k);
                    deleted += stale.Count;
                    changed |= stale.Count > 0;
                }
                else if (result.DeletedIds != null)
                {
                    foreach (var rawId in result.DeletedIds)
                    {
                        if (string.IsNullOrWhiteSpace(rawId)) continue;
                        string key = Key(sourceId, rawId.Trim());
                        if (_outbox.ContainsKey(key)) continue;
                        if (_records.Remove(key)) { deleted++; changed = true; }
                    }
                }

                if (!_sources.TryGetValue(sourceId, out var state)) _sources[sourceId] = state = new SourceState();
                if (result.NextCursor != null) state.Cursor = result.NextCursor;
                state.LastPullTicks = now;

                if (changed) _revision++;
                PersistRevision++;
                return changed;
            }
        }

        public string GetCursor(string sourceId)
        {
            lock (_gate) return _sources.TryGetValue(sourceId, out var s) ? s.Cursor : null;
        }

        /// <summary>UTC time of the last successful pull for <paramref name="sourceId"/> (MinValue if never).</summary>
        public DateTime GetLastPullUtc(string sourceId)
        {
            lock (_gate) return _sources.TryGetValue(sourceId, out var s) && s.LastPullTicks > 0 ? new DateTime(s.LastPullTicks, DateTimeKind.Utc) : DateTime.MinValue;
        }

        /// <summary>Every source namespace that has records or a cursor in the store.</summary>
        public List<string> KnownSourceIds()
        {
            lock (_gate)
            {
                var set = new HashSet<string>(_sources.Keys, StringComparer.Ordinal);
                foreach (var r in _records.Values) set.Add(r.SourceId);
                return new List<string>(set);
            }
        }

        /// <summary>Removes every record and cursor of a source (e.g. a plugin that was retired). Pending local changes are kept.</summary>
        public int PurgeSource(string sourceId)
        {
            lock (_gate)
            {
                var keys = new List<string>();
                foreach (var kv in _records)
                {
                    if (kv.Value.SourceId == sourceId && !_outbox.ContainsKey(kv.Key)) keys.Add(kv.Key);
                }
                foreach (var k in keys) _records.Remove(k);
                _sources.Remove(sourceId);
                if (keys.Count > 0) _revision++;
                PersistRevision++;
                return keys.Count;
            }
        }

        // ------------------------------------------------------------------ local writes

        /// <summary>Creates or replaces a Local-authority record and queues it for push. Visible to search after the next index swap (milliseconds).</summary>
        public void UpsertLocal(string sourceId, DocumentChunk chunk)
        {
            if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("sourceId is required", nameof(sourceId));
            if (chunk == null) throw new ArgumentNullException(nameof(chunk));
            if (string.IsNullOrWhiteSpace(chunk.text)) throw new ArgumentException("chunk.text is required", nameof(chunk));

            lock (_gate)
            {
                string id = string.IsNullOrWhiteSpace(chunk.id) ? Guid.NewGuid().ToString("N") : chunk.id.Trim();
                chunk.id = id;
                string key = Key(sourceId, id);
                _records.TryGetValue(key, out var existing);
                var entry = ToEntry(chunk, id, existing?.Entry);
                long now = DateTime.UtcNow.Ticks;
                _records[key] = new StoredRecord { SourceId = sourceId, Authority = RagRecordAuthority.Local, UpdatedTicks = now, Entry = entry };
                Enqueue(key, KnowledgeOutboxItem.OpKind.Upsert, sourceId, id, now);
                _revision++;
                PersistRevision++;
            }
        }

        /// <summary>Deletes a Local-authority record and queues the delete for push. Returns false if it did not exist.</summary>
        public bool DeleteLocal(string sourceId, string id)
        {
            if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(id)) return false;
            lock (_gate)
            {
                string key = Key(sourceId, id.Trim());
                if (!_records.Remove(key)) return false;
                Enqueue(key, KnowledgeOutboxItem.OpKind.Delete, sourceId, id.Trim(), DateTime.UtcNow.Ticks);
                _revision++;
                PersistRevision++;
                return true;
            }
        }

        /// <summary>Returns a copy of a stored record, or null.</summary>
        public DocumentChunk Get(string sourceId, string id)
        {
            lock (_gate)
            {
                return _records.TryGetValue(Key(sourceId, id), out var r) ? ToChunk(r.Entry, true) : null;
            }
        }

        private void Enqueue(string key, KnowledgeOutboxItem.OpKind kind, string sourceId, string id, long ticks)
        {
            // Coalesce: only the latest state of a record needs to be pushed. A fresh OpId means every sink stores it again.
            _outbox[key] = new OutboxOp
            {
                OpId = Guid.NewGuid().ToString("N"),
                Kind = kind,
                SourceId = sourceId,
                RecordId = id,
                ChangedTicks = ticks,
                Attempts = 0
            };
        }

        // ------------------------------------------------------------------ outbox

        /// <summary>Oldest-first pending changes that <paramref name="sinkId"/> has not stored yet and that it accepts.</summary>
        public List<KnowledgeOutboxItem> PeekOutbox(string sinkId, Func<string, bool> accepts, int max)
        {
            var list = new List<KnowledgeOutboxItem>();
            lock (_gate)
            {
                var ops = new List<OutboxOp>(_outbox.Values);
                ops.Sort((a, b) => a.ChangedTicks.CompareTo(b.ChangedTicks));
                foreach (var op in ops)
                {
                    if (list.Count >= max) break;
                    if (op.DoneSinks.Contains(sinkId)) continue;
                    if (accepts != null && !accepts(op.SourceId)) continue;

                    DocumentChunk record = null;
                    if (op.Kind == KnowledgeOutboxItem.OpKind.Upsert)
                    {
                        if (!_records.TryGetValue(Key(op.SourceId, op.RecordId), out var r)) continue;
                        record = ToChunk(r.Entry, true);
                    }

                    list.Add(new KnowledgeOutboxItem
                    {
                        OpId = op.OpId,
                        Kind = op.Kind,
                        SourceId = op.SourceId,
                        RecordId = op.RecordId,
                        Record = record,
                        ChangedAtUtc = new DateTime(op.ChangedTicks, DateTimeKind.Utc),
                        Attempts = op.Attempts
                    });
                }
            }
            return list;
        }

        /// <summary>
        /// Records the outcome of a push. An op leaves the outbox once every sink in <paramref name="requiredSinks"/>
        /// accepted it, or as soon as any sink rejects it permanently.
        /// </summary>
        public void CompleteOutbox(string sinkId, KnowledgePushResult result, IReadOnlyList<KnowledgeOutboxItem> attempted, Func<string, IList<string>> requiredSinksForSource)
        {
            if (result == null || attempted == null) return;
            lock (_gate)
            {
                var accepted = new HashSet<string>(result.AcceptedOpIds ?? new List<string>(), StringComparer.Ordinal);
                var rejected = new HashSet<string>(result.RejectedOpIds ?? new List<string>(), StringComparer.Ordinal);

                foreach (var item in attempted)
                {
                    string key = Key(item.SourceId, item.RecordId);
                    if (!_outbox.TryGetValue(key, out var op) || op.OpId != item.OpId) continue; // superseded by a newer local edit

                    if (rejected.Contains(op.OpId))
                    {
                        _outbox.Remove(key);
                        continue;
                    }

                    if (accepted.Contains(op.OpId))
                    {
                        if (!op.DoneSinks.Contains(sinkId)) op.DoneSinks.Add(sinkId);
                        var required = requiredSinksForSource(op.SourceId);
                        bool all = true;
                        foreach (var s in required)
                        {
                            if (!op.DoneSinks.Contains(s)) { all = false; break; }
                        }
                        if (all) _outbox.Remove(key);
                    }
                    else
                    {
                        op.Attempts++;
                    }
                }
                PersistRevision++;
            }
        }

        // ------------------------------------------------------------------ embeddings

        /// <summary>Records with text but no vector (e.g. local notes, REST data). Returns (sourceId, id, text).</summary>
        public List<(string sourceId, string id, string text)> GetMissingEmbeddings(int max)
        {
            var list = new List<(string, string, string)>();
            lock (_gate)
            {
                foreach (var r in _records.Values)
                {
                    if (list.Count >= max) break;
                    if (r.Entry.vector == null || r.Entry.vector.Length == 0) list.Add((r.SourceId, r.Entry.id, r.Entry.text));
                }
            }
            return list;
        }

        /// <summary>Attaches an embedding if the record still has the same text it was computed from.</summary>
        public bool SetEmbedding(string sourceId, string id, string text, float[] vector)
        {
            if (vector == null || vector.Length == 0) return false;
            lock (_gate)
            {
                string key = Key(sourceId, id);
                if (!_records.TryGetValue(key, out var r) || r.Entry.text != text) return false;
                var copy = Clone(r.Entry);
                copy.vector = (float[])vector.Clone();
                RagLocalIndex.Normalize(copy.vector);
                _records[key] = new StoredRecord { SourceId = r.SourceId, Authority = r.Authority, UpdatedTicks = r.UpdatedTicks, Entry = copy };
                _revision++;
                PersistRevision++;
                return true;
            }
        }

        // ------------------------------------------------------------------ index & persistence

        /// <summary>Snapshot of all entries for building a <see cref="RagLocalIndex"/>. Entries are shared read-only.</summary>
        public List<RagIndexEntry> SnapshotEntries(out long revision)
        {
            lock (_gate)
            {
                revision = _revision;
                var list = new List<RagIndexEntry>(_records.Count);
                foreach (var r in _records.Values) list.Add(r.Entry);
                return list;
            }
        }

        /// <summary>Writes the store atomically (temp file, then replace).</summary>
        public void Save(string path, string fingerprint)
        {
            byte[] bytes;
            lock (_gate)
            {
                using (var ms = new MemoryStream())
                using (var w = new BinaryWriter(ms, Encoding.UTF8))
                {
                    w.Write(FileMagic);
                    w.Write(FileVersion);
                    w.Write(fingerprint ?? string.Empty);
                    w.Write(_outbox.Count); // read by PeekPendingOutbox without parsing the rest

                    w.Write(_sources.Count);
                    foreach (var kv in _sources)
                    {
                        w.Write(kv.Key);
                        WriteNullable(w, kv.Value.Cursor);
                        w.Write(kv.Value.LastPullTicks);
                    }

                    w.Write(_records.Count);
                    foreach (var r in _records.Values)
                    {
                        w.Write(r.SourceId);
                        w.Write((byte)r.Authority);
                        w.Write(r.UpdatedTicks);
                        var e = r.Entry;
                        w.Write(e.id ?? string.Empty);
                        w.Write(e.documentId ?? string.Empty);
                        w.Write(e.sourceName ?? string.Empty);
                        w.Write(e.chunkIndex);
                        w.Write(e.text ?? string.Empty);
                        w.Write(e.metadataJson ?? string.Empty);
                        w.Write(e.corporationCode ?? string.Empty);
                        w.Write(e.factoryCode ?? string.Empty);
                        w.Write(e.machineName ?? string.Empty);
                        w.Write(e.tags ?? string.Empty);
                        w.Write(e.documentSummary ?? string.Empty);
                        int vl = e.vector != null ? e.vector.Length : 0;
                        w.Write(vl);
                        for (int d = 0; d < vl; d++) w.Write(e.vector[d]);
                    }

                    w.Write(_outbox.Count);
                    foreach (var op in _outbox.Values)
                    {
                        w.Write(op.OpId);
                        w.Write((byte)op.Kind);
                        w.Write(op.SourceId);
                        w.Write(op.RecordId);
                        w.Write(op.ChangedTicks);
                        w.Write(op.Attempts);
                        w.Write(op.DoneSinks.Count);
                        foreach (var s in op.DoneSinks) w.Write(s);
                    }
                    w.Flush();
                    bytes = ms.ToArray();
                }
            }

            lock (FileGate) // background saves and the synchronous pause/quit flush never interleave
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null); return; }
                    catch (PlatformNotSupportedException) { }
                    catch (IOException) { }
                }
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
        }

        private static readonly object FileGate = new object();

        /// <summary>
        /// Loads a store written by <see cref="Save"/>. Returns null when the file is missing, corrupt, from another
        /// version, or its fingerprint does not match.
        /// </summary>
        public static OfflineKnowledgeStore Load(string path, string fingerprint)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var r = new BinaryReader(fs, Encoding.UTF8))
                {
                    if (r.ReadInt32() != FileMagic || r.ReadInt32() != FileVersion) return null;
                    if (r.ReadString() != (fingerprint ?? string.Empty)) return null;
                    r.ReadInt32(); // pending outbox count (header copy)

                    var store = new OfflineKnowledgeStore();
                    int sources = r.ReadInt32();
                    if (sources < 0 || sources > 10000) return null;
                    for (int i = 0; i < sources; i++)
                    {
                        string id = r.ReadString();
                        store._sources[id] = new SourceState { Cursor = ReadNullable(r), LastPullTicks = r.ReadInt64() };
                    }

                    int count = r.ReadInt32();
                    if (count < 0 || count > 2000000) return null;
                    for (int i = 0; i < count; i++)
                    {
                        var rec = new StoredRecord
                        {
                            SourceId = r.ReadString(),
                            Authority = (RagRecordAuthority)r.ReadByte(),
                            UpdatedTicks = r.ReadInt64(),
                            Entry = new RagIndexEntry
                            {
                                id = r.ReadString(),
                                documentId = r.ReadString(),
                                sourceName = r.ReadString(),
                                chunkIndex = r.ReadInt32(),
                                text = r.ReadString(),
                                metadataJson = r.ReadString(),
                                corporationCode = r.ReadString(),
                                factoryCode = r.ReadString(),
                                machineName = r.ReadString(),
                                tags = r.ReadString(),
                                documentSummary = r.ReadString()
                            }
                        };
                        int vl = r.ReadInt32();
                        if (vl < 0 || vl > 65536) return null;
                        if (vl > 0)
                        {
                            rec.Entry.vector = new float[vl];
                            for (int d = 0; d < vl; d++) rec.Entry.vector[d] = r.ReadSingle();
                        }
                        store._records[Key(rec.SourceId, rec.Entry.id)] = rec;
                    }

                    int ops = r.ReadInt32();
                    if (ops < 0 || ops > 2000000) return null;
                    for (int i = 0; i < ops; i++)
                    {
                        var op = new OutboxOp
                        {
                            OpId = r.ReadString(),
                            Kind = (KnowledgeOutboxItem.OpKind)r.ReadByte(),
                            SourceId = r.ReadString(),
                            RecordId = r.ReadString(),
                            ChangedTicks = r.ReadInt64(),
                            Attempts = r.ReadInt32()
                        };
                        int done = r.ReadInt32();
                        if (done < 0 || done > 1000) return null;
                        for (int d = 0; d < done; d++) op.DoneSinks.Add(r.ReadString());
                        store._outbox[Key(op.SourceId, op.RecordId)] = op;
                    }

                    store._revision = 1;
                    return store;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Number of unpushed local changes in a store file regardless of its fingerprint (-1 if unreadable).
        /// Used so cleanup never deletes another tenant's unsynced work.
        /// </summary>
        public static int PeekPendingOutbox(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var r = new BinaryReader(fs, Encoding.UTF8))
                {
                    if (r.ReadInt32() != FileMagic || r.ReadInt32() != FileVersion) return -1;
                    r.ReadString();
                    return r.ReadInt32();
                }
            }
            catch (Exception)
            {
                return -1;
            }
        }

        // ------------------------------------------------------------------ helpers

        private static RagIndexEntry ToEntry(DocumentChunk c, string id, RagIndexEntry previous)
        {
            c.HydrateTenantFromMetadataJson();
            float[] vector = null;
            if (c.embedding != null && c.embedding.Length > 0)
            {
                vector = (float[])c.embedding.Clone(); // never mutate caller-owned (or ScriptableObject) arrays
                RagLocalIndex.Normalize(vector);
            }
            else if (previous != null && previous.vector != null && previous.text == c.text)
            {
                vector = previous.vector; // text unchanged: keep the embedding we already paid for
            }

            return new RagIndexEntry
            {
                id = id,
                documentId = c.documentId ?? string.Empty,
                sourceName = c.sourceName ?? string.Empty,
                chunkIndex = c.chunkIndex,
                text = c.text,
                metadataJson = c.metadataJson ?? string.Empty,
                corporationCode = c.corporationCode ?? string.Empty,
                factoryCode = c.factoryCode ?? string.Empty,
                machineName = c.machineName ?? string.Empty,
                tags = c.tags ?? string.Empty,
                documentSummary = c.documentSummary ?? string.Empty,
                vector = vector
            };
        }

        private static DocumentChunk ToChunk(RagIndexEntry e, bool includeVector)
        {
            return new DocumentChunk(e.id, e.documentId, e.sourceName, e.chunkIndex, e.text,
                includeVector && e.vector != null ? (float[])e.vector.Clone() : null,
                e.metadataJson, e.corporationCode, e.factoryCode, e.tags, e.documentSummary, e.machineName);
        }

        private static RagIndexEntry Clone(RagIndexEntry e)
        {
            return new RagIndexEntry
            {
                id = e.id, documentId = e.documentId, sourceName = e.sourceName, chunkIndex = e.chunkIndex, text = e.text,
                metadataJson = e.metadataJson, corporationCode = e.corporationCode, factoryCode = e.factoryCode,
                machineName = e.machineName, tags = e.tags, documentSummary = e.documentSummary, vector = e.vector
            };
        }

        private static bool SameContent(RagIndexEntry a, RagIndexEntry b)
        {
            if (a.text != b.text || a.sourceName != b.sourceName || a.documentId != b.documentId || a.chunkIndex != b.chunkIndex
                || a.metadataJson != b.metadataJson || a.corporationCode != b.corporationCode || a.factoryCode != b.factoryCode
                || a.machineName != b.machineName || a.tags != b.tags || a.documentSummary != b.documentSummary)
                return false;
            if (ReferenceEquals(a.vector, b.vector)) return true;
            if (a.vector == null || b.vector == null || a.vector.Length != b.vector.Length) return false;
            for (int i = 0; i < a.vector.Length; i++)
            {
                if (Math.Abs(a.vector[i] - b.vector[i]) > 1e-6f) return false;
            }
            return true;
        }

        private static string DeriveId(DocumentChunk c)
        {
            string doc = string.IsNullOrWhiteSpace(c.documentId) ? (c.sourceName ?? "doc") : c.documentId;
            return doc + "#" + c.chunkIndex;
        }

        private static void WriteNullable(BinaryWriter w, string s)
        {
            w.Write(s != null);
            if (s != null) w.Write(s);
        }

        private static string ReadNullable(BinaryReader r)
        {
            return r.ReadBoolean() ? r.ReadString() : null;
        }
    }
}
