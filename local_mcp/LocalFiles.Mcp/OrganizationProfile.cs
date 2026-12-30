using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LocalFiles.Mcp
{
    /// <summary>One canonical place for one kind of file, e.g. code -> Documents\Code\{language}.</summary>
    /// <summary>U7: one destination of a saved rule: which files (by extension / name) go where.</summary>
    public sealed class RuleBucket
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        /// <summary>Extensions without the dot (pdf, docx); empty = any file.</summary>
        [JsonPropertyName("extensions")] public List<string> Extensions { get; set; } = new List<string>();
        [JsonPropertyName("nameContains")] public string NameContains { get; set; }
        /// <summary>A folder; may contain {year} (the file's modified year).</summary>
        [JsonPropertyName("destination")] public string Destination { get; set; }
        [JsonPropertyName("profileDestination")] public string ProfileDestination { get; set; }
        [JsonPropertyName("conflictMode")] public string ConflictMode { get; set; }
    }

    /// <summary>U7: a saved cleanup recipe, e.g. "Downloads の週次整理". Running it always shows a plan first.</summary>
    public sealed class OrganizeRule
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        /// <summary>Folder whose top-level files the rule sorts (subfolders are left alone).</summary>
        [JsonPropertyName("source")] public string Source { get; set; }
        [JsonPropertyName("operation")] public string Operation { get; set; } = "move";
        /// <summary>Files changed more recently than this are left alone (downloads in progress, open documents).</summary>
        [JsonPropertyName("minAgeMinutes")] public int MinAgeMinutes { get; set; } = 60;
        [JsonPropertyName("buckets")] public List<RuleBucket> Buckets { get; set; } = new List<RuleBucket>();
    }

    public static class RuleMatcher
    {
        private static readonly HashSet<string> PartialExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".crdownload", ".part", ".partial", ".download", ".opdownload" };

        /// <summary>
        /// A link the organizer must not follow or move (junction, symlink, unknown reparse point). OneDrive/cloud files
        /// also carry a reparse tag, even when fully downloaded: those are allowed, like the planner does.
        /// </summary>
        public static bool IsBlockedReparse(FileSystemInfo fi) =>
            (fi.Attributes & FileAttributes.ReparsePoint) != 0 && !Win32Native.IsAllowedWalkReparseTag(Win32Native.GetReparseTag(fi.FullName));

        /// <summary>Partial downloads and Office lock files that must never be sorted.</summary>
        public static bool IsPartialOrLock(FileInfo fi) =>
            fi.Name.StartsWith("~$", StringComparison.Ordinal) || fi.Name.StartsWith(".", StringComparison.Ordinal) || PartialExts.Contains(fi.Extension)
            || fi.Name.EndsWith(".!qB", StringComparison.OrdinalIgnoreCase)
            // .tmp only when small (a large .tmp can be real data, e.g. fine_tune_dataset_part_01.tmp)
            || (fi.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase) && fi.Length <= 4096);

        /// <summary>H25: UNC paths and mapped network drives (local mode never touches the NAS).</summary>
        public static bool IsNetworkPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            try { return new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network; } catch { return false; }
        }

        /// <summary>H25: reads the values used later, so a file deleted meanwhile is skipped instead of throwing.</summary>
        public static bool TryLoad(FileInfo fi)
        {
            try { if (!fi.Exists) return false; var a = fi.Attributes; var l = fi.Length; var t = fi.LastWriteTimeUtc; return true; }
            catch { return false; }
        }

        /// <summary>Top-level files of the rule's source, each assigned to the first bucket that accepts it.
        /// <paramref name="skip"/> leaves out private files (and the like) decided by the caller.</summary>
        public static List<(RuleBucket Bucket, List<FileInfo> Files)> Match(OrganizeRule rule, DateTime nowUtc, Func<string, bool> skip = null)
        {
            var result = (rule?.Buckets ?? new List<RuleBucket>()).Select(b => (b, new List<FileInfo>())).ToList();
            string src = Environment.ExpandEnvironmentVariables(rule?.Source ?? "");
            if (result.Count == 0 || string.IsNullOrWhiteSpace(src)) return result;
            if (IsNetworkPath(src) || !Directory.Exists(src)) return result;   // H25: rules never run on network drives (and an unreachable one is not waited for)
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(src).ToList(); } catch { return result; }
            foreach (string path in files)
            {
                FileInfo fi;
                try { fi = new FileInfo(path); } catch { continue; }
                if (!TryLoad(fi)) continue;   // H25
                if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || IsBlockedReparse(fi)) continue;
                if (IsPartialOrLock(fi)) continue;
                if (Win32Native.IsLiveCloudOnly(fi.FullName)) continue;   // cloud-only files are skipped by the plans too
                if (skip != null && skip(fi.FullName)) continue;
                if ((nowUtc - fi.LastWriteTimeUtc).TotalMinutes < Math.Max(0, rule.MinAgeMinutes)) continue;
                string ext = fi.Extension.TrimStart('.');
                foreach (var (b, list) in result)
                {
                    bool extOk = b.Extensions == null || b.Extensions.Count == 0 || b.Extensions.Any(x => string.Equals(x?.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase));
                    // Full/half-width and kana-insensitive, like the search.
                    bool nameOk = string.IsNullOrEmpty(b.NameContains)
                        || TextFolding.FoldForSearch(fi.Name).IndexOf(TextFolding.FoldForSearch(b.NameContains), StringComparison.Ordinal) >= 0;
                    if (extOk && nameOk) { list.Add(fi); break; }
                }
            }
            return result;
        }
    }

    public sealed class ProfileDestination
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("pattern")] public string Pattern { get; set; }
        [JsonPropertyName("description")] public string Description { get; set; }
    }

    /// <summary>
    /// The user's saved layout (U1): inbox folders to keep clean, canonical destinations and naming patterns,
    /// folders never to organize, and policies. Stored as organization_profile.json next to
    /// local_mcp_config.json; Skippy edits it in Settings and puts it in the Local prompt, and the planner
    /// enforces the never-organize list and warns when a plan invents a new folder the profile doesn't know.
    /// </summary>
    public sealed class OrganizationProfile
    {
        public static string DefaultPath => Path.Combine(LocalMcpConfig.DefaultDataRoot, "organization_profile.json");

        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("inboxFolders")] public List<string> InboxFolders { get; set; } = new List<string>();
        [JsonPropertyName("destinations")] public List<ProfileDestination> Destinations { get; set; } = new List<ProfileDestination>();
        /// <summary>Language key -> folder name used for {language}, e.g. csharp -> CSharp.</summary>
        [JsonPropertyName("languageFolders")] public Dictionary<string, string> LanguageFolders { get; set; } = new Dictionary<string, string>();
        /// <summary>Searchable, but nothing is moved out of them, into them, or renamed inside them.</summary>
        [JsonPropertyName("neverOrganize")] public List<string> NeverOrganize { get; set; } = new List<string>();
        /// <summary>skip | download: cloud-only files that would need downloading.</summary>
        [JsonPropertyName("cloudOnlyPolicy")] public string CloudOnlyPolicy { get; set; } = "skip";
        /// <summary>keep | archive: folders named *_backup_* / *backup*.</summary>
        [JsonPropertyName("backupFolderPolicy")] public string BackupFolderPolicy { get; set; } = "keep";
        /// <summary>ask | keep_newest | keep_all: duplicate files.</summary>
        [JsonPropertyName("duplicatePolicy")] public string DuplicatePolicy { get; set; } = "ask";
        /// <summary>U7: saved cleanup recipes.</summary>
        [JsonPropertyName("rules")] public List<OrganizeRule> Rules { get; set; } = new List<OrganizeRule>();

        public static OrganizationProfile CreateDefault()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string code = Path.Combine(docs, "Code");
            return new OrganizationProfile
            {
                InboxFolders = new List<string> { desk, Path.Combine(home, "Downloads") },
                Destinations = new List<ProfileDestination>
                {
                    new ProfileDestination { Name = "code", Pattern = Path.Combine(code, "{language}"), Description = "ソースコードのプロジェクト・スクリプト（言語ごと）" },
                    new ProfileDestination { Name = "installers", Pattern = Path.Combine(code, "Installers"), Description = "インストーラー・セットアップ" },
                    new ProfileDestination { Name = "libraries", Pattern = Path.Combine(code, "Library"), Description = LibrariesDescription },
                    new ProfileDestination { Name = "data", Pattern = Path.Combine(docs, "Data"), Description = "データセット・CSV・JSON" },
                    new ProfileDestination { Name = "images", Pattern = Path.Combine(docs, "Image"), Description = "画像" },
                    new ProfileDestination { Name = "archive", Pattern = Path.Combine(docs, "Archive", "{year}"), Description = "使わなくなったファイル（年ごと）" },
                },
                LanguageFolders = new Dictionary<string, string>
                {
                    ["csharp"] = "CSharp", ["cpp"] = "Cpp", ["python"] = "Python", ["javascript"] = "Node",
                },
                NeverOrganize = new List<string>
                {
                    Path.Combine(code, "Skippy"),
                    Path.Combine(code, "Cpp", "PersonalRagSystem"),
                    Path.Combine(code, "Library", "Obsidian Vault"),
                    Path.Combine(docs, "personal"),
                },
            };
        }

        /// <summary>H4: set when the profile file exists but cannot be read. Organize plans are then refused
        /// (fail closed), because the user's never-organize folders are unknown.</summary>
        [JsonIgnore] public string LoadError { get; private set; }

        /// <summary>Loads the profile; writes the defaults first when there is no file yet, so Skippy can show and edit it.</summary>
        public static OrganizationProfile LoadOrCreate(string path = null)
        {
            path = path ?? DefaultPath;
            try
            {
                if (File.Exists(path))
                {
                    // H4: retry transient locks (Settings saving) and tolerate comments / trailing commas,
                    // so a hand edit or a save in progress does not silently drop neverOrganize.
                    var opt = new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                    for (int attempt = 0; ; attempt++)
                    {
                        try
                        {
                            var p = JsonSerializer.Deserialize<OrganizationProfile>(File.ReadAllText(path, Encoding.UTF8), opt);
                            if (p != null) return p.Normalize();
                            // F9: a file containing just "null" is not "no file": fail closed, never overwrite it.
                            var bad = CreateDefault().Normalize();
                            bad.LoadError = "organization_profile.json is empty (null)";
                            return bad;
                        }
                        catch (IOException) when (attempt < 4) { System.Threading.Thread.Sleep(150); }
                    }
                }
                var d = CreateDefault();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                // F9: write the defaults atomically (temp file, then move) so Skippy never reads half a file.
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(d, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null, true);
                else File.Move(tmp, path);
                return d.Normalize();
            }
            catch (Exception ex)
            {
                var d = CreateDefault().Normalize();
                if (File.Exists(path)) d.LoadError = ex.Message; // H4: fail closed instead of silently using defaults
                return d;
            }
        }

        internal const string LibrariesDescription = "プログラミング用の外部ライブラリ・SDK・開発資料（一般の PDF・Office 文書・取扱説明書は含めない）";

        private OrganizationProfile Normalize()
        {
            string Clean(string s) => string.IsNullOrWhiteSpace(s) ? null : Environment.ExpandEnvironmentVariables(s.Trim()).TrimEnd('\\', '/').Replace('/', '\\');
            InboxFolders = (InboxFolders ?? new List<string>()).Select(Clean).Where(s => s != null).ToList();
            NeverOrganize = (NeverOrganize ?? new List<string>()).Select(Clean).Where(s => s != null).ToList();
            Destinations = (Destinations ?? new List<ProfileDestination>()).Where(d => d != null && Clean(d.Pattern) != null).ToList();
            foreach (var d in Destinations) d.Pattern = Clean(d.Pattern);
            // the old default wording ("external libraries / reference material") sent user manuals into
            // Code\Library. An untouched old default is read as the new wording; a description the user edited stays.
            foreach (var d in Destinations)
                if (string.Equals(d.Name, "libraries", StringComparison.OrdinalIgnoreCase) && d.Description == "外部ライブラリ・参考資料")
                    d.Description = LibrariesDescription;
            LanguageFolders = LanguageFolders ?? new Dictionary<string, string>();
            return this;
        }

        private static bool SameOrInside(string path, string root) =>
            string.Equals(path.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

        /// <summary>The never-organize folder that contains this path (or that this path contains), else null.</summary>
        public string NeverOrganizeHit(string path, bool includeAncestors)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string p = path.TrimEnd('\\');
            foreach (string n in NeverOrganize)
                if (SameOrInside(p, n) || (includeAncestors && SameOrInside(n, p))) return n;
            return null;
        }

        /// <summary>
        /// Warning text when creating `newFolder` puts a folder the profile doesn't know directly under a managed
        /// root (Documents, Desktop, home, or a destination's parent such as Documents\Code); null when fine.
        /// </summary>
        public string NewFolderWarning(string newFolder)
        {
            if (string.IsNullOrEmpty(newFolder)) return null;
            string folder = newFolder.TrimEnd('\\');
            string parent = Path.GetDirectoryName(folder);
            string name = Path.GetFileName(folder);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name)) return null;

            var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool anyName = false;
            foreach (var d in Destinations)
            {
                // Walk the pattern's segments: every literal prefix is a managed folder whose next segment is allowed.
                var segs = d.Pattern.Split('\\');
                string cur = segs[0];
                for (int i = 1; i < segs.Length; i++)
                {
                    managed.Add(cur);
                    if (string.Equals(cur, parent, StringComparison.OrdinalIgnoreCase))
                    {
                        string s = segs[i];
                        if (s == "{language}") foreach (var v in LanguageFolders.Values) allowed.Add(v);
                        else if (s == "{year}") { if (Regex.IsMatch(name, @"^(19|20)\d\d$")) anyName = true; }
                        else if (s.StartsWith("{")) anyName = true; // any other value: free-form names
                        else allowed.Add(s);
                    }
                    if (segs[i].StartsWith("{")) break;
                    cur = cur + "\\" + segs[i];
                }
            }
            if (!managed.Contains(parent) || anyName || allowed.Contains(name)) return null;
            string known = allowed.Count > 0 ? string.Join(", ", allowed.OrderBy(x => x).Take(12)) : L.T("（なし）");
            // F26: one language per message (English UI got the translated text plus the English tail again).
            if (L.English)
                return $"⚠ A new folder \"{name}\" will be created in {parent}; it is not in the organization profile. Profile destinations: {known}.";
            return L.F("⚠ プロファイルにない新しいフォルダ「{0}」を {1} に作ります。プロファイルの整理先: {2}。 / ", name, parent, known) +
                   $"New folder \"{name}\" is not in the organization profile.";
        }
    }
}
