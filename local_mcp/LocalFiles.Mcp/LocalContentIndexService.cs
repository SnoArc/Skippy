using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace LocalFiles.Mcp
{
    public sealed class ContentIndexStatus
    {
        public string State { get; set; }           // idle | indexing
        public long IndexedDocs { get; set; }
        public long PendingDocs { get; set; }
        public long SkippedNoTextLayer { get; set; }
        public long SkippedEncrypted { get; set; }
        public long SkippedCloudOnly { get; set; }
        public long SkippedCorrupt { get; set; }
        public long LastUpdatedUtcMs { get; set; }
        public double Progress { get; set; }
        public int ProcessedThisRun { get; set; }
        public int TotalThisRun { get; set; }
        public string SqliteVersion { get; set; }
        public string TokenizerVersion { get; set; }
        public string CurrentFile { get; set; }      // file being extracted now (name only)
        public int Workers { get; set; }
    }

    public sealed class ContentSearchHit
    {
        public string FullPath { get; set; }
        public string Name { get; set; }
        public string Extension { get; set; }
        public long SizeBytes { get; set; }
        public long ModifiedUtcMs { get; set; }
        public string Snippet { get; set; }
        public bool IsCloudOnly { get; set; }
        public string CloudWarning { get; set; }
    }

    public sealed class ContentSearchResult
    {
        public int TotalCount { get; set; }
        public long ElapsedMs { get; set; }
        public bool Indexing { get; set; }
        public double Progress { get; set; }
        public int StalePending { get; set; }
        public long SkippedNoTextLayer { get; set; }
        public long SkippedEncrypted { get; set; }
        public long SkippedCloudOnly { get; set; }
        public long SkippedUnsupported { get; set; }
        public List<ContentSearchHit> Items { get; set; } = new List<ContentSearchHit>();
    }

    /// <summary>
    /// Option B local content index (`local_content.db`):
    ///   - Contentless FTS5 (content='', contentless_delete=1, detail=full) + Bigram FTS5 (2-char JP terms)
    ///   - Startup SQLite >= 3.43 & contentless_delete=1 self-check + tokenizer_version auto-rebuild
    ///   - Zero file opens on unchanged files; live cloud-only check before every open
    ///   - Sandboxed --extract-worker in Win32 Job Object with 2-tier timeout retry
    ///   - Full 4-table purge + PRAGMA wal_checkpoint(TRUNCATE) + secure_delete=ON
    ///   - Prompt-injection-safe untrusted snippet wrapper & transparent skip counts
    /// </summary>
    public sealed class LocalContentIndexService : IDisposable
    {
        private const int FirstTimeoutMs = 10_000, SecondTimeoutMs = 60_000, StopReadingAfterMs = 40_000;

        /// <summary>How often a file is tried until it changes. Only a file that was opened and is unreadable is final at once.</summary>
        private static int MaxTries(string reason) =>
            reason == "timeout" ? 2 : reason == "locked" || reason == "crashed" ? 3 : 1;

        private static bool TryAgain(TombstoneRow ts) => ts.Reason == "cloud_only" || ts.RetryCount < MaxTries(ts.Reason);

        private static int CountTry(string reason, int priorTries) => MaxTries(reason) > 1 ? priorTries + 1 : 2;

        /// <summary>The second, last try after a timeout has more time, and keeps the pages it could read instead of nothing.</summary>
        internal static ExtractRequest RequestFor(ContentCandidateRow row, bool secondTry) => new ExtractRequest
        {
            Path = row.FullPath, Ext = row.Ext, MaxPages = MaxPagesFor(row), MaxChars = 2_000_000,
            StopAfterMs = secondTry ? StopReadingAfterMs : 0,
        };

        private static int ExtractPriority(string ext)
        {
            switch ((ext ?? "").TrimStart('.').ToUpperInvariant())
            {
                case "DOCX": return 0;
                case "XLSX": case "XLS": return 1;
                case "TXT": case "MD": case "CSV": return 2;
                case "DXF": return 3;
                default: return 4; // PDF
            }
        }

        /// <summary>When true, searches never extract pending documents on the fly (no surprise disk work).</summary>
        public bool ManualRefreshOnly { get; set; }
        public const string CurrentTokenizerVersion = "v10-nfkc-cjk-bigram-trigram-1";

        private static readonly HashSet<string> IndexableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PDF", "DOCX", "XLSX", "XLS", "TXT", "CSV", "MD", "DXF",
        };

        private static readonly HashSet<string> SecretExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pem", ".key", ".pfx", ".p12", ".ppk", ".kdbx", ".rdp",
        };

        private readonly string _contentDbPath;
        private readonly LocalMcpConfig _config;
        private readonly LocalPathGuard _guard;
        private readonly LocalIndexService _index;
        private readonly string _writeMutexName;
        private readonly SandboxedExtractClient _extractor;

        private volatile bool _isIndexing;
        private double _progress;
        private int _processedThisRun;
        private int _totalThisRun;
        private volatile string _currentFile;
        private int _workersThisRun;
        private readonly bool _forceInProcess;
        private long _filesOpenedCount;
        private string _sqliteVersion = "";

        public LocalContentIndexService(
            string contentDbPath,
            LocalMcpConfig config,
            LocalPathGuard guard,
            LocalIndexService index,
            bool forceInProcessExtractor = false)
        {
            _contentDbPath = string.IsNullOrWhiteSpace(contentDbPath) ? LocalMcpConfig.DefaultContentDbPath : contentDbPath;
            _config = config ?? new LocalMcpConfig();
            _guard = guard ?? new LocalPathGuard(_config);
            _index = index ?? throw new ArgumentNullException(nameof(index));
            _writeMutexName = ComputeLocalMutexName(_contentDbPath);
            _forceInProcess = forceInProcessExtractor;
            _extractor = new SandboxedExtractClient(forceInProcess: forceInProcessExtractor);

            LocalMcpConfig.EnsurePrivateDataDir(Path.GetDirectoryName(_contentDbPath));
            InitializeAndVerifySchema();
        }

        public string ContentDbPath => _contentDbPath;
        public bool IsIndexing => _isIndexing;
        public long FilesOpenedCount => Interlocked.Read(ref _filesOpenedCount);

        /// <summary>C8: worker states that say nothing about the file itself.</summary>
        internal static bool IsTransientExtractStatus(string status) =>
            status == "sandbox_unavailable" || status == "busy" || status == "missing";   // missing: moved or unplugged since the list was made

        /// <summary>The file can be opened, but it has no text to search (any more): its old text must go.</summary>
        private static bool HasNoReadableText(string reason) =>
            reason == "encrypted" || reason == "no_text_layer" || reason == "corrupt" || reason == "unsupported";

        private static string FailureReason(string status, bool timedOut) =>
            timedOut ? "timeout" : status == "ok" ? "no_text_layer" : status ?? "corrupt";

        public static bool IsSecretFilename(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return false;
            string name = Path.GetFileName(fullPath);
            // Exclude Office lock files (~$見積書.xlsx) and in-progress downloads from content indexing
            if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
            string ext = Path.GetExtension(name);
            if (SecretExtensions.Contains(ext)) return true;
            if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.Equals("credentials.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("mcp_config.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("local_mcp_config.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".npmrc", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".pypirc", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".git-credentials", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("web.config", StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.IndexOf("secret", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }

        private static string ComputeLocalMutexName(string dbPath)
        {
            string full = Path.GetFullPath(dbPath).ToLowerInvariant();
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(full));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2", CultureInfo.InvariantCulture));
                return @"Local\Skippy_LocalContent_" + sb;
            }
        }

        private SqliteConnection OpenConnection(bool readOnly = false)
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = _contentDbPath,
                Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            };
            var conn = new SqliteConnection(csb.ToString());
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = readOnly
                    ? "PRAGMA busy_timeout=5000;"
                    : "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA secure_delete=ON; PRAGMA busy_timeout=5000;";
                cmd.ExecuteNonQuery();
            }
            return conn;
        }

        private void InitializeAndVerifySchema()
        {
            WithWriteMutex(TimeSpan.FromSeconds(15), () =>
            {
                using (var conn = OpenConnection())
                {
                    // Verify SQLite >= 3.43 (required for FTS5 contentless_delete=1, v10 #15)
                    using (var verCmd = conn.CreateCommand())
                    {
                        verCmd.CommandText = "SELECT sqlite_version();";
                        _sqliteVersion = Convert.ToString(verCmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
                    }
                    if (!IsSqliteVersionAtLeast(_sqliteVersion, 3, 43))
                        throw new NotSupportedException($"SQLite 3.43+ が必要ですが、検出されたバージョンは {_sqliteVersion} です。");

                    CreateTables(conn);

                    // Verify tokenizer_version matches; auto-rebuild cleanly on mismatch!
                    string storedTok = GetMeta(conn, "tokenizer_version");
                    if (!string.IsNullOrEmpty(storedTok) && !string.Equals(storedTok, CurrentTokenizerVersion, StringComparison.Ordinal))
                    {
                        DropAndRecreateAllTables(conn);
                    }
                    SetMeta(conn, "tokenizer_version", CurrentTokenizerVersion);
                }
            });
        }

        private static bool IsSqliteVersionAtLeast(string version, int minMajor, int minMinor)
        {
            var parts = (version ?? "").Split('.');
            if (parts.Length < 2) return false;
            return int.TryParse(parts[0], out int maj) && int.TryParse(parts[1], out int min) &&
                   (maj > minMajor || (maj == minMajor && min >= minMinor));
        }

        private static void CreateTables(SqliteConnection conn)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS meta (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS doc_map (
    doc_id        INTEGER PRIMARY KEY AUTOINCREMENT,
    volume_guid   TEXT NOT NULL,
    rel_path_key  TEXT NOT NULL,
    file_id_blob  BLOB,
    full_path     TEXT NOT NULL,
    ext           TEXT NOT NULL,
    size_bytes    INTEGER NOT NULL,
    modified_utc  INTEGER NOT NULL,
    is_cloud_only INTEGER NOT NULL DEFAULT 0,
    truncated     INTEGER NOT NULL DEFAULT 0,
    indexed_utc   INTEGER NOT NULL,
    UNIQUE(volume_guid, rel_path_key)
);

CREATE UNIQUE INDEX IF NOT EXISTS idx_doc_map_fid ON doc_map(volume_guid, file_id_blob) WHERE file_id_blob IS NOT NULL;

CREATE VIRTUAL TABLE IF NOT EXISTS body_trigram USING fts5(
    content,
    tokenize='trigram',
    content='',
    contentless_delete=1,
    detail=full
);

CREATE VIRTUAL TABLE IF NOT EXISTS body_bigram USING fts5(
    content,
    tokenize='ascii',
    content='',
    contentless_delete=1
);

CREATE TABLE IF NOT EXISTS skip_tombstones (
    volume_guid  TEXT NOT NULL,
    rel_path_key TEXT NOT NULL,
    size_bytes   INTEGER NOT NULL,
    modified_utc INTEGER NOT NULL,
    reason       TEXT NOT NULL,
    retry_count  INTEGER NOT NULL DEFAULT 0,
    updated_utc  INTEGER NOT NULL,
    PRIMARY KEY (volume_guid, rel_path_key)
);
";
                cmd.ExecuteNonQuery();
            }

            // Phase 2.5 migration: add `truncated` column to existing local_content.db files without forcing a rebuild.
            // Mark pre-migration >= 10 MB PDFs as truncated=1 conservatively so Stage 0.5 never falsely prunes them.
            bool hasTruncated = false;
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA table_info(doc_map);";
                using (var r = pragma.ExecuteReader())
                    while (r.Read())
                        if (string.Equals(r.GetString(1), "truncated", StringComparison.OrdinalIgnoreCase)) { hasTruncated = true; break; }
            }
            if (!hasTruncated)
            {
                using (var alt = conn.CreateCommand())
                {
                    alt.CommandText = @"
ALTER TABLE doc_map ADD COLUMN truncated INTEGER NOT NULL DEFAULT 0;
UPDATE doc_map SET truncated = 1 WHERE UPPER(ext) = 'PDF' AND size_bytes >= 10485760;";
                    alt.ExecuteNonQuery();
                }
            }

            // Word headers / footers and decoded DXF texts are indexed since extraction revision 2: read those files again
            // (until then "truncated" makes a pipeline open them instead of trusting the old text).
            if (GetMetaLong(conn, "extract_rev") < 2)
            {
                using (var tx = conn.BeginTransaction())
                {
                    using (var up = conn.CreateCommand())
                    {
                        up.Transaction = tx;
                        up.CommandText = @"
UPDATE doc_map SET truncated = 1, modified_utc = modified_utc - 1 WHERE UPPER(ext) IN ('DOCX', 'DXF');
DELETE FROM skip_tombstones WHERE reason = 'missing' OR (reason = 'no_text_layer' AND LOWER(rel_path_key) LIKE '%.docx');
INSERT INTO meta(key, value) VALUES ('extract_rev', '2') ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
                        up.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
            }
            ForgetWrongFailures(conn);
        }

        /// <summary>Until extraction revision 3 a stopped reader or a timeout marked readable files as damaged, for good: read them again.</summary>
        private static void ForgetWrongFailures(SqliteConnection conn)
        {
            if (GetMetaLong(conn, "extract_rev") >= 3) return;
            using (var tx = conn.BeginTransaction())
            {
                using (var up = conn.CreateCommand())
                {
                    up.Transaction = tx;
                    up.CommandText = @"
DELETE FROM skip_tombstones WHERE reason IN ('corrupt', 'timeout');
INSERT INTO meta(key, value) VALUES ('extract_rev', '3') ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
                    up.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }

        private static void DropAndRecreateAllTables(SqliteConnection conn)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
DROP TABLE IF EXISTS body_trigram;
DROP TABLE IF EXISTS body_bigram;
DROP TABLE IF EXISTS doc_map;
DROP TABLE IF EXISTS skip_tombstones;";
                cmd.ExecuteNonQuery();
            }
            CreateTables(conn);
            using (var cp = conn.CreateCommand())
            {
                cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                cp.ExecuteNonQuery();
            }
        }

        // One run at a time: a rebuild in the middle of a refresh emptied the tables the refresh was filling.
        private readonly SemaphoreSlim _oneRun = new SemaphoreSlim(1, 1);

        public Task<ContentIndexStatus> RebuildAsync(CancellationToken ct)
        {
            return Task.Run(async () =>
            {
                await _oneRun.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                WithWriteMutex(TimeSpan.FromSeconds(15), () =>
                {
                    using (var conn = OpenConnection())
                    {
                        DropAndRecreateAllTables(conn);
                        SetMeta(conn, "tokenizer_version", CurrentTokenizerVersion);
                    }
                });
                }
                finally { _oneRun.Release(); }
                return await RefreshIncrementalAsync(ct).ConfigureAwait(false);
            }, ct);
        }

        /// <summary>
        /// Incremental content indexing:
        ///   - Purges deleted, private, hardlink-private, or secret files from ALL 4 tables + wal_checkpoint(TRUNCATE)
        ///   - Marks newly cloud-only docs without downloading them
        ///   - Extracts ONLY new or modified files (unchanged files are NEVER opened!)
        ///   - Supports 2-tier timeout retry (10 s, then once 60 s keeping what was read, before permanent skip until modified)
        /// </summary>
        public Task<ContentIndexStatus> RefreshIncrementalAsync(
            CancellationToken ct,
            int maxFilesThisRun = int.MaxValue,
            int maxWallMs = int.MaxValue,
            Func<bool> shouldPause = null)
        {
            return Task.Run(() =>
            {
                bool isQueryTimeBudget = maxWallMs < int.MaxValue;
                if (!_oneRun.Wait(isQueryTimeBudget ? 0 : Timeout.Infinite, ct)) return GetStatus();   // a search does not wait for a run of hours
                _isIndexing = true;
                _progress = 0.0;
                var wallSw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var candidates = _index.ListContentCandidates(IndexableExtensions);
                    var privateFileIds = _index.GetPrivateFileIds(); // ONE read-only query (never per-candidate!)
                    var candidateByKey = new Dictionary<string, ContentCandidateRow>(StringComparer.Ordinal);
                    foreach (var c in candidates)
                        candidateByKey[MakeCompositeKey(c.VolumeGuid, c.RelPathKey)] = c;

                    bool IsHardlinkPrivFast(string vg, byte[] fid) =>
                        privateFileIds.Count > 0 && fid != null && fid.Length > 0 &&
                        privateFileIds.Contains(vg + ":" + Convert.ToBase64String(fid));

                    bool anyPurged = false;
                    var toExtract = new List<(ContentCandidateRow Row, int PriorRetries)>();

                    WithWriteMutex(TimeSpan.FromSeconds(10), () =>
                    {
                        using (var conn = OpenConnection())
                        {
                            var existingDocs = LoadExistingDocs(conn);
                            var tombstones = LoadTombstones(conn);

                            // M7: tombstones of files that are no longer candidates (deleted / moved away) were kept forever.
                            var staleTs = tombstones.Where(kv => !candidateByKey.ContainsKey(kv.Key)).Select(kv => kv.Value).ToList();
                            if (staleTs.Count > 0)
                            {
                                using (var pt = conn.BeginTransaction())
                                using (var del = conn.CreateCommand())
                                {
                                    del.Transaction = pt;
                                    del.CommandText = "DELETE FROM skip_tombstones WHERE volume_guid = $vg AND rel_path_key = $rpk;";
                                    var pv = del.Parameters.Add("$vg", SqliteType.Text);
                                    var pr = del.Parameters.Add("$rpk", SqliteType.Text);
                                    foreach (var ts in staleTs) { pv.Value = ts.VolumeGuid; pr.Value = ts.RelPathKey; del.ExecuteNonQuery(); }
                                    pt.Commit();
                                }
                                foreach (var ts in staleTs) tombstones.Remove(MakeCompositeKey(ts.VolumeGuid, ts.RelPathKey));
                            }

                            // Track NTFS/ReFS (volume_guid, file_id_blob) already indexed so hardlinks are extracted ONCE!
                            var existingByFileId = new Dictionary<string, DocRow>(StringComparer.Ordinal);
                            foreach (var d in existingDocs.Values)
                            {
                                if (d.FileIdBlob != null && d.FileIdBlob.Length > 0)
                                    existingByFileId[d.VolumeGuid + ":" + Convert.ToBase64String(d.FileIdBlob)] = d;
                            }
                            var scheduledFileIds = new HashSet<string>(StringComparer.Ordinal);

                            // 1. Purge rows missing from local_index.db OR now inside privatePaths / secret filenames
                            var purgeIds = new List<(long DocId, string Vg, string Rpk)>();
                            foreach (var kv in existingDocs)
                            {
                                var doc = kv.Value;
                                bool exists = candidateByKey.TryGetValue(kv.Key, out var cand);
                                bool isPriv = !exists || _guard.IsPrivatePath(cand.FullPath, resolveLinks: true) ||
                                              IsSecretFilename(cand.FullPath) ||
                                              IsHardlinkPrivFast(cand.VolumeGuid, cand.FileIdBlob);
                                if (isPriv)
                                {
                                    purgeIds.Add((doc.DocId, doc.VolumeGuid, doc.RelPathKey));
                                }
                            }

                            if (purgeIds.Count > 0)
                            {
                                PurgeDocsAndTombstones(conn, purgeIds);
                                anyPurged = true;
                            }

                            // 2. Determine which candidates need extraction
                            var absentVolumes = _index.GetAbsentVolumes();
                            foreach (var c in candidates)
                            {
                                if (ct.IsCancellationRequested) break;
                                if (absentVolumes.Contains(c.VolumeGuid)) continue;   // unplugged drive: read when it is back
                                if (_guard.IsPrivatePath(c.FullPath, resolveLinks: true) || IsSecretFilename(c.FullPath) ||
                                    IsHardlinkPrivFast(c.VolumeGuid, c.FileIdBlob))
                                    continue;

                                string ck = MakeCompositeKey(c.VolumeGuid, c.RelPathKey);

                                // Live cloud-only check right before scheduling (NEVER download cloud-only files!)
                                bool liveCloud = Win32Native.IsLiveCloudOnly(c.FullPath);
                                if (liveCloud)
                                {
                                    if (existingDocs.TryGetValue(ck, out var oldDoc) && !oldDoc.IsCloudOnly)
                                        MarkDocCloudOnly(conn, oldDoc.DocId, true);
                                    UpsertTombstone(conn, c.VolumeGuid, c.RelPathKey, c.SizeBytes, c.ModifiedUtcMs, "cloud_only", 1);
                                    continue;
                                }

                                // Already indexed and completely unchanged -> ZERO file opens!
                                if (existingDocs.TryGetValue(ck, out var curDoc) &&
                                    curDoc.SizeBytes == c.SizeBytes &&
                                    curDoc.ModifiedUtcMs == c.ModifiedUtcMs)
                                {
                                    if (curDoc.IsCloudOnly) MarkDocCloudOnly(conn, curDoc.DocId, false);
                                    continue;
                                }

                                // NTFS/ReFS hardlink dedup: if another path for this exact inode is already indexed or queued, don't extract twice!
                                if (c.FileIdBlob != null && c.FileIdBlob.Length > 0)
                                {
                                    string fidKey = c.VolumeGuid + ":" + Convert.ToBase64String(c.FileIdBlob);
                                    if (existingByFileId.TryGetValue(fidKey, out var hlDoc) &&
                                        hlDoc.SizeBytes == c.SizeBytes && hlDoc.ModifiedUtcMs == c.ModifiedUtcMs)
                                        continue;
                                    if (!scheduledFileIds.Add(fidKey))
                                        continue;
                                }

                                // Check tombstone: skip permanent failures until file changes; retry timeout ONCE;
                                // ALWAYS re-try files that were previously cloud_only and are NOW hydrated!
                                int priorRetries = 0;
                                if (tombstones.TryGetValue(ck, out var ts) &&
                                    ts.SizeBytes == c.SizeBytes &&
                                    ts.ModifiedUtcMs == c.ModifiedUtcMs)
                                {
                                    if (!TryAgain(ts)) continue;
                                    if (ts.Reason != "cloud_only") priorRetries = ts.RetryCount;
                                }

                                toExtract.Add((c, priorRetries));
                            }

                            if (anyPurged)
                                CheckpointTruncate(conn);
                        }
                    });

                    // Quick documents first (Word/Excel/text), large PDFs last, smallest first within a type:
                    // an interrupted refresh (app closed) still indexes most documents, and the next run resumes.
                    toExtract.Sort((a, b) =>
                    {
                        int pa = ExtractPriority(a.Item1.Ext), pb = ExtractPriority(b.Item1.Ext);
                        return pa != pb ? pa.CompareTo(pb) : a.Item1.SizeBytes.CompareTo(b.Item1.SizeBytes);
                    });
                    int total = Math.Min(toExtract.Count, maxFilesThisRun);
                    _totalThisRun = total;
                    _processedThisRun = 0;
                    int workers = ContentWorkerCount();
                    _workersThisRun = isQueryTimeBudget ? 1 : workers;
                    if (!isQueryTimeBudget && workers > 1 && total > 1)
                    {
                        RunParallelExtraction(toExtract, total, workers, ct, shouldPause);
                        total = 0;   // the sequential loop below is for the short query-time budget only
                    }
                    bool sandboxDown = false;   // F21
                    for (int i = 0; i < total; i++)
                    {
                        if (ct.IsCancellationRequested) break;
                        if (sandboxDown) break;   // F21: the sandbox is gone: every further file would fail the same way
                        if (shouldPause != null && shouldPause()) break; // Pause cleanly if laptop switches to battery mid-run!
                        if (isQueryTimeBudget && wallSw.ElapsedMilliseconds >= maxWallMs) break;
                        var (row, priorRetries) = toExtract[i];

                        // Re-check live cloud attributes immediately before opening!
                        if (Win32Native.IsLiveCloudOnly(row.FullPath))
                        {
                            WithWriteMutex(TimeSpan.FromSeconds(5), () =>
                            {
                                using (var conn = OpenConnection())
                                    UpsertTombstone(conn, row.VolumeGuid, row.RelPathKey, row.SizeBytes, row.ModifiedUtcMs, "cloud_only", 1);
                            });
                            continue;
                        }

                        Interlocked.Increment(ref _filesOpenedCount);
                        int timeoutMs = isQueryTimeBudget
                            ? Math.Max(500, Math.Min(2500, maxWallMs - (int)wallSw.ElapsedMilliseconds))
                            : (priorRetries > 0 ? SecondTimeoutMs : FirstTimeoutMs);
                        _currentFile = Path.GetFileName(row.FullPath);
                        var resp = _extractor.Extract(RequestFor(row, priorRetries > 0), timeoutMs, out bool timedOut);

                        WithWriteMutex(TimeSpan.FromSeconds(10), () =>
                        {
                            using (var conn = OpenConnection())
                            {
                                if (resp.Status == "ok" && !string.IsNullOrWhiteSpace(resp.Text))
                                {
                                    UpsertIndexedDocument(conn, row, resp.Text, resp.Truncated);
                                }
                                else if (timedOut && isQueryTimeBudget)
                                {
                                    // Never burn a permanent timeout retry during the short 2.5s query-time budget!
                                }
                                else if (IsTransientExtractStatus(resp.Status))
                                {
                                    // C8: the sandbox is unavailable or busy, not the file: retry next time, no tombstone.
                                    if (resp.Status == "sandbox_unavailable") sandboxDown = true;   // F21
                                }
                                else
                                {
                                    string reason = FailureReason(resp.Status, timedOut);
                                    int nextRetry = CountTry(reason, priorRetries);
                                    if (HasNoReadableText(reason)) RemoveOldText(conn, row);
                                    UpsertTombstone(conn, row.VolumeGuid, row.RelPathKey, row.SizeBytes, row.ModifiedUtcMs, reason, nextRetry);
                                }
                            }
                        });

                        _processedThisRun = i + 1;
                        _progress = (double)(i + 1) / Math.Max(1, total);
                    }

                    if (!ct.IsCancellationRequested && !isQueryTimeBudget)
                    {
                        WithWriteMutex(TimeSpan.FromSeconds(5), () =>
                        {
                            using (var conn = OpenConnection())
                            {
                                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                SetMeta(conn, "last_content_sync_utc", nowMs.ToString(CultureInfo.InvariantCulture));

                                // Periodic weekly VACUUM + WAL truncate so freed pages are fully scrubbed (v10 §2B)
                                long lastVac = GetMetaLong(conn, "last_vacuum_utc");
                                if (anyPurged && (lastVac == 0 || nowMs - lastVac >= 7L * 24 * 60 * 60 * 1000))
                                {
                                    try
                                    {
                                        using (var v = conn.CreateCommand()) { v.CommandText = "VACUUM;"; v.ExecuteNonQuery(); }
                                        CheckpointTruncate(conn);
                                        SetMeta(conn, "last_vacuum_utc", nowMs.ToString(CultureInfo.InvariantCulture));
                                    }
                                    catch { }
                                }
                            }
                        });
                    }
                }
                finally
                {
                    _isIndexing = false;
                    _progress = 1.0;
                    _oneRun.Release();
                }

                return GetStatus();
            }, ct);
        }

        /// <summary>2–4 extraction workers (half the logical CPUs, capped), like the NAS content indexer.</summary>
        private int ContentWorkerCount()
        {
            int n = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
            return _forceInProcess ? Math.Min(n, 2) : n;
        }

        /// <summary>Big PDFs (drawing sets, 10 MB+) index the first 50 pages; the rest of such files is mostly
        /// title blocks. Other documents keep the 500-page limit.</summary>
        private static int MaxPagesFor(ContentCandidateRow row) =>
            string.Equals(row.Ext, "PDF", StringComparison.OrdinalIgnoreCase) && row.SizeBytes >= 10L * 1024 * 1024 ? 50 : 500;

        private sealed class ExtractOutcome
        {
            public ContentCandidateRow Row;
            public int PriorRetries;
            public bool CloudOnly;
            public bool TimedOut;
            public string Status;
            public bool Truncated;
            public string Folded;
            public string Bigrams;
        }

        /// <summary>
        /// U11 (NAS indexer design): N sandboxed workers pull files from a shared queue and fold the text on their own
        /// threads; this thread is the single writer and saves results in batches (one connection + one write-mutex
        /// hold per batch instead of per file).
        /// </summary>
        private void RunParallelExtraction(List<(ContentCandidateRow Row, int PriorRetries)> toExtract, int total, int workers,
            CancellationToken ct, Func<bool> shouldPause)
        {
            var results = new BlockingCollection<ExtractOutcome>(Math.Max(16, workers * 8));
            var clients = new List<SandboxedExtractClient>();
            int next = -1, stop = 0;
            Task[] tasks = new Task[0];
            try
            {
                for (int w = 0; w < workers; w++) clients.Add(new SandboxedExtractClient(forceInProcess: _forceInProcess));
                tasks = clients.Select(client => Task.Run(() =>
                {
                    while (!ct.IsCancellationRequested && Volatile.Read(ref stop) == 0)
                    {
                        int i = Interlocked.Increment(ref next);
                        if (i >= total) break;
                        var (row, prior) = toExtract[i];
                        var o = new ExtractOutcome { Row = row, PriorRetries = prior };
                        try
                        {
                            if (Win32Native.IsLiveCloudOnly(row.FullPath)) { o.CloudOnly = true; results.Add(o); continue; }
                            _currentFile = Path.GetFileName(row.FullPath);
                            Interlocked.Increment(ref _filesOpenedCount);
                            var resp = client.Extract(RequestFor(row, prior > 0), prior > 0 ? SecondTimeoutMs : FirstTimeoutMs, out bool timedOut, ct);
                            o.TimedOut = timedOut;
                            o.Status = resp.Status;
                            o.Truncated = resp.Truncated;
                            if (resp.Status == "ok" && !string.IsNullOrWhiteSpace(resp.Text))
                            {
                                o.Folded = TextFolding.FoldForSearch(resp.Text);
                                o.Bigrams = BigramIndex.ExtractUnique(o.Folded);
                            }
                        }
                        catch (OperationCanceledException) { break; }
                        catch (Exception)
                        {
                            o.Status = "corrupt";
                        }
                        results.Add(o);
                    }
                })).ToArray();
                Task.WhenAll(tasks).ContinueWith(_ => results.CompleteAdding(), TaskScheduler.Default);

                var batch = new List<ExtractOutcome>();
                int processed = 0;
                void Flush()
                {
                    if (batch.Count == 0) return;
                    var items = batch.ToList();
                    batch.Clear();
                    bool written = WithWriteMutex(TimeSpan.FromSeconds(10), () =>
                    {
                        using (var conn = OpenConnection())
                        using (var tx = conn.BeginTransaction())
                        {
                            foreach (var o in items)
                            {
                                var row = o.Row;
                                if (o.CloudOnly)
                                    UpsertTombstone(conn, row.VolumeGuid, row.RelPathKey, row.SizeBytes, row.ModifiedUtcMs, "cloud_only", 1, tx);
                                else if (o.Folded != null)
                                    UpsertIndexedDocument(conn, row, o.Folded, o.Bigrams, tx, o.Truncated);
                                else if (IsTransientExtractStatus(o.Status))
                                {
                                    // C8: a transient worker problem must not tombstone the document.
                                    if (o.Status == "sandbox_unavailable") Interlocked.Exchange(ref stop, 1);   // F21: stop the workers
                                }
                                else
                                {
                                    string reason = FailureReason(o.Status, o.TimedOut);
                                    int nextRetry = CountTry(reason, o.PriorRetries);
                                    if (HasNoReadableText(reason)) RemoveOldText(conn, row, tx);
                                    UpsertTombstone(conn, row.VolumeGuid, row.RelPathKey, row.SizeBytes, row.ModifiedUtcMs, reason, nextRetry, tx);
                                }
                            }
                            tx.Commit();   // one commit per batch
                        }
                    });
                    if (!written)
                    {
                        // M7: the lock was busy: keep the extracted results for the next flush instead of dropping
                        // them (bounded, so a stuck lock cannot grow memory without limit).
                        if (items.Count + batch.Count <= 500) batch.InsertRange(0, items);
                        return;
                    }
                    processed += items.Count;
                    _processedThisRun = processed;
                    _progress = (double)processed / Math.Max(1, total);
                }

                foreach (var o in results.GetConsumingEnumerable())
                {
                    batch.Add(o);
                    if (batch.Count >= 25 || results.Count == 0) Flush();
                    if (shouldPause != null && shouldPause()) Interlocked.Exchange(ref stop, 1); // battery: workers stop after their current file
                }
                Flush();
            }
            finally
            {
                // If the writer stopped early (error), let the workers finish their current file without blocking on a full queue.
                Interlocked.Exchange(ref stop, 1);
                var allDone = Task.WhenAll(tasks);
                while (!allDone.Wait(50)) { while (results.TryTake(out _)) { } }
                foreach (var c in clients) { try { c.Dispose(); } catch { } }
                _currentFile = null;
            }
        }

        /// <summary>
        /// Speed Fix B: Immediately updates doc_map paths in O(M) using a FullPath dictionary + cached volume GUIDs
        /// + prepared commands, and deletes colliding rows' FTS5 postings cleanly (no orphaned FTS postings!).
        /// </summary>
        public void SyncMovedOrDeletedPaths(
            IEnumerable<(string Source, string Destination, bool IsDirectory)> movedOrRenamed,
            IEnumerable<string> deletedPaths)
        {
            var moves = (movedOrRenamed ?? Enumerable.Empty<(string, string, bool)>()).ToList();
            var dels = (deletedPaths ?? Enumerable.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            if (moves.Count == 0 && dels.Count == 0) return;

            WithWriteMutex(TimeSpan.FromSeconds(10), () =>
            {
                using (var conn = OpenConnection())
                {
                    bool anyPurged = false;
                    var docs = LoadExistingDocs(conn);
                    if (docs.Count == 0) return;

                    // O(1) lookup by FullPath for file moves & deletes (turns O(M * D) into O(M)!)
                    var byFullPath = new Dictionary<string, List<DocRow>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var doc in docs.Values)
                    {
                        string k = LocalPathGuard.TrimTrailing(doc.FullPath);
                        if (!byFullPath.TryGetValue(k, out var bucket))
                        {
                            bucket = new List<DocRow>(1);
                            byFullPath[k] = bucket;
                        }
                        bucket.Add(doc);
                    }

                    // Cache volume GUID/mount per parent folder
                    var parentVolCache = new Dictionary<string, (string Vg, string Mount)>(StringComparer.OrdinalIgnoreCase);
                    (string Vg, string Mount) GetVolForPath(string p)
                    {
                        string parent = Path.GetDirectoryName(p) ?? p;
                        if (parentVolCache.TryGetValue(parent, out var cached)) return cached;
                        var val = Win32Native.TryGetVolumeGuid(p, out string vg, out string vm) ? (vg, vm) : (null, null);
                        parentVolCache[parent] = val;
                        return val;
                    }

                    using (var tx = conn.BeginTransaction())
                    using (var updCmd = conn.CreateCommand())
                    using (var delDocCmd = conn.CreateCommand())
                    using (var findColCmd = conn.CreateCommand())
                    {
                        updCmd.Transaction = tx;
                        // H23: a move to another volume gets a new file ID there: drop the old one (SET uses the pre-update values).
                        updCmd.CommandText = "UPDATE doc_map SET file_id_blob = CASE WHEN volume_guid = $vg THEN file_id_blob ELSE NULL END, volume_guid = $vg, rel_path_key = $pk, full_path = $fp WHERE doc_id = $id;";
                        var uVg = updCmd.Parameters.Add("$vg", SqliteType.Text);
                        var uPk = updCmd.Parameters.Add("$pk", SqliteType.Text);
                        var uFp = updCmd.Parameters.Add("$fp", SqliteType.Text);
                        var uId = updCmd.Parameters.Add("$id", SqliteType.Integer);

                        delDocCmd.Transaction = tx;
                        delDocCmd.CommandText = "DELETE FROM doc_map WHERE doc_id = $id;";
                        var dId = delDocCmd.Parameters.Add("$id", SqliteType.Integer);

                        findColCmd.Transaction = tx;
                        findColCmd.CommandText = "SELECT doc_id FROM doc_map WHERE volume_guid = $vg AND rel_path_key = $pk AND doc_id <> $id;";
                        var fcVg = findColCmd.Parameters.Add("$vg", SqliteType.Text);
                        var fcPk = findColCmd.Parameters.Add("$pk", SqliteType.Text);
                        var fcId = findColCmd.Parameters.Add("$id", SqliteType.Integer);

                        // Every source is a path from before the operation, so a file that an earlier step brought to exactly
                        // this place (A <-> B, or A -> B with B -> C) is not moved again: movedTo keeps where a step put it.
                        var movedTo = new Dictionary<long, string>();
                        var gone = new HashSet<long>();
                        var parked = new Dictionary<long, DocRow>();   // had to make room and is moved by a later step
                        var laterFiles = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        var laterDirs = new List<string>();
                        foreach (var (src, _, isDir) in moves)
                        {
                            if (string.IsNullOrWhiteSpace(src)) continue;
                            string s = LocalPathGuard.TrimTrailing(src);
                            if (isDir) laterDirs.Add(s);
                            else laterFiles[s] = laterFiles.TryGetValue(s, out int c) ? c + 1 : 1;
                        }
                        bool MovesLater(DocRow d) => !movedTo.ContainsKey(d.DocId)
                            && ((laterFiles.TryGetValue(LocalPathGuard.TrimTrailing(d.FullPath), out int c) && c > 0) || laterDirs.Any(s => LocalPathGuard.IsSameOrDescendant(s, d.FullPath)));

                        void PurgeDoc(DocRow doc)
                        {
                            if (!gone.Add(doc.DocId)) return;
                            DeleteFtsRow(conn, tx, doc.DocId);
                            dId.Value = doc.DocId;
                            delDocCmd.ExecuteNonQuery();
                            parked.Remove(doc.DocId);
                            if (byFullPath.TryGetValue(LocalPathGuard.TrimTrailing(doc.FullPath), out var at)) at.Remove(doc);
                            anyPurged = true;
                        }

                        foreach (var (src, dst, isDir) in moves)
                        {
                            if (!string.IsNullOrWhiteSpace(src))
                            {
                                string done = LocalPathGuard.TrimTrailing(src);
                                if (isDir) laterDirs.Remove(done);
                                else laterFiles[done]--;
                            }
                            if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst)) continue;
                            var vol = GetVolForPath(dst);
                            if (string.IsNullOrEmpty(vol.Vg)) continue;

                            string srcTrim = LocalPathGuard.TrimTrailing(src);
                            string dstTrim = LocalPathGuard.TrimTrailing(dst);
                            bool dstPrivate = _guard.IsPrivatePath(dstTrim, resolveLinks: true);

                            IEnumerable<DocRow> matchedDocs;
                            if (!isDir)
                            {
                                if (!byFullPath.TryGetValue(srcTrim, out var bucket)) continue;
                                matchedDocs = bucket;
                            }
                            else
                            {
                                matchedDocs = docs.Values.Where(d => !gone.Contains(d.DocId) && LocalPathGuard.IsSameOrDescendant(srcTrim, d.FullPath));
                            }
                            matchedDocs = matchedDocs.Where(d => !movedTo.TryGetValue(d.DocId, out string put) || !string.Equals(put, srcTrim, StringComparison.OrdinalIgnoreCase)).ToList();

                            foreach (var doc in matchedDocs)
                            {
                                string newFull = isDir && doc.FullPath.Length > srcTrim.Length
                                    ? dstTrim + doc.FullPath.Substring(srcTrim.Length)
                                    : dstTrim;

                                if (dstPrivate || IsSecretFilename(newFull))
                                {
                                    PurgeDoc(doc);
                                    continue;
                                }

                                string rel = newFull.StartsWith(vol.Mount, StringComparison.OrdinalIgnoreCase)
                                    ? newFull.Substring(vol.Mount.Length).TrimStart('\\')
                                    : newFull;
                                string newKey = LocalIndexService.MakePathKey(rel, false);

                                // Cleanly delete any colliding row's FTS5 postings first (never orphan postings via UPDATE OR REPLACE!)
                                fcVg.Value = vol.Vg;
                                fcPk.Value = newKey;
                                fcId.Value = doc.DocId;
                                object colObj = findColCmd.ExecuteScalar();
                                if (colObj != null && colObj != DBNull.Value)
                                {
                                    long colId = Convert.ToInt64(colObj, CultureInfo.InvariantCulture);
                                    var there = docs.Values.FirstOrDefault(d => d.DocId == colId);
                                    if (there != null && MovesLater(there))
                                    {
                                        parked[colId] = there;
                                        uVg.Value = there.VolumeGuid;
                                        uPk.Value = "\u0001" + colId.ToString(CultureInfo.InvariantCulture);
                                        uFp.Value = there.FullPath;
                                        uId.Value = colId;
                                        updCmd.ExecuteNonQuery();
                                    }
                                    else if (there != null) PurgeDoc(there);
                                    else
                                    {
                                        DeleteFtsRow(conn, tx, colId);
                                        dId.Value = colId;
                                        delDocCmd.ExecuteNonQuery();
                                        anyPurged = true;
                                    }
                                }

                                uVg.Value = vol.Vg;
                                uPk.Value = newKey;
                                uFp.Value = newFull;
                                uId.Value = doc.DocId;
                                updCmd.ExecuteNonQuery();
                                parked.Remove(doc.DocId);
                                movedTo[doc.DocId] = dstTrim;

                                // Keep in-memory map consistent for subsequent steps in the same batch
                                string oldKeyMem = LocalPathGuard.TrimTrailing(doc.FullPath);
                                if (byFullPath.TryGetValue(oldKeyMem, out var oldBucket)) oldBucket.Remove(doc);
                                doc.VolumeGuid = vol.Vg;
                                doc.RelPathKey = newKey;
                                doc.FullPath = newFull;
                                string newKeyMem = LocalPathGuard.TrimTrailing(newFull);
                                if (!byFullPath.TryGetValue(newKeyMem, out var newBucket))
                                {
                                    newBucket = new List<DocRow>(1);
                                    byFullPath[newKeyMem] = newBucket;
                                }
                                newBucket.Add(doc);
                            }
                        }
                        foreach (var doc in parked.Values.ToList()) PurgeDoc(doc);   // its own step could not be followed

                        foreach (string delPath in dels)
                        {
                            string delTrim = LocalPathGuard.TrimTrailing(delPath);
                            if (byFullPath.TryGetValue(delTrim, out var exactBucket) && exactBucket.Count > 0)
                            {
                                foreach (var doc in exactBucket.ToList()) PurgeDoc(doc);
                                byFullPath.Remove(delTrim);
                            }
                            else
                            {
                                foreach (var doc in docs.Values.Where(d => LocalPathGuard.IsSameOrDescendant(delTrim, d.FullPath)).ToList())
                                    PurgeDoc(doc);
                            }
                        }

                        tx.Commit();
                    }

                    if (anyPurged)
                        CheckpointTruncate(conn);
                }
            });
        }

        public int PurgePrivatePathsNow()
        {
            int purged = 0;
            WithWriteMutex(TimeSpan.FromSeconds(10), () =>
            {
                var privateFileIds = _index.GetPrivateFileIds();
                using (var conn = OpenConnection())
                {
                    var docs = LoadExistingDocs(conn);
                    var toPurge = new List<(long DocId, string Vg, string Rpk)>();
                    foreach (var doc in docs.Values)
                    {
                        bool hlPriv = privateFileIds.Count > 0 && doc.FileIdBlob != null && doc.FileIdBlob.Length > 0 &&
                                      privateFileIds.Contains(doc.VolumeGuid + ":" + Convert.ToBase64String(doc.FileIdBlob));
                        if (_guard.IsPrivatePath(doc.FullPath, resolveLinks: true) || IsSecretFilename(doc.FullPath) || hlPriv)
                        {
                            toPurge.Add((doc.DocId, doc.VolumeGuid, doc.RelPathKey));
                        }
                    }
                    if (toPurge.Count > 0)
                    {
                        PurgeDocsAndTombstones(conn, toPurge);
                        CheckpointTruncate(conn);
                        purged = toPurge.Count;
                    }
                }
            });
            return purged;
        }

        /// <summary>
        /// Whole-PC content search via contentless FTS5 MATCH ONLY (never LIKE/GLOB!).
        /// Supports 2-char JP bigrams (青葉), 3-char trigrams (若葉町), and 4+ char exact phrases (構造計算書).
        /// Extracts up to 50 pending files at query time so search stays fresh automatically.
        /// </summary>
        public ContentSearchResult SearchContent(
            string query,
            List<string> roots = null,
            List<string> types = null,
            int limit = 20,
            CancellationToken ct = default,
            PrivacyRedactor redactor = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new ContentSearchResult
            {
                Indexing = _isIndexing,
                Progress = _progress,
            };

            if (string.IsNullOrWhiteSpace(query)) return result;

            // Check stale pending count; if <= 50 pending files exist, extract them live within a <= 3s wall budget (v10 §2B)!
            var status = GetStatus();
            if (!ManualRefreshOnly && status.PendingDocs > 0 && status.PendingDocs <= 50 && !_isIndexing)
            {
                try { RefreshIncrementalAsync(ct, maxFilesThisRun: 50, maxWallMs: 3000).GetAwaiter().GetResult(); }
                catch { }
                status = GetStatus();
            }

            result.StalePending = (int)Math.Min(int.MaxValue, status.PendingDocs);
            result.SkippedNoTextLayer = status.SkippedNoTextLayer;
            result.SkippedEncrypted = status.SkippedEncrypted;
            result.SkippedCloudOnly = status.SkippedCloudOnly;
            result.SkippedUnsupported = status.SkippedCorrupt;

            string[] rawTerms = query.Split(new[] { ' ', '\u3000', '、', ',', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var trigramTerms = new List<string>();
            var bigramTerms = new List<string>();

            foreach (string rawTerm in rawTerms)
            {
                string folded = TextFolding.FoldForSearch(rawTerm);
                if (string.IsNullOrEmpty(folded)) continue;
                // H23: a term of only symbols ("*", "\"") makes an invalid FTS5 query and crashed the search.
                if (!folded.Any(char.IsLetterOrDigit)) continue;
                if (folded.Length == 2)
                    bigramTerms.Add(folded);
                else if (folded.Length >= 3)
                    trigramTerms.Add(folded);
                else if (folded.Length == 1)
                    bigramTerms.Add(folded + "*"); // prefix match on 2-char bigram tokens
            }

            if (trigramTerms.Count == 0 && bigramTerms.Count == 0) return result;

            // Build canonicalized root prefixes for optional scoping
            var rootPrefixes = new List<string>();
            if (roots != null)
            {
                string why = null;
                foreach (string r in roots.Where(r => !string.IsNullOrWhiteSpace(r)))
                {
                    if (_guard.TryCanonicalize(r, mustExist: false, out string canon, out _, out _, out string err))
                        rootPrefixes.Add(LocalPathGuard.TrimTrailing(canon));
                    else why = why ?? err ?? r;
                }
                // Never the whole PC instead of a folder that could not be understood (as LocalIndexService).
                if (rootPrefixes.Count == 0 && why != null) throw new ArgumentException(why);
            }
            var typeSet = types != null && types.Count > 0
                ? new HashSet<string>(types.Select(t => t.Trim().TrimStart('.').ToUpperInvariant()), StringComparer.OrdinalIgnoreCase)
                : null;

            var matchedDocs = new List<DocRow>();
            using (var conn = OpenConnection(readOnly: true))
            using (var cmd = conn.CreateCommand())
            {
                var where = new List<string>();
                if (trigramTerms.Count > 0)
                {
                    // Quote each term for FTS5 phrase adjacency (detail=full enforces exact 4+ char adjacency!)
                    string ftsExpr = string.Join(" AND ", trigramTerms.Select(EscapeFtsPhrase));
                    where.Add("d.doc_id IN (SELECT rowid FROM body_trigram WHERE body_trigram MATCH $tri)");
                    cmd.Parameters.AddWithValue("$tri", ftsExpr);
                }
                if (bigramTerms.Count > 0)
                {
                    string biExpr = string.Join(" AND ", bigramTerms.Select(t => t.EndsWith("*", StringComparison.Ordinal) ? EscapeFtsPrefix(t) : EscapeFtsPhrase(t)));
                    where.Add("d.doc_id IN (SELECT rowid FROM body_bigram WHERE body_bigram MATCH $bi)");
                    cmd.Parameters.AddWithValue("$bi", biExpr);
                }

                // H23: filter types in SQL, and read more rows when roots/types narrow the result in C#,
                // so the 500 newest documents of the whole PC no longer hide matches inside the requested roots.
                if (typeSet != null)
                {
                    var tp = new List<string>();
                    int ti = 0;
                    foreach (string t in typeSet) { tp.Add("$t" + ti); cmd.Parameters.AddWithValue("$t" + ti, t); ti++; }
                    where.Add("UPPER(d.ext) IN (" + string.Join(", ", tp) + ")");
                }
                int sqlLimit = rootPrefixes.Count > 0 ? 20000 : 500;
                cmd.CommandText = $@"
SELECT d.doc_id, d.volume_guid, d.rel_path_key, d.file_id_blob, d.full_path,
       d.ext, d.size_bytes, d.modified_utc, d.is_cloud_only
FROM doc_map d
WHERE {string.Join(" AND ", where)}
ORDER BY d.modified_utc DESC
LIMIT {sqlLimit};";

                var absentVolumes = _index.GetAbsentVolumes();
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var doc = new DocRow
                        {
                            DocId = r.GetInt64(0),
                            VolumeGuid = r.GetString(1),
                            RelPathKey = r.GetString(2),
                            FileIdBlob = r.IsDBNull(3) ? null : (byte[])r.GetValue(3),
                            FullPath = r.GetString(4),
                            Ext = r.GetString(5),
                            SizeBytes = r.GetInt64(6),
                            ModifiedUtcMs = r.GetInt64(7),
                            IsCloudOnly = r.GetInt32(8) != 0,
                        };
                        if (absentVolumes.Contains(doc.VolumeGuid)) continue;   // like the name search
                        if (_guard.IsPrivatePath(doc.FullPath) || IsSecretFilename(doc.FullPath)) continue;
                        // H23: a hardlink of a private file is private too.
                        if (doc.FileIdBlob != null && _guard.PrivatePaths.Count > 0 && _index.IsAnyHardlinkPrivate(doc.VolumeGuid, doc.FileIdBlob)) continue;
                        if (typeSet != null && !typeSet.Contains(doc.Ext)) continue;
                        if (rootPrefixes.Count > 0 && !rootPrefixes.Any(rp => LocalPathGuard.IsSameOrDescendant(rp, doc.FullPath))) continue;
                        matchedDocs.Add(doc);
                    }
                }
            }

            result.TotalCount = matchedDocs.Count;
            int cappedLimit = Math.Max(1, Math.Min(20, limit));
            var snippetSw = System.Diagnostics.Stopwatch.StartNew();
            int snippetsGenerated = 0;

            foreach (var doc in matchedDocs.Take(cappedLimit))
            {
                if (ct.IsCancellationRequested) break;
                bool liveCloud = doc.IsCloudOnly || (File.Exists(Win32Native.ToLongPath(doc.FullPath)) && Win32Native.IsLiveCloudOnly(doc.FullPath));   // F2
                string snippet = "";
                // Top-10 snippet re-read strictly capped at <= 1 s total budget (v10 §2B / §4)
                if (!liveCloud && snippetsGenerated < 10 && snippetSw.ElapsedMilliseconds < 1000 && File.Exists(Win32Native.ToLongPath(doc.FullPath)))
                {
                    int remMs = Math.Max(100, 1000 - (int)snippetSw.ElapsedMilliseconds);
                    var sResp = _extractor.Extract(new ExtractRequest
                    {
                        Path = doc.FullPath,
                        Ext = doc.Ext,
                        MaxPages = 100,
                        SnippetQuery = query,
                        MaxSnippetChars = 200,
                    }, timeoutMs: remMs, out _);
                    snippetsGenerated++;
                    // H23: a redacted snippet comes back empty; still show that it was hidden.
                    if (sResp.Status == "ok" && (sResp.SnippetRedacted || !string.IsNullOrEmpty(sResp.Snippet)))
                    {
                        // H2 + H3: block secret-bearing snippets, #P-redact private paths, and neutralize closing wrapper tags!
                        if (sResp.SnippetRedacted || SecretContentScanner.ContainsSecret(sResp.Snippet))
                        {
                            snippet = "[機密情報を含むためスニペットを省略]";
                        }
                        else
                        {
                            string safeSnip = redactor != null ? redactor.SanitizeError(sResp.Snippet, _guard) : _guard.RedactPrivatePathsInText(sResp.Snippet, new PrivacyRedactor());
                            snippet = UntrustedText.Wrap(safeSnip, newlines: false);
                        }
                    }
                }

                result.Items.Add(new ContentSearchHit
                {
                    FullPath = doc.FullPath,
                    Name = Path.GetFileName(doc.FullPath),
                    Extension = doc.Ext,
                    SizeBytes = doc.SizeBytes,
                    ModifiedUtcMs = doc.ModifiedUtcMs,
                    Snippet = snippet,
                    IsCloudOnly = liveCloud,
                    CloudWarning = liveCloud ? "内容が古い可能性（クラウド専用ファイル）" : null,
                });
            }

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        public ContentIndexStatus GetStatus()
        {
            var st = new ContentIndexStatus
            {
                State = _isIndexing ? "indexing" : "idle",
                Progress = _progress,
                ProcessedThisRun = _processedThisRun,
                TotalThisRun = _totalThisRun,
                CurrentFile = _isIndexing ? _currentFile : null,
                Workers = _workersThisRun,
                SqliteVersion = _sqliteVersion,
                TokenizerVersion = CurrentTokenizerVersion,
            };

            var candidates = _index.ListContentCandidates(IndexableExtensions);
            using (var conn = OpenConnection(readOnly: true))
            {
                var existing = LoadExistingDocs(conn);
                var tombstones = LoadTombstones(conn);

                st.IndexedDocs = existing.Count;
                st.LastUpdatedUtcMs = GetMetaLong(conn, "last_content_sync_utc");

                foreach (var ts in tombstones.Values)
                {
                    switch (ts.Reason)
                    {
                        case "no_text_layer": st.SkippedNoTextLayer++; break;
                        case "encrypted": st.SkippedEncrypted++; break;
                        case "cloud_only": st.SkippedCloudOnly++; break;
                        default: st.SkippedCorrupt++; break;
                    }
                }

                // A second name (hardlink) of an indexed file is done too: its text is stored once.
                string FidKey(string vg, byte[] fid, long size, long modified) =>
                    fid == null || fid.Length == 0 ? null : vg + ":" + Convert.ToBase64String(fid) + ":" + size + ":" + modified;
                var indexedFiles = new HashSet<string>(existing.Values.Select(d => FidKey(d.VolumeGuid, d.FileIdBlob, d.SizeBytes, d.ModifiedUtcMs)).Where(k => k != null), StringComparer.Ordinal);
                var absentVolumes = _index.GetAbsentVolumes();

                long pending = 0;
                foreach (var c in candidates)
                {
                    if (absentVolumes.Contains(c.VolumeGuid)) continue;
                    // M7: cheap checks first; the link-resolving private check opens a handle, so it runs only for
                    // the few documents that would really be counted as pending.
                    if (_guard.IsPrivatePath(c.FullPath) || IsSecretFilename(c.FullPath)) continue;
                    if (c.IsCloudOnly) continue;
                    string ck = MakeCompositeKey(c.VolumeGuid, c.RelPathKey);
                    if (existing.TryGetValue(ck, out var d) && d.SizeBytes == c.SizeBytes && d.ModifiedUtcMs == c.ModifiedUtcMs)
                        continue;
                    if (tombstones.TryGetValue(ck, out var ts) && ts.SizeBytes == c.SizeBytes && ts.ModifiedUtcMs == c.ModifiedUtcMs && !TryAgain(ts))
                        continue;
                    string fk = FidKey(c.VolumeGuid, c.FileIdBlob, c.SizeBytes, c.ModifiedUtcMs);
                    if (fk != null && indexedFiles.Contains(fk)) continue;
                    if (_guard.PrivatePaths.Count > 0 && _guard.IsPrivatePath(c.FullPath, resolveLinks: true)) continue;
                    pending++;
                }
                st.PendingDocs = pending;
            }
            return st;
        }

        private static bool IsPermanentUnreadableTombstone(TombstoneRow ts) =>
            ts != null && (
                ts.Reason == "no_text_layer"
                || ts.Reason == "encrypted"
                || ts.Reason == "corrupt"
                || ts.Reason == "unsupported"
                || ((ts.Reason == "timeout" || ts.Reason == "crashed") && !TryAgain(ts)));

        private static bool TryMatchTombstone(
            FileInfo fi, long mtimeMs, Dictionary<string, TombstoneRow> tombstones,
            Dictionary<string, (string VolGuid, string VolMount)> volCache, out TombstoneRow matched)
        {
            matched = null;
            if (tombstones == null || tombstones.Count == 0 || fi == null) return false;
            string root = Path.GetPathRoot(fi.FullName) ?? "";
            if (!volCache.TryGetValue(root, out var vol))
            {
                vol = Win32Native.TryGetVolumeGuid(fi.FullName, out string vg, out string vm) ? (vg, vm) : (null, null);
                volCache[root] = vol;
            }
            if (string.IsNullOrEmpty(vol.VolGuid) || string.IsNullOrEmpty(vol.VolMount)) return false;
            string rel = LocalIndexService.MakeVolumeRelative(fi.FullName, vol.VolMount);
            string keyLower = LocalIndexService.MakePathKey(rel, caseSensitive: false);
            if ((tombstones.TryGetValue(MakeCompositeKey(vol.VolGuid, keyLower), out var ts)
                || (!string.Equals(rel, keyLower, StringComparison.Ordinal) && tombstones.TryGetValue(MakeCompositeKey(vol.VolGuid, rel), out ts)))
                && ts.SizeBytes == fi.Length
                && ts.ModifiedUtcMs == mtimeMs)
            {
                matched = ts;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Returns paths whose current size + modified time match a permanent unreadable entry in skip_tombstones
        /// (no_text_layer / encrypted / corrupt / unsupported / exhausted timeout).
        /// </summary>
        public HashSet<string> GetKnownUnreadablePaths(IReadOnlyList<FileInfo> files)
        {
            var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (files == null || files.Count == 0) return unreadable;
            try
            {
                using (var conn = OpenConnection(readOnly: true))
                {
                    var tombstones = LoadTombstones(conn);
                    if (tombstones.Count == 0) return unreadable;
                    var volCache = new Dictionary<string, (string VolGuid, string VolMount)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var fi in files)
                    {
                        long mtimeMs = new DateTimeOffset(DateTime.SpecifyKind(fi.LastWriteTimeUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
                        if (TryMatchTombstone(fi, mtimeMs, tombstones, volCache, out var ts) && IsPermanentUnreadableTombstone(ts))
                            unreadable.Add(fi.FullName);
                    }
                }
            }
            catch { }
            return unreadable;
        }

        /// <summary>
        /// Phase 2.6 (Stage 0.5 FTS pre-filter): prunes ONLY complete (truncated = 0), local (is_cloud_only = 0),
        /// up-to-date (matching size + modified_utc) indexed documents that do NOT match the required keywords,
        /// plus unchanged permanently unreadable skip_tombstones (no_text_layer / encrypted / corrupt / exhausted timeout).
        /// Any unindexed, newly modified, or truncated document is ALWAYS kept in <paramref name="mustOpenPaths"/>.
        /// </summary>
        public bool TryFilterCandidatesByKeywords(IReadOnlyList<FileInfo> candidates, IReadOnlyList<string> keywords,
            bool matchAll, out HashSet<string> mustOpenPaths, out int prunedCount) =>
            TryFilterCandidatesByKeywords(candidates, keywords, matchAll, pruneUnreadableTombstones: true,
                out mustOpenPaths, out _, out _, out prunedCount);

        public bool TryFilterCandidatesByKeywords(IReadOnlyList<FileInfo> candidates, IReadOnlyList<string> keywords,
            bool matchAll, bool pruneUnreadableTombstones,
            out HashSet<string> mustOpenPaths, out HashSet<string> ftsMatchedPaths,
            out HashSet<string> knownUnreadablePaths, out int prunedCount)
        {
            mustOpenPaths = null;
            ftsMatchedPaths = null;
            knownUnreadablePaths = null;
            prunedCount = 0;
            if (candidates == null || candidates.Count == 0 || keywords == null || keywords.Count == 0) return false;

            var nonBlank = keywords.Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
            if (nonBlank.Count == 0) return false;
            var foldedTerms = nonBlank
                .Select(k => TextFolding.FoldForSearch(k).Trim())
                .Where(k => k.Length >= 2)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (foldedTerms.Count == 0) return false;
            // For OR (require_any), EVERY non-blank keyword must fold to >= 2 chars (duplicates after folding are fine).
            if (!matchAll && nonBlank.Any(k => TextFolding.FoldForSearch(k).Trim().Length < 2)) return false;

            try
            {
                using (var conn = OpenConnection(readOnly: true))
                {
                    // 1. Load complete, non-cloud indexed docs keyed by full_path, plus skip_tombstones.
                    var indexed = new Dictionary<string, (long DocId, long Size, long Mtime)>(StringComparer.OrdinalIgnoreCase);
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT doc_id, full_path, size_bytes, modified_utc FROM doc_map WHERE is_cloud_only = 0 AND truncated = 0;";
                        using (var r = cmd.ExecuteReader())
                            while (r.Read())
                                indexed[r.GetString(1)] = (r.GetInt64(0), r.GetInt64(2), r.GetInt64(3));
                    }
                    var tombstones = LoadTombstones(conn);
                    if (indexed.Count == 0 && tombstones.Count == 0) return false;

                    // 2. Query FTS5 (trigram for >= 3 chars, bigram for 2 chars) for each term.
                    HashSet<long> matchedIds = null;
                    if (indexed.Count > 0)
                    {
                        foreach (string term in foldedTerms)
                        {
                            var termHits = new HashSet<long>();
                            using (var q = conn.CreateCommand())
                            {
                                if (term.Length >= 3)
                                {
                                    q.CommandText = "SELECT rowid FROM body_trigram WHERE body_trigram MATCH $expr;";
                                    q.Parameters.AddWithValue("$expr", EscapeFtsPhrase(term));
                                }
                                else
                                {
                                    q.CommandText = "SELECT rowid FROM body_bigram WHERE body_bigram MATCH $expr;";
                                    q.Parameters.AddWithValue("$expr", EscapeFtsPrefix(term + "*"));
                                }
                                using (var r = q.ExecuteReader())
                                    while (r.Read()) termHits.Add(r.GetInt64(0));
                            }
                            if (matchedIds == null) matchedIds = termHits;
                            else if (matchAll) matchedIds.IntersectWith(termHits);
                            else matchedIds.UnionWith(termHits);
                        }
                    }
                    matchedIds = matchedIds ?? new HashSet<long>();

                    // 3. Prune provably complete non-matching indexed docs and unchanged permanently unreadable tombstones.
                    mustOpenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    ftsMatchedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    knownUnreadablePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var volCache = new Dictionary<string, (string VolGuid, string VolMount)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var fi in candidates)
                    {
                        long mtimeMs = new DateTimeOffset(DateTime.SpecifyKind(fi.LastWriteTimeUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
                        if (indexed.TryGetValue(fi.FullName, out var doc)
                            && doc.Size == fi.Length
                            && doc.Mtime == mtimeMs)
                        {
                            if (matchedIds.Contains(doc.DocId))
                            {
                                ftsMatchedPaths.Add(fi.FullName);
                                mustOpenPaths.Add(fi.FullName);
                            }
                            else
                            {
                                prunedCount++;
                            }
                            continue;
                        }
                        if (tombstones.Count > 0
                            && TryMatchTombstone(fi, mtimeMs, tombstones, volCache, out var ts)
                            && IsPermanentUnreadableTombstone(ts))
                        {
                            knownUnreadablePaths.Add(fi.FullName);
                            if (pruneUnreadableTombstones)
                            {
                                prunedCount++;
                                continue;
                            }
                        }
                        mustOpenPaths.Add(fi.FullName);
                    }
                    return true;
                }
            }
            catch
            {
                mustOpenPaths = null;
                ftsMatchedPaths = null;
                knownUnreadablePaths = null;
                prunedCount = 0;
                return false;
            }
        }

        /// <summary>Phase 2.5 helper (used in tests/diagnostics): checks stored truncated flag for an indexed path.</summary>
        internal bool TryGetStoredTruncatedFlag(string fullPath, out bool truncated)
        {
            truncated = false;
            try
            {
                using (var conn = OpenConnection(readOnly: true))
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT truncated FROM doc_map WHERE LOWER(full_path) = LOWER($fp) LIMIT 1;";
                    cmd.Parameters.AddWithValue("$fp", fullPath ?? "");
                    object o = cmd.ExecuteScalar();
                    if (o == null || o == DBNull.Value) return false;
                    truncated = Convert.ToInt32(o, CultureInfo.InvariantCulture) != 0;
                    return true;
                }
            }
            catch { return false; }
        }

        // ---- DB Helpers

        private void UpsertIndexedDocument(SqliteConnection conn, ContentCandidateRow row, string rawText, bool truncated = false)
        {
            string folded = TextFolding.FoldForSearch(rawText);
            UpsertIndexedDocument(conn, row, folded, BigramIndex.ExtractUnique(folded), null, truncated);
        }

        /// <summary>Writes a document whose text was already folded (U11: folding runs on the worker threads).</summary>
        private void UpsertIndexedDocument(SqliteConnection conn, ContentCandidateRow row, string folded, string bigrams, SqliteTransaction outer = null, bool truncated = false)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // With an outer transaction (U11 batch writer) the caller commits once per batch.
            var tx = outer ?? conn.BeginTransaction();
            try
            {
                // If doc already exists (by path OR by NTFS/ReFS file_id_blob hardlink), delete old FTS5 postings first!
                long? existingId = null;
                using (var find = conn.CreateCommand())
                {
                    find.Transaction = tx;
                    find.CommandText = "SELECT doc_id FROM doc_map WHERE volume_guid = $vg AND rel_path_key = $rpk;";
                    find.Parameters.AddWithValue("$vg", row.VolumeGuid);
                    find.Parameters.AddWithValue("$rpk", row.RelPathKey);
                    object o = find.ExecuteScalar();
                    if (o != null && o != DBNull.Value) existingId = Convert.ToInt64(o, CultureInfo.InvariantCulture);
                }
                if (!existingId.HasValue && row.FileIdBlob != null && row.FileIdBlob.Length > 0)
                {
                    using (var findFid = conn.CreateCommand())
                    {
                        findFid.Transaction = tx;
                        findFid.CommandText = "SELECT doc_id FROM doc_map WHERE volume_guid = $vg AND file_id_blob = $fid;";
                        findFid.Parameters.AddWithValue("$vg", row.VolumeGuid);
                        findFid.Parameters.AddWithValue("$fid", row.FileIdBlob);
                        object o = findFid.ExecuteScalar();
                        if (o != null && o != DBNull.Value) existingId = Convert.ToInt64(o, CultureInfo.InvariantCulture);
                    }
                }

                // H23: another row may still hold this file ID (a hardlink was replaced, or the file moved and the
                // old row is stale). UNIQUE(volume_guid, file_id_blob) would then fail the whole 25-document batch.
                if (row.FileIdBlob != null && row.FileIdBlob.Length > 0)
                {
                    var stale = new List<long>();
                    using (var q = conn.CreateCommand())
                    {
                        q.Transaction = tx;
                        q.CommandText = "SELECT doc_id FROM doc_map WHERE volume_guid = $vg AND file_id_blob = $fid AND doc_id <> $id;";
                        q.Parameters.AddWithValue("$vg", row.VolumeGuid);
                        q.Parameters.AddWithValue("$fid", row.FileIdBlob);
                        q.Parameters.AddWithValue("$id", existingId ?? -1L);
                        using (var r = q.ExecuteReader()) while (r.Read()) stale.Add(r.GetInt64(0));
                    }
                    foreach (long sid in stale)
                    {
                        DeleteFtsRow(conn, tx, sid);
                        using (var d = conn.CreateCommand())
                        {
                            d.Transaction = tx;
                            d.CommandText = "DELETE FROM doc_map WHERE doc_id = $id;";
                            d.Parameters.AddWithValue("$id", sid);
                            d.ExecuteNonQuery();
                        }
                    }
                }

                if (existingId.HasValue)
                {
                    DeleteFtsRow(conn, tx, existingId.Value);
                    using (var upd = conn.CreateCommand())
                    {
                        upd.Transaction = tx;
                        upd.CommandText = @"
UPDATE doc_map
SET rel_path_key = $rpk, file_id_blob = $fid, full_path = $fp, ext = $ext, size_bytes = $sz,
    modified_utc = $mo, is_cloud_only = 0, truncated = $tr, indexed_utc = $now
WHERE doc_id = $id;";
                        upd.Parameters.AddWithValue("$rpk", row.RelPathKey);
                        upd.Parameters.AddWithValue("$fid", (object)row.FileIdBlob ?? DBNull.Value);
                        upd.Parameters.AddWithValue("$fp", row.FullPath);
                        upd.Parameters.AddWithValue("$ext", row.Ext);
                        upd.Parameters.AddWithValue("$sz", row.SizeBytes);
                        upd.Parameters.AddWithValue("$mo", row.ModifiedUtcMs);
                        upd.Parameters.AddWithValue("$tr", truncated ? 1 : 0);
                        upd.Parameters.AddWithValue("$now", nowMs);
                        upd.Parameters.AddWithValue("$id", existingId.Value);
                        upd.ExecuteNonQuery();
                    }
                }
                else
                {
                    using (var ins = conn.CreateCommand())
                    {
                        ins.Transaction = tx;
                        ins.CommandText = @"
INSERT INTO doc_map (volume_guid, rel_path_key, file_id_blob, full_path, ext, size_bytes, modified_utc, is_cloud_only, truncated, indexed_utc)
VALUES ($vg, $rpk, $fid, $fp, $ext, $sz, $mo, 0, $tr, $now);
SELECT last_insert_rowid();";
                        ins.Parameters.AddWithValue("$vg", row.VolumeGuid);
                        ins.Parameters.AddWithValue("$rpk", row.RelPathKey);
                        ins.Parameters.AddWithValue("$fid", (object)row.FileIdBlob ?? DBNull.Value);
                        ins.Parameters.AddWithValue("$fp", row.FullPath);
                        ins.Parameters.AddWithValue("$ext", row.Ext);
                        ins.Parameters.AddWithValue("$sz", row.SizeBytes);
                        ins.Parameters.AddWithValue("$mo", row.ModifiedUtcMs);
                        ins.Parameters.AddWithValue("$tr", truncated ? 1 : 0);
                        ins.Parameters.AddWithValue("$now", nowMs);
                        existingId = Convert.ToInt64(ins.ExecuteScalar(), CultureInfo.InvariantCulture);
                    }
                }

                long docId = existingId.Value;
                using (var tri = conn.CreateCommand())
                {
                    tri.Transaction = tx;
                    tri.CommandText = "INSERT INTO body_trigram(rowid, content) VALUES ($id, $c);";
                    tri.Parameters.AddWithValue("$id", docId);
                    tri.Parameters.AddWithValue("$c", folded);
                    tri.ExecuteNonQuery();
                }

                if (!string.IsNullOrEmpty(bigrams))
                {
                    using (var bi = conn.CreateCommand())
                    {
                        bi.Transaction = tx;
                        bi.CommandText = "INSERT INTO body_bigram(rowid, content) VALUES ($id, $c);";
                        bi.Parameters.AddWithValue("$id", docId);
                        bi.Parameters.AddWithValue("$c", bigrams);
                        bi.ExecuteNonQuery();
                    }
                }

                // Clear any old tombstone for this file
                using (var delTs = conn.CreateCommand())
                {
                    delTs.Transaction = tx;
                    delTs.CommandText = "DELETE FROM skip_tombstones WHERE volume_guid = $vg AND rel_path_key = $rpk;";
                    delTs.Parameters.AddWithValue("$vg", row.VolumeGuid);
                    delTs.Parameters.AddWithValue("$rpk", row.RelPathKey);
                    delTs.ExecuteNonQuery();
                }

                if (outer == null) tx.Commit();
            }
            finally { if (outer == null) tx.Dispose(); }
        }

        private static void PurgeDocsAndTombstones(SqliteConnection conn, List<(long DocId, string Vg, string Rpk)> items)
        {
            using (var tx = conn.BeginTransaction())
            {
                foreach (var it in items)
                {
                    DeleteFtsRow(conn, tx, it.DocId);
                    using (var d = conn.CreateCommand())
                    {
                        d.Transaction = tx;
                        d.CommandText = "DELETE FROM doc_map WHERE doc_id = $id;";
                        d.Parameters.AddWithValue("$id", it.DocId);
                        d.ExecuteNonQuery();
                    }
                    using (var t = conn.CreateCommand())
                    {
                        t.Transaction = tx;
                        t.CommandText = "DELETE FROM skip_tombstones WHERE volume_guid = $vg AND rel_path_key = $rpk;";
                        t.Parameters.AddWithValue("$vg", it.Vg);
                        t.Parameters.AddWithValue("$rpk", it.Rpk);
                        t.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }
        }

        /// <summary>Deletes what was indexed for this file before it changed (got a password, was damaged, lost its text).</summary>
        private static void RemoveOldText(SqliteConnection conn, ContentCandidateRow row, SqliteTransaction outer = null)
        {
            var tx = outer ?? conn.BeginTransaction();
            try
            {
                var ids = new List<long>();
                using (var find = conn.CreateCommand())
                {
                    find.Transaction = tx;
                    find.CommandText = "SELECT doc_id FROM doc_map WHERE volume_guid = $vg AND (rel_path_key = $rpk OR file_id_blob = $fid);";
                    find.Parameters.AddWithValue("$vg", row.VolumeGuid);
                    find.Parameters.AddWithValue("$rpk", row.RelPathKey);
                    find.Parameters.AddWithValue("$fid", (object)row.FileIdBlob ?? DBNull.Value);
                    using (var r = find.ExecuteReader()) while (r.Read()) ids.Add(r.GetInt64(0));
                }
                foreach (long id in ids)
                {
                    DeleteFtsRow(conn, tx, id);
                    using (var d = conn.CreateCommand())
                    {
                        d.Transaction = tx;
                        d.CommandText = "DELETE FROM doc_map WHERE doc_id = $id;";
                        d.Parameters.AddWithValue("$id", id);
                        d.ExecuteNonQuery();
                    }
                }
                if (outer == null) tx.Commit();
            }
            finally { if (outer == null) tx.Dispose(); }
        }

        private static void DeleteFtsRow(SqliteConnection conn, SqliteTransaction tx, long docId)
        {
            using (var c1 = conn.CreateCommand())
            {
                c1.Transaction = tx;
                c1.CommandText = "DELETE FROM body_trigram WHERE rowid = $id;";
                c1.Parameters.AddWithValue("$id", docId);
                c1.ExecuteNonQuery();
            }
            using (var c2 = conn.CreateCommand())
            {
                c2.Transaction = tx;
                c2.CommandText = "DELETE FROM body_bigram WHERE rowid = $id;";
                c2.Parameters.AddWithValue("$id", docId);
                c2.ExecuteNonQuery();
            }
        }

        private static void CheckpointTruncate(SqliteConnection conn)
        {
            // Scrub old WAL pages after purges so purged private/deleted tokens don't linger in WAL (v10 #9)!
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                cmd.ExecuteNonQuery();
            }
        }

        private static void MarkDocCloudOnly(SqliteConnection conn, long docId, bool isCloud)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE doc_map SET is_cloud_only = $c WHERE doc_id = $id;";
                cmd.Parameters.AddWithValue("$c", isCloud ? 1 : 0);
                cmd.Parameters.AddWithValue("$id", docId);
                cmd.ExecuteNonQuery();
            }
        }

        private static void UpsertTombstone(SqliteConnection conn, string vg, string rpk, long size, long modUtc, string reason, int retryCount, SqliteTransaction tx = null)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO skip_tombstones(volume_guid, rel_path_key, size_bytes, modified_utc, reason, retry_count, updated_utc)
VALUES ($vg, $rpk, $sz, $mo, $rsn, $rc, $now)
ON CONFLICT(volume_guid, rel_path_key) DO UPDATE SET
    size_bytes = excluded.size_bytes,
    modified_utc = excluded.modified_utc,
    reason = excluded.reason,
    retry_count = excluded.retry_count,
    updated_utc = excluded.updated_utc;";
                cmd.Parameters.AddWithValue("$vg", vg);
                cmd.Parameters.AddWithValue("$rpk", rpk);
                cmd.Parameters.AddWithValue("$sz", size);
                cmd.Parameters.AddWithValue("$mo", modUtc);
                cmd.Parameters.AddWithValue("$rsn", reason);
                cmd.Parameters.AddWithValue("$rc", retryCount);
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
        }

        private static Dictionary<string, DocRow> LoadExistingDocs(SqliteConnection conn)
        {
            var map = new Dictionary<string, DocRow>(StringComparer.Ordinal);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT doc_id, volume_guid, rel_path_key, file_id_blob, full_path, ext, size_bytes, modified_utc, is_cloud_only FROM doc_map;";
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var d = new DocRow
                        {
                            DocId = r.GetInt64(0),
                            VolumeGuid = r.GetString(1),
                            RelPathKey = r.GetString(2),
                            FileIdBlob = r.IsDBNull(3) ? null : (byte[])r.GetValue(3),
                            FullPath = r.GetString(4),
                            Ext = r.GetString(5),
                            SizeBytes = r.GetInt64(6),
                            ModifiedUtcMs = r.GetInt64(7),
                            IsCloudOnly = r.GetInt32(8) != 0,
                        };
                        map[MakeCompositeKey(d.VolumeGuid, d.RelPathKey)] = d;
                    }
                }
            }
            return map;
        }

        private static Dictionary<string, TombstoneRow> LoadTombstones(SqliteConnection conn)
        {
            var map = new Dictionary<string, TombstoneRow>(StringComparer.Ordinal);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT volume_guid, rel_path_key, size_bytes, modified_utc, reason, retry_count FROM skip_tombstones;";
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var t = new TombstoneRow
                        {
                            VolumeGuid = r.GetString(0),
                            RelPathKey = r.GetString(1),
                            SizeBytes = r.GetInt64(2),
                            ModifiedUtcMs = r.GetInt64(3),
                            Reason = r.GetString(4),
                            RetryCount = r.GetInt32(5),
                        };
                        map[MakeCompositeKey(t.VolumeGuid, t.RelPathKey)] = t;
                    }
                }
            }
            return map;
        }

        private static string EscapeFtsPhrase(string term) => "\"" + term.Replace("\"", "\"\"") + "\"";

        private static string EscapeFtsPrefix(string termWithStar)
        {
            string bare = termWithStar.TrimEnd('*').Replace("\"", "\"\"");
            return "\"" + bare + "\"*";
        }

        private static string MakeCompositeKey(string vg, string rpk) => vg + "\0" + rpk;

        private static string GetMeta(SqliteConnection conn, string key)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
                cmd.Parameters.AddWithValue("$k", key);
                return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
            }
        }

        private static long GetMetaLong(SqliteConnection conn, string key)
        {
            string v = GetMeta(conn, key);
            return long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : 0;
        }

        private static void SetMeta(SqliteConnection conn, string key, string value)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
                cmd.Parameters.AddWithValue("$k", key);
                cmd.Parameters.AddWithValue("$v", value ?? "");
                cmd.ExecuteNonQuery();
            }
        }

        private bool WithWriteMutex(TimeSpan timeout, Action action)
        {
            using (var mutex = new Mutex(false, _writeMutexName))
            {
                bool acquired = false;
                try
                {
                    try { acquired = mutex.WaitOne(timeout); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) return false;
                    action();
                    return true;
                }
                finally
                {
                    if (acquired) { try { mutex.ReleaseMutex(); } catch { } }
                }
            }
        }

        public void Dispose()
        {
            _extractor.Dispose();
        }

        private sealed class DocRow
        {
            public long DocId;
            public string VolumeGuid;
            public string RelPathKey;
            public byte[] FileIdBlob;
            public string FullPath;
            public string Ext;
            public long SizeBytes;
            public long ModifiedUtcMs;
            public bool IsCloudOnly;
        }

        private sealed class TombstoneRow
        {
            public string VolumeGuid;
            public string RelPathKey;
            public long SizeBytes;
            public long ModifiedUtcMs;
            public string Reason;
            public int RetryCount;
        }
    }
}
