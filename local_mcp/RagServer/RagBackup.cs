using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;

namespace RagServer
{
    /// <summary>One section in a backup file.</summary>
    internal sealed class BackupSection
    {
        [JsonPropertyName("scope")] public string Scope { get; set; } = "";
        [JsonPropertyName("folder")] public string Folder { get; set; } = "";
        [JsonPropertyName("docs")] public int Docs { get; set; }
        /// <summary>The 墨消し list: restoring never shows text that is hidden now or was hidden then.</summary>
        [JsonPropertyName("hidden")] public List<string> Hidden { get; set; } = new List<string>();
        /// <summary>File inside the section → SHA-256 of its content. (Zip check sums are not verified by .NET Framework.)</summary>
        [JsonPropertyName("files")] public Dictionary<string, string> Files { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        [JsonPropertyName("section")] public SectionEntry Section { get; set; } = new SectionEntry();
    }

    internal sealed class BackupManifest
    {
        [JsonPropertyName("format")] public int Format { get; set; } = RagBackup.Format;
        [JsonPropertyName("created")] public string Created { get; set; } = "";
        [JsonPropertyName("sections")] public List<BackupSection> Sections { get; set; } = new List<BackupSection>();
    }

    /// <summary>
    /// Backup of the knowledge base (personal and shared) into one zip file, and restore of chosen sections.
    /// Restore writes a section into a new folder first; replacing registry.json is the one step that makes it valid, so a
    /// crash at any moment leaves the old or the new section, never a mix. A section that gets replaced is saved to
    /// _backups before, in the same format.
    /// </summary>
    internal static class RagBackup
    {
        public const int Format = 1;
        public const string ManifestName = "skippy_knowledge.json";
        private static readonly Regex OldManifestRx = new Regex(@"^[a-z]+_knowledge\.json$");   // backups made under an earlier name of the app
        public const string SafetyFolder = "_backups";
        private static readonly string[] Scopes = { "personal", "shared" };
        private static readonly Regex IdRx = new Regex(@"^[A-Za-z0-9_]{1,80}$", RegexOptions.Compiled);

        private static string Msg(string jp, string en) => RagFiles.Msg(jp, en);
        private static string Stamp() => DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

        // ---- backup ----

        public static object Create(RagStore store, string outPath)
        {
            if (string.IsNullOrWhiteSpace(outPath)) throw new ArgumentException("backup requires --out");
            outPath = Path.GetFullPath(outPath);
            string tmp = outPath + ".tmp";
            var manifest = new BackupManifest { Created = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) };
            var missing = new List<string>();
            try
            {
                using (var zip = new ZipArchive(new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None), ZipArchiveMode.Create))
                {
                    foreach (string scope in Scopes)
                    {
                        string root = store.RootOf(scope);
                        if (!Directory.Exists(root)) { missing.Add(scope); continue; }   // never made, or a shared folder that is offline
                        using (RagFiles.Lock(root))
                        {
                            var hidden = store.LoadRedactions(scope);
                            foreach (var s in store.LoadRegistryForEdit(scope))
                                if (string.Equals(s.Kind, "docs", StringComparison.OrdinalIgnoreCase))
                                    AddSection(zip, manifest, store, s, hidden, strict: true);
                        }
                    }
                    WriteManifest(zip, manifest);
                }
                if (manifest.Sections.Count > 0)
                {
                    Verify(tmp);
                    RagFiles.Replace(tmp, outPath);
                }
            }
            finally { TryDeleteFile(tmp); }
            return new
            {
                ok = true,
                path = outPath,
                personal = manifest.Sections.Count(s => s.Scope == "personal"),
                shared = manifest.Sections.Count(s => s.Scope == "shared"),
                docs = manifest.Sections.Sum(s => s.Docs),
                hidden = manifest.Sections.Sum(s => s.Hidden.Count),
                shared_missing = missing.Contains("shared"),
            };
        }

        /// <param name="strict">False: the copy before a restore, which also takes a section whose lists are damaged.</param>
        private static void AddSection(ZipArchive zip, BackupManifest manifest, RagStore store, SectionEntry s,
            Dictionary<string, List<string>> hidden, bool strict)
        {
            string dir = store.DirOf(s);
            int docs = 0;
            if (strict || Directory.Exists(dir))
                try { docs = RagStore.LoadDocsForEdit(dir).Count; } catch (RagDataException) when (!strict) { }
            string folder = Path.GetFileName(dir);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Directory.Exists(dir))
                foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    string rel = file.Substring(dir.Length + 1).Replace('\\', '/');
                    if (rel == RagStore.DeletedMark || rel.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                        || (strict && rel.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))) continue;
                    files[rel] = AddFile(zip, file, $"{s.Scope}/{folder}/{rel}");
                }
            manifest.Sections.Add(new BackupSection
            {
                Scope = s.Scope, Folder = folder, Docs = docs, Section = s, Files = files,
                Hidden = hidden.TryGetValue(s.Id, out var list) && list != null ? list : new List<string>(),
            });
        }

        private static string AddFile(ZipArchive zip, string file, string name)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
            entry.LastWriteTime = File.GetLastWriteTime(file);
            using (var from = RagFiles.OpenPatiently(file))
            using (var to = entry.Open()) return CopyHashed(from, to);
        }

        /// <summary>limit: a file in a backup that unpacks to more than its list says is damaged, or made to fill the disk.</summary>
        internal static string CopyHashed(Stream from, Stream to, long limit = long.MaxValue)
        {
            using (var sha = SHA256.Create())
            {
                using (var hashed = new CryptoStream(to, sha, CryptoStreamMode.Write))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    for (int n; (n = from.Read(buffer, 0, buffer.Length)) > 0;)
                    {
                        if ((total += n) > limit) throw new InvalidDataException("size");
                        hashed.Write(buffer, 0, n);
                    }
                }
                return Convert.ToBase64String(sha.Hash);
            }
        }

        private static void WriteManifest(ZipArchive zip, BackupManifest manifest)
        {
            using (var w = new StreamWriter(zip.CreateEntry(ManifestName).Open(), new UTF8Encoding(false)))
                w.Write(JsonSerializer.Serialize(manifest, RagStore.PrettyJson));
        }

        /// <summary>Reads the finished file once: a backup on a bad USB stick is noticed now, not when it is needed.</summary>
        private static void Verify(string path)
        {
            try
            {
                using (var zip = ZipFile.OpenRead(path))
                    foreach (var s in ReadManifest(zip).Sections)
                        foreach (var f in s.Files)
                            using (var from = zip.GetEntry($"{s.Scope}/{s.Folder}/{f.Key}").Open())
                                if (CopyHashed(from, Stream.Null) != f.Value) throw new InvalidDataException(f.Key);
            }
            catch (Exception ex) when (ex is InvalidDataException || (ex is RagDataException && !(ex.InnerException is IOException)))
            {
                throw new RagDataException(Msg("バックアップを正しく書き込めませんでした。別の保存先でもう一度お試しください。",
                    "The backup could not be written correctly. Please try another place."), ex);
            }
        }

        // ---- what is in a backup file ----

        private static RagDataException NotABackup(Exception inner = null) => new RagDataException(
            Msg("このファイルはこのアプリのナレッジベースのバックアップではないか、壊れています。",
                "This file is not a knowledge base backup of this app, or it is damaged."), inner);

        private const long MaxManifestBytes = 100L * 1024 * 1024;

        private static BackupManifest ReadManifest(ZipArchive zip)
        {
            var entry = zip.GetEntry(ManifestName) ?? zip.Entries.FirstOrDefault(e => OldManifestRx.IsMatch(e.FullName)) ?? throw NotABackup();
            if (entry.Length > MaxManifestBytes) throw NotABackup();
            BackupManifest m;
            try
            {
                using (var text = new MemoryStream())
                using (var from = entry.Open())
                {
                    CopyHashed(from, text, entry.Length);
                    m = JsonSerializer.Deserialize<BackupManifest>(Encoding.UTF8.GetString(text.ToArray()).TrimStart('\uFEFF'), RagStore.PrettyJson);
                }
            }
            catch (Exception ex) when (ex is JsonException || ex is InvalidDataException) { throw NotABackup(ex); }
            if (m == null || m.Sections == null) throw NotABackup();
            if (m.Format > Format)
                throw new RagDataException(Msg("このバックアップは新しい版のアプリで作られています。アプリを更新してから復元してください。",
                    "This backup was made by a newer version of this app. Update the app, then restore it."));
            foreach (var s in m.Sections)
            {
                if (s?.Section == null || !IdRx.IsMatch(s.Section.Id ?? "") || s.Scope != RagStore.ScopeOfId(s.Section.Id) || !IdRx.IsMatch(s.Folder ?? "")) throw NotABackup();
                s.Section.Scope = s.Scope;
                s.Hidden = s.Hidden ?? new List<string>();
                s.Files = s.Files ?? new Dictionary<string, string>();
            }
            return m;
        }

        private static ZipArchive OpenZip(string path)
        {
            try { return ZipFile.OpenRead(path); }
            catch (InvalidDataException ex) { throw NotABackup(ex); }
        }

        /// <summary>Every section of the file, and what restoring it would do to the knowledge base as it is now.</summary>
        public static object Info(RagStore store, string path)
        {
            using (var zip = OpenZip(path))
            {
                var m = ReadManifest(zip);
                var now = new Dictionary<string, List<SectionEntry>>();
                foreach (string scope in Scopes)
                    try { now[scope] = store.LoadRegistry(scope); } catch (RagDataException) { now[scope] = null; }
                return new
                {
                    ok = true,
                    created = m.Created,
                    sections = m.Sections.Select(s =>
                    {
                        string state = "new";
                        int onlyNow = 0;
                        var list = now[s.Scope];
                        if (list == null) state = "damaged";
                        else if (list.FirstOrDefault(x => x.Id == s.Section.Id) is SectionEntry cur)
                        {
                            state = "replace";
                            try
                            {
                                var there = RagStore.LoadDocsForEdit(store.DirOf(cur));
                                var saved = DocsIn(zip, s);
                                var ids = new HashSet<string>(saved.Select(d => d.Id), StringComparer.Ordinal);
                                onlyNow = there.Count(d => !ids.Contains(d.Id));
                                string Key(IEnumerable<DocEntry> d) => string.Join("\n", d.Select(x => x.Id + "|" + x.Sha256 + "|" + x.Title));
                                if (cur.Title == s.Section.Title && Key(there) == Key(saved)) state = "same";
                            }
                            catch (RagDataException) { state = "damaged"; }
                        }
                        return new { id = s.Section.Id, scope = s.Scope, title = s.Section.Title, docs = s.Docs, state, only_now = onlyNow };
                    }).ToList(),
                };
            }
        }

        private static List<DocEntry> DocsIn(ZipArchive zip, BackupSection s)
        {
            var entry = zip.GetEntry($"{s.Scope}/{s.Folder}/docs.json") ?? throw NotABackup();
            try
            {
                using (var r = new StreamReader(entry.Open(), Encoding.UTF8))
                using (var doc = JsonDocument.Parse(r.ReadToEnd()))
                    return JsonSerializer.Deserialize<List<DocEntry>>(doc.RootElement.GetProperty("docs").GetRawText(), RagStore.PrettyJson) ?? throw NotABackup();
            }
            catch (Exception ex) when (ex is JsonException || ex is InvalidDataException || ex is KeyNotFoundException) { throw NotABackup(ex); }
        }

        // ---- restore ----

        public static object Restore(RagStore store, string path, ICollection<string> ids)
        {
            var notes = new List<string>();
            var safety = new List<string>();
            int restored = 0;
            using (var zip = OpenZip(path))
            {
                var wanted = ReadManifest(zip).Sections.Where(s => ids.Contains(s.Section.Id)).ToList();
                if (wanted.Count == 0) throw new ArgumentException(Msg("復元するセクションが選ばれていません。", "No section is selected."));
                foreach (string scope in Scopes)
                {
                    var mine = wanted.Where(s => s.Scope == scope).ToList();
                    if (mine.Count == 0) continue;
                    try
                    {
                        using (RagFiles.Lock(store.RootOf(scope)))
                            RestoreScope(store, zip, scope, mine, notes, safety);
                        restored += mine.Count;
                    }
                    catch (Exception ex) when (restored > 0)
                    {
                        throw new RagDataException(Msg($"個人のセクション {restored} 件は復元しましたが、共有のセクションは復元できませんでした。\n",
                            $"{restored} personal section(s) were restored, but the shared ones were not.\n") + ex.Message, ex);
                    }
                }
            }
            return new { ok = true, restored, notes, safety };
        }

        /// <summary>The list as it is, or when its content is damaged the version before (.bak), or null. A file in use still stops everything.</summary>
        internal static T ReadOrRepair<T>(string path, Func<T> read, Func<string, T> parse, out bool damaged) where T : class
        {
            damaged = false;
            try { return read(); }
            // Could not be opened or read, which says nothing about its content.
            catch (RagDataException ex) when (!(ex.InnerException is IOException || ex.InnerException is UnauthorizedAccessException)) { damaged = true; }
            try { return RagFiles.Read(path + ".bak", parse); } catch (RagDataException) { return null; }
        }

        private static void RestoreScope(RagStore store, ZipArchive zip, string scope, List<BackupSection> wanted, List<string> notes, List<string> safety)
        {
            string root = store.RootOf(scope);
            string regPath = Path.Combine(root, "registry.json"), hidePath = Path.Combine(root, "redactions.json");
            var reg = ReadOrRepair(regPath, () => store.LoadRegistryForEdit(scope), t => RagStore.ParseRegistry(t, scope), out bool regDamaged);
            var hidden = ReadOrRepair(hidePath, () => store.LoadRedactions(scope), RagStore.ParseRedactions, out bool hideDamaged);
            if (reg == null)
            {
                // Without any list: the section folders are still there. They come back under a name that says so.
                reg = Directory.GetDirectories(root)
                    .Where(d => IdRx.IsMatch(Path.GetFileName(d)) && RagStore.ScopeOfId(Path.GetFileName(d)) == scope
                        && File.Exists(Path.Combine(d, "docs.json")) && !File.Exists(Path.Combine(d, RagStore.DeletedMark)))
                    .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, "docs.json")))
                    .Select(d => new SectionEntry { Id = IdOfFolder(Path.GetFileName(d)), Dir = Path.GetFileName(d), Scope = scope, Title = Msg("名前不明 ", "Unknown name ") + Path.GetFileName(d) })
                    .Where(s => wanted.All(w => w.Folder != s.Dir && w.Section.Id != s.Id)).ToList();
                foreach (var g in reg.GroupBy(s => s.Id).ToList())
                    foreach (var older in g.Skip(1)) older.Id = older.Dir;   // two folders of one section: the newer one keeps the id
                foreach (var s in reg)
                    if (hidden != null && (hidden.TryGetValue(IdOfFolder(s.Dir), out var a) | hidden.TryGetValue(s.Dir, out var b)))
                        hidden[s.Id] = (a ?? new List<string>()).Union(b ?? new List<string>()).ToList();   // hidden under either name
            }
            if (regDamaged) notes.Add(Msg("セクションの一覧が壊れていたため、直しました。名前と資料を確認してください。", "The list of sections was damaged and has been repaired. Please check the names and documents."));
            if (hideDamaged) notes.Add(Msg("墨消しの一覧が壊れていたため、残っていた分だけ戻しました。隠すべき文字が見えていないか、必ず確認してください。",
                "The list of hidden text was damaged; only what was left has been restored. Please check that nothing is visible that should be hidden."));
            hidden = hidden ?? new Dictionary<string, List<string>>(StringComparer.Ordinal);

            string copy = SafetyCopy(store, root, scope, reg.Where(s => wanted.Any(w => w.Section.Id == s.Id)).ToList(), hidden,
                regDamaged || hideDamaged ? new[] { regPath, regPath + ".bak", hidePath, hidePath + ".bak" } : new string[0]);
            if (copy != null) safety.Add(copy);

            var made = new List<string>();
            var old = new List<string>();
            try
            {
                foreach (var w in wanted)
                {
                    string folder = NewFolder(root, w.Section.Id);
                    string dir = Path.Combine(root, folder);
                    made.Add(dir);
                    Directory.CreateDirectory(Path.Combine(dir, "docs"));
                    File.WriteAllText(Path.Combine(dir, RagStore.DeletedMark), "");   // until the registry names it: removed at the next start
                    Unpack(store, zip, w, dir);

                    var before = reg.FirstOrDefault(s => s.Id == w.Section.Id);
                    var entry = w.Section;
                    entry.Dir = scope == "shared" ? "rag_db/" + folder : folder;
                    if (before == null) reg.Add(entry);
                    else { old.Add(store.DirOf(before)); reg[reg.IndexOf(before)] = entry; }
                    var both = (hidden.TryGetValue(entry.Id, out var h) && h != null ? h : new List<string>()).Union(w.Hidden).ToList();
                    if (both.Count > 0) hidden[entry.Id] = both;
                }
                store.SaveRedactionMap(scope, hidden);   // first: hidden text must be hidden from the moment the section is back
                store.SaveRegistry(scope, reg);
            }
            catch
            {
                foreach (string d in made) store.RemoveSectionFolder(root, d);
                throw;
            }
            foreach (string d in made) TryDeleteFile(Path.Combine(d, RagStore.DeletedMark));   // left over: harmless, the registry names the folder
            foreach (string d in old) store.RemoveSectionFolder(root, d);
        }

        /// <summary>The section id of a folder: a restored one has "_r" and the time after it (see NewFolder).</summary>
        private static string IdOfFolder(string folder) => Regex.Replace(folder, @"_r[0-9]{14}(_[0-9]+)?$", "");

        private static string NewFolder(string root, string id)
        {
            string stem = id.Split(new[] { "_r" }, StringSplitOptions.None)[0] + "_r" + Stamp(), name = stem;
            for (int i = 1; Directory.Exists(Path.Combine(root, name)); i++) name = stem + "_" + i;
            return name;
        }

        private static void Unpack(RagStore store, ZipArchive zip, BackupSection s, string dir)
        {
            string prefix = $"{s.Scope}/{s.Folder}/";
            string full = Path.GetFullPath(dir) + "\\";
            try
            {
                if (!s.Files.ContainsKey("docs.json")) throw NotABackup();
                long size = s.Files.Keys.Sum(f => zip.GetEntry(prefix + f)?.Length ?? 0), free = long.MaxValue;
                try { free = new DriveInfo(Path.GetPathRoot(full)).AvailableFreeSpace; } catch { }   // a shared folder does not say
                if (size > free)
                    throw new IOException(Msg("ディスクの空き容量が足りないため、復元できません。", "There is not enough free disk space to restore this backup."));
                foreach (var f in s.Files)
                {
                    string to = f.Key.IndexOfAny(new[] { ':', '\\' }) >= 0 ? null : Path.GetFullPath(Path.Combine(dir, f.Key));
                    if (to == null || !to.StartsWith(full, StringComparison.OrdinalIgnoreCase)) throw NotABackup();
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    var entry = zip.GetEntry(prefix + f.Key) ?? throw NotABackup();
                    using (var from = entry.Open())
                    using (var file = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        if (CopyHashed(from, file, entry.Length) != f.Value) throw NotABackup();
                }
                RagStore.LoadDocsForEdit(dir);
                store.LoadChunksFromDisk(dir);
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is JsonException || (ex is RagDataException && ex.InnerException != null)) { throw NotABackup(ex); }
        }

        /// <summary>The sections that get replaced, as a backup file of their own that can be restored the same way.</summary>
        private static string SafetyCopy(RagStore store, string root, string scope, List<SectionEntry> replaced, Dictionary<string, List<string>> hidden, string[] damagedLists)
        {
            if (replaced.Count == 0 && damagedLists.Length == 0) return null;
            string dir = Path.Combine(root, SafetyFolder);
            Directory.CreateDirectory(dir);
            string stem = Path.Combine(dir, "before_restore_" + Stamp()), path = stem + ".zip";
            for (int i = 1; File.Exists(path); i++) path = $"{stem}_{i}.zip";
            string tmp = path + ".tmp";
            try
            {
                using (var zip = new ZipArchive(new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None), ZipArchiveMode.Create))
                {
                    var manifest = new BackupManifest { Created = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) };
                    foreach (var s in replaced) AddSection(zip, manifest, store, s, hidden, strict: false);
                    foreach (string f in damagedLists) if (File.Exists(f)) AddFile(zip, f, "damaged/" + Path.GetFileName(f));
                    WriteManifest(zip, manifest);
                }
                Verify(tmp);
                RagFiles.Replace(tmp, path);
            }
            finally { TryDeleteFile(tmp); }
            return path;
        }

        private static void TryDeleteFile(string path) { try { File.Delete(path); } catch { } }
    }
}
