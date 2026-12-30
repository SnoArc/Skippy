using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace LocalFiles.Mcp
{
    public sealed class LocalSearchQuery
    {
        public List<string> Roots { get; set; } = new List<string>();
        public string Kind { get; set; } = "all";              // all | files | folders | projects
        /// <summary>U12: the search_local tool also hides project-interior hits for kind all/folders (internal callers keep them).</summary>
        public bool HideProjectInteriorForAll { get; set; }
        public List<string> Types { get; set; } = new List<string>();
        public string NameContains { get; set; }
        public string NamePattern { get; set; }
        public string DateField { get; set; } = "modified";    // modified | created | filename
        public string FromDate { get; set; }
        public string ToDate { get; set; }
        public long? MinSizeBytes { get; set; }
        public long? MaxSizeBytes { get; set; }
        public string ProjectType { get; set; }
        public bool IncludeSystem { get; set; }
        public bool IncludeAppsAndGames { get; set; }
        public bool? ExcludeProjectFiles { get; set; }         // null => auto (true for broad kind=files, false when roots targets inside a project)
        public string Sort { get; set; } = "date_desc";        // date_desc | date_asc | name_asc | name_desc | size_desc
        public int Page { get; set; } = 1;
        public int Limit { get; set; } = 20;
    }

    public sealed class LocalSearchHit
    {
        public string FullPath { get; set; }
        public string Name { get; set; }
        public string Extension { get; set; }
        public bool IsDirectory { get; set; }
        public long SizeBytes { get; set; }
        public long AllocBytes { get; set; }
        public long CreatedUtcMs { get; set; }
        public long ModifiedUtcMs { get; set; }
        public long? FilenameDateUtcMs { get; set; }
        public bool IsCloudOnly { get; set; }
        public string ProjectType { get; set; }
        public bool IsCollapsedGroup { get; set; }
        public int CollapsedCount { get; set; }
    }

    public sealed class LocalSearchResult
    {
        public string SnapshotId { get; set; }
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public int PageCount { get; set; }
        public long ElapsedMs { get; set; }
        public bool Indexing { get; set; }
        public double IndexingProgress { get; set; }
        public string DateFieldNote { get; set; }
        public List<LocalSearchHit> Items { get; set; } = new List<LocalSearchHit>();
        /// <summary>True when files inside detected projects were filtered out of this search.</summary>
        public bool ProjectFilesExcluded { get; set; }
        /// <summary>Top parent folders across ALL matches (not just this page), for kind=files.</summary>
        public List<KeyValuePair<string, int>> FolderBreakdown { get; set; } = new List<KeyValuePair<string, int>>();
    }

    public sealed class LocalIndexStatus
    {
        public string State { get; set; }          // idle | scanning
        public long TotalFiles { get; set; }
        public long TotalFolders { get; set; }
        public long TotalProjects { get; set; }
        public long ExcludedCount { get; set; }
        public long LastUpdatedUtcMs { get; set; }
        public double IndexingProgress { get; set; }
        public long ScannedSoFar { get; set; }
        public List<string> IndexedRoots { get; set; } = new List<string>();
        public bool UnprivilegedUsnSupported { get; set; }
    }

    internal sealed class SearchSnapshot
    {
        public string SnapshotId { get; set; }
        public DateTime CreatedUtc { get; set; }
        public string QueryFingerprint { get; set; }
        public int TotalCount { get; set; }
        public List<string> PagePaths { get; set; } = new List<string>();
    }

    /// <summary>
    /// SQLite WAL-backed local PC file/folder metadata index with:
    ///   - Hardlink-safe PK (volume_guid, rel_path_key) + non-unique NTFS/ReFS file_id_blob index
    ///   - Fail-closed reparse-tag allowlist (walks OneDrive cloud folders, skips symlinks/junctions)
    ///   - WSL case-sensitive folder detection
    ///   - Contextual build/venv/conda skips + subfolder-scoped app/game detection
    ///   - Safe scan_gen stale-row pruning (only after completed scan on an online volume)
    ///   - User-root FileSystemWatcher with bare enqueue callback & single-path upsert
    ///   - Per-user Local\ named write mutex
    /// </summary>
    public sealed class LocalIndexService : IDisposable
    {
        private const int CurrentSchemaVersion = 1;

        private readonly string _dbPath;
        private readonly LocalMcpConfig _config;
        private readonly LocalPathGuard _guard;
        private readonly string _writeMutexName;
        private readonly ConcurrentDictionary<string, SearchSnapshot> _snapshots = new ConcurrentDictionary<string, SearchSnapshot>(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _watcherQueue = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<(string OldPath, string NewPath)> _renameQueue = new ConcurrentQueue<(string, string)>();
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();

        /// <summary>
        /// When true (Skippy passes --no-auto-scan), whole-root rescans run ONLY when the app asks
        /// (app start / ↻ button): watcher overflow, sleep resume and newly mounted volumes no longer
        /// start a background disk sweep. Cheap single-path watcher updates and project-manifest
        /// re-checks (safety: H1 project protection) still run.
        /// </summary>
        public bool ManualRefreshOnly { get; set; }
        private readonly object _watcherLock = new object();
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private bool _powerSubscribed;

        private Task _watcherDrainTask;
        // M6: a counter, so the first of two overlapping scans does not report "idle" while the other still runs.
        private int _activeScans;
        private bool _isScanning => Volatile.Read(ref _activeScans) > 0;
        private double _scanProgress;
        private long _scannedSoFar;
        private long _excludedCount;
        private bool _usnSupported;

        private static readonly HashSet<string> AlwaysSkipFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$Recycle.Bin",
            "System Volume Information",
            "node_modules",
            "__pycache__",
            ".ipynb_checkpoints",
            ".idea",
            ".tox",
            ".pytest_cache",
            ".mypy_cache",
        };

        private static readonly HashSet<string> InProgressDownloadExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".crdownload", ".part", ".partial", ".!qb",
        };

        private static readonly HashSet<string> GameArchiveExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pak", ".pck", ".wad", ".vpk", ".mpq",
        };

        public LocalIndexService(string dbPath, LocalMcpConfig config, LocalPathGuard guard)
        {
            _dbPath = string.IsNullOrWhiteSpace(dbPath) ? LocalMcpConfig.DefaultIndexDbPath : dbPath;
            _config = config ?? new LocalMcpConfig();
            _guard = guard ?? new LocalPathGuard(_config);
            _writeMutexName = ComputeLocalMutexName(_dbPath);

            LocalMcpConfig.EnsurePrivateDataDir(Path.GetDirectoryName(_dbPath));
            InitializeSchema();
        }

        public string DbPath => _dbPath;
        public bool IsScanning => _isScanning;
        public double ScanProgress => _scanProgress;

        private static string ComputeLocalMutexName(string dbPath)
        {
            string full = Path.GetFullPath(dbPath).ToLowerInvariant();
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(full));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return @"Local\Skippy_LocalIndex_" + sb;
            }
        }

        /// <summary>U8: current full path of a file by its tag key ("id:&lt;volume&gt;:&lt;base64 file id&gt;"), or null.</summary>
        public string FindPathByFileKey(string fileKey)
        {
            try
            {
                var parts = (fileKey ?? "").Split(new[] { ':' }, 3);
                if (parts.Length != 3 || parts[0] != "id") return null;
                byte[] fid = Convert.FromBase64String(parts[2]);
                using (var conn = OpenConnection(readOnly: true))
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT v.mount_path, e.rel_path FROM entries e JOIN volumes v ON v.volume_guid = e.volume_guid
WHERE e.volume_guid = $vg AND e.file_id_blob = $fid LIMIT 1;";
                    cmd.Parameters.AddWithValue("$vg", parts[1]);
                    cmd.Parameters.AddWithValue("$fid", fid);
                    using (var r = cmd.ExecuteReader())
                        if (r.Read()) return Path.Combine(r.GetString(0), r.GetString(1));
                }
            }
            catch { }
            return null;
        }

        private SqliteConnection OpenConnection(bool readOnly = false)
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            };
            var conn = new SqliteConnection(csb.ToString());
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = readOnly
                    ? "PRAGMA busy_timeout=5000;"
                    : "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
                cmd.ExecuteNonQuery();
            }
            return conn;
        }

        private void InitializeSchema()
        {
            // A long scan of another process can hold the lock. Only an index without its tables has to be made without it
            // (SQLite has locks of its own); otherwise the start goes on.
            if (!WithWriteMutex(TimeSpan.FromSeconds(15), CreateSchema) && !HasSchema()) CreateSchema();
        }

        private bool HasSchema()
        {
            try
            {
                using (var conn = OpenConnection(readOnly: true))
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('meta', 'volumes', 'entries');";
                    return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 3;
                }
            }
            catch { return false; }
        }

        private void CreateSchema()
        {
            {
                using (var conn = OpenConnection())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS meta (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS volumes (
    volume_guid   TEXT PRIMARY KEY,
    mount_path    TEXT NOT NULL,
    file_system   TEXT NOT NULL,
    last_scan_utc INTEGER NOT NULL DEFAULT 0,
    last_scan_gen INTEGER NOT NULL DEFAULT 0,
    usn_supported INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS entries (
    volume_guid       TEXT NOT NULL,
    rel_path_key      TEXT NOT NULL,
    file_id_blob      BLOB,
    rel_path          TEXT NOT NULL,
    parent_key        TEXT NOT NULL,
    name              TEXT NOT NULL,
    name_fold         TEXT NOT NULL,
    ext               TEXT NOT NULL,
    is_dir            INTEGER NOT NULL,
    size_bytes        INTEGER NOT NULL,
    alloc_bytes       INTEGER NOT NULL,
    created_utc       INTEGER NOT NULL,
    modified_utc      INTEGER NOT NULL,
    filename_date_utc INTEGER,
    is_cloud_only     INTEGER NOT NULL DEFAULT 0,
    is_system         INTEGER NOT NULL DEFAULT 0,
    is_app_or_game    INTEGER NOT NULL DEFAULT 0,
    inside_project    INTEGER NOT NULL DEFAULT 0,
    project_type      TEXT,
    project_latest_utc INTEGER,
    scan_gen          INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (volume_guid, rel_path_key)
);

CREATE INDEX IF NOT EXISTS idx_entries_file_id
    ON entries(volume_guid, file_id_blob) WHERE file_id_blob IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_entries_ext_mod
    ON entries(is_system, is_app_or_game, inside_project, ext, modified_utc);
CREATE INDEX IF NOT EXISTS idx_entries_ext_cre
    ON entries(is_system, is_app_or_game, inside_project, ext, created_utc);
CREATE INDEX IF NOT EXISTS idx_entries_dir_mod
    ON entries(is_system, is_app_or_game, is_dir, modified_utc);
CREATE INDEX IF NOT EXISTS idx_entries_parent
    ON entries(volume_guid, parent_key);
CREATE INDEX IF NOT EXISTS idx_entries_name_fold
    ON entries(name_fold);
CREATE INDEX IF NOT EXISTS idx_entries_project
    ON entries(project_type) WHERE project_type IS NOT NULL;
";
                    cmd.ExecuteNonQuery();
                }

                SetMeta("schema_version", CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture));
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
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); } catch { }
                    }
                }
            }
        }

        /// <summary>
        /// Checks whether another process (e.g. LocalFiles.Startup.exe) already holds the write mutex
        /// OR a full scan completed within SkipRescanWithinMinutes (v10 #3: prevents duplicate logon scan!).
        /// </summary>
        public bool ShouldSkipAutomaticScan()
        {
            using (var mutex = new Mutex(false, _writeMutexName))
            {
                bool free = false;
                try
                {
                    try { free = mutex.WaitOne(0); }
                    catch (AbandonedMutexException) { free = true; }
                    if (!free) return true; // Another scanner is actively writing right now!
                }
                finally
                {
                    if (free) { try { mutex.ReleaseMutex(); } catch { } }
                }
            }

            if (_config.SkipRescanWithinMinutes <= 0) return false;
            long lastScanMs = GetMetaLong("last_full_scan_utc");
            if (lastScanMs <= 0) return false;
            long ageMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lastScanMs;
            return ageMs >= 0 && ageMs < _config.SkipRescanWithinMinutes * 60_000L;
        }

        /// <summary>
        /// Default user + non-system roots to index on this PC (excludes C:\Windows, Program Files*,
        /// ProgramData, AppData, driver/SDK roots; includes user profile + any extra fixed volumes/mount points).
        /// </summary>
        /// <summary>
        /// Full paths of indexed, local (not cloud-only) files up to maxBytes whose extension or exact name is in the
        /// given sets. Used by the move-impact check so it reads candidate files instead of walking every folder.
        /// </summary>
        public List<string> ListFilesByExtOrName(ICollection<string> extsUpper, ICollection<string> namesLower, long maxBytes, int maxRows = 50000)
        {
            var result = new List<string>();
            try
            {
                using (var conn = OpenConnection(readOnly: true))
                using (var cmd = conn.CreateCommand())
                {
                    var conds = new List<string>();
                    int i = 0;
                    var extParams = new List<string>();
                    foreach (string e in extsUpper) { string n = "$e" + i++; extParams.Add(n); cmd.Parameters.AddWithValue(n, e); }
                    var nameParams = new List<string>();
                    foreach (string nm in namesLower) { string n = "$n" + i++; nameParams.Add(n); cmd.Parameters.AddWithValue(n, nm); }
                    if (extParams.Count > 0) conds.Add($"UPPER(e.ext) IN ({string.Join(",", extParams)})");
                    if (nameParams.Count > 0) conds.Add($"LOWER(e.name) IN ({string.Join(",", nameParams)})");
                    if (conds.Count == 0) return result;
                    cmd.CommandText = $@"SELECT v.mount_path, e.rel_path FROM entries e JOIN volumes v ON v.volume_guid = e.volume_guid
WHERE e.is_dir = 0 AND e.is_cloud_only = 0 AND e.is_system = 0 AND e.size_bytes <= $max AND ({string.Join(" OR ", conds)})
LIMIT $lim;";
                    cmd.Parameters.AddWithValue("$max", maxBytes);
                    cmd.Parameters.AddWithValue("$lim", maxRows);
                    using (var r = cmd.ExecuteReader())
                        while (r.Read()) result.Add(Path.Combine(r.GetString(0), r.GetString(1)));
                }
            }
            catch { }
            return result;
        }

        // ---- "This PC" roots: the user profile, every non-system drive whole, and on the
        // system drive only top-level folders that hold the user's data (documents, no programs), e.g. C:\Data.
        private List<string> _sysDataFoldersCache;
        private DateTime _sysDataFoldersCacheUtc;
        private static readonly TimeSpan SysDataFoldersTtl = TimeSpan.FromMinutes(10);

        private static readonly HashSet<string> ProgramFileExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".sys", ".ocx", ".cpl", ".drv", ".pyd", ".so", ".jar",
        };

        internal static readonly HashSet<string> DataFileExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".xlsm", ".csv", ".ppt", ".pptx", ".txt", ".md", ".rtf", ".odt", ".ods",
            ".jpg", ".jpeg", ".png", ".heic", ".tif", ".tiff", ".bmp", ".gif", ".mp4", ".mov", ".avi", ".mp3", ".wav", ".m4a",
            ".dwg", ".dxf", ".jww", ".jwc", ".sfc", ".p21", ".msg", ".eml", ".zip", ".7z",
        };

        /// <summary>
        /// True for a top-level system-drive folder that looks like the user's data: it holds documents / photos /
        /// drawings and NO program files (.exe/.dll/…) within a bounded look (depth 4, 4,000 entries). Program,
        /// vendor, temp and setup folders (C:\Autodesk, C:\poppler, C:\~SetupTemp, C:\inetpub) are skipped.
        /// </summary>
        internal static bool LooksLikeSystemDriveDataFolder(string dir)
        {
            string name = Path.GetFileName(LocalPathGuard.TrimTrailing(dir) ?? "");
            if (string.IsNullOrEmpty(name)) return false;
            if (name.StartsWith("$", StringComparison.Ordinal) || name.StartsWith("~", StringComparison.Ordinal) || name.StartsWith(".", StringComparison.Ordinal))
                return false;
            if (name.IndexOf("temp", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("tmp", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("setup", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("install", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (name.Equals("inetpub", StringComparison.OrdinalIgnoreCase) || name.Equals("Users", StringComparison.OrdinalIgnoreCase))
                return false;
            bool hasData = false;
            int seen = 0;
            var q = new Queue<(string Dir, int Depth)>();
            q.Enqueue((dir, 0));
            while (q.Count > 0 && seen < 4000)
            {
                var (d, depth) = q.Dequeue();
                string[] files, subs;
                try { files = Directory.GetFiles(d); subs = depth < 4 ? Directory.GetDirectories(d) : new string[0]; }
                catch { continue; }
                foreach (string f in files)
                {
                    if (++seen >= 4000) break;
                    string ext = Path.GetExtension(f);
                    if (ProgramFileExts.Contains(ext)) return false;   // a program / toolchain folder
                    if (!hasData && DataFileExts.Contains(ext)) hasData = true;
                }
                foreach (string sd in subs)
                {
                    try
                    {
                        var attrs = File.GetAttributes(sd);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }
                    q.Enqueue((sd, depth + 1));
                }
            }
            return hasData;
        }

        private List<string> GetSystemDriveDataFolders(string sysDrive)
        {
            if (_sysDataFoldersCache != null && DateTime.UtcNow - _sysDataFoldersCacheUtc < SysDataFoldersTtl)
                return _sysDataFoldersCache;
            var list = new List<string>();
            try
            {
                foreach (string d in Directory.GetDirectories(sysDrive))
                {
                    try
                    {
                        var attrs = File.GetAttributes(d);
                        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden)) != 0) continue;
                    }
                    catch { continue; }
                    if (_guard.IsLevelBProtected(d, out _, blockAncestors: false)) continue;
                    if (_guard.IsPrivatePath(d)) continue;
                    if (LooksLikeSystemDriveDataFolder(d)) list.Add(LocalPathGuard.TrimTrailing(d));
                }
            }
            catch { }
            _sysDataFoldersCache = list;
            _sysDataFoldersCacheUtc = DateTime.UtcNow;
            return list;
        }

        public List<string> GetDefaultScanRoots()
        {
            var roots = new List<string>();
            string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            // The user's own folder first (pipelines / suggestions search it first).
            if (!string.IsNullOrEmpty(_guard.UserProfile) && Directory.Exists(_guard.UserProfile))
                roots.Add(LocalPathGuard.TrimTrailing(_guard.UserProfile));
            foreach (string d in GetSystemDriveDataFolders(sysDrive))
                if (!roots.Any(r => LocalPathGuard.IsSameOrDescendant(r, d))) roots.Add(d);

            foreach (var vol in Win32Native.EnumerateMountedLocalVolumes(includeRemovable: true))
            {
                if (string.Equals(LocalPathGuard.TrimTrailing(vol.MountPath), LocalPathGuard.TrimTrailing(sysDrive), StringComparison.OrdinalIgnoreCase))
                    continue;   // the system drive: profile + data folders above, never all of C:\
                string mountTrim = LocalPathGuard.TrimTrailing(vol.MountPath);
                bool isFolderMount = mountTrim.Length > 3; // e.g. C:\Data or C:\Users\me\Mount (has MOUNT_POINT reparse tag!)
                // Always add folder-mounted volumes even when nested under an already-included root
                // (ScanSubtree skips MOUNT_POINT reparse points, so mounted volumes MUST be their own roots!).
                if (isFolderMount)
                {
                    if (!roots.Contains(mountTrim, StringComparer.OrdinalIgnoreCase))
                        roots.Add(mountTrim);
                }
                else
                {
                    if (!roots.Any(r => LocalPathGuard.IsSameOrDescendant(r, vol.MountPath)))
                        roots.Add(mountTrim);
                }
            }

            foreach (string extra in _config.ExtraIndexRoots ?? new List<string>())
            {
                if (_guard.TryCanonicalize(extra, mustExist: true, out string canon, out _, out _, out _) &&
                    Directory.Exists(canon) &&
                    !roots.Any(r => LocalPathGuard.IsSameOrDescendant(r, canon)))
                {
                    roots.Add(canon);
                }
            }
            return roots;
        }

        /// <summary>
        /// Scans one or more roots (or default roots if null/empty), updating local_index.db in batched
        /// SQLite transactions. Safe scan_gen pruning runs ONLY when a root scan completes cleanly
        /// without cancellation on an online volume.
        /// </summary>
        public Task<LocalIndexStatus> ScanRootsAsync(IEnumerable<string> targetRoots, CancellationToken ct) => ScanRootsAsync(targetRoots, ct, null);

        /// <param name="onBusy">Called when nothing was scanned because the index was locked by another scan.</param>
        private Task<LocalIndexStatus> ScanRootsAsync(IEnumerable<string> targetRoots, CancellationToken ct, Action onBusy)
        {
            return Task.Run(() =>
            {
                bool isFullScan = targetRoots == null || !targetRoots.Any();
                var roots = !isFullScan
                    ? targetRoots.Select(LocalPathGuard.TrimTrailing).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    : GetDefaultScanRoots();

                Interlocked.Increment(ref _activeScans);
                _scanProgress = 0.0;
                Interlocked.Exchange(ref _scannedSoFar, 0);
                long excluded = 0;

                try
                {
                    bool allRootsComplete = true;
                    bool acquired = WithWriteMutex(TimeSpan.FromSeconds(15), () =>
                    {
                        using (var conn = OpenConnection())
                        {
                            // Taken under the same lock as the scan: a scan of another process in between would have a newer
                            // number, and rows of files deleted since then would stay.
                            long scanGen = GetMetaLong(conn, "scan_gen") + 1;
                            SetMeta(conn, "scan_gen", scanGen.ToString(CultureInfo.InvariantCulture));
                            for (int i = 0; i < roots.Count; i++)
                            {
                                ct.ThrowIfCancellationRequested();
                                string root = roots[i];
                                if (_guard.TryCanonicalize(root, mustExist: true, out string canonRoot, out _, out _, out _))
                                    root = canonRoot;
                                if (!Directory.Exists(root)) { allRootsComplete = false; continue; }

                                if (!Win32Native.TryGetVolumeGuid(root, out string volGuid, out string volMount))
                                { allRootsComplete = false; continue; }

                                string fs = Win32Native.GetFileSystemName(volMount);
                                bool isNtfsOrRefs = string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                                                    string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
                                bool isRefs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);

                                bool usnOk = isNtfsOrRefs && Win32Native.TryProbeUnprivilegedUsn(volGuid, out _, out _);
                                if (usnOk) _usnSupported = true;

                                UpsertVolume(conn, volGuid, volMount, fs, usnOk);

                                bool rootCaseSensitive = Win32Native.IsDirectoryCaseSensitive(root);
                                string rootRelPrefix = MakeVolumeRelative(root, volMount);
                                string rootKeyPrefix = MakePathKey(rootRelPrefix, rootCaseSensitive);

                                var incompleteKeyPrefixes = new List<string>();
                                bool completed = ScanSubtree(
                                    conn, root, volGuid, volMount, isNtfsOrRefs, isRefs,
                                    scanGen, incompleteKeyPrefixes, ref excluded, ct, inheritFlags: !isFullScan);

                                // H6: Prune deleted files ONLY after a completed scan on an online volume,
                                // AND NEVER prune any subtree whose directory failed to enumerate completely!
                                if (completed && !ct.IsCancellationRequested && Directory.Exists(root))
                                {
                                    if (!incompleteKeyPrefixes.Contains(rootKeyPrefix, StringComparer.Ordinal))
                                    {
                                        PruneStaleEntries(conn, volGuid, rootKeyPrefix, scanGen, incompleteKeyPrefixes);
                                    }
                                    if (incompleteKeyPrefixes.Count == 0)
                                        MarkVolumeScanned(conn, volGuid, scanGen);
                                    else
                                        allRootsComplete = false;
                                }
                                else
                                {
                                    allRootsComplete = false;
                                }

                                _scanProgress = (double)(i + 1) / Math.Max(1, roots.Count);
                            }

                            if (!ct.IsCancellationRequested)
                            {
                                // Only stamp last_full_scan_utc on an actual full scan (never partial/single-folder rescans!)
                                if (isFullScan && allRootsComplete)
                                {
                                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                    SetMeta(conn, "last_full_scan_utc", nowMs.ToString(CultureInfo.InvariantCulture));
                                    // Rows from folders that are no longer roots (e.g. C:\Autodesk from an earlier whole-C:\
                                    // scan) are never pruned by a root scan: drop them after a clean full scan.
                                    PruneEntriesOutsideRoots(conn, roots);
                                }
                                if (isFullScan)
                                    SetMeta(conn, "excluded_count", excluded.ToString(CultureInfo.InvariantCulture));
                            }
                        }
                    });

                    if (!acquired) onBusy?.Invoke();
                    if (acquired && isFullScan)
                        Interlocked.Exchange(ref _excludedCount, excluded);
                }
                finally
                {
                    if (Interlocked.Decrement(ref _activeScans) == 0) _scanProgress = 1.0;
                }

                return GetStatus();
            }, ct);
        }

        private sealed class ProjectUnitState
        {
            public string VolumeGuid;
            public string RootKey;
            public string BestType;
            public int BestPriority = 99;
            public bool HasCSharp;
            public bool HasCpp;
            public long LatestModifiedUtc;
        }

        private bool IsDisallowedProjectRoot(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath)) return true;
            string trim = LocalPathGuard.TrimTrailing(dirPath);
            if (trim.Length <= 3) return true; // Drive root (C:\)
            if (_guard.IsLevelARoot(trim)) return true; // Desktop, Documents, Downloads, Pictures, Videos, UserProfile, OneDrive roots
            if (!string.IsNullOrEmpty(_guard.UserProfile) &&
                string.Equals(trim, Path.Combine(_guard.UserProfile, "source", "repos"), StringComparison.OrdinalIgnoreCase))
                return true; // Visual Studio default container folder (contains projects, not a project itself!)
            if (trim.IndexOf(@"\.obsidian", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }

        private bool ScanSubtree(
            SqliteConnection conn,
            string rootPath,
            string volumeGuid,
            string volumeMount,
            bool isNtfsOrRefs,
            bool isRefs,
            long scanGen,
            List<string> incompleteKeyPrefixes,
            ref long excluded,
            CancellationToken ct,
            bool inheritFlags = false)
        {
            var stack = new Stack<(string Dir, bool InheritedAppOrGame, bool InheritedSystem, bool ParentCaseSensitive, ProjectUnitState ActiveUnit)>();
            bool rootSys = _guard.IsLevelBProtected(rootPath, out _, blockAncestors: false);
            bool rootCs = Win32Native.IsDirectoryCaseSensitive(rootPath);
            // A rescan of one folder starts inside whatever surrounds it: without this, files of a project (or app)
            // became loose files after the rescan. The outer project is only a marker here; it is not re-detected.
            bool rootApp = false;
            ProjectUnitState outerProject = null;
            if (inheritFlags)
            {
                string parentDir = Path.GetDirectoryName(LocalPathGuard.TrimTrailing(rootPath));
                if (!string.IsNullOrEmpty(parentDir))
                {
                    var pf = ReadParentInheritedFlags(conn, null, volumeGuid, MakePathKey(MakeVolumeRelative(parentDir, volumeMount), Win32Native.IsDirectoryCaseSensitive(parentDir)));
                    var own = ReadParentInheritedFlags(conn, null, volumeGuid, MakePathKey(MakeVolumeRelative(rootPath, volumeMount), rootCs));
                    rootSys |= pf.Sys;
                    rootApp = pf.App || own.App;
                    if (pf.InProj) outerProject = new ProjectUnitState { VolumeGuid = volumeGuid, BestType = "library" };
                }
            }
            stack.Push((rootPath, rootApp, rootSys, rootCs, outerProject));

            var batch = new List<EntryRow>(512);
            var discoveredUnits = new List<ProjectUnitState>();

            while (stack.Count > 0)
            {
                if (ct.IsCancellationRequested) return false;
                var (curDir, inheritedApp, inheritedSys, inheritedCs, activeUnit) = stack.Pop();

                // H6: Use completeness-reporting enumeration; NEVER prune an unreadable or partial folder!
                List<FastDirEntry> children = Win32Native.EnumerateDirectoryFast(
                    curDir, isNtfsOrRefs, isRefs, out bool dirComplete, out _, out bool dirCaseSensitive);
                bool isCaseSensitive = inheritedCs || dirCaseSensitive;
                string parentRel = MakeVolumeRelative(curDir, volumeMount);
                string parentKey = MakePathKey(parentRel, isCaseSensitive);
                if (!dirComplete)
                {
                    incompleteKeyPrefixes.Add(parentKey);
                    continue;
                }

                // Contextual folder-level checks (sibling markers in curDir)
                bool hasAssets = false, hasProjectSettings = false;
                string gameEngineType = null; // Priority 2: unreal | godot | rpgmaker
                bool hasCsProj = false, hasSln = false, hasCppManifest = false;
                string firstSlnPath = null;
                bool hasPyManifest = false, hasVenvChild = false, hasPackageJson = false;
                string extraLangType = null;  // Priority 6: rust | go | zig | java | mobile | ruby | php | elixir | r
                bool hasDataYaml = false, hasImagesDir = false, hasLabelsDir = false, hasAnnotationsDir = false;
                // AI / ML model folders (fine-tuned models, checkpoints): one unit, never split or treated as loose files.
                bool hasModelWeights = false, hasModelConfig = false, hasTrainerState = false, hasCheckpointChild = false, hasGguf = false;
                bool hasObsidian = false, hasLibraryMarker = false, hasGitMarker = false;
                bool hasExe = false, hasDll = false, hasInternalDir = false, hasGameMarker = false;
                bool hasVenvMarker = false;

                foreach (var ch in children)
                {
                    string n = ch.Name;
                    if (ch.IsDirectory)
                    {
                        if (n.Equals("Assets", StringComparison.OrdinalIgnoreCase)) hasAssets = true;
                        else if (n.Equals("ProjectSettings", StringComparison.OrdinalIgnoreCase)) hasProjectSettings = true;
                        else if (n.Equals("_internal", StringComparison.OrdinalIgnoreCase)) hasInternalDir = true;
                        else if (n.Equals("conda-meta", StringComparison.OrdinalIgnoreCase)) hasVenvMarker = true;
                        else if (n.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals(".hg", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals(".svn", StringComparison.OrdinalIgnoreCase)) hasGitMarker = true;
                        else if (n.Equals(".obsidian", StringComparison.OrdinalIgnoreCase)) hasObsidian = true;
                        else if (n.Equals("images", StringComparison.OrdinalIgnoreCase)) hasImagesDir = true;
                        else if (n.Equals("labels", StringComparison.OrdinalIgnoreCase)) hasLabelsDir = true;
                        else if (n.Equals("annotations", StringComparison.OrdinalIgnoreCase)) hasAnnotationsDir = true;
                        else if (CheckpointDirRx.IsMatch(n)) hasCheckpointChild = true;
                        else if (n.Equals("Resolve Project Backups", StringComparison.OrdinalIgnoreCase)) hasLibraryMarker = true;
                        else if (n.EndsWith(".xcodeproj", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "mobile";
                        // H19: Unity games ship Foo.exe next to Foo_Data; a plain Training_Data / CAD_Data folder is not a game.
                        else if (n.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) && n.Length > 5 &&
                                 File.Exists(Path.Combine(curDir, n.Substring(0, n.Length - 5) + ".exe"))) hasGameMarker = true;
                        else if (File.Exists(Path.Combine(curDir, n, "pyvenv.cfg")) ||
                                 Directory.Exists(Path.Combine(curDir, n, "conda-meta")))
                        {
                            hasVenvChild = true;
                        }
                    }
                    else
                    {
                        if (n.Equals("pyvenv.cfg", StringComparison.OrdinalIgnoreCase)) hasVenvMarker = true;
                        else if (n.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) hasGguf = true;   // a complete model in one file
                        else if (ModelWeightNames.Contains(n) || n.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) hasModelWeights = true;
                        else if (n.Equals("trainer_state.json", StringComparison.OrdinalIgnoreCase)
                                 || n.Equals("adapter_config.json", StringComparison.OrdinalIgnoreCase)
                                 || n.Equals("training_args.bin", StringComparison.OrdinalIgnoreCase)) hasTrainerState = true;
                        else if (ModelConfigNames.Contains(n)) hasModelConfig = true;
                        else if (n.Equals(".git", StringComparison.OrdinalIgnoreCase)) hasGitMarker = true; // worktree/submodule .git FILE!
                        else if (n.Equals("project.godot", StringComparison.OrdinalIgnoreCase)) gameEngineType ??= "godot";
                        else if (n.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase)) hasCppManifest = true;
                        else if (n.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase)) extraLangType = "rust";
                        else if (n.Equals("go.mod", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "go";
                        else if (n.Equals("build.zig", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "zig";
                        else if (n.Equals("pom.xml", StringComparison.OrdinalIgnoreCase) ||
                                 n.StartsWith("build.gradle", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "java";
                        else if (n.Equals("pubspec.yaml", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("Package.swift", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "mobile";
                        else if (n.Equals("Gemfile", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "ruby";
                        else if (n.Equals("composer.json", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "php";
                        else if (n.Equals("mix.exs", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "elixir";
                        else if (n.Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("deno.json", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("bun.lockb", StringComparison.OrdinalIgnoreCase)) hasPackageJson = true;
                        else if (n.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("setup.py", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("Pipfile", StringComparison.OrdinalIgnoreCase))
                            hasPyManifest = true;
                        else if (n.Equals("data.yaml", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("dataset.yaml", StringComparison.OrdinalIgnoreCase) ||
                                 (n.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                                  (n.StartsWith("annotations", StringComparison.OrdinalIgnoreCase) ||
                                   n.StartsWith("instances_", StringComparison.OrdinalIgnoreCase))))
                            hasDataYaml = true;
                        else if (n.Equals("metadata.db", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("zotero.sqlite", StringComparison.OrdinalIgnoreCase))
                            hasLibraryMarker = true;
                        else if (n.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("unins000.exe", StringComparison.OrdinalIgnoreCase) ||
                                 n.Equals("Battle.net.dll", StringComparison.OrdinalIgnoreCase) ||
                                 n.StartsWith("steam_api", StringComparison.OrdinalIgnoreCase))
                        {
                            hasGameMarker = true;
                        }
                        else
                        {
                            string ext = Path.GetExtension(n);
                            if (ext.Equals(".uproject", StringComparison.OrdinalIgnoreCase)) gameEngineType = "unreal";
                            else if (ext.Equals(".rpgproject", StringComparison.OrdinalIgnoreCase)) gameEngineType ??= "rpgmaker";
                            else if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                                     ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase) ||
                                     ext.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)) hasCsProj = true;
                            else if (ext.Equals(".vcxproj", StringComparison.OrdinalIgnoreCase)) hasCppManifest = true;
                            else if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
                            {
                                hasSln = true;
                                firstSlnPath ??= Path.Combine(curDir, n);
                            }
                            else if (ext.Equals(".rproj", StringComparison.OrdinalIgnoreCase)) extraLangType ??= "r";
                            else if (ext.Equals(".lrcat", StringComparison.OrdinalIgnoreCase) ||
                                     ext.Equals(".prproj", StringComparison.OrdinalIgnoreCase) ||
                                     ext.Equals(".aep", StringComparison.OrdinalIgnoreCase) ||
                                     ext.Equals(".als", StringComparison.OrdinalIgnoreCase) ||
                                     ext.Equals(".tscproj", StringComparison.OrdinalIgnoreCase) ||
                                     ext.Equals(".kdbx", StringComparison.OrdinalIgnoreCase))
                                hasLibraryMarker = true;
                            else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) hasExe = true;
                            else if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)) hasDll = true;
                            else if (GameArchiveExts.Contains(ext)) hasGameMarker = true;
                        }
                    }
                }

                // Skip Python/Conda environments by marker (pyvenv.cfg / conda-meta\) — catches rag-env\ too!
                if (hasVenvMarker && !_guard.IsLevelARoot(curDir))
                {
                    excluded += children.Count;
                    continue;
                }

                // Inspect .sln / .slnx when no direct .csproj/.vcxproj sits alongside it so C++-only solutions classify as cpp!
                if (hasSln && !hasCsProj && !hasCppManifest && !string.IsNullOrEmpty(firstSlnPath))
                {
                    InspectSlnProjects(firstSlnPath, ref hasCsProj, ref hasCppManifest);
                }

                bool hasDotNetOrCppManifest = hasCsProj || hasSln || hasCppManifest;
                bool hasCargo = extraLangType == "rust";
                bool hasUnityFolders = hasAssets && hasProjectSettings;
                bool isUnityRoot = hasUnityFolders &&
                    File.Exists(Path.Combine(curDir, "ProjectSettings", "ProjectVersion.txt"));
                bool isDatasetRoot = hasDataYaml || (hasImagesDir && (hasLabelsDir || hasAnnotationsDir));
                bool isModelRoot = (hasModelWeights && hasModelConfig) || hasGguf || hasTrainerState || hasCheckpointChild;
                bool isLibraryRoot = hasObsidian || hasLibraryMarker;

                // Evaluate Priority 1–9 project/dataset/library marker for curDir (never inside .obsidian or Known Folders!)
                ProjectUnitState unitForChildren = activeUnit;

                if (!IsDisallowedProjectRoot(curDir))
                {
                    var detected = DetectFolderMarker(
                        isUnityRoot, gameEngineType, hasCsProj, hasSln, hasCppManifest,
                        hasPyManifest || hasVenvChild, hasPackageJson, extraLangType,
                        isDatasetRoot, isLibraryRoot, hasGitMarker, isModelRoot);
                    // Markers alone can mislabel: a .git with loose .py scripts is Python, and a folder with both
                    // .csproj and .vcxproj but only .cs code is C#. Break those ties by counting source files.
                    if (detected.Type == "git" || detected.Type == "mixed")
                        detected = RefineBySourceCounts(curDir, detected);

                    if (detected.Type != null)
                    {
                        if (activeUnit == null)
                        {
                            unitForChildren = new ProjectUnitState
                            {
                                VolumeGuid = volumeGuid,
                                RootKey = parentKey,
                                BestType = detected.Type,
                                BestPriority = detected.Priority,
                                HasCSharp = hasCsProj || (hasSln && !hasCppManifest),
                                HasCpp = hasCppManifest,
                                LatestModifiedUtc = 0,
                            };
                            discoveredUnits.Add(unitForChildren);
                        }
                        else if (activeUnit.BestType != "library") // Never let .obsidian\snippets\Test.slnx hijack an Obsidian vault!
                        {
                            if (hasCsProj) activeUnit.HasCSharp = true;
                            if (hasCppManifest) activeUnit.HasCpp = true;

                            if (detected.Priority < activeUnit.BestPriority)
                            {
                                activeUnit.BestPriority = detected.Priority;
                                activeUnit.BestType = detected.Type;
                            }
                            if (activeUnit.BestPriority == 3 && activeUnit.HasCSharp && activeUnit.HasCpp)
                            {
                                activeUnit.BestType = "mixed";
                            }
                        }
                    }
                }

                // Subfolder-scoped portable app/game fingerprint: NEVER apply to Known Folders (Desktop/Downloads)!
                bool dirIsAppOrGame = inheritedApp ||
                    (!_guard.IsLevelARoot(curDir) &&
                     (hasGameMarker || (unitForChildren == null && hasExe && (hasDll || hasInternalDir))));   // F23: a project's build output (bin\ with .exe + .dll) is not an app

                bool markChildrenInsideProject = unitForChildren != null;

                foreach (var ch in children)
                {
                    if (ct.IsCancellationRequested) return false;
                    string fullChild = Path.Combine(curDir, ch.Name);

                    // Fail-closed reparse-tag allowlist: walk ONLY Cloud* & Dedup; skip ALL others!
                    if (ch.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(ch.ReparseTag))
                    {
                        excluded++;
                        continue;
                    }

                    if (ch.IsDirectory)
                    {
                        if (ShouldSkipDirectory(curDir, fullChild, ch.Name, hasUnityFolders, hasDotNetOrCppManifest, hasCargo, hasPackageJson))
                        {
                            excluded++;
                            continue;
                        }

                        bool childSys = inheritedSys || _guard.IsLevelBProtected(fullChild, out _, blockAncestors: false);
                        // Skip OS/AppData subtrees completely during default index
                        if (childSys && !inheritedSys)
                        {
                            excluded++;
                            continue;
                        }

                        string rel = MakeVolumeRelative(fullChild, volumeMount);
                        bool childCaseSensitive = isCaseSensitive || Win32Native.IsDirectoryCaseSensitive(fullChild);
                        string key = MakePathKey(rel, isCaseSensitive);

                        // M6: rows inside an explicitly scanned system folder are system rows (was always false).
                        batch.Add(BuildEntryRow(volumeGuid, key, parentKey, rel, ch, isSys: childSys, isApp: dirIsAppOrGame, insideProject: markChildrenInsideProject, scanGen));
                        stack.Push((fullChild, dirIsAppOrGame, childSys, childCaseSensitive, unitForChildren));
                    }
                    else
                    {
                        if (ShouldSkipFile(curDir, ch))
                        {
                            excluded++;
                            continue;
                        }

                        if (unitForChildren != null && ch.ModifiedUtcMs > unitForChildren.LatestModifiedUtc)
                            unitForChildren.LatestModifiedUtc = ch.ModifiedUtcMs;

                        string rel = MakeVolumeRelative(fullChild, volumeMount);
                        string key = MakePathKey(rel, isCaseSensitive);
                        batch.Add(BuildEntryRow(volumeGuid, key, parentKey, rel, ch, isSys: inheritedSys, isApp: dirIsAppOrGame, insideProject: markChildrenInsideProject, scanGen));
                    }

                    if (batch.Count >= 500)
                    {
                        FlushBatch(conn, batch);
                        Interlocked.Add(ref _scannedSoFar, batch.Count);
                        batch.Clear();
                    }
                }
            }

            if (batch.Count > 0)
            {
                FlushBatch(conn, batch);
                Interlocked.Add(ref _scannedSoFar, batch.Count);
                batch.Clear();
            }

            string rootRelKey = MakePathKey(MakeVolumeRelative(rootPath, volumeMount), rootCs);
            FlushDiscoveredProjects(conn, volumeGuid, rootRelKey, discoveredUnits, incompleteKeyPrefixes);

            return true;
        }

        private static void InspectSlnProjects(string slnPath, ref bool hasCsProj, ref bool hasCppManifest)
        {
            try
            {
                if (Win32Native.IsLiveCloudOnly(slnPath)) return;
                char[] buf = new char[32768];
                using (var sr = new StreamReader(new FileStream(slnPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8, true))
                {
                    int n = sr.Read(buf, 0, buf.Length);
                    if (n <= 0) return;
                    string head = new string(buf, 0, n);
                    if (head.IndexOf(".vcxproj", StringComparison.OrdinalIgnoreCase) >= 0) hasCppManifest = true;
                    if (head.IndexOf(".csproj", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        head.IndexOf(".fsproj", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        head.IndexOf(".vbproj", StringComparison.OrdinalIgnoreCase) >= 0) hasCsProj = true;
                }
            }
            catch { }
        }

        internal static (string Type, int Priority) RefineBySourceCounts(string dir, (string Type, int Priority) detected)
        {
            int cs = 0, cpp = 0, py = 0, js = 0, seen = 0;
            void CountIn(string d)
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(d))
                    {
                        if (++seen > 5000) return;
                        switch (Path.GetExtension(f).ToLowerInvariant())
                        {
                            case ".cs": cs++; break;
                            case ".c": case ".cc": case ".cpp": case ".cxx": case ".h": case ".hpp": cpp++; break;
                            case ".py": py++; break;
                            case ".js": case ".ts": case ".jsx": case ".tsx": js++; break;
                        }
                    }
                }
                catch { }
            }
            CountIn(dir);
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    string n = Path.GetFileName(sub);
                    if (n.StartsWith(".") || n.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("bin", StringComparison.OrdinalIgnoreCase) || n.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("out", StringComparison.OrdinalIgnoreCase) || n.Equals("build", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("venv", StringComparison.OrdinalIgnoreCase) || n.Equals(".venv", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (seen > 5000) break;
                    CountIn(sub);
                }
            }
            catch { }

            if (detected.Type == "mixed")
            {
                if (cs == 0 && cpp == 0) return detected;
                if (cs > 0 && cpp == 0) return ("csharp", detected.Priority);
                if (cpp > 0 && cs == 0) return ("cpp", detected.Priority);
                if (cpp >= 3 * cs) return ("cpp", detected.Priority);
                if (cs >= 3 * cpp) return ("csharp", detected.Priority);
                return detected;
            }
            // "git" with no manifest: use the dominant language, if any source files exist.
            int max = Math.Max(Math.Max(cs, cpp), Math.Max(py, js));
            if (max == 0) return detected;
            if (max == py) return ("python", detected.Priority);
            if (max == cs) return ("csharp", detected.Priority);
            if (max == cpp) return ("cpp", detected.Priority);
            return ("node", detected.Priority);
        }

        private static readonly Regex CheckpointDirRx = new Regex(@"^checkpoint-\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly HashSet<string> ModelWeightNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "pytorch_model.bin", "model.bin", "tf_model.h5", "flax_model.msgpack", "model.ckpt.index",
        };
        private static readonly HashSet<string> ModelConfigNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "config.json", "tokenizer.json", "tokenizer_config.json", "generation_config.json", "special_tokens_map.json",
            "vocab.json", "sentencepiece.bpe.model", "spiece.model",
        };

        private static (string Type, int Priority) DetectFolderMarker(
            bool isUnity, string gameEngineType, bool hasCsProj, bool hasSln, bool hasCpp,
            bool hasPyManifest, bool hasPackageJson, string extraLangType,
            bool isDataset, bool isLibrary, bool hasGit, bool isModel = false)
        {
            if (isUnity) return ("unity", 1);
            if (!string.IsNullOrEmpty(gameEngineType)) return (gameEngineType, 2);
            if (hasCsProj && hasCpp) return ("mixed", 3);
            if (hasCsProj) return ("csharp", 3);
            if (hasCpp) return ("cpp", 3);
            if (hasSln) return ("csharp", 3);
            if (hasPyManifest) return ("python", 4);
            if (hasPackageJson) return ("node", 5);
            if (!string.IsNullOrEmpty(extraLangType)) return (extraLangType, 6);
            if (isModel) return ("ml_model", 7);
            if (isDataset) return ("dataset", 7);
            if (isLibrary) return ("library", 8);
            if (hasGit) return ("git", 9);
            return (null, 99);
        }

        private static void FlushDiscoveredProjects(
            SqliteConnection conn,
            string volumeGuid,
            string rootKeyPrefix,
            List<ProjectUnitState> units,
            List<string> incompleteKeyPrefixes)
        {
            var activeKeys = new HashSet<string>(units.Where(u => !string.IsNullOrEmpty(u.RootKey)).Select(u => u.RootKey), StringComparer.Ordinal);
            using (var tx = conn.BeginTransaction())
            {
                // Clear stale project_type ONLY for folders in this scanned subtree that are no longer projects
                // (never wipe project_type mid-scan during batch flushes, and never touch incomplete subtrees!).
                var staleKeys = new List<string>();
                using (var sel = conn.CreateCommand())
                {
                    sel.Transaction = tx;
                    if (string.IsNullOrEmpty(rootKeyPrefix))
                    {
                        sel.CommandText = "SELECT rel_path_key FROM entries WHERE volume_guid = $vg AND project_type IS NOT NULL;";
                        sel.Parameters.AddWithValue("$vg", volumeGuid);
                    }
                    else
                    {
                        sel.CommandText = "SELECT rel_path_key FROM entries WHERE volume_guid = $vg AND project_type IS NOT NULL AND (rel_path_key = $exact OR rel_path_key LIKE $pref ESCAPE '\\');";
                        sel.Parameters.AddWithValue("$vg", volumeGuid);
                        sel.Parameters.AddWithValue("$exact", rootKeyPrefix);
                        sel.Parameters.AddWithValue("$pref", TextFolding.EscapeLike(rootKeyPrefix) + @"\\%");
                    }
                    using (var r = sel.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            string pk = r.GetString(0);
                            if (activeKeys.Contains(pk)) continue;
                            if (IsUnderAnyPrefix(pk, incompleteKeyPrefixes)) continue;
                            staleKeys.Add(pk);
                        }
                    }
                }

                if (staleKeys.Count > 0)
                {
                    using (var clr = conn.CreateCommand())
                    {
                        clr.Transaction = tx;
                        clr.CommandText = "UPDATE entries SET project_type = NULL, project_latest_utc = NULL WHERE volume_guid = $vg AND rel_path_key = $pk;";
                        var cVg = clr.Parameters.Add("$vg", SqliteType.Text);
                        var cPk = clr.Parameters.Add("$pk", SqliteType.Text);
                        cVg.Value = volumeGuid;
                        foreach (string sk in staleKeys)
                        {
                            cPk.Value = sk;
                            clr.ExecuteNonQuery();
                        }
                    }
                }

                if (units.Count > 0)
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
UPDATE entries
SET project_type = $pt,
    project_latest_utc = $lat,
    inside_project = 0
WHERE volume_guid = $vg AND rel_path_key IN ($pk, $pkl);";   // F24: the folder's own row may use either casing
                        var pPt = cmd.Parameters.Add("$pt", SqliteType.Text);
                        var pLat = cmd.Parameters.Add("$lat", SqliteType.Integer);
                        var pVg = cmd.Parameters.Add("$vg", SqliteType.Text);
                        var pPk = cmd.Parameters.Add("$pk", SqliteType.Text);
                        var pPkl = cmd.Parameters.Add("$pkl", SqliteType.Text);

                        foreach (var u in units)
                        {
                            if (string.IsNullOrEmpty(u.RootKey)) continue;
                            pPt.Value = u.BestType;
                            pLat.Value = u.LatestModifiedUtc > 0 ? (object)u.LatestModifiedUtc : DBNull.Value;
                            pVg.Value = u.VolumeGuid;
                            pPk.Value = u.RootKey;
                            pPkl.Value = u.RootKey.ToLowerInvariant();
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                tx.Commit();
            }
        }

        private static bool IsUnderAnyPrefix(string relPathKey, List<string> prefixes)
        {
            if (prefixes == null || prefixes.Count == 0 || string.IsNullOrEmpty(relPathKey)) return false;
            foreach (string p in prefixes)
            {
                if (string.IsNullOrEmpty(p)) return true;
                if (string.Equals(relPathKey, p, StringComparison.OrdinalIgnoreCase)) return true;
                if (relPathKey.Length > p.Length && relPathKey[p.Length] == '\\' &&
                    relPathKey.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private bool ShouldSkipDirectory(
            string parentDir,
            string fullDir,
            string name,
            bool parentIsUnity,
            bool parentHasDotNetOrCpp,
            bool parentHasCargo,
            bool parentHasPackageJson)
        {
            if (AlwaysSkipFolderNames.Contains(name)) return true;

            // .git internals (skip .git folder itself from traversal; Phase 3 records project marker on parent)
            if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) return true;

            // Profile root dot-folders (.ssh, .aws, .claude, .gemini, .vscode, .docker, ...)
            if (!string.IsNullOrEmpty(_guard.UserProfile) &&
                string.Equals(LocalPathGuard.TrimTrailing(parentDir), _guard.UserProfile, StringComparison.OrdinalIgnoreCase) &&
                name.StartsWith(".", StringComparison.Ordinal) && name.Length > 1)
                return true;

            // Contextual Unity skips (NEVER skips a user's Documents\Library\ or D:\Temp\!)
            if (parentIsUnity &&
                (name.Equals("Library", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("Obj", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("Logs", StringComparison.OrdinalIgnoreCase)))
                return true;

            // Contextual .NET / C++ / CMake / vcpkg skips
            if (parentHasDotNetOrCpp &&
                (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("x64", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("Release", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("Debug", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("build", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("out", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("vcpkg_installed", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (name.Equals("vcpkg_installed", StringComparison.OrdinalIgnoreCase)) return true;
            if (parentHasCargo && name.Equals("target", StringComparison.OrdinalIgnoreCase)) return true;
            if (parentHasPackageJson && (name.Equals(".next", StringComparison.OrdinalIgnoreCase) || name.Equals("dist", StringComparison.OrdinalIgnoreCase))) return true;

            return false;
        }

        private bool ShouldSkipFile(string parentDir, FastDirEntry ch)
        {
            string n = ch.Name;

            // Hidden/system junk (desktop.ini, Thumbs.db, .849C9593-* OneDrive metadata)
            if (ch.IsHiddenOrSystem &&
                (n.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                 n.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
                 n.StartsWith(".849C9593-", StringComparison.OrdinalIgnoreCase)))
                return true;

            // Office lock files (~$見積書.xlsx)
            if (n.StartsWith("~$", StringComparison.Ordinal)) return true;

            // In-progress browser/torrent downloads
            string ext = Path.GetExtension(n);
            if (InProgressDownloadExts.Contains(ext)) return true;

            // Smart *.tmp rule (v10: NEVER hide large real data files like fine_tune_dataset_*.tmp!)
            if (ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                if (ch.IsHiddenOrSystem || ch.SizeBytes <= 4096) return true;
            }

            // Profile root registry hives (NTUSER.DAT*, *.regtrans-ms, *.blf)
            if (!string.IsNullOrEmpty(_guard.UserProfile) &&
                string.Equals(LocalPathGuard.TrimTrailing(parentDir), _guard.UserProfile, StringComparison.OrdinalIgnoreCase))
            {
                if (n.StartsWith("NTUSER.DAT", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("UsrClass.dat", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".regtrans-ms", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".blf", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static EntryRow BuildEntryRow(
            string volumeGuid,
            string relPathKey,
            string parentKey,
            string relPath,
            FastDirEntry ch,
            bool isSys,
            bool isApp,
            bool insideProject,
            long scanGen)
        {
            string ext = "";
            if (!ch.IsDirectory)
            {
                // Dot-files without another dot (.gitignore, .env) have NO extension!
                int lastDot = ch.Name.LastIndexOf('.');
                if (lastDot > 0 && lastDot < ch.Name.Length - 1)
                    ext = ch.Name.Substring(lastDot + 1).ToUpperInvariant();
            }

            long? fnDateMs = null;
            if (TextFolding.TryParseFilenameDate(ch.Name, out DateTime fnDate))
                fnDateMs = new DateTimeOffset(fnDate).ToUnixTimeMilliseconds();

            return new EntryRow
            {
                VolumeGuid = volumeGuid,
                RelPathKey = relPathKey,
                FileIdBlob = ch.FileId,
                RelPath = relPath,
                ParentKey = parentKey,
                Name = ch.Name,
                NameFold = TextFolding.FoldForSearch(ch.Name),
                Ext = ext,
                IsDir = ch.IsDirectory,
                SizeBytes = ch.IsDirectory ? 0 : ch.SizeBytes,
                AllocBytes = ch.IsDirectory ? 0 : (ch.IsCloudOnly ? 0 : ch.AllocBytes),
                CreatedUtcMs = ch.CreatedUtcMs,
                ModifiedUtcMs = ch.ModifiedUtcMs,
                FilenameDateUtcMs = fnDateMs,
                IsCloudOnly = ch.IsCloudOnly,
                IsSystem = isSys,
                IsAppOrGame = isApp,
                InsideProject = insideProject,
                ScanGen = scanGen,
            };
        }

        private static void FlushBatch(SqliteConnection conn, List<EntryRow> batch, SqliteTransaction existingTx = null)
        {
            bool ownsTx = existingTx == null;
            var tx = existingTx ?? conn.BeginTransaction();
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    // H7 & kind=projects during scan: preserve existing project_type / project_latest_utc on upsert!
                    cmd.CommandText = @"
INSERT INTO entries (
    volume_guid, rel_path_key, file_id_blob, rel_path, parent_key, name, name_fold, ext,
    is_dir, size_bytes, alloc_bytes, created_utc, modified_utc, filename_date_utc,
    is_cloud_only, is_system, is_app_or_game, inside_project, project_type, project_latest_utc, scan_gen
) VALUES (
    $vg, $pk, $fid, $rp, $ppk, $nm, $nf, $ext,
    $dir, $sz, $al, $cr, $mo, $fd,
    $cl, $sys, $app, $inp, NULL, NULL, $gen
)
ON CONFLICT(volume_guid, rel_path_key) DO UPDATE SET
    file_id_blob      = COALESCE(excluded.file_id_blob, entries.file_id_blob),
    rel_path          = excluded.rel_path,
    parent_key        = excluded.parent_key,
    name              = excluded.name,
    name_fold         = excluded.name_fold,
    ext               = excluded.ext,
    is_dir            = excluded.is_dir,
    size_bytes        = excluded.size_bytes,
    alloc_bytes       = excluded.alloc_bytes,
    created_utc       = excluded.created_utc,
    modified_utc      = excluded.modified_utc,
    filename_date_utc = excluded.filename_date_utc,
    is_cloud_only     = excluded.is_cloud_only,
    is_system         = excluded.is_system,
    is_app_or_game    = excluded.is_app_or_game,
    inside_project    = excluded.inside_project,
    scan_gen          = excluded.scan_gen;";

                    var pVg = cmd.Parameters.Add("$vg", SqliteType.Text);
                    var pPk = cmd.Parameters.Add("$pk", SqliteType.Text);
                    var pFid = cmd.Parameters.Add("$fid", SqliteType.Blob);
                    var pRp = cmd.Parameters.Add("$rp", SqliteType.Text);
                    var pPpk = cmd.Parameters.Add("$ppk", SqliteType.Text);
                    var pNm = cmd.Parameters.Add("$nm", SqliteType.Text);
                    var pNf = cmd.Parameters.Add("$nf", SqliteType.Text);
                    var pExt = cmd.Parameters.Add("$ext", SqliteType.Text);
                    var pDir = cmd.Parameters.Add("$dir", SqliteType.Integer);
                    var pSz = cmd.Parameters.Add("$sz", SqliteType.Integer);
                    var pAl = cmd.Parameters.Add("$al", SqliteType.Integer);
                    var pCr = cmd.Parameters.Add("$cr", SqliteType.Integer);
                    var pMo = cmd.Parameters.Add("$mo", SqliteType.Integer);
                    var pFd = cmd.Parameters.Add("$fd", SqliteType.Integer);
                    var pCl = cmd.Parameters.Add("$cl", SqliteType.Integer);
                    var pSys = cmd.Parameters.Add("$sys", SqliteType.Integer);
                    var pApp = cmd.Parameters.Add("$app", SqliteType.Integer);
                    var pInp = cmd.Parameters.Add("$inp", SqliteType.Integer);
                    var pGen = cmd.Parameters.Add("$gen", SqliteType.Integer);

                    foreach (var r in batch)
                    {
                        pVg.Value = r.VolumeGuid;
                        pPk.Value = r.RelPathKey;
                        pFid.Value = (object)r.FileIdBlob ?? DBNull.Value;
                        pRp.Value = r.RelPath;
                        pPpk.Value = r.ParentKey;
                        pNm.Value = r.Name;
                        pNf.Value = r.NameFold;
                        pExt.Value = r.Ext;
                        pDir.Value = r.IsDir ? 1 : 0;
                        pSz.Value = r.SizeBytes;
                        pAl.Value = r.AllocBytes;
                        pCr.Value = r.CreatedUtcMs;
                        pMo.Value = r.ModifiedUtcMs;
                        pFd.Value = r.FilenameDateUtcMs.HasValue ? (object)r.FilenameDateUtcMs.Value : DBNull.Value;
                        pCl.Value = r.IsCloudOnly ? 1 : 0;
                        pSys.Value = r.IsSystem ? 1 : 0;
                        pApp.Value = r.IsAppOrGame ? 1 : 0;
                        pInp.Value = r.InsideProject ? 1 : 0;
                        pGen.Value = r.ScanGen;
                        cmd.ExecuteNonQuery();
                    }
                }
                if (ownsTx) tx.Commit();
            }
            finally
            {
                if (ownsTx) tx.Dispose();
            }
        }

        /// <summary>
        /// Deletes rows of a volume that lie under none of the current roots on that volume. A volume with a whole-drive
        /// root, or with no root at all (e.g. an unplugged USB drive), is left untouched.
        /// </summary>
        private static void PruneEntriesOutsideRoots(SqliteConnection conn, List<string> roots)
        {
            var prefixesByVol = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var wholeVolume = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in roots)
            {
                if (!Win32Native.TryGetVolumeGuid(root, out string vg, out string vm)) return;   // unsure: keep everything
                string rel = MakeVolumeRelative(root, vm);
                string key = MakePathKey(rel, Win32Native.IsDirectoryCaseSensitive(root));
                if (string.IsNullOrEmpty(key)) { wholeVolume.Add(vg); continue; }
                if (!prefixesByVol.TryGetValue(vg, out var list)) prefixesByVol[vg] = list = new List<string>();
                list.Add(key);
            }
            foreach (var kv in prefixesByVol)
            {
                if (wholeVolume.Contains(kv.Key) || kv.Value.Count > 200) continue;
                using (var cmd = conn.CreateCommand())
                {
                    var keep = new List<string>();
                    for (int i = 0; i < kv.Value.Count; i++)
                    {
                        keep.Add($"rel_path_key = $k{i} OR rel_path_key LIKE $p{i} ESCAPE '\\'");
                        cmd.Parameters.AddWithValue($"$k{i}", kv.Value[i]);
                        cmd.Parameters.AddWithValue($"$p{i}", TextFolding.EscapeLike(kv.Value[i]) + @"\\%");
                    }
                    cmd.CommandText = $"DELETE FROM entries WHERE volume_guid = $vg AND NOT ({string.Join(" OR ", keep)});";
                    cmd.Parameters.AddWithValue("$vg", kv.Key);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private static void PruneStaleEntries(SqliteConnection conn, string volumeGuid, string rootKeyPrefix, long scanGen, List<string> incompleteKeyPrefixes = null)
        {
            // M6: one NOT(...) clause per unreadable folder; SQLite refuses expressions deeper than 1,000.
            // With that many unreadable folders, keep everything (pruning is only a cleanup).
            if (incompleteKeyPrefixes != null && incompleteKeyPrefixes.Count > 200) return;
            using (var cmd = conn.CreateCommand())
            {
                var notIncompleteClauses = new List<string>();
                if (incompleteKeyPrefixes != null && incompleteKeyPrefixes.Count > 0)
                {
                    int idx = 0;
                    foreach (string inc in incompleteKeyPrefixes.Distinct(StringComparer.Ordinal))
                    {
                        if (string.IsNullOrEmpty(inc)) return; // Entire volume incomplete -> skip pruning!
                        string pExact = $"$ie{idx}";
                        string pPref = $"$ip{idx}";
                        notIncompleteClauses.Add($"NOT (rel_path_key = {pExact} OR rel_path_key LIKE {pPref} ESCAPE '\\')");
                        cmd.Parameters.AddWithValue(pExact, inc);
                        cmd.Parameters.AddWithValue(pPref, TextFolding.EscapeLike(inc) + @"\\%");
                        idx++;
                    }
                }
                string extraAnd = notIncompleteClauses.Count > 0
                    ? " AND " + string.Join(" AND ", notIncompleteClauses)
                    : "";

                if (string.IsNullOrEmpty(rootKeyPrefix))
                {
                    cmd.CommandText = $"DELETE FROM entries WHERE volume_guid = $vg AND scan_gen < $gen{extraAnd};";
                    cmd.Parameters.AddWithValue("$vg", volumeGuid);
                    cmd.Parameters.AddWithValue("$gen", scanGen);
                }
                else
                {
                    string esc = TextFolding.EscapeLike(rootKeyPrefix);
                    cmd.CommandText = $@"
DELETE FROM entries
WHERE volume_guid = $vg
  AND scan_gen < $gen
  AND rel_path_key LIKE $prefix ESCAPE '\'{extraAnd};";
                    // H17: only descendants. The caller prunes only while the root exists, and ScanSubtree never
                    // re-inserts the root row, so deleting it wiped the root folder's project_type.
                    cmd.Parameters.AddWithValue("$vg", volumeGuid);
                    cmd.Parameters.AddWithValue("$gen", scanGen);
                    cmd.Parameters.AddWithValue("$prefix", esc + @"\\%");
                }
                cmd.ExecuteNonQuery();
            }
        }

        private static void UpsertVolume(SqliteConnection conn, string volGuid, string mountPath, string fs, bool usnOk)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
INSERT INTO volumes(volume_guid, mount_path, file_system, usn_supported)
VALUES ($vg, $mp, $fs, $usn)
ON CONFLICT(volume_guid) DO UPDATE SET
    mount_path = excluded.mount_path,
    file_system = excluded.file_system,
    usn_supported = excluded.usn_supported;";
                cmd.Parameters.AddWithValue("$vg", volGuid);
                cmd.Parameters.AddWithValue("$mp", mountPath);
                cmd.Parameters.AddWithValue("$fs", fs ?? "");
                cmd.Parameters.AddWithValue("$usn", usnOk ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
        }

        private static void MarkVolumeScanned(SqliteConnection conn, string volGuid, long scanGen)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE volumes SET last_scan_utc = $now, last_scan_gen = $gen WHERE volume_guid = $vg;";
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$gen", scanGen);
                cmd.Parameters.AddWithValue("$vg", volGuid);
                cmd.ExecuteNonQuery();
            }
        }

        // ---- Live User-Root FileSystemWatcher (bare enqueue callback + single-path incremental upsert)

        private readonly ConcurrentDictionary<string, long> _overflowDebounceMs = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _knownMountedVolumeGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public void StartWatchers(IEnumerable<string> roots = null)
        {
            lock (_watcherLock)
            {
                StopWatchersInternal();
                var rawRoots = (roots != null && roots.Any()) ? roots.ToList() : GetDefaultScanRoots();
                var watchSpecs = new List<(string Path, bool Recursive)>();

                // Avoid recursive watching on the UserProfile root and the system drive root (prevents Windows /
                // AppData / browser / temp churn & kernel buffer overflow!): top level only, then each safe subfolder.
                string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                string profile = _guard.UserProfile;
                string usersDir = !string.IsNullOrEmpty(profile) ? Path.GetDirectoryName(LocalPathGuard.TrimTrailing(profile)) : null;
                void AddProfileSpecs(string prof)
                {
                    watchSpecs.Add((prof, false)); // Top-level profile files only
                    try
                    {
                        foreach (string sub in Directory.GetDirectories(prof))
                            if (IsSafeToWatch(sub, skipDotFolders: true)) watchSpecs.Add((sub, true));
                    }
                    catch { }
                }
                foreach (string r in rawRoots)
                {
                    if (!Directory.Exists(r)) continue;
                    string trim = LocalPathGuard.TrimTrailing(r);
                    if (!string.IsNullOrEmpty(profile) &&
                        string.Equals(trim, profile, StringComparison.OrdinalIgnoreCase))
                    {
                        AddProfileSpecs(trim);
                    }
                    else if (string.Equals(trim, LocalPathGuard.TrimTrailing(sysDrive), StringComparison.OrdinalIgnoreCase))
                    {
                        watchSpecs.Add((trim, false)); // Top-level C:\ files only
                        try
                        {
                            foreach (string sub in Directory.GetDirectories(trim))
                            {
                                // C:\Users: only this user's profile (other profiles are protected), the profile's own way.
                                if (!string.IsNullOrEmpty(usersDir) && string.Equals(LocalPathGuard.TrimTrailing(sub), usersDir, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (Directory.Exists(profile)) AddProfileSpecs(LocalPathGuard.TrimTrailing(profile));
                                    continue;
                                }
                                if (IsSafeToWatch(sub, skipDotFolders: false)) watchSpecs.Add((sub, true));
                            }
                        }
                        catch { }
                    }
                    else
                    {
                        watchSpecs.Add((trim, true));
                    }
                }

                try
                {
                    _knownMountedVolumeGuids = new HashSet<string>(
                        Win32Native.EnumerateMountedLocalVolumes(includeRemovable: true).Select(v => v.VolumeGuid),
                        StringComparer.OrdinalIgnoreCase);
                }
                catch { }

                foreach (var (r, recursive) in watchSpecs)
                {
                    TryAttachSingleWatcher(r, recursive);
                }

                if (!_powerSubscribed)
                {
                    try
                    {
                        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
                        _powerSubscribed = true;
                    }
                    catch { }
                }

                if (_watcherDrainTask == null || _watcherDrainTask.IsCompleted)
                {
                    _watcherDrainTask = Task.Run(() => DrainWatcherLoopAsync(_disposeCts.Token));
                }
            }
        }

        private void TryAttachSingleWatcher(string r, bool recursive)
        {
            if (!Directory.Exists(r)) return;
            // M6: one watcher per folder.
            if (_watchers.Any(w => string.Equals(LocalPathGuard.TrimTrailing(w.Path), LocalPathGuard.TrimTrailing(r), StringComparison.OrdinalIgnoreCase))) return;
            try
            {
                bool isCloud = _guard.GetCloudRootKind(r, out _) != CloudRootKind.None;
                var fsw = new FileSystemWatcher(r)
                {
                    IncludeSubdirectories = recursive,
                    InternalBufferSize = 65536,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                   NotifyFilters.LastWrite | NotifyFilters.Size |
                                   (isCloud ? NotifyFilters.Attributes : 0),
                };

                // Bare enqueue callback to minimize time inside kernel completion thread (v10 #4)
                fsw.Created += (_, e) => _watcherQueue.Enqueue(e.FullPath);
                fsw.Changed += (_, e) => _watcherQueue.Enqueue(e.FullPath);
                fsw.Deleted += (_, e) => _watcherQueue.Enqueue(e.FullPath);
                fsw.Renamed += (_, e) => _renameQueue.Enqueue((e.OldFullPath, e.FullPath));
                fsw.Error += (_, e) =>
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    long prev = _overflowDebounceMs.GetOrAdd(r, 0);
                    if (ManualRefreshOnly)
                        Console.Error.WriteLine($"[LocalFiles.Mcp] Watcher overflow on {r}; rescan deferred to the next manual refresh.");
                    else if (now - prev >= 60_000L) // Debounce overflow rescans to at most once per 60s per root!
                    {
                        _overflowDebounceMs[r] = now;
                        Console.Error.WriteLine($"[LocalFiles.Mcp] Watcher overflow on {r}: {e.GetException()?.Message}");
                        _ = ScanRootsAsync(new[] { r }, _disposeCts.Token);
                    }
                };
                fsw.EnableRaisingEvents = true;
                _watchers.Add(fsw);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[LocalFiles.Mcp] Could not watch {r}: {ex.Message}");
            }
        }

        private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume && !_disposeCts.IsCancellationRequested && !ManualRefreshOnly)
            {
                // Re-sweep after Windows sleep/hibernate resume because watcher can miss events during sleep!
                _ = ScanRootsAsync(null, _disposeCts.Token);
            }
        }

        private static bool IsProjectManifestName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string ext = Path.GetExtension(name);
            return name.Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("setup.py", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("go.mod", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("project.godot", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("data.yaml", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".vcxproj", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".uproject", StringComparison.OrdinalIgnoreCase);
        }

        private async Task DrainWatcherLoopAsync(CancellationToken ct)
        {
            var dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var renames = new List<(string OldPath, string NewPath)>();
            var manifestDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var arrived = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int tickCount = 0;
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(1500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                // Lightweight USB hotplug / BitLocker unlock polling (~every 15 seconds)
                tickCount++;
                if (tickCount % 10 == 0)
                {
                    CheckForNewlyMountedVolumes(ct);
                }

                // What could not be written the last time is still in these lists, before what came since.
                while (_renameQueue.TryDequeue(out var rn))
                    renames.Add(rn);
                while (_watcherQueue.TryDequeue(out string path))
                {
                    if (!string.IsNullOrEmpty(path)) dirty.Add(path);
                }
                if (dirty.Count == 0 && renames.Count == 0 && arrived.Count == 0 && manifestDirs.Count == 0) continue;

                // Single-path incremental upsert/delete + folder rename prefix cascade inside ONE transaction!
                bool acquired;
                try { acquired = WithWriteMutex(TimeSpan.FromSeconds(3), () =>
                {
                    using (var conn = OpenConnection())
                    using (var tx = conn.BeginTransaction())
                    {
                        long curGen = Math.Max(1, GetMetaLong(conn, "scan_gen"));
                        foreach (var (oldP, newP) in renames)
                        {
                            if (ct.IsCancellationRequested) break;
                            if (Directory.Exists(newP))
                                ApplyFolderRenameCascade(conn, oldP, newP, curGen, tx, arrived);
                            else
                            {
                                UpsertOrRemoveSinglePath(conn, oldP, curGen, tx);
                                UpsertOrRemoveSinglePath(conn, newP, curGen, tx);
                            }
                            if (IsProjectManifestName(Path.GetFileName(oldP)) || IsProjectManifestName(Path.GetFileName(newP)))
                            {
                                string pDir = Path.GetDirectoryName(newP);
                                if (!string.IsNullOrEmpty(pDir) && Directory.Exists(pDir)) manifestDirs.Add(pDir);
                            }
                        }

                        foreach (string p in dirty)
                        {
                            if (ct.IsCancellationRequested) break;
                            UpsertOrRemoveSinglePath(conn, p, curGen, tx, arrived);
                            if (IsProjectManifestName(Path.GetFileName(p)))
                            {
                                string pDir = Path.GetDirectoryName(p);
                                if (!string.IsNullOrEmpty(pDir) && Directory.Exists(pDir)) manifestDirs.Add(pDir);
                            }
                        }
                        tx.Commit();
                    }
                }); }
                catch (Exception ex)
                {
                    // A busy or briefly unreadable database must not end the loop: nothing would be noticed any more
                    // until the next start. Keep the events and try again.
                    Console.Error.WriteLine($"[LocalFiles.Mcp] Index update postponed: {ex.Message}");
                    acquired = false;
                }

                if (!acquired) continue;   // a scan holds the write mutex: again on the next tick, in the same order

                WatchNewTopLevelFolders(dirty.Concat(renames.Select(r => r.NewPath)));
                dirty.Clear();
                renames.Clear();

                // Re-evaluate project type when a project manifest file appears or disappears, and read the content
                // of folders that were moved or copied in.
                var rescan = TopmostFolders(manifestDirs.Concat(arrived.Where(Directory.Exists)));
                if (rescan.Count > 0 && !ct.IsCancellationRequested)
                {
                    bool busy = false;
                    try { await ScanRootsAsync(rescan, ct, () => busy = true).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    catch { busy = true; }
                    if (!busy) { arrived.Clear(); manifestDirs.Clear(); }   // otherwise again on the next tick
                }
                else { arrived.Clear(); manifestDirs.Clear(); }
            }
        }

        /// <summary>The user profile and the system drive are watched folder by folder: a folder created there later
        /// needs its own watcher.</summary>
        private void WatchNewTopLevelFolders(IEnumerable<string> paths)
        {
            lock (_watcherLock)
            {
                var tops = _watchers.Where(w => !w.IncludeSubdirectories).Select(w => LocalPathGuard.TrimTrailing(w.Path)).ToList();
                if (tops.Count == 0) return;
                foreach (string p in paths.ToList())
                {
                    string parent = Path.GetDirectoryName(p);
                    if (string.IsNullOrEmpty(parent) || !tops.Contains(LocalPathGuard.TrimTrailing(parent), StringComparer.OrdinalIgnoreCase)) continue;
                    if (!Directory.Exists(p)) continue;
                    bool inProfile = string.Equals(LocalPathGuard.TrimTrailing(parent), _guard.UserProfile, StringComparison.OrdinalIgnoreCase);
                    if (IsSafeToWatch(p, skipDotFolders: inProfile)) TryAttachSingleWatcher(p, true);
                }
            }
        }

        private bool IsSafeToWatch(string sub, bool skipDotFolders)
        {
            string name = Path.GetFileName(sub);
            if (string.IsNullOrEmpty(name)) return false;
            if (skipDotFolders && name.StartsWith(".", StringComparison.Ordinal)) return false;
            if (name.Equals("AppData", StringComparison.OrdinalIgnoreCase)) return false;
            uint attrs = Win32Native.GetLiveFileAttributes(sub);
            if ((attrs & Win32Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0 &&
                !Win32Native.IsAllowedWalkReparseTag(Win32Native.GetReparseTag(sub)))
                return false;
            if ((attrs & (uint)FileAttributes.System) != 0 && (attrs & (uint)FileAttributes.Directory) != 0
                && (attrs & Win32Native.FILE_ATTRIBUTE_REPARSE_POINT) == 0) return false;
            return !_guard.IsLevelBProtected(sub, out _, blockAncestors: false);
        }

        private void CheckForNewlyMountedVolumes(CancellationToken ct)
        {
            try
            {
                var current = Win32Native.EnumerateMountedLocalVolumes(includeRemovable: true);
                var currentSet = new HashSet<string>(current.Select(v => v.VolumeGuid), StringComparer.OrdinalIgnoreCase);
                var newlyAdded = new List<string>();
                string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                foreach (var v in current)
                {
                    if (string.Equals(v.MountPath, sysDrive, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!_knownMountedVolumeGuids.Contains(v.VolumeGuid) && Directory.Exists(v.MountPath))
                        newlyAdded.Add(LocalPathGuard.TrimTrailing(v.MountPath));
                }
                _knownMountedVolumeGuids = currentSet;
                // M6: an unplugged drive's watcher kept its handle forever (and re-plugging added a second one).
                lock (_watcherLock)
                {
                    for (int i = _watchers.Count - 1; i >= 0; i--)
                    {
                        bool gone;
                        try { gone = !Directory.Exists(_watchers[i].Path); } catch { gone = true; }
                        if (!gone) continue;
                        try { _watchers[i].EnableRaisingEvents = false; _watchers[i].Dispose(); } catch { }
                        _watchers.RemoveAt(i);
                    }
                }
                if (newlyAdded.Count > 0 && !ct.IsCancellationRequested)
                {
                    lock (_watcherLock)
                    {
                        foreach (string nr in newlyAdded) TryAttachSingleWatcher(nr, true);
                    }
                    if (!ManualRefreshOnly) _ = ScanRootsAsync(newlyAdded, ct);
                }
            }
            catch { }
        }

        public void ApplyFolderRenameCascade(SqliteConnection conn, string oldFullPath, string newFullPath, long scanGen, SqliteTransaction existingTx = null, ICollection<string> arrivedFolders = null)
        {
            if (string.IsNullOrWhiteSpace(oldFullPath) || string.IsNullOrWhiteSpace(newFullPath)) return;
            if (!Win32Native.TryGetVolumeGuid(newFullPath, out string volGuid, out string volMount)) return;

            string oldRel = MakeVolumeRelative(oldFullPath, volMount);
            string newRel = MakeVolumeRelative(newFullPath, volMount);
            if (string.IsNullOrEmpty(oldRel) || string.IsNullOrEmpty(newRel)) return;

            if (IsPathInsideSkippedDir(newFullPath))   // now in node_modules, .git …: no longer in the index
            {
                UpsertOrRemoveSinglePath(conn, oldFullPath, scanGen, existingTx);
                return;
            }

            bool cs = Directory.Exists(newFullPath) && Win32Native.IsDirectoryCaseSensitive(newFullPath);
            string newParentDir = Path.GetDirectoryName(newFullPath);
            bool siblingsByCase = !string.IsNullOrEmpty(newParentDir) && Directory.Exists(newParentDir) && Win32Native.IsDirectoryCaseSensitive(newParentDir);
            string oldKey = MakePathKey(oldRel, cs);
            string newKey = MakePathKey(newRel, cs);
            string oldKeyPrefix = oldKey + @"\";
            string newKeyPrefix = newKey + @"\";
            string oldRelPrefix = oldRel + @"\";
            string newRelPrefix = newRel + @"\";

            bool ownsTx = existingTx == null;
            var tx = existingTx ?? conn.BeginTransaction();
            try
            {
                // M6: keep the folder's own project detection across the rename (read BEFORE rewriting descendants
                // so we can compute every descendant's new inside_project in one pass — NEVER run a correlated
                // NOT EXISTS subquery over entries, which scans O(descendants * table_rows) = billions of ops!).
                object oldProjType = null, oldProjLatest = null;
                using (var get = conn.CreateCommand())
                {
                    get.Transaction = tx;
                    // F24: the folder's own row was keyed with its PARENT's case-sensitivity: try both spellings.
                    get.CommandText = "SELECT project_type, project_latest_utc FROM entries WHERE volume_guid = $vg AND rel_path_key IN ($ok, $okl) LIMIT 1;";
                    get.Parameters.AddWithValue("$vg", volGuid);
                    get.Parameters.AddWithValue("$ok", oldKey);
                    get.Parameters.AddWithValue("$okl", oldKey.ToLowerInvariant());
                    using (var r = get.ExecuteReader())
                        if (r.Read()) { oldProjType = r.IsDBNull(0) ? null : r.GetValue(0); oldProjLatest = r.IsDBNull(1) ? null : r.GetValue(1); }
                }

                string newParentKey = Path.GetDirectoryName(newKey) ?? "";
                bool parentInProj = ReadParentInheritedFlags(conn, tx, volGuid, newParentKey).InProj
                    || (cs && ReadParentInheritedFlags(conn, tx, volGuid, newParentKey.ToLowerInvariant()).InProj);
                bool nowInside = oldProjType != null || parentInProj;

                // Rewrite all descendant rel_path / rel_path_key / parent_key / inside_project rows in one pass!
                var updates = new List<(string OldPk, string NewPk, string NewRel, string NewParentKey, string ProjectType)>();
                List<string> nestedProjPrefixes = null;
                using (var sel = conn.CreateCommand())
                {
                    sel.Transaction = tx;
                    sel.CommandText = "SELECT rel_path_key, rel_path, parent_key, project_type FROM entries WHERE volume_guid = $vg AND rel_path_key LIKE $pref ESCAPE '\\';";
                    sel.Parameters.AddWithValue("$vg", volGuid);
                    sel.Parameters.AddWithValue("$pref", TextFolding.EscapeLike(oldKey) + @"\\%");
                    using (var r = sel.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            string pk = r.GetString(0);
                            string rp = r.GetString(1);
                            if (siblingsByCase && !rp.StartsWith(oldRelPrefix, StringComparison.Ordinal)) continue;   // "Foo" and "foo" are two folders here (LIKE sees one)
                            string ppk = r.GetString(2);
                            string pt = r.IsDBNull(3) ? null : r.GetString(3);
                            string npk = pk.StartsWith(oldKeyPrefix, StringComparison.OrdinalIgnoreCase)
                                ? newKeyPrefix + pk.Substring(oldKeyPrefix.Length) : pk;
                            string nrp = rp.StartsWith(oldRelPrefix, StringComparison.OrdinalIgnoreCase)
                                ? newRelPrefix + rp.Substring(oldRelPrefix.Length) : rp;
                            string nppk = string.Equals(ppk, oldKey, StringComparison.OrdinalIgnoreCase)
                                ? newKey
                                : (ppk.StartsWith(oldKeyPrefix, StringComparison.OrdinalIgnoreCase)
                                    ? newKeyPrefix + ppk.Substring(oldKeyPrefix.Length) : ppk);
                            updates.Add((pk, npk, nrp, nppk, pt));
                            if (!nowInside && pt != null)
                            {
                                if (nestedProjPrefixes == null) nestedProjPrefixes = new List<string>();
                                nestedProjPrefixes.Add(npk + @"\");
                            }
                        }
                    }
                }

                using (var upd = conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE OR REPLACE entries SET rel_path_key = $npk, rel_path = $nrp, parent_key = $nppk, inside_project = $ip, scan_gen = $gen WHERE volume_guid = $vg AND rel_path_key = $opk;";
                    var pNpk = upd.Parameters.Add("$npk", SqliteType.Text);
                    var pNrp = upd.Parameters.Add("$nrp", SqliteType.Text);
                    var pNppk = upd.Parameters.Add("$nppk", SqliteType.Text);
                    var pIp = upd.Parameters.Add("$ip", SqliteType.Integer);
                    var pGen = upd.Parameters.Add("$gen", SqliteType.Integer);
                    var pVg = upd.Parameters.Add("$vg", SqliteType.Text);
                    var pOpk = upd.Parameters.Add("$opk", SqliteType.Text);
                    foreach (var u in updates)
                    {
                        bool rowInside = nowInside;
                        if (!rowInside && nestedProjPrefixes != null)
                        {
                            for (int pi = 0; pi < nestedProjPrefixes.Count; pi++)
                            {
                                if (u.NewPk.StartsWith(nestedProjPrefixes[pi], StringComparison.OrdinalIgnoreCase))
                                {
                                    rowInside = true;
                                    break;
                                }
                            }
                        }
                        pNpk.Value = u.NewPk;
                        pNrp.Value = u.NewRel;
                        pNppk.Value = u.NewParentKey;
                        pIp.Value = rowInside ? 1 : 0;
                        pGen.Value = scanGen;
                        pVg.Value = volGuid;
                        pOpk.Value = u.OldPk;
                        upd.ExecuteNonQuery();
                    }
                }

                // Remove old directory row & upsert the renamed directory row in the same transaction
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM entries WHERE volume_guid = $vg AND rel_path_key IN ($ok, $okl);";   // F24
                    del.Parameters.AddWithValue("$vg", volGuid);
                    del.Parameters.AddWithValue("$ok", oldKey);
                    del.Parameters.AddWithValue("$okl", oldKey.ToLowerInvariant());
                    del.ExecuteNonQuery();
                }

                UpsertOrRemoveSinglePath(conn, newFullPath, scanGen, tx, arrivedFolders);
                if (oldProjType != null)
                {
                    using (var setP = conn.CreateCommand())
                    {
                        setP.Transaction = tx;
                        setP.CommandText = "UPDATE entries SET project_type = $pt, project_latest_utc = $pl WHERE volume_guid = $vg AND rel_path_key IN ($nk, $nkl) AND project_type IS NULL;";   // F24
                        setP.Parameters.AddWithValue("$pt", oldProjType);
                        setP.Parameters.AddWithValue("$pl", oldProjLatest ?? (object)DBNull.Value);
                        setP.Parameters.AddWithValue("$vg", volGuid);
                        setP.Parameters.AddWithValue("$nk", newKey);
                        setP.Parameters.AddWithValue("$nkl", newKey.ToLowerInvariant());
                        setP.ExecuteNonQuery();
                    }
                }
                if (ownsTx) tx.Commit();
            }
            finally
            {
                if (ownsTx) tx.Dispose();
            }
        }

        public void SyncAffectedPaths(IEnumerable<string> fullPaths)
        {
            SyncMovesAndPaths(null, fullPaths);
        }

        /// <summary>
        /// Speed Fix A: Immediately updates local_index.db in ONE SQLite transaction after Move / Rename /
        /// Copy / Recycle / Archive / Extract / Undo.
        ///   - Same-volume file moves use ONE prepared in-place UPDATE (0 Win32 file opens, 1 WAL commit!).
        ///   - Falls back to UpsertOrRemoveSinglePath(conn, tx, ...) when 0 rows affected, on collision,
        ///     or when source/destination parents differ in is_system / is_app_or_game / inside_project.
        /// </summary>
        public void SyncMovesAndPaths(
            IEnumerable<(string Source, string Destination, bool IsDirectory)> movedOrRenamed,
            IEnumerable<string> affectedPaths)
        {
            var moves = (movedOrRenamed ?? Enumerable.Empty<(string, string, bool)>()).ToList();
            var list = (affectedPaths ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (moves.Count == 0 && list.Count == 0) return;

            var rescansNeeded = new List<string>();
            bool acquired = WithWriteMutex(TimeSpan.FromSeconds(15), () =>
            {
                var parentVolCache = new Dictionary<string, (string Vg, string Vm, bool IsNtfsOrRefs, bool IsRefs)>(StringComparer.OrdinalIgnoreCase);
                var parentCsCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                var parentFlagsCache = new Dictionary<string, (bool Sys, bool App, bool InProj)>(StringComparer.OrdinalIgnoreCase);

                (string Vg, string Vm, bool IsNtfsOrRefs, bool IsRefs) GetVolForParent(string dir)
                {
                    if (string.IsNullOrEmpty(dir)) return (null, null, false, false);
                    if (parentVolCache.TryGetValue(dir, out var cached)) return cached;
                    if (!Win32Native.TryGetVolumeGuid(dir, out string vg, out string vm))
                    {
                        parentVolCache[dir] = (null, null, false, false);
                        return (null, null, false, false);
                    }
                    string fs = Win32Native.GetFileSystemName(vm);
                    bool refs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
                    bool ntfsOrRefs = refs || string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase);
                    var val = (vg, vm, ntfsOrRefs, refs);
                    parentVolCache[dir] = val;
                    return val;
                }

                bool GetCsForParent(string dir)
                {
                    if (string.IsNullOrEmpty(dir)) return false;
                    if (parentCsCache.TryGetValue(dir, out bool cached)) return cached;
                    bool cs = Directory.Exists(dir) && Win32Native.IsDirectoryCaseSensitive(dir);
                    parentCsCache[dir] = cs;
                    return cs;
                }

                using (var conn = OpenConnection())
                using (var tx = conn.BeginTransaction())
                {
                    long curGen = Math.Max(1, GetMetaLong(conn, "scan_gen"));
                    var handledMovePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    (bool Sys, bool App, bool InProj) GetParentFlags(string dir, string vg, string vm, bool cs)
                    {
                        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(vg)) return (false, false, false);
                        if (parentFlagsCache.TryGetValue(dir, out var cf)) return cf;
                        var f = ReadParentInheritedFlags(conn, tx, vg, MakePathKey(MakeVolumeRelative(dir, vm), cs));
                        parentFlagsCache[dir] = f;
                        return f;
                    }

                    using (var moveFileCmd = conn.CreateCommand())
                    {
                        moveFileCmd.Transaction = tx;
                        moveFileCmd.CommandText = @"
UPDATE entries
SET rel_path_key = $newKey,
    rel_path     = $newRel,
    parent_key   = $newParent,
    name         = $newName,
    name_fold    = $newFold,
    ext          = $newExt,
    filename_date_utc = $newFnDate,
    scan_gen     = $gen
WHERE volume_guid = $vg AND rel_path_key = $oldKey;";
                        var pNewKey = moveFileCmd.Parameters.Add("$newKey", SqliteType.Text);
                        var pNewRel = moveFileCmd.Parameters.Add("$newRel", SqliteType.Text);
                        var pNewParent = moveFileCmd.Parameters.Add("$newParent", SqliteType.Text);
                        var pNewName = moveFileCmd.Parameters.Add("$newName", SqliteType.Text);
                        var pNewFold = moveFileCmd.Parameters.Add("$newFold", SqliteType.Text);
                        var pNewExt = moveFileCmd.Parameters.Add("$newExt", SqliteType.Text);
                        var pNewFnDate = moveFileCmd.Parameters.Add("$newFnDate", SqliteType.Integer);   // M6
                        var pGen = moveFileCmd.Parameters.Add("$gen", SqliteType.Integer);
                        var pVg = moveFileCmd.Parameters.Add("$vg", SqliteType.Text);
                        var pOldKey = moveFileCmd.Parameters.Add("$oldKey", SqliteType.Text);

                        foreach (var (src, dst, isDir) in moves)
                        {
                            if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst)) continue;
                            if (isDir)
                            {
                                if (Directory.Exists(dst))
                                {
                                    var vSrc = GetVolForParent(Path.GetDirectoryName(src) ?? src);
                                    var vDst = GetVolForParent(dst);
                                    if (!string.IsNullOrEmpty(vSrc.Vg) && string.Equals(vSrc.Vg, vDst.Vg, StringComparison.OrdinalIgnoreCase))
                                    {
                                        ApplyFolderRenameCascade(conn, src, dst, curGen, tx, rescansNeeded);
                                    }
                                    else
                                    {
                                        UpsertOrRemoveSinglePath(conn, src, curGen, tx);
                                        rescansNeeded.Add(dst);
                                    }
                                    handledMovePaths.Add(src);
                                    handledMovePaths.Add(dst);
                                }
                                continue;
                            }

                            // Fast path for same-volume file move: ONE prepared UPDATE, zero Win32 file opens!
                            string srcParent = Path.GetDirectoryName(src) ?? "";
                            string dstParent = Path.GetDirectoryName(dst) ?? "";
                            var vS = GetVolForParent(srcParent);
                            var vD = GetVolForParent(dstParent);
                            if (string.IsNullOrEmpty(vS.Vg) || !string.Equals(vS.Vg, vD.Vg, StringComparison.OrdinalIgnoreCase))
                                continue;

                            bool srcCs = GetCsForParent(srcParent);
                            bool dstCs = GetCsForParent(dstParent);
                            var fSrc = GetParentFlags(srcParent, vS.Vg, vS.Vm, srcCs);
                            var fDst = GetParentFlags(dstParent, vD.Vg, vD.Vm, dstCs);
                            if (fSrc != fDst) continue; // Flags changed across project/app boundary -> fallback to full upsert

                            string oldRel = MakeVolumeRelative(src, vS.Vm);
                            string newRel = MakeVolumeRelative(dst, vD.Vm);
                            string newParentRel = MakeVolumeRelative(dstParent, vD.Vm);
                            string newName = Path.GetFileName(dst);
                            string newExt = "";
                            int lastDot = newName.LastIndexOf('.');
                            if (lastDot > 0 && lastDot < newName.Length - 1)
                                newExt = newName.Substring(lastDot + 1).ToUpperInvariant();

                            pNewKey.Value = MakePathKey(newRel, dstCs);
                            pNewRel.Value = newRel;
                            pNewParent.Value = MakePathKey(newParentRel, dstCs);
                            pNewName.Value = newName;
                            pNewFold.Value = TextFolding.FoldForSearch(newName);
                            pNewExt.Value = newExt;
                            // M6: a rename can add or change a date in the name ("報告書_20260101.pdf").
                            pNewFnDate.Value = TextFolding.TryParseFilenameDate(newName, out DateTime fnd)
                                ? (object)new DateTimeOffset(fnd).ToUnixTimeMilliseconds() : DBNull.Value;
                            pGen.Value = curGen;
                            pVg.Value = vS.Vg;
                            pOldKey.Value = MakePathKey(oldRel, srcCs);

                            try
                            {
                                if (moveFileCmd.ExecuteNonQuery() > 0)
                                {
                                    handledMovePaths.Add(src);
                                    handledMovePaths.Add(dst);
                                }
                            }
                            catch (SqliteException)
                            {
                                // Key collision -> fall back to full delete + upsert below
                            }
                        }
                    }

                    foreach (string p in list)
                    {
                        if (handledMovePaths.Contains(p)) continue;
                        UpsertOrRemoveSinglePath(conn, p, curGen, tx, rescansNeeded);
                    }

                    tx.Commit();
                }
            });

            if (!acquired)
            {
                // Never drop updates if a background scan temporarily holds the mutex: enqueue for watcher drain!
                foreach (var (src, dst, isDir) in moves)
                    if (isDir) _renameQueue.Enqueue((src, dst));
                foreach (string p in list)
                    _watcherQueue.Enqueue(p);
                return;
            }

            if (rescansNeeded.Count > 0)
            {
                try { ScanRootsAsync(TopmostFolders(rescansNeeded), _disposeCts.Token).GetAwaiter().GetResult(); } catch { }
            }
        }

        private HashSet<string> _absentVolumes;
        private long _absentVolumesTick;
        private readonly object _absentVolumesLock = new object();

        /// <summary>Indexed volumes that are not connected now (USB drive unplugged, BitLocker locked). Checked at most every 2 s.</summary>
        internal HashSet<string> GetAbsentVolumes()
        {
            lock (_absentVolumesLock)
            {
                if (_absentVolumes != null && unchecked((uint)(Environment.TickCount - (int)_absentVolumesTick)) < 2000) return _absentVolumes;
                var known = new List<(string Guid, string Mount)>();
                using (var conn = OpenConnection(readOnly: true))
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT volume_guid, mount_path FROM volumes;";
                    using (var r = cmd.ExecuteReader())
                        while (r.Read()) known.Add((r.GetString(0), r.GetString(1)));
                }
                var absent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var v in known)
                {
                    if (!Directory.Exists(v.Mount) || !Win32Native.TryGetVolumeGuid(v.Mount, out string live, out _)
                        || !string.Equals(live, v.Guid, StringComparison.OrdinalIgnoreCase))
                        absent.Add(v.Guid);
                }
                _absentVolumes = absent;
                _absentVolumesTick = Environment.TickCount;
                return absent;
            }
        }

        public List<ContentCandidateRow> ListContentCandidates(HashSet<string> extensions, long maxPlainTextBytes = 5L * 1024 * 1024)
        {
            var rows = new List<ContentCandidateRow>();
            if (extensions == null || extensions.Count == 0) return rows;

            using (var conn = OpenConnection(readOnly: true))
            using (var cmd = conn.CreateCommand())
            {
                var extParams = new List<string>();
                int idx = 0;
                foreach (string ext in extensions)
                {
                    string pn = $"$e{idx++}";
                    extParams.Add(pn);
                    cmd.Parameters.AddWithValue(pn, ext.TrimStart('.').ToUpperInvariant());
                }

                // Exclude system, app/game, inside_project, and oversized plain-text/CSV/MD files (> 5 MB)
                cmd.CommandText = $@"
SELECT e.volume_guid, e.rel_path_key, e.file_id_blob, v.mount_path, e.rel_path,
       e.ext, e.size_bytes, e.modified_utc, e.is_cloud_only
FROM entries e
JOIN volumes v ON v.volume_guid = e.volume_guid
WHERE e.is_dir = 0
  AND e.is_system = 0
  AND e.is_app_or_game = 0
  AND e.inside_project = 0
  AND e.ext IN ({string.Join(", ", extParams)})
  AND (e.ext NOT IN ('TXT', 'CSV', 'MD', 'DXF') OR e.size_bytes <= $maxTxt);";
                cmd.Parameters.AddWithValue("$maxTxt", maxPlainTextBytes);

                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        string vg = r.GetString(0);
                        string rpk = r.GetString(1);
                        byte[] fid = r.IsDBNull(2) ? null : (byte[])r.GetValue(2);
                        string mp = r.GetString(3);
                        string rp = r.GetString(4);
                        string fullPath = Path.Combine(mp, rp);

                        rows.Add(new ContentCandidateRow
                        {
                            VolumeGuid = vg,
                            RelPathKey = rpk,
                            FileIdBlob = fid,
                            FullPath = fullPath,
                            Ext = r.GetString(5),
                            SizeBytes = r.GetInt64(6),
                            ModifiedUtcMs = r.GetInt64(7),
                            IsCloudOnly = r.GetInt32(8) != 0,
                        });
                    }
                }
            }
            return rows;
        }

        /// <summary>
        /// Checks whether ANY hardlink sharing the same (volume_guid, file_id_blob) lives inside privatePaths (v10 #25).
        /// </summary>
        /// <summary>
        /// Loads the set of all (volume_guid + ":" + base64(file_id_blob)) belonging to any file inside
        /// privatePaths in ONE read-only SQLite query (avoids per-candidate DB opens during content indexing!).
        /// </summary>
        public HashSet<string> GetPrivateFileIds()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (_guard.PrivatePaths.Count == 0) return set;

            // Throws when the index cannot be read: an empty answer would let copies of private files be indexed.
            using (var conn = OpenConnection(readOnly: true))
            using (var cmd = conn.CreateCommand())
            {
                var clauses = new List<string>();
                int idx = 0;
                foreach (string priv in _guard.PrivatePaths)
                {
                    if (!Win32Native.TryGetVolumeGuid(priv, out string vg, out string vm)) continue;
                    string relP = MakeVolumeRelative(priv, vm);
                    string key = MakePathKey(relP, false);
                    // H20: inside a case-sensitive (WSL) folder the stored key keeps its case: match both spellings.
                    clauses.Add($"(volume_guid = $vg{idx} AND (rel_path_key IN ($pk{idx}, $pkr{idx}) OR rel_path_key LIKE $pp{idx} ESCAPE '\\'))");
                    cmd.Parameters.AddWithValue($"$vg{idx}", vg);
                    cmd.Parameters.AddWithValue($"$pk{idx}", key);
                    cmd.Parameters.AddWithValue($"$pkr{idx}", relP);
                    cmd.Parameters.AddWithValue($"$pp{idx}", TextFolding.EscapeLike(key) + @"\\%");
                    idx++;
                }
                if (clauses.Count == 0) return set;

                cmd.CommandText = $"SELECT volume_guid, file_id_blob FROM entries WHERE file_id_blob IS NOT NULL AND ({string.Join(" OR ", clauses)});";
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        string vg = r.GetString(0);
                        byte[] fid = (byte[])r.GetValue(1);
                        if (fid != null && fid.Length > 0)
                            set.Add(vg + ":" + Convert.ToBase64String(fid));
                    }
                }
            }
            return set;
        }

        public bool IsAnyHardlinkPrivate(string volumeGuid, byte[] fileIdBlob)
        {
            if (fileIdBlob == null || fileIdBlob.Length == 0 || _guard.PrivatePaths.Count == 0) return false;
            using (var conn = OpenConnection(readOnly: true))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
SELECT v.mount_path, e.rel_path
FROM entries e
JOIN volumes v ON v.volume_guid = e.volume_guid
WHERE e.volume_guid = $vg AND e.file_id_blob = $fid;";
                cmd.Parameters.AddWithValue("$vg", volumeGuid);
                cmd.Parameters.AddWithValue("$fid", fileIdBlob);
                using (var r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        string full = Path.Combine(r.GetString(0), r.GetString(1));
                        if (_guard.IsPrivatePath(full)) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>B3: Stop also ends a query that is still reading the index file from the disk (about 10 s when it is not cached).</summary>
        private static T StopQueryOnCancel<T>(SqliteConnection conn, CancellationToken ct, Func<T> query)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using (ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle)))
                    return query();
            }
            catch (SqliteException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }

        /// <summary>Like ListAllMatchingPaths, with name, folder flag, size, mtime and cloud state (for analysis tools).</summary>
        public List<LocalSearchHit> ListAllMatchingHits(LocalSearchQuery q, int maxFetch, PrivacyRedactor redactor = null, CancellationToken ct = default)
        {
            q = q ?? new LocalSearchQuery();
            BuildSearchWhere(q, redactor, out string whereSql, out _, out _, out var parms);
            var hits = new List<LocalSearchHit>();
            using (var conn = OpenConnection(readOnly: true))
            using (var cmd = BuildCommand(conn, $@"SELECT v.mount_path, e.rel_path, e.name, e.ext, e.is_dir, e.size_bytes, e.modified_utc, e.is_cloud_only
FROM entries e JOIN volumes v ON v.volume_guid = e.volume_guid {whereSql} LIMIT $lim;", parms))
            {
                cmd.Parameters.AddWithValue("$lim", Math.Max(1, maxFetch));
                return StopQueryOnCancel(conn, ct, () =>
                {
                    using (var r = cmd.ExecuteReader())
                        while (r.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            hits.Add(new LocalSearchHit
                            {
                                FullPath = Path.Combine(r.GetString(0), r.GetString(1)),
                                Name = r.GetString(2),
                                Extension = r.GetString(3),
                                IsDirectory = r.GetInt64(4) != 0,
                                SizeBytes = r.GetInt64(5),
                                ModifiedUtcMs = r.GetInt64(6),
                                IsCloudOnly = r.GetInt64(7) != 0,
                            });
                        }
                    return hits;
                });
            }
        }

        public List<string> ListAllMatchingPaths(LocalSearchQuery q, int maxFetch, out int totalCount, PrivacyRedactor redactor = null, CancellationToken ct = default)
        {
            q = q ?? new LocalSearchQuery();
            BuildSearchWhere(q, redactor, out string whereSql, out string orderSql, out _, out var parms);
            var paths = new List<string>();

            using (var conn = OpenConnection(readOnly: true))
            {
                using (var cntCmd = BuildCommand(conn, $"SELECT COUNT(*) FROM entries e {whereSql};", parms))
                    totalCount = Convert.ToInt32(StopQueryOnCancel(conn, ct, () => cntCmd.ExecuteScalar()), CultureInfo.InvariantCulture);

                string sql = $@"
SELECT v.mount_path, e.rel_path
FROM entries e
JOIN volumes v ON v.volume_guid = e.volume_guid
{whereSql}
ORDER BY {orderSql}
LIMIT $lim;";
                using (var cmd = BuildCommand(conn, sql, parms))
                {
                    cmd.Parameters.AddWithValue("$lim", Math.Max(1, maxFetch));
                    return StopQueryOnCancel(conn, ct, () =>
                    {
                        using (var r = cmd.ExecuteReader())
                            while (r.Read())
                            {
                                ct.ThrowIfCancellationRequested();
                                paths.Add(Path.Combine(r.GetString(0), r.GetString(1)));
                            }
                        return paths;
                    });
                }
            }
        }

        private static (bool Sys, bool App, bool InProj) ReadParentInheritedFlags(SqliteConnection conn, SqliteTransaction tx, string volGuid, string parentKey)
        {
            if (string.IsNullOrEmpty(parentKey)) return (false, false, false);
            try
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT is_system, is_app_or_game, inside_project, project_type FROM entries WHERE volume_guid = $vg AND rel_path_key = $pk LIMIT 1;";
                    cmd.Parameters.AddWithValue("$vg", volGuid);
                    cmd.Parameters.AddWithValue("$pk", parentKey);
                    using (var r = cmd.ExecuteReader())
                    {
                        if (r.Read())
                        {
                            bool sys = r.GetInt32(0) != 0;
                            bool app = r.GetInt32(1) != 0;
                            bool inp = r.GetInt32(2) != 0 || !r.IsDBNull(3);
                            return (sys, app, inp);
                        }
                    }
                }
            }
            catch { }
            return (false, false, false);
        }

        private bool IsPathInsideSkippedDir(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return false;
            string[] segs = fullPath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            // Skip drive segment (index 0)
            for (int i = 1; i < segs.Length; i++)
            {
                string s = segs[i];
                if (AlwaysSkipFolderNames.Contains(s) ||
                    s.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                    s.Equals("vcpkg_installed", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            if (!string.IsNullOrEmpty(_guard.UserProfile) &&
                LocalPathGuard.IsSameOrDescendant(_guard.UserProfile, fullPath) &&
                fullPath.Length > _guard.UserProfile.Length + 1)
            {
                string rel = fullPath.Substring(_guard.UserProfile.Length).TrimStart('\\');
                int cut = rel.IndexOf('\\');
                string first = cut >= 0 ? rel.Substring(0, cut) : rel;
                if (first.StartsWith(".", StringComparison.Ordinal) && first.Length > 1) return true;
                if (first.Equals("AppData", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <param name="arrivedFolders">Receives a folder that is new to the index but already has content (moved in,
        /// copied, unzipped): Windows reports only the folder itself, so its content must be scanned.</param>
        public void UpsertOrRemoveSinglePath(SqliteConnection conn, string fullPath, long scanGen, SqliteTransaction existingTx = null, ICollection<string> arrivedFolders = null)
        {
            try
            {
                if (_guard.IsLevelBProtected(fullPath, out _, blockAncestors: false)) return;
                if (IsPathInsideSkippedDir(fullPath)) return; // H7: never index node_modules / .git / AppData from live watcher!
                if (!Win32Native.TryGetVolumeGuid(fullPath, out string volGuid, out string volMount)) return;

                string parent = Path.GetDirectoryName(fullPath);
                bool parentCs = !string.IsNullOrEmpty(parent) && Directory.Exists(parent) && Win32Native.IsDirectoryCaseSensitive(parent);
                string rel = MakeVolumeRelative(fullPath, volMount);
                string key = MakePathKey(rel, parentCs);

                uint attrs = Win32Native.GetLiveFileAttributes(fullPath);
                if (attrs == Win32Native.INVALID_FILE_ATTRIBUTES)
                {
                    // Deleted or renamed away
                    using (var del = conn.CreateCommand())
                    {
                        del.Transaction = existingTx;
                        string esc = TextFolding.EscapeLike(key);
                        del.CommandText = "DELETE FROM entries WHERE volume_guid = $vg AND (rel_path_key = $k OR rel_path_key LIKE $p ESCAPE '\\');";
                        del.Parameters.AddWithValue("$vg", volGuid);
                        del.Parameters.AddWithValue("$k", key);
                        del.Parameters.AddWithValue("$p", esc + @"\\%");
                        del.ExecuteNonQuery();
                    }
                    return;
                }

                // Fail-closed reparse allowlist
                if ((attrs & Win32Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0 &&
                    !Win32Native.IsAllowedWalkReparseTag(Win32Native.GetReparseTag(fullPath)))
                    return;

                bool isDir = (attrs & Win32Native.FILE_ATTRIBUTE_DIRECTORY) != 0;
                bool isCloud = Win32Native.IsCloudOnlyAttributes(attrs);

                // H7: Populate file_id_blob on NTFS/ReFS so hardlink-privacy checks never break on edited files!
                string fs = Win32Native.GetFileSystemName(volMount);
                bool isRefs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
                bool isNtfsOrRefs = isRefs || string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase);
                byte[] fileIdBlob = null;
                if (isNtfsOrRefs)
                    Win32Native.TryGetFileIdBlob(fullPath, isRefs, out fileIdBlob);

                var info = isDir ? (FileSystemInfo)new DirectoryInfo(fullPath) : new FileInfo(fullPath);
                var entry = new FastDirEntry
                {
                    Name = info.Name,
                    Attributes = attrs,
                    SizeBytes = isDir ? 0 : ((FileInfo)info).Length,
                    AllocBytes = isDir || isCloud ? 0 : Win32Native.GetAllocationSize(fullPath, ((FileInfo)info).Length),
                    CreatedUtcMs = new DateTimeOffset(info.CreationTimeUtc).ToUnixTimeMilliseconds(),
                    ModifiedUtcMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                    FileId = fileIdBlob,
                };

                if (!isDir && ShouldSkipFile(parent ?? "", entry)) return;

                string parentRel = string.IsNullOrEmpty(parent) ? "" : MakeVolumeRelative(parent, volMount);
                string parentKey = MakePathKey(parentRel, parentCs);

                // H7: Inherit is_system / is_app_or_game / inside_project from parent (and guard app/game check!)
                var parentFlags = ReadParentInheritedFlags(conn, existingTx, volGuid, parentKey);
                bool isApp = parentFlags.App || _guard.IsAppOrGameProtected(fullPath, out _, checkDescendants: false);
                bool insideProj = parentFlags.InProj;

                bool arrived = isDir && arrivedFolders != null && !isCloud && IsUnknownFolder(conn, existingTx, volGuid, key)
                    && !(insideProj && LocalAnalysisService.IsBuildOrRuntimeSubpath(fullPath, isDir: true));

                var row = BuildEntryRow(volGuid, key, parentKey, rel, entry, isSys: parentFlags.Sys, isApp: isApp, insideProject: insideProj, scanGen);
                FlushBatch(conn, new List<EntryRow> { row }, existingTx);
                if (arrived && Directory.EnumerateFileSystemEntries(Win32Native.ToLongPath(fullPath)).Any()) arrivedFolders.Add(fullPath);
            }
            catch { }
        }

        /// <summary>True when the index has neither the folder nor anything in it.</summary>
        private static bool IsUnknownFolder(SqliteConnection conn, SqliteTransaction tx, string volGuid, string key)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM entries WHERE volume_guid = $vg AND rel_path_key = $k) OR EXISTS(SELECT 1 FROM entries WHERE volume_guid = $vg AND parent_key = $k);";
                cmd.Parameters.AddWithValue("$vg", volGuid);
                cmd.Parameters.AddWithValue("$k", key);
                return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0;
            }
        }

        /// <summary>Removes folders that lie inside another folder of the list.</summary>
        private static List<string> TopmostFolders(IEnumerable<string> folders)
        {
            var top = new List<string>();
            foreach (string f in folders.Select(LocalPathGuard.TrimTrailing).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p.Length))
                if (!top.Any(t => LocalPathGuard.IsSameOrDescendant(t, f))) top.Add(f);
            return top;
        }

        // ---- search_local

        private void BuildSearchWhere(
            LocalSearchQuery q,
            PrivacyRedactor redactor,
            out string whereSql,
            out string orderSql,
            out string dateCol,
            out Dictionary<string, object> parms)
        {
            long? fromMs = TextFolding.ParseFlexibleDateBoundUtcMs(q.FromDate, isEnd: false);
            long? toMs = TextFolding.ParseFlexibleDateBoundUtcMs(q.ToDate, isEnd: true);

            string kind = (q.Kind ?? "all").Trim().ToLowerInvariant();
            string dateField = (q.DateField ?? "modified").Trim().ToLowerInvariant();
            dateCol = dateField == "created" ? "e.created_utc"
                    : dateField == "filename" ? "e.filename_date_utc"
                    : kind == "projects" ? "COALESCE(e.project_latest_utc, e.modified_utc)"
                    : "e.modified_utc";

            var where = new List<string>();
            parms = new Dictionary<string, object>();

            // Files on a drive that is not plugged in cannot be opened or moved: leave them out (their rows are kept).
            int av = 0;
            foreach (string gone in GetAbsentVolumes())
            {
                where.Add($"e.volume_guid <> $av{av}");
                parms[$"$av{av++}"] = gone;
            }

            if (!q.IncludeSystem) where.Add("e.is_system = 0");
            if (!q.IncludeAppsAndGames) where.Add("e.is_app_or_game = 0");

            // BUG-04: a broad root such as Documents must NOT leak project-interior files. Only when every
            // requested root is itself a project (or inside one) do we include project files by default.
            // U12: search_local also hides them for kind "all"/"folders" (a search returned many interior .webp/.tsx
            // hits). A project's own root row is not marked inside_project, so the project itself still appears.
            bool excludeProj = q.ExcludeProjectFiles ?? ((kind == "files" || (q.HideProjectInteriorForAll && (kind == "all" || kind == "folders")))
                && !AllRootsAreProjectScoped(q.Roots));
            if (excludeProj) where.Add("e.inside_project = 0");

            if (kind == "files") where.Add("e.is_dir = 0");
            else if (kind == "folders") where.Add("e.is_dir = 1");
            else if (kind == "projects")
            {
                where.Add("e.project_type IS NOT NULL");
                // BUG-05: library (Obsidian vault, Camtasia) and dataset folders are protection units, not
                // programming projects; include them only when project_type explicitly asks for them.
                string reqPt = (q.ProjectType ?? "").Trim().ToLowerInvariant();
                if (reqPt != "library" && reqPt != "dataset" && reqPt != "ml_model")
                    where.Add("e.project_type NOT IN ('library', 'dataset', 'ml_model')");
            }

            if (q.Types != null && q.Types.Count > 0)
            {
                var tConds = new List<string>();
                for (int i = 0; i < q.Types.Count; i++)
                {
                    string t = q.Types[i].Trim().TrimStart('.').ToUpperInvariant();
                    if (string.IsNullOrEmpty(t)) continue;
                    string pn = $"$ext{i}";
                    tConds.Add($"e.ext = {pn}");
                    parms[pn] = t;
                }
                if (tConds.Count > 0) where.Add("(" + string.Join(" OR ", tConds) + ")");
            }

            if (!string.IsNullOrWhiteSpace(q.NameContains))
            {
                // BUG-06: "|" (or "｜") separates OR groups; words inside a group are AND-ed.
                // "N2|N3|日本語" => N2 OR N3 OR 日本語;  "見積 2026|請求" => (見積 AND 2026) OR 請求.
                string[] groups = q.NameContains.Split(new[] { '|', '｜' }, StringSplitOptions.RemoveEmptyEntries);
                var orConds = new List<string>();
                int wi = 0;
                foreach (string grp in groups.Take(20))
                {
                    string[] words = grp.Split(new[] { ' ', '　', '、', ',' }, StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length == 0) continue;
                    var andConds = new List<string>();
                    foreach (string w in words.Take(10))
                    {
                        string pn = $"$nw{wi++}";
                        andConds.Add($"e.name_fold LIKE {pn} ESCAPE '\\'");
                        parms[pn] = "%" + TextFolding.FoldAndEscapeLike(w) + "%";
                    }
                    orConds.Add("(" + string.Join(" AND ", andConds) + ")");
                }
                if (orConds.Count > 0) where.Add("(" + string.Join(" OR ", orConds) + ")");
            }

            if (!string.IsNullOrWhiteSpace(q.NamePattern))
            {
                where.Add("e.name_fold LIKE $pat ESCAPE '\\'");
                parms["$pat"] = TextFolding.GlobToFoldedLike(q.NamePattern);
            }

            if (fromMs.HasValue)
            {
                where.Add($"{dateCol} IS NOT NULL AND {dateCol} >= $fromMs");
                parms["$fromMs"] = fromMs.Value;
            }
            if (toMs.HasValue)
            {
                where.Add($"{dateCol} IS NOT NULL AND {dateCol} <= $toMs");
                parms["$toMs"] = toMs.Value;
            }
            if (q.MinSizeBytes.HasValue)
            {
                where.Add("e.size_bytes >= $minSz");
                parms["$minSz"] = q.MinSizeBytes.Value;
            }
            if (q.MaxSizeBytes.HasValue)
            {
                where.Add("e.size_bytes <= $maxSz");
                parms["$maxSz"] = q.MaxSizeBytes.Value;
            }
            if (!string.IsNullOrWhiteSpace(q.ProjectType))
            {
                string pt = q.ProjectType.Trim().ToLowerInvariant();
                if (pt == "csharp" || pt == "cpp")
                    where.Add("(e.project_type = $pt OR e.project_type = 'mixed')");
                else
                    where.Add("e.project_type = $pt");
                parms["$pt"] = pt;
            }

            if (q.Roots != null && q.Roots.Count > 0)
            {
                var rConds = new List<string>();
                int ri = 0;
                foreach (string rawRoot in q.Roots)
                {
                    if (!_guard.TryCanonicalize(rawRoot, mustExist: false, out string canon, out _, out _, out string err))
                        throw new ArgumentException(redactor != null ? redactor.SanitizeError(err, _guard) : err);
                    if (!Win32Native.TryGetVolumeGuid(canon, out string vg, out string vm)) continue;
                    string rel = MakeVolumeRelative(canon, vm);
                    bool cs = Directory.Exists(canon) && Win32Native.IsDirectoryCaseSensitive(canon);
                    string key = MakePathKey(rel, cs);
                    if (string.IsNullOrEmpty(key))
                    {
                        rConds.Add($"e.volume_guid = $rvg{ri}");
                        parms[$"$rvg{ri}"] = vg;
                    }
                    else
                    {
                        rConds.Add($"(e.volume_guid = $rvg{ri} AND e.rel_path_key LIKE $rp{ri} ESCAPE '\\')");
                        parms[$"$rvg{ri}"] = vg;
                        parms[$"$rp{ri}"] = TextFolding.EscapeLike(key) + @"\\%";
                    }
                    ri++;
                }
                // H18: roots were given but none is reachable (unplugged drive): match nothing, never the whole PC.
                where.Add(rConds.Count > 0 ? "(" + string.Join(" OR ", rConds) + ")" : "0");
            }

            if (_guard.PrivatePaths.Count > 0)
            {
                var privClauses = new List<string>();
                int pi = 0;
                foreach (string priv in _guard.PrivatePaths)
                {
                    if (!Win32Native.TryGetVolumeGuid(priv, out string vg, out string vm)) continue;
                    string relP = MakeVolumeRelative(priv, vm);
                    string key = MakePathKey(relP, false);
                    // H20: case-preserved keys (WSL folders) match too.
                    privClauses.Add($"({{0}}.volume_guid = $pvg{pi} AND ({{0}}.rel_path_key IN ($pk{pi}, $pkr{pi}) OR {{0}}.rel_path_key LIKE $pp{pi} ESCAPE '\\'))");
                    parms[$"$pvg{pi}"] = vg;
                    parms[$"$pk{pi}"] = key;
                    parms[$"$pkr{pi}"] = relP;
                    parms[$"$pp{pi}"] = TextFolding.EscapeLike(key) + @"\\%";
                    pi++;
                }
                if (privClauses.Count > 0)
                {
                    // Same meaning as before, without the correlated NOT EXISTS that read the whole table once per row
                    // (search_local kind=files on Documents: 0.4 s without private folders, > 10 min with one).
                    // 1. the row itself is in a private folder; 2. it is a hardlink of a private file (same volume + file ID):
                    //    the private file IDs are collected once by the inner query.
                    string privOnE = string.Join(" OR ", privClauses.Select(c => string.Format(c, "e")));
                    string privOnP = string.Join(" OR ", privClauses.Select(c => string.Format(c, "p")));
                    where.Add($"NOT ({privOnE})");
                    where.Add($"(e.file_id_blob IS NULL OR (e.volume_guid, e.file_id_blob) NOT IN (SELECT p.volume_guid, p.file_id_blob FROM entries p WHERE ({privOnP}) AND p.file_id_blob IS NOT NULL))");
                }
            }

            whereSql = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";
            orderSql = (q.Sort ?? "date_desc").ToLowerInvariant() switch
            {
                "date_asc" => $"{dateCol} ASC, e.name_fold ASC",
                "name_asc" => "e.name_fold ASC",
                "name_desc" => "e.name_fold DESC",
                "size_desc" => "e.size_bytes DESC, e.name_fold ASC",
                _ => $"{dateCol} DESC, e.name_fold ASC",
            };
        }

        public LocalSearchResult SearchLocal(LocalSearchQuery q, PrivacyRedactor redactor = null)
        {
            q = q ?? new LocalSearchQuery();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int page = Math.Max(1, q.Page);
            int limit = Math.Max(1, Math.Min(100, q.Limit));
            int offset = (page - 1) * limit;

            string kind = (q.Kind ?? "all").Trim().ToLowerInvariant();
            string dateField = (q.DateField ?? "modified").Trim().ToLowerInvariant();
            BuildSearchWhere(q, redactor, out string whereSql, out string orderSql, out _, out var parms);

            var result = new LocalSearchResult
            {
                // M6: report exactly the rule BuildSearchWhere applied (kind=all/folders can hide project interiors too).
                ProjectFilesExcluded = q.ExcludeProjectFiles ?? ((kind == "files" || (q.HideProjectInteriorForAll && (kind == "all" || kind == "folders")))
                    && !AllRootsAreProjectScoped(q.Roots)),
                Page = page,
                PageSize = limit,
                Indexing = _isScanning,
                IndexingProgress = _scanProgress,
                DateFieldNote = kind == "folders" && dateField == "modified"
                    ? L.T("※ Windows (NTFS) ではフォルダの更新日は直下のファイル追加・削除・名前変更時のみ更新されます。")
                    : null,
            };

            using (var conn = OpenConnection(readOnly: true))
            {
                // Homogeneous folder-run collapsing for kind=folders (>100 sibling folders under one parent -> 1 summary row)
                if (kind == "folders")
                {
                    string sql = $@"
WITH matched AS (
    SELECT e.*, v.mount_path,
           COUNT(*) OVER (PARTITION BY e.volume_guid, e.parent_key) AS sib_count,
           ROW_NUMBER() OVER (PARTITION BY e.volume_guid, e.parent_key ORDER BY {orderSql}) AS sib_rn
    FROM entries e
    JOIN volumes v ON v.volume_guid = e.volume_guid
    {whereSql}
),
collapsed AS (
    SELECT * FROM matched
    WHERE sib_count <= 100 OR sib_rn = 1
)
SELECT COUNT(*) FROM collapsed;";
                    using (var cntCmd = BuildCommand(conn, sql, parms))
                        result.TotalCount = Convert.ToInt32(cntCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

                    string pageSql = $@"
WITH matched AS (
    SELECT e.*, v.mount_path,
           COUNT(*) OVER (PARTITION BY e.volume_guid, e.parent_key) AS sib_count,
           ROW_NUMBER() OVER (PARTITION BY e.volume_guid, e.parent_key ORDER BY {orderSql}) AS sib_rn
    FROM entries e
    JOIN volumes v ON v.volume_guid = e.volume_guid
    {whereSql}
),
collapsed AS (
    SELECT * FROM matched
    WHERE sib_count <= 100 OR sib_rn = 1
)
SELECT mount_path, rel_path, parent_key, name, ext, is_dir, size_bytes, alloc_bytes,
       created_utc, modified_utc, filename_date_utc, is_cloud_only, project_type, sib_count
FROM collapsed
ORDER BY {orderSql.Replace("e.", "")}
LIMIT $lim OFFSET $off;";
                    using (var cmd = BuildCommand(conn, pageSql, parms))
                    {
                        cmd.Parameters.AddWithValue("$lim", limit);
                        cmd.Parameters.AddWithValue("$off", offset);
                        using (var r = cmd.ExecuteReader())
                        {
                            while (r.Read())
                            {
                                int sibCount = r.GetInt32(13);
                                string mp = r.GetString(0);
                                string rp = r.GetString(1);
                                bool isCol = sibCount > 100;
                                string fullPath = isCol
                                    ? LocalPathGuard.TrimTrailing(Path.Combine(mp, Path.GetDirectoryName(rp) ?? ""))   // parent_key is lower case
                                    : Path.Combine(mp, rp);
                                result.Items.Add(new LocalSearchHit
                                {
                                    FullPath = fullPath,
                                    Name = isCol ? L.F("{0} ({1:N0} 子フォルダ集約)", Path.GetFileName(fullPath), sibCount) : r.GetString(3),
                                    Extension = r.GetString(4),
                                    IsDirectory = true,
                                    SizeBytes = r.GetInt64(6),
                                    AllocBytes = r.GetInt64(7),
                                    CreatedUtcMs = r.GetInt64(8),
                                    ModifiedUtcMs = r.GetInt64(9),
                                    FilenameDateUtcMs = r.IsDBNull(10) ? (long?)null : r.GetInt64(10),
                                    IsCloudOnly = r.GetInt32(11) != 0,
                                    ProjectType = r.IsDBNull(12) ? null : r.GetString(12),
                                    IsCollapsedGroup = isCol,
                                    CollapsedCount = isCol ? sibCount : 1,
                                });
                            }
                        }
                    }
                }
                else
                {
                    using (var cntCmd = BuildCommand(conn, $"SELECT COUNT(*) FROM entries e {whereSql};", parms))
                        result.TotalCount = Convert.ToInt32(cntCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

                    string pageSql = $@"
SELECT v.mount_path, e.rel_path, e.name, e.ext, e.is_dir, e.size_bytes, e.alloc_bytes,
       e.created_utc, e.modified_utc, e.filename_date_utc, e.is_cloud_only, e.project_type
FROM entries e
JOIN volumes v ON v.volume_guid = e.volume_guid
{whereSql}
ORDER BY {orderSql}
LIMIT $lim OFFSET $off;";
                    using (var cmd = BuildCommand(conn, pageSql, parms))
                    {
                        cmd.Parameters.AddWithValue("$lim", limit);
                        cmd.Parameters.AddWithValue("$off", offset);
                        using (var r = cmd.ExecuteReader())
                        {
                            while (r.Read())
                            {
                                string fullPath = Path.Combine(r.GetString(0), r.GetString(1));
                                result.Items.Add(new LocalSearchHit
                                {
                                    FullPath = fullPath,
                                    Name = r.GetString(2),
                                    Extension = r.GetString(3),
                                    IsDirectory = r.GetInt32(4) != 0,
                                    SizeBytes = r.GetInt64(5),
                                    AllocBytes = r.GetInt64(6),
                                    CreatedUtcMs = r.GetInt64(7),
                                    ModifiedUtcMs = r.GetInt64(8),
                                    FilenameDateUtcMs = r.IsDBNull(9) ? (long?)null : r.GetInt64(9),
                                    IsCloudOnly = r.GetInt32(10) != 0,
                                    ProjectType = r.IsDBNull(11) ? null : r.GetString(11),
                                });
                            }
                        }
                    }
                }

                // Folder breakdown over every match, so a 50-row preview can still be summarised correctly.
                if (kind == "files" && result.TotalCount > 0)
                {
                    try
                    {
                        string bdSql = $@"
SELECT v.mount_path, MIN(substr(e.rel_path, 1, length(e.rel_path) - length(e.name) - 1)) AS parent, COUNT(*) AS n
FROM entries e
JOIN volumes v ON v.volume_guid = e.volume_guid
{whereSql}
GROUP BY e.volume_guid, e.parent_key
ORDER BY n DESC
LIMIT 20;";
                        using (var cmd = BuildCommand(conn, bdSql, parms))
                        using (var r = cmd.ExecuteReader())
                            while (r.Read())
                                result.FolderBreakdown.Add(new KeyValuePair<string, int>(
                                    Path.Combine(r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)), r.GetInt32(2)));
                    }
                    catch { /* breakdown is best-effort */ }
                }
            }

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            result.PageCount = Math.Max(1, (int)Math.Ceiling(result.TotalCount / (double)limit));

            // Save snapshot with deterministic query fingerprint so plan_local_results detects expired/mismatched filters!
            string snapId = Guid.NewGuid().ToString("N").Substring(0, 12);
            result.SnapshotId = snapId;
            PruneExpiredSnapshots();
            _snapshots[snapId] = new SearchSnapshot
            {
                SnapshotId = snapId,
                CreatedUtc = DateTime.UtcNow,
                QueryFingerprint = ComputeQueryFingerprint(q),
                TotalCount = result.TotalCount,
                PagePaths = result.Items.Select(i => i.FullPath).ToList(),
            };

            return result;
        }

        internal static string ComputeQueryFingerprint(LocalSearchQuery q)
        {
            if (q == null) return "";
            string roots = string.Join("|", (q.Roots ?? new List<string>()).Select(r => LocalPathGuard.TrimTrailing(r).ToLowerInvariant()).OrderBy(x => x, StringComparer.Ordinal));
            string types = string.Join("|", (q.Types ?? new List<string>()).Select(t => t.Trim().TrimStart('.').ToUpperInvariant()).OrderBy(x => x, StringComparer.Ordinal));
            return string.Join("\0", new[]
            {
                roots,
                (q.Kind ?? "all").Trim().ToLowerInvariant(),
                types,
                (q.NameContains ?? "").Trim().ToLowerInvariant(),
                (q.NamePattern ?? "").Trim().ToLowerInvariant(),
                (q.DateField ?? "modified").Trim().ToLowerInvariant(),
                (q.FromDate ?? "").Trim().ToLowerInvariant(),
                (q.ToDate ?? "").Trim().ToLowerInvariant(),
                q.MinSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "",
                q.MaxSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "",
                (q.ProjectType ?? "").Trim().ToLowerInvariant(),
                (q.IncludeSystem ? "s" : "") + (q.IncludeAppsAndGames ? "a" : "") + (q.HideProjectInteriorForAll ? "h" : "")
                    + (q.ExcludeProjectFiles == null ? "" : q.ExcludeProjectFiles.Value ? "x" : "p"),
            });
        }

        private bool AllRootsAreProjectScoped(List<string> roots)
        {
            if (roots == null || roots.Count == 0) return false;
            foreach (string rawRoot in roots)
            {
                try
                {
                    if (!_guard.TryCanonicalize(rawRoot, mustExist: false, out string canon, out _, out _, out _)) return false;
                    if (TryGetProjectType(canon) == null && !IsPathInsideProjectOrApp(canon)) return false;
                }
                catch { return false; }
            }
            return true;
        }

        public bool IsPathInsideProjectOrApp(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return false;
            var set = GetPathsInsideProjectOrApp(new[] { fullPath });
            return set.Count > 0;
        }

        /// <summary>
        /// Batched project/app interior lookup (opens ONE SQLite connection and caches volume GUID per parent).
        /// </summary>
        public HashSet<string> GetPathsInsideProjectOrApp(IEnumerable<string> fullPaths) => GetPathsInsideProjectOrApp(fullPaths, null);

        /// <summary>
        /// 8.1: with <paramref name="knownVolume"/> (path → volume GUID and mount, as the caller's own walk already knows
        /// them) no per-folder volume lookup is made (17 s of 53 s in find_duplicates on Documents).
        /// </summary>
        public HashSet<string> GetPathsInsideProjectOrApp(IEnumerable<string> fullPaths, Func<string, (string Vg, string Vm)> knownVolume)
        {
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (fullPaths == null) return matched;
            var list = fullPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0) return matched;

            var parentVolCache = new Dictionary<string, (string Vg, string Vm)>(StringComparer.OrdinalIgnoreCase);
            var ancCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var conn = OpenConnection(readOnly: true))
                using (var cmd = conn.CreateCommand())
                using (var ancCmd = conn.CreateCommand())
                {
                    // H20: both the folded key and the case-preserved key (case-sensitive WSL folders).
                    cmd.CommandText = "SELECT inside_project, is_app_or_game FROM entries WHERE volume_guid = $vg AND rel_path_key IN ($pk, $pkr) LIMIT 1;";
                    var pVg = cmd.Parameters.Add("$vg", SqliteType.Text);
                    var pPk = cmd.Parameters.Add("$pk", SqliteType.Text);
                    var pPkr = cmd.Parameters.Add("$pkr", SqliteType.Text);

                    // Ancestor fallback for files inside build/output dirs skipped by ShouldSkipDirectory (e.g. bin\, obj\, out\):
                    // those files aren't rows in entries, so check strict ancestor directories for a project/app root.
                    ancCmd.CommandText = "SELECT 1 FROM entries WHERE volume_guid = $vg AND rel_path_key IN ($pk, $pkr) AND (project_type IS NOT NULL OR inside_project = 1 OR is_app_or_game = 1) LIMIT 1;";
                    var aVg = ancCmd.Parameters.Add("$vg", SqliteType.Text);
                    var aPk = ancCmd.Parameters.Add("$pk", SqliteType.Text);
                    var aPkr = ancCmd.Parameters.Add("$pkr", SqliteType.Text);

                    bool IsAncestorProjectOrApp(string dirPath, string vg, string vm)
                    {
                        if (string.IsNullOrEmpty(dirPath) || LocalPathGuard.GetDepthBelowDriveRoot(dirPath) < 1) return false;
                        string keyDir = LocalPathGuard.TrimTrailing(dirPath);
                        if (ancCache.TryGetValue(keyDir, out bool cached)) return cached;

                        var chain = new List<string>();
                        string cur = keyDir;
                        bool hit = false;
                        while (!string.IsNullOrEmpty(cur) && LocalPathGuard.GetDepthBelowDriveRoot(cur) >= 1)
                        {
                            if (ancCache.TryGetValue(cur, out bool cVal)) { hit = cVal; break; }
                            chain.Add(cur);
                            aVg.Value = vg;
                            string relA = MakeVolumeRelative(cur, vm);
                            aPk.Value = MakePathKey(relA, false);
                            aPkr.Value = relA;
                            using (var ar = ancCmd.ExecuteReader())
                            {
                                if (ar.Read()) { hit = true; break; }
                            }
                            string up = Path.GetDirectoryName(cur);
                            if (string.IsNullOrEmpty(up) || string.Equals(up, cur, StringComparison.OrdinalIgnoreCase)) break;
                            cur = LocalPathGuard.TrimTrailing(up);
                        }
                        foreach (string d in chain) ancCache[d] = hit;
                        return hit;
                    }

                    foreach (string fullPath in list)
                    {
                        string parent = Path.GetDirectoryName(fullPath) ?? fullPath;
                        var vol = knownVolume?.Invoke(fullPath) ?? (null, null);
                        if (string.IsNullOrEmpty(vol.Vg) && !parentVolCache.TryGetValue(parent, out vol))
                        {
                            vol = Win32Native.TryGetVolumeGuid(fullPath, out string vg, out string vm) ? (vg, vm) : (null, null);
                            parentVolCache[parent] = vol;
                        }
                        if (string.IsNullOrEmpty(vol.Vg)) continue;

                        pVg.Value = vol.Vg;
                        string relF = MakeVolumeRelative(fullPath, vol.Vm);
                        pPk.Value = MakePathKey(relF, false);
                        pPkr.Value = relF;
                        bool foundRow = false;
                        bool hitExact = false;
                        using (var r = cmd.ExecuteReader())
                        {
                            if (r.Read())
                            {
                                foundRow = true;
                                hitExact = r.GetInt32(0) != 0 || r.GetInt32(1) != 0;
                            }
                        }
                        if (hitExact)
                        {
                            matched.Add(fullPath);
                        }
                        else if (!foundRow && !string.Equals(parent, fullPath, StringComparison.OrdinalIgnoreCase) &&
                                 IsAncestorProjectOrApp(parent, vol.Vg, vol.Vm))
                        {
                            matched.Add(fullPath);
                        }
                    }
                }
            }
            catch { }
            return matched;
        }

        internal bool TryGetSnapshot(string snapshotId, out SearchSnapshot snap)
        {
            snap = null;
            if (string.IsNullOrWhiteSpace(snapshotId)) return false;
            if (!_snapshots.TryGetValue(snapshotId, out var s)) return false;
            if ((DateTime.UtcNow - s.CreatedUtc).TotalMinutes > _config.PlanTtlMinutes)
            {
                _snapshots.TryRemove(snapshotId, out _);
                return false;
            }
            snap = s;
            return true;
        }

        private void PruneExpiredSnapshots()
        {
            DateTime cutoff = DateTime.UtcNow.AddMinutes(-_config.PlanTtlMinutes);
            foreach (var kv in _snapshots)
            {
                if (kv.Value.CreatedUtc < cutoff) _snapshots.TryRemove(kv.Key, out _);
            }
        }

        public LocalIndexStatus GetStatus()
        {
            var st = new LocalIndexStatus
            {
                State = _isScanning ? "scanning" : "idle",
                IndexingProgress = _scanProgress,
                ScannedSoFar = Interlocked.Read(ref _scannedSoFar),
                UnprivilegedUsnSupported = _usnSupported,
            };

            using (var conn = OpenConnection(readOnly: true))
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
SELECT
    SUM(CASE WHEN is_dir = 0 THEN 1 ELSE 0 END),
    SUM(CASE WHEN is_dir = 1 THEN 1 ELSE 0 END),
    SUM(CASE WHEN project_type IS NOT NULL THEN 1 ELSE 0 END)
FROM entries;";
                    using (var r = cmd.ExecuteReader())
                    {
                        if (r.Read())
                        {
                            st.TotalFiles = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                            st.TotalFolders = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                            st.TotalProjects = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                        }
                    }
                }
                st.LastUpdatedUtcMs = GetMetaLong(conn, "last_full_scan_utc");
                st.ExcludedCount = Math.Max(_excludedCount, GetMetaLong(conn, "excluded_count"));

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT mount_path, usn_supported FROM volumes ORDER BY mount_path;";
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            st.IndexedRoots.Add(r.GetString(0));
                            if (r.GetInt32(1) != 0) st.UnprivilegedUsnSupported = true;
                        }
                    }
                }
            }
            return st;
        }

        public bool IsRootIndexed(string canonicalRoot)
        {
            if (string.IsNullOrWhiteSpace(canonicalRoot)) return false;
            if (!Win32Native.TryGetVolumeGuid(canonicalRoot, out string volGuid, out string volMount)) return false;
            string rel = MakeVolumeRelative(canonicalRoot, volMount);
            bool cs = Win32Native.IsDirectoryCaseSensitive(canonicalRoot);
            string key = MakePathKey(rel, cs);
            try
            {
                using (var conn = OpenConnection(readOnly: true))
                using (var cmd = conn.CreateCommand())
                {
                    if (string.IsNullOrEmpty(key))
                    {
                        cmd.CommandText = "SELECT 1 FROM entries WHERE volume_guid = $vg LIMIT 1;";
                        cmd.Parameters.AddWithValue("$vg", volGuid);
                    }
                    else
                    {
                        string esc = TextFolding.EscapeLike(key);
                        cmd.CommandText = @"
SELECT 1 FROM entries
WHERE volume_guid = $vg
  AND (rel_path_key = $exact OR rel_path_key LIKE $prefix ESCAPE '\')
LIMIT 1;";
                        cmd.Parameters.AddWithValue("$vg", volGuid);
                        cmd.Parameters.AddWithValue("$exact", key);
                        cmd.Parameters.AddWithValue("$prefix", esc + @"\\%");
                    }
                    return cmd.ExecuteScalar() != null;
                }
            }
            catch { return false; }
        }

        private static SqliteCommand BuildCommand(SqliteConnection conn, string sql, Dictionary<string, object> parms)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var kv in parms) cmd.Parameters.AddWithValue(kv.Key, kv.Value);
            return cmd;
        }

        internal static string MakeVolumeRelative(string fullPath, string volumeMount)
        {
            string f = LocalPathGuard.TrimTrailing(fullPath);
            string m = volumeMount.EndsWith(@"\", StringComparison.Ordinal) ? volumeMount : volumeMount + @"\";
            if (f.Length <= m.Length && f.Equals(LocalPathGuard.TrimTrailing(m), StringComparison.OrdinalIgnoreCase))
                return "";
            if (f.StartsWith(m, StringComparison.OrdinalIgnoreCase))
                return f.Substring(m.Length).TrimStart('\\');
            return f;
        }

        /// <summary>
        /// Volume-relative primary key: ordinal lowercase on normal Windows dirs (NO NFKC, so
        /// ｴﾚﾍﾞｰﾀｰ.pdf != エレベーター.pdf), exact case inside WSL case-sensitive dirs (v10 #7).
        /// </summary>
        internal static string MakePathKey(string relPath, bool caseSensitive)
        {
            if (string.IsNullOrEmpty(relPath)) return "";
            return caseSensitive ? relPath : relPath.ToLowerInvariant();
        }

        private void SetMeta(string key, string value)
        {
            using (var conn = OpenConnection())
                SetMeta(conn, key, value);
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

        private long GetMetaLong(string key)
        {
            using (var conn = OpenConnection(readOnly: true))
                return GetMetaLong(conn, key);
        }

        private static long GetMetaLong(SqliteConnection conn, string key)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
                cmd.Parameters.AddWithValue("$k", key);
                object o = cmd.ExecuteScalar();
                return o != null && long.TryParse(o.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0;
            }
        }

        private void StopWatchersInternal()
        {
            foreach (var w in _watchers)
            {
                try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
            }
            _watchers.Clear();
        }

        public void Dispose()
        {
            try { _disposeCts.Cancel(); } catch { }
            lock (_watcherLock)
            {
                StopWatchersInternal();
                if (_powerSubscribed)
                {
                    try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
                    _powerSubscribed = false;
                }
            }
            try { _watcherDrainTask?.Wait(1000); } catch { }
            _disposeCts.Dispose();
        }

        public string TryGetProjectType(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return null;
            if (!Win32Native.TryGetVolumeGuid(fullPath, out string vg, out string vm)) return null;
            string rel = MakeVolumeRelative(fullPath, vm);
            string key = MakePathKey(rel, false);
            using (var conn = OpenConnection(readOnly: true))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT project_type FROM entries WHERE volume_guid = $vg AND rel_path_key IN ($pk, $pkr) LIMIT 1;"; // H20
                cmd.Parameters.AddWithValue("$vg", vg);
                cmd.Parameters.AddWithValue("$pk", key);
                cmd.Parameters.AddWithValue("$pkr", rel ?? "");
                object o = cmd.ExecuteScalar();
                return o == null || o == DBNull.Value ? null : o.ToString();
            }
        }

        private struct EntryRow
        {
            public string VolumeGuid;
            public string RelPathKey;
            public byte[] FileIdBlob;
            public string RelPath;
            public string ParentKey;
            public string Name;
            public string NameFold;
            public string Ext;
            public bool IsDir;
            public long SizeBytes;
            public long AllocBytes;
            public long CreatedUtcMs;
            public long ModifiedUtcMs;
            public long? FilenameDateUtcMs;
            public bool IsCloudOnly;
            public bool IsSystem;
            public bool IsAppOrGame;
            public bool InsideProject;
            public long ScanGen;
        }
    }

    public sealed class ContentCandidateRow
    {
        public string VolumeGuid { get; set; }
        public string RelPathKey { get; set; }
        public byte[] FileIdBlob { get; set; }
        public string FullPath { get; set; }
        public string Ext { get; set; }
        public long SizeBytes { get; set; }
        public long ModifiedUtcMs { get; set; }
        public bool IsCloudOnly { get; set; }
    }
}
