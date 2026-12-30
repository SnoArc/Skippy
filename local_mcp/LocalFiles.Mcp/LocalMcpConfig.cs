using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Configuration for LocalFiles.Mcp stored at %LocalAppData%\LocalFilesMcp\local_mcp_config.json.
    /// Only for this server.
    /// </summary>
    public sealed class LocalMcpConfig
    {
        /// <summary>Another folder than %LocalAppData%\LocalFilesMcp (--data-root): tests must not see the user's own rules and history.</summary>
        internal static string DataRootOverride;

        public static string DefaultDataRoot => DataRootOverride ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalFilesMcp");

        public static string DefaultConfigPath => Path.Combine(DefaultDataRoot, "local_mcp_config.json");
        public static string DefaultIndexDbPath => Path.Combine(DefaultDataRoot, "local_index.db");
        public static string DefaultContentDbPath => Path.Combine(DefaultDataRoot, "local_content.db");
        public static string DefaultAuditLogPath => Path.Combine(DefaultDataRoot, "local_audit.jsonl");

        /// <summary>Maximum number of items allowed in a single copy/move/recycle plan.</summary>
        [JsonPropertyName("maxFilesPerOp")]
        public int MaxFilesPerOp { get; set; } = 5000;

        /// <summary>Maximum total bytes allowed in a single copy or cross-drive move plan (default 20 GB).</summary>
        [JsonPropertyName("maxBytesPerOp")]
        public long MaxBytesPerOp { get; set; } = 20L * 1024 * 1024 * 1024;

        /// <summary>In-memory snapshot and plan expiry in minutes.</summary>
        [JsonPropertyName("planTtlMinutes")]
        public int PlanTtlMinutes { get; set; } = 30;

        /// <summary>Skip automatic startup scan if a full scan completed within this many minutes.</summary>
        [JsonPropertyName("skipRescanWithinMinutes")]
        public int SkipRescanWithinMinutes { get; set; } = 10;

        /// <summary>Additional user-specified paths protected bidirectionally (Level B).</summary>
        [JsonPropertyName("protectedPaths")]
        public List<string> ProtectedPaths { get; set; } = new List<string>();

        /// <summary>
        /// Paths whose filenames, counts, snippets, and errors must NEVER be sent to cloud LLMs.
        /// Replaced with stable per-snapshot placeholders (#P1, #P2) in all LLM-visible responses.
        /// </summary>
        [JsonPropertyName("privatePaths")]
        public List<string> PrivatePaths { get; set; } = new List<string>();

        /// <summary>Optional extra roots to index/watch beyond default fixed drives / user roots.</summary>
        [JsonPropertyName("extraIndexRoots")]
        public List<string> ExtraIndexRoots { get; set; } = new List<string>();

        /// <summary>Configurable leading prefixes stripped before alpha grouping (e.g. (仮称)).</summary>
        [JsonPropertyName("alphaStripPrefixes")]
        public List<string> AlphaStripPrefixes { get; set; } = new List<string>
        {
            "(仮称)", "（仮称）", "(仮称）", "（仮称)"
        };

        /// <summary>
        /// Ensures the data directory exists and restricts its NTFS ACL to the current user only
        /// (plus SYSTEM/Administrators if inherited rules require it; removes Users/Everyone).
        /// </summary>
        public static void EnsurePrivateDataDir(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath)) return;
            Directory.CreateDirectory(dirPath);
            try
            {
                var info = new DirectoryInfo(dirPath);
                var acl = info.GetAccessControl();
                var currentUser = WindowsIdentity.GetCurrent().User;
                if (currentUser != null)
                {
                    acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
                    foreach (FileSystemAccessRule r in rules)
                    {
                        acl.RemoveAccessRule(r);
                    }
                    acl.AddAccessRule(new FileSystemAccessRule(
                        currentUser,
                        FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                    acl.AddAccessRule(new FileSystemAccessRule(
                        new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                        FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                    info.SetAccessControl(acl);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[LocalFiles.Mcp] Warning: could not tighten ACL on {dirPath}: {ex.Message}");
            }
        }

        /// <summary>
        /// Non-null when local_mcp_config.json exists but could not be read/parsed (even after the
        /// tolerant backslash repair). FAIL CLOSED: the server must refuse to serve LLM-facing tools
        /// while this is set (privatePaths could not be honoured), and Skippy should display it.
        /// </summary>
        [JsonIgnore]
        public string LoadError { get; private set; }

        /// <summary>True when the config file was missing (defaults) or parsed successfully.</summary>
        [JsonIgnore]
        public bool IsValid => LoadError == null;

        /// <summary>
        /// True when the file contained invalid JSON escapes (e.g. single backslashes in Windows
        /// paths) and was parsed only after escaping the lone backslashes in memory.
        /// </summary>
        [JsonIgnore]
        public bool WasRepaired { get; private set; }

        /// <summary>Human-readable note describing the repair (null when no repair happened).</summary>
        [JsonIgnore]
        public string RepairNote { get; private set; }

        /// <summary>The config file path that was loaded (or attempted).</summary>
        [JsonIgnore]
        public string SourcePath { get; private set; }

        private static readonly JsonSerializerOptions LoadOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        /// <summary>
        /// Loads the config. NEVER silently falls back to empty privatePaths: on any read/parse
        /// error the returned instance has <see cref="LoadError"/> set (IsValid == false) and the
        /// caller must fail closed. Windows paths written with single backslashes are repaired in
        /// memory first (WasRepaired == true, RepairNote set).
        /// </summary>
        public static LocalMcpConfig Load(string path = null)
        {
            string target = string.IsNullOrWhiteSpace(path) ? DefaultConfigPath : path;
            if (!File.Exists(target)) return new LocalMcpConfig { SourcePath = target };

            string json;
            try
            {
                json = File.ReadAllText(target);
            }
            catch (Exception ex)
            {
                return Failed(target, $"設定ファイルを読み込めません ({target}): {ex.Message}");
            }

            LocalMcpConfig cfg = null;
            string strictError = null;
            try
            {
                cfg = JsonSerializer.Deserialize<LocalMcpConfig>(json, LoadOptions) ?? new LocalMcpConfig();
                // A "successful" parse can still be wrong: "C:\temp" parses as C:<TAB>emp.
                if (FindControlCharInPathLists(cfg) != null)
                {
                    strictError = "パスに制御文字が含まれています（\\\\ ではなく \\ 1 つで書かれた可能性があります）。";
                    cfg = null;
                }
            }
            catch (Exception ex)
            {
                strictError = ex.Message;
                cfg = null;
            }

            bool repaired = false;
            string repairNote = null;
            if (cfg == null)
            {
                string fixedJson = RepairLoneBackslashes(json, out int fixes);
                if (fixes > 0)
                {
                    try
                    {
                        var r = JsonSerializer.Deserialize<LocalMcpConfig>(fixedJson, LoadOptions) ?? new LocalMcpConfig();
                        if (FindControlCharInPathLists(r) == null)
                        {
                            cfg = r;
                            repaired = true;
                            repairNote = $"local_mcp_config.json の単一バックスラッシュ {fixes} 箇所を自動補正して読み込みました（ファイル内の \\ を \\\\ に修正してください）。";
                        }
                    }
                    catch { }
                }
            }

            if (cfg == null)
                return Failed(target, $"設定ファイル ({target}) の JSON が不正です: {strictError}");

            cfg.SourcePath = target;
            cfg.WasRepaired = repaired;
            cfg.RepairNote = repairNote;
            if (cfg.MaxFilesPerOp < 1) cfg.MaxFilesPerOp = 5000;
            if (cfg.MaxBytesPerOp < 1) cfg.MaxBytesPerOp = 20L * 1024 * 1024 * 1024;
            if (cfg.PlanTtlMinutes < 1) cfg.PlanTtlMinutes = 30;
            if (cfg.SkipRescanWithinMinutes < 0) cfg.SkipRescanWithinMinutes = 10;
            cfg.ProtectedPaths = cfg.ProtectedPaths ?? new List<string>();
            cfg.PrivatePaths = cfg.PrivatePaths ?? new List<string>();
            cfg.ExtraIndexRoots = cfg.ExtraIndexRoots ?? new List<string>();
            cfg.AlphaStripPrefixes = cfg.AlphaStripPrefixes ?? new List<string>();
            if (repaired)
                Console.Error.WriteLine($"[LocalFiles.Mcp] {repairNote}");
            return cfg;
        }

        /// <summary>Creates a fail-closed (invalid) config carrying the given error. For tests/tools.</summary>
        public static LocalMcpConfig CreateInvalid(string error) =>
            new LocalMcpConfig { LoadError = string.IsNullOrWhiteSpace(error) ? "設定が不正です。" : error };

        private static LocalMcpConfig Failed(string target, string error)
        {
            Console.Error.WriteLine($"[LocalFiles.Mcp] CONFIG ERROR (fail-closed, LLM tools must be refused): {error}");
            return new LocalMcpConfig { SourcePath = target, LoadError = error };
        }

        private static string FindControlCharInPathLists(LocalMcpConfig cfg)
        {
            foreach (var list in new[] { cfg.PrivatePaths, cfg.ProtectedPaths, cfg.ExtraIndexRoots })
            {
                if (list == null) continue;
                foreach (string s in list)
                {
                    if (s == null) continue;
                    foreach (char c in s)
                        if (c < 0x20 || c == 0x7F) return s;
                }
            }
            return null;
        }

        /// <summary>
        /// Inside JSON string literals, doubles every backslash that is not already an escaped
        /// backslash pair, an escaped quote, an escaped slash, or a \uXXXX escape. Windows paths
        /// written with single backslashes ("C:\Users\new") therefore keep their separators
        /// (\n / \t are NOT turned into control characters).
        /// </summary>
        internal static string RepairLoneBackslashes(string json, out int fixes)
        {
            fixes = 0;
            if (string.IsNullOrEmpty(json)) return json;
            const char BS = (char)0x5C;
            const char DQ = (char)0x22;
            var sb = new System.Text.StringBuilder(json.Length + 16);
            bool inString = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (!inString)
                {
                    if (c == DQ) inString = true;
                    sb.Append(c);
                    continue;
                }
                if (c == DQ)
                {
                    inString = false;
                    sb.Append(c);
                    continue;
                }
                if (c != BS)
                {
                    sb.Append(c);
                    continue;
                }

                char next = i + 1 < json.Length ? json[i + 1] : (char)0;
                if (next == BS || next == DQ || next == '/')
                {
                    sb.Append(c).Append(next);
                    i++;
                    continue;
                }
                if (next == 'u' && i + 5 < json.Length &&
                    IsHex(json[i + 2]) && IsHex(json[i + 3]) && IsHex(json[i + 4]) && IsHex(json[i + 5]))
                {
                    sb.Append(json, i, 6);
                    i += 5;
                    continue;
                }
                sb.Append(BS).Append(BS);
                fixes++;
            }
            return sb.ToString();
        }

        private static bool IsHex(char c) =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    }
}
