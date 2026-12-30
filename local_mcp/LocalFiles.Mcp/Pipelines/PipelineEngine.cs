using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Pipeline guide v3 §4.3 (Phase 1): run_pipeline list / run / refine.
    /// Stage 0 discovery + guards → Stage 1 SHA-256 dedup (same hash helpers as find_duplicates) → Stage 2 adapters
    /// → Stage 3 ordered funnel. Read-only for user files; facts and text go to a local checkpoint for fast refines.
    /// </summary>
    public sealed class PipelineEngine : IDisposable
    {
        public const int MaxCandidates = 50000;
        public const int MinCloudKeywordLength = 2;
        public const int MaxCloudKeywordsPerList = 50;
        public const int MaxCloudBuckets = 20;
        public const int MaxCloudRefinesPerRun = 5;
        public const int DefaultTimeBudgetSec = 45;
        public const int MaxTimeBudgetSec = 180;

        private static readonly HashSet<string> AllowedTopLevelArgs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "action", "preset", "spec", "roots", "types", "name_contains", "stages", "append_stages",
            "classify_buckets", "require_any", "require_all", "exclude_any", "run_id", "sample_limit",
            "time_budget_sec", "content_blind",
        };

        private static readonly HashSet<string> TextCapableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PDF", "DOCX", "PPTX", "ODT", "ODS", "ODP", "XLSX", "XLSM", "XLS", "DXF",
        };
        /// <summary>Files whose text the adapters read: the rest is left out early when only the text decides.</summary>
        private static bool IsTextCapable(string extUpper) => TextCapableExtensions.Contains(extUpper) || TextCodePipelineAdapter.Reads(extUpper);

        internal static Action<string> OnFullHashForTest;   // null outside unit tests
        internal static Action<string> OnStage2OpenForTest; // null outside unit tests
        private readonly LocalPathGuard _guard;
        private readonly LocalIndexService _index;           // may be null (tests): then a live walk finds the files
        private readonly LocalAnalysisService _analysis;
        private readonly PipelineCheckpointStore _store;
        private readonly PipelinePresetStore _presets;
        private readonly LocalContentIndexService _content;  // optional: enables Stage 0.5 FTS pre-filter (Phase 2.6)
        private readonly SandboxedExtractClient _extractor;
        private readonly bool _ownsExtractor;
        private readonly PdfPigPipelineAdapter _pdfAdapter;

        public PipelineEngine(LocalPathGuard guard, LocalIndexService index, LocalAnalysisService analysis,
            PipelineCheckpointStore store, PipelinePresetStore presets,
            SandboxedExtractClient extractor = null, bool ownsExtractor = false, int pdfTimeoutMs = 30_000,
            LocalContentIndexService content = null)
        {
            _guard = guard; _index = index; _analysis = analysis; _store = store; _presets = presets;
            _content = content;
            _ownsExtractor = extractor == null || ownsExtractor;
            _extractor = extractor ?? new SandboxedExtractClient();
            _pdfAdapter = new PdfPigPipelineAdapter(_extractor, pdfTimeoutMs);
        }

        public void Dispose()
        {
            if (_ownsExtractor) _extractor?.Dispose();
        }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        public object Handle(JsonElement args, bool contentBlind, Action<string, int, int> progress, CancellationToken ct)
        {
            string action = (Str(args, "action") ?? "run").Trim().ToLowerInvariant();
            int sampleLimit = Math.Max(1, Math.Min(200, Int(args, "sample_limit") ?? 30));
            switch (action)
            {
                case "list":
                    return new
                    {
                        ok = true,
                        presets = _presets.All().Select(p => new
                        {
                            name = p.Spec.Name,
                            description = p.Spec.Description,
                            unit = p.Spec.Unit,
                            types = p.Spec.Source?.Types ?? new List<string>(),
                            builtin = p.BuiltIn,
                        }).ToList(),
                    };
                case "run":
                    return Run(args, contentBlind, sampleLimit, progress, ct);
                case "refine":
                    return Refine(args, contentBlind, sampleLimit);
                default:
                    throw new ArgumentException(L.T("action は list / run / refine のいずれかです。"));
            }
        }

        // ---- spec building and the anti-oracle guard

        /// <summary>The preset (if any) with the call's overrides on top. Returns which parts came from the call.</summary>
        internal PipelineSpec BuildSpec(JsonElement args, out List<PipelineStage> callStages, out List<PipelineBucket> callBuckets)
        {
            callStages = null; callBuckets = null;
            if (args.ValueKind == JsonValueKind.Object)
            {
                var unknownTop = new List<string>();
                foreach (var prop in args.EnumerateObject())
                    if (!AllowedTopLevelArgs.Contains(prop.Name)) unknownTop.Add(prop.Name);
                if (unknownTop.Count > 0)
                    throw new ArgumentException(L.F("run_pipeline に未対応の引数があります: {0}（stages / spec.source / classify_buckets を使用してください）。", string.Join(", ", unknownTop)));
            }
            string presetName = Str(args, "preset");
            PipelineSpec spec;
            bool explicitMetadataOnly = false, callTypes = false, callName = false;
            if (!string.IsNullOrWhiteSpace(presetName))
            {
                var p = _presets.Get(presetName) ?? throw new ArgumentException(L.F("パイプライン「{0}」はありません。action=\"list\" で一覧を確認してください。", presetName));
                spec = JsonSerializer.Deserialize<PipelineSpec>(JsonSerializer.Serialize(p));   // deep copy
                explicitMetadataOnly = true;
            }
            else spec = new PipelineSpec();

            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("spec", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                var over = JsonSerializer.Deserialize<PipelineSpec>(s.GetRawText(), JsonOpts);
                if (s.TryGetProperty("source", out var sSrc) && sSrc.ValueKind == JsonValueKind.Object && over.Source != null)
                {
                    if (spec.Source == null) spec.Source = new PipelineSource();
                    if (sSrc.TryGetProperty("roots", out _)) spec.Source.Roots = over.Source.Roots ?? new List<string>();
                    callTypes = sSrc.TryGetProperty("types", out _);
                    callName = sSrc.TryGetProperty("name_contains", out _);
                    if (sSrc.TryGetProperty("types", out _)) spec.Source.Types = over.Source.Types ?? new List<string>();
                    if (sSrc.TryGetProperty("name_contains", out _)) spec.Source.NameContains = over.Source.NameContains;
                    if (sSrc.TryGetProperty("exclude_filename_keywords", out _)) spec.Source.ExcludeFilenameKeywords = over.Source.ExcludeFilenameKeywords ?? new List<string>();
                    if (sSrc.TryGetProperty("date_field", out _)) spec.Source.DateField = over.Source.DateField;
                    if (sSrc.TryGetProperty("from_date", out _)) spec.Source.FromDate = over.Source.FromDate;
                    if (sSrc.TryGetProperty("to_date", out _)) spec.Source.ToDate = over.Source.ToDate;
                    if (sSrc.TryGetProperty("min_size_bytes", out _)) spec.Source.MinSizeBytes = over.Source.MinSizeBytes;
                    if (sSrc.TryGetProperty("max_size_bytes", out _)) spec.Source.MaxSizeBytes = over.Source.MaxSizeBytes;
                    if (sSrc.TryGetProperty("include_project_files", out _)) spec.Source.IncludeProjectFiles = over.Source.IncludeProjectFiles;
                    // skip_cloud_only is not settable: opening an online-only OneDrive file downloads it (never-hydrate rule).
                }
                if (s.TryGetProperty("deduplicate", out var sDedup) && sDedup.ValueKind == JsonValueKind.Object && over.Deduplicate != null)
                {
                    if (spec.Deduplicate == null) spec.Deduplicate = new PipelineDedup();
                    if (sDedup.TryGetProperty("mode", out _)) spec.Deduplicate.Mode = over.Deduplicate.Mode;
                    if (sDedup.TryGetProperty("canonical", out _)) spec.Deduplicate.Canonical = over.Deduplicate.Canonical;
                }
                if (s.TryGetProperty("unit", out _)) spec.Unit = over.Unit;
                if (s.TryGetProperty("metadata_only", out _)) { spec.MetadataOnly = over.MetadataOnly; explicitMetadataOnly = true; }
                if (s.TryGetProperty("normalize", out _)) spec.Normalize = over.Normalize ?? new PipelineNormalize();
                if (s.TryGetProperty("stages", out _)) { spec.Stages = over.Stages ?? new List<PipelineStage>(); callStages = spec.Stages; }
                if (s.TryGetProperty("classify_buckets", out _)) { spec.ClassifyBuckets = over.ClassifyBuckets ?? new List<PipelineBucket>(); callBuckets = spec.ClassifyBuckets; }
                if (!string.IsNullOrWhiteSpace(over.Name) && string.IsNullOrWhiteSpace(presetName)) spec.Name = over.Name;
            }
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("stages", out var st) && st.ValueKind == JsonValueKind.Array)
            {
                spec.Stages = JsonSerializer.Deserialize<List<PipelineStage>>(st.GetRawText(), JsonOpts) ?? new List<PipelineStage>();
                callStages = spec.Stages;
            }
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("append_stages", out var ast) && ast.ValueKind == JsonValueKind.Array)
            {
                var extra = JsonSerializer.Deserialize<List<PipelineStage>>(ast.GetRawText(), JsonOpts) ?? new List<PipelineStage>();
                if (extra.Count > 0)
                {
                    if (spec.Stages == null) spec.Stages = new List<PipelineStage>();
                    spec.Stages.AddRange(extra);
                    if (callStages == null) callStages = new List<PipelineStage>(extra);
                    else callStages = callStages.Concat(extra).ToList();
                }
            }
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("classify_buckets", out var cb) && cb.ValueKind == JsonValueKind.Array)
            {
                spec.ClassifyBuckets = JsonSerializer.Deserialize<List<PipelineBucket>>(cb.GetRawText(), JsonOpts) ?? new List<PipelineBucket>();
                callBuckets = spec.ClassifyBuckets;
            }
            // Lift top-level shorthand filters (types, name_contains, require_any, require_all, exclude_any) so a
            // model's filter is NEVER silently dropped! They replace what the preset says; spec.source of the same call wins.
            var topTypes = StrList(args, "types");
            if (spec.Source == null) spec.Source = new PipelineSource();
            if (topTypes.Count > 0 && (!callTypes || spec.Source.Types == null || spec.Source.Types.Count == 0))
                spec.Source.Types = topTypes;
            string topName = Str(args, "name_contains");
            if (!string.IsNullOrWhiteSpace(topName) && (!callName || string.IsNullOrWhiteSpace(spec.Source.NameContains)))
                spec.Source.NameContains = topName;
            var topReqAny = StrList(args, "require_any");
            var topReqAll = StrList(args, "require_all");
            var topExAny = StrList(args, "exclude_any");
            if (topReqAny.Count > 0 || topReqAll.Count > 0 || topExAny.Count > 0)
            {
                var synth = new PipelineStage
                {
                    Name = "keywords",
                    Label = L.T("キーワード一致"),
                    RequireAny = topReqAny.Count > 0 ? topReqAny : null,
                    RequireAll = topReqAll.Count > 0 ? topReqAll : null,
                    ExcludeAny = topExAny.Count > 0 ? topExAny : null,
                };
                if (spec.Stages == null) spec.Stages = new List<PipelineStage>();
                spec.Stages.Add(synth);
                if (callStages == null) callStages = new List<PipelineStage> { synth };
                else callStages = callStages.Concat(new[] { synth }).ToList();
            }
            var roots = StrList(args, "roots");
            if (roots.Count > 0) spec.Source.Roots = roots;
            spec.Unit = string.IsNullOrWhiteSpace(spec.Unit) ? "file" : spec.Unit.Trim().ToLowerInvariant();
            if (spec.Unit != "file" && spec.Unit != "sheet" && spec.Unit != "page")
                throw new ArgumentException(L.F("unit「{0}」はまだ使えません（file / sheet / page）。", spec.Unit));
            // Auto-detect whether file bodies/headers must be opened; if explicit metadata-only stages are given
            // (and no content/PDF/inspection stage or bucket), skip heavy body extraction.
            bool needsInspection = spec.Unit == "page" || spec.Unit == "sheet"
                || (spec.Stages?.Any(x => x.HasContentPredicate || x.HasPdfPredicate || x.HasInspectionPredicate) ?? false)
                || (spec.ClassifyBuckets?.Count > 0);
            if (needsInspection)
                spec.MetadataOnly = false;
            else if (!explicitMetadataOnly && (spec.Stages?.Count > 0))
                spec.MetadataOnly = true;
            return spec;
        }

        /// <summary>
        /// Tracker N.1 anti-oracle rule: with content_blind (cloud models), saved presets, metadata/structural filters,
        /// and simple literal text keywords (require_any / require_all / exclude_any / classify_buckets, like
        /// search_local_content) are allowed — with length (&gt;= 2 chars), count (&lt;= MaxCloudKeywordsPerList = 50 per list, &lt;= MaxCloudBuckets = 20 buckets), and per-run refine-cap guards
        /// to prevent character-by-character probing. Sheet-name, formula, non-empty-text, and regex content rules stay local.
        /// </summary>
        internal static void CheckStages(PipelineSpec spec, List<PipelineStage> callStages, List<PipelineBucket> callBuckets, bool contentBlind)
        {
            foreach (var st in spec.Stages ?? new List<PipelineStage>())
            {
                if (st.Unknown != null && st.Unknown.Count > 0)
                    throw new ArgumentException(L.F("ステージ「{0}」の条件 {1} はまだ使えません（Phase 1）。", st.Name ?? "?", string.Join(", ", st.Unknown.Keys)));
                if (!string.IsNullOrEmpty(st.FilenameRegex))
                {
                    try { _ = new Regex(st.FilenameRegex, RegexOptions.None, TimeSpan.FromMilliseconds(200)); }
                    catch (ArgumentException) { throw new ArgumentException(L.F("ステージ「{0}」の filename_regex が正しくありません。", st.Name ?? "?")); }
                }
            }
            if (!contentBlind) return;
            if (callStages?.Any(x => x.HasLocalOnlyContentPredicate) ?? false)
                throw new UnauthorizedAccessException(L.T("本文非送信モード: クラウドのモデルはシート名（xlsx_sheet_any）・数式・本文有無などの内部構造条件を自分で指定できません。"
                    + "保存済みのパイプライン（action=\"list\"）、単純な本文キーワード（require_any / require_all / exclude_any）、またはローカルモデル・画面から設定してください。"));
            void CheckKeywords(List<string> list)
            {
                if (list == null || list.Count == 0) return;
                if (list.Count > MaxCloudKeywordsPerList)
                    throw new UnauthorizedAccessException(L.F("本文非送信モード: 1 つの条件に指定できる本文キーワードは最大 {0} 個までです。", MaxCloudKeywordsPerList));
                foreach (string k in list)
                {
                    string stripped = Regex.Replace(k ?? "", @"\s+", "");
                    if (stripped.Length < MinCloudKeywordLength)
                        throw new UnauthorizedAccessException(L.F("本文非送信モード: 本文キーワードは {0} 文字以上にしてください（1 文字ずつの探索はできません）。", MinCloudKeywordLength));
                }
            }
            foreach (var st in callStages ?? new List<PipelineStage>())
            {
                CheckKeywords(st.RequireAny);
                CheckKeywords(st.RequireAll);
                CheckKeywords(st.ExcludeAny);
            }
            if (callBuckets != null && callBuckets.Count > 0)
            {
                if (callBuckets.Count > MaxCloudBuckets)
                    throw new UnauthorizedAccessException(L.F("本文非送信モード: classify_buckets は最大 {0} 個までです。", MaxCloudBuckets));
                foreach (var b in callBuckets) CheckKeywords(b?.MatchAny);
            }
        }

        // ---- run

        private object Run(JsonElement args, bool contentBlind, int sampleLimit, Action<string, int, int> progress, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var spec = BuildSpec(args, out var callStages, out var callBuckets);
            CheckStages(spec, callStages, callBuckets, contentBlind);
            if (spec.Source.Roots == null || spec.Source.Roots.Count == 0)
            {
                var defaultRoots = _index?.GetDefaultScanRoots();
                if (defaultRoots != null && defaultRoots.Count > 0)
                    spec.Source.Roots = defaultRoots;
                else
                    throw new ArgumentException(L.T("roots（対象フォルダ）を指定してください。"));
            }

            // Stage 0: discovery + guards
            var meta = new Dictionary<string, long>();
            var roots = new List<string>();
            foreach (string raw in spec.Source.Roots)
            {
                string expanded = Environment.ExpandEnvironmentVariables(raw ?? "");
                if (RuleMatcher.IsNetworkPath(expanded)) throw new ArgumentException(L.F("ネットワーク上のフォルダは対象にできません: {0}", raw));
                if (!_guard.TryCanonicalize(expanded, true, out string canon, out _, out _, out string err))
                    throw new ArgumentException(err ?? L.F("フォルダが見つかりません: {0}", raw));
                if (_guard.IsPrivatePath(canon, resolveLinks: true)) throw new UnauthorizedAccessException(L.T("非公開フォルダは対象にできません。"));
                if (!Directory.Exists(canon)) throw new ArgumentException(L.F("フォルダではありません: {0}", raw));
                roots.Add(canon);
            }
            progress?.Invoke("discover", 0, 0);
            var found = Discover(roots, spec.Source, ct, out bool truncated, out int unreadableFolders);
            var candidates = new List<FileInfo>();
            long skippedPrivate = 0, skippedCloud = 0, skippedName = 0;
            var excludeName = (spec.Source.ExcludeFilenameKeywords ?? new List<string>()).Select(TextFolding.FoldForSearch).Where(k => k.Length > 0).ToList();
            foreach (var fi in found)
            {
                ct.ThrowIfCancellationRequested();
                if (_guard.IsPrivatePath(fi.FullName, resolveLinks: true) || _analysis.IsHardlinkOfPrivatePath(fi.FullName)) { skippedPrivate++; continue; }
                // Never hydrate: online-only cloud files are always skipped, whatever skip_cloud_only says (AI, preset or UI).
                if (Win32Native.IsLiveCloudOnly(fi.FullName)) { skippedCloud++; continue; }
                string folded = TextFolding.FoldForSearch(fi.Name);
                if (excludeName.Any(k => folded.Contains(k))) { skippedName++; continue; }
                candidates.Add(fi);
            }
            meta["discovered"] = found.Count;
            meta["unreadable_folders"] = unreadableFolders;
            meta["skipped_private"] = skippedPrivate;
            meta["skipped_cloud_only"] = skippedCloud;
            meta["skipped_excluded_name"] = skippedName;
            meta["candidates"] = candidates.Count;

            // Stage 0.5 (Phase 2.6 + fast non-text & skip_tombstones pruning): local_content.db FTS pre-filter + filename/path match preservation.
            int budgetSec = Math.Max(5, Math.Min(MaxTimeBudgetSec, Int(args, "time_budget_sec") ?? DefaultTimeBudgetSec));
            long budgetMs = budgetSec * 1000L;
            List<FileInfo> afterFts = candidates;
            int ftsPruned = 0;
            int nonTextPruned = 0;
            bool fileUnit = spec.Unit == "file";
            bool needsPdfGeometry = spec.Unit == "page" || (spec.Stages?.Any(s => s.HasPdfPredicate) ?? false);
            var nameMatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ftsMatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var knownUnreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!spec.MetadataOnly && candidates.Count > 0 && TryPickStage05Keywords(spec, out var ftsKeywords, out bool ftsMatchAll))
            {
                var norm = spec.Normalize ?? new PipelineNormalize();
                var normFtsKeys = ftsKeywords.Select(k => Normalize(k, norm)).Where(k => k.Length > 0).ToList();
                bool canPruneNonText = fileUnit
                    && !(spec.Stages?.Any(s => s.HasPdfPredicate || s.HasInspectionPredicate
                        || (s.XlsxSheetAny?.Count > 0) || s.XlsxRequireFormulas
                        || (s.DxfLayerAny?.Count > 0) || (s.CodeImportAny?.Count > 0)) ?? false);

                var needContentCheck = new List<FileInfo>();
                var nameMatchedFiles = new List<FileInfo>();
                foreach (var fi in candidates)
                {
                    if (fileUnit && MatchesKeywords(Normalize(RelativePathUnderRoots(fi.FullName, roots), norm), normFtsKeys, ftsMatchAll))
                    {
                        nameMatched.Add(fi.FullName);
                        nameMatchedFiles.Add(fi);
                        continue;
                    }
                    string extUpper = fi.Extension.TrimStart('.').ToUpperInvariant();
                    if (canPruneNonText && !IsTextCapable(extUpper))
                    {
                        nonTextPruned++;
                        continue;
                    }
                    needContentCheck.Add(fi);
                }

                HashSet<string> mustOpenFromFts = null;
                if (_content != null && needContentCheck.Count > 0
                    && _content.TryFilterCandidatesByKeywords(needContentCheck, ftsKeywords, ftsMatchAll,
                        pruneUnreadableTombstones: canPruneNonText,
                        out var mustOpen, out var ftsHits, out var unreadableHits, out int pruned))
                {
                    if (ftsHits != null) foreach (string p in ftsHits) ftsMatched.Add(p);
                    if (unreadableHits != null) foreach (string p in unreadableHits) knownUnreadable.Add(p);
                    if (pruned > 0)
                    {
                        mustOpenFromFts = mustOpen;
                        ftsPruned = pruned;
                    }
                }
                if (_content != null && !needsPdfGeometry && nameMatchedFiles.Count > 0)
                {
                    foreach (string p in _content.GetKnownUnreadablePaths(nameMatchedFiles))
                        knownUnreadable.Add(p);
                }

                if (nonTextPruned > 0 || ftsPruned > 0)
                {
                    afterFts = candidates.Where(c =>
                        nameMatched.Contains(c.FullName) ||
                        (mustOpenFromFts != null
                            ? mustOpenFromFts.Contains(c.FullName)
                            : (!canPruneNonText || IsTextCapable(c.Extension.TrimStart('.').ToUpperInvariant())))).ToList();
                }
            }
            meta["fts_pruned"] = ftsPruned;
            meta["nontext_pruned"] = nonTextPruned;

            // Stage 1: dedup (bounded by overall time budget)
            bool timeBudgetExceeded = false;
            bool dedupBudgetHit = false;
            List<FileInfo> unique = afterFts;
            if (string.Equals(spec.Deduplicate?.Mode, "sha256", StringComparison.OrdinalIgnoreCase))
                unique = Deduplicate(afterFts, spec.Deduplicate.Canonical, NameRank(spec, nameMatched), progress, sw, budgetMs, out dedupBudgetHit, ct);
            if (dedupBudgetHit) timeBudgetExceeded = true;
            meta["unique_files"] = unique.Count;
            meta["dedup_skipped"] = afterFts.Count - unique.Count;

            // Stage 2: adapters (priority-ordered, parallel for non-PDFs, bounded by overall time budget — never hangs!)
            int Stage2Priority(FileInfo f)
            {
                if (nameMatched.Contains(f.FullName)) return 0;
                if (ftsMatched.Contains(f.FullName)) return 1;
                string ext = f.Extension.TrimStart('.').ToUpperInvariant();
                if (ext == "TXT" || ext == "MD" || ext == "CSV" || ext == "DOCX" || ext == "XLSX" || ext == "XLSM" || ext == "XLS" || ext == "PPTX" || ext == "ODT" || ext == "ODS") return 2;
                if (ext != "PDF") return 3;
                return 4;
            }
            var orderedUnique = unique
                .OrderBy(Stage2Priority)
                .ThenBy(f => f.Length)
                .ThenBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var nonPdfFiles = new List<FileInfo>();
            var pdfFiles = new List<FileInfo>();
            foreach (var fi in orderedUnique)
            {
                if (_pdfAdapter.CanHandle(fi.Extension.TrimStart('.').ToUpperInvariant())) pdfFiles.Add(fi);
                else nonPdfFiles.Add(fi);
            }

            var units = new List<PipelineUnit>();
            var unitsLock = new object();
            var progressLock = new object();
            var tick = Stopwatch.StartNew();
            int done = 0;
            int uncheckedFiles = 0;

            // Keys, .env files and the like: known by their name, never opened.
            void AddSecretUnit(FileInfo fi)
            {
                var u = PipelineAdapters.BaseUnit(fi);
                u.Error = "secret_skipped";
                lock (unitsLock) units.Add(u);
                ReportInspectProgress();
            }

            void ReportInspectProgress()
            {
                int cur = Interlocked.Increment(ref done);
                if (progress == null) return;
                lock (progressLock)
                {
                    if (tick.ElapsedMilliseconds >= 500)
                    {
                        progress.Invoke("inspect", cur, orderedUnique.Count);
                        tick.Restart();
                    }
                }
            }

            void ExtractNonPdf(FileInfo fi)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.ElapsedMilliseconds >= budgetMs)
                {
                    Interlocked.Increment(ref uncheckedFiles);
                    return;
                }
                if (spec.MetadataOnly)   // names, dates and sizes only: a file that could not be read must not drop out of such a run
                {
                    lock (unitsLock) units.Add(PipelineAdapters.BaseUnit(fi));
                    ReportInspectProgress();
                    return;
                }
                if (LocalContentIndexService.IsSecretFilename(fi.FullName)) { AddSecretUnit(fi); return; }
                OnStage2OpenForTest?.Invoke(fi.FullName);
                List<PipelineUnit> extracted;
                try
                {
                    string extUpper = fi.Extension.TrimStart('.').ToUpperInvariant();
                    var adapter = PipelineAdapters.For(extUpper);
                    extracted = adapter.Extract(fi, spec, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { var u = PipelineAdapters.BaseUnit(fi); u.Error = ex.GetType().Name; extracted = new List<PipelineUnit> { u }; }
                lock (unitsLock) units.AddRange(extracted);
                ReportInspectProgress();
            }

            if (!spec.MetadataOnly && nonPdfFiles.Count > 4)
            {
                var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(2, Math.Min(4, Environment.ProcessorCount)) };
                Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(nonPdfFiles, EnumerablePartitionerOptions.NoBuffering), po, ExtractNonPdf);
            }
            else
            {
                foreach (var fi in nonPdfFiles) ExtractNonPdf(fi);
            }

            int pdfConcurrency = (!spec.MetadataOnly && !_extractor.IsInProcess && pdfFiles.Count >= 6)
                ? Math.Max(2, Math.Min(4, Environment.ProcessorCount / 2))
                : 1;

            void ExtractOnePdf(FileInfo fi, PdfPigPipelineAdapter adapter)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.ElapsedMilliseconds >= budgetMs)
                {
                    Interlocked.Increment(ref uncheckedFiles);
                    return;
                }
                // Known textless/corrupt/timed-out PDFs in fast text mode need zero ExtractWorker opens:
                // keep their filename/path facts so filename-matched files still classify cleanly in Stage 3.
                if (!spec.MetadataOnly && LocalContentIndexService.IsSecretFilename(fi.FullName)) { AddSecretUnit(fi); return; }
                if (!spec.MetadataOnly && !needsPdfGeometry && knownUnreadable.Contains(fi.FullName))
                {
                    var u = PipelineAdapters.BaseUnit(fi);
                    u.HasText = false;
                    u.Text = "";
                    lock (unitsLock) units.Add(u);
                    ReportInspectProgress();
                    return;
                }
                OnStage2OpenForTest?.Invoke(fi.FullName);
                List<PipelineUnit> extracted;
                try
                {
                    int remMs = (int)Math.Max(1000, budgetMs - sw.ElapsedMilliseconds);
                    extracted = adapter.Extract(fi, spec, remMs, ct);
                    // A filename-matched scanned/huge textbook PDF that times out in fast text extraction still carries
                    // valid path/filename signal (e.g. "21. Textbook N2 Kanji.pdf"); keep it instead of dropping on timeout.
                    if (fileUnit && !needsPdfGeometry && nameMatched.Contains(fi.FullName))
                    {
                        foreach (var u in extracted)
                            if (string.Equals(u.Error, "timeout", StringComparison.OrdinalIgnoreCase))
                            {
                                u.Error = null;
                                u.HasText = false;
                                u.Text = "";
                            }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { var u = PipelineAdapters.BaseUnit(fi); u.Error = ex.GetType().Name; extracted = new List<PipelineUnit> { u }; }
                lock (unitsLock) units.AddRange(extracted);
                ReportInspectProgress();
            }

            if (pdfConcurrency > 1)
            {
                var extraClients = new List<SandboxedExtractClient>();
                var adapters = new ConcurrentBag<PdfPigPipelineAdapter>();
                adapters.Add(_pdfAdapter);
                try
                {
                    for (int w = 1; w < pdfConcurrency; w++)
                    {
                        var c = new SandboxedExtractClient(_extractor.WorkerExePath);
                        extraClients.Add(c);
                        adapters.Add(new PdfPigPipelineAdapter(c, _pdfAdapter.TimeoutMs));
                    }
                    var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = pdfConcurrency };
                    Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(pdfFiles, EnumerablePartitionerOptions.NoBuffering), po, fi =>
                    {
                        PdfPigPipelineAdapter ad;
                        while (!adapters.TryTake(out ad)) Thread.Sleep(1);
                        try { ExtractOnePdf(fi, ad); }
                        finally { adapters.Add(ad); }
                    });
                }
                finally
                {
                    foreach (var c in extraClients) { try { c.Dispose(); } catch { } }
                }
            }
            else
            {
                foreach (var fi in pdfFiles) ExtractOnePdf(fi, _pdfAdapter);
            }

            if (uncheckedFiles > 0) timeBudgetExceeded = true;
            units.Sort((a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
                return cmp != 0 ? cmp : a.UnitIndex.CompareTo(b.UnitIndex);
            });
            meta["errors"] = units.Count(u => u.Error != null);
            meta["truncated"] = truncated ? 1 : 0;
            meta["time_budget_exceeded"] = timeBudgetExceeded ? 1 : 0;
            meta["unchecked_files"] = uncheckedFiles;
            meta["time_budget_sec"] = budgetSec;
            meta["unread_text"] = spec.MetadataOnly ? 1 : 0;
            meta["unread_pdf_pages"] = needsPdfGeometry && !spec.MetadataOnly ? 0 : 1;
            meta["unread_images"] = ImagePipelineAdapter.SkipsImages(spec) ? 1 : 0;

            // Stage 3: funnel
            var funnel = Evaluate(spec, units);
            string runId = PipelineCheckpointStore.NewRunId();
            _store.Save(runId, spec, units, meta);
            return Result(runId, spec, units, meta, funnel, sw.ElapsedMilliseconds, contentBlind, sampleLimit);
        }

        private object Refine(JsonElement args, bool contentBlind, int sampleLimit)
        {
            var sw = Stopwatch.StartNew();
            string runId = Str(args, "run_id") ?? throw new ArgumentException(L.T("action=\"refine\" には run_id が必要です。"));
            if (!_store.TryLoad(runId, out var spec, out var units, out var meta))
                throw new ArgumentException(L.F("run_id「{0}」の結果が見つからないか、期限（24 時間）切れです。もう一度 run してください。", runId));
            string oldStagesSig = StagesSignature(spec, keywordsOnly: false);
            string oldKeywordSig = StagesSignature(spec, keywordsOnly: true);
            List<PipelineStage> callStages = null;
            List<PipelineBucket> callBuckets = null;
            if (args.TryGetProperty("stages", out var st) && st.ValueKind == JsonValueKind.Array)
                spec.Stages = callStages = JsonSerializer.Deserialize<List<PipelineStage>>(st.GetRawText(), JsonOpts) ?? new List<PipelineStage>();
            if (args.TryGetProperty("append_stages", out var ast) && ast.ValueKind == JsonValueKind.Array)
            {
                var extra = JsonSerializer.Deserialize<List<PipelineStage>>(ast.GetRawText(), JsonOpts) ?? new List<PipelineStage>();
                if (extra.Count > 0)
                {
                    if (spec.Stages == null) spec.Stages = new List<PipelineStage>();
                    spec.Stages.AddRange(extra);
                    callStages = callStages == null ? new List<PipelineStage>(extra) : callStages.Concat(extra).ToList();
                }
            }
            if (args.TryGetProperty("spec", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                var over = JsonSerializer.Deserialize<PipelineSpec>(s.GetRawText(), JsonOpts);
                if (s.TryGetProperty("stages", out _)) spec.Stages = callStages = over.Stages ?? new List<PipelineStage>();
                if (s.TryGetProperty("classify_buckets", out _)) spec.ClassifyBuckets = callBuckets = over.ClassifyBuckets ?? new List<PipelineBucket>();
                if (s.TryGetProperty("normalize", out _)) spec.Normalize = over.Normalize ?? new PipelineNormalize();
            }
            if (args.TryGetProperty("classify_buckets", out var cb) && cb.ValueKind == JsonValueKind.Array)
                spec.ClassifyBuckets = callBuckets = JsonSerializer.Deserialize<List<PipelineBucket>>(cb.GetRawText(), JsonOpts) ?? new List<PipelineBucket>();
            // The short forms of run: never dropped without a word.
            bool Other(string key, IEnumerable<string> have)
            {
                var asked = StrList(args, key).Select(x => LocalPathGuard.TrimTrailing(Environment.ExpandEnvironmentVariables(x)).TrimStart('.')).ToList();
                return asked.Count > 0 && !new HashSet<string>(asked, StringComparer.OrdinalIgnoreCase)
                    .SetEquals((have ?? new List<string>()).Select(x => LocalPathGuard.TrimTrailing(Environment.ExpandEnvironmentVariables(x)).TrimStart('.')));
            }
            string otherName = Str(args, "name_contains");
            if (Other("roots", spec.Source?.Roots) || Other("types", spec.Source?.Types) || (!string.IsNullOrWhiteSpace(otherName) && otherName != spec.Source?.NameContains))
                throw new ArgumentException(L.T("refine では対象（roots・types・name_contains）を変えられません。新しい条件で action=\"run\" を実行してください。"));
            List<string> any = StrList(args, "require_any"), allOf = StrList(args, "require_all"), none = StrList(args, "exclude_any");
            if (any.Count + allOf.Count + none.Count > 0)
            {
                var words = new PipelineStage { Name = "keywords", Label = L.T("キーワード一致"), RequireAny = any.Count > 0 ? any : null, RequireAll = allOf.Count > 0 ? allOf : null, ExcludeAny = none.Count > 0 ? none : null };
                spec.Stages = (spec.Stages ?? new List<PipelineStage>()).Concat(new[] { words }).ToList();
                callStages = (callStages ?? new List<PipelineStage>()).Concat(new[] { words }).ToList();
            }
            CheckStages(spec, callStages, callBuckets, contentBlind);
            // Scan P1: refine re-evaluates only the units stored by run. Files the run pre-filtered (content index /
            // non-text) were never stored, and dropped units may keep only part of their text. Changing the keywords
            // (or, with cut text, any stage) could then silently miss matches: ask for a new run instead.
            bool preFiltered = (meta.TryGetValue("fts_pruned", out long fp) && fp > 0) || (meta.TryGetValue("nontext_pruned", out long np) && np > 0);
            bool textCapped = meta.TryGetValue("dropped_text_capped", out long tc) && tc > 0;
            if ((preFiltered && StagesSignature(spec, keywordsOnly: true) != oldKeywordSig)
                || (textCapped && StagesSignature(spec, keywordsOnly: false) != oldStagesSig))
                throw new ArgumentException(L.T("この run は本文インデックス等で事前に絞り込んだため、キーワードやステージを変える refine では一致を見落とす可能性があります。同じ roots で action=\"run\" を新しい条件で実行してください（バケットだけの変更は refine で可能です）。"));
            // Facts the run did not read are empty in the checkpoint: every file would "fail" the new condition.
            bool Unread(string k) => meta.TryGetValue(k, out long v) && v == 1;
            var stagesNow = spec.Stages ?? new List<PipelineStage>();
            if ((Unread("unread_text") && (stagesNow.Any(x => x.HasContentPredicate || x.HasInspectionPredicate) || spec.ClassifyBuckets?.Count > 0))
                || (Unread("unread_pdf_pages") && stagesNow.Any(x => x.HasPdfPredicate))
                || (Unread("unread_images") && stagesNow.Any(x => x.HasImagePredicate)))
                throw new ArgumentException(L.T("この run では新しい条件に必要な情報（本文・画像サイズ・PDF のページ寸法など）を読んでいません。同じ roots で action=\"run\" を新しい条件で実行してください。"));
            Dictionary<string, long> metaUpdates = null;
            if (contentBlind)
            {
                long used = meta.TryGetValue("blind_refines", out long c) ? c : 0;
                if (used >= MaxCloudRefinesPerRun)
                    throw new UnauthorizedAccessException(L.F("本文非送信モード: 同じ run_id での refine は最大 {0} 回までです。条件をまとめてもう一度 run してください。", MaxCloudRefinesPerRun));
                meta["blind_refines"] = used + 1;
                metaUpdates = new Dictionary<string, long> { ["blind_refines"] = used + 1 };
            }
            var funnel = Evaluate(spec, units);
            _store.UpdateSpec(runId, spec, metaUpdates);
            return Result(runId, spec, units, meta, funnel, sw.ElapsedMilliseconds, contentBlind, sampleLimit);
        }

        /// <summary>Stable text of the stages (or only their text-keyword parts + normalization) to detect refine changes.</summary>
        internal static string StagesSignature(PipelineSpec spec, bool keywordsOnly)
        {
            if (!keywordsOnly) return JsonSerializer.Serialize(spec.Stages ?? new List<PipelineStage>()) + "|" + JsonSerializer.Serialize(spec.Normalize);
            var parts = (spec.Stages ?? new List<PipelineStage>()).Select(s => string.Join("\u0001",
                string.Join("\u0002", s.RequireAny ?? new List<string>()),
                string.Join("\u0002", s.RequireAll ?? new List<string>()),
                string.Join("\u0002", s.ExcludeAny ?? new List<string>())));
            return string.Join("\u0003", parts) + "|" + JsonSerializer.Serialize(spec.Normalize);
        }

        // ---- stage 0

        private List<FileInfo> Discover(List<string> roots, PipelineSource src, CancellationToken ct, out bool truncated, out int unreadableFolders)
        {
            truncated = false;
            var unreadable = new List<string>();
            var types = new HashSet<string>((src.Types ?? new List<string>()).Select(t => t.Trim().TrimStart('.').ToUpperInvariant()).Where(t => t.Length > 0));
            var result = new List<FileInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in roots)
            {
                List<FileInfo> fromIndex = null;
                if (_index != null && _index.IsRootIndexed(root))
                {
                    try
                    {
                        var hits = _index.ListAllMatchingHits(new LocalSearchQuery
                        {
                            Roots = new List<string> { root }, Kind = "files", Types = types.ToList(), NameContains = src.NameContains,
                            DateField = src.DateField ?? "modified", FromDate = src.FromDate, ToDate = src.ToDate,
                            MinSizeBytes = src.MinSizeBytes > 0 ? src.MinSizeBytes : (long?)null,
                            MaxSizeBytes = src.MaxSizeBytes > 0 ? src.MaxSizeBytes : (long?)null,
                            ExcludeProjectFiles = !src.IncludeProjectFiles,
                        }, MaxCandidates + 1, null, ct);
                        fromIndex = new List<FileInfo>();
                        foreach (var h in hits.Where(h => !h.IsDirectory))
                            try { var f = new FileInfo(h.FullPath); if (f.Exists) fromIndex.Add(f); }
                            catch (Exception ex) when (ex is PathTooLongException || ex is NotSupportedException || ex is UnauthorizedAccessException) { unreadable.Add(h.FullPath); }   // this one only, not the whole index
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { fromIndex = null; }
                }
                foreach (var fi in fromIndex ?? Walk(root, types, src, unreadable, ct))
                {
                    if (result.Count >= MaxCandidates) { truncated = true; break; }
                    if (seen.Add(fi.FullName)) result.Add(fi);
                }
            }
            unreadableFolders = unreadable.Count;
            return result;
        }

        // Live walk when the index has nothing for the root (or no index). Same filters as the index query.
        private IEnumerable<FileInfo> Walk(string root, HashSet<string> types, PipelineSource src, List<string> unreadable, CancellationToken ct)
        {
            long? fromUtcMs = ParseBoundUtcMs(src.FromDate, false), toUtcMs = ParseBoundUtcMs(src.ToDate, true);
            // As the index: "a b|c" is (a and b) or c.
            var names = (src.NameContains ?? "").Split(new[] { '|', '｜' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(g => g.Split(new[] { ' ', '　', '、', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(TextFolding.FoldForSearch).Where(w => w.Length > 0).ToList())
                .Where(g => g.Count > 0).ToList();
            var stack = new Stack<string>();
            stack.Push(root);
            int yielded = 0;
            while (stack.Count > 0 && yielded <= MaxCandidates)
            {
                ct.ThrowIfCancellationRequested();
                string dir = stack.Pop();
                string[] subdirs, files;
                try { subdirs = Directory.GetDirectories(dir); files = Directory.GetFiles(dir); } catch { unreadable.Add(dir); continue; }
                foreach (string d in subdirs)
                {
                    try
                    {
                        var di = new DirectoryInfo(d);
                        var attrs = di.Attributes;
                        if ((attrs & FileAttributes.System) != 0) continue;
                        // Allow OneDrive / cloud placeholder reparse folders while skipping symlinks, junctions & unknown tags.
                        if ((attrs & FileAttributes.ReparsePoint) != 0 && !Win32Native.IsAllowedWalkReparseTag(Win32Native.GetReparseTag(d))) continue;
                        if (di.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) || di.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                        if (_guard.IsPrivatePath(d, resolveLinks: true) || _guard.IsLevelBProtected(d, out _, blockAncestors: false)) continue;
                        stack.Push(d);
                    }
                    catch { }
                }
                foreach (string f in files)
                {
                    FileInfo fi;
                    try { fi = new FileInfo(f); if (!fi.Exists) continue; } catch { continue; }
                    if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    if (types.Count > 0 && !types.Contains(fi.Extension.TrimStart('.').ToUpperInvariant())) continue;
                    if (names.Count > 0) { string fold = TextFolding.FoldForSearch(fi.Name); if (!names.Any(g => g.All(fold.Contains))) continue; }
                    if (src.MinSizeBytes > 0 && fi.Length < src.MinSizeBytes) continue;
                    if (src.MaxSizeBytes > 0 && fi.Length > src.MaxSizeBytes) continue;
                    if (fromUtcMs.HasValue || toUtcMs.HasValue)
                    {
                        DateTime dtUtc = string.Equals(src.DateField, "created", StringComparison.OrdinalIgnoreCase) ? fi.CreationTimeUtc : fi.LastWriteTimeUtc;
                        if (string.Equals(src.DateField, "filename", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!TextFolding.TryParseFilenameDate(fi.Name, out DateTime inName)) continue;
                            dtUtc = DateTime.SpecifyKind(inName, DateTimeKind.Local).ToUniversalTime();
                        }
                        long tsUtcMs = new DateTimeOffset(DateTime.SpecifyKind(dtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
                        if ((fromUtcMs.HasValue && tsUtcMs < fromUtcMs.Value) || (toUtcMs.HasValue && tsUtcMs > toUtcMs.Value)) continue;
                    }
                    yielded++;
                    yield return fi;
                }
            }
        }

        private static long? ParseBoundUtcMs(string s, bool end) =>
            string.IsNullOrWhiteSpace(s) ? (long?)null : TextFolding.ParseFlexibleDateBoundUtcMs(s, end);

        private static bool HasAsciiAlnum(string s) => !string.IsNullOrEmpty(s) && s.Any(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'));

        /// <summary>
        /// Phase 2.6: picks a safe required keyword clause for Stage 0.5 FTS pre-filtering.
        /// When strip_whitespace is on, ASCII-alnum keywords (like "C1" vs "C 1") are skipped because the content
        /// index collapses whitespace only between CJK characters (so CJK terms like "伏図" / "青葉" are still safe!).
        /// </summary>
        internal static bool TryPickStage05Keywords(PipelineSpec spec, out List<string> keywords, out bool matchAll)
        {
            keywords = null;
            matchAll = false;
            bool stripWs = spec?.Normalize?.StripWhitespace ?? false;
            bool SafeTerm(string k)
            {
                string folded = TextFolding.FoldForSearch(k ?? "").Trim();
                if (folded.Length < 2) return false;
                // The index keeps the text as it is written: without its spaces and line ends it holds words the index has not.
                if (stripWs) return false;
                // Spaces between Japanese characters are closed up in the index, but not in the word; "C#" is no pair of letters there.
                if (folded.Any(char.IsWhiteSpace) && !folded.All(c => c < 0x80)) return false;
                return folded.Length > 2 || folded.All(char.IsLetterOrDigit);
            }
            foreach (var st in spec?.Stages ?? new List<PipelineStage>())
            {
                if (st.RequireAll != null && st.RequireAll.Count > 0)
                {
                    var usable = st.RequireAll.Where(SafeTerm).ToList();
                    if (usable.Count > 0) { keywords = usable; matchAll = true; return true; }
                }
                if (st.RequireAny != null && st.RequireAny.Count > 0)
                {
                    var nonEmpty = st.RequireAny.Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
                    if (nonEmpty.Count > 0 && nonEmpty.All(SafeTerm))
                    {
                        keywords = nonEmpty; matchAll = false; return true;
                    }
                }
            }
            return false;
        }

        // ---- stage 1 (size groups → hardlink dedup → partial 64 KB head+tail SHA-256 → full SHA-256 on partial collisions only)

        private static List<FileInfo> Deduplicate(List<FileInfo> files, string canonical, Func<FileInfo, int> rank, Action<string, int, int> progress,
            Stopwatch sw, long budgetMs, out bool budgetExceeded, CancellationToken ct)
        {
            budgetExceeded = false;
            var keep = new ConcurrentBag<FileInfo>();
            var groups = files.GroupBy(f => f.Length).ToList();
            foreach (var g in groups.Where(g => g.Count() == 1)) keep.Add(g.First());   // a unique size is never read
            var work = groups.Where(g => g.Count() > 1).OrderByDescending(g => g.Key * (g.Count() - 1)).ToList();
            var volFsCache = new ConcurrentDictionary<string, (bool IsNtfsOrRefs, bool IsRefs)>(StringComparer.OrdinalIgnoreCase);

            string TryGetInodeKey(string fullPath)
            {
                try
                {
                    if (!Win32Native.TryGetVolumeGuid(fullPath, out string volGuid, out string volMount)) return null;
                    var fsInfo = volFsCache.GetOrAdd(volGuid, _ =>
                    {
                        string fs = Win32Native.GetFileSystemName(volMount);
                        bool isRefs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
                        bool isNtfsOrRefs = isRefs || string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase);
                        return (isNtfsOrRefs, isRefs);
                    });
                    if (!fsInfo.IsNtfsOrRefs) return null;
                    if (!Win32Native.TryGetFileIdBlob(fullPath, fsInfo.IsRefs, out byte[] blob) || blob == null) return null;
                    return volGuid + "|" + BitConverter.ToString(blob);
                }
                catch { return null; }
            }

            int done = 0;
            int budgetFlag = 0;
            var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(2, Math.Min(8, Environment.ProcessorCount)) };
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(work, EnumerablePartitionerOptions.NoBuffering), po, g =>
            {
                if (sw != null && budgetMs > 0 && sw.ElapsedMilliseconds >= budgetMs)
                {
                    Interlocked.Exchange(ref budgetFlag, 1);
                    foreach (var f in g) keep.Add(f); // never drop data on budget hit
                    return;
                }
                // Step 1: Collapse NTFS/ReFS hardlinks (identical bytes on disk) without reading the file.
                var byInode = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
                var distinct = new List<FileInfo>();
                foreach (var f in g)
                {
                    ct.ThrowIfCancellationRequested();
                    string inode = TryGetInodeKey(f.FullName);
                    if (inode == null) { distinct.Add(f); continue; }
                    if (!byInode.TryGetValue(inode, out var il)) byInode[inode] = il = new List<FileInfo>();
                    il.Add(f);
                }
                foreach (var il in byInode.Values) distinct.Add(PickCanonical(il, canonical, rank));

                if (distinct.Count == 1)
                {
                    keep.Add(distinct[0]);
                }
                else
                {
                    // Step 2: Partial 64 KB head+tail SHA-256 first (covers the entire file when <= 128 KB).
                    var byPartial = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
                    foreach (var f in distinct)
                    {
                        ct.ThrowIfCancellationRequested();
                        string ph = LocalAnalysisService.ComputePartialSha256(f.FullName, f.Length);
                        if (ph == null) { keep.Add(f); continue; }   // unreadable: keep it (never drop data on an error)
                        if (!byPartial.TryGetValue(ph, out var pl)) byPartial[ph] = pl = new List<FileInfo>();
                        pl.Add(f);
                    }

                    // Step 3: Full SHA-256 ONLY when >= 2 files > 128 KB share the exact same partial hash.
                    foreach (var pl in byPartial.Values)
                    {
                        if (pl.Count == 1 || g.Key <= 131072)
                        {
                            keep.Add(PickCanonical(pl, canonical, rank));
                            continue;
                        }
                        var byFull = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
                        foreach (var f in pl)
                        {
                            ct.ThrowIfCancellationRequested();
                            OnFullHashForTest?.Invoke(f.FullName);
                            string fh = LocalAnalysisService.ComputeFullSha256(f.FullName);
                            if (fh == null) { keep.Add(f); continue; }
                            if (!byFull.TryGetValue(fh, out var fl)) byFull[fh] = fl = new List<FileInfo>();
                            fl.Add(f);
                        }
                        foreach (var same in byFull.Values) keep.Add(PickCanonical(same, canonical, rank));
                    }
                }
                int n = Interlocked.Increment(ref done);
                progress?.Invoke("hash", n, work.Count);
            });
            budgetExceeded = budgetFlag != 0;
            return keep.OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Lower is better: how many name and folder rules of the stages a copy fails (then: its name has no keyword).
        /// Of identical files, a copy that a later stage drops for its name or folder must not stand for the one that passes.
        /// </summary>
        private static Func<FileInfo, int> NameRank(PipelineSpec spec, HashSet<string> nameMatched)
        {
            var rules = (spec.Stages ?? new List<PipelineStage>()).Select(NameRule.From).ToList();
            return f => 2 * rules.Count(r => r.DropReason(f.Name, f.FullName) != null) + (nameMatched.Count > 0 && !nameMatched.Contains(f.FullName) ? 1 : 0);
        }

        /// <summary>The rules of a stage that only look at the name and the folder.</summary>
        private sealed class NameRule
        {
            private Regex _name;
            private List<string> _exName, _exPath;

            public static NameRule From(PipelineStage st) => new NameRule
            {
                _name = string.IsNullOrEmpty(st.FilenameRegex) ? null : new Regex(st.FilenameRegex, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)),
                _exName = (st.ExcludeFilenameAny ?? new List<string>()).Select(TextFolding.FoldForSearch).Where(k => k.Length > 0).ToList(),
                _exPath = (st.PathExcludeAny ?? new List<string>()).Select(TextFolding.FoldForSearch).Where(k => k.Length > 0).ToList(),
            };

            public string DropReason(string name, string path) =>
                _name != null && !SafeMatch(_name, name) ? "filename_regex"
                : _exName.Count > 0 && _exName.Any(k => TextFolding.FoldForSearch(name).Contains(k)) ? "excluded_filename"
                : _exPath.Count > 0 && _exPath.Any(k => TextFolding.FoldForSearch(path).Contains(k)) ? "excluded_path" : null;
        }

        internal static FileInfo PickCanonical(List<FileInfo> same, string canonical, Func<FileInfo, int> rank = null)
        {
            if (same.Count > 1 && rank != null)
            {
                var ranked = same.Select(f => (File: f, Rank: rank(f))).ToList();
                int best = ranked.Min(r => r.Rank);
                same = ranked.Where(r => r.Rank == best).Select(r => r.File).ToList();
            }
            if (same.Count == 1) return same[0];
            switch ((canonical ?? "").ToLowerInvariant())
            {
                case "newest": return same.OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.FullName, StringComparer.Ordinal).First();
                case "oldest": return same.OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.FullName, StringComparer.Ordinal).First();
                default:
                    return same.OrderBy(f => LocalAnalysisService.CopySuffixRx.IsMatch(Path.GetFileNameWithoutExtension(f.Name)) ? 1 : 0)
                               .ThenBy(f => f.FullName.Length).ThenBy(f => f.FullName, StringComparer.Ordinal).First();
            }
        }

        // ---- stage 3

        private static bool IsAsciiAlnum(char c) => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

        private static bool IsShortAsciiAlnum(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 2 || s.Length > 3) return false;
            for (int i = 0; i < s.Length; i++) if (!IsAsciiAlnum(s[i])) return false;
            return true;
        }

        /// <summary>
        /// Keyword match with ASCII word-boundary protection for short 2-3 char ASCII tokens (e.g. N1..N5, JP, C1):
        /// "JLPT_N2.pdf" and "N2文法" match "N2", whereas "section2.pdf" and "plan2.pdf" do NOT.
        /// </summary>
        internal static bool ContainsKeyword(string haystack, string keyword)
        {
            if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(keyword)) return false;
            if (!IsShortAsciiAlnum(keyword))
                return haystack.IndexOf(keyword, StringComparison.Ordinal) >= 0;
            int idx = 0;
            while ((idx = haystack.IndexOf(keyword, idx, StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = idx == 0 || !IsAsciiAlnum(haystack[idx - 1]);
                int end = idx + keyword.Length;
                bool rightOk = end >= haystack.Length || !IsAsciiAlnum(haystack[end]);
                if (leftOk && rightOk) return true;
                idx++;
            }
            return false;
        }

        private static bool MatchesKeywords(string haystack, List<string> normKeywords, bool matchAll)
        {
            if (normKeywords == null || normKeywords.Count == 0) return false;
            return matchAll
                ? normKeywords.All(k => ContainsKeyword(haystack, k))
                : normKeywords.Any(k => ContainsKeyword(haystack, k));
        }

        private static string RelativePathUnderRoots(string fullPath, List<string> roots)
        {
            if (string.IsNullOrEmpty(fullPath)) return "";
            if (roots != null)
            {
                string normFull = fullPath.Replace('/', '\\');
                foreach (string r in roots)
                {
                    if (string.IsNullOrWhiteSpace(r)) continue;
                    string nr = Environment.ExpandEnvironmentVariables(r).Replace('/', '\\').TrimEnd('\\');
                    if (nr.Length > 0 && normFull.StartsWith(nr + "\\", StringComparison.OrdinalIgnoreCase))
                        return normFull.Substring(nr.Length + 1);
                }
            }
            return Path.GetFileName(fullPath);
        }

        internal static List<object> Evaluate(PipelineSpec spec, List<PipelineUnit> units)
        {
            var funnel = new List<object>();
            var norm = spec.Normalize ?? new PipelineNormalize();
            bool fileUnit = string.Equals(spec.Unit ?? "file", "file", StringComparison.OrdinalIgnoreCase);
            var specRoots = spec.Source?.Roots;
            var normText = new Dictionary<PipelineUnit, string>();
            var normRelPath = new Dictionary<PipelineUnit, string>();
            string NText(PipelineUnit u)
            {
                if (!normText.TryGetValue(u, out string t)) normText[u] = t = Normalize(u.Text ?? "", norm);
                return t;
            }
            string NPath(PipelineUnit u)
            {
                if (!normRelPath.TryGetValue(u, out string p))
                    normRelPath[u] = p = Normalize(RelativePathUnderRoots(u.Path, specRoots), norm);
                return p;
            }
            bool MatchesFileOrText(PipelineUnit u, string kw) =>
                ContainsKeyword(NText(u), kw) || (fileUnit && ContainsKeyword(NPath(u), kw));

            foreach (var u in units) { u.Kept = u.Error == null || u.Error.Length == 0; u.DropStage = u.Kept ? null : "read_error"; u.DropReason = u.Kept ? null : u.Error; u.Bucket = null; }
            int alive = units.Count(u => u.Kept);
            string unitsLabel = spec.Unit == "page" ? L.T("読み取れたページ") : spec.Unit == "sheet" ? L.T("読み取れたシート") : L.T("読み取れたファイル");
            funnel.Add(new { stage = "units", label = unitsLabel, remaining = alive, removed = units.Count - alive });
            foreach (var st in spec.Stages ?? new List<PipelineStage>())
            {
                var nameRule = NameRule.From(st);
                var reqAny = (st.RequireAny ?? new List<string>()).Select(k => Normalize(k, norm)).Where(k => k.Length > 0).ToList();
                var reqAll = (st.RequireAll ?? new List<string>()).Select(k => Normalize(k, norm)).Where(k => k.Length > 0).ToList();
                var exAny = (st.ExcludeAny ?? new List<string>()).Select(k => Normalize(k, norm)).Where(k => k.Length > 0).ToList();
                var sheetAny = (st.XlsxSheetAny ?? new List<string>()).Select(k => Normalize(k, norm)).Where(k => k.Length > 0).ToList();
                var layerAny = (st.DxfLayerAny ?? new List<string>()).Select(k => Normalize(k, norm)).Where(k => k.Length > 0).ToList();
                var importAny = (st.CodeImportAny ?? new List<string>()).Select(k => Normalize(k, norm)).Where(k => k.Length > 0).ToList();
                int removed = 0;
                foreach (var u in units.Where(x => x.Kept))
                {
                    string why = null;
                    if (st.MinSizeBytes.HasValue && u.SizeBytes < st.MinSizeBytes.Value) why = "smaller_than_min_size";
                    else if (st.MaxSizeBytes.HasValue && u.SizeBytes > st.MaxSizeBytes.Value) why = "larger_than_max_size";
                    else if (nameRule.DropReason(u.Name, u.Path) is string byName) why = byName;
                    else if ((u.Width <= 0 || u.Height <= 0) && (st.ImageMinWidthPx.HasValue || st.ImageMinHeightPx.HasValue || !string.IsNullOrEmpty(st.ImageOrientation))) why = "image_size_unknown";
                    else if (st.ImageMinWidthPx.HasValue && u.Width < st.ImageMinWidthPx.Value) why = "image_too_narrow";
                    else if (st.ImageMinHeightPx.HasValue && u.Height < st.ImageMinHeightPx.Value) why = "image_too_short";
                    else if (!string.IsNullOrEmpty(st.ImageOrientation) && Orientation(u) != st.ImageOrientation.Trim().ToLowerInvariant()) why = "image_orientation";
                    else if (st.ImageRequireExif && !u.HasExif) why = "no_exif";
                    else if (st.DocxMinTables.HasValue && u.TableCount < st.DocxMinTables.Value) why = "too_few_tables";
                    else if (st.PptxMinSlides.HasValue && u.SlideCount < st.PptxMinSlides.Value) why = "too_few_slides";
                    else if (st.DxfMinEntities.HasValue && u.EntityCount < st.DxfMinEntities.Value) why = "too_few_entities";
                    else if (!string.IsNullOrEmpty(st.PdfOrientation) && PdfOrientation(u) != st.PdfOrientation.Trim().ToLowerInvariant()) why = "pdf_orientation";
                    else if (st.PdfMinWidthPt.HasValue && u.WidthPt < st.PdfMinWidthPt.Value) why = "pdf_too_narrow";
                    else if (st.PdfMaxWidthPt.HasValue && (u.WidthPt <= 0 || u.WidthPt > st.PdfMaxWidthPt.Value)) why = "pdf_too_wide";
                    else if (st.PdfMinVectorPrimitives.HasValue && u.VectorPrimitives < st.PdfMinVectorPrimitives.Value
                        && !(st.PdfAllowRasterFallback && u.ImageCount > 0)) why = "too_few_vectors";
                    else if (st.RequireNonEmptyText && !u.HasText) why = "no_text";
                    else if (reqAny.Count > 0 && !reqAny.Any(k => MatchesFileOrText(u, k))) why = "required_text_missing";
                    else if (reqAll.Count > 0 && !reqAll.All(k => MatchesFileOrText(u, k))) why = "required_text_missing";
                    else if (exAny.Count > 0 && exAny.Any(k => ContainsKeyword(NText(u), k))) why = "excluded_text";
                    else if (sheetAny.Count > 0 && !u.SheetNames.Any(sn => sheetAny.Any(k => Normalize(sn, norm).Contains(k)))) why = "no_matching_sheet";
                    else if (st.XlsxRequireFormulas && !u.HasFormulas) why = "no_formulas";
                    else if (layerAny.Count > 0 && !(u.Layers?.Any(ly => layerAny.Any(k => Normalize(ly, norm).Contains(k))) ?? false)) why = "no_matching_layer";
                    else if (importAny.Count > 0 && !(u.Imports?.Any(im => importAny.Any(k => Normalize(im, norm).Contains(k))) ?? false)) why = "no_matching_import";
                    if (why == null) continue;
                    u.Kept = false; u.DropStage = st.Name; u.DropReason = why;
                    removed++;
                }
                alive -= removed;
                funnel.Add(new { stage = st.Name, label = st.Label ?? st.Name, remaining = alive, removed });
            }
            var compiledBuckets = (spec.ClassifyBuckets ?? new List<PipelineBucket>())
                .Select(b => (b.Name, Keys: (b.MatchAny ?? new List<string>()).Select(k => Normalize(k, norm)).Where(k => k.Length > 0).ToList()))
                .Where(b => b.Keys.Count > 0)
                .ToList();
            // Pass 1: Filename / subfolder path takes precedence (e.g. "Sample JLPT N3 Grammar Deck.txt" -> N3 even if body text mentions N1).
            foreach (var b in compiledBuckets)
                foreach (var u in units.Where(x => x.Kept && x.Bucket == null))
                    if (b.Keys.Any(k => ContainsKeyword(NPath(u), k))) u.Bucket = b.Name;
            // Pass 2: Body text match for remaining unbucketed units.
            foreach (var b in compiledBuckets)
                foreach (var u in units.Where(x => x.Kept && x.Bucket == null))
                    if (b.Keys.Any(k => ContainsKeyword(NText(u), k))) u.Bucket = b.Name;
            return funnel;
        }

        private static bool SafeMatch(Regex rx, string s)
        {
            try { return rx.IsMatch(s ?? ""); } catch (RegexMatchTimeoutException) { return false; }
        }

        private static string Orientation(PipelineUnit u) =>
            u.Width <= 0 || u.Height <= 0 ? "unknown" : u.Width > u.Height ? "landscape" : u.Width < u.Height ? "portrait" : "square";

        private static string PdfOrientation(PipelineUnit u) =>
            u.WidthPt <= 0 || u.HeightPt <= 0 ? "unknown" : u.WidthPt > u.HeightPt ? "landscape" : u.WidthPt < u.HeightPt ? "portrait" : "square";

        /// <summary>NFKC (full-width letters / digits → ASCII), optional whitespace removal (CAD kerning: 天 井 伏 図), case.</summary>
        internal static string Normalize(string s, PipelineNormalize n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (n.Nfkc || n.AsciiAlnum) s = TextFolding.SafeNormalize(s, NormalizationForm.FormKC);
            if (n.StripWhitespace) s = Regex.Replace(s, @"\s+", "");
            if (n.CaseInsensitive) s = s.ToUpperInvariant();
            return s;
        }

        // ---- result (no extracted text; sheet names only when content may be shown)

        private static object Result(string runId, PipelineSpec spec, List<PipelineUnit> units, Dictionary<string, long> meta,
            List<object> funnel, long elapsedMs, bool contentBlind, int sampleLimit)
        {
            long M(string k) => meta.TryGetValue(k, out long v) ? v : 0;
            var kept = units.Where(u => u.Kept).ToList();
            var full = new List<object>
            {
                new { stage = "discovered", label = L.T("対象のファイル"), remaining = M("discovered"), removed = 0L },
            };
            long afterGuards = M("candidates");
            full.Add(new { stage = "guards", label = L.T("非公開・クラウド専用・除外名を除く"), remaining = afterGuards, removed = M("discovered") - afterGuards });
            long nonTextPruned = M("nontext_pruned");
            if (nonTextPruned > 0)
            {
                afterGuards -= nonTextPruned;
                full.Add(new { stage = "nontext_prefilter", label = L.T("本文のないバイナリ・画像等を除外"), remaining = afterGuards, removed = nonTextPruned });
            }
            long ftsPruned = M("fts_pruned");
            if (ftsPruned > 0)
                full.Add(new { stage = "content_index_prefilter", label = L.T("本文インデックスで事前絞り込み"), remaining = afterGuards - ftsPruned, removed = ftsPruned });
            full.Add(new { stage = "deduplicate_sha256", label = L.T("重複を除く（SHA-256）"), remaining = M("unique_files"), removed = M("dedup_skipped") });
            full.AddRange(funnel);
            // Tracker 1.11 / 2.4: never a sheet name in a tool result (comes from inside the workbook); pages are "Page N".
            string Label(PipelineUnit u) => u.UnitIndex == 0 ? null : (spec.Unit == "page" ? "Page " : "Sheet ") + u.UnitIndex;
            long noTextLayer = spec.MetadataOnly ? 0 : units.Count(u => string.IsNullOrEmpty(u.Error) && u.Ext == "PDF" && !u.HasText);
            bool budgetHit = M("time_budget_exceeded") == 1;
            long uncheckedFiles = M("unchecked_files");
            string noteText = budgetHit
                ? L.F("時間の上限（{0} 秒）に達したため、残り {1:N0} 件は未確認のまま途中結果を返しました。types や roots を絞るか time_budget_sec を増やして再実行するか、現在の run_id の結果をそのまま plan_pipeline_output に渡せます。",
                    M("time_budget_sec") > 0 ? M("time_budget_sec") : DefaultTimeBudgetSec, uncheckedFiles)
                : M("fts_pruned") > 0
                    ? L.T("本文インデックスで一致候補だけに事前絞り込みしました（別の語句に変えるときは action=\"run\" で再実行してください）。結果を出力するときは plan_pipeline_output。")
                    : L.T("ステージの条件を変えるときは action=\"refine\" と run_id（ファイルを読み直さず約 1 秒）。結果をコピー・移動・整理・バッチ分け・一覧 CSV にするときは plan_pipeline_output。");
            return new
            {
                ok = true,
                run_id = runId,
                preset_name = spec.Name,
                unit = spec.Unit,
                source_files_total = M("discovered"),
                skipped_private = M("skipped_private"),
                skipped_cloud_only = M("skipped_cloud_only"),
                skipped_excluded_name = M("skipped_excluded_name"),
                unique_files = M("unique_files"),
                dedup_skipped = M("dedup_skipped"),
                read_errors = M("errors"),
                unreadable_folders = M("unreadable_folders"),
                no_text_layer = noTextLayer,
                candidates_truncated = M("truncated") == 1,
                time_budget_exceeded = budgetHit,
                unchecked_files = uncheckedFiles,
                total_units = units.Count,
                kept_units = kept.Count,
                kept_files = kept.Select(u => u.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                elapsed_ms = elapsedMs,
                funnel = full,
                buckets = kept.Where(u => u.Bucket != null).GroupBy(u => u.Bucket).Select(g => new { name = g.Key, count = g.Count() }).ToList(),
                items = kept.Take(sampleLimit).Select((u, i) => new
                {
                    index = i + 1,
                    name = u.Name,
                    path = u.Path,
                    unit_label = Label(u),
                    size_bytes = u.SizeBytes,
                    modified = DateTimeOffset.FromUnixTimeMilliseconds(u.ModifiedUtcMs).LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    width = u.Width > 0 ? u.Width : (int?)null,
                    height = u.Height > 0 ? u.Height : (int?)null,
                    bucket = u.Bucket,
                    status = "kept",
                }).ToList(),
                sample_dropped = units.Where(u => !u.Kept).Take(Math.Min(20, sampleLimit)).Select(u => new
                {
                    name = u.Name,
                    unit_label = Label(u),
                    drop_stage = u.DropStage,
                    drop_reason = u.DropReason,
                }).ToList(),
                note = noteText,
            };
        }

        /// <summary>the run's current spec (incl. refined stages) as a user preset.</summary>
        public object SaveFromRun(string runId, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException(L.T("パイプラインの名前を指定してください。"));
            if (!_store.TryLoad(runId ?? "", out var spec, out _, out _))
                throw new ArgumentException(L.F("run_id「{0}」の結果が見つからないか、期限（24 時間）切れです。もう一度 run してください。", runId));
            string basedOn = spec.Name;
            spec.Name = name.Trim();
            spec.Description = string.IsNullOrWhiteSpace(basedOn) ? L.T("画面から保存") : L.F("「{0}」をもとに画面から保存", basedOn);
            _presets.SaveUser(spec);
            return new { ok = true, name = spec.Name };
        }

        // ---- plan_pipeline_output (tracker 1.9: report_only; 1.10 split_batches follows)

        /// <summary>
        /// Builds the output plan for a run. Recomputes the kept units from the checkpoint (spec + facts), prepares the
        /// CSV in the private pipelines folder, and hands a normal plan to the planner (UI-only ✓ Execute, ↶ Undo).
        /// </summary>
        public LocalPlan PlanOutput(JsonElement args, LocalOperationPlanner planner, CancellationToken ct = default)
        {
            string runId = Str(args, "run_id") ?? throw new ArgumentException(L.T("run_id を指定してください。"));
            string mode = (Str(args, "output_mode") ?? "report_only").Trim().ToLowerInvariant();
            string dest = Str(args, "destination_dir");
            if (dest != null) dest = Environment.ExpandEnvironmentVariables(dest);   // the CSV path was not expanded
            string profileDest = Str(args, "profile_destination");
            if (string.IsNullOrWhiteSpace(dest) && !(mode == "organize_files" && !string.IsNullOrWhiteSpace(profileDest)))
                throw new ArgumentException(L.T("destination_dir（保存先フォルダ）を指定してください。"));
            if (!_store.TryLoad(runId, out var spec, out var units, out _))
                throw new ArgumentException(L.F("run_id「{0}」の結果が見つからないか、期限（24 時間）切れです。もう一度 run してください。", runId));
            Evaluate(spec, units);
            var kept = units.Where(u => u.Kept).ToList();
            if (kept.Count == 0) throw new ArgumentException(L.T("この実行で残ったファイルがありません。条件を見直してください。"));
            string stem = SafeStem(Str(args, "output_stem") ?? spec.Name ?? "pipeline");
            switch (mode)
            {
                case "report_only":
                {
                    string staged = Stage(BuildIndexCsv(kept, spec), stem + "_index.csv");
                    return planner.PlanPipelineReport(dest, stem + "_index.csv", staged, Str(args, "conflict_mode"));
                }
                case "split_batches":
                    return PlanBatches(args, kept, dest, stem, planner, ct);
                case "organize_files":
                    return PlanOrganizeFiles(args, kept, dest, profileDest, stem, planner, ct);
                case "assemble_pdf":
                    throw new ArgumentException(L.F("output_mode「{0}」はまだ使えません（今は report_only / split_batches / organize_files）。", mode));
                default:
                    throw new ArgumentException(L.T("output_mode は report_only / split_batches / organize_files / assemble_pdf のいずれかです。"));
            }
        }

        /// <summary>
        /// Phase 2.7: organizes kept files into folders by classify_buckets, group_by (type / alpha / year / …),
        /// and/or OrganizationProfile destination (profile_destination + values), as one PlanOrganize copy/move plan,
        /// plus an attached <stem>_organize_index.csv manifest (recycled cleanly on Undo).
        /// </summary>
        private LocalPlan PlanOrganizeFiles(JsonElement args, List<PipelineUnit> kept, string dest, string profileDest, string stem, LocalOperationPlanner planner, CancellationToken ct)
        {
            string op = (Str(args, "operation") ?? "copy").Trim().ToLowerInvariant();
            if (op != "copy" && op != "move") throw new ArgumentException(L.T("operation は copy か move です。"));
            string conflict = Str(args, "conflict_mode") ?? "rename";
            string groupBy = (Str(args, "group_by") ?? "").Trim().ToLowerInvariant();
            string unbucketed = SafeStem(Str(args, "unbucketed_folder") ?? L.T("その他"));

            var profileValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Object)
                foreach (var prop in vals.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                        profileValues[prop.Name] = prop.Value.GetString();

            // Deduplicate kept units by file path (preserving the first assigned bucket for multi-sheet/page runs).
            var fileToBucket = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in kept)
                if (!fileToBucket.ContainsKey(u.Path)) fileToBucket[u.Path] = u.Bucket;
                else if (string.IsNullOrEmpty(fileToBucket[u.Path]) && !string.IsNullOrEmpty(u.Bucket)) fileToBucket[u.Path] = u.Bucket;

            var orderedFiles = fileToBucket.Keys.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            bool hasAssignedBuckets = fileToBucket.Values.Any(b => !string.IsNullOrWhiteSpace(b));
            bool useBuckets = hasAssignedBuckets && (string.IsNullOrEmpty(groupBy) || groupBy == "bucket");

            // Resolve base destination when grouping by classify_buckets under a profile_destination.
            string expandedBase = string.IsNullOrWhiteSpace(dest) ? null : Environment.ExpandEnvironmentVariables(dest);
            string resolvedCsvDir = expandedBase;
            var buckets = new List<OrganizeBucket>();

            if (useBuckets)
            {
                if (expandedBase == null && !string.IsNullOrWhiteSpace(profileDest))
                {
                    var profile = planner.ProfileSource?.Invoke();
                    if (profile?.LoadError != null)
                        throw new ArgumentException(L.F("整理プロファイル (organization_profile.json) を読み込めません: {0}", profile.LoadError));
                    var probe = new OrganizeBucket { ProfileDestination = profileDest, Values = profileValues };
                    expandedBase = LocalOperationPlanner.ResolveProfileDestination(profile, probe, out string perr);
                    if (expandedBase == null) throw new ArgumentException(perr ?? L.T("整理プロファイルの保存先を解決できませんでした。"));
                    resolvedCsvDir = expandedBase;
                }
                var grouped = orderedFiles
                    .GroupBy(p => string.IsNullOrWhiteSpace(fileToBucket[p]) ? unbucketed : fileToBucket[p], StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (grouped.Count > MaxBatches)
                    throw new ArgumentException(L.F("バケット数が上限（{0} 個）を超えています（{1} 個）。", MaxBatches, grouped.Count));
                foreach (var g in grouped)
                {
                    string folderName = SafeStem(g.Key);
                    buckets.Add(new OrganizeBucket
                    {
                        Name = g.Key,
                        DestinationDir = Path.Combine(expandedBase, folderName),
                        Sources = g.ToList(),
                    });
                }
            }
            else
            {
                string effectiveGroupBy = (string.IsNullOrEmpty(groupBy) || groupBy == "bucket") ? "none" : groupBy;
                buckets.Add(new OrganizeBucket
                {
                    Name = stem,
                    DestinationDir = expandedBase,
                    ProfileDestination = expandedBase == null ? profileDest : null,
                    Values = profileValues,
                    GroupBy = effectiveGroupBy,
                    Sources = orderedFiles,
                });
            }

            var plan = planner.PlanOrganize(op, buckets, conflict, ct: ct);
            bool writeCsv = !(args.TryGetProperty("write_index_csv", out var w) && w.ValueKind == JsonValueKind.False);
            string csvDir = resolvedCsvDir ?? plan.DestinationRoot;
            if (writeCsv && !string.IsNullOrWhiteSpace(csvDir) && plan.Items.Any(i => i.Status == "ok"))
            {
                var rows = plan.Items.Where(i => i.Status == "ok" && !i.Generated).ToList();
                var sb = new StringBuilder("bucket,file_name,source_path,destination_path,size_bytes\r\n");
                foreach (var it in rows)
                {
                    sb.Append(string.Join(",", new[]
                    {
                        it.Bucket ?? "",
                        Path.GetFileName(it.Destination ?? it.Source),
                        it.Source ?? "",
                        it.Destination ?? "",
                        it.SizeBytes.ToString(CultureInfo.InvariantCulture),
                    }.Select(CsvField))).Append("\r\n");
                }
                var enc = new UTF8Encoding(true);
                string staged = Stage(enc.GetPreamble().Concat(enc.GetBytes(sb.ToString())).ToArray(), stem + "_organize_index.csv");
                planner.AttachGeneratedFile(plan, csvDir, stem + "_organize_index.csv", staged, conflict, allowCreateParent: true);
            }
            return plan;
        }

        public const int MaxBatches = 20;   // plan_organize's bucket limit

        /// <summary>
        /// the kept files (by path) into N balanced folders <stem>_batch_k_of_N (divmod: the first
        /// "remainder" batches get one more), as one plan_organize copy / move plan, plus <stem>_batches_index.csv.
        /// </summary>
        private LocalPlan PlanBatches(JsonElement args, List<PipelineUnit> kept, string dest, string stem, LocalOperationPlanner planner, CancellationToken ct)
        {
            int n = Int(args, "split_batches") ?? 0;
            var files = kept.Select(u => u.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            if (n < 2 || n > MaxBatches) throw new ArgumentException(L.F("split_batches は 2〜{0} の数で指定してください。", MaxBatches));
            if (n > files.Count) throw new ArgumentException(L.F("ファイルが {0} 件なので {1} 個には分けられません。", files.Count, n));
            string op = (Str(args, "operation") ?? "copy").Trim().ToLowerInvariant();
            if (op != "copy" && op != "move") throw new ArgumentException(L.T("operation は copy か move です。"));
            string conflict = Str(args, "conflict_mode") ?? "rename";
            var sizes = BatchSizes(files.Count, n);
            var buckets = new List<OrganizeBucket>();
            int at = 0;
            for (int k = 0; k < n; k++)
            {
                string name = $"{stem}_batch_{k + 1}_of_{n}";
                buckets.Add(new OrganizeBucket { Name = name, DestinationDir = Path.Combine(Environment.ExpandEnvironmentVariables(dest), name), Sources = files.Skip(at).Take(sizes[k]).ToList() });
                at += sizes[k];
            }
            var plan = planner.PlanOrganize(op, buckets, conflict, ct: ct);
            bool writeCsv = !(args.TryGetProperty("write_index_csv", out var w) && w.ValueKind == JsonValueKind.False);
            if (writeCsv)
            {
                // The CSV lists where each file will go, as planned (rows only for items that will run).
                var rows = plan.Items.Where(i => i.Status == "ok" && !i.Generated).ToList();
                var sb = new StringBuilder("batch,batch_index,file_name,source_path,destination_path,size_bytes\r\n");
                int idx = 0;
                string lastBatch = null;
                foreach (var it in rows)
                {
                    if (it.Bucket != lastBatch) { idx = 0; lastBatch = it.Bucket; }
                    idx++;
                    sb.Append(string.Join(",", new[] { it.Bucket ?? "", idx.ToString(CultureInfo.InvariantCulture), Path.GetFileName(it.Destination ?? it.Source),
                        it.Source ?? "", it.Destination ?? "", it.SizeBytes.ToString(CultureInfo.InvariantCulture) }.Select(CsvField))).Append("\r\n");
                }
                var enc = new UTF8Encoding(true);
                string staged = Stage(enc.GetPreamble().Concat(enc.GetBytes(sb.ToString())).ToArray(), stem + "_batches_index.csv");
                planner.AttachGeneratedFile(plan, dest, stem + "_batches_index.csv", staged, conflict);
            }
            return plan;
        }

        /// <summary>divmod split: 298 into 4 → 75, 75, 74, 74.</summary>
        internal static int[] BatchSizes(int total, int n)
        {
            int q = total / n, r = total % n;
            return Enumerable.Range(0, n).Select(k => q + (k < r ? 1 : 0)).ToArray();
        }

        private static readonly Regex ReservedDeviceNameRx = new Regex(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        internal static string SafeStem(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s.Trim()) sb.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            string r = sb.ToString().Trim(' ', '.');
            if (r.Length == 0) r = "pipeline";
            if (r.Length > 80) r = r.Substring(0, 80).TrimEnd(' ', '.');
            // Scan P5: Windows reserved device names (CON, NUL, COM1, …, also "CON.txt") cannot be folder/file names.
            string baseName = r.Split('.')[0].TrimEnd(' ');
            if (ReservedDeviceNameRx.IsMatch(baseName)) r = "_" + r;
            return r;
        }

        /// <summary>
        /// Writes a prepared file as staged\<unique>\<fileName>: under its real name, so the plan card shows
        /// "<stem>_index.csv" (not a random name), in its own folder so two plans never collide.
        /// </summary>
        private string Stage(byte[] content, string fileName)
        {
            string dir = _store.StagedDir;
            Directory.CreateDirectory(dir);
            foreach (string old in Directory.GetDirectories(dir))   // staged files of plans that were never executed
                try { if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(old) > PipelineCheckpointStore.Ttl) Directory.Delete(old, true); } catch { }
            foreach (string old in Directory.GetFiles(dir))         // older layout (one file per plan)
                try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(old) > PipelineCheckpointStore.Ttl) File.Delete(old); } catch { }
            string sub = Path.Combine(dir, Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(sub);
            string path = Path.Combine(sub, fileName);
            File.WriteAllBytes(path, content);
            return path;
        }

        /// <summary>UTF-8 with BOM (Japanese names open cleanly in Excel); every field quoted; formula-like cells defused.
        /// Tracker N.3: when keywords exist on the spec, appends a local-only matched_context column (never sent to cloud LLMs).</summary>
        internal static byte[] BuildIndexCsv(List<PipelineUnit> kept, PipelineSpec spec = null)
        {
            var keywords = CollectReportKeywords(spec);
            bool withContext = keywords.Count > 0;
            var sb = new StringBuilder();
            sb.Append(withContext
                ? "index,file_name,path,unit,size_bytes,modified,width,height,bucket,matched_context\r\n"
                : "index,file_name,path,unit,size_bytes,modified,width,height,bucket\r\n");
            int i = 0;
            foreach (var u in kept)
            {
                i++;
                string modified = DateTimeOffset.FromUnixTimeMilliseconds(u.ModifiedUtcMs).LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                var fields = new List<string>
                {
                    i.ToString(CultureInfo.InvariantCulture), u.Name, u.Path, u.UnitLabel ?? "", u.SizeBytes.ToString(CultureInfo.InvariantCulture), modified,
                    u.Width > 0 ? u.Width.ToString(CultureInfo.InvariantCulture) : (u.WidthPt > 0 ? Math.Round(u.WidthPt).ToString(CultureInfo.InvariantCulture) : ""),
                    u.Height > 0 ? u.Height.ToString(CultureInfo.InvariantCulture) : (u.HeightPt > 0 ? Math.Round(u.HeightPt).ToString(CultureInfo.InvariantCulture) : ""),
                    u.Bucket ?? "",
                };
                if (withContext) fields.Add(ExtractKeywordContext(u.Text, keywords));
                sb.Append(string.Join(",", fields.Select(CsvField))).Append("\r\n");
            }
            var utf8Bom = new UTF8Encoding(true);
            return utf8Bom.GetPreamble().Concat(utf8Bom.GetBytes(sb.ToString())).ToArray();
        }

        private static List<string> CollectReportKeywords(PipelineSpec spec)
        {
            var list = new List<string>();
            if (spec == null) return list;
            void AddRange(IEnumerable<string> ks)
            {
                if (ks == null) return;
                foreach (string k in ks)
                    if (!string.IsNullOrWhiteSpace(k) && !list.Contains(k, StringComparer.OrdinalIgnoreCase)) list.Add(k.Trim());
            }
            foreach (var st in spec.Stages ?? new List<PipelineStage>()) { AddRange(st.RequireAny); AddRange(st.RequireAll); }
            foreach (var b in spec.ClassifyBuckets ?? new List<PipelineBucket>()) AddRange(b.MatchAny);
            return list;
        }

        private static string ExtractKeywordContext(string rawText, List<string> keywords)
        {
            if (string.IsNullOrWhiteSpace(rawText) || keywords == null || keywords.Count == 0) return "";
            string flat = Regex.Replace(rawText, @"\s+", " ").Trim();
            string normFlat = TextFolding.SafeNormalize(flat, NormalizationForm.FormKC);
            foreach (string kw in keywords)
            {
                string normKw = TextFolding.SafeNormalize(kw, NormalizationForm.FormKC);
                int idx = normFlat.IndexOf(normKw, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                int start = Math.Max(0, idx - 40);
                int len = Math.Min(normFlat.Length - start, 120);
                string snippet = normFlat.Substring(start, len).Trim();
                // With what is around it: the word "password:" may stand just before the excerpt.
                int from = Math.Max(0, start - 120);
                if (SecretContentScanner.ContainsSecret(normFlat.Substring(from, Math.Min(normFlat.Length - from, start - from + len + 120)))) return "[secret redacted]";
                if (start > 0) snippet = "…" + snippet;
                if (start + len < normFlat.Length) snippet += "…";
                return snippet;
            }
            return "";
        }

        internal static string CsvField(string s)
        {
            s = TextFolding.EscapeBidi(s ?? "");
            if (s.Length > 0 && "=+-@\t\r".IndexOf(s[0]) >= 0) s = "'" + s;   // CSV / formula injection
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        // ---- json helpers

        private static string Str(JsonElement a, string k) =>
            a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static int? Int(JsonElement a, string k) =>
            a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : (int?)null;

        private static List<string> StrList(JsonElement a, string k)
        {
            var l = new List<string>();
            if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array)
                foreach (var e in v.EnumerateArray()) if (e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())) l.Add(e.GetString());
            return l;
        }
    }
}
