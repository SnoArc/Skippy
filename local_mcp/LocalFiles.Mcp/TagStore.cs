using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// U8: tags for files on this PC, kept in their own small database (tags.db) so an index rebuild never loses
    /// them. A tag is keyed by the file's NTFS/ReFS file ID (volume + file ID), so it follows the file when it is
    /// moved or renamed on the same drive; files without an ID (FAT/exFAT) are keyed by path. Only metadata:
    /// tagging never touches the files themselves.
    /// </summary>
    public sealed class TagStore
    {
        private readonly string _dbPath;
        private readonly object _lock = new object();

        public TagStore(string dbPath = null)
        {
            _dbPath = dbPath ?? Path.Combine(LocalMcpConfig.DefaultDataRoot, "tags.db");
            LocalMcpConfig.EnsurePrivateDataDir(Path.GetDirectoryName(_dbPath));
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS tags (
    tag        TEXT NOT NULL,
    file_key   TEXT NOT NULL,   -- 'id:<volume_guid>:<base64 file id>' or 'path:<lower-case full path>'
    last_path  TEXT NOT NULL,
    created_ms INTEGER NOT NULL,
    PRIMARY KEY (tag, file_key)
);
CREATE INDEX IF NOT EXISTS idx_tags_key ON tags(file_key);";
                cmd.ExecuteNonQuery();
            }
        }

        private SqliteConnection Open()
        {
            var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
            c.Open();
            // F25: WAL, so a tag write never blocks the readers (search / list) for its whole duration.
            using (var cmd = c.CreateCommand()) { cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL;"; cmd.ExecuteNonQuery(); }
            return c;
        }

        /// <summary>The stable key of a file: its file ID when the drive has one, otherwise its path.</summary>
        public static string FileKey(string fullPath)
        {
            try
            {
                if (Win32Native.TryGetVolumeGuid(fullPath, out string vg, out string mount))
                {
                    string fs = Win32Native.GetFileSystemName(mount);
                    bool refs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
                    // FAT/exFAT IDs change on rename: only NTFS/ReFS file IDs are stable keys.
                    bool stableIds = refs || string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase);
                    if (stableIds && Win32Native.TryGetFileIdBlob(fullPath, refs, out byte[] fid) && fid != null && fid.Length > 0)
                        return "id:" + vg + ":" + Convert.ToBase64String(fid);
                }
            }
            catch { }
            // F25: one spelling for FAT / exFAT path keys ("C:/a" and "C:\a" are the same file).
            return "path:" + fullPath.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        }

        private static bool Exists(string path)
        {
            string p = path != null && path.Length >= 248 ? Win32Native.ToLongPath(path) : path;
            return File.Exists(p) || Directory.Exists(p);
        }

        public static string NormalizeTag(string tag)
        {
            string t = (tag ?? "").Trim().TrimStart('#');
            return t.Length == 0 || t.Length > 60 ? null : t;
        }

        /// <summary>Adds (or removes) tags on files. Returns how many file/tag pairs changed.</summary>
        public int SetTags(IEnumerable<string> paths, IEnumerable<string> tags, bool remove)
        {
            var tagList = (tags ?? Enumerable.Empty<string>()).Select(NormalizeTag).Where(t => t != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int changed = 0;
            lock (_lock)
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                foreach (string p in paths ?? Enumerable.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    bool exists = Exists(p);
                    if (!exists && !remove) continue;
                    // F25: a file that is gone has no file ID any more: remove its tags by the path it was tagged at.
                    string key = exists ? FileKey(p) : null;
                    if (exists)   // tagged earlier at another place: all its tags go along
                        using (var cmd = c.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandText = "UPDATE tags SET last_path = $p WHERE file_key = $k AND last_path <> $p;";
                            cmd.Parameters.AddWithValue("$p", p);
                            cmd.Parameters.AddWithValue("$k", key);
                            cmd.ExecuteNonQuery();
                        }
                    foreach (string tag in tagList)
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        // Tags are case-insensitive: "Urgent" and "urgent" are one tag (the first spelling is kept).
                        cmd.CommandText = remove
                            ? (exists ? "DELETE FROM tags WHERE tag = $t COLLATE NOCASE AND file_key = $k"
                                      : "DELETE FROM tags WHERE tag = $t COLLATE NOCASE AND last_path = $p COLLATE NOCASE")
                            : @"UPDATE tags SET last_path = $p WHERE tag = $t COLLATE NOCASE AND file_key = $k;
INSERT INTO tags(tag, file_key, last_path, created_ms) SELECT $t, $k, $p, $ms
WHERE NOT EXISTS (SELECT 1 FROM tags WHERE tag = $t COLLATE NOCASE AND file_key = $k);";
                        cmd.Parameters.AddWithValue("$t", tag);
                        cmd.Parameters.AddWithValue("$k", (object)key ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("$p", p);
                        cmd.Parameters.AddWithValue("$ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        changed += remove ? cmd.ExecuteNonQuery() : (cmd.ExecuteNonQuery() > 0 ? 1 : 0);
                    }
                }
                tx.Commit();
            }
            return changed;
        }

        public List<(string Tag, int Count)> ListTags()
        {
            var r = new List<(string, int)>();
            lock (_lock)
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT tag, COUNT(*) FROM tags GROUP BY tag COLLATE NOCASE ORDER BY COUNT(*) DESC, tag";
                using (var rd = cmd.ExecuteReader())
                    while (rd.Read()) r.Add((rd.GetString(0), rd.GetInt32(1)));
            }
            return r;
        }

        /// <summary>
        /// Files that carry ALL the given tags, at their current location: a moved file is found again through its
        /// file ID (resolveById, usually the index), and the stored path is updated. Files that no longer exist are skipped.
        /// </summary>
        public List<(string Path, List<string> Tags)> Find(IEnumerable<string> tags, Func<string, string> resolveById)
        {
            var want = (tags ?? Enumerable.Empty<string>()).Select(NormalizeTag).Where(t => t != null).ToList();
            var byKey = new Dictionary<string, (string LastPath, List<string> Tags)>(StringComparer.Ordinal);
            lock (_lock)
            using (var c = Open())
            {
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT file_key, last_path, tag FROM tags";
                    using (var rd = cmd.ExecuteReader())
                        while (rd.Read())
                        {
                            string k = rd.GetString(0);
                            if (!byKey.TryGetValue(k, out var e)) byKey[k] = e = (rd.GetString(1), new List<string>());
                            e.Tags.Add(rd.GetString(2));
                        }
                }
                var result = new List<(string, List<string>)>();
                foreach (var kv in byKey)
                {
                    if (want.Any(w => !kv.Value.Tags.Contains(w, StringComparer.OrdinalIgnoreCase))) continue;
                    string path = kv.Value.LastPath;
                    bool exists = Exists(path);
                    if ((!exists || (kv.Key.StartsWith("id:", StringComparison.Ordinal) && FileKey(path) != kv.Key)) && kv.Key.StartsWith("id:", StringComparison.Ordinal))
                    {
                        string moved = resolveById?.Invoke(kv.Key);
                        if (!string.IsNullOrEmpty(moved) && Exists(moved) && FileKey(moved) == kv.Key)
                        {
                            path = moved; exists = true;
                            using (var up = c.CreateCommand())
                            {
                                up.CommandText = "UPDATE tags SET last_path = $p WHERE file_key = $k";
                                up.Parameters.AddWithValue("$p", path);
                                up.Parameters.AddWithValue("$k", kv.Key);
                                up.ExecuteNonQuery();
                            }
                        }
                        else exists = false;
                    }
                    if (exists) result.Add((path, kv.Value.Tags));
                }
                return result;
            }
        }
    }
}
