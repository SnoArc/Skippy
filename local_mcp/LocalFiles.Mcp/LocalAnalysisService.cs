using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Shared secret-content detector used by read_text_preview AND search_local_content snippets (H2).
    /// Matches private keys (any "-----BEGIN … PRIVATE KEY-----" / PGP private key blocks), password/pwd/passwd
    /// assignments with any non-empty value (incl. connection strings), AWS AKIA/ASIA keys, sk-… style keys,
    /// Stripe live keys, GitHub ghp_/gho_/…/github_pat_ tokens, Slack xox[baprs]- tokens, Google AIza keys,
    /// URLs with embedded credentials and Bearer tokens.
    /// </summary>
    public static class SecretContentScanner
    {
        private static readonly Regex SecretRx = new Regex(
            string.Join("|", new[]
            {
                @"-----BEGIN[A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----",
                @"(?-i:\b(?:AKIA|ASIA)[0-9A-Z]{16}\b)",
                @"(?-i:\bsk-[A-Za-z0-9_\-]{16,})",
                @"(?-i:\b[sr]k_live_[A-Za-z0-9]{16,})",
                @"(?-i:\bgh[pousr]_[A-Za-z0-9]{20,})",
                @"(?-i:\bgithub_pat_[A-Za-z0-9_]{20,})",
                @"(?-i:\bxox[baprs]-[A-Za-z0-9\-]{10,})",
                @"(?-i:\bAIza[0-9A-Za-z\-_]{25,})",
                // password= / passwd: / passphrase= (also DB_PASSWORD=, dbPassword=, "password": "x", Password=x; in connection strings)
                @"(?:password|passwd|passphrase)[""']?\s*[:=]\s*[""']?[^\s""';,]+",
                @"(?<![A-Za-z])pwd[""']?\s*[:=]\s*[""']?[^\s""';,]+",
                @"パスワード\s*[:：=＝]\s*[\x21-\x7E]{3,}",
                @"(?:client_secret|api_?key|secret_key|access_token|auth_token)[""']?\s*[:=]\s*[""']?[^\s""']{4,}",
                @"\bBearer\s+[A-Za-z0-9\-._~+/]{20,}=*",
            }),
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Kept separate from SecretRx so the unanchored [a-z] prefix does not disable prefix-skipping on multi-MB XML/text.
        private static readonly Regex UrlCredsRx = new Regex(
            @"\b[a-z][a-z0-9+.\-]*://[^\s/:@]+:[^\s/@]+@",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// One quick pass over the text: does it hold any of the words that every alternative of <see cref="SecretRx"/> needs?
        /// The expression itself takes up to 2 ms for 1,000 characters. A new alternative there needs its word here.
        /// </summary>
        internal static bool MayMatch(string s)
        {
            bool At(int i, string word) => i >= 0 && string.Compare(s, i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0;
            for (int i = 0; i < s.Length; i++)
            {
                switch (s[i])
                {
                    case '-':
                        if (At(i, "-----BEGIN") || At(i - 2, "sk-") || At(i - 4, "xox")) return true;
                        break;
                    case '_':
                        if (At(i - 4, "live_") || At(i - 3, "gh") || At(i - 3, "pat_") || At(i - 6, "client_") || At(i - 3, "api_")
                            || At(i - 6, "secret_") || At(i - 6, "access_") || At(i - 4, "auth_")) return true;
                        break;
                    case 'A': case 'a':
                        if (At(i, "AKIA") || At(i, "ASIA") || At(i, "AIza") || At(i, "apikey")) return true;
                        break;
                    case 'P': case 'p':
                        if (At(i, "passw") || At(i, "passphrase") || At(i, "pwd")) return true;
                        break;
                    case 'B': case 'b':
                        if (At(i, "Bearer")) return true;
                        break;
                    case 'パ':
                        if (At(i, "パスワード")) return true;
                        break;
                }
            }
            return false;
        }

        internal static bool SlowMatchForTest(string text) => SecretRx.IsMatch(text);

        public static bool ContainsSecret(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (MayMatch(text) && SecretRx.IsMatch(text)) return true;
            return text.IndexOf("://", StringComparison.Ordinal) >= 0
                && text.IndexOf('@') >= 0
                && UrlCredsRx.IsMatch(text);
        }
    }

    /// <summary>
    /// Prompt-injection hardening for text wrapped in &lt;untrusted_file_content&gt; (H3): neutralizes any
    /// occurrence of the wrapper's open/close tag text inside file text (case-insensitive, optional whitespace,
    /// fullwidth brackets, HTML-entity brackets, zero-width characters) so file text can never close the wrapper.
    /// </summary>
    public static class UntrustedText
    {
        public const string OpenTag = "<untrusted_file_content>";
        public const string CloseTag = "</untrusted_file_content>";

        private static readonly Regex ZeroWidthRx = new Regex(@"[\u200B-\u200D\u2060\uFEFF\u00AD]", RegexOptions.Compiled);

        private static readonly Regex WrapperTagRx = new Regex(
            @"(?:[<＜]|&lt;?|&#0*60;?|&#x0*3c;?)\s*/?\s*(?:untrusted[\s_\-]*file[\s_\-]*content|file[\s_\-]*(?:snippet|preview))[^>＞\r\n]{0,64}(?:[>＞]|&gt;?|&#0*62;?|&#x0*3e;?)?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string Neutralize(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string s = ZeroWidthRx.Replace(text, "");
            return WrapperTagRx.Replace(s, "[tag removed]");
        }

        /// <summary>Bidi-escapes + neutralizes file text and wraps it in the untrusted tags.</summary>
        public static string Wrap(string fileText, bool newlines = false)
        {
            string body = Neutralize(TextFolding.EscapeBidi(fileText ?? ""));
            return newlines ? OpenTag + "\n" + body + "\n" + CloseTag : OpenTag + body + CloseTag;
        }
    }

    /// <summary>
    /// Phase 3 read-only analysis & inspection tools:
    ///   1. analyze_disk_usage      (allocation via GetCompressedFileSize for compressed/sparse/WOF files + volume totals + cloud split)
    ///   2. find_duplicates         (size -> 64 KB head+tail SHA-256 -> full SHA-256; hardlink-deduped on NTFS/ReFS; non-cloud only)
    ///   3. find_cleanup_candidates (ZoneId=3 + PE/MSI signature installers, timestamp-compared zip+folder pairs, live empty dirs, old logs)
    ///   4. compare_folders         (NFC + ignore-case relative path matching — never NFKC! — with contextual skips)
    ///   5. read_text_preview       (BOM/BOM-less UTF-16LE/BE before NUL check, char-boundary cut, 2-layer secret guard, untrusted tags)
    /// </summary>
    /// <summary>
    /// A folder holding 3+ source files of one language (e.g. CVT: model.py, dataset.py, train.py) is a script
    /// group even without .git or a manifest. Shared by the planner (blocks loose moves), search rows and
    /// find_orphan_scripts. Desktop / Documents / Downloads roots are dumping grounds, never groups.
    /// </summary>
    public static class ScriptGroups
    {
        public static string Language(string path)
        {
            switch (Path.GetExtension(path ?? "").ToLowerInvariant())
            {
                case ".py": case ".ipynb": return "py";
                case ".cs": return "cs";
                case ".c": case ".cc": case ".cpp": case ".cxx": case ".h": case ".hpp": return "cpp";
                case ".js": case ".ts": case ".jsx": case ".tsx": return "js";
                default: return null;
            }
        }

        /// <summary>
        /// Loose-file rule: a loose file is an orphan — no parent project and not part of
        /// another project. True when <paramref name="dir"/> or one of its ancestors (up to 6 levels, stopping at a
        /// Level A root such as Desktop / Documents / Downloads, the user profile or the drive root) holds 3+ scripts of
        /// one language: that folder is a script project, so its files (code AND data beside it) are not loose.
        /// </summary>
        public static bool IsUnderScriptProject(string dir, IEnumerable<string> levelARoots, string userProfile,
            Dictionary<string, Dictionary<string, int>> cache)
        {
            var stops = new HashSet<string>((levelARoots ?? Enumerable.Empty<string>()).Select(r => r.TrimEnd('\\')), StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(userProfile)) stops.Add(userProfile.TrimEnd('\\'));
            string cur = (dir ?? "").TrimEnd('\\');
            for (int up = 0; up < 6 && cur.Length > 3; up++)
            {
                if (stops.Contains(cur)) return false;
                Dictionary<string, int> counts;
                lock (cache)
                {
                    if (!cache.TryGetValue(cur, out counts))
                    {
                        counts = new Dictionary<string, int>();
                        try
                        {
                            foreach (var f in Directory.EnumerateFiles(cur).Take(5000))
                            {
                                string l = Language(f);
                                if (l != null) counts[l] = counts.TryGetValue(l, out int c) ? c + 1 : 1;
                            }
                        }
                        catch { }
                        cache[cur] = counts;
                    }
                }
                if (counts.Values.Any(n => n >= 3)) return true;
                string parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent)) break;
                cur = parent.TrimEnd('\\');
            }
            return false;
        }

        public static bool IsInScriptGroup(string filePath, IEnumerable<string> levelARoots,
            Dictionary<string, Dictionary<string, int>> cache)
        {
            string lang = Language(filePath);
            if (lang == null) return false;
            string parent = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(parent)) return false;
            if (levelARoots != null && levelARoots.Any(r => string.Equals(r.TrimEnd('\\'), parent.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                return false;
            Dictionary<string, int> counts;
            lock (cache)
            {
                if (!cache.TryGetValue(parent, out counts))
                {
                    counts = new Dictionary<string, int>();
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(parent).Take(5000))
                        {
                            string l = Language(f);
                            if (l != null) counts[l] = counts.TryGetValue(l, out int c) ? c + 1 : 1;
                        }
                    }
                    catch { }
                    cache[parent] = counts;
                }
            }
            return counts.TryGetValue(lang, out int n) && n >= 3;
        }
    }

    public sealed partial class LocalAnalysisService
    {
        private const uint FILE_ATTRIBUTE_SPARSE_FILE = 0x00000200;
        private const uint FILE_ATTRIBUTE_COMPRESSED = 0x00000800;
        private const uint IO_REPARSE_TAG_WOF = 0x80000017;
        private const int MaxPreviewBytes = 8192;

        internal static readonly Regex CopySuffixRx = new Regex(
            @"(?:\s*\(\d+\)|\s+-\s*コピー(?:\s*\(\d+\))?|\s+-\s*Copy(?:\s*\(\d+\))?)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HashSet<string> ArchiveExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar",
        };

        // compare_folders contextual skips
        private static readonly HashSet<string> AlwaysSkipCompareDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".svn", ".hg", "node_modules", "__pycache__", ".vs", ".idea", ".gradle", ".next", ".nuxt",
            ".pytest_cache", ".mypy_cache", ".tox", ".ipynb_checkpoints", "$RECYCLE.BIN", "System Volume Information",
        };

        private static readonly HashSet<string> ProjectBuildDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "obj", "build", "dist", "target", "out", "Intermediate", "Binaries", "DerivedData", ".venv", "venv", "Library", "Temp",
        };

        private static readonly HashSet<string> ProjectMarkerExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".sln", ".slnx", ".uproject", ".xcodeproj",
        };

        private static readonly HashSet<string> ProjectMarkerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "package.json", "pom.xml", "build.gradle", "build.gradle.kts", "settings.gradle", "Cargo.toml", "CMakeLists.txt",
            "pyproject.toml", "setup.py", "go.mod", "Makefile", "composer.json", "pubspec.yaml", "project.godot",
        };

        private static readonly HashSet<string> CleanupSkipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".svn", ".hg", "node_modules", "_internal", ".venv", "venv", "__pycache__",
            "site-packages", ".vs", ".idea", "vcpkg_installed", "packages", ".pytest_cache",
            ".mypy_cache", ".tox", ".ipynb_checkpoints", "obj", "Intermediate",
            "thirdparty", "third_party", "vendor", "TestResults",
        };

        private static readonly HashSet<string> CleanupStrongAppFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "UnityPlayer.dll", "Battle.net.dll", "unins000.exe", ".build.info",
            "libraryfolder.vdf", "libraryfolders.vdf", "steam.exe", "GameAssembly.dll",
        };

        private static readonly HashSet<string> CleanupStrongAppExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pak", ".pck", ".wad", ".vpk", ".mpq", ".ucas", ".utoc", ".vmx", ".vbox",
        };

        private static readonly HashSet<string> UnmistakableBuildOrRuntimeDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "_internal", ".venv", "venv", "__pycache__", "site-packages", "vcpkg_installed",
            ".vs", "node_modules", ".pytest_cache", ".mypy_cache", ".gradle", "Intermediate", "DerivedData",
        };

        internal static bool IsBuildOrRuntimeSubpath(string fullPath, bool isDir = false)
        {
            if (string.IsNullOrEmpty(fullPath)) return false;
            string[] segs = fullPath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            int limit = isDir ? segs.Length : segs.Length - 1;
            for (int i = 1; i < limit; i++)
            {
                string s = segs[i];
                if (UnmistakableBuildOrRuntimeDirs.Contains(s)) return true;
                if (i + 1 < limit)
                {
                    string next = segs[i + 1];
                    if ((s.Equals("bin", StringComparison.OrdinalIgnoreCase) || s.Equals("obj", StringComparison.OrdinalIgnoreCase)) &&
                        (next.Equals("Debug", StringComparison.OrdinalIgnoreCase) || next.Equals("Release", StringComparison.OrdinalIgnoreCase) ||
                         next.Equals("x64", StringComparison.OrdinalIgnoreCase) || next.Equals("x86", StringComparison.OrdinalIgnoreCase)))
                        return true;
                    if (s.Equals("out", StringComparison.OrdinalIgnoreCase) &&
                        (next.Equals("build", StringComparison.OrdinalIgnoreCase) || next.Equals("installer", StringComparison.OrdinalIgnoreCase)))
                        return true;
                    if ((s.Equals("x64", StringComparison.OrdinalIgnoreCase) || s.Equals("x86", StringComparison.OrdinalIgnoreCase)) &&
                        (next.Equals("Debug", StringComparison.OrdinalIgnoreCase) || next.Equals("Release", StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
            return false;
        }

        private static bool IsAppOrToolchainDirEntries(List<FastDirEntry> entries, Dictionary<string, FastDirEntry> subDirMap)
        {
            if (subDirMap.ContainsKey("steamapps")) return true;
            bool hasExe = false, hasDll = false;
            bool hasInternal = subDirMap.ContainsKey("_internal");
            foreach (var e in entries)
            {
                if (e.IsDirectory) continue;
                if (CleanupStrongAppFiles.Contains(e.Name)) return true;
                string ext = Path.GetExtension(e.Name);
                if (CleanupStrongAppExts.Contains(ext)) return true;
                if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) hasExe = true;
                else if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    hasDll = true;
                    if (e.Name.StartsWith("steam_api", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return hasExe && (hasDll || hasInternal);
        }

        private static readonly HashSet<string> OsMetadataFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "desktop.ini", "Thumbs.db", ".DS_Store",
        };

        private static readonly Encoding Cp932;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

        static LocalAnalysisService()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Cp932 = Encoding.GetEncoding(932);
        }

        private readonly LocalMcpConfig _config;
        private readonly LocalPathGuard _guard;
        private readonly LocalIndexService _index;

        public LocalAnalysisService(LocalMcpConfig config, LocalPathGuard guard, LocalIndexService index)
        {
            _config = config ?? new LocalMcpConfig();
            _guard = guard ?? new LocalPathGuard(_config);
            _index = index;
        }

        // ---- 1. analyze_disk_usage

        public object AnalyzeDiskUsage(string rawRoot, int depth = 2, int topFiles = 20, PrivacyRedactor redactor = null, CancellationToken ct = default)
        {
            if (!_guard.TryCanonicalize(rawRoot, mustExist: true, out string root, out _, out _, out string err))
                throw new ArgumentException(err);
            if (!Directory.Exists(root))
                throw new ArgumentException("存在するフォルダを指定してください。");
            if (_guard.IsPrivatePath(root))
                throw new UnauthorizedAccessException($"非公開対象 ({redactor?.Mask(root) ?? "#P1"}) は容量分析できません。");

            depth = Math.Max(1, Math.Min(4, depth));
            topFiles = Math.Max(1, Math.Min(50, topFiles));
            int keepCandidates = topFiles + 20; // extra rows so hardlink-private exclusions can be backfilled

            var vol = DetectVolume(root);
            long volumeTotal = 0, volumeUsed = 0;
            if (GetDiskFreeSpaceExW(LocalPathGuard.TrimTrailing(root) + (root.EndsWith(@"\", StringComparison.Ordinal) ? "" : @"\"),
                    out ulong _, out ulong totalBytes, out ulong totalFree))
            {
                volumeTotal = (long)totalBytes;
                volumeUsed = (long)(totalBytes - totalFree);
            }

            var folderAlloc = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var folderLogical = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var folderFiles = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var extAlloc = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var extLogical = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var extFiles = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var largest = new List<(string Path, long Alloc, long Logical, bool CloudOnly)>();
            long largestThreshold = long.MinValue;

            var bucketsOwn = new List<(string Dir, long Alloc, long Logical, long Files)>();
            long totalAlloc = 0, totalLogical = 0, totalFiles = 0, cloudOnlyCount = 0, cloudOnlyLogical = 0;
            int unreadableFolders = 0;
            var seenInodes = new HashSet<string>(StringComparer.Ordinal);

            var stack = new Stack<(string Dir, int Level, string BucketPath)>();
            stack.Push((root, 0, root));

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (cur, level, bucket) = stack.Pop();

                List<FastDirEntry> entries = ListFolder(cur, vol, ref unreadableFolders);

                foreach (var e in entries)
                {
                    bool isWofFile = !e.IsDirectory && e.IsReparsePoint && e.ReparseTag == IO_REPARSE_TAG_WOF;
                    if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag) && !isWofFile) continue;
                    string full = Path.Combine(cur, e.Name);
                    if (_guard.IsPrivatePath(full)) continue;

                    if (e.IsDirectory)
                    {
                        if (_guard.IsLevelBProtected(full, out _, blockAncestors: false)) continue;
                        string nextBucket = level < depth ? full : bucket;
                        stack.Push((full, level + 1, nextBucket));
                    }
                    else
                    {
                        long logical = e.SizeBytes;
                        long alloc = e.IsCloudOnly ? 0 : GetAllocBytes(full, e, isWofFile);

                        // Avoid double-counting hardlinks (file IDs are only meaningful on NTFS/ReFS)
                        bool countedInode = true;
                        if (vol.IsNtfsOrRefs && e.FileId != null && e.FileId.Length > 0)
                        {
                            string inodeKey = vol.VolumeGuid + ":" + Convert.ToBase64String(e.FileId);
                            countedInode = seenInodes.Add(inodeKey);
                        }

                        totalFiles++;
                        totalLogical += logical;
                        if (countedInode) totalAlloc += alloc;
                        if (e.IsCloudOnly) { cloudOnlyCount++; cloudOnlyLogical += logical; }

                        AddLong(folderAlloc, bucket, countedInode ? alloc : 0);
                        AddLong(folderLogical, bucket, logical);
                        AddLong(folderFiles, bucket, 1);

                        string extKey = Path.GetExtension(e.Name).TrimStart('.').ToUpperInvariant();
                        if (string.IsNullOrEmpty(extKey)) extKey = "(NONE)";
                        AddLong(extAlloc, extKey, countedInode ? alloc : 0);
                        AddLong(extLogical, extKey, logical);
                        AddLong(extFiles, extKey, 1);

                        // Top-N buffer: accept while below capacity or when larger than the current minimum
                        // of the retained set (threshold), then trim back to keepCandidates.
                        if (countedInode && (largest.Count < keepCandidates || alloc >= largestThreshold))
                        {
                            largest.Add((full, alloc, logical, e.IsCloudOnly));
                            if (largest.Count >= keepCandidates * 4)
                            {
                                largest = largest.OrderByDescending(x => x.Alloc).ThenByDescending(x => x.Logical).Take(keepCandidates).ToList();
                                largestThreshold = largest[largest.Count - 1].Alloc;
                            }
                        }
                    }
                }
            }

            // Each row is the whole folder with its subfolders, as Explorer shows it. (Rows with only the files that no deeper
            // row covers made "Documents" look like a few MB while its subfolders held hundreds of GB.)
            string rootKey = LocalPathGuard.TrimTrailing(root);
            long rootDirect = folderAlloc.TryGetValue(root, out long rd) ? rd : 0;
            foreach (string bucket in folderFiles.Keys.Where(k => !string.Equals(k, root, StringComparison.OrdinalIgnoreCase)).ToList())
                bucketsOwn.Add((bucket, folderAlloc[bucket], folderLogical[bucket], folderFiles[bucket]));
            folderAlloc.Clear(); folderLogical.Clear(); folderFiles.Clear();
            foreach (var b in bucketsOwn)
                for (string d = b.Dir; !string.IsNullOrEmpty(d) && !string.Equals(LocalPathGuard.TrimTrailing(d), rootKey, StringComparison.OrdinalIgnoreCase); d = Path.GetDirectoryName(d))
                {
                    AddLong(folderAlloc, d, b.Alloc);
                    AddLong(folderLogical, d, b.Logical);
                    AddLong(folderFiles, d, b.Files);
                }

            var topDirs = folderAlloc
                .OrderByDescending(kv => kv.Value)
                .ThenByDescending(kv => folderLogical.TryGetValue(kv.Key, out long lg) ? lg : 0)
                .Take(30)
                .Select(kv => new
                {
                    folder = TextFolding.EscapeBidi(kv.Key),
                    alloc_bytes = kv.Value,
                    logical_bytes = folderLogical.TryGetValue(kv.Key, out long lg) ? lg : 0,
                    file_count = folderFiles.TryGetValue(kv.Key, out long fc) ? fc : 0,
                }).ToList();

            var topFileRows = largest
                .OrderByDescending(x => x.Alloc)
                .ThenByDescending(x => x.Logical)
                .Where(x => x.CloudOnly || !IsHardlinkOfPrivatePath(x.Path))
                .Take(topFiles)
                .Select(x => new
                {
                    path = TextFolding.EscapeBidi(x.Path),
                    name = TextFolding.EscapeBidi(Path.GetFileName(x.Path)),
                    alloc_bytes = x.Alloc,
                    logical_bytes = x.Logical,
                    is_cloud_only = x.CloudOnly,
                }).ToList();

            var byExtension = extAlloc
                .OrderByDescending(kv => kv.Value)
                .ThenByDescending(kv => extLogical.TryGetValue(kv.Key, out long lg) ? lg : 0)
                .Take(20)
                .Select(kv => new
                {
                    ext = kv.Key,
                    file_count = extFiles.TryGetValue(kv.Key, out long fc) ? fc : 0,
                    alloc_bytes = kv.Value,
                    logical_bytes = extLogical.TryGetValue(kv.Key, out long lg) ? lg : 0,
                    compressibility = ClassifyCompressibility(kv.Key),
                }).ToList();

            long indexedLocal = totalAlloc;
            bool rootIsVolume = LocalPathGuard.GetDepthBelowDriveRoot(root) == 0;
            long unindexedOrExcluded = rootIsVolume && volumeUsed > 0 ? Math.Max(0, volumeUsed - indexedLocal) : 0;

            return new
            {
                root = TextFolding.EscapeBidi(root),
                root_is_volume = rootIsVolume,
                file_system = vol.FileSystem,
                volume_total = volumeTotal,
                volume_used = volumeUsed,
                indexed_local_bytes = indexedLocal,
                cloud_only_bytes = cloudOnlyLogical,
                unindexed_or_excluded_bytes = unindexedOrExcluded,
                total_alloc_bytes = totalAlloc,
                total_logical_bytes = totalLogical,
                total_files = totalFiles,
                cloud_only_count = cloudOnlyCount,
                cloud_only_logical_bytes = cloudOnlyLogical,
                unreadable_folders = unreadableFolders,
                root_direct_alloc_bytes = rootDirect,
                size_note = "folders の各行はサブフォルダを含む合計です（親と子の行は重なるため足し合わせないこと）。root_direct_alloc_bytes は root 直下のファイルの分です。" + (rootIsVolume
                    ? "alloc_bytes はディスク実占有容量（NTFS/WOF 圧縮は GetCompressedFileSize、ハードリンクは 1 回のみ、クラウド専用は 0B）、logical_bytes は論理ファイルサイズです。" +
                      "indexed_local_bytes はこの分析で集計したローカル実占有容量、cloud_only_bytes はクラウド専用ファイルの論理サイズ（ローカル占有 0B）、" +
                      "unindexed_or_excluded_bytes はボリューム使用量のうち今回集計していない分（非公開・保護フォルダ・システム領域など）です。"
                    : "alloc_bytes はこのフォルダ配下のディスク実占有容量（ハードリンクは 1 回のみ、クラウド専用は 0B）、logical_bytes は論理サイズです。" +
                      "root はサブフォルダのため volume_used はドライブ全体の参考値であり、unindexed_or_excluded_bytes は 0 です。by_extension に拡張子別の容量と圧縮効果目安を含みます。"),
                folders = topDirs,
                by_extension = byExtension,
                largest_files = topFileRows,
            };
        }

        /// <summary>Fix A: the folders whose direct files can be loose (OneDrive folders are never landing folders).</summary>
        private HashSet<string> LandingFolders(IEnumerable<string> scanRoots)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string prof = (_guard.UserProfile ?? "").TrimEnd('\\');
            if (prof.Length > 0) set.Add(prof);
            foreach (string r in _guard.LevelARoots ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrEmpty(r)) continue;
                string t = r.TrimEnd('\\');
                if (t.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                set.Add(t);
            }
            foreach (string r in scanRoots ?? Enumerable.Empty<string>())
                if (!string.IsNullOrEmpty(r)) set.Add(r.TrimEnd('\\'));   // same form as parentDir (drive root "D:\\" -> "D:")
            return set;
        }

        private static readonly HashSet<string> ImageExtsInPlace = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".tif", ".tiff", ".raw", ".cr2", ".nef", ".arw", ".dng", ".svg", ".psd" };
        private static readonly HashSet<string> VideoExtsInPlace = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".avi", ".mkv", ".wmv", ".webm", ".m4v", ".mts", ".m2ts", ".3gp" };
        private static readonly HashSet<string> AudioExtsInPlace = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".wma", ".opus" };

        /// <summary>Fix B: images under Pictures, videos under Videos, music under Music are already where they belong.</summary>
        internal static bool IsAlreadyInPlaceMedia(string path)
        {
            string ext = Path.GetExtension(path ?? "");
            bool Under(Environment.SpecialFolder f)
            {
                string root = Environment.GetFolderPath(f);
                return !string.IsNullOrEmpty(root) && LocalPathGuard.IsSameOrDescendant(root, Path.GetDirectoryName(path) ?? "");
            }
            if (ImageExtsInPlace.Contains(ext)) return Under(Environment.SpecialFolder.MyPictures);
            if (VideoExtsInPlace.Contains(ext)) return Under(Environment.SpecialFolder.MyVideos);
            if (AudioExtsInPlace.Contains(ext)) return Under(Environment.SpecialFolder.MyMusic);
            return false;
        }

        private static readonly HashSet<string> AppStateFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cache", "caches", "state", "states", "config", "configs", "settings", "session", "sessions", "logs", "log",
        };

        /// <summary>
        /// App-state JSON files are never loose files. A .json / .jsonl file is app state when it
        /// sits in the user profile itself or in a profile folder outside the user's normal folders (Desktop, Documents,
        /// Downloads, Pictures …), e.g. ~\seen_emails.json, ~\cache\articles.json, ~\state\processing_state.json — or anywhere
        /// inside a cache / state / config / settings / session / logs folder or a dot-folder.
        /// </summary>
        internal static bool IsAppStateJson(string path, string userProfile, IEnumerable<string> levelARoots)
        {
            string ext = Path.GetExtension(path ?? "");
            if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
                return false;
            string dir = Path.GetDirectoryName(path) ?? "";
            foreach (string seg in dir.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                if (AppStateFolderNames.Contains(seg) || (seg.StartsWith(".", StringComparison.Ordinal) && seg.Length > 1)) return true;
            string prof = (userProfile ?? "").TrimEnd('\\');
            if (prof.Length == 0 || !LocalPathGuard.IsSameOrDescendant(prof, dir)) return false;
            bool inNormalFolder = (levelARoots ?? Enumerable.Empty<string>())
                .Any(r => !string.IsNullOrEmpty(r) && !string.Equals(r.TrimEnd('\\'), prof, StringComparison.OrdinalIgnoreCase)
                    && LocalPathGuard.IsSameOrDescendant(r, dir));
            return !inNormalFolder;
        }

        private static readonly HashSet<string> AlreadyCompressedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PNG", "JPG", "JPEG", "WEBP", "GIF", "HEIC", "HEIF", "AVIF",
            "MP4", "MOV", "MKV", "AVI", "WMV", "WEBM", "MP3", "AAC", "M4A", "OGG", "FLAC",
            "ZIP", "7Z", "RAR", "GZ", "BZ2", "XZ", "ZST", "CAB", "ISO", "JAR", "APK", "WHL",
            "PDF", "DOCX", "XLSX", "XLSM", "PPTX", "ODT", "ODS",
            "BIN", "EXE", "MSI", "ONNX", "PARQUET", "PT", "PTH", "SAFETENSORS",
        };

        private static readonly HashSet<string> HighCompressibilityExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TXT", "JSON", "JSONL", "XML", "CSV", "TSV", "LOG", "MD", "YAML", "YML", "INI", "CFG", "TOML",
            "PY", "CS", "CPP", "CC", "CXX", "C", "H", "HPP", "JS", "TS", "JSX", "TSX", "HTML", "HTM", "CSS", "SQL",
            "SVG", "DXF", "XLS", "DOC", "RTF", "OBJ", "STL", "PLY", "PDB", "MAP",
        };

        private static readonly HashSet<string> ModerateCompressibilityExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DLL", "LIB", "SO", "PYD", "WAV", "BMP", "TIF", "TIFF", "PSD", "DWG", "JWW",
            "DB", "SQLITE", "SQLITE3", "ARROW", "DAT", "NPY", "NPZ",
        };

        internal static string ClassifyCompressibility(string extUpper)
        {
            if (string.IsNullOrEmpty(extUpper) || extUpper == "(NONE)") return "unknown";
            if (AlreadyCompressedExts.Contains(extUpper)) return "already_compressed";
            if (HighCompressibilityExts.Contains(extUpper)) return "high";
            if (ModerateCompressibilityExts.Contains(extUpper)) return "moderate";
            return "unknown";
        }

        private static long GetAllocBytes(string full, FastDirEntry e, bool isWofFile)
        {
            bool needsCompressedSize =
                (e.Attributes & (FILE_ATTRIBUTE_COMPRESSED | FILE_ATTRIBUTE_SPARSE_FILE)) != 0 ||
                isWofFile ||
                (e.IsReparsePoint && e.ReparseTag == Win32Native.IO_REPARSE_TAG_DEDUP);
            if (!needsCompressedSize) return e.AllocBytes;
            try { return Win32Native.GetAllocationSize(full, e.AllocBytes); }
            catch { return e.AllocBytes; }
        }

        // ---- 2. find_duplicates (+ 30-minute snapshot for safe bulk plan_recycle)

        internal sealed class DuplicateSnapshotGroup
        {
            public int GroupIndex;
            public string Sha256;
            public long SizeBytes;
            public long ReclaimableBytes;
            public string RecommendedKeep;
            public List<string> Duplicates;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Created, List<DuplicateSnapshotGroup> Groups)> DuplicateSnapshots
            = new System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime, List<DuplicateSnapshotGroup>)>();

        internal static string StoreDuplicateSnapshot(List<DuplicateSnapshotGroup> groups)
        {
            string id = Guid.NewGuid().ToString("N").Substring(0, 12);
            foreach (var old in DuplicateSnapshots.Where(kv => DateTime.UtcNow - kv.Value.Created > TimeSpan.FromMinutes(30)).Select(kv => kv.Key).ToList())
                DuplicateSnapshots.TryRemove(old, out _);
            foreach (var old in DuplicateSnapshots.OrderByDescending(kv => kv.Value.Created).Skip(19).Select(kv => kv.Key).ToList())
                DuplicateSnapshots.TryRemove(old, out _);
            DuplicateSnapshots[id] = (DateTime.UtcNow, groups);
            return id;
        }

        /// <summary>
        /// Resolves duplicate targets + verified kept-copy paths from a find_duplicates snapshot so plan_recycle
        /// can safely recycle hundreds of duplicate groups without the LLM transcribing raw paths.
        /// </summary>
        public static bool TryResolveDuplicateSnapshot(
            string snapshotId,
            IEnumerable<int> groupIndices,
            string folderPrefix,
            out List<string> targets,
            out List<string> keepPaths,
            out string error)
        {
            targets = new List<string>();
            keepPaths = new List<string>();
            error = null;
            foreach (var old in DuplicateSnapshots.Where(kv => DateTime.UtcNow - kv.Value.Created > TimeSpan.FromMinutes(30)).Select(kv => kv.Key).ToList())
                DuplicateSnapshots.TryRemove(old, out _);
            if (string.IsNullOrWhiteSpace(snapshotId) || !DuplicateSnapshots.TryGetValue(snapshotId.Trim(), out var snap))
            {
                error = L.T("重複検出のスナップショットが見つからないか期限切れ（30分）です。もう一度重複ファイルを検索してください。");
                return false;
            }
            var wantedGroups = groupIndices != null ? new HashSet<int>(groupIndices) : null;
            if (wantedGroups != null && wantedGroups.Count == 0) wantedGroups = null;

            string normPrefix = string.IsNullOrWhiteSpace(folderPrefix)
                ? null
                : LocalPathGuard.TrimTrailing(folderPrefix.Trim().Replace('/', '\\'));

            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenKeeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in snap.Groups)
            {
                if (wantedGroups != null && !wantedGroups.Contains(g.GroupIndex)) continue;
                bool addedAnyFromGroup = false;
                foreach (string dup in g.Duplicates)
                {
                    if (normPrefix != null && !LocalPathGuard.IsSameOrDescendant(normPrefix, dup)) continue;
                    if (seenTargets.Add(dup))
                    {
                        targets.Add(dup);
                        addedAnyFromGroup = true;
                    }
                }
                if (addedAnyFromGroup && !string.IsNullOrEmpty(g.RecommendedKeep) && seenKeeps.Add(g.RecommendedKeep))
                    keepPaths.Add(g.RecommendedKeep);
            }
            return true;
        }

        public object FindDuplicates(
            List<string> rawRoots,
            long minSizeBytes = 1024,
            List<string> types = null,
            int limit = 50,
            PrivacyRedactor redactor = null,
            CancellationToken ct = default,
            int timeBudgetSec = 25,
            bool includeProjectsAndApps = false)
        {
            var roots = NormalizeRootsOrDefault(rawRoots);
            var never = NeverOrganizeOverride ?? NeverOrganizeFilter();
            var typeSet = (types != null && types.Count > 0)
                ? new HashSet<string>(types.Select(t => t.Trim().TrimStart('.').ToUpperInvariant()), StringComparer.OrdinalIgnoreCase)
                : null;
            limit = Math.Max(1, Math.Min(100, limit));
            minSizeBytes = Math.Max(1, minSizeBytes);

            var bySize = new Dictionary<long, List<DupFileInfo>>();
            var swAll = System.Diagnostics.Stopwatch.StartNew();
            long walkMs = 0, filterMs = 0, partialMs = 0, fullMs = 0, partialFiles = 0, fullFiles = 0, fullBytes = 0;
            int skippedCloud = 0;
            int skippedPrivateHardlinks = 0;
            int unreadableFolders = 0, unreadableFiles = 0;
            int skippedNeverOrganize = 0;
            int skippedProjectOrApp = 0;
            long skippedProjectOrAppBytes = 0;

            foreach (string root in roots)
            {
                if (never(root)) { skippedNeverOrganize++; continue; }
                var vol = DetectVolume(root);
                if (vol.VolumeGuid == null) continue;
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    string cur = stack.Pop();
                    List<FastDirEntry> entries = ListFolder(cur, vol, ref unreadableFolders);

                    foreach (var e in entries)
                    {
                        if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                        string full = Path.Combine(cur, e.Name);
                        if (_guard.IsPrivatePath(full)) continue;
                        if (never(full)) { skippedNeverOrganize++; continue; }

                        if (e.IsDirectory)
                        {
                            if (_guard.IsLevelBProtected(full, out _, blockAncestors: false)) continue;
                            if (e.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                            stack.Push(full);
                        }
                        else
                        {
                            if (e.SizeBytes < minSizeBytes) continue;
                            if (e.IsCloudOnly) { skippedCloud++; continue; }
                            // M8: project/app interiors are filtered in ONE query after the walk (this opened a new
                            // SQLite connection per file while the whole tool held the redactor lock).
                            if (typeSet != null)
                            {
                                string ext = Path.GetExtension(e.Name).TrimStart('.').ToUpperInvariant();
                                if (!typeSet.Contains(ext)) continue;
                            }
                            if (!bySize.TryGetValue(e.SizeBytes, out var list))
                            {
                                list = new List<DupFileInfo>();
                                bySize[e.SizeBytes] = list;
                            }
                            list.Add(new DupFileInfo
                            {
                                FullPath = full,
                                VolumeGuid = vol.VolumeGuid,
                                MountPath = vol.MountPath,
                                // File IDs identify hardlinks only on NTFS/ReFS
                                FileIdKey = vol.IsNtfsOrRefs && e.FileId != null ? vol.VolumeGuid + ":" + Convert.ToBase64String(e.FileId) : null,
                                SizeBytes = e.SizeBytes,
                                ModifiedUtcMs = e.ModifiedUtcMs,
                            });
                        }
                    }
                }
            }

            walkMs = swAll.ElapsedMilliseconds;
            if (!includeProjectsAndApps)
            {
                var sizedFiles = bySize.Where(kv => kv.Value.Count >= 2).SelectMany(kv => kv.Value).ToList();
                var sized = sizedFiles.Select(f => f.FullPath).ToList();
                if (sized.Count > 0)
                {
                    HashSet<string> inside = null;
                    if (_index != null)
                    {
                        var volOf = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
                        foreach (var f in sizedFiles) volOf[f.FullPath] = (f.VolumeGuid, f.MountPath);
                        inside = _index.GetPathsInsideProjectOrApp(sized, p => volOf.TryGetValue(p, out var v) ? v : (null, null));
                    }
                    foreach (var kv in bySize)
                    {
                        if (kv.Value.Count < 2) continue;
                        int before = kv.Value.Count;
                        kv.Value.RemoveAll(f => (inside != null && inside.Contains(f.FullPath)) || IsBuildOrRuntimeSubpath(f.FullPath));
                        int removed = before - kv.Value.Count;
                        if (removed > 0)
                        {
                            skippedProjectOrApp += removed;
                            skippedProjectOrAppBytes += (long)removed * kv.Key;
                        }
                    }
                }
            }

            filterMs = swAll.ElapsedMilliseconds - walkMs;
            // Stage 2: Partial 64 KB head+tail hash -> Stage 3: Full SHA-256 (deduping hardlinks first!)
            // 8.1: the size groups are hashed in parallel,
            // and a file of up to 128 KB is not read twice: its "partial" hash already covers the whole file.
            var groups = new List<DupGroup>();
            long totalReclaimable = 0;
            var work = new List<(long Size, List<DupFileInfo> Files)>();
            foreach (var kv in bySize.OrderByDescending(k => k.Key))
            {
                if (kv.Value.Count < 2) continue;
                // Deduplicate NTFS hardlinks: same (volume_guid, file_id) is 1 physical file, recycling frees 0 bytes!
                var distinctInodes = new List<DupFileInfo>();
                var seenInode = new HashSet<string>(StringComparer.Ordinal);
                // C3: overlapping roots (E:\ + E:\Photos) list the same path twice; on FAT32/exFAT there is no file ID to catch it.
                var seenPath = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in kv.Value)
                {
                    if (!seenPath.Add(f.FullPath)) continue;
                    if (f.FileIdKey == null || seenInode.Add(f.FileIdKey))
                        distinctInodes.Add(f);
                }
                if (distinctInodes.Count >= 2) work.Add((kv.Key, distinctInodes));
            }
            // 8.1: the biggest possible savings first, and no new size group after the time budget (the chat waited
            // 5 minutes on Documents). What was not checked is reported, so the answer can say the list is partial.
            work = work.OrderByDescending(w => w.Size * (w.Files.Count - 1)).ToList();
            long budgetMs = Math.Max(5, timeBudgetSec) * 1000L;
            int uncheckedGroups = 0, uncheckedFiles = 0;
            long uncheckedBytes = 0, uncheckedLargest = 0;

            var groupsLock = new object();
            var po = new System.Threading.Tasks.ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(2, Math.Min(8, Environment.ProcessorCount)) };
            try
            {
                // NoBuffering: each thread takes the next item in order (the default hands out chunks of the list,
                // so big groups at the end of a chunk were left for after the budget).
                System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(work, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering), po, item =>
                {
                    if (timeBudgetSec > 0 && swAll.ElapsedMilliseconds > budgetMs)
                    {
                        Interlocked.Increment(ref uncheckedGroups);
                        Interlocked.Add(ref uncheckedFiles, item.Files.Count);
                        long most = item.Size * (item.Files.Count - 1);
                        Interlocked.Add(ref uncheckedBytes, most);
                        long seen;
                        while (most > (seen = Interlocked.Read(ref uncheckedLargest)) && Interlocked.CompareExchange(ref uncheckedLargest, most, seen) != seen) { }
                        return;
                    }
                    var sw = new System.Diagnostics.Stopwatch();
                    var byPartial = new Dictionary<string, List<DupFileInfo>>(StringComparer.Ordinal);
                    foreach (var f in item.Files)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Win32Native.IsLiveCloudOnly(f.FullPath)) { Interlocked.Increment(ref skippedCloud); continue; }
                        // Hardlinks of files inside privatePaths are never hashed or reported
                        if (IsHardlinkOfPrivatePath(f.FullPath)) { Interlocked.Increment(ref skippedPrivateHardlinks); continue; }
                        sw.Restart();
                        string ph = ComputePartialSha256(f.FullPath, f.SizeBytes);
                        Interlocked.Add(ref partialMs, sw.ElapsedMilliseconds); Interlocked.Increment(ref partialFiles);
                        if (ph == null) { Interlocked.Increment(ref unreadableFiles); continue; }
                        if (!byPartial.TryGetValue(ph, out var pl)) { pl = new List<DupFileInfo>(); byPartial[ph] = pl; }
                        pl.Add(f);
                    }

                    var found = new List<DupGroup>();
                    foreach (var pkv in byPartial)
                    {
                        if (pkv.Value.Count < 2) continue;
                        Dictionary<string, List<DupFileInfo>> byFull;
                        if (item.Size <= 131072)
                            byFull = new Dictionary<string, List<DupFileInfo>>(StringComparer.Ordinal) { [pkv.Key] = pkv.Value };   // whole file already hashed
                        else
                        {
                            byFull = new Dictionary<string, List<DupFileInfo>>(StringComparer.Ordinal);
                            foreach (var f in pkv.Value)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (Win32Native.IsLiveCloudOnly(f.FullPath)) { Interlocked.Increment(ref skippedCloud); continue; }
                                sw.Restart();
                                string fh = ComputeFullSha256(f.FullPath);
                                Interlocked.Add(ref fullMs, sw.ElapsedMilliseconds); Interlocked.Increment(ref fullFiles); Interlocked.Add(ref fullBytes, f.SizeBytes);
                                if (fh == null) { Interlocked.Increment(ref unreadableFiles); continue; }
                                if (!byFull.TryGetValue(fh, out var fl)) { fl = new List<DupFileInfo>(); byFull[fh] = fl; }
                                fl.Add(f);
                            }
                        }

                        foreach (var fkv in byFull)
                        {
                            if (fkv.Value.Count < 2) continue;
                            var sorted = fkv.Value
                                .OrderBy(f => CopySuffixRx.IsMatch(Path.GetFileNameWithoutExtension(f.FullPath)) ? 1 : 0)
                                .ThenBy(f => f.ModifiedUtcMs)
                                .ThenBy(f => f.FullPath.Length)
                                .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                                .ToList();
                            found.Add(new DupGroup
                            {
                                Sha256 = fkv.Key,
                                SizeBytes = item.Size,
                                ReclaimableBytes = (long)(sorted.Count - 1) * item.Size,
                                RecommendedKeep = sorted[0].FullPath,
                                Duplicates = sorted.Skip(1).Select(x => x.FullPath).ToList(),
                            });
                        }
                    }
                    if (found.Count > 0)
                        lock (groupsLock) { groups.AddRange(found); foreach (var g in found) totalReclaimable += g.ReclaimableBytes; }
                });
            }
            catch (AggregateException ae) when (ae.InnerExceptions.All(x => x is OperationCanceledException))
            {
                throw new OperationCanceledException(ct);
            }
            // Same order every run (the parallel stage finishes groups in any order).
            groups = groups.OrderByDescending(g => g.ReclaimableBytes).ThenBy(g => g.RecommendedKeep, StringComparer.OrdinalIgnoreCase).ToList();

            // The top list is final only if no unchecked group could save more than the last group shown.
            long lastShown = groups.Count >= limit ? groups[limit - 1].ReclaimableBytes : 0;
            bool topFinal = uncheckedGroups == 0 || uncheckedLargest <= lastShown;
            int totalDuplicateFiles = groups.Sum(g => g.Duplicates.Count);
            string dupSnapshotId = groups.Count > 0
                ? StoreDuplicateSnapshot(groups.Select((g, idx) => new DuplicateSnapshotGroup
                {
                    GroupIndex = idx + 1,
                    Sha256 = g.Sha256,
                    SizeBytes = g.SizeBytes,
                    ReclaimableBytes = g.ReclaimableBytes,
                    RecommendedKeep = g.RecommendedKeep,
                    Duplicates = g.Duplicates,
                }).ToList())
                : null;

            var topGroups = groups.Take(limit).Select((g, idx) => new
            {
                group_index = idx + 1,
                sha256 = g.Sha256.Substring(0, 16),
                size_bytes = g.SizeBytes,
                copy_count = g.Duplicates.Count,
                reclaimable_bytes = g.ReclaimableBytes,
                recommended_keep = TextFolding.EscapeBidi(g.RecommendedKeep),
                duplicates = g.Duplicates.Select(TextFolding.EscapeBidi).ToList(),
            }).ToList();

            var skipNotes = new List<string>();
            if (uncheckedGroups > 0)
            {
                skipNotes.Add(
                    L.F("時間の上限（{0} 秒）に達したため、小さいファイル {1:N0} 件（同じサイズの {2:N0} グループ）は確認していません。", Math.Max(5, timeBudgetSec), uncheckedFiles, uncheckedGroups)
                    + (topFinal ? L.T("確認していないグループはどれも表示した上位より小さいので、上位の結果はそのまま使えます。")
                                : L.T("上位の結果も完全ではない可能性があります。time_budget_sec を増やすか、フォルダを絞って再実行してください。")));
            }
            if (skippedProjectOrApp > 0)
            {
                skipNotes.Add(L.F("プロジェクトまたはアプリ／ビルド出力内のファイル {0:N0} 件（合計約 {1:F1} MB）は対象外のため重複チェックから除外しました。その中の重複も確認したい場合は include_projects_and_apps: true を指定してください。",
                    skippedProjectOrApp, skippedProjectOrAppBytes / (1024.0 * 1024.0)));
            }
            if (skippedNeverOrganize > 0)
            {
                skipNotes.Add(L.F("「整理しないフォルダ」の対象 {0:N0} 件はスキップしました。", skippedNeverOrganize));
            }
            if (unreadableFolders > 0 || unreadableFiles > 0)
            {
                skipNotes.Add(L.F("読み取れなかったフォルダ {0:N0} 件・ファイル {1:N0} 件は確認していません（使用中、またはアクセス権がない）。", unreadableFolders, unreadableFiles));
            }
            string combinedSkipNote = skipNotes.Count > 0 ? string.Join(" ", skipNotes) : null;

            return new
            {
                duplicate_snapshot_id = dupSnapshotId,
                group_count = groups.Count,
                groups_shown = topGroups.Count,
                total_duplicate_files = totalDuplicateFiles,
                total_reclaimable_bytes = totalReclaimable,
                include_projects_and_apps = includeProjectsAndApps,
                skipped_cloud_only = skippedCloud,
                skipped_private_hardlinks = skippedPrivateHardlinks,
                skipped_never_organize = skippedNeverOrganize,
                unreadable_folders = unreadableFolders,
                unreadable_files = unreadableFiles,
                skipped_project_or_app = skippedProjectOrApp,
                skipped_project_or_app_bytes = skippedProjectOrAppBytes,
                complete = uncheckedGroups == 0,
                unchecked_size_groups = uncheckedGroups,
                unchecked_files = uncheckedFiles,
                unchecked_max_reclaimable_bytes = uncheckedBytes,
                top_groups_final = topFinal,
                skip_note = combinedSkipNote,
                elapsed_ms = swAll.ElapsedMilliseconds,
                walk_ms = walkMs,
                filter_ms = filterMs,
                partial_hash_ms = partialMs,
                partial_hash_files = partialFiles,
                full_hash_ms = fullMs,
                full_hash_files = fullFiles,
                full_hash_bytes = fullBytes,
                groups = topGroups,
            };
        }

        // ---- 3. find_cleanup_candidates

        /// <summary>Tests: replaces the never-organize check of the organization profile.</summary>
        internal Func<string, bool> NeverOrganizeOverride { get; set; }

        public object FindCleanupCandidates(List<string> rawRoots, int oldTempDays = 30, PrivacyRedactor redactor = null, CancellationToken ct = default)
        {
            var roots = NormalizeRootsOrDefault(rawRoots);
            // 8.9: never-organize folders are not offered for cleanup (like the other organizing scanners, U1).
            var never = NeverOrganizeOverride ?? NeverOrganizeFilter();
            long oldCutoffMs = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, oldTempDays)).ToUnixTimeMilliseconds();

            var installers = new List<object>();
            var archivePairs = new List<object>();
            var emptyFolders = new List<string>();
            var oldTempFiles = new List<object>();
            int unreadableFolders = 0;
            int installersTotal = 0, archivePairsTotal = 0, emptyFoldersTotal = 0, oldTempFilesTotal = 0;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // roots may lie inside each other

            foreach (string root in roots)
            {
                if (_guard.IsLevelBProtected(root, out _, blockAncestors: false)) continue;
                var vol = DetectVolume(root);
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    string cur = stack.Pop();
                    if (!visited.Add(LocalPathGuard.TrimTrailing(cur))) continue;
                    List<FastDirEntry> entries = ListFolder(cur, vol, ref unreadableFolders);

                    var subDirMap = new Dictionary<string, FastDirEntry>(StringComparer.OrdinalIgnoreCase);
                    foreach (var e in entries)
                    {
                        if (e.IsDirectory) subDirMap[e.Name] = e;
                    }

                    // Skip installed apps, games, and binary toolchains (e.g. C:\poppler\Library\bin, dist\App\_internal)
                    // using the already-enumerated directory entries (zero extra I/O). Never applied to Level A roots.
                    if (!_guard.IsLevelARoot(cur) && IsAppOrToolchainDirEntries(entries, subDirMap))
                        continue;

                    foreach (var e in entries)
                    {
                        if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                        string full = Path.Combine(cur, e.Name);
                        if (_guard.IsPrivatePath(full)) continue;
                        if (!e.IsDirectory && IsHardlinkOfPrivatePath(full)) continue;   // M8: hardlink of a private file
                        if (never(full)) continue;   // 8.9: neither listed nor walked

                        if (e.IsDirectory)
                        {
                            if (_guard.IsLevelBProtected(full, out _, blockAncestors: false)) continue;
                            if (CleanupSkipDirs.Contains(e.Name) || IsBuildOrRuntimeSubpath(full, isDir: true)) continue;

                            // Live empty-folder check (never trusts stale index!)
                            if (!_guard.IsLevelARoot(full) && IsLiveDirectoryEmpty(full))
                            {
                                emptyFoldersTotal++;
                                if (emptyFolders.Count < 100) emptyFolders.Add(TextFolding.EscapeBidi(full));
                            }
                            else
                            {
                                stack.Push(full);
                            }
                            continue;
                        }

                        if (e.IsCloudOnly) continue;
                        string ext = Path.GetExtension(e.Name);

                        // 1. Downloaded installers ONLY when Zone.Identifier has ZoneId=3 (Internet) AND the file
                        //    carries a real PE (MZ…PE) or MSI (OLE compound file) signature.
                        bool isExe = ext.Equals(".exe", StringComparison.OrdinalIgnoreCase);
                        bool isMsi = ext.Equals(".msi", StringComparison.OrdinalIgnoreCase);
                        if ((isExe || isMsi) && HasInternetZoneMarker(full) && HasInstallerSignature(full, isMsi))
                        {
                            installersTotal++;
                            if (installers.Count < 50)
                            {
                                installers.Add(new
                                {
                                    path = TextFolding.EscapeBidi(full),
                                    name = TextFolding.EscapeBidi(e.Name),
                                    size_bytes = e.SizeBytes,
                                    reason = L.T("インターネットからダウンロードされたインストーラー (ZoneId=3 + 実行ファイル署名)"),
                                });
                            }
                        }

                        // 2. Archive + extracted sibling folder pair: compare timestamps to avoid flagging newer backups!
                        if (ArchiveExts.Contains(ext))
                        {
                            string stem = Path.GetFileNameWithoutExtension(e.Name);
                            if (subDirMap.TryGetValue(stem, out var sibDir))
                            {
                                bool isNewerBackup = e.ModifiedUtcMs > sibDir.ModifiedUtcMs + 60_000;
                                archivePairsTotal++;
                                if (archivePairs.Count < 50)
                                {
                                    archivePairs.Add(new
                                    {
                                        archive_path = TextFolding.EscapeBidi(full),
                                        folder_path = TextFolding.EscapeBidi(Path.Combine(cur, sibDir.Name)),
                                        archive_size_bytes = e.SizeBytes,
                                        likely_backup = isNewerBackup,
                                        note = isNewerBackup
                                            ? L.T("アーカイブの方が新しいためバックアップの可能性があります（削除非推奨）")
                                            : L.T("展開済みフォルダが存在するアーカイブ（削除候補）"),
                                    });
                                }
                            }
                        }

                        // 3. Old temp/log files (NEVER flag large data .tmp files > 1 MB or active ~$ locks!)
                        if (!e.Name.StartsWith("~$", StringComparison.Ordinal) && e.ModifiedUtcMs < oldCutoffMs &&
                            (ext.Equals(".log", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".bak", StringComparison.OrdinalIgnoreCase) ||
                             (ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) && e.SizeBytes <= 1024 * 1024)))
                        {
                            oldTempFilesTotal++;
                            if (oldTempFiles.Count < 50)
                            {
                                oldTempFiles.Add(new
                                {
                                    path = TextFolding.EscapeBidi(full),
                                    size_bytes = e.SizeBytes,
                                });
                            }
                        }
                    }
                }
            }

            return new
            {
                downloaded_installers = installers,
                archive_folder_pairs = archivePairs,
                empty_folders = emptyFolders,
                old_temp_files = oldTempFiles,
                downloaded_installers_total = installersTotal,
                archive_folder_pairs_total = archivePairsTotal,
                empty_folders_total = emptyFoldersTotal,
                old_temp_files_total = oldTempFilesTotal,
                unreadable_folders = unreadableFolders,
            };
        }

        /// <summary>
        /// True only for a real Windows PE ("MZ" + "PE\0\0" at e_lfanew) or an MSI (OLE2 compound file header).
        /// Live cloud-only check runs before the open.
        /// </summary>
        internal static bool HasInstallerSignature(string path, bool isMsi)
        {
            try
            {
                if (Win32Native.IsLiveCloudOnly(path)) return false;
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] head = new byte[4096];
                    int n = 0;
                    while (n < head.Length)
                    {
                        int r = fs.Read(head, n, head.Length - n);
                        if (r <= 0) break;
                        n += r;
                    }
                    if (isMsi)
                    {
                        byte[] ole = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
                        if (n < ole.Length) return false;
                        for (int i = 0; i < ole.Length; i++) if (head[i] != ole[i]) return false;
                        return true;
                    }
                    if (n < 0x40 || head[0] != (byte)'M' || head[1] != (byte)'Z') return false;
                    int peOffset = BitConverter.ToInt32(head, 0x3C);
                    if (peOffset <= 0 || peOffset > n - 4) return true; // MZ header present; PE header beyond 4 KB is unusual but valid
                    return head[peOffset] == (byte)'P' && head[peOffset + 1] == (byte)'E' && head[peOffset + 2] == 0 && head[peOffset + 3] == 0;
                }
            }
            catch
            {
                return false;
            }
        }

        // ---- 4. compare_folders (NFC + ordinal ignore-case — NEVER NFKC!)

        public object CompareFolders(string rawFolderA, string rawFolderB, bool compareHash = false, PrivacyRedactor redactor = null, CancellationToken ct = default)
        {
            if (!_guard.TryCanonicalize(rawFolderA, mustExist: true, out string dirA, out _, out _, out string errA))
                throw new ArgumentException(errA);
            if (!_guard.TryCanonicalize(rawFolderB, mustExist: true, out string dirB, out _, out _, out string errB))
                throw new ArgumentException(errB);
            if (!Directory.Exists(dirA) || !Directory.Exists(dirB))
                throw new ArgumentException("比較する両方のフォルダが存在する必要があります。");
            if (_guard.IsPrivatePath(dirA) || _guard.IsPrivatePath(dirB))
                throw new UnauthorizedAccessException("非公開対象 (privatePaths) はフォルダ比較できません。");

            var mapA = CollectRelativeFilesNfc(dirA, ct, out int skippedDirsA, out var unreadA);
            var mapB = CollectRelativeFilesNfc(dirB, ct, out int skippedDirsB, out var unreadB);
            foreach (var (dir, unread) in new[] { (dirA, unreadA), (dirB, unreadB) })
                if (unread.Contains(""))
                    throw new ArgumentException(L.F("フォルダを読み取れないため比較できません: {0}", redactor?.Mask(dir) ?? dir));
            // A file below a folder that the other side could not read is unknown, not missing.
            bool UnderUnread(string key, List<string> unread) =>
                unread.Any(u => key.StartsWith(u + "\\", StringComparison.OrdinalIgnoreCase));
            int notCompared = 0;

            var onlyInA = new List<string>();
            var onlyInB = new List<string>();
            var different = new List<object>();
            int identicalCount = 0;
            int skippedCloudHash = 0;

            foreach (var kv in mapA)
            {
                ct.ThrowIfCancellationRequested();
                if (!mapB.TryGetValue(kv.Key, out var b))
                {
                    if (UnderUnread(kv.Key, unreadB)) notCompared++;
                    else onlyInA.Add(TextFolding.EscapeBidi(kv.Value.RelPath));
                    continue;
                }

                var a = kv.Value;
                bool sizeDiff = a.SizeBytes != b.SizeBytes;
                // 2-second mtime tolerance (FAT32 / SMB / DST timestamp rounding, v10 §4)
                bool mtimeDiff = !sizeDiff && Math.Abs(a.ModifiedUtcMs - b.ModifiedUtcMs) > 2000;
                bool hashDiff = false, unreadable = false;
                if (!sizeDiff && compareHash)
                {
                    if (a.IsCloudOnly || b.IsCloudOnly || Win32Native.IsLiveCloudOnly(a.FullPath) || Win32Native.IsLiveCloudOnly(b.FullPath))
                    {
                        skippedCloudHash++;
                    }
                    else
                    {
                        string ha = ComputeFullSha256(a.FullPath);
                        string hb = ComputeFullSha256(b.FullPath);
                        // H25: an unreadable (locked / too long) file has no hash: never call that pair identical.
                        unreadable = ha == null || hb == null;
                        hashDiff = unreadable || !string.Equals(ha, hb, StringComparison.Ordinal);
                        if (!hashDiff) mtimeDiff = false; // Identical content overrides mtime drift when compareHash=true
                    }
                }

                if (sizeDiff || hashDiff || mtimeDiff)
                {
                    different.Add(new
                    {
                        relative_path = TextFolding.EscapeBidi(a.RelPath),
                        size_a = a.SizeBytes,
                        size_b = b.SizeBytes,
                        reason = sizeDiff ? "size_diff" : unreadable ? "unreadable" : hashDiff ? "hash_diff" : "mtime_diff",
                    });
                }
                else
                {
                    identicalCount++;
                }
            }

            foreach (var kv in mapB)
            {
                if (mapA.ContainsKey(kv.Key)) continue;
                if (UnderUnread(kv.Key, unreadA)) notCompared++;
                else onlyInB.Add(TextFolding.EscapeBidi(kv.Value.RelPath));
            }
            var unreadDirs = unreadA.Concat(unreadB).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            return new
            {
                folder_a = TextFolding.EscapeBidi(dirA),
                folder_b = TextFolding.EscapeBidi(dirB),
                identical_count = identicalCount,
                only_in_a_count = onlyInA.Count,
                only_in_b_count = onlyInB.Count,
                different_count = different.Count,
                skipped_cloud_hash = skippedCloudHash,
                skipped_dirs = skippedDirsA + skippedDirsB,
                unreadable_dirs_count = unreadDirs.Count,
                not_compared_count = notCompared,
                skip_note = "保護・システムフォルダ、.git 等のバージョン管理内部、node_modules、プロジェクトのビルド出力 (bin/obj/build など) は比較対象外です。",
                only_in_a = onlyInA.Take(100).ToList(),
                only_in_b = onlyInB.Take(100).ToList(),
                different = different.Take(100).ToList(),
                unreadable_dirs = unreadDirs.Take(100).Select(TextFolding.EscapeBidi).ToList(),
            };
        }

        // ---- 5. read_text_preview (UTF-16LE/BE before NUL check + clean char boundary + 2-layer secret guard)

        // ---------------- find_orphan_scripts / grep_local_files ----------------

        private static readonly Regex PyImportRx = new Regex(
            @"^\s*(?:from\s+(?<from>[\w\.]+)\s+import\s+(?<names>[\w\s,\*\(\)]+)|import\s+(?<imp>[\w\.\s,]+?)(?:\s+as\s+\w+)?\s*(?:#.*)?$)",
            RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly Regex PyDynamicRx = new Regex(
            @"(?:import_module|__import__|run_module)\s*\(\s*['""](?<m>[\w\.]+)['""]|['""\s/\\](?<f>[\w\-]+)\.py\b",
            RegexOptions.Compiled);
        private static readonly Regex PyMainRx = new Regex(@"^\s*if\s+__name__\s*==\s*['""]__main__['""]", RegexOptions.Compiled | RegexOptions.Multiline);

        private static readonly HashSet<string> GrepExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PY", "CS", "C", "CC", "CPP", "CXX", "H", "HPP", "JS", "TS", "JSX", "TSX", "JSON", "XML", "MD", "TXT", "CSV",
            "INI", "CFG", "TOML", "YAML", "YML", "BAT", "CMD", "PS1", "ISS", "CMAKE", "SLN", "CSPROJ", "VCXPROJ", "PROPS",
            "LOG", "HTML", "HTM", "CSS", "SQL", "SH", "IPYNB", "CONFIG", "GITIGNORE",
        };
        private static readonly HashSet<string> GrepSkipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".vs", ".idea", "node_modules", "bin", "obj", "out", "build", "dist", "venv", ".venv", "__pycache__",
            "site-packages", "packages", "vcpkg_installed", "$Recycle.Bin",
            // PyInstaller bundles and vendored code (a paddle header tree used up the whole time budget).
            "_internal", "thirdparty", "third_party", "vendor",
        };

        /// <summary>Fills the buffer as far as the file goes (one Read may return less).</summary>
        private static int ReadFully(Stream s, byte[] buf)
        {
            int n = 0;
            while (n < buf.Length)
            {
                int r = s.Read(buf, n, buf.Length - n);
                if (r <= 0) break;
                n += r;
            }
            return n;
        }

        /// <summary>One folder of a scan. A folder that cannot be listed is counted: its files are missing from the result.</summary>
        private static List<FastDirEntry> ListFolder(string dir, VolumeFacts vol, ref int unreadable)
        {
            var entries = Win32Native.EnumerateDirectoryFast(dir, vol.IsNtfsOrRefs, vol.IsRefs, out bool complete, out _, out _);
            if (!complete) unreadable++;
            return entries;
        }

        private string ReadSmallText(string path, int maxBytes) => ReadSmallText(path, maxBytes, out _);

        /// <summary>The start of a text file; null for a binary or large file, or one that cannot be read (<paramref name="unreadable"/>).</summary>
        private string ReadSmallText(string path, int maxBytes, out bool unreadable)
        {
            unreadable = false;
            try
            {
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length > 2 * 1024 * 1024) return null;
                    long length = fs.Length;
                    var buf = new byte[Math.Min(maxBytes, (int)length)];
                    int n = ReadFully(fs, buf);
                    if (n < buf.Length) Array.Resize(ref buf, n);
                    // UTF-16 files (.reg exports, some logs) are full of NUL bytes: look for them before the binary check.
                    if (!ExtractWorker.IsUtf16(buf) && Array.IndexOf(buf, (byte)0, 0, Math.Min(n, 4096)) >= 0) return null; // binary
                    if (length > n) buf = ExtractWorker.TrimIncompleteUtf8Tail(buf);
                    return ExtractWorker.DecodeTextSmart(buf);   // UTF-8, UTF-16 or Shift-JIS (many Japanese CSV / BAT / INI files)
                }
            }
            catch { unreadable = true; return null; }
        }

        /// <summary>
        /// Deterministic orphan check for Python scripts outside detected projects: reads each file's import
        /// lines (no LLM, no content index needed) and reports orphan / imported / script group / entrypoint.
        /// Cloud-only placeholders are never read (no hydration); private paths and their hardlinks are skipped.
        /// </summary>
        /// <summary>U1: files inside the profile's never-organize folders are left out of the organizing scanners
        /// (the planner would block moving them anyway).</summary>
        private static Func<string, bool> NeverOrganizeFilter()
        {
            OrganizationProfile prof = null;
            try { prof = OrganizationProfile.LoadOrCreate(); } catch { }
            return path => prof?.NeverOrganizeHit(path, includeAncestors: false) != null;
        }

        private static readonly Dictionary<string, string> ExtToProfileDest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["exe"] = "installers", ["msi"] = "installers", ["msix"] = "installers", ["appx"] = "installers",
            ["jpg"] = "images", ["jpeg"] = "images", ["png"] = "images", ["gif"] = "images", ["bmp"] = "images", ["webp"] = "images",
            ["heic"] = "images", ["tif"] = "images", ["tiff"] = "images",
            ["csv"] = "data", ["json"] = "data", ["jsonl"] = "data", ["parquet"] = "data", ["npy"] = "data", ["h5"] = "data",
            // 6.2: more common types. A destination is only suggested when the profile has it (HasDest).
            ["tsv"] = "data", ["ods"] = "data", ["xml"] = "data", ["sqlite"] = "data", ["db"] = "data",
            ["svg"] = "images", ["ico"] = "images", ["raw"] = "images", ["cr2"] = "images", ["nef"] = "images",
            ["zip"] = "archive", ["7z"] = "archive", ["rar"] = "archive", ["tar"] = "archive", ["gz"] = "archive", ["tgz"] = "archive",
            ["mp4"] = "videos", ["mov"] = "videos", ["mkv"] = "videos", ["avi"] = "videos", ["wmv"] = "videos", ["webm"] = "videos",
            ["mp3"] = "audio", ["wav"] = "audio", ["m4a"] = "audio", ["flac"] = "audio",
            ["txt"] = "documents", ["md"] = "documents", ["odt"] = "documents", ["rtf"] = "documents",
        };
        // Detected project type → language bucket of the "code" destination.
        private static readonly Dictionary<string, string> ProjectTypeToLanguage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["python"] = "python", ["csharp"] = "csharp", ["cpp"] = "cpp", ["node"] = "javascript",
            ["java"] = "java", ["go"] = "go", ["rust"] = "rust",
        };
        private static readonly Dictionary<string, string> ExtToLanguage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["py"] = "python", ["ipynb"] = "python", ["cs"] = "csharp", ["cpp"] = "cpp", ["cc"] = "cpp", ["h"] = "cpp", ["hpp"] = "cpp",
            ["js"] = "javascript", ["ts"] = "typescript", ["java"] = "java", ["go"] = "go", ["rs"] = "rust", ["r"] = "r",
        };
        /// <summary>
        /// U5 sorting screen: loose files directly in the inbox folders, each with a suggested destination and the
        /// reason (saved rule, file type). Read-only; the UI turns ticked rows into plan_organize.
        /// </summary>
        public object SuggestSorting(List<string> folders, int limit = 500, bool includeSubfolders = false, bool wholePc = false, CancellationToken ct = default)
        {
            limit = Math.Max(1, Math.Min(2000, limit));
            var prof = OrganizationProfile.LoadOrCreate();
            var never = NeverOrganizeFilter();
            bool HasDest(string name) => prof.Destinations.Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            string Resolve(string name, Dictionary<string, string> values)
            {
                var b = new OrganizeBucket { ProfileDestination = name };
                foreach (var kv in values) b.Values[kv.Key] = kv.Value;
                return LocalOperationPlanner.ResolveProfileDestination(prof, b, out _);
            }
            // 6.1: a folder that is a profile destination, or holds one (Documents\Code), is never offered for moving.
            var destBases = prof.Destinations
                .Select(d => Environment.ExpandEnvironmentVariables(d.Pattern ?? ""))
                .Select(p => p.IndexOf('{') is int i && i >= 0 ? p.Substring(0, i) : p)
                .Select(p => p.TrimEnd('\\')).Where(p => p.Length > 3).ToList();
            bool HoldsDestination(string dir) => destBases.Any(b => b.Equals(dir, StringComparison.OrdinalIgnoreCase)
                || b.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase));
            bool IsInsideDestination(string dir) => !string.IsNullOrEmpty(dir) && destBases.Any(b =>
                dir.Equals(b, StringComparison.OrdinalIgnoreCase) || dir.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase));
            // ... nor a bucket a destination fills (Documents\Code\Python for Code\{language}, Archive\2025 for Archive\{year}).
            var templateBases = prof.Destinations.Select(d => Environment.ExpandEnvironmentVariables(d.Pattern ?? ""))
                .Where(p => p.IndexOf('{') > 3).Select(p => p.Substring(0, p.IndexOf('{')).TrimEnd('\\')).ToList();
            var bucketNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Python", "Cpp", "C++", "CSharp", "C#", "Node", "JavaScript", "TypeScript", "Java", "Go", "Rust" };
            if (prof.LanguageFolders != null) foreach (var lf in prof.LanguageFolders.Values) if (!string.IsNullOrEmpty(lf)) bucketNames.Add(lf);
            bool IsBucket(string dir)
            {
                string parent = Path.GetDirectoryName(dir)?.TrimEnd('\\'), name = Path.GetFileName(dir);
                return templateBases.Any(t => t.Equals(parent, StringComparison.OrdinalIgnoreCase))
                    && (bucketNames.Contains(name) || System.Text.RegularExpressions.Regex.IsMatch(name, @"^(19|20)\d\d$"));
            }

            (string Dest, string Reason, string Kind) ClassifyFile(string path, string name, string extRaw, DateTime modLocal, string parentDir,
                Dictionary<string, (string FullName, string Rule, RuleBucket Bucket)> ruleMatches)
            {
                string ext = (extRaw ?? "").TrimStart('.');
                string year = modLocal.Year.ToString(CultureInfo.InvariantCulture);
                string dest = null, reason = null, kind = "none";
                if (ruleMatches != null && ruleMatches.TryGetValue(path, out var rm))
                {
                    dest = rm.Bucket.ProfileDestination != null
                        ? Resolve(rm.Bucket.ProfileDestination, new Dictionary<string, string> { ["year"] = year })
                        : System.Text.RegularExpressions.Regex.Replace(Environment.ExpandEnvironmentVariables(rm.Bucket.Destination ?? ""), @"\{year\}", year, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    reason = L.F("ルール「{0}」", rm.Rule); kind = "rule";
                }
                if (dest == null && ExtToProfileDest.TryGetValue(ext, out string pd) && HasDest(pd))
                {
                    dest = Resolve(pd, new Dictionary<string, string> { ["year"] = year });
                    reason = L.F("種類: .{0} → {1}", ext.ToLowerInvariant(), pd); kind = "type";
                }
                if (dest == null && ExtToLanguage.TryGetValue(ext, out string lang) && HasDest("code"))
                {
                    dest = Resolve("code", new Dictionary<string, string> { ["language"] = lang, ["year"] = year });
                    if (dest != null) { reason = L.F("種類: {0} のコード", lang); kind = "type"; }
                }
                if (dest != null && string.Equals(dest.TrimEnd('\\'), parentDir, StringComparison.OrdinalIgnoreCase)) { dest = null; kind = "none"; }
                return (dest, reason, kind);
            }

            if (wholePc && (folders == null || folders.Count == 0) && _index != null)
            {
                var scanRoots = _index.GetDefaultScanRoots();
                var inboxSet = new HashSet<string>(
                    (prof.InboxFolders ?? new List<string>()).Select(f => Environment.ExpandEnvironmentVariables(f ?? "").TrimEnd('\\')),
                    StringComparer.OrdinalIgnoreCase);
                string userProf = (_guard.UserProfile ?? "").TrimEnd('\\');
                var allRuleMatches = (prof.Rules ?? new List<OrganizeRule>())
                    .SelectMany(r => RuleMatcher.Match(new OrganizeRule { Name = r.Name, Source = r.Source, MinAgeMinutes = 0, Buckets = r.Buckets }, DateTime.UtcNow, never)
                        .SelectMany(m => m.Files.Select(f => (f.FullName, Rule: r.Name, m.Bucket))))
                    .GroupBy(x => x.FullName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var hits = _index.ListAllMatchingHits(new LocalSearchQuery
                {
                    Roots = scanRoots,   // only the current "This PC" roots (never stale rows of former roots)
                    Kind = "files",
                    ExcludeProjectFiles = true,
                }, 50000, null, ct);

                int totalW = 0, suggestedW = 0, bidiW = 0, cloudW = 0, alreadyOrgW = 0, filedW = 0, inPlaceW = 0;
                // Fix A: a loose file has NO parent folder of its own — it sits directly in a landing
                // folder (Desktop, Downloads, Documents, Pictures, Videos, Music, Screenshots …, the user folder, or the top of
                // another drive / data folder). A file inside a subfolder the user made is already filed and is never loose.
                var landing = LandingFolders(scanRoots);
                var folderCounts = new Dictionary<string, (int Count, int Suggested)>(StringComparer.OrdinalIgnoreCase);
                var candidates = new List<(int Priority, DateTime Mod, string Path, string Name, string Folder, long Size, string Dest, string Reason, string Kind)>();
                var parentSkipCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                var scriptCountCache = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
                int notOrphanW = 0;

                bool IsSkippedParent(string dir)
                {
                    if (string.IsNullOrEmpty(dir)) return true;
                    if (parentSkipCache.TryGetValue(dir, out bool cached)) return cached;
                    bool skip = IsInsideDestination(dir)
                        || LocalOperationPlanner.IsAppDataFolder(dir, out _)
                        || _guard.IsLevelBProtected(dir, out _, blockAncestors: false)
                        || _guard.IsAppOrGameProtected(dir, out _, checkDescendants: false)
                        || _guard.IsPrivatePath(dir, resolveLinks: false)
                        || never(dir)
                        // Loose = orphan: never a file that belongs to a script project (code or the data beside it).
                        || ScriptGroups.IsUnderScriptProject(dir, _guard.LevelARoots, _guard.UserProfile, scriptCountCache);
                    parentSkipCache[dir] = skip;
                    return skip;
                }

                bool IsShallowPriorityFolder(string dir)
                {
                    if (inboxSet.Contains(dir)) return true;
                    if (!string.IsNullOrEmpty(userProf) && dir.Equals(userProf, StringComparison.OrdinalIgnoreCase)) return true;
                    if (!string.IsNullOrEmpty(userProf) && dir.StartsWith(userProf + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        string rel = dir.Substring(userProf.Length + 1);
                        if (rel.IndexOf('\\') < 0) return true; // Desktop, Downloads, Documents, Pictures, Videos, Music, etc.
                    }
                    return LocalPathGuard.GetDepthBelowDriveRoot(dir) <= 1; // e.g. D:\ or D:\Folder
                }

                // Pass 1 (zero disk I/O): filter, classify and rank purely from SQLite index metadata.
                foreach (var h in hits)
                {
                    ct.ThrowIfCancellationRequested();   // B3
                    if (h.IsDirectory) continue;
                    if (h.IsCloudOnly) { cloudW++; continue; }
                    string path = h.FullPath;
                    if (string.IsNullOrEmpty(path)) continue;
                    string name = h.Name ?? Path.GetFileName(path);
                    if (string.IsNullOrEmpty(name) || name.StartsWith("~$", StringComparison.Ordinal)
                        || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase)) continue;
                    string ext = (h.Extension ?? Path.GetExtension(name)).TrimStart('.');
                    if (ext.Equals("lnk", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals("url", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals("crdownload", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals("part", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals("tmp", StringComparison.OrdinalIgnoreCase)) continue;

                    string parentDir = Path.GetDirectoryName(path)?.TrimEnd('\\');
                    if (IsInsideDestination(parentDir)) { alreadyOrgW++; continue; }
                    if (parentDir == null || !landing.Contains(parentDir)) { filedW++; continue; }
                    // Fix B: images under Pictures, videos under Videos, music under Music are already in the right place.
                    if (IsAlreadyInPlaceMedia(path)) { inPlaceW++; continue; }
                    if (IsSkippedParent(parentDir)) { notOrphanW++; continue; }
                    if (IsAppStateJson(path, _guard.UserProfile, _guard.LevelARoots)) { notOrphanW++; continue; }   // app state, not user files
                    if (RuleMatcher.IsNetworkPath(path) || _guard.IsPrivatePath(path, resolveLinks: false) || never(path)) continue;
                    if (TextFolding.EscapeBidi(path) != path) { bidiW++; continue; }

                    DateTime modLocal = h.ModifiedUtcMs > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(h.ModifiedUtcMs).LocalDateTime
                        : DateTime.Now;
                    totalW++;
                    var (dest, reason, kind) = ClassifyFile(path, name, ext, modLocal, parentDir, allRuleMatches);
                    bool hasDest = dest != null;
                    if (hasDest) suggestedW++;

                    if (!folderCounts.TryGetValue(parentDir, out var fc)) fc = (0, 0);
                    folderCounts[parentDir] = (fc.Count + 1, fc.Suggested + (hasDest ? 1 : 0));

                    int prio = (IsShallowPriorityFolder(parentDir) ? 0 : 2) + (hasDest ? 0 : 1);
                    candidates.Add((prio, modLocal, path, name, parentDir, h.SizeBytes, dest, reason, kind));
                }

                // Pass 2 (live disk/privacy verification ONLY on the emitted top-N rows):
                var selected = new List<object>(Math.Min(limit, candidates.Count));
                foreach (var c in candidates.OrderBy(x => x.Priority).ThenByDescending(x => x.Mod))
                {
                    if (selected.Count >= limit) break;
                    ct.ThrowIfCancellationRequested();
                    FileInfo fi;
                    try { fi = new FileInfo(c.Path); } catch { continue; }
                    if (!RuleMatcher.TryLoad(fi)) continue;
                    if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0
                        || RuleMatcher.IsBlockedReparse(fi) || RuleMatcher.IsPartialOrLock(fi)) continue;
                    if (_guard.IsPrivatePath(c.Path, resolveLinks: true) || IsHardlinkOfPrivatePath(c.Path)) continue;
                    if (Win32Native.IsLiveCloudOnly(c.Path)) { cloudW++; continue; }

                    selected.Add(new
                    {
                        path = TextFolding.EscapeBidi(c.Path),
                        name = TextFolding.EscapeBidi(c.Name),
                        folder = TextFolding.EscapeBidi(c.Folder),
                        size_bytes = fi.Length,
                        modified = fi.LastWriteTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        destination = c.Dest == null ? null : TextFolding.EscapeBidi(c.Dest),
                        reason = c.Reason ?? L.T("提案なし（移動先を入力してください）"),
                        kind = c.Kind,
                        is_folder = false,
                    });
                }

                var folderSummary = folderCounts
                    .OrderByDescending(kv => kv.Value.Count)
                    .Take(30)
                    .Select(kv => new { folder = TextFolding.EscapeBidi(kv.Key), count = kv.Value.Count, suggested = kv.Value.Suggested })
                    .ToList();

                return new
                {
                    ok = true,
                    whole_pc = true,
                    folders = scanRoots.Select(TextFolding.EscapeBidi).ToList(),
                    folder_summary = folderSummary,
                    total = totalW,
                    suggested = suggestedW,
                    already_organized_skipped = alreadyOrgW,
                    skipped_not_loose = notOrphanW,
                    skipped_in_own_folder = filedW,
                    skipped_media_in_place = inPlaceW,
                    loose_rule = "loose = a file directly in a landing folder (Desktop, Downloads, Documents, Pictures, Videos, Music, the user folder, the top of another drive); never a file inside a subfolder the user made, a project / app / AI model / script folder, app-state JSON, an organized destination, or images / videos / music already under Pictures / Videos / Music",
                    truncated = totalW > selected.Count,
                    skipped_special_names = bidiW,
                    skipped_cloud_only = cloudW,
                    include_subfolders = false,
                    folder_rows = 0,
                    items = selected,
                };
            }

            var roots = (folders != null && folders.Count > 0 ? folders : prof.InboxFolders ?? new List<string>())
                .Select(f => LocalPathGuard.TrimTrailing(Environment.ExpandEnvironmentVariables(f ?? ""))).Where(Directory.Exists)   // "D:" alone would be another folder than "D:\"
                .Where(f => !_guard.IsPrivatePath(f, resolveLinks: true))   // a private folder is not listed, not even by name
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var rows = new List<object>();
            int total = 0, suggested = 0, bidiSkipped = 0, cloudSkipped = 0, folderRows = 0, unreadableFolders = 0;
            foreach (string root in roots)
            {
                if (RuleMatcher.IsNetworkPath(root)) continue;   // H25: local mode never sorts the NAS / network drives
                var ruleMatches = (prof.Rules ?? new List<OrganizeRule>())
                    .Where(r => string.Equals(LocalPathGuard.TrimTrailing(Environment.ExpandEnvironmentVariables(r.Source ?? "")), root, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(r => RuleMatcher.Match(new OrganizeRule { Name = r.Name, Source = r.Source, MinAgeMinutes = 0, Buckets = r.Buckets }, DateTime.UtcNow, never)
                        .SelectMany(m => m.Files.Select(f => (f.FullName, Rule: r.Name, m.Bucket))))
                    .GroupBy(x => x.FullName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                List<string> files;
                try { files = Directory.EnumerateFiles(root).ToList(); } catch { unreadableFolders++; continue; }
                foreach (string path in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    FileInfo fi;
                    try { fi = new FileInfo(path); } catch { continue; }
                    if (!RuleMatcher.TryLoad(fi)) continue;   // H25: deleted while listing
                    if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || RuleMatcher.IsBlockedReparse(fi) || RuleMatcher.IsPartialOrLock(fi)
                        || fi.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || fi.Extension.Equals(".url", StringComparison.OrdinalIgnoreCase)) continue;
                    if (_guard.IsPrivatePath(path, resolveLinks: true) || IsHardlinkOfPrivatePath(path) || never(path)) continue;
                    if (Win32Native.IsLiveCloudOnly(path)) { cloudSkipped++; continue; }   // online-only: moving it would download it first
                    // Names with Bidi control characters are shown escaped and could not be planned from the screen.
                    if (TextFolding.EscapeBidi(path) != path) { bidiSkipped++; continue; }
                    total++;
                    if (rows.Count >= limit) continue;
                    var (dest, reason, kind) = ClassifyFile(fi.FullName, fi.Name, fi.Extension, fi.LastWriteTime, root, ruleMatches);
                    if (dest != null) suggested++;
                    rows.Add(new
                    {
                        path = TextFolding.EscapeBidi(path),
                        name = TextFolding.EscapeBidi(fi.Name),
                        folder = TextFolding.EscapeBidi(root),
                        size_bytes = fi.Length,
                        modified = fi.LastWriteTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        destination = dest == null ? null : TextFolding.EscapeBidi(dest),
                        reason = reason ?? L.T("提案なし（移動先を入力してください）"),
                        kind,
                        is_folder = false,
                    });
                }
                if (!includeSubfolders) continue;
                // 6.1: the folders directly in this folder too (loose projects and folders). A detected project
                // gets the profile's "code" destination for its language; any other folder waits for a choice.
                List<string> dirs;
                try { dirs = Directory.EnumerateDirectories(root).ToList(); } catch { unreadableFolders++; continue; }
                foreach (string dir in dirs.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    DirectoryInfo di;
                    try { di = new DirectoryInfo(dir); if (!di.Exists) continue; } catch { continue; }
                    if ((di.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                    if (_guard.IsPrivatePath(dir, resolveLinks: true) || never(dir) || HoldsDestination(dir) || IsBucket(dir)) continue;
                    // App-owned folders (Visual Studio 2022, OneNote Notebooks …) and protected ones are never offered.
                    if (LocalOperationPlanner.IsAppDataFolder(dir, out _) || _guard.IsLevelBProtected(dir, out _)
                        || _guard.IsAppOrGameProtected(dir, out _, checkDescendants: false)) continue;
                    if (TextFolding.EscapeBidi(dir) != dir) { bidiSkipped++; continue; }
                    total++; folderRows++;
                    if (rows.Count >= limit) continue;
                    string dest = null, reason = null, kind = "none";
                    string projType = _index?.TryGetProjectType(dir);
                    if (!string.IsNullOrEmpty(projType) && ProjectTypeToLanguage.TryGetValue(projType, out string plang) && HasDest("code"))
                    {
                        dest = Resolve("code", new Dictionary<string, string> { ["language"] = plang, ["year"] = di.LastWriteTime.Year.ToString(CultureInfo.InvariantCulture) });
                        if (dest != null) { reason = L.F("プロジェクト: {0}", projType); kind = "project"; }
                    }
                    if (dest != null && string.Equals(LocalPathGuard.TrimTrailing(dest), root, StringComparison.OrdinalIgnoreCase)) { dest = null; kind = "none"; reason = null; }
                    if (dest != null) suggested++;
                    rows.Add(new
                    {
                        path = dir,
                        name = TextFolding.EscapeBidi(di.Name),
                        folder = root,
                        size_bytes = 0L,
                        modified = di.LastWriteTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        destination = dest,
                        reason = reason ?? (string.IsNullOrEmpty(projType) ? L.T("フォルダ（移動先を選んでください）") : L.F("プロジェクト: {0}（整理先の候補なし）", projType)),
                        kind,
                        is_folder = true,
                    });
                }
            }
            return new
            {
                ok = true,
                folders = roots.Select(TextFolding.EscapeBidi).ToList(),
                total,
                suggested,
                truncated = total > rows.Count,
                skipped_special_names = bidiSkipped,
                skipped_cloud_only = cloudSkipped,
                unreadable_folders = unreadableFolders,
                include_subfolders = includeSubfolders,
                folder_rows = folderRows,
                items = rows,
            };
        }

        public object FindOrphanScripts(List<string> rawRoots, int limit = 100, bool includeScriptGroups = false,
            PrivacyRedactor redactor = null, CancellationToken ct = default)
        {
            limit = Math.Max(1, Math.Min(500, limit));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var files = new List<LocalSearchHit>();
            for (int page = 1; page <= 50 && _index != null; page++)
            {
                ct.ThrowIfCancellationRequested();
                var res = _index.SearchLocal(new LocalSearchQuery
                {
                    Roots = rawRoots ?? new List<string>(), Kind = "files", Types = new List<string> { "PY" },
                    ExcludeProjectFiles = true, Page = page, Limit = 100, Sort = "name_asc",
                }, redactor);
                files.AddRange(res.Items);
                if (page >= res.PageCount) break;
            }

            var levelA = _guard.LevelARoots;
            var groupCache = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            var refs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase); // module stem -> referencing files
            var isMain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usable = new List<LocalSearchHit>();
            var never = NeverOrganizeFilter();
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                if (_guard.IsPrivatePath(f.FullPath) || IsHardlinkOfPrivatePath(f.FullPath) || never(f.FullPath)) continue;
                usable.Add(f);
                if (f.IsCloudOnly || Win32Native.IsLiveCloudOnly(f.FullPath)) { unreadable.Add(f.FullPath); continue; }
                string text = ReadSmallText(f.FullPath, 512 * 1024);
                if (text == null) { unreadable.Add(f.FullPath); continue; }
                if (PyMainRx.IsMatch(text)) isMain.Add(f.FullPath);
                void AddRef(string mod)
                {
                    foreach (string part in (mod ?? "").Split(new[] { '.', ',', ' ', '(', ')', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (part == "*" || part == "import") continue;
                        if (!refs.TryGetValue(part, out var set)) refs[part] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        set.Add(f.FullPath);
                    }
                }
                foreach (Match m in PyImportRx.Matches(text))
                {
                    if (m.Groups["from"].Success) { AddRef(m.Groups["from"].Value); AddRef(m.Groups["names"].Value); }
                    else AddRef(m.Groups["imp"].Value);
                }
                foreach (Match m in PyDynamicRx.Matches(text))
                    AddRef(m.Groups["m"].Success ? m.Groups["m"].Value : m.Groups["f"].Value);
            }

            // Python finds a module next to the importer (or one level up/down in simple script folders),
            // so only references from nearby folders count; this keeps common names like utils/dataset honest.
            bool Near(string a, string b)
            {
                string da = Path.GetDirectoryName(a) ?? "", db = Path.GetDirectoryName(b) ?? "";
                if (string.Equals(da, db, StringComparison.OrdinalIgnoreCase)) return true;
                string pa = Path.GetDirectoryName(da) ?? "", pb = Path.GetDirectoryName(db) ?? "";
                return string.Equals(pa, db, StringComparison.OrdinalIgnoreCase) || string.Equals(da, pb, StringComparison.OrdinalIgnoreCase);
            }

            var dupCounts = usable.GroupBy(f => f.Name.ToLowerInvariant() + "|" + f.SizeBytes).ToDictionary(g => g.Key, g => g.Count());
            // A lone .py in a folder whose parent or child folder holds several scripts belongs to that code tree
            // (Code\CVT\Check\compare_scales.py next to Check\door_review\), so it is not an orphan.
            var pyPerDir = usable.GroupBy(f => Path.GetDirectoryName(f.FullPath) ?? "", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            bool InScriptTree(string file)
            {
                string dir = Path.GetDirectoryName(file) ?? "", parentDir = Path.GetDirectoryName(dir) ?? "";
                if (parentDir.Length > 0 && !levelA.Any(r => string.Equals(r.TrimEnd('\\'), parentDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    && pyPerDir.TryGetValue(parentDir, out int up) && up >= 2) return true;
                return pyPerDir.Any(kv => kv.Value >= 2 && string.Equals(Path.GetDirectoryName(kv.Key), dir, StringComparison.OrdinalIgnoreCase));
            }
            var rows = new List<object>();
            int orphan = 0, imported = 0, grouped = 0, unknown = 0;
            foreach (var f in usable)
            {
                string stem = Path.GetFileNameWithoutExtension(f.Name);
                var by = refs.TryGetValue(stem, out var set)
                    ? set.Where(o => !string.Equals(o, f.FullPath, StringComparison.OrdinalIgnoreCase) && Near(o, f.FullPath)).ToList()
                    : new List<string>();
                bool group = ScriptGroups.IsInScriptGroup(f.FullPath, levelA, groupCache) || InScriptTree(f.FullPath);
                string status = by.Count > 0 ? "imported" : group ? "script_group" : unreadable.Contains(f.FullPath) ? "unknown" : "orphan";
                if (status == "orphan") orphan++; else if (status == "imported") imported++; else if (status == "script_group") grouped++; else unknown++;
                if (!includeScriptGroups && status != "orphan" && status != "unknown") continue;
                if (rows.Count >= limit) continue;
                rows.Add(new
                {
                    index = rows.Count + 1,
                    name = TextFolding.EscapeBidi(f.Name),
                    path = TextFolding.EscapeBidi(f.FullPath),
                    type = f.Extension,
                    is_folder = false,
                    size_bytes = f.SizeBytes,
                    modified = DateTimeOffset.FromUnixTimeMilliseconds(f.ModifiedUtcMs).ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
                    status,
                    is_entrypoint = isMain.Contains(f.FullPath),
                    imported_by = by.Take(3).Select(p => TextFolding.EscapeBidi(Path.GetFileName(p))).ToList(),
                    duplicate_copies = dupCounts.TryGetValue(f.Name.ToLowerInvariant() + "|" + f.SizeBytes, out int dc) && dc > 1 ? (int?)dc : null,
                });
            }
            return new
            {
                total_scripts = usable.Count,
                orphan_count = orphan,
                imported_count = imported,
                script_group_count = grouped,
                unknown_count = unknown,
                total_count = rows.Count,
                items_truncated = (includeScriptGroups ? usable.Count : orphan + unknown) > rows.Count,
                elapsed_ms = sw.ElapsedMilliseconds,
                definition = "orphan = .py outside any detected project, not in a script folder (3+ .py together), and not imported/referenced by a .py file in the same, parent or child folder. unknown = could not be read (cloud-only or unreadable).",
                items = rows,
            };
        }

        /// <summary>
        /// Read-only text search inside small text/code files under the given roots (default: the user's scan
        /// roots), for things the content index does not cover (.py, .cs, configs). Skips private paths and
        /// their hardlinks, cloud-only placeholders, build/VCS folders and files over 2 MB; masks secret lines.
        /// </summary>
        public object GrepLocalFiles(List<string> rawRoots, string pattern, bool isRegex = false, bool caseSensitive = false,
            List<string> types = null, int maxHits = 100, PrivacyRedactor redactor = null, CancellationToken ct = default,
            bool groupByProject = false, bool contentBlind = false)
        {
            if (string.IsNullOrWhiteSpace(pattern)) throw new ArgumentException("pattern を指定してください。");
            // The AI does not see the text: with patterns it could still guess it, one character after the other, from the hit counts.
            if (contentBlind && (isRegex || pattern.Trim().Length < 3))
                throw new InvalidOperationException(L.T("本文非送信モードでは、正規表現と 3 文字未満の検索は使えません。探す語句をそのまま指定してください。"));
            maxHits = Math.Max(1, Math.Min(500, maxHits));
            Regex rx;
            try
            {
                rx = new Regex(isRegex ? pattern : Regex.Escape(pattern),
                    (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException ex) { throw new ArgumentException("正規表現が不正です: " + ex.Message); }
            var typeSet = (types != null && types.Count > 0)
                ? new HashSet<string>(types.Select(t => t.Trim().TrimStart('.').ToUpperInvariant()), StringComparer.OrdinalIgnoreCase)
                : GrepExts;

            var roots = NormalizeRootsOrDefault(rawRoots);
            if (groupByProject) return GrepGroupedByProject(roots, rx, typeSet, maxHits, pattern, ct, contentBlind);   // fix list 3.1
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var hits = new List<object>();
            var perFile = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int filesScanned = 0, skippedCloud = 0, skippedLarge = 0, unreadableFolders = 0, unreadableFiles = 0;
            bool truncated = false;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            const int MaxFiles = 20000;
            foreach (string root in roots)
            {
                var vol = DetectVolume(root);
                if (vol.VolumeGuid == null) continue;
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0 && !truncated)
                {
                    ct.ThrowIfCancellationRequested();
                    if (sw.ElapsedMilliseconds > 20000 || filesScanned >= MaxFiles) { truncated = true; break; }
                    string cur = stack.Pop();
                    if (!visited.Add(LocalPathGuard.TrimTrailing(cur))) continue;
                    List<FastDirEntry> entries = ListFolder(cur, vol, ref unreadableFolders);
                    foreach (var e in entries)
                    {
                        if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                        string full = Path.Combine(cur, e.Name);
                        if (_guard.IsPrivatePath(full)) continue;
                        if (e.IsDirectory)
                        {
                            if (GrepSkipDirs.Contains(e.Name) || _guard.IsLevelBProtected(full, out _, blockAncestors: false)) continue;
                            stack.Push(full);
                            continue;
                        }
                        string ext = Path.GetExtension(e.Name).TrimStart('.').ToUpperInvariant();
                        if (!typeSet.Contains(ext)) continue;
                        if (e.SizeBytes > 2 * 1024 * 1024) { skippedLarge++; continue; }
                        if (e.IsCloudOnly) { skippedCloud++; continue; }
                        if (IsHardlinkOfPrivatePath(full)) continue;
                        if (LocalContentIndexService.IsSecretFilename(full)) continue; // C7: credentials.json, .pem, .env …
                        filesScanned++;
                        string text = ReadSmallText(full, 2 * 1024 * 1024, out bool unreadable);
                        if (unreadable) unreadableFiles++;
                        if (text == null) continue;
                        // C7: judge the whole file, so a multi-line PEM key body is hidden too (not just its first line).
                        bool fileHasSecret = SecretContentScanner.ContainsSecret(text);
                        if (fileHasSecret && contentBlind) continue;   // a hit would confirm a guessed password
                        int lineNo = 0;
                        foreach (string line in text.Split('\n'))
                        {
                            lineNo++;
                            bool match;
                            try { match = rx.IsMatch(line); } catch (RegexMatchTimeoutException) { match = false; }
                            if (!match) continue;
                            perFile[full] = perFile.TryGetValue(full, out int c) ? c + 1 : 1;
                            if (hits.Count >= maxHits) { truncated = true; continue; }
                            string shown = line.Trim();
                            if (fileHasSecret || SecretContentScanner.ContainsSecret(shown)) shown = "[秘密情報の可能性があるため非表示 / hidden: possible secret]";
                            else if (shown.Length > 200) shown = shown.Substring(0, 200) + "…";
                            hits.Add(new
                            {
                                index = hits.Count + 1,
                                name = TextFolding.EscapeBidi(e.Name),
                                path = TextFolding.EscapeBidi(full),
                                line = lineNo,
                                text = UntrustedText.Wrap(redactor != null ? redactor.SanitizeError(shown, _guard) : _guard.RedactPrivatePathsInText(shown, new PrivacyRedactor())), // C7 + F7: untrusted, private paths masked
                            });
                        }
                    }
                }
            }
            return new
            {
                pattern,
                files_scanned = filesScanned,
                files_matched = perFile.Count,
                total_count = hits.Count,
                truncated,
                skipped_cloud_only = skippedCloud,
                skipped_over_2mb = skippedLarge,
                unreadable_folders = unreadableFolders,
                unreadable_files = unreadableFiles,
                elapsed_ms = sw.ElapsedMilliseconds,
                note = truncated ? "結果が上限に達したか時間切れのため一部のみです。roots や types を絞ってください。" : null,
                items = hits,
            };
        }

        /// <summary>
        /// grep_local_files with group_by_project. One row per project (or loose folder) whose code
        /// matches; no code lines are returned. Phase 1 walks the folders once (privacy checks happen here); phase 2
        /// reads the files in parallel, taking projects in turn and small files first, and stops reading a project
        /// once PerProjectFiles of its files matched, so one large repository cannot crowd out the others.
        /// </summary>
        private object GrepGroupedByProject(List<string> roots, Regex rx, HashSet<string> typeSet, int maxProjects, string pattern, CancellationToken ct, bool contentBlind)
        {
            const int PerProjectFiles = 5;
            const int MaxFiles = 40000;
            const long BudgetMs = 20000;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // Detected project roots, loaded once.
            var projectRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (_index != null)
            {
                try
                {
                    foreach (var h in _index.ListAllMatchingHits(new LocalSearchQuery { Roots = roots.ToList(), Kind = "projects", ExcludeProjectFiles = false }, 20000, null, ct))
                        if (!string.IsNullOrEmpty(h.FullPath)) projectRoots[LocalPathGuard.TrimTrailing(h.FullPath)] = h.ProjectType;
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
            var dirProject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string ProjectOf(string dir, string searchRoot)
            {
                if (dirProject.TryGetValue(dir, out string known)) return known;
                string found = dir;   // not inside a detected project: the folder itself
                for (string d = dir; !string.IsNullOrEmpty(d) && d.Length >= searchRoot.TrimEnd('\\').Length; d = Path.GetDirectoryName(d))
                    if (projectRoots.ContainsKey(d)) { found = d; break; }
                dirProject[dir] = found;
                return found;
            }

            // Phase 1: list candidate files per project (single thread: privacy and secret checks).
            var byProject = new Dictionary<string, List<(string Path, long Size)>>(StringComparer.OrdinalIgnoreCase);
            int listed = 0, skippedCloud = 0, skippedLarge = 0, unreadableFolders = 0, unreadableFiles = 0;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool truncated = false;
            foreach (string root in roots)
            {
                var vol = DetectVolume(root);
                if (vol.VolumeGuid == null) continue;
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (listed >= MaxFiles) { truncated = true; break; }
                    string cur = stack.Pop();
                    if (!visited.Add(LocalPathGuard.TrimTrailing(cur))) continue;
                    List<FastDirEntry> entries = ListFolder(cur, vol, ref unreadableFolders);
                    foreach (var e in entries)
                    {
                        if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                        string full = Path.Combine(cur, e.Name);
                        if (_guard.IsPrivatePath(full)) continue;
                        if (e.IsDirectory)
                        {
                            if (GrepSkipDirs.Contains(e.Name) || _guard.IsLevelBProtected(full, out _, blockAncestors: false)) continue;
                            stack.Push(full);
                            continue;
                        }
                        string ext = Path.GetExtension(e.Name).TrimStart('.').ToUpperInvariant();
                        if (!typeSet.Contains(ext)) continue;
                        if (e.SizeBytes > 2 * 1024 * 1024) { skippedLarge++; continue; }
                        if (e.IsCloudOnly) { skippedCloud++; continue; }
                        if (LocalContentIndexService.IsSecretFilename(full)) continue;
                        if (IsHardlinkOfPrivatePath(full)) continue;
                        string proj = ProjectOf(cur, root);
                        if (!byProject.TryGetValue(proj, out var list)) byProject[proj] = list = new List<(string, long)>();
                        list.Add((full, e.SizeBytes));
                        listed++;
                    }
                }
            }

            // Phase 2: projects in turn, small files first (sources before large generated files), read in parallel.
            var order = new List<(string Proj, string Path)>(listed);
            var queues = byProject.ToDictionary(kv => kv.Key, kv => new Queue<string>(kv.Value.OrderBy(f => f.Size).Select(f => f.Path)), StringComparer.OrdinalIgnoreCase);
            while (queues.Count > 0)
                foreach (string proj in queues.Keys.ToList())
                {
                    var q = queues[proj];
                    order.Add((proj, q.Dequeue()));
                    if (q.Count == 0) queues.Remove(proj);
                }
            var matched = new System.Collections.Concurrent.ConcurrentDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var readPerProject = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int filesRead = 0, filesMatched = 0;
            bool timedOut = false;
            try
            {
                System.Threading.Tasks.Parallel.ForEach(order,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount), CancellationToken = ct },
                    (item, state) =>
                    {
                        if (sw.ElapsedMilliseconds > BudgetMs) { timedOut = true; state.Stop(); return; }
                        if (matched.TryGetValue(item.Proj, out var have)) lock (have) if (have.Count >= PerProjectFiles) return;
                        Interlocked.Increment(ref filesRead);
                        readPerProject.AddOrUpdate(item.Proj, 1, (_, n) => n + 1);
                        string text = ReadSmallText(item.Path, 2 * 1024 * 1024, out bool unreadable);
                        if (unreadable) Interlocked.Increment(ref unreadableFiles);
                        if (text == null || (contentBlind && SecretContentScanner.ContainsSecret(text))) return;
                        bool hit;
                        try { hit = rx.IsMatch(text); }
                        catch (RegexMatchTimeoutException)
                        {
                            hit = false;
                            foreach (string line in text.Split('\n'))
                            {
                                try { if (rx.IsMatch(line)) { hit = true; break; } } catch (RegexMatchTimeoutException) { }
                            }
                        }
                        if (!hit) return;
                        Interlocked.Increment(ref filesMatched);
                        var files = matched.GetOrAdd(item.Proj, _ => new List<string>());
                        lock (files)
                            if (files.Count < PerProjectFiles)
                                files.Add(TextFolding.EscapeBidi(item.Path.Length > item.Proj.Length ? item.Path.Substring(item.Proj.TrimEnd('\\').Length + 1) : Path.GetFileName(item.Path)));
                    });
            }
            catch (OperationCanceledException) { throw; }

            // A project not fully read and with fewer than PerProjectFiles matches may hold more matches.
            var partly = byProject.Where(kv => (readPerProject.TryGetValue(kv.Key, out int r) ? r : 0) < kv.Value.Count
                    && (!matched.TryGetValue(kv.Key, out var m) || m.Count < PerProjectFiles))
                .Select(kv => TextFolding.EscapeBidi(kv.Key)).ToList();
            var all = matched.Where(kv => kv.Value.Count > 0).OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
            if (all.Count > maxProjects) truncated = true;
            var rows = all.Take(maxProjects).Select((kv, i) => new
            {
                index = i + 1,
                name = TextFolding.EscapeBidi(Path.GetFileName(kv.Key)),
                path = TextFolding.EscapeBidi(kv.Key),
                is_folder = true,
                project_type = projectRoots.TryGetValue(kv.Key, out string pt) ? (pt ?? _index?.TryGetProjectType(kv.Key)) : null,
                matches = kv.Value.Count,
                matched_files = kv.Value,
            }).ToList();
            return new
            {
                pattern,
                group_by_project = true,
                files_scanned = filesRead,
                files_matched = filesMatched,
                total_count = rows.Count,
                truncated = truncated || timedOut,
                skipped_cloud_only = skippedCloud,
                skipped_over_2mb = skippedLarge,
                unreadable_folders = unreadableFolders,
                unreadable_files = unreadableFiles,
                elapsed_ms = sw.ElapsedMilliseconds,
                note = L.T("1 行 = 一致したファイルを含むプロジェクト（またはフォルダ）。matches は一致したファイル数（1 プロジェクト最大 5 件まで数えます）。コードの行は返しません。"),
                partly_scanned = timedOut ? partly : new List<string>(),
                items = rows,
            };
        }

        // ---------------- Versions and backups (U6) ----------------

        // Version / copy markers, stripped (repeatedly) from the end of a name to find its "base" name.
        // A Latin marker must start a word (report_v2, 設計v2, reportV2): "dev1", "bold" or "photocopy" carry none.
        private const string WordStart = @"(?:(?<![A-Za-z])|(?-i:(?<=[a-z])(?=[A-Z])))";
        private static readonly Regex[] VersionMarkers =
        {
            new Regex(@"\s*[\(（]\d{1,3}[\)）]$", RegexOptions.Compiled),                                    // name (1)
            new Regex(@"\s*-\s*(コピー|copy)(\s*[\(（]\d+[\)）])?$", RegexOptions.Compiled | RegexOptions.IgnoreCase), // name - コピー (2)
            new Regex(@"^(コピー\s*[～~]\s*|copy of\s+)", RegexOptions.Compiled | RegexOptions.IgnoreCase),          // コピー ～ name
            new Regex(@"(の)?コピー$", RegexOptions.Compiled),
            new Regex(@"[\s_\-\.]*" + WordStart + @"(v|ver|rev|version)\.?\s*\d+([\._]\d+)*$", RegexOptions.Compiled | RegexOptions.IgnoreCase), // _v2, ver1.3
            new Regex(@"[\s_\-]*(" + WordStart + @"(final|latest|old|bak|backup|copy|draft)|最終版?|最新版?|確定版?|修正版?|改訂版?|旧|古い|控え|下書き)\d*$", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"[\s_\-]*" + WordStart + @"(backup|bak)[\s_\-]?(before[\s_\-]?\w*|\d{6,14})?$", RegexOptions.Compiled | RegexOptions.IgnoreCase), // _backup_20261210
            // dates (from FirstDateMarker on)
            new Regex(@"[\s_\-]*(19|20)\d{2}[\-_\.]?\d{2}[\-_\.]?\d{2}([\-_T]?\d{4,6})?$", RegexOptions.Compiled),  // _20261210, _2026-12-10
            new Regex(@"[\s_\-]*R\d{1,2}[\.\-_]\d{1,2}[\.\-_]\d{1,2}$", RegexOptions.Compiled),             // R6.12.10 (Reiwa)
        };
        private const int FirstDateMarker = 7;

        internal static string VersionBase(string stem)
        {
            string s = (stem ?? "").Trim();
            for (int round = 0; round < 6; round++)
            {
                string before = s;
                foreach (var rx in VersionMarkers)
                {
                    string t = rx.Replace(s, "").Trim(' ', '_', '-', '.', '　');
                    if (t.Length > 0) s = t;
                }
                if (s == before) break;
            }
            return TextFolding.FoldForSearch(s);
        }

        /// <summary>True when the name carries an explicit version or backup marker. "(1)" / "コピー" and a date alone do
        /// not count: 議事録_20261203 and 議事録_20261210 are usually two documents, not two versions.</summary>
        internal static bool HasExplicitVersionMarker(string stem)
        {
            string s = (stem ?? "").Trim();
            for (int round = 0; round < 6; round++)
            {
                for (int i = 4; i < FirstDateMarker; i++) if (VersionMarkers[i].IsMatch(s)) return true;
                string before = s;
                for (int i = 0; i < VersionMarkers.Length; i++)
                {
                    if (i >= 4 && i < FirstDateMarker) continue;
                    string t = VersionMarkers[i].Replace(s, "").Trim(' ', '_', '-', '.', '　');
                    if (t.Length > 0) s = t;
                }
                if (s == before) break;
            }
            return false;
        }

        /// <summary>
        /// Finds groups of versions and copies in the same folder (report_v1 / report_v2 / report_final, "(1)",
        /// "のコピー", "_backup_20261210" folders) and zip files sitting next to their extracted folder. In each
        /// group the newest is marked keep and the rest older, so a plan can move them to _Old or the Recycle Bin.
        /// Read-only; private paths are skipped; project internals are excluded.
        /// </summary>
        private static readonly Regex CameraSequenceRx = new Regex(
            @"^(IMG|DSC|DSCN|DSCF|DCIM|PXL|VID|MVIMG|MOV|GOPR|GH\d{2}|Photo|Screenshot|Screen Shot|スクリーンショット|画面キャプチャ)[ _\-]?\d",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public object FindVersions(List<string> rawRoots, int limit = 200, PrivacyRedactor redactor = null, CancellationToken ct = default)
        {
            limit = Math.Max(1, Math.Min(1000, limit));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (_index == null) return new { ok = false, error = "インデックスがありません。" };
            var hits = _index.ListAllMatchingHits(new LocalSearchQuery
            {
                Roots = rawRoots ?? new List<string>(), Kind = "all", ExcludeProjectFiles = true,
            }, 300000, redactor, ct);
            bool truncated = hits.Count >= 300000;

            var groups = new Dictionary<string, List<(LocalSearchHit Hit, string Kind)>>(StringComparer.OrdinalIgnoreCase);
            var never = NeverOrganizeFilter();
            var byParent = hits.Where(h => !_guard.IsPrivatePath(h.FullPath) && !never(h.FullPath)).GroupBy(h => Path.GetDirectoryName(h.FullPath) ?? "", StringComparer.OrdinalIgnoreCase);
            foreach (var folder in byParent)
            {
                ct.ThrowIfCancellationRequested();
                var list = folder.ToList();
                foreach (var h in list)
                {
                    string stem = h.IsDirectory ? h.Name : Path.GetFileNameWithoutExtension(h.Name);
                    // H24: camera / screenshot sequences (IMG_20260101_120000, Screenshot 2026-…) are different
                    // pictures, never versions of each other.
                    if (!h.IsDirectory && CameraSequenceRx.IsMatch(stem)) continue;
                    string ext = h.IsDirectory ? "<dir>" : (h.Extension ?? "").ToUpperInvariant();
                    string key = folder.Key + "|" + ext + "|" + VersionBase(stem);
                    if (!groups.TryGetValue(key, out var g)) groups[key] = g = new List<(LocalSearchHit, string)>();
                    g.Add((h, "version"));
                }
                // zip + extracted folder with the same name, side by side
                var dirs = new HashSet<string>(list.Where(h => h.IsDirectory).Select(h => h.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var z in list.Where(h => !h.IsDirectory && string.Equals(h.Extension, "zip", StringComparison.OrdinalIgnoreCase)))
                {
                    string stem = Path.GetFileNameWithoutExtension(z.Name);
                    if (!dirs.Contains(stem)) continue;
                    var dir = list.First(h => h.IsDirectory && string.Equals(h.Name, stem, StringComparison.OrdinalIgnoreCase));
                    // H24: own key space; "folder|zip|stem" collided (case-insensitively) with the version group of the zips.
                    groups[folder.Key + "|<zip-pair>|" + stem] = new List<(LocalSearchHit, string)> { (dir, "extracted"), (z, "zip") };
                }
            }

            var rows = new List<object>();
            long recoverable = 0;
            int groupNo = 0, groupCount = 0;
            foreach (var g in groups.Values.Where(v => v.Count >= 2).OrderByDescending(v => v.Sum(x => x.Hit.SizeBytes)))
            {
                groupCount++;
                bool listed = rows.Count < limit;   // H24: totals cover every group, rows stop at the limit
                if (listed) groupNo++;
                bool zipPair = g.Any(x => x.Kind == "zip");
                // Keep: the extracted folder of a zip pair; otherwise the newest (ties: the shortest, unmarked name).
                var keep = zipPair ? g.First(x => x.Kind == "extracted")
                    : g.OrderByDescending(x => x.Hit.ModifiedUtcMs).ThenBy(x => x.Hit.Name.Length).First();
                foreach (var x in g.OrderByDescending(x => x.Hit.ModifiedUtcMs))
                {
                    bool isKeep = ReferenceEquals(x.Hit, keep.Hit);
                    // "(1)" / コピー names with a different size are usually different documents that downloaded
                    // with the same name (図面.pdf, 図面 (2).pdf ...): ask, don't call them old versions.
                    string stemX = x.Hit.IsDirectory ? x.Hit.Name : Path.GetFileNameWithoutExtension(x.Hit.Name);
                    bool sameSize = !x.Hit.IsDirectory && x.Hit.SizeBytes == keep.Hit.SizeBytes;
                    // H24: a zip newer than its extracted folder may be a newer backup: ask instead of calling it old.
                    bool zipIsOlder = zipPair && x.Kind == "zip" && x.Hit.ModifiedUtcMs <= keep.Hit.ModifiedUtcMs;
                    bool older = zipIsOlder || (!zipPair && (sameSize || HasExplicitVersionMarker(stemX)));
                    string role = isKeep ? "keep" : older ? "older" : "check";
                    if (role == "older") recoverable += x.Hit.SizeBytes;
                    if (!listed) continue;
                    rows.Add(new
                    {
                        path = TextFolding.EscapeBidi(x.Hit.FullPath),
                        name = TextFolding.EscapeBidi(x.Hit.Name),
                        kind = x.Hit.IsDirectory ? "folder" : "file",
                        group = groupNo,
                        role,
                        reason = zipPair ? (x.Kind == "zip" ? (role == "check" ? "展開済みフォルダより新しい zip（新しいバックアップの可能性。確認）" : "展開済みフォルダと同じ zip") : "zip を展開したフォルダ")
                            : isKeep ? "グループ内で最新"
                            : role == "check" ? "名前は同じ系統だが別の文書の可能性（日付やサイズが違う。中身を確認）"
                            : sameSize ? "同じサイズのコピー" : "古い版・バックアップ",
                        size_bytes = x.Hit.SizeBytes,
                        modified = DateTimeOffset.FromUnixTimeMilliseconds(x.Hit.ModifiedUtcMs).LocalDateTime.ToString("yyyy-MM-dd HH:mm"),
                        is_cloud_only = x.Hit.IsCloudOnly ? (bool?)true : null,
                    });
                }
            }
            return new
            {
                ok = true,
                groups = groupCount,
                groups_listed = groupNo,
                items = rows,
                recoverable_bytes = recoverable,
                scanned = hits.Count,
                truncated,
                elapsed_ms = sw.ElapsedMilliseconds,
                note = "role=older の行は、確認のうえ plan_organize（例: profile_destination=archive）や plan_recycle に source_indices で渡せます。keep は残す候補、check は別の文書の可能性があるのでユーザーに確認してから扱ってください。 / Plan older rows by row number; keep rows stay; ask about check rows.",
            };
        }

        // ---------------- Move-impact check ----------------

        private static readonly HashSet<string> ImpactExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PY", "JSON", "ISS", "CMAKE", "SLN", "SLNX", "CSPROJ", "VCXPROJ", "PROPS", "TARGETS", "XML", "CONFIG", "INI",
            "CFG", "TOML", "YAML", "YML", "BAT", "CMD", "PS1", "SH", "CODE-WORKSPACE", "IML", "ENV", "REG",
        };
        private static readonly HashSet<string> ImpactNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CMakeLists.txt", "requirements.txt", ".env", "pyvenv.cfg",
        };

        /// <summary>
        /// Before a move or rename runs, find what still points at the old paths: shortcuts (Desktop, Start menu,
        /// Startup), code/config files under Documents and Desktop, known app configs (Obsidian, VS Code, JetBrains),
        /// Skippy's own settings, and Python venvs inside moved folders (they store their own absolute path).
        /// Read-only, time-boxed; private paths and cloud-only files are never read. Results go into plan.Impact
        /// and one summary warning.
        /// </summary>
        public void AddMoveImpact(LocalPlan plan, CancellationToken ct = default)
        {
            if (plan == null) return;
            var moves = plan.Items.Where(i => i.Status == "ok" && !string.IsNullOrEmpty(i.Source) && !string.IsNullOrEmpty(i.Destination))
                .Select(i => i.Source.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (moves.Count == 0) return;
            bool partial = false;
            bool refCapHit = false;
            if (moves.Count > 300)
            {
                // Big plans: check folders and up to 300 entries; say so.
                var dirs = plan.Items.Where(i => i.Status == "ok" && i.IsDirectory).Select(i => i.Source.TrimEnd('\\'));
                moves = dirs.Concat(moves).Distinct(StringComparer.OrdinalIgnoreCase).Take(300).ToList();
                partial = true;
            }

            // Needles: each path in \, / and escaped \\ form; grouped by parent so most files need one check.
            var needles = new List<(string Source, string Needle)>();
            foreach (string s in moves)
                foreach (string v in new[] { s, s.Replace('\\', '/'), s.Replace("\\", "\\\\") })
                    needles.Add((s, v.ToLowerInvariant()));
            var parents = moves.Select(m => (Path.GetDirectoryName(m) ?? m).ToLowerInvariant())
                .SelectMany(p => new[] { p, p.Replace('\\', '/'), p.Replace("\\", "\\\\") }).Distinct().ToList();

            var found = new List<LocalImpactRef>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // H25: .lnk files store paths NUL-terminated: \0 is a boundary too.
            bool IsBoundary(string text, int end) => end >= text.Length || "\\/\"' \r\n\t;,)<|>]}\0".IndexOf(text[end]) >= 0;
            void Check(string location, string kind, string lower, Func<int, int> lineOf)
            {
                if (!parents.Any(p => lower.Contains(p))) return;
                foreach (var (src, needle) in needles)
                {
                    int i = lower.IndexOf(needle, StringComparison.Ordinal);
                    while (i >= 0 && !IsBoundary(lower, i + needle.Length)) i = lower.IndexOf(needle, i + 1, StringComparison.Ordinal);
                    if (i < 0 || !seen.Add(location + "|" + src)) continue;
                    bool inside = location.StartsWith(src + "\\", StringComparison.OrdinalIgnoreCase);
                    if (found.Count < 100)
                        found.Add(new LocalImpactRef { Source = src, Location = location, Kind = kind, Line = lineOf?.Invoke(i) ?? 0, InsideMovedFolder = inside });
                    else
                        refCapHit = true; // H9: the 100-reference cap makes the check partial
                }
            }
            int LineAt(string text, int idx) { int n = 1; for (int k = 0; k < idx && k < text.Length; k++) if (text[k] == '\n') n++; return n; }

            // 1. Shortcuts: .lnk keeps its target as UTF-16 and ANSI text, so a byte-level text check is enough.
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var lnkDirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Path.Combine(appData, @"Microsoft\Internet Explorer\Quick Launch"),
            };
            foreach (string d in lnkDirs.Where(x => !string.IsNullOrEmpty(x) && Directory.Exists(x)))
            {
                foreach (string l in SafeEnumerateFiles(d, "*.lnk", 2000))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (new FileInfo(l).Length > 1024 * 1024 || Win32Native.IsLiveCloudOnly(l)) continue;   // reading it would download it
                        var b = File.ReadAllBytes(l);
                        // UTF-16 strings can start at an odd offset inside the .lnk, so decode from both alignments.
                        string text = (Encoding.Unicode.GetString(b) + "\n" + (b.Length > 1 ? Encoding.Unicode.GetString(b, 1, b.Length - 1) : "")
                            + "\n" + Encoding.Default.GetString(b)).ToLowerInvariant();
                        string kind = l.IndexOf(@"\Startup\", StringComparison.OrdinalIgnoreCase) >= 0 ? "startup_shortcut" : "shortcut";
                        Check(l, kind, text, null);
                    }
                    catch { }
                }
            }

            // 2. Known app configs outside Documents.
            var configs = new List<string>
            {
                Path.Combine(appData, @"obsidian\obsidian.json"),
                Path.Combine(appData, @"Code\User\settings.json"),
            };
            try
            {
                string jb = Path.Combine(appData, "JetBrains");
                if (Directory.Exists(jb)) configs.AddRange(Directory.EnumerateFiles(jb, "recentProjects.xml", SearchOption.AllDirectories).Take(20));
            }
            catch { }
            foreach (string c in configs.Where(File.Exists))
            {
                string t = ReadSmallText(c, 1024 * 1024);
                if (t != null) { string lower = t.ToLowerInvariant(); Check(c, "app_config", lower, i => LineAt(lower, i)); }
            }

            // 3. Skippy's own settings (e.g. the NAS server path).
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Skippy\Skippy"))
                    if (k != null)
                        foreach (string name in k.GetValueNames())
                            if (k.GetValue(name) is string sv)
                                Check(@"HKCU\Software\Skippy\Skippy\" + name, "app_setting", sv.ToLowerInvariant(), null);
            }
            catch { }

            // 4. Code and config files: candidates come from the index (fast); without an index, walk Documents/Desktop.
            IEnumerable<string> candidates;
            if (_index != null)
                candidates = _index.ListFilesByExtOrName(ImpactExts.ToList(), ImpactNames.Select(n => n.ToLowerInvariant()).ToList(), 1024 * 1024);
            else
                candidates = WalkImpactCandidates(ct);
            // Real config files first (installer scripts, CMake, solutions, settings), then scripts, then
            // JSON/XML. Folders with hundreds of same-type files are data dumps, not configuration: skipped.
            // "Near" = under the grandparent of a moved item (e.g. Documents\Code for Code\Cpp\SampleApp).
            var nearRoots = moves.Select(m => Path.GetDirectoryName(Path.GetDirectoryName(m) ?? "") ?? "")
                .Where(r => r.Length > 3).Select(r => r.TrimEnd('\\') + "\\").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var list = candidates.Where(f => !f.Split('\\').Any(seg => GrepSkipDirs.Contains(seg))).ToList();
            var dumpDirs = new HashSet<string>(list
                .GroupBy(f => (Path.GetDirectoryName(f) ?? "") + "|" + Path.GetExtension(f).ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 150).Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
            int Rank(string f)
            {
                string ext = Path.GetExtension(f).TrimStart('.').ToUpperInvariant();
                string name = Path.GetFileName(f);
                if (ImpactNames.Contains(name) || name.StartsWith("CMake", StringComparison.OrdinalIgnoreCase) || name.StartsWith("launch", StringComparison.OrdinalIgnoreCase)) return 0;
                if (ext == "PY") return 2;
                if (ext == "JSON" || ext == "XML" || ext == "YAML" || ext == "YML") return 3;
                return 1;
            }
            var ordered = list
                .Where(f => !dumpDirs.Contains((Path.GetDirectoryName(f) ?? "") + "|" + Path.GetExtension(f).ToUpperInvariant()))
                .OrderBy(Rank)
                .ThenBy(f => nearRoots.Any(r => f.StartsWith(r, StringComparison.OrdinalIgnoreCase)) ? 0 : 1) // files near the moved folders first
                .ToList();
            int scanned = 0;
            foreach (string full in ordered)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.ElapsedMilliseconds > 15000) { partial = true; break; }
                if (_guard.IsPrivatePath(full)) continue;
                if (IsHardlinkOfPrivatePath(full)) continue;   // M8
                if (Rank(full) == 3) { try { if (new FileInfo(full).Length > 256 * 1024) continue; } catch { continue; } }
                scanned++;
                string t = ReadSmallText(full, 1024 * 1024);
                if (t == null) continue;
                string lower = t.ToLowerInvariant();
                Check(full, "file", lower, i => LineAt(lower, i));
            }

            // 5. Python venvs inside moved folders store their own absolute path and break when moved.
            foreach (string src in moves.Where(Directory.Exists))
            {
                try
                {
                    foreach (string cfg in EnumerateShallow(src, "pyvenv.cfg", 3))
                        if (found.Count < 100 && seen.Add(cfg + "|venv"))
                            found.Add(new LocalImpactRef { Source = src, Location = cfg, Kind = "venv", InsideMovedFolder = true });
                }
                catch { }
            }

            plan.Impact.AddRange(found);
            plan.ImpactPartial = partial || refCapHit;
            if (found.Count > 0)
            {
                int outside = found.Count(f => !f.InsideMovedFolder);
                string top = string.Join(" / ", found.OrderBy(f => f.InsideMovedFolder).ThenBy(f => f.Kind == "file")
                    .Take(3).Select(f => Path.GetFileName(f.Location)));
                string more = found.Count > 3 ? L.T(" ほか") : "";
                plan.Warnings.Insert(0, L.F(
                    "⚠ 移動すると壊れる可能性のある参照が {0} 件あります（移動対象の外 {1} 件）: {2}{3}。実行後に「参照を更新」で新しいパスに書き換えられます。",
                    found.Count, outside, top, more));
            }
            if (partial || refCapHit) plan.Warnings.Add(L.T("ⓘ 参照チェックは時間・件数の上限のため一部のみです。"));
        }

        /// <summary>Recursive file listing that skips unreadable subfolders instead of failing the whole tree.</summary>
        private static IEnumerable<string> SafeEnumerateFiles(string root, string pattern, int max)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            int n = 0, dirs = 0;
            // H25: junctions / symlinks are not followed (a link back to a parent looped forever) and the walk
            // stops after 20,000 folders even when they hold no matching file.
            while (stack.Count > 0 && n < max && dirs++ < 20000)
            {
                string dir = stack.Pop();
                string[] files = null, subs = null;
                try { files = Directory.GetFiles(dir, pattern); } catch { }
                try { subs = Directory.GetDirectories(dir); } catch { }
                if (files != null) foreach (string f in files) { if (n++ >= max) yield break; yield return f; }
                if (subs != null)
                    foreach (string s in subs)
                    {
                        try { if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                        stack.Push(s);
                    }
            }
        }

        private IEnumerable<string> WalkImpactCandidates(CancellationToken ct)
        {
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            }.Where(Directory.Exists);
            foreach (string root in roots)
            {
                var vol = DetectVolume(root);
                if (vol.VolumeGuid == null) continue;
                var stack = new Stack<string>();
                stack.Push(root);
                int n = 0;
                while (stack.Count > 0 && n < 30000)
                {
                    ct.ThrowIfCancellationRequested();
                    string cur = stack.Pop();
                    foreach (var e in Win32Native.EnumerateDirectoryFast(cur, vol.IsNtfsOrRefs, vol.IsRefs))
                    {
                        if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                        string full = Path.Combine(cur, e.Name);
                        if (e.IsDirectory) { if (!GrepSkipDirs.Contains(e.Name)) stack.Push(full); continue; }
                        if (e.IsCloudOnly || e.SizeBytes > 1024 * 1024) continue;
                        if (ImpactExts.Contains(Path.GetExtension(e.Name).TrimStart('.')) || ImpactNames.Contains(e.Name)) { n++; yield return full; }
                    }
                }
            }
        }

        private static IEnumerable<string> EnumerateShallow(string root, string fileName, int depth)
        {
            var q = new Queue<(string Dir, int D)>();
            q.Enqueue((root, 0));
            while (q.Count > 0)
            {
                var (dir, d) = q.Dequeue();
                string f = Path.Combine(dir, fileName);
                if (File.Exists(f)) yield return f;
                if (d >= depth) continue;
                string[] subs;
                try { subs = Directory.GetDirectories(dir); } catch { continue; }
                foreach (string s in subs)
                {
                    try { if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0 && !Win32Native.IsAllowedWalkReparseTag(Win32Native.GetReparseTag(s))) continue; } catch { continue; }
                    if (!GrepSkipDirs.Contains(Path.GetFileName(s)) || Path.GetFileName(s).IndexOf("venv", StringComparison.OrdinalIgnoreCase) >= 0)
                        q.Enqueue((s, d + 1));
                }
            }
        }

        public object ReadTextPreview(string rawPath, int maxBytes = 8192, PrivacyRedactor redactor = null)
        {
            if (!_guard.TryCanonicalize(rawPath, mustExist: true, out string canon, out _, out _, out string err))
                throw new ArgumentException(err);
            if (!File.Exists(Win32Native.ToLongPath(canon)))   // F2
                throw new FileNotFoundException("ファイルが見つかりません。");

            if (_guard.IsPrivatePath(canon))
                throw new UnauthorizedAccessException($"非公開対象 ({redactor?.Mask(canon) ?? "#P1"}) のためプレビューできません。");
            if (LocalContentIndexService.IsSecretFilename(canon))
                throw new UnauthorizedAccessException("機密ファイル名パターンに該当するためプレビューをブロックしました。");
            if (Win32Native.IsLiveCloudOnly(canon))
                throw new InvalidOperationException("クラウド専用ファイルのため、自動ダウンロードを防ぐ目的でプレビューを中止しました。");
            if (IsHardlinkOfPrivatePath(canon))
                throw new UnauthorizedAccessException("非公開対象 (privatePaths) 内のファイルとハードリンクで共有されているためプレビューできません。");

            int cap = Math.Max(256, Math.Min(MaxPreviewBytes, maxBytes));
            byte[] raw;
            long totalSize;
            using (var fs = new FileStream(Win32Native.ToLongPath(canon), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                totalSize = fs.Length;
                int toRead = (int)Math.Min(totalSize, cap);
                raw = new byte[toRead];
                int off = 0;
                while (off < toRead)
                {
                    int r = fs.Read(raw, off, toRead - off);
                    if (r <= 0) break;
                    off += r;
                }
                if (off < toRead) Array.Resize(ref raw, off);
            }

            bool bytesTruncated = totalSize > raw.Length;
            string decoded = DecodePreviewText(raw, bytesTruncated, canon.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase), out string encodingName, out int bytesUsed);

            // Second-layer content secret scanner (v10)
            if (SecretContentScanner.ContainsSecret(decoded))
                throw new UnauthorizedAccessException("ファイル内に秘密鍵・API キー・パスワードらしき文字列を検出したため、プレビューをブロックしました。");

            // Cap at <= 120 lines in addition to 8 KB byte cap (v10 §4)
            string[] lines = decoded.Replace("\r\n", "\n").Split('\n');
            bool lineTruncated = lines.Length > 120;
            if (lineTruncated)
                decoded = string.Join("\n", lines.Take(120));

            return new
            {
                path = TextFolding.EscapeBidi(canon),
                size_bytes = totalSize,
                bytes_read = bytesUsed,
                encoding = encodingName,
                lines_shown = Math.Min(lines.Length, 120),
                truncated = bytesTruncated || lineTruncated,
                // M8: private paths written inside the file (a config pointing at C:\Private\…) are masked like
                // everywhere else before the text reaches the AI.
                content = UntrustedText.Wrap(redactor != null ? redactor.SanitizeError(decoded, _guard)
                    : _guard.RedactPrivatePathsInText(decoded, new PrivacyRedactor()), newlines: true),
            };
        }

        /// <summary>
        /// Decodes preview bytes: BOM → BOM-less UTF-16LE/BE → binary NUL check → (DXF ANSI_932) → strict UTF-8 → CP932.
        /// When the read was truncated, the cut is moved back to a character boundary for every encoding
        /// (UTF-8 continuation bytes, CP932 lead bytes, odd UTF-16 bytes and dangling high surrogates).
        /// </summary>
        internal static string DecodePreviewText(byte[] raw, bool truncated, bool isDxf, out string encodingName, out int bytesUsed)
        {
            raw = raw ?? new byte[0];
            bytesUsed = raw.Length;
            encodingName = "utf-8";
            if (raw.Length == 0) return "";

            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            {
                int len = raw.Length - 3;
                if (truncated) len = Utf8BoundaryLength(raw, 3, len);
                bytesUsed = 3 + len;
                encodingName = "utf-8-bom";
                return Encoding.UTF8.GetString(raw, 3, len);
            }
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
            {
                encodingName = "utf-16le";
                return DecodeUtf16(raw, 2, littleEndian: true, truncated, out bytesUsed);
            }
            if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
            {
                encodingName = "utf-16be";
                return DecodeUtf16(raw, 2, littleEndian: false, truncated, out bytesUsed);
            }

            var kind = ExtractWorker.DetectBomlessUtf16(raw);
            if (kind != ExtractWorker.Utf16Kind.None)
            {
                bool le = kind == ExtractWorker.Utf16Kind.LittleEndian;
                encodingName = le ? "utf-16le" : "utf-16be";
                return DecodeUtf16(raw, 0, le, truncated, out bytesUsed);
            }

            // Binary check: reject files containing NUL bytes
            int sample = Math.Min(raw.Length, 4096);
            for (int i = 0; i < sample; i++)
            {
                if (raw[i] == 0)
                    throw new InvalidOperationException("バイナリファイルのためテキストプレビューできません。");
            }

            bool forceCp932 = false;
            if (isDxf)
            {
                string head = Encoding.ASCII.GetString(raw, 0, Math.Min(raw.Length, 4096));
                forceCp932 = head.IndexOf("ANSI_932", StringComparison.OrdinalIgnoreCase) >= 0;
            }

            if (!forceCp932)
            {
                int u8Len = truncated ? Utf8BoundaryLength(raw, 0, raw.Length) : raw.Length;
                try
                {
                    string s = StrictUtf8.GetString(raw, 0, u8Len);
                    bytesUsed = u8Len;
                    encodingName = "utf-8";
                    return s;
                }
                catch (DecoderFallbackException) { }
            }

            int cpLen = truncated ? Cp932BoundaryLength(raw) : raw.Length;
            bytesUsed = cpLen;
            encodingName = "cp932";
            return Cp932.GetString(raw, 0, cpLen);
        }

        private static string DecodeUtf16(byte[] raw, int offset, bool littleEndian, bool truncated, out int bytesUsed)
        {
            int len = (raw.Length - offset) & ~1;
            if (truncated && len >= 2)
            {
                int last = offset + len - 2;
                ushort unit = littleEndian
                    ? (ushort)(raw[last] | (raw[last + 1] << 8))
                    : (ushort)((raw[last] << 8) | raw[last + 1]);
                if (unit >= 0xD800 && unit <= 0xDBFF) len -= 2; // dangling high surrogate
            }
            bytesUsed = offset + len;
            return (littleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(raw, offset, len);
        }

        /// <summary>Length (from offset) ending on a complete UTF-8 sequence.</summary>
        internal static int Utf8BoundaryLength(byte[] data, int offset, int length)
        {
            int end = offset + length;
            int i = end - 1;
            int cont = 0;
            while (i >= offset && cont < 3 && (data[i] & 0xC0) == 0x80) { i--; cont++; }
            if (i < offset) return length;
            byte lead = data[i];
            if (lead < 0x80) return length;
            int expected = (lead & 0xE0) == 0xC0 ? 2 : (lead & 0xF0) == 0xE0 ? 3 : (lead & 0xF8) == 0xF0 ? 4 : 1;
            return cont + 1 < expected ? i - offset : length;
        }

        /// <summary>Length ending on a complete CP932 character (drops a trailing lead byte without its trail byte).</summary>
        internal static int Cp932BoundaryLength(byte[] data)
        {
            int i = 0;
            while (i < data.Length)
            {
                byte b = data[i];
                bool isLead = (b >= 0x81 && b <= 0x9F) || (b >= 0xE0 && b <= 0xFC);
                if (isLead)
                {
                    if (i + 1 >= data.Length) return i;
                    i += 2;
                }
                else
                {
                    i++;
                }
            }
            return data.Length;
        }

        // ---- Hardlink privacy (live, index-independent)

        /// <summary>
        /// True when the file has more than one hard link and ANY of its links lies inside privatePaths
        /// (enumerated live with FindFirstFileNameW). Fails closed (true) if the link names can't be read.
        /// Opens only with FILE_READ_ATTRIBUTES (never reads data / never hydrates cloud placeholders).
        /// </summary>
        public bool IsHardlinkOfPrivatePath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || _guard.PrivatePaths.Count == 0) return false;
            if (_guard.IsPrivatePath(fullPath)) return true;

            uint links = GetHardLinkCount(fullPath);
            if (links == 0) return true;   // could not inspect -> fail closed
            if (links <= 1) return false;

            if (!Win32Native.TryGetVolumeGuid(fullPath, out _, out string mount)) return true;
            string mountNoSlash = mount.TrimEnd('\\');

            var sb = new StringBuilder(1024);
            uint len = (uint)sb.Capacity;
            IntPtr hFind = FindFirstFileNameW(Win32Native.ToLongPath(fullPath), 0, ref len, sb);
            if (hFind == INVALID_HANDLE_VALUE) return true;
            try
            {
                while (true)
                {
                    string linkPath = mountNoSlash + sb.ToString();
                    if (_guard.IsPrivatePath(linkPath)) return true;
                    sb.Clear();
                    sb.EnsureCapacity(1024);
                    len = (uint)sb.Capacity;
                    if (!FindNextFileNameW(hFind, ref len, sb))
                    {
                        int errCode = Marshal.GetLastWin32Error();
                        return errCode != ERROR_HANDLE_EOF; // anything other than "no more" -> fail closed
                    }
                }
            }
            finally
            {
                FindClose(hFind);
            }
        }

        private static uint GetHardLinkCount(string path)
        {
            using (var h = CreateFileW(Win32Native.ToLongPath(path), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING_DISP,
                       FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (h.IsInvalid) return 0;
                if (!GetFileInformationByHandle(h, out BY_HANDLE_FILE_INFORMATION info)) return 0;
                return info.nNumberOfLinks;
            }
        }

        // ---- Internal Helpers

        private sealed class VolumeFacts
        {
            public string VolumeGuid;
            public string MountPath;
            public string FileSystem = "";
            public bool IsNtfsOrRefs;
            public bool IsRefs;
        }

        private static VolumeFacts DetectVolume(string path)
        {
            var v = new VolumeFacts();
            if (Win32Native.TryGetVolumeGuid(path, out string vg, out string mount))
            {
                v.VolumeGuid = vg;
                v.MountPath = mount;
                v.FileSystem = Win32Native.GetFileSystemName(mount) ?? "";
                v.IsRefs = v.FileSystem.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
                v.IsNtfsOrRefs = v.IsRefs || v.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
            }
            return v;
        }

        private List<string> NormalizeRootsOrDefault(List<string> rawRoots)
        {
            var result = new List<string>();
            if (rawRoots != null && rawRoots.Count > 0)
            {
                foreach (string r in rawRoots)
                {
                    if (_guard.TryCanonicalize(r, mustExist: true, out string c, out _, out _, out string err))
                    {
                        if (Directory.Exists(c) && !_guard.IsPrivatePath(c)) result.Add(c);
                    }
                    else
                    {
                        throw new ArgumentException(err);
                    }
                }
                return result;
            }
            return _index != null ? _index.GetDefaultScanRoots() : new List<string> { _guard.UserProfile };
        }

        private Dictionary<string, RelFileEntry> CollectRelativeFilesNfc(string rootDir, CancellationToken ct, out int skippedDirs, out List<string> unreadDirs)
        {
            skippedDirs = 0;
            unreadDirs = new List<string>();   // relative, NFC; "" = the root itself
            var map = new Dictionary<string, RelFileEntry>(StringComparer.OrdinalIgnoreCase);
            string baseDir = LocalPathGuard.TrimTrailing(rootDir);
            var vol = DetectVolume(baseDir);
            var stack = new Stack<string>();
            stack.Push(baseDir);

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string cur = stack.Pop();
                var entries = Win32Native.EnumerateDirectoryFast(cur, vol.IsNtfsOrRefs, vol.IsRefs, out bool complete, out _, out _);
                if (!complete) unreadDirs.Add(TextFolding.SafeNormalize(cur.Substring(baseDir.Length).TrimStart('\\'), NormalizationForm.FormC));

                bool curIsProject = entries.Any(x => !x.IsDirectory &&
                    (ProjectMarkerNames.Contains(x.Name) || ProjectMarkerExts.Contains(Path.GetExtension(x.Name))));

                foreach (var e in entries)
                {
                    if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                    string full = Path.Combine(cur, e.Name);
                    if (_guard.IsPrivatePath(full)) continue;
                    if (!e.IsDirectory && IsHardlinkOfPrivatePath(full)) continue;   // M8
                    if (e.IsDirectory)
                    {
                        // Contextual skips: protected/system dirs, VCS internals, dependency caches, project build output
                        bool hiddenSystem = (e.Attributes & (Win32Native.FILE_ATTRIBUTE_HIDDEN | Win32Native.FILE_ATTRIBUTE_SYSTEM)) ==
                                            (Win32Native.FILE_ATTRIBUTE_HIDDEN | Win32Native.FILE_ATTRIBUTE_SYSTEM);
                        if (hiddenSystem ||
                            AlwaysSkipCompareDirs.Contains(e.Name) ||
                            (curIsProject && ProjectBuildDirs.Contains(e.Name)) ||
                            _guard.IsLevelBProtected(full, out _, blockAncestors: false))
                        {
                            skippedDirs++;
                            continue;
                        }
                        stack.Push(full);
                        continue;
                    }

                    if (OsMetadataFiles.Contains(e.Name) || e.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;

                    string rel = full.Substring(baseDir.Length).TrimStart('\\');
                    // Key strictly by NFC + ordinal ignore-case (NEVER NFKC, so ｴﾚﾍﾞｰﾀｰ.pdf != エレベーター.pdf!)
                    string nfcKey = TextFolding.SafeNormalize(rel, NormalizationForm.FormC);
                    map[nfcKey] = new RelFileEntry
                    {
                        FullPath = full,
                        RelPath = rel,
                        SizeBytes = e.SizeBytes,
                        ModifiedUtcMs = e.ModifiedUtcMs,
                        IsCloudOnly = e.IsCloudOnly,
                    };
                }
            }
            return map;
        }

        private static bool HasInternetZoneMarker(string filePath)
        {
            byte[] z = Win32SafeOps.ReadZoneIdentifier(filePath);
            if (z == null || z.Length == 0) return false;
            string s = Encoding.ASCII.GetString(z);
            return s.IndexOf("ZoneId=3", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   s.IndexOf("ZoneId=4", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsLiveDirectoryEmpty(string dirPath)
        {
            try { return !Directory.EnumerateFileSystemEntries(Win32Native.ToLongPath(dirPath)).Any(); }
            catch { return false; }
        }

        internal static string ComputePartialSha256(string path, long size)
        {
            try
            {
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sha = SHA256.Create())
                {
                    if (fs.Length != size) return null;   // changed since the folder was listed: callers take a small file's hash for the whole file
                    int headLen = (int)Math.Min(65536, size);
                    byte[] head = new byte[headLen];
                    int r1 = ReadFully(fs, head);
                    if (size <= 131072)
                    {
                        byte[] rest = new byte[Math.Max(0, (int)size - r1)];
                        int r2 = ReadFully(fs, rest);
                        sha.TransformBlock(head, 0, r1, null, 0);
                        sha.TransformFinalBlock(rest, 0, r2);
                    }
                    else
                    {
                        byte[] tail = new byte[65536];
                        fs.Seek(-65536, SeekOrigin.End);
                        int r2 = ReadFully(fs, tail);
                        sha.TransformBlock(head, 0, r1, null, 0);
                        sha.TransformFinalBlock(tail, 0, r2);
                    }
                    if (fs.Length != size) return null;
                    return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                }
            }
            catch { return null; }
        }

        internal static string ComputeFullSha256(string path)
        {
            try
            {
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sha = SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
            catch { return null; }
        }

        private static void AddLong(Dictionary<string, long> dict, string key, long delta)
        {
            dict[key] = dict.TryGetValue(key, out long cur) ? cur + delta : delta;
        }

        // ---- P/Invoke (local to this file)

        private const uint FILE_READ_ATTRIBUTES = 0x0080;
        private const uint FILE_SHARE_ALL = 0x00000007;
        private const uint OPEN_EXISTING_DISP = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        private const int ERROR_HANDLE_EOF = 38;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileNameW(string lpFileName, uint dwFlags, ref uint stringLength, StringBuilder linkName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileNameW(IntPtr hFindStream, ref uint stringLength, StringBuilder linkName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr hFindFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName, out ulong lpFreeBytesAvailable, out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);

        private sealed class DupFileInfo
        {
            public string FullPath;
            public string VolumeGuid;
            public string MountPath;
            public string FileIdKey;
            public long SizeBytes;
            public long ModifiedUtcMs;
        }

        private sealed class DupGroup
        {
            public string Sha256;
            public long SizeBytes;
            public long ReclaimableBytes;
            public string RecommendedKeep;
            public List<string> Duplicates;
        }

        private sealed class RelFileEntry
        {
            public string FullPath;
            public string RelPath;
            public long SizeBytes;
            public long ModifiedUtcMs;
            public bool IsCloudOnly;
        }
    }
}
