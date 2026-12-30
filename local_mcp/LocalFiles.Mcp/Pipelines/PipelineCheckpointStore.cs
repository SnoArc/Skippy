using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Pipeline guide v3 §4.4: one SQLite file per run under %LocalAppData%\LocalFilesMcp\pipelines (private data dir).
    /// Holds the spec and every unit's facts + extracted text, so a refine re-runs only the stages (no file opened).
    /// Deleted after 24 h, at most 10 kept, and all of them when the private folders changed since the last start.
    /// </summary>
    public sealed class PipelineCheckpointStore
    {
        public const int MaxRuns = 10;
        public static readonly TimeSpan Ttl = TimeSpan.FromHours(24);
        private readonly string _dir;

        public PipelineCheckpointStore(string dir, IEnumerable<string> privatePaths)
        {
            _dir = dir;
            LocalMcpConfig.EnsurePrivateDataDir(_dir);
            PurgeIfPrivatePathsChanged(privatePaths);
            Prune();
        }

        public string Directory => _dir;
        public string StagedDir => System.IO.Path.Combine(_dir, "staged");

        public static string NewRunId() =>
            "pipe_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);

        private string PathFor(string runId)
        {
            if (string.IsNullOrWhiteSpace(runId) || runId.Any(c => !(char.IsLetterOrDigit(c) || c == '_')))
                throw new ArgumentException(L.T("run_id が正しくありません。"));
            return System.IO.Path.Combine(_dir, runId + ".sqlite");
        }

        private static SqliteConnection Open(string path)
        {
            var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA secure_delete=ON; PRAGMA busy_timeout=5000;";
                cmd.ExecuteNonQuery();
            }
            return conn;
        }

        public void Save(string runId, PipelineSpec spec, IReadOnlyList<PipelineUnit> units, IDictionary<string, long> meta)
        {
            string path = PathFor(runId);
            using (var conn = Open(path))
            using (var tx = conn.BeginTransaction())
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, val TEXT);" +
                                      "CREATE TABLE IF NOT EXISTS units (id INTEGER PRIMARY KEY, facts TEXT NOT NULL, text TEXT);" +
                                      "DELETE FROM meta; DELETE FROM units;";
                    cmd.ExecuteNonQuery();
                }
                void PutMeta(string k, string v)
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "INSERT INTO meta(key, val) VALUES ($k, $v);";
                        cmd.Parameters.AddWithValue("$k", k);
                        cmd.Parameters.AddWithValue("$v", v ?? "");
                        cmd.ExecuteNonQuery();
                    }
                }
                PutMeta("spec", JsonSerializer.Serialize(spec));
                PutMeta("created_utc", DateTime.UtcNow.ToString("o"));
                foreach (var kv in meta ?? new Dictionary<string, long>()) PutMeta("n:" + kv.Key, kv.Value.ToString());
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO units(facts, text) VALUES ($f, $t);";
                    var pf = cmd.Parameters.Add("$f", SqliteType.Text);
                    var pt = cmd.Parameters.Add("$t", SqliteType.Text);
                    // Cap stored text for dropped units (e.g. 10,000+ unrelated XML files) so checkpoints stay fast
                    // and compact (~MBs instead of GBs), while always keeping full text for every kept unit.
                    const long MaxDroppedTextTotalChars = 8_000_000;
                    const int MaxDroppedUnitChars = 16_000;
                    long droppedTextChars = 0;
                    bool capDropped = units.Count > 500;
                    bool anyCapped = false;
                    foreach (var u in units)
                    {
                        pf.Value = JsonSerializer.Serialize(u);
                        string txt = u.Text;
                        if (!u.Kept && capDropped && !string.IsNullOrEmpty(txt))
                        {
                            if (droppedTextChars >= MaxDroppedTextTotalChars)
                            {
                                txt = null;
                                anyCapped = true;
                            }
                            else
                            {
                                if (txt.Length > MaxDroppedUnitChars) { txt = txt.Substring(0, MaxDroppedUnitChars); anyCapped = true; }
                                droppedTextChars += txt.Length;
                            }
                        }
                        // Keys and passwords never go to the disk: a later refine that needs this text asks for a new run.
                        if (txt != null && SecretContentScanner.ContainsSecret(txt)) { txt = null; anyCapped = true; }
                        pt.Value = (object)txt ?? DBNull.Value;
                        cmd.ExecuteNonQuery();
                    }
                    // Refine must know that some dropped units no longer have their full text (PipelineEngine.Refine).
                    if (anyCapped) PutMeta("n:dropped_text_capped", "1");
                }
                tx.Commit();
            }
            Prune();
        }

        public bool TryLoad(string runId, out PipelineSpec spec, out List<PipelineUnit> units, out Dictionary<string, long> meta)
        {
            spec = null; units = new List<PipelineUnit>(); meta = new Dictionary<string, long>();
            string path = PathFor(runId);
            if (!File.Exists(path)) return false;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > Ttl) { DeleteRun(runId); return false; }
            using (var conn = Open(path))
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT key, val FROM meta;";
                    using (var r = cmd.ExecuteReader())
                        while (r.Read())
                        {
                            string k = r.GetString(0), v = r.GetString(1);
                            if (k == "spec") spec = JsonSerializer.Deserialize<PipelineSpec>(v);
                            else if (k.StartsWith("n:", StringComparison.Ordinal) && long.TryParse(v, out long n)) meta[k.Substring(2)] = n;
                        }
                }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT facts, text FROM units ORDER BY id;";
                    using (var r = cmd.ExecuteReader())
                        while (r.Read())
                        {
                            var u = JsonSerializer.Deserialize<PipelineUnit>(r.GetString(0));
                            u.Text = r.IsDBNull(1) ? null : r.GetString(1);
                            units.Add(u);
                        }
                }
            }
            return spec != null;
        }

        /// <summary>Stores the refined spec (stages / buckets) and optional meta counter updates.</summary>
        public void UpdateSpec(string runId, PipelineSpec spec, IDictionary<string, long> metaUpdates = null)
        {
            string path = PathFor(runId);
            using (var conn = Open(path))
            using (var tx = conn.BeginTransaction())
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE meta SET val = $v WHERE key = 'spec';";
                    cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(spec));
                    cmd.ExecuteNonQuery();
                }
                if (metaUpdates != null)
                {
                    foreach (var kv in metaUpdates)
                    {
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandText = "INSERT INTO meta(key, val) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET val = excluded.val;";
                            cmd.Parameters.AddWithValue("$k", "n:" + kv.Key);
                            cmd.Parameters.AddWithValue("$v", kv.Value.ToString());
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                tx.Commit();
            }
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }

        public void DeleteRun(string runId)
        {
            string p = PathFor(runId);
            foreach (string f in new[] { p, p + "-wal", p + "-shm" })
                try { if (File.Exists(f)) File.Delete(f); } catch { }
        }

        public int PurgeAll()
        {
            int n = 0;
            foreach (string f in SafeList()) { DeleteFileSet(f); n++; }
            // Prepared index CSVs hold paths and excerpts too.
            try { string staged = StagedDir; if (System.IO.Directory.Exists(staged)) System.IO.Directory.Delete(staged, true); } catch { }
            return n;
        }

        private IEnumerable<string> SafeList()
        {
            try { return System.IO.Directory.GetFiles(_dir, "pipe_*.sqlite"); } catch { return Array.Empty<string>(); }
        }

        private static void DeleteFileSet(string f)
        {
            foreach (string x in new[] { f, f + "-wal", f + "-shm" })
                try { if (File.Exists(x)) File.Delete(x); } catch { }
        }

        public void Prune()
        {
            var files = SafeList().Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            for (int i = 0; i < files.Count; i++)
                if (i >= MaxRuns || DateTime.UtcNow - files[i].LastWriteTimeUtc > Ttl)
                    DeleteFileSet(files[i].FullName);
        }

        // v3: a file that became private must not keep its extracted text in an old checkpoint.
        private void PurgeIfPrivatePathsChanged(IEnumerable<string> privatePaths)
        {
            string joined = string.Join("\n", (privatePaths ?? Enumerable.Empty<string>()).Select(p => p.ToUpperInvariant()).OrderBy(p => p, StringComparer.Ordinal));
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(joined))).Replace("-", "");
            string marker = System.IO.Path.Combine(_dir, "private_paths.sha256");
            string old = null;
            try { if (File.Exists(marker)) old = File.ReadAllText(marker).Trim(); } catch { }
            if (old != hash)
            {
                // Purge whenever the marker changed OR was missing (unknown provenance of pre-existing checkpoints).
                PurgeAll();
                try { File.WriteAllText(marker, hash); } catch { }
            }
        }
    }
}
