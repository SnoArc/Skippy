using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LocalFiles.Mcp
{
    public sealed class LocalMcpServerOptions
    {
        public string ConfigPath { get; set; }
        public string IndexDbPath { get; set; }
        public string ContentDbPath { get; set; }
        public string AuditLogPath { get; set; }
        public string ConfirmSecret { get; set; }
        public bool UiConfirmOnly { get; set; }
        public bool DisableAutoScan { get; set; }
        public bool DisableWatchers { get; set; }
        public bool ForceInProcessExtractor { get; set; }

        /// <summary>
        /// Extra Level B protected folders from the command line (<c>--protect-path</c>, repeatable).
        /// Appended to the config's <c>protectedPaths</c> before the path guard is constructed.
        /// </summary>
        public List<string> ExtraProtectedPaths { get; set; } = new List<string>();

        /// <summary>
        /// When true, <c>undo_operation</c> always requires a valid confirm token (the exe sets this).
        /// A token is also always required when <see cref="ConfirmSecret"/> or <see cref="UiConfirmOnly"/> is set.
        /// </summary>
        public bool RequireUndoConfirmToken { get; set; }
    }

    /// <summary>
    /// JSON-RPC 2.0 MCP server (2024-11-05) dedicated to local PC files.
    /// Refuses UNC shares, mapped network drives,
    /// and never opens any NAS database.
    /// </summary>
    public sealed class LocalMcpServer : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        /// <summary>Heartbeat interval for long-running refresh tools (Skippy's silence watchdog is 180 s).</summary>
        internal static int RefreshHeartbeatIntervalMs = 2000;

        private readonly LocalMcpServerOptions _options;
        private readonly bool _uiConfirmOnly;
        private readonly bool _requireUndoToken;
        private readonly string _confirmSecret;
        private readonly byte[] _undoKey;
        private readonly CancellationTokenSource _bgCts = new CancellationTokenSource();

        // Heavy components are built on a background task so `initialize` / `tools/list` / `ping`
        // are answered promptly even if the index DB's schema init has to wait for a lock.
        private readonly Task _initTask;
        private LocalMcpConfig _config;
        private LocalPathGuard _guard;
        private LocalIndexService _index;
        private LocalOperationPlanner _planner;
        private LocalOperationExecutor _executor;
        private LocalContentIndexService _content;
        private LocalAnalysisService _analysis;
        private TagStore _tags;
        private LocalReferenceUpdater _refUpdater;
        private PipelineEngine _pipelines;   // pipeline guide v3, Phase 1
        private string _configError;

        // One redactor per server process so #P1 means the same file across search_local, list_folder,
        // plans and errors for the whole session. PrivacyRedactor itself is not thread-safe, so every use
        // may be used by several calls at once.
        private readonly PrivacyRedactor _redactor = new PrivacyRedactor();
        private readonly object _quickLock = new object();   // quick read tools, one at a time
        // A7: a long check must not hold up list_folder and the other quick tools. Long tools wait for each other, not for these.
        private readonly SemaphoreSlim _longGate = new SemaphoreSlim(1, 1), _contentGate = new SemaphoreSlim(1, 1);
        // Running a plan, Undo and rewriting references change files, the log and the backups: one after the other.
        private readonly SemaphoreSlim _changeGate = new SemaphoreSlim(1, 1);

        private async Task<object> OneChangeAtATime(Func<object> change, CancellationToken ct)
        {
            await _changeGate.WaitAsync(ct).ConfigureAwait(false);
            try { return change(); }
            finally { _changeGate.Release(); }
        }

        private static readonly HashSet<string> LongTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "plan_local_results", "plan_move", "plan_copy", "plan_organize", "plan_rename", "plan_recycle", "plan_archive", "plan_extract",
            "plan_rule", "plan_pipeline_output", "suggest_sorting", "get_dashboard", "analyze_disk_usage", "find_duplicates",
            "find_orphan_scripts", "find_versions", "grep_local_files", "find_cleanup_candidates", "compare_folders",
            "search_local_content", "read_for_names", "plan_photos", "find_similar_photos",
        };

        public Action<string> SendNotification { get; set; }
        internal LocalIndexService IndexService { get { EnsureReady(); return _index; } }
        internal LocalPathGuard Guard { get { EnsureReady(); return _guard; } }
        internal LocalOperationPlanner Planner { get { EnsureReady(); return _planner; } }
        internal LocalOperationExecutor Executor { get { EnsureReady(); return _executor; } }
        internal LocalContentIndexService ContentIndex { get { EnsureReady(); return _content; } }
        internal LocalMcpConfig Config { get { EnsureReady(); return _config; } }
        /// <summary>Non-null when local_mcp_config.json exists but could not be read (privacy settings unknown).</summary>
        internal string ConfigError { get { EnsureReady(); return _configError; } }
        internal Task InitializationTask => _initTask;

        public LocalMcpServer(LocalMcpServerOptions options = null)
        {
            _options = options ?? new LocalMcpServerOptions();
            _uiConfirmOnly = _options.UiConfirmOnly;
            _confirmSecret = string.IsNullOrEmpty(_options.ConfirmSecret) ? null : _options.ConfirmSecret;
            _requireUndoToken = _options.RequireUndoConfirmToken || _options.UiConfirmOnly || _confirmSecret != null;
            if (_confirmSecret != null)
            {
                _undoKey = System.Text.Encoding.UTF8.GetBytes(_confirmSecret);
            }
            else
            {
                _undoKey = new byte[32];
                using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(_undoKey);
            }

            _initTask = Task.Run(() => InitializeComponents(_options));
        }

        private void InitializeComponents(LocalMcpServerOptions options)
        {
            _config = LocalMcpConfig.Load(options.ConfigPath);
            _configError = _config.IsValid ? null : _config.LoadError;

            if (options.ExtraProtectedPaths != null)
            {
                _config.ProtectedPaths = _config.ProtectedPaths ?? new List<string>();
                foreach (string p in options.ExtraProtectedPaths)
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    if (!_config.ProtectedPaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                        _config.ProtectedPaths.Add(p);
                }
            }

            _guard = new LocalPathGuard(_config);
            // C5: a malformed privatePaths entry must close the server like a bad config file (fail closed).
            _configError = _configError ?? _guard.PrivacyConfigError;
            _index = new LocalIndexService(options.IndexDbPath ?? LocalMcpConfig.DefaultIndexDbPath, _config, _guard);
            _planner = new LocalOperationPlanner(_config, _guard, _index, options.ConfirmSecret);
            _content = new LocalContentIndexService(
                options.ContentDbPath ?? LocalMcpConfig.DefaultContentDbPath,
                _config, _guard, _index,
                forceInProcessExtractor: options.ForceInProcessExtractor);
            _executor = new LocalOperationExecutor(_config, _guard, _index, options.AuditLogPath ?? LocalMcpConfig.DefaultAuditLogPath, _content);
            _analysis = new LocalAnalysisService(_config, _guard, _index);
            try { _tags = new TagStore(); } catch (Exception ex) { Console.Error.WriteLine("[LocalFiles.Mcp] Tag store unavailable: " + ex.Message); }
            _refUpdater = new LocalReferenceUpdater(_guard, _analysis, _executor);
            _pipelines = new PipelineEngine(_guard, _index, _analysis,
                new PipelineCheckpointStore(Path.Combine(LocalMcpConfig.DefaultDataRoot, "pipelines"), _guard.PrivatePaths),
                new PipelinePresetStore(),
                new SandboxedExtractClient(forceInProcess: options.ForceInProcessExtractor),
                ownsExtractor: true,
                content: _content);
            OrganizationProfile.LoadOrCreate(); // writes the default profile on first run so Skippy can show it

            // --no-auto-scan: the host app decides when to scan (app start / ↻ button only).
            _index.ManualRefreshOnly = options.DisableAutoScan;
            _content.ManualRefreshOnly = options.DisableAutoScan;

            // Never index (and so never expose) anything while the privacy settings are unknown.
            if (_configError == null && !options.DisableAutoScan && !_index.ShouldSkipAutomaticScan())
            {
                _ = _index.ScanRootsAsync(null, _bgCts.Token);
            }
            if (_configError == null && !options.DisableWatchers)
            {
                _index.StartWatchers();
            }
        }

        private void EnsureReady()
        {
            // Surfaces the original init exception (e.g. DB open failure) to the caller.
            _initTask.GetAwaiter().GetResult();
        }

        private string ConfigErrorMessage() =>
            "設定ファイル (local_mcp_config.json) を読み込めないため、非公開フォルダ (privatePaths) の設定が不明です。" +
            "プライバシー保護のため「このPC」のツールを停止しています。設定ファイルの JSON（例: パスの \\ は \\\\ と書く）を修正してからアプリを再起動してください。" +
            " / The LocalFiles.Mcp config file could not be read, so private folders are unknown; local tools are disabled until it is fixed.";

        public async Task<string> HandleLineAsync(string jsonLine, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(jsonLine)) return null;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(jsonLine);
            }
            catch (Exception ex)
            {
                return BuildErrorResponse(null, -32700, "Parse error: " + ex.Message);
            }

            using (doc)
            {
                var root = doc.RootElement;
                object id = ExtractId(root);
                bool hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null && idEl.ValueKind != JsonValueKind.Undefined;

                if (!root.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
                    return hasId ? BuildErrorResponse(id, -32600, "Invalid Request: missing method") : null;

                string method = methodEl.GetString();
                root.TryGetProperty("params", out var paramsEl);

                try
                {
                    switch (method)
                    {
                        case "initialize":
                            return BuildResultResponse(id, new
                            {
                                protocolVersion = "2024-11-05",
                                capabilities = new { tools = new { listChanged = false } },
                                // the language and build in use, so Skippy can spot an outdated server.
                                serverInfo = new { name = "LocalFiles.Mcp", version = "2.0.0", lang = L.English ? "en" : "ja", build = BuildStamp() },
                            });

                        case "notifications/initialized":
                        case "notifications/cancelled":
                        case "notifications/cancel":
                            return null;

                        case "ping":
                            return BuildResultResponse(id, new { });

                        case "tools/list":
                            return BuildResultResponse(id, new { tools = BuildToolDefinitions() });

                        case "tools/call":
                            if (paramsEl.ValueKind != JsonValueKind.Object ||
                                !paramsEl.TryGetProperty("name", out var nameEl) ||
                                nameEl.ValueKind != JsonValueKind.String)
                                return BuildErrorResponse(id, -32602, "tools/call missing tool name");

                            string toolName = nameEl.GetString();
                            paramsEl.TryGetProperty("arguments", out var argsEl);
                            try
                            {
                                await _initTask.ConfigureAwait(false);
                            }
                            catch (Exception initEx)
                            {
                                return BuildResultResponse(id, MakeToolError("LocalFiles.Mcp の初期化に失敗しました: " + initEx.Message));
                            }
                            var outcome = await DispatchToolAsync(id, toolName, argsEl, ct).ConfigureAwait(false);
                            return BuildResultResponse(id, outcome);

                        default:
                            return hasId ? BuildErrorResponse(id, -32601, $"Method not found: {method}") : null;
                    }
                }
                catch (OperationCanceledException)
                {
                    return hasId ? BuildResultResponse(id, MakeToolError("操作はユーザーにより中止されました。")) : null;
                }
                catch (Exception ex)
                {
                    return hasId ? BuildResultResponse(id, MakeToolError(SanitizeShared(ex.Message))) : null;
                }
            }
        }

        private async Task<object> DispatchToolAsync(object rpcId, string name, JsonElement args, CancellationToken ct)
        {
            // H4: never serve LLM-facing tools while the privacy settings could not be read.
            // get_local_index_status (counts only, reports config_error) and the UI-only, token-verified
            // undo_operation stay available.
            if (_configError != null && name != "get_local_index_status" && name != "undo_operation")
                return MakeToolError(ConfigErrorMessage());

            try
            {
                object payload;
                switch (name)
                {
                    // Long-running / UI-only tools: never hold the shared redactor lock for their whole duration.
                    case "get_local_index_status":
                        payload = ToolGetLocalIndexStatus();
                        break;
                    case "refresh_local_index":
                        payload = await RunWithHeartbeatAsync(rpcId, "refresh_local_index",
                            () => ToolRefreshLocalIndexAsync(args, ct), includeIndexStatus: true, ct).ConfigureAwait(false);
                        break;
                    case "refresh_content_index":
                        payload = await RunWithHeartbeatAsync(rpcId, "refresh_content_index",
                            () => ToolRefreshContentIndexAsync(args, ct), includeIndexStatus: false, ct).ConfigureAwait(false);
                        break;
                    case "execute_plan":
                        payload = await OneChangeAtATime(() => ToolExecutePlan(rpcId, args, ct), ct).ConfigureAwait(false);
                        break;
                    case "undo_operation":
                        payload = await OneChangeAtATime(() => ToolUndoOperation(rpcId, args, ct), ct).ConfigureAwait(false);
                        break;
                    case "update_references":
                        payload = await RunWithHeartbeatAsync(rpcId, "update_references",
                            () => Task.Run(() => OneChangeAtATime(() => ToolUpdateReferences(args, ct), ct)), includeIndexStatus: false, ct).ConfigureAwait(false);
                        break;
                    case "save_pipeline":
                        // UI-only (not in tools/list); Skippy's confirm secret proves a user click.
                        if (string.IsNullOrEmpty(_confirmSecret) || !FixedTimeEquals(GetString(args, "confirm_token") ?? "", _confirmSecret))
                            throw new UnauthorizedAccessException(L.T("パイプラインの保存は画面のボタンからのみできます。"));
                        payload = _pipelines.SaveFromRun(GetString(args, "run_id"), GetString(args, "name"));
                        break;
                    case "run_pipeline":
                        // Long read-only scan: not under the shared redactor lock; progress keeps Skippy's watchdog happy.
                        // content_blind is set by Skippy for cloud models (never trusted as false from the model there).
                        payload = _pipelines.Handle(args, GetBool(args, "content_blind", false),
                            (phase, done, total) => EmitProgressShared(rpcId, new LocalOperationProgress { Phase = phase, Done = done, Total = total }), ct);
                        break;

                    default:
                        if (LongTools.Contains(name))
                        {
                            payload = await RunLongToolAsync(rpcId, name, report => DispatchRedactedTool(name, args, _redactor, ct, report), ct).ConfigureAwait(false);
                            break;
                        }
                        lock (_quickLock)
                        {
                            try
                            {
                                payload = DispatchRedactedTool(name, args, _redactor, ct);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                return MakeToolError(_redactor.SanitizeError(ex.Message, _guard));
                            }
                        }
                        if (payload == null)
                            return MakeToolError($"未知のローカルツールです: {name}");
                        break;
                }

                string json = JsonSerializer.Serialize(payload, JsonOpts);
                return new
                {
                    content = new object[] { new { type = "text", text = json } },
                    isError = false,
                };
            }
            catch (OperationCanceledException)
            {
                return MakeToolError("操作はユーザーにより中止されました。");
            }
            catch (Exception ex)
            {
                return MakeToolError(SanitizeShared(ex.Message));
            }
        }

        /// <summary>
        /// Read / plan tools. Quick ones run under <see cref="_quickLock"/>, <see cref="LongTools"/> through RunLongToolAsync.
        /// Returns null for an unknown tool name.
        /// </summary>
        private object DispatchRedactedTool(string name, JsonElement args, PrivacyRedactor redactor, CancellationToken ct, Action<LocalOperationProgress> report = null)
        {
            switch (name)
            {
                // Phase 1 read tools
                case "search_local":
                    return ToolSearchLocal(args, redactor);
                case "list_folder":
                    return ToolListFolder(args, redactor);
                case "get_file_info":
                    return ToolGetFileInfo(args, redactor);

                // Phase 2 safe mutation planners
                case "plan_local_results":
                    return ToolPlanLocalResults(args, redactor, ct);
                case "plan_move":
                    return ToolPlanMoveOrCopy("move", args, redactor, ct);
                case "plan_organize":
                    return ToolPlanOrganize(args, redactor, ct);
                case "plan_copy":
                    return ToolPlanMoveOrCopy("copy", args, redactor, ct);
                case "plan_create_folder":
                    return ToolPlanCreateFolder(args, redactor);
                case "plan_pipeline_output":
                {
                    var pplan = _pipelines.PlanOutput(args, _planner, ct);   // pipeline guide v3 §6, tracker 1.9
                    return SerializePlan(pplan, redactor, new[] { GetString(args, "destination_dir") ?? "" });
                }
                case "plan_rename":
                    return ToolPlanRename(args, redactor, ct);
                case "plan_recycle":
                    return ToolPlanRecycle(args, redactor, report, ct);
                case "plan_archive":
                    return ToolPlanArchive(args, redactor, ct);
                case "plan_extract":
                    return ToolPlanExtract(args, redactor, ct);
                case "list_recent_operations":
                    return ToolListRecentOperations(args, redactor);

                // Phase 2 Option B local content index
                case "search_local_content":
                    return ToolSearchLocalContent(args, redactor, ct);

                // Phase 3 read-only analysis & inspection tools
                case "analyze_disk_usage":
                    return _analysis.AnalyzeDiskUsage(
                        GetString(args, "root") ?? GetString(args, "path"),
                        GetInt(args, "depth", 2),
                        GetInt(args, "top_files", 20),
                        redactor, ct);
                case "find_duplicates":
                    return _analysis.FindDuplicates(
                        GetStringList(args, "roots"),
                        GetNullableLong(args, "min_size_bytes") ?? 1024,
                        GetStringList(args, "types"),
                        GetInt(args, "limit", 50),
                        redactor, ct,
                        GetInt(args, "time_budget_sec", 25),
                        GetBool(args, "include_projects_and_apps", false));
                case "find_orphan_scripts":
                    return _analysis.FindOrphanScripts(
                        GetStringList(args, "roots"),
                        GetInt(args, "limit", 100),
                        GetBool(args, "include_script_groups", false),
                        redactor, ct);
                case "tag_files":
                    return ToolTagFiles(args);
                case "list_tags":
                    return ToolListTags();
                case "search_tags":
                    return ToolSearchTags(args, redactor);
                case "get_dashboard":
                    return ToolGetDashboard(redactor, ct);
                case "suggest_sorting":
                    return _analysis.SuggestSorting(GetStringList(args, "folders"), GetInt(args, "limit", 500), GetBool(args, "include_subfolders", false), GetBool(args, "whole_pc", false), ct);
                case "read_for_names":
                    return _analysis.ReadForNames(GetStringList(args, "paths"), GetInt(args, "max_chars", 1500), _options.ForceInProcessExtractor, ct, RecognizedTexts(args));
                case "find_similar_photos":
                    return _analysis.FindSimilarPhotos(GetStringList(args, "roots"), GetBool(args, "include_subfolders", true), GetInt(args, "limit", 100), GetInt(args, "time_budget_sec", 120), ct);
                case "plan_photos":
                    return ToolPlanPhotos(args, redactor, ct);
                case "list_rules":
                    return ToolListRules(redactor);
                case "plan_rule":
                    return ToolPlanRule(args, redactor, ct);
                case "list_operations":
                    return ToolListOperations(args, redactor);
                case "find_versions":
                    return _analysis.FindVersions(GetStringList(args, "roots"), GetInt(args, "limit", 200), redactor, ct);
                case "grep_local_files":
                    return _analysis.GrepLocalFiles(
                        GetStringList(args, "roots"),
                        GetString(args, "pattern"),
                        GetBool(args, "regex", false),
                        GetBool(args, "case_sensitive", false),
                        GetStringList(args, "types"),
                        GetInt(args, "max_hits", 100),
                        redactor, ct,
                        GetBool(args, "group_by_project", false),    // fix list 3.1
                        GetBool(args, "content_blind", false));
                case "find_cleanup_candidates":
                    return _analysis.FindCleanupCandidates(
                        GetStringList(args, "roots"),
                        GetInt(args, "old_temp_days", 30),
                        redactor, ct);
                case "compare_folders":
                    return _analysis.CompareFolders(
                        GetString(args, "folder_a"),
                        GetString(args, "folder_b"),
                        GetBool(args, "compare_hash", false),
                        redactor, ct);
                case "read_text_preview":
                    // U13: Skippy sets content_blind for cloud-model turns; the file text must not reach that model.
                    if (GetBool(args, "content_blind", false))
                        throw new InvalidOperationException(L.T("本文非送信モードのため、ファイルの中身は AI に渡せません（ユーザーは画面で開けます）。 / Content-blind mode: file contents are not sent to the AI."));
                    return _analysis.ReadTextPreview(
                        ResolvePathOrSnapshotIndex(args),
                        GetInt(args, "max_bytes", 8192),
                        redactor);

                default:
                    return null;
            }
        }

        private static List<KeyValuePair<string, string>> RecognizedTexts(JsonElement args)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("recognized", out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var o in a.EnumerateArray()) list.Add(new KeyValuePair<string, string>(GetString(o, "path"), GetString(o, "text")));
            return list;
        }

        private object ToolListOperations(JsonElement args, PrivacyRedactor redactor)
        {
            string query = GetString(args, "query");
            int limit = Math.Max(1, Math.Min(200, GetInt(args, "limit", 50)));
            bool includeLockPaths = GetBool(args, "include_lock_paths", false);
            string q = (query ?? "").Trim();
            // M4: a search for a private path must not reveal (by hits or counts) that it was ever touched.
            if (q.Length > 0 && (q.IndexOf('\\') >= 0 || q.IndexOf('/') >= 0) && IsPrivateDeep(q))
                return new { ok = true, query = q, count = 0, operations = new object[0] };
            // Memoize IsPrivateDeep across the response so History open/search never repeats Win32 handle checks
            // for the same path thousands of times.
            var privCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool IsPrivCached(string p)
            {
                if (string.IsNullOrEmpty(p)) return false;
                if (_guard.PrivatePaths.Count == 0) return false;
                if (privCache.TryGetValue(p, out bool cached)) return cached;
                bool v = IsPrivateDeep(p);
                privCache[p] = v;
                return v;
            }
            var ops = _executor.ListOperations(query, limit, IsPrivCached);   // also another name (hard link) of a private file
            bool byOpId = q.Length > 0 && ops.Any(o => string.Equals(o.Entry.OpId, q, StringComparison.OrdinalIgnoreCase));
            // M4: searching by op_id lists that operation's items (path matching gave items: []);
            // private items are never counted or shown as matches.
            bool Matches(LocalAuditItem it) => (q.Length == 0 || byOpId
                || (it.Source ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || (it.Destination ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                && (q.Length == 0 || (!IsPrivCached(it.Source) && !IsPrivCached(it.Destination)));
            return new
            {
                ok = true,
                query = q,
                count = ops.Count,
                operations = ops.Select(o =>
                {
                    var items = o.Entry.Items ?? new List<LocalAuditItem>();
                    var shown = items.Where(Matches).Take(q.Length > 0 ? 30 : 8).ToList();
                    DateTime.TryParse(o.Entry.TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ts);
                    bool undone = o.Entry.Undone || o.Entry.State == "undone";
                    bool canUndo = !undone && o.BlockedBy == null;
                    return new
                    {
                        op_id = o.Entry.OpId,
                        time = ts == default ? o.Entry.TimestampUtc : ts.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        type = o.Entry.OperationType,
                        state = undone ? "undone" : o.Entry.State,
                        item_count = items.Count,
                        total_bytes = items.Sum(it => it.SizeBytes),
                        matches = q.Length > 0 ? items.Count(Matches) : items.Count,
                        // in_progress = stopped by a crash: Undo puts back what was done (H8).
                        can_undo = canUndo,
                        // Only for the history window's operation lock (never advertised to the AI; Skippy strips it too).
                        // Only undoable operations can ever acquire a lock from History, so skip undone/blocked ops.
                        lock_paths = includeLockPaths && canUndo
                            ? items.SelectMany(it => new[] { it.Source, it.Destination })
                                .Where(x => !string.IsNullOrEmpty(x))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .Where(x => !IsPrivCached(x))   // M4: links / hardlinks too
                                .Take(500).ToList()
                            : null,
                        undo_blocked_by = o.BlockedBy,
                        items = shown.Select(it => new
                        {
                            source = SafeMaskPath(it.Source, redactor),
                            destination = SafeMaskPath(it.Destination, redactor),
                            dir = it.IsDirectory,
                        }).ToList(),
                    };
                }).ToList(),
            };
        }

        private string SanitizeShared(string message) => _redactor.SanitizeError(message, _guard);

        /// <summary>
        /// A7: a tool that can take minutes. Runs outside the quick tools' lock, one long tool at a time (text search has its own
        /// turn), and sends a sign of life every few seconds, also while it waits, so Skippy's time limit counts silence only.
        /// </summary>
        private async Task<object> RunLongToolAsync(object rpcId, string name, Func<Action<LocalOperationProgress>, object> work, CancellationToken ct)
        {
            var gate = name == "search_local_content" ? _contentGate : _longGate;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long lastFrame = 0;
            void Report(LocalOperationProgress p)
            {
                Interlocked.Exchange(ref lastFrame, sw.ElapsedMilliseconds);
                EmitProgressShared(rpcId, p);
            }
            Task<object> task = Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try { ct.ThrowIfCancellationRequested(); return work(Report); }
                finally { gate.Release(); }
            });
            while (await Task.WhenAny(task, Task.Delay(RefreshHeartbeatIntervalMs)).ConfigureAwait(false) != task)
                if (sw.ElapsedMilliseconds - Interlocked.Read(ref lastFrame) >= RefreshHeartbeatIntervalMs)
                    EmitHeartbeat(rpcId, name, sw.ElapsedMilliseconds, includeIndexStatus: false);
            return await task.ConfigureAwait(false);
        }

        /// <summary>
        /// H9: runs a long refresh while emitting a notifications/progress heartbeat (with this call's
        /// rpc id) every <see cref="RefreshHeartbeatIntervalMs"/>, so Skippy's 180 s silence watchdog never fires.
        /// </summary>
        private async Task<object> RunWithHeartbeatAsync(object rpcId, string phase, Func<Task<object>> work, bool includeIndexStatus, CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            EmitHeartbeat(rpcId, phase, sw.ElapsedMilliseconds, includeIndexStatus: false);
            Task<object> task = work();
            while (true)
            {
                Task done = await Task.WhenAny(task, Task.Delay(RefreshHeartbeatIntervalMs)).ConfigureAwait(false);
                if (done == task) break;
                EmitHeartbeat(rpcId, phase, sw.ElapsedMilliseconds, includeIndexStatus);
            }
            return await task.ConfigureAwait(false);
        }

        private void EmitHeartbeat(object rpcId, string phase, long elapsedMs, bool includeIndexStatus)
        {
            if (SendNotification == null || rpcId == null) return;
            try
            {
                long scanned = 0;
                double progress = 0;
                if (includeIndexStatus)
                {
                    // ScannedSoFar / IndexingProgress are in-memory; GetStatus also runs one cheap COUNT query.
                    try
                    {
                        var st = _index.GetStatus();
                        scanned = st.ScannedSoFar;
                        progress = st.IndexingProgress;
                    }
                    catch { }
                }
                string note = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    method = "notifications/progress",
                    @params = new
                    {
                        rpc_id = rpcId,
                        phase,
                        heartbeat = true,
                        elapsed_ms = elapsedMs,
                        current = scanned,
                        done = scanned,
                        indexing_progress = progress,
                    },
                }, JsonOpts);
                SendNotification(note);
            }
            catch { }
        }

        // ---- Phase 1 Tool Handlers

        private object ToolGetLocalIndexStatus()
        {
            var st = _index.GetStatus();
            var cst = _content.GetStatus();
            return new
            {
                state = st.State,
                total_files = st.TotalFiles,
                total_folders = st.TotalFolders,
                total_projects = st.TotalProjects,
                excluded_count = st.ExcludedCount,
                last_updated = FormatLocalIso(st.LastUpdatedUtcMs),
                indexing_progress = st.IndexingProgress,
                scanned_so_far = st.ScannedSoFar,
                indexed_roots = st.IndexedRoots,
                unprivileged_usn_supported = st.UnprivilegedUsnSupported,
                content_state = cst.State,
                content_indexed_docs = cst.IndexedDocs,
                content_pending_docs = cst.PendingDocs,
                content_processed = cst.ProcessedThisRun,
                content_total = cst.TotalThisRun,
                content_current_file = cst.CurrentFile == null ? null : TextFolding.EscapeBidi(cst.CurrentFile),
                content_workers = cst.Workers,
                content_last_updated = FormatLocalIso(cst.LastUpdatedUtcMs),
                content_skipped_no_text = cst.SkippedNoTextLayer,
                content_skipped_encrypted = cst.SkippedEncrypted,
                content_skipped_cloud_only = cst.SkippedCloudOnly,
                sqlite_version = cst.SqliteVersion,
                config_error = _configError != null ? ConfigErrorMessage() : null,
            };
        }

        private async Task<object> ToolRefreshLocalIndexAsync(JsonElement args, CancellationToken ct)
        {
            string path = GetString(args, "path");
            List<string> roots = null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (!_guard.TryCanonicalize(path, mustExist: true, out string canon, out _, out _, out string err))
                    throw new ArgumentException(err);
                if (!Directory.Exists(canon))
                    throw new ArgumentException("更新対象には存在するフォルダを指定してください。");
                roots = new List<string> { canon };
            }

            var st = await _index.ScanRootsAsync(roots, ct).ConfigureAwait(false);
            return new
            {
                ok = true,
                state = st.State,
                total_files = st.TotalFiles,
                total_folders = st.TotalFolders,
                excluded_count = st.ExcludedCount,
                last_updated = FormatLocalIso(st.LastUpdatedUtcMs),
            };
        }

        private object ToolSearchLocal(JsonElement args, PrivacyRedactor redactor)
        {
            var q = ParseSearchQuery(args);
            var res = _index.SearchLocal(q, redactor);
            var scriptCache = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            return new
            {
                snapshot_id = res.SnapshotId,
                total_count = res.TotalCount,
                page = res.Page,
                page_size = res.PageSize,
                page_count = res.PageCount,
                elapsed_ms = res.ElapsedMs,
                indexing = res.Indexing,
                indexing_progress = res.IndexingProgress,
                date_field_note = res.DateFieldNote,
                project_files_excluded = res.ProjectFilesExcluded,
                folder_breakdown = res.FolderBreakdown
                    .Where(kv => !_guard.IsPrivatePath(kv.Key))
                    .Select(kv => new { folder = SafeMaskPath(kv.Key, redactor), count = kv.Value }).ToList(),
                items = res.Items.Select((it, idx) => new
                {
                    index = idx + 1,
                    name = IsPrivateAnyForm(it.FullPath, out string pk) ? redactor.Mask(pk) : TextFolding.EscapeBidi(it.Name),
                    path = SafeMaskPath(it.FullPath, redactor),
                    type = it.IsDirectory ? L.T("フォルダ") : it.Extension,   // L1
                    is_folder = it.IsDirectory,
                    size_bytes = it.SizeBytes,
                    alloc_bytes = it.AllocBytes,
                    created = FormatLocalIso(it.CreatedUtcMs),
                    modified = FormatLocalIso(it.ModifiedUtcMs),
                    filename_date = it.FilenameDateUtcMs.HasValue ? FormatLocalIso(it.FilenameDateUtcMs.Value) : null,
                    is_cloud_only = it.IsCloudOnly,
                    project_type = it.ProjectType,
                    collapsed_count = it.IsCollapsedGroup ? (int?)it.CollapsedCount : null,
                    script_folder = !it.IsDirectory && ScriptGroups.IsInScriptGroup(it.FullPath, _guard.LevelARoots, scriptCache) ? (bool?)true : null,
                }).ToList(),
            };
        }

        private object ToolListFolder(JsonElement args, PrivacyRedactor redactor)
        {
            string rawPath = ResolvePathOrSnapshotIndex(args);
            if (!_guard.TryCanonicalize(rawPath, mustExist: true, out string canon, out _, out _, out string err))
                throw new ArgumentException(err);
            if (_guard.IsPrivatePath(canon))
                throw new UnauthorizedAccessException($"非公開対象 ({redactor.Mask(canon)}) のため一覧を表示できません。");

            if (File.Exists(canon))
                canon = Path.GetDirectoryName(canon);
            if (string.IsNullOrEmpty(canon) || !Directory.Exists(canon))
                throw new DirectoryNotFoundException("指定されたフォルダが見つかりません。");

            int limit = Math.Max(1, Math.Min(200, GetInt(args, "limit", 100)));
            string volGuid = null;
            string volMount = null;
            bool hasVol = Win32Native.TryGetVolumeGuid(canon, out volGuid, out volMount);
            string fs = hasVol ? Win32Native.GetFileSystemName(volMount) : "";
            bool isRefs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
            bool isNtfsOrRefs = isRefs || string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase);
            var entries = Win32Native.EnumerateDirectoryFast(canon, isNtfsOrRefs, isRefs, out bool complete, out int win32Error, out _);
            if (!complete && entries.Count == 0)   // not "0 files"
                throw new IOException(L.F("フォルダを開けませんでした（{0}）: {1}", new System.ComponentModel.Win32Exception(win32Error).Message, TextFolding.EscapeBidi(canon)));

            // Hardlink privacy: a file whose file id is shared with a file inside privatePaths is hidden too.
            bool checkHardlinks = _guard.PrivatePaths.Count > 0 && hasVol && isNtfsOrRefs;

            var items = new List<object>();
            int total = 0;
            foreach (var e in entries.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                string full = Path.Combine(canon, e.Name);
                if (_guard.IsPrivatePath(full)) continue;
                if (checkHardlinks && !e.IsDirectory && e.FileId != null && e.FileId.Length > 0 &&
                    _index.IsAnyHardlinkPrivate(volGuid, e.FileId))
                    continue;
                total++;
                if (items.Count >= limit) continue;

                string ext = "";
                if (!e.IsDirectory)
                {
                    int d = e.Name.LastIndexOf('.');
                    if (d > 0 && d < e.Name.Length - 1) ext = e.Name.Substring(d + 1).ToUpperInvariant();
                }

                items.Add(new
                {
                    name = TextFolding.EscapeBidi(e.Name),
                    path = TextFolding.EscapeBidi(full),
                    is_folder = e.IsDirectory,
                    type = e.IsDirectory ? L.T("フォルダ") : ext,
                    size_bytes = e.IsDirectory ? 0 : e.SizeBytes,
                    created = FormatLocalIso(e.CreatedUtcMs),
                    modified = FormatLocalIso(e.ModifiedUtcMs),
                    is_cloud_only = e.IsCloudOnly,
                });
            }

            return new
            {
                folder = TextFolding.EscapeBidi(canon),
                total_count = total,
                truncated = total > items.Count,
                incomplete = !complete,
                items,
            };
        }

        private object ToolGetFileInfo(JsonElement args, PrivacyRedactor redactor)
        {
            string rawPath = ResolvePathOrSnapshotIndex(args);
            if (!_guard.TryCanonicalize(rawPath, mustExist: true, out string canon, out uint tag, out bool isReparse, out string err))
                throw new ArgumentException(err);
            if (_guard.IsPrivatePath(canon))
                throw new UnauthorizedAccessException($"非公開対象 ({redactor.Mask(canon)}) のため情報を表示できません。");

            uint attrs = Win32Native.GetLiveFileAttributes(canon);
            bool isDir = (attrs & Win32Native.FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (!isDir && IsHardlinkOfPrivateFile(canon))
                throw new UnauthorizedAccessException($"非公開対象 ({redactor.Mask(canon)}) のため情報を表示できません。");
            bool isCloudOnly = Win32Native.IsCloudOnlyAttributes(attrs);
            var cloudKind = _guard.GetCloudRootKind(canon, out string cloudRoot);

            if (isDir)
            {
                var di = new DirectoryInfo(canon);
                return new
                {
                    name = TextFolding.EscapeBidi(di.Name),
                    path = TextFolding.EscapeBidi(canon),
                    is_folder = true,
                    created = di.CreationTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    modified = di.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    is_cloud_only = isCloudOnly,
                    is_reparse_point = isReparse,
                    reparse_tag = isReparse ? $"0x{tag:X8}" : null,
                    cloud_root_kind = cloudKind.ToString(),
                    cloud_root = cloudRoot,
                };
            }
            else
            {
                var fi = new FileInfo(canon);
                long alloc = isCloudOnly ? 0 : Win32Native.GetAllocationSize(canon, fi.Length);
                return new
                {
                    name = TextFolding.EscapeBidi(fi.Name),
                    path = TextFolding.EscapeBidi(canon),
                    is_folder = false,
                    extension = fi.Extension.TrimStart('.').ToUpperInvariant(),
                    size_bytes = fi.Length,
                    alloc_bytes = alloc,
                    created = fi.CreationTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    modified = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    is_cloud_only = isCloudOnly,
                    is_reparse_point = isReparse,
                    cloud_root_kind = cloudKind.ToString(),
                    cloud_root = cloudRoot,
                };
            }
        }

        // ---- Phase 2 Mutation Planners, Executor, Undo & Content Index Handlers

        private object ToolPlanLocalResults(JsonElement args, PrivacyRedactor redactor, CancellationToken ct)
        {
            string operation = GetString(args, "operation") ?? "move";
            string destDir = GetString(args, "destination_dir");
            string groupBy = GetString(args, "group_by") ?? "none";
            string conflictMode = GetString(args, "conflict_mode") ?? "rename";
            string snapId = GetString(args, "snapshot_id");

            var q = ParseSearchQuery(args);
            string driftNote = null;

            // Strict snapshot_id expiry & filter-mismatch guard (v10 §4)
            if (!string.IsNullOrWhiteSpace(snapId))
            {
                if (!_index.TryGetSnapshot(snapId, out var snap))
                {
                    var expired = new LocalPlan { OperationType = operation.Equals("copy", StringComparison.OrdinalIgnoreCase) ? "copy" : "move", DestinationRoot = destDir };
                    expired.BlockedReasons.Add("検索スナップショット (snapshot_id) が期限切れです。もう一度検索を実行してから計画を作成してください。");
                    return SerializePlan(expired, redactor);
                }
                string currentFp = LocalIndexService.ComputeQueryFingerprint(q);
                if (!string.IsNullOrEmpty(snap.QueryFingerprint) && !string.Equals(snap.QueryFingerprint, currentFp, StringComparison.Ordinal))
                {
                    var mismatch = new LocalPlan { OperationType = operation.Equals("copy", StringComparison.OrdinalIgnoreCase) ? "copy" : "move", DestinationRoot = destDir };
                    mismatch.BlockedReasons.Add("指定された snapshot_id の検索条件と今回のフィルタ条件が一致しません。条件を変更した場合は新しく検索を実行してください。");
                    return SerializePlan(mismatch, redactor);
                }

                var snapPaths = _index.ListAllMatchingPaths(q, _config.MaxFilesPerOp + 1, out int totalNowSnap, redactor, ct);
                if (snap.TotalCount != totalNowSnap)
                    driftNote = L.F("現在の一致数: {0:N0} 件（検索時: {1:N0} 件）", totalNowSnap, snap.TotalCount);   // F26

                if (totalNowSnap > _config.MaxFilesPerOp)
                {
                    var refused = new LocalPlan { OperationType = operation.Equals("copy", StringComparison.OrdinalIgnoreCase) ? "copy" : "move", DestinationRoot = destDir, DriftNote = driftNote };
                    refused.BlockedReasons.Add(L.F("検索一致が {0:N0} 件あり、1 回の上限 ({1:N0} 件) を超えています。期間やフォルダで条件を絞ってから分割実行してください。", totalNowSnap, _config.MaxFilesPerOp));   // F26
                    return SerializePlan(refused, redactor);
                }
                var snapPlan = _planner.PlanMoveOrCopy(operation, snapPaths, destDir, groupBy, conflictMode, driftNote, ct: ct);
                if (snapPlan.OperationType == "move") AddMoveImpact(snapPlan, ct);   // M4: same reference check as other moves
                return SerializePlan(snapPlan, redactor, new[] { destDir });
            }

            var paths = _index.ListAllMatchingPaths(q, _config.MaxFilesPerOp + 1, out int totalNow, redactor, ct);
            if (totalNow > _config.MaxFilesPerOp)
            {
                var refused = new LocalPlan
                {
                    OperationType = operation.Equals("copy", StringComparison.OrdinalIgnoreCase) ? "copy" : "move",
                    DestinationRoot = destDir,
                    DriftNote = driftNote,
                };
                refused.BlockedReasons.Add(L.F("検索一致が {0:N0} 件あり、1 回の上限 ({1:N0} 件) を超えています。期間やフォルダで条件を絞ってから分割実行してください。", totalNow, _config.MaxFilesPerOp));   // F26
                return SerializePlan(refused, redactor);
            }

            var plan = _planner.PlanMoveOrCopy(operation, paths, destDir, groupBy, conflictMode, driftNote, ct: ct);
            if (plan.OperationType == "move") AddMoveImpact(plan, ct);
            return SerializePlan(plan, redactor, new[] { destDir });
        }

        private void AddMoveImpact(LocalPlan plan, CancellationToken ct)
        {
            try { _analysis.AddMoveImpact(plan, ct); }
            catch (OperationCanceledException) { _planner.DropPlan(plan.PlanId); throw; }   // stopped: no plan nobody has seen stays behind
        }

        private object ToolPlanMoveOrCopy(string op, JsonElement args, PrivacyRedactor redactor, CancellationToken ct)
        {
            var sources = ResolveMultipleSources(args);
            string destDir = GetString(args, "destination_dir");
            string groupBy = GetString(args, "group_by") ?? "none";
            string conflictMode = GetString(args, "conflict_mode") ?? "rename";
            var plan = _planner.PlanMoveOrCopy(op, sources, destDir, groupBy, conflictMode, allowProfileParents: true, ct: ct);
            if (plan.OperationType == "move") AddMoveImpact(plan, ct);
            return SerializePlan(plan, redactor, sources.Concat(new[] { destDir }));
        }

        private object ToolPlanCreateFolder(JsonElement args, PrivacyRedactor redactor)
        {
            var paths = GetStringList(args, "paths");
            string single = GetString(args, "path");
            if (!string.IsNullOrWhiteSpace(single)) paths.Add(single);
            var plan = _planner.PlanCreateFolder(paths);
            return SerializePlan(plan, redactor, paths);
        }

        private object ToolPlanRename(JsonElement args, PrivacyRedactor redactor, CancellationToken ct)
        {
            var pairs = new List<(string Source, string NewName)>();
            string singleSrc = GetString(args, "source");
            string singleNew = GetString(args, "new_name");
            if (!string.IsNullOrWhiteSpace(singleSrc) && !string.IsNullOrWhiteSpace(singleNew))
                pairs.Add((singleSrc, singleNew));

            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("renames", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string s = GetString(el, "source");
                    string n = GetString(el, "new_name");
                    if (!string.IsNullOrWhiteSpace(s) && !string.IsNullOrWhiteSpace(n))
                        pairs.Add((s, n));
                }
            }

            bool preserveExt = GetBool(args, "preserve_extension", true);
            var plan = _planner.PlanRename(pairs, preserveExt, fromLlm: true, ct: ct);
            AddMoveImpact(plan, ct);
            return SerializePlan(plan, redactor, pairs.Select(pr => pr.Source));
        }

        private object ToolPlanRecycle(JsonElement args, PrivacyRedactor redactor, Action<LocalOperationProgress> report, CancellationToken ct)
        {
            bool emptyOnly = GetBool(args, "empty_folders_only", false);
            bool allowBuildOutputs = GetBool(args, "allow_build_outputs", false);
            string emptyRoot = GetString(args, "root");
            string dupSnapId = GetString(args, "duplicate_snapshot_id");
            List<string> targets;
            List<string> keepPaths = GetStringList(args, "keep_paths");

            if (!string.IsNullOrWhiteSpace(dupSnapId))
            {
                var groupIndices = GetIntList(args, "group_indices");
                string folderPrefix = GetString(args, "folder_prefix");
                if (!LocalAnalysisService.TryResolveDuplicateSnapshot(dupSnapId, groupIndices, folderPrefix, out targets, out var snapKeeps, out string snapErr))
                {
                    var blocked = new LocalPlan { OperationType = "recycle" };
                    blocked.BlockedReasons.Add(snapErr);
                    return SerializePlan(blocked, redactor, new[] { folderPrefix });
                }
                if (snapKeeps.Count > 0) keepPaths.AddRange(snapKeeps);
            }
            else
            {
                // empty_folders_only with explicit targets (e.g. the after-move sweep): only those folders, and only if empty.
                bool hasTargets = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("targets", out var tg) && tg.ValueKind == JsonValueKind.Array && tg.GetArrayLength() > 0;
                targets = emptyOnly && !hasTargets ? new List<string>() : ResolveMultipleSources(args, listKey: "targets");
            }

            var plan = _planner.PlanRecycle(targets, emptyOnly, emptyRoot, keepPaths, allowBuildOutputs, report, ct);
            return SerializePlan(plan, redactor, targets.Concat(keepPaths).Concat(new[] { emptyRoot }));
        }

        private object ToolPlanArchive(JsonElement args, PrivacyRedactor redactor, CancellationToken ct)
        {
            var sources = ResolveMultipleSources(args);
            string zipDest = GetString(args, "destination_zip");
            var plan = _planner.PlanArchive(sources, zipDest, ct);
            var raw = sources.Concat(new[] { zipDest }).ToList();
            bool privateZipContext = raw.Any(r => IsPrivateDeep(r, out _));
            return SerializePlan(plan, redactor, raw, maskZipEntries: privateZipContext, zipKey: zipDest);
        }

        private object ToolPlanExtract(JsonElement args, PrivacyRedactor redactor, CancellationToken ct)
        {
            string zipPath = GetString(args, "zip_path");
            string destDir = GetString(args, "destination_dir");
            bool confirmLarge = GetBool(args, "confirm_large_count", false);
            var plan = _planner.PlanExtract(zipPath, destDir, confirmLarge, ct);
            var raw = new[] { zipPath, destDir };
            bool privateZipContext = raw.Any(r => IsPrivateDeep(r, out _));
            return SerializePlan(plan, redactor, raw, maskZipEntries: privateZipContext, zipKey: zipPath);
        }

        private object ToolExecutePlan(object rpcId, JsonElement args, CancellationToken ct)
        {
            string planId = GetString(args, "plan_id");
            string token = GetString(args, "confirm_token");
            var excluded = new List<int>();
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("excluded_indices", out var ex) && ex.ValueKind == JsonValueKind.Array)
                foreach (var e in ex.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int idx)) excluded.Add(idx);
            if (!_planner.TryTakePlan(planId, token, excluded, out var plan, out string err))
                throw new InvalidOperationException(err);

            var res = _executor.Execute(plan, p => EmitProgressShared(rpcId, p), ct);
            var emptied = res.Succeeded > 0 && (plan.OperationType == "move" || plan.OperationType == "rename") ? FindEmptiedFolders(plan) : new List<string>();
            return new
            {
                // U9 after-move sweep: source folders this run left empty (Skippy offers a Recycle Bin plan).
                emptied_folders = emptied.Select(SanitizeShared).ToList(),
                ok = res.Ok,
                cancelled = res.Cancelled,
                op_id = res.OpId,
                operation_type = res.OperationType,
                succeeded = res.Succeeded,
                failed = res.Failed,
                skipped = res.Skipped,
                total_files = res.TotalFiles,
                total_bytes = res.TotalBytes,
                summary = SanitizeShared(res.Summary),
                errors = res.Errors.Select(SanitizeShared).ToList(),
            };
        }

        /// <summary>Folders that held moved items and are now truly empty (up to 3 levels up; never user roots or protected/private/never-organize folders).</summary>
        private List<string> FindEmptiedFolders(LocalPlan plan)
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            OrganizationProfile profile = null;
            try { profile = OrganizationProfile.LoadOrCreate(); } catch { }
            foreach (var it in plan.Items.Where(i => i.Status == "ok" && !string.IsNullOrEmpty(i.Source)))
            {
                string p = Path.GetDirectoryName(it.Source.TrimEnd('\\'));
                for (int level = 0; level < 3 && !string.IsNullOrEmpty(p) && seen.Add(p); level++)
                {
                    try
                    {
                        if (!Directory.Exists(p) || !LocalOperationPlanner.IsLiveEmptyTree(p)) break;
                        if (_guard.IsLevelARoot(p) || _guard.IsPrivatePath(p) || _guard.IsLevelBProtected(p, out _, blockAncestors: false)) break;
                        if (profile?.NeverOrganizeHit(p, includeAncestors: false) != null) break;
                        if (string.Equals(Path.GetPathRoot(p), p, StringComparison.OrdinalIgnoreCase)) break;
                        found.Add(p);
                    }
                    catch { break; }
                    if (found.Count >= 400) break;
                    p = Path.GetDirectoryName(p);
                }
            }
            // Only the top-most empty folder of each chain: recycling it takes its empty children with it.
            var set = new HashSet<string>(found, StringComparer.OrdinalIgnoreCase);
            return found.Where(f => { for (string q = Path.GetDirectoryName(f); !string.IsNullOrEmpty(q); q = Path.GetDirectoryName(q)) if (set.Contains(q)) return false; return true; })
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();
        }

        private object ToolUndoOperation(object rpcId, JsonElement args, CancellationToken ct)
        {
            string opId = GetString(args, "op_id");
            string token = GetString(args, "confirm_token");
            if (_requireUndoToken && !ValidateUndoToken(opId, token))
                throw new UnauthorizedAccessException("この操作（元に戻す）は UI の承認ボタンからのみ実行できます（confirm_token 不一致）。");

            bool confirmPerm = GetBool(args, "confirm_permanent_copy_undo", false);
            var res = _executor.UndoOperation(opId, confirmPerm, p => EmitProgressShared(rpcId, p), ct);
            // References rewritten by update_references go back once the files are back at their old paths. B4: only those of
            // items that really are back; also after Stop and when a repeated Undo finds everything back already.
            LocalReferenceUpdater.Result refs = null;
            bool ok = res.Ok;
            // The files are back, but some references could not be written the last time: Undo again repeats only those.
            bool onlyReferences = !res.Ok && res.Reversed == 0 && !string.IsNullOrEmpty(res.OpId) && _executor.FindAuditEntry(res.OpId)?.Undone == true && _refUpdater.HasReferencesToRestore(res.OpId);
            if ((res.Reversed > 0 || res.Ok || onlyReferences) && !string.IsNullOrEmpty(res.OpId))
            {
                refs = _refUpdater.RestoreReferences(res.OpId);
                if (onlyReferences && refs.Ok) { ok = true; res.Summary = refs.Summary; refs.Summary = null; }
                if (!refs.Ok)
                {
                    ok = false;
                    res.Errors.AddRange(refs.Errors);
                    if (refs.Summary == null || refs.Errors.Count > 0) refs.Summary = (refs.Summary ?? "") + L.T(" 参照の一部を元に戻せませんでした。もう一度「元に戻す」を押すと、参照だけをやり直します。");
                }
            }
            return new
            {
                references_restored = refs?.Updated ?? 0,
                references_summary = refs != null && refs.Summary != null ? SanitizeShared(refs.Summary) : null,
                references_failed = refs != null && !refs.Ok,
                ok,
                cancelled = res.Cancelled,
                needs_permanent_copy_confirm = res.NeedsPermanentCopyConfirm,
                op_id = res.OpId,
                reversed = res.Reversed,
                skipped_edited = res.SkippedEdited,
                failed = res.Failed,
                summary = SanitizeShared(res.Summary),
                errors = res.Errors.Select(SanitizeShared).ToList(),
            };
        }

        private object ToolPlanOrganize(JsonElement args, PrivacyRedactor redactor, CancellationToken ct = default)
        {
            string op = (GetString(args, "operation") ?? "move").Equals("copy", StringComparison.OrdinalIgnoreCase) ? "copy" : "move";
            string conflictMode = GetString(args, "conflict_mode") ?? "rename";
            var buckets = new List<OrganizeBucket>();
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("buckets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var b = new OrganizeBucket
                    {
                        Name = GetString(el, "name"),
                        DestinationDir = GetString(el, "destination_dir"),
                        ProfileDestination = GetString(el, "profile_destination"),
                        GroupBy = GetString(el, "group_by"),
                        ConflictMode = GetString(el, "conflict_mode"),
                    };
                    foreach (string k in new[] { "language", "year" })
                        if (GetString(el, k) is string v && !string.IsNullOrWhiteSpace(v)) b.Values[k] = v;
                    if (el.TryGetProperty("sources", out var src) && src.ValueKind == JsonValueKind.Array)
                        foreach (var sv in src.EnumerateArray())
                            if (sv.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sv.GetString())) b.Sources.Add(sv.GetString());
                    buckets.Add(b);
                }
            }
            var plan = _planner.PlanOrganize(op, buckets, conflictMode, ct);
            return SerializeOrganizePlan(plan, buckets, redactor, ct);
        }

        /// <summary>Photos and films of a folder into year or month folders by the date they were taken.</summary>
        private object ToolPlanPhotos(JsonElement args, PrivacyRedactor redactor, CancellationToken ct)
        {
            string dest = (GetString(args, "destination") ?? "").Trim();
            if (!_guard.CheckWriteDestinationAllowed(dest, out string canonDest, out string err)) throw new ArgumentException(err);
            var found = _analysis.PhotosByDate(GetString(args, "folder"), GetBool(args, "include_subfolders", false), canonDest,
                string.Equals(GetString(args, "layout"), "year", StringComparison.OrdinalIgnoreCase), _config.MaxFilesPerOp, ct);
            string op = string.Equals(GetString(args, "operation"), "copy", StringComparison.OrdinalIgnoreCase) ? "copy" : "move";
            object plan = null;
            if (found.Files > 0) plan = SerializeOrganizePlan(_planner.PlanOrganize(op, found.Buckets, "rename", ct, maxBuckets: 2000), found.Buckets, redactor, ct);
            var dict = plan as Dictionary<string, JsonElement> ?? new Dictionary<string, JsonElement>();
            dict["photos"] = JsonSerializer.SerializeToElement(new
            {
                files = found.Files,
                folders = found.Buckets.Count,
                from_camera = found.FromCamera,
                from_name = found.FromName,
                from_file_date = found.FromFile,
                already_there = found.AlreadyThere,
                not_in_this_plan = found.NotShown,
                skipped_cloud_only = found.Skips.Cloud,
                skipped_never_organize = found.Skips.NeverOrganize,
                skipped_project_or_app = found.Skips.ProjectOrApp,
            });
            return dict;
        }

        private object SerializeOrganizePlan(LocalPlan plan, List<OrganizeBucket> buckets, PrivacyRedactor redactor, CancellationToken ct = default)
        {
            if (plan.OperationType == "move") AddMoveImpact(plan, ct);   // 8.5: the reference check stops on cancel too
            var raw = buckets.SelectMany(b => b.Sources).Concat(buckets.Where(b => b.DestinationDir != null).Select(b => b.DestinationDir));
            var serialized = SerializePlan(plan, redactor, raw);
            // Bucket summary for the LLM (the UI tree groups by bucket from all_items).
            var summary = plan.Items.GroupBy(i => i.Bucket ?? "").Select(g => new
            {
                name = g.Key,
                destination = SafeMaskPath(g.Where(i => i.Destination != null).Select(i => Path.GetDirectoryName(i.Destination)).FirstOrDefault(), redactor),
                ok = g.Count(i => i.Status == "ok"),
                blocked = g.Count(i => i.Status == "blocked"),
                skipped = g.Count(i => i.Status == "skip"),
            }).ToList();
            var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(serialized));
            dict["buckets"] = JsonSerializer.SerializeToElement(summary);
            return dict;
        }

        // ---- U8 tags (metadata only: files are never touched) ----
        private TagStore Tags => _tags ?? throw new InvalidOperationException(L.T("タグのデータベースを開けません。"));

        private object ToolTagFiles(JsonElement args)
        {
            var paths = ResolveMultipleSources(args, listKey: "paths");
            var tags = GetStringList(args, "tags");
            bool remove = GetBool(args, "remove", false);
            // F19: canonicalize every path (rejects UNC / mapped / invalid paths like every other tool) and count
            // only the files that really exist (removing a tag also works for a file that is gone).
            var allowed = new List<string>();
            int skippedPrivate = 0, invalid = 0;
            foreach (string p in paths)
            {
                if (!_guard.TryCanonicalize(p, mustExist: !remove, out string canon, out _, out _, out _)) { invalid++; continue; }
                if (IsPrivateDeep(canon)) { skippedPrivate++; continue; }
                if (!remove && !File.Exists(canon) && !Directory.Exists(canon)) { invalid++; continue; }
                allowed.Add(canon);
            }
            int changed = allowed.Count == 0 ? 0 : Tags.SetTags(allowed, tags, remove);
            return new
            {
                ok = true,
                files = allowed.Count,
                skipped_private = skippedPrivate,
                skipped_invalid = invalid,
                tags = tags.Select(TagStore.NormalizeTag).Where(t => t != null).ToList(),
                removed = remove,
                changed,
                summary = remove ? L.F("{0} 件からタグを外しました。", allowed.Count) : L.F("{0} 件にタグを付けました（ファイル自体は変更していません）。", allowed.Count),
            };
        }

        /// <summary>Tag counts over files that still exist and are not private (a deleted or private file is not counted).</summary>
        private object ToolListTags() => new
        {
            ok = true,
            tags = Tags.Find(Enumerable.Empty<string>(), key => _index?.FindPathByFileKey(key))
                .Where(f => !IsPrivateDeep(f.Path))
                .SelectMany(f => f.Tags).GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .Select(g => new { tag = g.First(), count = g.Count() }).OrderByDescending(x => x.count).ThenBy(x => x.tag).ToList(),
        };

        /// <summary>Private folder check that also sees junctions/short names and hardlinks of private files.</summary>
        private bool IsPrivateDeep(string path) =>
            _guard.IsPrivatePath(path, resolveLinks: true) || _analysis.IsHardlinkOfPrivatePath(path);

        /// <summary>Files carrying all the given tags, in the same shape as search results (pages, table rows).</summary>
        private object ToolSearchTags(JsonElement args, PrivacyRedactor redactor)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var tags = GetStringList(args, "tags");
            string nameContains = GetString(args, "name_contains");
            int page = Math.Max(1, GetInt(args, "page", 1)), limit = Math.Max(1, Math.Min(100, GetInt(args, "limit", 50)));
            var found = Tags.Find(tags, key => _index?.FindPathByFileKey(key))
                .Where(f => !IsPrivateDeep(f.Path))
                .Where(f => string.IsNullOrWhiteSpace(nameContains) || Path.GetFileName(f.Path).IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(f => Path.GetFileName(f.Path), StringComparer.OrdinalIgnoreCase).ToList();
            int pageCount = Math.Max(1, (found.Count + limit - 1) / limit);
            page = Math.Min(page, pageCount);
            return new
            {
                ok = true,
                total_count = found.Count,
                page,
                page_size = limit,
                page_count = pageCount,
                elapsed_ms = sw.ElapsedMilliseconds,
                items = found.Skip((page - 1) * limit).Take(limit).Select((f, i) =>
                {
                    // A file that vanishes or is locked between listing and here must not break the whole call.
                    bool dir = false; long size = 0; DateTime mtime = default; string ext = Path.GetExtension(f.Path).TrimStart('.').ToUpperInvariant();
                    try
                    {
                        dir = Directory.Exists(f.Path);
                        if (dir) mtime = Directory.GetLastWriteTime(f.Path);
                        else { var fi = new FileInfo(f.Path.Length >= 248 ? @"\\?\" + f.Path : f.Path); size = fi.Length; mtime = fi.LastWriteTime; }
                    }
                    catch { }
                    return new
                    {
                        index = (page - 1) * limit + i + 1,
                        name = TextFolding.EscapeBidi(Path.GetFileName(f.Path.TrimEnd('\\'))),
                        path = SafeMaskPath(f.Path, redactor),
                        type = dir ? L.T("フォルダ") : ext,
                        is_folder = dir,
                        size_bytes = size,
                        modified = mtime == default ? null : mtime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
                        snippet = "🏷 " + string.Join(" · ", f.Tags),
                        tags = f.Tags,
                    };
                }).ToList(),
            };
        }

        /// <summary>
        /// U9 dashboard: a quick summary for the 🗂 整理 window — loose inbox files, old versions in the inbox folders,
        /// empty folders there, files waiting for rules, content index backlog and today's operations. Read-only; counts only.
        /// </summary>
        private object ToolGetDashboard(PrivacyRedactor redactor, CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var prof = OrganizationProfile.LoadOrCreate();
            var inbox = (prof.InboxFolders ?? new List<string>()).Select(f => Environment.ExpandEnvironmentVariables(f ?? "").TrimEnd('\\'))
                .Where(Directory.Exists).Where(f => !IsPrivateDeep(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            JsonElement J(object o) => JsonSerializer.SerializeToElement(o);
            int GetInt(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.TryGetInt32(out int n) ? n : 0;
            long GetLong(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.TryGetInt64(out long n) ? n : 0;

            // The inbox count comes from suggest_sorting, which the 🗂 整理 window calls anyway (no second pass here).
            var versions = inbox.Count > 0 ? J(_analysis.FindVersions(inbox, 1, redactor, ct)) : default;

            int empty = CountEmptyFolders(inbox, prof, IsPrivateDeep, d => _index?.IsPathInsideProjectOrApp(d) ?? false);

            int rulePending = 0;
            var now = DateTime.UtcNow;
            foreach (var r in prof.Rules ?? new List<OrganizeRule>())
                rulePending += RuleMatcher.Match(r, now, IsPrivateDeep).Sum(m => m.Files.Count);

            var cst = _content?.GetStatus();
            var ops = _executor.ListOperations(null, 200);
            string today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            int todayOps = ops.Count(o => DateTime.TryParse(o.Entry.TimestampUtc, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
                && t.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) == today);
            return new
            {
                ok = true,
                inbox_folders = inbox.Count,
                version_groups = GetInt(versions, "groups"),
                version_recoverable_bytes = GetLong(versions, "recoverable_bytes"),
                empty_folders = empty,
                rule_pending = rulePending,
                rules = (prof.Rules ?? new List<OrganizeRule>()).Count,
                content_pending = cst?.PendingDocs ?? 0,
                operations_today = todayOps,
                elapsed_ms = sw.ElapsedMilliseconds,
            };
        }

        /// <summary>
        /// U9: empty folders (directly or up to 3 levels down) in the given roots, counting the top-most empty folder of each
        /// chain and only folders a Recycle Bin plan would accept (not hidden/system, not a link, not private, not
        /// never-organize, not inside a project or app). Capped at 3,000 visited folders.
        /// </summary>
        internal static int CountEmptyFolders(IEnumerable<string> roots, OrganizationProfile prof, Func<string, bool> isPrivate, Func<string, bool> insideProject)
        {
            int empty = 0, visited = 0;
            foreach (string root in roots)
            {
                var stack = new Stack<(string Dir, int Depth)>();
                stack.Push((root, 0));
                while (stack.Count > 0 && visited < 3000)
                {
                    var (dir, depth) = stack.Pop();
                    IEnumerable<string> subs;
                    try { subs = Directory.EnumerateDirectories(dir).ToList(); } catch { continue; }
                    foreach (string d in subs)
                    {
                        visited++;
                        try
                        {
                            var di = new DirectoryInfo(d);
                            if ((di.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || RuleMatcher.IsBlockedReparse(di) || (isPrivate?.Invoke(d) ?? false)) continue;
                            if (prof?.NeverOrganizeHit(d, includeAncestors: false) != null || (insideProject?.Invoke(d) ?? false)) continue;
                            if (LocalOperationPlanner.IsLiveEmptyTree(d)) empty++;
                            else if (depth < 2) stack.Push((d, depth + 1));
                        }
                        catch { }
                    }
                }
            }
            return empty;
        }

        /// <summary>U7: saved rules with how many files each would sort now (the "scheduled check").</summary>
        private object ToolListRules(PrivacyRedactor redactor)
        {
            var prof = OrganizationProfile.LoadOrCreate();
            var now = DateTime.UtcNow;
            return new
            {
                ok = true,
                rules = (prof.Rules ?? new List<OrganizeRule>()).Where(r => !string.IsNullOrWhiteSpace(r?.Name)).Select(r =>
                {
                    var m = RuleMatcher.Match(r, now, IsPrivateDeep);
                    return new
                    {
                        name = r.Name,
                        source = SafeMaskPath(Environment.ExpandEnvironmentVariables(r.Source ?? ""), redactor),
                        pending = m.Sum(x => x.Files.Count),
                        buckets = m.Select(x => new
                        {
                            name = x.Bucket.Name,
                            extensions = x.Bucket.Extensions,
                            destination = x.Bucket.ProfileDestination != null ? "profile:" + x.Bucket.ProfileDestination : SafeMaskPath(x.Bucket.Destination, redactor),
                            pending = x.Files.Count,
                        }).ToList(),
                    };
                }).ToList(),
            };
        }

        /// <summary>U7: turns a saved rule into a normal reviewable plan (never executes by itself).</summary>
        private object ToolPlanRule(JsonElement args, PrivacyRedactor redactor, CancellationToken ct)
        {
            string name = GetString(args, "name");
            var prof = OrganizationProfile.LoadOrCreate();
            var rule = (prof.Rules ?? new List<OrganizeRule>()).FirstOrDefault(r => string.Equals(r?.Name, name, StringComparison.OrdinalIgnoreCase));
            if (rule == null) throw new ArgumentException(L.F("ルール「{0}」が見つかりません。", name));
            var buckets = new List<OrganizeBucket>();
            foreach (var (b, files) in RuleMatcher.Match(rule, DateTime.UtcNow, IsPrivateDeep))
            {
                if (files.Count == 0) continue;
                string dest = string.IsNullOrWhiteSpace(b.Destination) ? null : Environment.ExpandEnvironmentVariables(b.Destination);
                if (dest != null && dest.IndexOf("{year}", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    foreach (var g in files.GroupBy(f => f.LastWriteTime.Year.ToString(CultureInfo.InvariantCulture)))
                        buckets.Add(new OrganizeBucket { Name = $"{b.Name} {g.Key}", Sources = g.Select(f => f.FullName).ToList(),
                            DestinationDir = System.Text.RegularExpressions.Regex.Replace(dest, @"\{year\}", g.Key, System.Text.RegularExpressions.RegexOptions.IgnoreCase), ConflictMode = b.ConflictMode });
                }
                else
                {
                    // A profile destination with {year} (e.g. archive) groups by each file's modified year too.
                    var pd = dest == null ? prof.Destinations.FirstOrDefault(d => string.Equals(d.Name, b.ProfileDestination, StringComparison.OrdinalIgnoreCase)) : null;
                    bool byYear = pd?.Pattern?.IndexOf("{year}", StringComparison.OrdinalIgnoreCase) >= 0;
                    foreach (var g in byYear ? files.GroupBy(f => f.LastWriteTime.Year.ToString(CultureInfo.InvariantCulture))
                                             : files.GroupBy(f => DateTime.Now.Year.ToString(CultureInfo.InvariantCulture)))
                    {
                        var ob = new OrganizeBucket { Name = byYear ? $"{b.Name} {g.Key}" : b.Name, Sources = g.Select(f => f.FullName).ToList(), DestinationDir = dest,
                            ProfileDestination = dest == null ? b.ProfileDestination : null, ConflictMode = b.ConflictMode };
                        ob.Values["year"] = g.Key;
                        buckets.Add(ob);
                    }
                }
            }
            string op = string.Equals(rule.Operation, "copy", StringComparison.OrdinalIgnoreCase) ? "copy" : "move";
            var plan = _planner.PlanOrganize(op, buckets, "rename", ct);
            if (buckets.Count > 20)
            {
                // M4: {year} splits a bucket per year; explain instead of the generic bucket-limit message.
                plan.BlockedReasons.Clear();
                plan.BlockedReasons.Add(L.F("ルール「{0}」: 年ごとの保存先が {1} 個になり、1 回の上限 (20) を超えます。古いファイルを先に整理するか、ルールの対象を絞ってください。", rule.Name, buckets.Count));
            }
            if (buckets.Count == 0)
            {
                plan.BlockedReasons.Clear();
                plan.BlockedReasons.Add(L.F("ルール「{0}」: 今は整理する対象がありません（{1} の直下で、{2} 分以上前に更新されたファイルが条件に一致しません）。", rule.Name, rule.Source, rule.MinAgeMinutes));
            }
            AddWarningOnceShared(plan, L.F("ルール「{0}」から作成した計画です。内容を確認してから実行してください。", rule.Name));
            return SerializeOrganizePlan(plan, buckets, redactor, ct);
        }

        private static void AddWarningOnceShared(LocalPlan plan, string msg)
        {
            if (!plan.Warnings.Contains(msg)) plan.Warnings.Insert(0, msg);
        }

        private object ToolUpdateReferences(JsonElement args, CancellationToken ct = default)
        {
            string opId = GetString(args, "op_id");
            string token = GetString(args, "confirm_token");
            if (!ValidateUndoToken(opId, token, "refs:"))
                throw new UnauthorizedAccessException(L.T("参照の更新は UI のボタンからのみ実行できます（confirm_token 不一致）。"));
            var res = _refUpdater.UpdateReferences(opId, ct);
            return new
            {
                ok = res.Ok,
                op_id = opId,
                updated = res.Updated,
                replacements = res.Replacements,
                partial = res.Partial,
                summary = SanitizeShared(res.Summary),
                updated_locations = res.UpdatedLocations.Take(50).Select(SanitizeShared).ToList(),
                skipped = res.Skipped.Take(20).Select(SanitizeShared).ToList(),
                errors = res.Errors.Take(20).Select(SanitizeShared).ToList(),
            };
        }

        private static string BuildStamp()
        {
            try { return File.GetLastWriteTime(typeof(LocalMcpServer).Assembly.Location).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        private bool ValidateUndoToken(string opId, string token, string purpose = "undo:")
        {
            if (string.IsNullOrEmpty(token)) return false;
            if (!string.IsNullOrEmpty(_confirmSecret) && FixedTimeEquals(token, _confirmSecret))
                return true;
            if (!string.IsNullOrEmpty(opId) && _undoKey != null && _undoKey.Length > 0)
            {
                using (var hmac = new System.Security.Cryptography.HMACSHA256(_undoKey))
                {
                    byte[] hash = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(purpose + opId));
                    string expected = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant().Substring(0, 32);
                    if (FixedTimeEquals(token.ToLowerInvariant(), expected))
                        return true;
                }
            }
            return false;
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private object ToolListRecentOperations(JsonElement args, PrivacyRedactor redactor)
        {
            int limit = GetInt(args, "limit", 10);
            var ops = _executor.ListRecentOperations(limit);
            return new
            {
                operations = ops.Select(o => new
                {
                    op_id = o.OpId,
                    timestamp_utc = o.TimestampUtc,
                    operation_type = o.OperationType,
                    state = o.State,
                    undone = o.Undone,
                    item_count = o.Items?.Count ?? 0,
                    sample_items = (o.Items ?? new List<LocalAuditItem>()).Take(5).Select(it => new
                    {
                        source = SafeMaskPath(it.Source, redactor),
                        destination = SafeMaskPath(it.Destination, redactor),
                    }).ToList(),
                }).ToList(),
            };
        }

        private async Task<object> ToolRefreshContentIndexAsync(JsonElement args, CancellationToken ct)
        {
            bool rebuild = GetBool(args, "rebuild", false);
            var st = rebuild
                ? await _content.RebuildAsync(ct).ConfigureAwait(false)
                : await _content.RefreshIncrementalAsync(ct).ConfigureAwait(false);
            return new
            {
                ok = true,
                state = st.State,
                indexed_docs = st.IndexedDocs,
                pending_docs = st.PendingDocs,
                skipped_no_text_layer = st.SkippedNoTextLayer,
                skipped_encrypted = st.SkippedEncrypted,
                skipped_cloud_only = st.SkippedCloudOnly,
                last_updated = FormatLocalIso(st.LastUpdatedUtcMs),
            };
        }

        private object ToolSearchLocalContent(JsonElement args, PrivacyRedactor redactor, CancellationToken ct)
        {
            string query = GetString(args, "query");
            var roots = GetStringList(args, "roots");
            var types = GetStringList(args, "types");
            int limit = GetInt(args, "limit", 20);

            var res = _content.SearchContent(query, roots, types, limit, ct, redactor);

            // 0 hits in file text is not "nothing exists" (the word may be in file NAMES): also search names.
            object nameFallback = null;
            if (res.TotalCount == 0 && !string.IsNullOrWhiteSpace(query) && _index != null)
            {
                try
                {
                    var nq = new LocalSearchQuery
                    {
                        Roots = roots, Kind = "files", Types = types, NameContains = query.Trim(),
                        HideProjectInteriorForAll = true, Sort = "date_desc", Page = 1, Limit = Math.Max(1, Math.Min(limit, 50)),
                    };
                    var nres = _index.SearchLocal(nq, redactor);
                    if (nres.TotalCount > 0)
                        nameFallback = new
                        {
                            note = L.F("本文には一致がありませんでしたが、ファイル名に「{0}」を含むファイルが {1} 件あります（snapshot_id で plan_local_results に使えます）。", query.Trim(), nres.TotalCount),
                            snapshot_id = nres.SnapshotId,
                            total_count = nres.TotalCount,
                            items = nres.Items.Select((it, idx) => new
                            {
                                index = idx + 1,
                                name = IsPrivateAnyForm(it.FullPath, out string pk) ? redactor.Mask(pk) : TextFolding.EscapeBidi(it.Name),
                                path = SafeMaskPath(it.FullPath, redactor),
                                type = it.Extension,
                                size_bytes = it.SizeBytes,
                                modified = FormatLocalIso(it.ModifiedUtcMs),
                            }).ToList(),
                        };
                }
                catch { nameFallback = null; }
            }
            return new
            {
                name_matches_instead = nameFallback,
                total_count = res.TotalCount,
                elapsed_ms = res.ElapsedMs,
                indexing = res.Indexing,
                progress = res.Progress,
                stale_pending = res.StalePending,
                skipped_no_text_layer = res.SkippedNoTextLayer,
                skipped_encrypted = res.SkippedEncrypted,
                skipped_cloud_only = res.SkippedCloudOnly,
                skipped_unsupported = res.SkippedUnsupported,
                items = res.Items.Select((it, idx) => new
                {
                    index = idx + 1,
                    name = TextFolding.EscapeBidi(it.Name),
                    path = SafeMaskPath(it.FullPath, redactor),
                    type = it.Extension,
                    size_bytes = it.SizeBytes,
                    modified = FormatLocalIso(it.ModifiedUtcMs),
                    snippet = it.Snippet,
                    is_cloud_only = it.IsCloudOnly,
                    cloud_warning = it.CloudWarning,
                }).ToList(),
            };
        }

        // ---- Serialization & Redaction Helpers

        private bool IsPrivateAnyForm(string path, out string canonicalKey)
        {
            canonicalKey = null;
            if (string.IsNullOrEmpty(path)) return false;
            if (_guard.IsPrivatePath(path, resolveLinks: true))
            {
                canonicalKey = _guard.TryCanonicalize(path, mustExist: false, out string c, out _, out _, out _) ? c : path;
                return true;
            }
            return false;
        }

        private bool IsHardlinkOfPrivateFile(string canonicalPath)
        {
            if (string.IsNullOrEmpty(canonicalPath) || _guard.PrivatePaths.Count == 0) return false;
            if (!Win32Native.TryGetVolumeGuid(canonicalPath, out string vg, out string mount)) return false;
            string fs = Win32Native.GetFileSystemName(mount);
            bool isRefs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
            bool isNtfsOrRefs = isRefs || string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase);
            if (!isNtfsOrRefs) return false;
            if (!Win32Native.TryGetFileIdBlob(canonicalPath, isRefs, out byte[] fid)) return false;
            return _index.IsAnyHardlinkPrivate(vg, fid);
        }

        private bool IsPrivateDeep(string path, out string canonicalKey)
        {
            if (IsPrivateAnyForm(path, out canonicalKey)) return true;
            if (!string.IsNullOrEmpty(path) &&
                _guard.TryCanonicalize(path, mustExist: true, out string canon, out _, out _, out _) &&
                File.Exists(canon) &&
                IsHardlinkOfPrivateFile(canon))
            {
                canonicalKey = canon;
                return true;
            }
            return false;
        }

        private object SerializePlan(
            LocalPlan plan,
            PrivacyRedactor redactor,
            IEnumerable<string> rawInputs = null,
            bool maskZipEntries = false,
            string zipKey = null)
        {
            var maskedBreakdown = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in plan.SourceBreakdown)
            {
                string key = SafeMaskPath(kv.Key, redactor);
                maskedBreakdown[key] = maskedBreakdown.TryGetValue(key, out int c) ? c + kv.Value : kv.Value;
            }

            // Pre-register any raw private input aliases so error/warning sanitization uses stable tokens
            if (rawInputs != null)
            {
                foreach (string raw in rawInputs)
                {
                    if (!string.IsNullOrWhiteSpace(raw) && IsPrivateDeep(raw, out string pk))
                        redactor.Mask(pk);
                }
            }

            var allWarnings = plan.Warnings.Select(w => redactor.SanitizeError(w, _guard)).ToList();
            foreach (string b in plan.BlockedReasons)
            {
                string sb = redactor.SanitizeError(b, _guard);
                if (!allWarnings.Contains(sb)) allWarnings.Add(sb);
            }
            if (!string.IsNullOrEmpty(plan.DriftNote))
                allWarnings.Insert(0, plan.DriftNote);
            if (plan.CreatesNewLeafFolder && !string.IsNullOrEmpty(plan.DestinationRoot))
                allWarnings.Insert(0, L.F("新規作成フォルダ: {0}", SafeMaskPath(plan.DestinationRoot, redactor)));   // L1
            if (maskedBreakdown.Count > 0)
            {
                string summary = string.Join(" / ", maskedBreakdown.OrderByDescending(kv => kv.Value).Take(5).Select(kv =>
                {
                    string lbl = kv.Key.StartsWith("#P", StringComparison.Ordinal) ? kv.Key : Path.GetFileName(kv.Key);
                    return L.English ? $"{lbl}: {kv.Value}" : $"{lbl}: {kv.Value}件";   // F26
                }));
                allWarnings.Add(L.F("元の場所の内訳: {0}", summary));   // L1
            }

            string MaskZipOrPath(string p, bool isZipEntryField)
            {
                if (string.IsNullOrEmpty(p)) return p;
                if (maskZipEntries && isZipEntryField)
                    return redactor.Mask((zipKey ?? "") + "|" + p);
                return SafeMaskPath(p, redactor);
            }

            return new
            {
                plan_id = plan.PlanId,
                confirm_token = _uiConfirmOnly ? null : plan.ConfirmToken,
                action = plan.OperationType,
                operation_type = plan.OperationType,
                can_execute = plan.CanExecute,
                total_files = plan.ActionableCount,
                actionable_count = plan.ActionableCount,
                skipped_count = plan.SkippedCount,
                blocked_count = plan.BlockedCount,
                total_bytes = plan.TotalBytes,
                // BUG-11: same-volume folder moves are O(1) renames whose size is not walked; never show "0 B".
                total_size_display = (plan.TotalBytes == 0 && plan.Items.Any(i => i.Status == "ok" && i.IsDirectory && i.IsSameVolumeMove))
                    ? "" : FormatBytesDisplay(plan.TotalBytes),
                destination_root = SafeMaskPath(plan.DestinationRoot, redactor),
                creates_new_leaf_folder = plan.CreatesNewLeafFolder,
                drift_note = plan.DriftNote,
                source_breakdown = maskedBreakdown,
                warnings = allWarnings,
                blocked_reasons = plan.BlockedReasons.Select(b => redactor.SanitizeError(b, _guard)).ToList(),
                items = plan.Items.Take(50).Select(i => new
                {
                    source = MaskZipOrPath(i.Source, plan.OperationType == "extract"),
                    destination = MaskZipOrPath(i.Destination, plan.OperationType == "extract" || plan.OperationType == "archive"),
                    kind = i.IsDirectory ? "folder" : "file",
                    is_folder = i.IsDirectory,
                    size_bytes = i.SizeBytes,
                    status = i.Status,
                    message = redactor.SanitizeError(i.Reason, _guard),
                    reason = redactor.SanitizeError(i.Reason, _guard),
                    extension_changed = i.ExtensionChanged ? (bool?)true : null,
                    has_external_links = i.HasExternalLinks ? (bool?)true : null,
                    is_cloud_only = i.IsCloudOnly ? (bool?)true : null,
                }).ToList(),
                items_truncated = plan.Items.Count > 50,
                // U4: every item for the UI's checkbox tree (Skippy strips this before the LLM sees the result).
                all_items = plan.Items.Take(5000).Select((i, idx) => new
                {
                    i = idx,
                    s = MaskZipOrPath(i.Source, plan.OperationType == "extract"),
                    d = MaskZipOrPath(i.Destination, plan.OperationType == "extract" || plan.OperationType == "archive"),
                    st = i.Status,
                    r = i.Status == "ok" ? null : redactor.SanitizeError(i.Reason, _guard),
                    dir = i.IsDirectory ? (bool?)true : null,
                    sz = i.SizeBytes,
                    b = i.Bucket,
                }).ToList(),
                total_planned_items = plan.Items.Count,
                total_items_in_plan = plan.Items.Count,
                impact = plan.Impact.Where(r => !_guard.IsPrivatePath(r.Location)).Select(r => new
                {
                    source = SafeMaskPath(r.Source, redactor),
                    location = r.Kind == "app_setting" ? r.Location : SafeMaskPath(r.Location, redactor),
                    kind = r.Kind,
                    line = r.Line > 0 ? (int?)r.Line : null,
                    inside_moved_folder = r.InsideMovedFolder,
                }).ToList(),
                impact_partial = plan.ImpactPartial,
            };
        }

        private static string FormatBytesDisplay(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }

        private string SafeMaskPath(string path, PrivacyRedactor redactor)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (IsPrivateDeep(path, out string key)) return redactor.Mask(key);
            return TextFolding.EscapeBidi(path);
        }

        private void EmitProgressShared(object rpcId, LocalOperationProgress p)
        {
            if (SendNotification == null || p == null) return;
            try
            {
                string currentFile = "";
                if (!string.IsNullOrEmpty(p.CurrentItem))
                {
                    currentFile = _guard.IsPrivatePath(p.CurrentItem, resolveLinks: true)
                        ? _redactor.Mask(p.CurrentItem)
                        : Path.GetFileName(p.CurrentItem);
                }
                string note = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    method = "notifications/progress",
                    @params = new
                    {
                        rpc_id = rpcId,
                        phase = p.Phase,
                        current = p.Done,
                        done = p.Done,
                        total = p.Total,
                        bytes_done = p.BytesDone,
                        bytes_total = p.BytesTotal,
                        current_file = currentFile,
                    },
                }, JsonOpts);
                SendNotification(note);
            }
            catch { }
        }

        internal static bool? ResolveExcludeProjectFiles(JsonElement args)
        {
            bool? excludeProj = GetNullableBool(args, "exclude_project_files");
            bool? includeProj = GetNullableBool(args, "include_project_files");
            if (!excludeProj.HasValue && includeProj.HasValue)
                excludeProj = !includeProj.Value;
            return excludeProj;
        }

        private LocalSearchQuery ParseSearchQuery(JsonElement args)
        {
            return new LocalSearchQuery
            {
                Roots = GetStringList(args, "roots"),
                Kind = GetString(args, "kind") ?? "all",
                Types = GetStringList(args, "types"),
                NameContains = GetString(args, "name_contains"),
                NamePattern = GetString(args, "name_pattern"),
                DateField = GetString(args, "date_field") ?? "modified",
                FromDate = GetString(args, "from_date"),
                ToDate = GetString(args, "to_date"),
                MinSizeBytes = GetNullableLong(args, "min_size_bytes"),
                MaxSizeBytes = GetNullableLong(args, "max_size_bytes"),
                ProjectType = GetString(args, "project_type"),
                IncludeSystem = GetBool(args, "include_system", false),
                IncludeAppsAndGames = GetBool(args, "include_apps_and_games", false),
                ExcludeProjectFiles = ResolveExcludeProjectFiles(args),
                HideProjectInteriorForAll = true,
                Sort = GetString(args, "sort") ?? "date_desc",
                Page = GetInt(args, "page", 1),
                Limit = GetInt(args, "limit", 20),
            };
        }

        private List<string> ResolveMultipleSources(JsonElement args, string listKey = "sources")
        {
            var list = GetStringList(args, listKey);
            string single = GetString(args, "source");
            if (!string.IsNullOrWhiteSpace(single)) list.Add(single);

            string snapId = GetString(args, "snapshot_id");
            var indices = GetIntList(args, "source_indices");
            if (indices.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(snapId) || !_index.TryGetSnapshot(snapId, out var snap))
                    throw new ArgumentException("検索スナップショットが期限切れです。もう一度検索を実行してください。");
                foreach (int idx in indices)
                {
                    if (idx < 1 || idx > snap.PagePaths.Count)
                        throw new ArgumentException($"行番号 {idx} は検索結果の範囲外です（1〜{snap.PagePaths.Count}）。");
                    list.Add(snap.PagePaths[idx - 1]);
                }
            }
            return list;
        }

        private string ResolvePathOrSnapshotIndex(JsonElement args)
        {
            string p = GetString(args, "path");
            if (!string.IsNullOrWhiteSpace(p)) return p;

            string snapId = GetString(args, "snapshot_id");
            int idx = GetInt(args, "source_index", 0);
            if (idx > 0 && !string.IsNullOrWhiteSpace(snapId))
            {
                if (!_index.TryGetSnapshot(snapId, out var snap))
                    throw new ArgumentException("検索スナップショットが期限切れです。もう一度検索を実行してください。");
                if (idx < 1 || idx > snap.PagePaths.Count)
                    throw new ArgumentException($"行番号 {idx} は検索結果の範囲外です（1〜{snap.PagePaths.Count}）。");
                return snap.PagePaths[idx - 1];
            }
            throw new ArgumentException("path または (snapshot_id + source_index) を指定してください。");
        }

        private static List<object> BuildToolDefinitions() => new List<object>
        {
            new
            {
                name = "get_local_index_status",
                description = "ローカルPCメタデータ＆内容インデックスの状態（件数・未反映件数・最終更新・進捗）を取得します。",
                inputSchema = new { type = "object", properties = new { } },
            },
            new
            {
                name = "refresh_local_index",
                description = "指定フォルダまたはローカルPC全体のメタデータインデックスを更新します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new { path = new { type = "string", description = "任意: 特定フォルダのみ更新する場合のローカルパス" } },
                },
            },
            new
            {
                name = "refresh_content_index",
                description = "ローカルPCの全文内容インデックス (local_content.db) を差分更新（または再構築）します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new { rebuild = new { type = "boolean", description = "true の場合は全削除して再構築" } },
                },
            },
            new
            {
                name = "search_local",
                description = "ローカルPC上のファイル・フォルダ・プロジェクトを高速検索します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        roots = new { type = "array", items = new { type = "string" } },
                        kind = new { type = "string", @enum = new[] { "all", "files", "folders", "projects" } },
                        types = new { type = "array", items = new { type = "string" } },
                        name_contains = new { type = "string", description = "Words in the file name (space = AND, | = OR, e.g. \"N2|N3|日本語\")." },
                        name_pattern = new { type = "string" },
                        date_field = new { type = "string", @enum = new[] { "modified", "created", "filename" } },
                        from_date = new { type = "string" },
                        to_date = new { type = "string" },
                        min_size_bytes = new { type = "integer" },
                        max_size_bytes = new { type = "integer" },
                        project_type = new { type = "string", description = "Filter projects by type (e.g. python, csharp, cpp). kind=projects excludes library/dataset folders unless project_type is \"library\" or \"dataset\"." },
                        include_system = new { type = "boolean" },
                        include_apps_and_games = new { type = "boolean", description = "Set true to include files inside app/game/toolchain folders (default false)." },
                        include_project_files = new { type = "boolean", description = "Set true to include files inside project folders (e.g. build outputs, project-built installers; default false)." },
                        exclude_project_files = new { type = "boolean", description = "Inverse of include_project_files; set false to search inside project folders." },
                        sort = new { type = "string", @enum = new[] { "date_desc", "date_asc", "name_asc", "name_desc", "size_desc" } },
                        page = new { type = "integer" },
                        limit = new { type = "integer" },
                    },
                },
            },
            new
            {
                name = "search_local_content",
                description = "ローカルPC上の PDF / Word / Excel / テキスト / DXF の本文を全文検索します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string", description = "検索キーワード（2文字以上の日本語・英語対応）" },
                        roots = new { type = "array", items = new { type = "string" } },
                        types = new { type = "array", items = new { type = "string" } },
                        limit = new { type = "integer" },
                    },
                    required = new[] { "query" },
                },
            },
            new
            {
                name = "list_folder",
                description = "ローカルフォルダ直下のファイル・フォルダ一覧を表示します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string" },
                        snapshot_id = new { type = "string" },
                        source_index = new { type = "integer" },
                        limit = new { type = "integer" },
                    },
                },
            },
            new
            {
                name = "get_file_info",
                description = "ローカルファイルまたはフォルダの詳細情報（作成日・更新日・サイズ・クラウド状態等）を取得します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string" },
                        snapshot_id = new { type = "string" },
                        source_index = new { type = "integer" },
                    },
                },
            },
            new
            {
                name = "plan_local_results",
                description = "検索条件に一致する全ローカルファイル／フォルダを移動・コピーする実行計画を作成します（dry-run）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        operation = new { type = "string", @enum = new[] { "move", "copy" } },
                        destination_dir = new { type = "string" },
                        group_by = new { type = "string", @enum = new[] { "none", "alpha", "created_year", "created_year_month", "modified_year", "modified_year_month", "type", "year_type", "project_type" } },
                        conflict_mode = new { type = "string", @enum = new[] { "rename", "skip_duplicates", "preserve_folders" } },
                        snapshot_id = new { type = "string" },
                        roots = new { type = "array", items = new { type = "string" } },
                        kind = new { type = "string" },
                        types = new { type = "array", items = new { type = "string" } },
                        name_contains = new { type = "string", description = "Words in the file name (space = AND, | = OR)." },
                        name_pattern = new { type = "string" },
                        date_field = new { type = "string" },
                        from_date = new { type = "string" },
                        to_date = new { type = "string" },
                    },
                    required = new[] { "destination_dir" },
                },
            },
            new
            {
                name = "plan_organize",
                description = "複数の振り分け先（バケット）を 1 つの計画にまとめます（例: C++ は Code/Cpp、Python は Code/Python、古い zip は Archive/2025）。1 回の承認で実行し、1 回の「元に戻す」で全部戻せます。"
                    + "各バケットは sources（アプリからは source_indices の行番号）と、destination_dir または整理プロファイルの profile_destination（+ language / year）を持ちます。operation は全バケット共通（move か copy）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        operation = new { type = "string", @enum = new[] { "move", "copy" } },
                        conflict_mode = new { type = "string" },
                        buckets = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    name = new { type = "string" },
                                    sources = new { type = "array", items = new { type = "string" } },
                                    destination_dir = new { type = "string" },
                                    profile_destination = new { type = "string" },
                                    language = new { type = "string" },
                                    year = new { type = "string" },
                                    group_by = new { type = "string" },
                                    conflict_mode = new { type = "string", @enum = new[] { "rename", "skip_duplicates", "preserve_folders", "keep_parent_folder" } },
                                },
                            },
                        },
                    },
                    required = new[] { "buckets" },
                },
            },
            new
            {
                name = "plan_move",
                description = "指定したファイル／フォルダ（または検索結果の番号）を別フォルダへ移動する実行計画を作成します（dry-run）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        sources = new { type = "array", items = new { type = "string" } },
                        snapshot_id = new { type = "string" },
                        source_indices = new { type = "array", items = new { type = "integer" } },
                        destination_dir = new { type = "string" },
                        group_by = new { type = "string" },
                        conflict_mode = new { type = "string" },
                    },
                    required = new[] { "destination_dir" },
                },
            },
            new
            {
                name = "plan_copy",
                description = "指定したファイル／フォルダ（または検索結果の番号）を別フォルダへコピーする実行計画を作成します（dry-run）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        sources = new { type = "array", items = new { type = "string" } },
                        snapshot_id = new { type = "string" },
                        source_indices = new { type = "array", items = new { type = "integer" } },
                        destination_dir = new { type = "string" },
                        group_by = new { type = "string" },
                        conflict_mode = new { type = "string" },
                    },
                    required = new[] { "destination_dir" },
                },
            },
            new
            {
                name = "plan_create_folder",
                description = "新しいフォルダを作成する実行計画を作成します（dry-run）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string" },
                        paths = new { type = "array", items = new { type = "string" } },
                    },
                },
            },
            new
            {
                name = "plan_rename",
                description = "ファイル／フォルダの名前変更（単体・一括）の実行計画を作成します（dry-run）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        source = new { type = "string" },
                        new_name = new { type = "string" },
                        renames = new { type = "array", items = new { type = "object", properties = new { source = new { type = "string" }, new_name = new { type = "string" } } } },
                        preserve_extension = new { type = "boolean" },
                    },
                },
            },
            new
            {
                name = "plan_recycle",
                description = "不要ファイル・重複コピー・空フォルダを Windows ごみ箱へ移動する実行計画を作成します（完全削除はしません）。find_duplicates の duplicate_snapshot_id を渡すと原本を SHA-256 照合で保護しながら重複コピーだけを一括計画できます。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        targets = new { type = "array", items = new { type = "string" } },
                        snapshot_id = new { type = "string" },
                        source_indices = new { type = "array", items = new { type = "integer" } },
                        duplicate_snapshot_id = new { type = "string", description = "find_duplicates が返した snapshot ID。各グループの推奨原本を自動で keep_paths にして重複コピーだけを計画します。" },
                        group_indices = new { type = "array", items = new { type = "integer" }, description = "duplicate_snapshot_id 使用時に対象を特定グループ番号（1始まり）へ絞る（省略時は全グループ）" },
                        folder_prefix = new { type = "string", description = "duplicate_snapshot_id 使用時に指定フォルダ配下の重複コピーだけに絞る" },
                        keep_paths = new { type = "array", items = new { type = "string" } },
                        empty_folders_only = new { type = "boolean" },
                        root = new { type = "string" },
                        allow_build_outputs = new { type = "boolean", description = "ユーザーが再生成できるビルド出力フォルダ（dist/build/bin/obj/Executable 等）の削除を明示したときだけ true" },
                    },
                },
            },
            new
            {
                name = "plan_archive",
                description = "指定したファイル／フォルダを ZIP 圧縮する実行計画を作成します（dry-run）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        sources = new { type = "array", items = new { type = "string" } },
                        snapshot_id = new { type = "string" },
                        source_indices = new { type = "array", items = new { type = "integer" } },
                        destination_zip = new { type = "string" },
                    },
                    required = new[] { "destination_zip" },
                },
            },
            new
            {
                name = "plan_extract",
                description = "ZIP ファイルを安全に展開する実行計画を作成します（Zip-Slip/文字化け/MotW 保護）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        zip_path = new { type = "string" },
                        destination_dir = new { type = "string" },
                        confirm_large_count = new { type = "boolean" },
                    },
                    required = new[] { "zip_path", "destination_dir" },
                },
            },
            new
            {
                name = "update_references",
                description = "完了した移動・名前変更の後、古いパスを参照しているファイル・ショートカット・設定を新しいパスに書き換えます（バックアップ付き、元に戻すで復元）。UI からのみ呼び出されます。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        op_id = new { type = "string" },
                        confirm_token = new { type = "string" },
                    },
                    required = new[] { "op_id", "confirm_token" },
                },
            },
            new
            {
                name = "execute_plan",
                description = "承認済みの実行計画 (plan_id + confirm_token) を実行します。UI からのみ呼び出されます。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        plan_id = new { type = "string" },
                        confirm_token = new { type = "string" },
                        excluded_indices = new { type = "array", items = new { type = "integer" }, description = "UI でチェックを外した項目の番号" },
                    },
                    required = new[] { "plan_id", "confirm_token" },
                },
            },
            new
            {
                name = "undo_operation",
                description = "直近のファイル操作を安全に元に戻します（LIFO 順・ごみ箱経由）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        op_id = new { type = "string" },
                        confirm_permanent_copy_undo = new { type = "boolean" },
                    },
                },
            },
            new
            {
                name = "list_recent_operations",
                description = "最近のローカルファイル操作履歴（元に戻す対象の確認用）を一覧表示します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new { limit = new { type = "integer" } },
                },
            },
            new
            {
                name = "analyze_disk_usage",
                description = "指定フォルダ配下の容量内訳（ディスク実占有容量・論理サイズ・上位フォルダ・拡張子別内訳と圧縮効果目安・最大ファイル）を分析します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        root = new { type = "string" },
                        depth = new { type = "integer" },
                        top_files = new { type = "integer" },
                    },
                    required = new[] { "root" },
                },
            },
            new
            {
                name = "find_duplicates",
                description = "SHA-256 で内容が完全一致する重複ファイルを検出し、削除候補と節約可能容量・duplicate_snapshot_id を報告します（ハードリンク除外）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        roots = new { type = "array", items = new { type = "string" } },
                        min_size_bytes = new { type = "integer" },
                        types = new { type = "array", items = new { type = "string" } },
                        limit = new { type = "integer" },
                        time_budget_sec = new { type = "integer", description = "既定 25 秒。超えると残りの小さいファイルは確認せず complete=false で返します（0 = 上限なし）" },
                        include_projects_and_apps = new { type = "boolean", description = "既定 false（プロジェクト／アプリ／ビルド出力内を除外して件数を報告）。そのフォルダ内の重複も調べる場合は true" },
                    },
                },
            },
            new
            {
                name = "run_pipeline",
                description = "多段フィルタ（重複除去 → 特徴の読み取り → 順番に条件で絞り込み）を任意のファイル種類に実行します（読み取りのみ）。"
                    + "action=list で保存済みパイプライン一覧、run で実行（preset または spec/stages と roots）、refine で run_id の結果の条件だけ変えて約 1 秒で再計算。"
                    + "stages ではサイズ・名前・画像サイズや単純な本文キーワード（require_any / require_all / exclude_any）、classify_buckets を使えます。ファイルの本文は返しません。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        action = new { type = "string", description = "list | run | refine" },
                        preset = new { type = "string" },
                        roots = new { type = "array", items = new { type = "string" } },
                        run_id = new { type = "string" },
                        spec = new { type = "object" },
                        stages = new { type = "array", items = new { type = "object" } },
                        append_stages = new { type = "array", items = new { type = "object" } },
                        classify_buckets = new { type = "array", items = new { type = "object" }, description = "Bucket rules for organizing into subfolders: [{\"name\": \"N1\", \"match_any\": [\"N1\", \"1級\"]}, ...]" },
                        types = new { type = "array", items = new { type = "string" }, description = "Shorthand for spec.source.types (e.g. [\"PDF\", \"DOCX\", \"XLSX\"])" },
                        require_any = new { type = "array", items = new { type = "string" }, description = "Shorthand keyword stage (matches filename/path or extracted text; up to 50 keywords)" },
                        time_budget_sec = new { type = "integer", description = "Overall time limit in seconds (default 45, max 180)" },
                        sample_limit = new { type = "integer" },
                    },
                },
            },
            new
            {
                name = "plan_pipeline_output",
                description = "run_pipeline の run_id の結果から出力の実行計画を作ります（dry-run、実行は UI のボタンのみ）。"
                    + "output_mode=report_only: 一致したファイルの一覧 CSV（UTF-8 BOM）を destination_dir に保存。"
                    + "split_batches: N 個のフォルダ（<stem>_batch_k_of_N）に均等にコピー / 移動し一覧 CSV も作成。"
                    + "organize_files: classify_buckets / group_by（type / alpha / modified_year 等）/ profile_destination で整理し一覧 CSV も作成。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        run_id = new { type = "string" },
                        output_mode = new { type = "string", description = "report_only | split_batches | organize_files（assemble_pdf は準備中）" },
                        destination_dir = new { type = "string" },
                        profile_destination = new { type = "string", description = "organize_files: 整理プロファイルの移動先名（省略時は destination_dir を使用）" },
                        values = new { type = "object", description = "organize_files: profile_destination 用の変数（year, language 等）" },
                        group_by = new { type = "string", description = "organize_files: bucket（既定）| none | type | alpha | created_year | modified_year | modified_year_month | year_type" },
                        unbucketed_folder = new { type = "string", description = "organize_files: どのバケットにも入らないファイルのフォルダ名（既定: その他）" },
                        output_stem = new { type = "string" },
                        split_batches = new { type = "integer", description = "split_batches のときのフォルダ数（2〜20）" },
                        operation = new { type = "string", description = "split_batches / organize_files: copy（既定）| move" },
                        write_index_csv = new { type = "boolean" },
                        conflict_mode = new { type = "string", description = "rename（同名なら別名）または省略（同名があれば止める）" },
                    },
                    required = new[] { "run_id" },
                },
            },
            new
            {
                name = "find_orphan_scripts",
                description = "プロジェクト外の Python スクリプトの import 行を全件読み、孤立（どこからも import されていない・スクリプト群に属さない）ファイルを1回で判定します。status: orphan / imported / script_group / unknown。返った index は plan_move の source_indices に使えます。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        roots = new { type = "array", items = new { type = "string" } },
                        limit = new { type = "integer" },
                        include_script_groups = new { type = "boolean", description = "true: imported / script_group の行も返す" },
                    },
                },
            },
            new
            {
                name = "grep_local_files",
                description = "テキスト・コードファイル（.py .cs .cpp .json .md .txt .iss 等、2MB 以下）の中身を直接検索します。内容インデックス対象外（.py/.cs 等）の検索はこれを使ってください。非公開フォルダ・クラウド専用ファイルは読みません。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        pattern = new { type = "string" },
                        roots = new { type = "array", items = new { type = "string" } },
                        regex = new { type = "boolean" },
                        case_sensitive = new { type = "boolean" },
                        types = new { type = "array", items = new { type = "string" } },
                        max_hits = new { type = "integer" },
                        group_by_project = new { type = "boolean", description = "true: 1 row per project/folder that contains matching files (no code lines). Use it to find projects by topic or library, e.g. pattern \"cv2|opencv|torchvision|ultralytics|yolo|paddle|tesseract\" with regex: true." },
                    },
                    required = new[] { "pattern" },
                },
            },
            new
            {
                name = "tag_files",
                description = "このPC のファイル・フォルダにタグを付けます（remove=true で外す）。タグはファイルを移動・名前変更しても付いたままです（同じドライブ内）。ファイル自体は変更しません。",
                inputSchema = new { type = "object", properties = new {
                    paths = new { type = "array", items = new { type = "string" } },
                    source_indices = new { type = "array", items = new { type = "integer" } },
                    tags = new { type = "array", items = new { type = "string" } },
                    remove = new { type = "boolean" } }, required = new[] { "tags" } },
            },
            new
            {
                name = "list_tags",
                description = "このPC で使われているタグと件数を返します（読み取りのみ）。",
                inputSchema = new { type = "object", properties = new { } },
            },
            new
            {
                name = "search_tags",
                description = "指定したタグがすべて付いたファイルを、検索結果と同じ形式（ページ付き）で返します。コピーを作らずに「旅行 2026」と「写真」の両方に属するファイルを一覧できます（読み取りのみ）。",
                inputSchema = new { type = "object", properties = new {
                    tags = new { type = "array", items = new { type = "string" } },
                    name_contains = new { type = "string" },
                    page = new { type = "integer" }, limit = new { type = "integer" } }, required = new[] { "tags" } },
            },
            new
            {
                name = "get_dashboard",
                description = "整理の概要（受信箱の未整理ファイル数、古い版のグループ数、空フォルダ数、ルール待ちのファイル数、本文インデックス未反映数、今日の操作数）を返します（読み取りのみ・件数だけ）。",
                inputSchema = new { type = "object", properties = new { } },
            },
            new
            {
                name = "suggest_sorting",
                description = "未整理ファイルと、それぞれの移動先の提案・理由（ルール／内容／種類）を返します（読み取りのみ）。whole_pc: true でインデックス済みの PC 全体（既整理の移動先・プロジェクト内・保護フォルダを除く）の未整理ファイルを横断検出します。",
                inputSchema = new { type = "object", properties = new { folders = new { type = "array", items = new { type = "string" } }, limit = new { type = "integer" }, include_subfolders = new { type = "boolean" }, whole_pc = new { type = "boolean", description = "Scan all indexed PC roots/drives for loose unorganized files outside projects & already-organized profile destinations" } } },
            },
            new
            {
                name = "read_for_names",
                description = "名前を付けるために、各ファイルのはじめの文字を返します（画面のボタン専用・読み取りのみ）。",
                inputSchema = new { type = "object", properties = new { paths = new { type = "array", items = new { type = "string" } }, max_chars = new { type = "integer" }, recognized = new { type = "array", items = new { type = "object" }, description = "画面で読み取った写真の文字（path, text）。ファイルの文字と同じ確認をして返します" } }, required = new[] { "paths" } },
            },
            new
            {
                name = "find_similar_photos",
                description = "よく似た写真（連写・保存し直したもの）をまとめて返します（画面のボタン専用・読み取りのみ）。",
                inputSchema = new { type = "object", properties = new { roots = new { type = "array", items = new { type = "string" } }, include_subfolders = new { type = "boolean" }, limit = new { type = "integer" }, time_budget_sec = new { type = "integer" } } },
            },
            new
            {
                name = "plan_photos",
                description = "写真と動画を撮影日ごとの年・月のフォルダに整理する計画を作成します（画面のボタン専用・dry-run）。",
                inputSchema = new { type = "object", properties = new { folder = new { type = "string" }, include_subfolders = new { type = "boolean" }, destination = new { type = "string" }, layout = new { type = "string", description = "month（既定）| year" }, operation = new { type = "string", description = "move（既定）| copy" } }, required = new[] { "folder", "destination" } },
            },
            new
            {
                name = "list_rules",
                description = "保存済みの整理ルール（例: Downloads の週次整理）と、それぞれ今整理できるファイルの件数を返します（読み取りのみ）。",
                inputSchema = new { type = "object", properties = new { } },
            },
            new
            {
                name = "plan_rule",
                description = "保存済みの整理ルールから、通常どおり確認してから実行する計画を作ります（自動実行はしません）。",
                inputSchema = new { type = "object", properties = new { name = new { type = "string" } }, required = new[] { "name" } },
            },
            new
            {
                name = "list_operations",
                description = "これまでに実行したファイル操作（移動・コピー・名前変更・ごみ箱など）の履歴を新しい順に返します。query でファイル名・パスを検索すると「foo.pdf はどこへ移動した？」に答えられます。各操作に can_undo（今すぐ元に戻せるか）を含みます（読み取りのみ。元に戻す操作自体は画面のボタンから）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string" },
                        limit = new { type = "integer" },
                    },
                },
            },
            new
            {
                name = "find_versions",
                description = "同じフォルダ内の古い版・コピー（v1/v2/final、(1)、のコピー、_backup_日付 フォルダ）と、展開済みフォルダの横にある zip を見つけます。各グループで最新を keep、それ以外を older として返します（読み取りのみ）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        roots = new { type = "array", items = new { type = "string" } },
                        limit = new { type = "integer" },
                    },
                },
            },
            new
            {
                name = "find_cleanup_candidates",
                description = "整理・削除候補（ダウンロード済みインストーラー、展開済みZIP、空フォルダ、古い一時ログ）を一覧提案します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        roots = new { type = "array", items = new { type = "string" } },
                        old_temp_days = new { type = "integer" },
                    },
                },
            },
            new
            {
                name = "compare_folders",
                description = "2つのローカルフォルダを比較し、片方のみのファイルやサイズ・内容が異なるファイルを一覧表示します。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        folder_a = new { type = "string" },
                        folder_b = new { type = "string" },
                        compare_hash = new { type = "boolean" },
                    },
                    required = new[] { "folder_a", "folder_b" },
                },
            },
            new
            {
                name = "read_text_preview",
                description = "ローカルのテキスト／設定／ログファイルの先頭を安全にプレビューします（機密ファイル・秘密鍵は自動ブロック）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        path = new { type = "string" },
                        snapshot_id = new { type = "string" },
                        source_index = new { type = "integer" },
                        max_bytes = new { type = "integer" },
                    },
                },
            },
        };

        private static string FormatLocalIso(long unixMs)
        {
            if (unixMs <= 0) return "";
            try { return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture); }
            catch { return ""; }
        }

        private static object ExtractId(JsonElement root)
        {
            if (!root.TryGetProperty("id", out var el)) return null;
            switch (el.ValueKind)
            {
                case JsonValueKind.Number:
                    return el.TryGetInt64(out long l) ? (object)l : el.GetDouble();
                case JsonValueKind.String:
                    return el.GetString();
                default:
                    return null;
            }
        }

        private static string BuildResultResponse(object id, object result) =>
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOpts);

        private static string BuildErrorResponse(object id, int code, string message) =>
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, JsonOpts);

        private static object MakeToolError(string message) => new
        {
            content = new object[] { new { type = "text", text = JsonSerializer.Serialize(new { error = message }, JsonOpts) } },
            isError = true,
        };

        private static string GetString(JsonElement args, string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;

        private static List<string> GetStringList(JsonElement args, string key)
        {
            var list = new List<string>();
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var item in el.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    list.Add(item.GetString());
            return list;
        }

        private static List<int> GetIntList(JsonElement args, string key)
        {
            var list = new List<int>();
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var item in el.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int v))
                    list.Add(v);
            return list;
        }

        private static int GetInt(JsonElement args, string key, int def) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
                ? v : def;

        private static long? GetNullableLong(JsonElement args, string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)
                ? (long?)v : null;

        private static bool GetBool(JsonElement args, string key, bool def) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
                ? el.GetBoolean() : def;

        private static bool? GetNullableBool(JsonElement args, string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
                ? (bool?)el.GetBoolean() : null;

        public void Dispose()
        {
            try { _bgCts?.Cancel(); } catch { }
            // M4: Dispose can run before initialization finished (components still null): what it still makes has to be closed too.
            try { _initTask?.Wait(TimeSpan.FromSeconds(20)); } catch { }
            _pipelines?.Dispose();
            _content?.Dispose();
            _planner?.Dispose();
            _index?.Dispose();
            _bgCts?.Dispose();
        }
    }
}
