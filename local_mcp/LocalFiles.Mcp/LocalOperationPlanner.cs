using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Dry-run planner for all Phase 2 local file mutations:
    ///   - plan_move / plan_copy / plan_create_folder / plan_local_results
    ///   - plan_rename (direct NTFS case-rename in OneDrive; 2-step temp staging ONLY for swaps/cycles)
    ///   - plan_recycle (Recycle Bin only + live empty-folder check + policy/capacity pre-check)
    ///   - plan_archive / plan_extract (CP932/0x7075/Mac UTF-8 + NFD->NFC + hostile-entry + Zip-Bomb guards)
    /// </summary>
    public sealed class LocalOperationPlanner : IDisposable
    {
        private readonly LocalMcpConfig _config;
        private readonly LocalPathGuard _guard;
        private readonly LocalIndexService _index;
        private readonly AlphaGrouper _grouper;
        private readonly byte[] _confirmKey;
        private readonly string _confirmSecret;
        private readonly ConcurrentDictionary<string, LocalPlan> _plans = new ConcurrentDictionary<string, LocalPlan>(StringComparer.Ordinal);

        private static readonly Regex StripCopySuffixRx = new Regex(@"(?:\s*\(\d+\)|\s+-\s*コピー(?:\s*\(\d+\))?|\s+-\s*Copy(?:\s*\(\d+\))?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Organization profile (U1), read fresh for every plan so Settings changes apply at once.</summary>
        public Func<OrganizationProfile> ProfileSource { get; set; } = () => OrganizationProfile.LoadOrCreate();

        public LocalOperationPlanner(LocalMcpConfig config, LocalPathGuard guard, LocalIndexService index, string confirmSecret = null)
        {
            _config = config ?? new LocalMcpConfig();
            _guard = guard ?? new LocalPathGuard(_config);
            _index = index;
            _grouper = new AlphaGrouper(_config.AlphaStripPrefixes);
            _confirmSecret = confirmSecret;
            _confirmKey = !string.IsNullOrEmpty(confirmSecret)
                ? Encoding.UTF8.GetBytes(confirmSecret)
                : GenerateRandomKey();
        }

        private static byte[] GenerateRandomKey()
        {
            var buf = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(buf);
            return buf;
        }

        public bool TryTakePlan(string planId, string confirmToken, out LocalPlan plan, out string error) =>
            TryTakePlan(planId, confirmToken, null, out plan, out error);

        /// <summary>
        /// U4 selective approval: items the user unchecked (indices into plan.Items) become "skip" before running.
        /// Excluding only removes work, so the rest of the plan's checks still hold; blocked items must be
        /// excluded for the plan to run, and plan-level blocked reasons still refuse it.
        /// </summary>
        public bool TryTakePlan(string planId, string confirmToken, ICollection<int> excludedIndices, out LocalPlan plan, out string error)
        {
            plan = null;
            error = null;
            PruneExpiredPlans();

            if (string.IsNullOrWhiteSpace(planId) || !_plans.TryGetValue(planId, out var found))
            {
                error = L.T("指定された計画が見つからないか、期限切れ（30分）になりました。もう一度計画を作成してください。");
                return false;
            }
            bool tokenOk = ConstantTimeEquals(found.ConfirmToken, confirmToken) ||
                           (!string.IsNullOrEmpty(_confirmSecret) && ConstantTimeEquals(_confirmSecret, confirmToken));
            if (!tokenOk)
            {
                error = L.T("確認トークン (confirm_token) が一致しません。UI の「実行する」ボタンから承認してください。");
                return false;
            }
            var excluded = new HashSet<int>((excludedIndices ?? Array.Empty<int>()).Where(i => i >= 0 && i < found.Items.Count));
            if (excluded.Count == 0)
            {
                if (!found.CanExecute)
                {
                    error = L.T("この計画は安全チェックに引っかかっているため実行できません: ") + string.Join(" / ", found.BlockedReasons);
                    return false;
                }
            }
            else
            {
                if (found.BlockedReasons.Count > 0)
                {
                    error = L.T("この計画は安全チェックに引っかかっているため実行できません: ") + string.Join(" / ", found.BlockedReasons);
                    return false;
                }
                bool blockedLeft = found.Items.Where((it, i) => it.Status == "blocked" && !excluded.Contains(i)).Any();
                if (blockedLeft)
                {
                    error = L.T("実行できない（ブロックされた）項目が選択されたままです。チェックを外してから実行してください。");
                    return false;
                }
                if (!found.Items.Where((it, i) => it.Status == "ok" && !excluded.Contains(i)).Any())
                {
                    error = L.T("実行する項目が選択されていません。");
                    return false;
                }
                if (found.OperationType == "rename")
                {
                    // M3: a kept rename whose new name is the source of an excluded rename (swap A<->B, chain A->B->C)
                    // can no longer work: that file stays where it is.
                    var excludedSources = new HashSet<string>(found.Items.Where((it, i) => excluded.Contains(i) && it.Source != null).Select(it => it.Source), StringComparer.OrdinalIgnoreCase);
                    if (found.Items.Where((it, i) => it.Status == "ok" && !excluded.Contains(i)).Any(it => it.Destination != null && excludedSources.Contains(it.Destination)))
                    {
                        error = L.T("入れ替え・連鎖の名前変更の一部だけを外すことはできません。関連する項目をまとめて選択または除外してください。");
                        return false;
                    }
                }
            }
            if (!_plans.TryRemove(planId, out plan))
            {
                error = L.T("この計画はすでに実行済みです。");
                return false;
            }
            if (excluded.Count > 0)
            {
                foreach (int i in excluded)
                {
                    var it = plan.Items[i];
                    if (it.Status == "ok" || it.Status == "blocked") { it.Status = "skip"; it.Reason = L.T("ユーザーが除外しました。"); }
                }
                plan.ActionableCount = plan.Items.Count(i => i.Status == "ok");
                plan.SkippedCount = plan.Items.Count(i => i.Status == "skip");
                plan.BlockedCount = 0;
                plan.CanExecute = true;
                plan.TotalBytes = plan.Items.Where(i => i.Status == "ok").Sum(i => i.SizeBytes);
            }
            return true;
        }

        private static readonly HashSet<string> DataFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Data", "Datasets", "Dataset", "Image", "Images", "Pictures", "Photos", "PDF", "写真", "画像", "データ" };
        private static readonly HashSet<string> CodeFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Code", "src", "Python", "CSharp", "C#", "C++", "Cpp", "Scripts", "Projects" };
        private static readonly HashSet<string> DataFileExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".zip", ".7z", ".rar", ".pdf", ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".csv", ".xlsx", ".xls", ".docx", ".mp4", ".mov" };

        /// <summary>A folder that is a code project: a manifest at its top level, or several source files.</summary>
        internal static bool LooksLikeCodeProject(string dir)
        {
            try
            {
                if (Directory.Exists(Path.Combine(dir, ".git"))) return true;
                int src = 0;
                foreach (string f in Directory.EnumerateFiles(dir).Take(300))
                {
                    string n = Path.GetFileName(f), e = Path.GetExtension(f);
                    if (n.Equals("package.json", StringComparison.OrdinalIgnoreCase) || n.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase)
                        || n.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase) || n.Equals("setup.py", StringComparison.OrdinalIgnoreCase)
                        || n.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) || n.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase)
                        || e.Equals(".sln", StringComparison.OrdinalIgnoreCase) || e.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                        || e.Equals(".vcxproj", StringComparison.OrdinalIgnoreCase)) return true;
                    if (e == ".py" || e == ".cs" || e == ".cpp" || e == ".h" || e == ".js" || e == ".ts" || e == ".java" || e == ".go") src++;
                }
                return src >= 3;
            }
            catch { return false; }
        }

        private static bool HasFolderNamed(string path, HashSet<string> names, bool lastOnly)
        {
            var parts = (path ?? "").TrimEnd('\\').Split('\\');
            return lastOnly ? parts.Length > 0 && names.Contains(parts[parts.Length - 1]) : parts.Skip(1).Any(names.Contains);
        }

        /// <summary>U12: warn when a code project is going into a data/images folder, or data files into a code folder.</summary>
        private void AddContentMismatchWarnings(LocalPlan plan)
        {
            if (plan.OperationType != "move" && plan.OperationType != "copy") return;
            var ok = plan.Items.Where(i => i.Status == "ok" && !string.IsNullOrEmpty(i.Source) && !string.IsNullOrEmpty(i.Destination)).ToList();
            foreach (var it in ok.Where(i => i.IsDirectory).Take(50))
            {
                string destParent = Path.GetDirectoryName(it.Destination) ?? "";
                if (HasFolderNamed(destParent, DataFolderNames, lastOnly: false) && !HasFolderNamed(destParent, CodeFolderNames, lastOnly: true) && LooksLikeCodeProject(it.Source))
                {
                    AddWarningOnce(plan, L.F("⚠ コードのプロジェクト「{0}」をデータ用フォルダ ({1}) へ移動します。行き先を確認してください / A code project is going into a data folder.", Path.GetFileName(it.Source), destParent));
                    break;
                }
            }
            var dataIntoCode = ok.Where(i => !i.IsDirectory && DataFileExts.Contains(Path.GetExtension(i.Source))
                && HasFolderNamed(Path.GetDirectoryName(i.Destination), CodeFolderNames, lastOnly: true)).ToList();
            if (dataIntoCode.Count >= 3 || (dataIntoCode.Count > 0 && dataIntoCode.Count == ok.Count))
                AddWarningOnce(plan, L.F("⚠ データ・画像・PDF などのファイル {0} 件をコード用フォルダへ移動します。行き先を確認してください / Data files are going into a code folder.", dataIntoCode.Count));
        }

        internal void DropPlan(string planId)
        {
            if (planId != null) _plans.TryRemove(planId, out _);
        }

        /// <summary>A file chosen together with the folder it is in goes with the folder: once, not twice.</summary>
        private static void LeaveOutWhatIsInAChosenFolder(LocalPlan plan)
        {
            var folders = new HashSet<string>(plan.Items.Where(i => i.IsDirectory && i.Status == "ok" && i.Source != null).Select(i => LocalPathGuard.TrimTrailing(i.Source)), StringComparer.OrdinalIgnoreCase);
            if (folders.Count == 0) return;
            foreach (var it in plan.Items.Where(i => i.Status == "ok" && i.Source != null))
                for (string p = Path.GetDirectoryName(LocalPathGuard.TrimTrailing(it.Source)); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                    if (folders.Contains(LocalPathGuard.TrimTrailing(p)))
                    {
                        it.Status = "skip";
                        it.Reason = L.T("一緒に選ばれたフォルダの中にあるため、フォルダごと処理されます。");
                        plan.TotalBytes = Math.Max(0, plan.TotalBytes - it.SizeBytes);
                        break;
                    }
        }

        private LocalPlan RegisterPlan(LocalPlan plan)
        {
            if (plan.OperationType == "archive" || (plan.OperationType == "recycle" && !plan.EmptyFoldersOnly)) LeaveOutWhatIsInAChosenFolder(plan);
            PruneExpiredPlans();
            try { AddContentMismatchWarnings(plan); } catch { }
            if (plan.OperationType == "rename" || plan.OperationType == "recycle")
            {
                // M5: these planners never set IsCloudOnly, so Execute handed cloud-only placeholders to the
                // Restart Manager lock check (which opens them and can trigger a download).
                foreach (var it in plan.Items)
                    if (it.Status == "ok" && !it.IsDirectory && !string.IsNullOrEmpty(it.Source) && !it.IsCloudOnly)
                        try { it.IsCloudOnly = Win32Native.IsLiveCloudOnly(it.Source); } catch { }
            }
            plan.PlanId = Guid.NewGuid().ToString("N").Substring(0, 12);
            plan.CreatedUtc = DateTime.UtcNow;
            using (var hmac = new HMACSHA256(_confirmKey))
            {
                byte[] mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(plan.PlanId + ":" + plan.OperationType));
                plan.ConfirmToken = BitConverter.ToString(mac).Replace("-", "").ToLowerInvariant().Substring(0, 32);
            }

            plan.ActionableCount = plan.Items.Count(i => i.Status == "ok");
            plan.SkippedCount = plan.Items.Count(i => i.Status == "skip");
            plan.BlockedCount = plan.Items.Count(i => i.Status == "blocked");
            plan.CanExecute = plan.BlockedCount == 0 && plan.BlockedReasons.Count == 0 && plan.ActionableCount > 0;
            _plans[plan.PlanId] = plan;
            return plan;
        }

        private void PruneExpiredPlans()
        {
            DateTime cutoff = DateTime.UtcNow.AddMinutes(-_config.PlanTtlMinutes);
            foreach (var kv in _plans)
                if (kv.Value.CreatedUtc < cutoff) _plans.TryRemove(kv.Key, out _);
        }

        private static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        // ---- 1. plan_create_folder

        public LocalPlan PlanCreateFolder(IEnumerable<string> rawPaths)
        {
            var plan = new LocalPlan { OperationType = "create_folder" };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in rawPaths ?? Enumerable.Empty<string>())
            {
                if (!_guard.CheckWriteDestinationAllowed(raw, out string canon, out string err))
                {
                    plan.Items.Add(new LocalPlanItem { Destination = raw, IsDirectory = true, Status = "blocked", Reason = err });
                    continue;
                }
                if (!seen.Add(canon)) continue;
                if (Directory.Exists(canon))
                {
                    plan.Items.Add(new LocalPlanItem { Destination = canon, IsDirectory = true, Status = "skip", Reason = L.T("既に存在します。") });
                    continue;
                }
                if (File.Exists(canon))
                {
                    plan.Items.Add(new LocalPlanItem { Destination = canon, IsDirectory = true, Status = "blocked", Reason = L.T("同名のファイルが存在します。") });
                    continue;
                }
                // Leaf-only check: parent must exist!
                string parent = Path.GetDirectoryName(canon);
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                {
                    plan.Items.Add(new LocalPlanItem { Destination = canon, IsDirectory = true, Status = "blocked", Reason = L.F("親フォルダが存在しません: {0}", parent) });
                    continue;
                }
                if (AlphaGrouper.IsReservedWindowsName(Path.GetFileName(canon)))
                {
                    plan.Items.Add(new LocalPlanItem { Destination = canon, IsDirectory = true, Status = "blocked", Reason = L.T("Windows の予約デバイス名はフォルダ名に使用できません。") });
                    continue;
                }
                if (canon.Length >= 240)
                    AddWarningOnce(plan, L.T("⚠ 作成先パスが 240 文字以上になります（エクスプローラーや一部 Office アプリで開けない場合があります）。"));

                plan.CreatesNewLeafFolder = true;
                plan.Items.Add(new LocalPlanItem { Destination = canon, IsDirectory = true, Status = "ok" });
            }
            return RegisterPlan(plan);
        }

        // ---- pipeline outputs (pipeline guide v3 §6, tracker 1.9): report_only writes one CSV index

        /// <summary>
        /// One prepared CSV (staged in the private pipelines folder) copied to destDir\fileName on ✓ Execute.
        /// Never overwrites; conflict_mode "rename" picks "name (2).csv" …; Undo recycles it if unchanged.
        /// </summary>
        public LocalPlan PlanPipelineReport(string rawDestDir, string fileName, string stagedPath, string conflictMode)
        {
            var plan = new LocalPlan { OperationType = "pipeline_report" };
            var item = GeneratedFileItem(rawDestDir, fileName, stagedPath, conflictMode, out string destDir, out string blocked);
            if (blocked != null) plan.BlockedReasons.Add(blocked);
            if (item != null) { plan.Items.Add(item); plan.TotalBytes = item.SizeBytes; plan.DestinationRoot = destDir; }
            return RegisterPlan(plan);
        }

        /// <summary>
        /// adds a generated file (the batch CSV) to an already registered plan and recomputes its counts.
        /// The plan id and token stay the same (the token covers plan id + operation type).
        /// </summary>
        public void AttachGeneratedFile(LocalPlan plan, string rawDestDir, string fileName, string stagedPath, string conflictMode, bool allowCreateParent = false)
        {
            var item = GeneratedFileItem(rawDestDir, fileName, stagedPath, conflictMode, out _, out string blocked, allowCreateParent);
            if (blocked != null) plan.BlockedReasons.Add(blocked);
            if (item != null)
            {
                if (item.Status == "ok" && plan.Items.Any(i => i.Status == "ok" && string.Equals(i.Destination, item.Destination, StringComparison.OrdinalIgnoreCase)))
                { item.Status = "blocked"; item.Reason = L.T("保存先が他の項目と同じ名前になります。"); }
                plan.Items.Add(item);
                if (item.Status == "ok") plan.TotalBytes += item.SizeBytes;
            }
            plan.ActionableCount = plan.Items.Count(i => i.Status == "ok");
            plan.SkippedCount = plan.Items.Count(i => i.Status == "skip");
            plan.BlockedCount = plan.Items.Count(i => i.Status == "blocked");
            plan.CanExecute = plan.BlockedCount == 0 && plan.BlockedReasons.Count == 0 && plan.ActionableCount > 0;
        }

        /// <summary>Checks a generated file's destination (folder allowed, exists, not never-organize, no overwrite, length).</summary>
        private LocalPlanItem GeneratedFileItem(string rawDestDir, string fileName, string stagedPath, string conflictMode, out string destDir, out string blocked, bool allowCreateParent = false)
        {
            destDir = null; blocked = null;
            if (RuleMatcher.IsNetworkPath(Environment.ExpandEnvironmentVariables(rawDestDir ?? ""))) { blocked = L.T("ネットワーク上のフォルダには保存できません。"); return null; }
            if (!_guard.CheckWriteDestinationAllowed(rawDestDir, out destDir, out string err)) { blocked = err; return null; }
            if (!allowCreateParent && !Directory.Exists(destDir)) { blocked = L.F("保存先フォルダがありません: {0}", destDir); return null; }
            if (ProfileSource?.Invoke()?.NeverOrganizeHit(destDir, includeAncestors: false) is string never)
            { blocked = L.F("保存先は整理プロファイルの「整理しないフォルダ」({0}) の中です。", never); return null; }
            string target = Path.Combine(destDir, fileName);
            if (File.Exists(target) || Directory.Exists(target))
            {
                if (!string.Equals(conflictMode, "rename", StringComparison.OrdinalIgnoreCase))
                    return new LocalPlanItem { Source = stagedPath, Destination = target, Generated = true, Status = "blocked", Reason = L.T("同じ名前のファイルが既にあります（上書きしません）。conflict_mode: \"rename\" で別名にできます。") };
                string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
                for (int n = 2; n < 1000 && (File.Exists(target) || Directory.Exists(target)); n++)
                    target = Path.Combine(destDir, $"{stem} ({n}){ext}");
            }
            if (target.Length >= 248)
                return new LocalPlanItem { Source = stagedPath, Destination = target, Generated = true, Status = "blocked", Reason = L.T("保存先のパスが長すぎます（248 文字以上）。") };
            return new LocalPlanItem { Source = stagedPath, Destination = target, Generated = true, SizeBytes = new FileInfo(stagedPath).Length, Status = "ok" };
        }

        // ---- 2. plan_move / plan_copy / plan_local_results

        private readonly Dictionary<string, Dictionary<string, int>> _scriptCountCache =
            new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] AppDataFolderNames =
        {
            "Camtasia", "Camtasia Studio", "Zoom", "My Games", "WindowsPowerShell", "PowerShell", "Custom Office Templates",
            "OneNote Notebooks", "Outlook Files", "Rainmeter", "SQL Server Management Studio", "IISExpress", "Sound recordings",
            "Visual Studio 2017", "Visual Studio 2019", "Visual Studio 2022", "Visual Studio 18", "Adobe", "Autodesk", "Inventor Server",
            "Fax", "Scanned Documents", "Snagit", "TechSmith", "Bluebeam", "Revit", "Office のカスタム テンプレート",
        };

        /// <summary>True for Documents\{known app folder} itself or anything inside it.</summary>
        internal static bool IsAppDataFolder(string path, out string folderName)
        {
            folderName = null;
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments).TrimEnd('\\') + "\\";
            if (string.IsNullOrEmpty(path) || !path.StartsWith(docs, StringComparison.OrdinalIgnoreCase)) return false;
            string first = path.Substring(docs.Length).Split('\\')[0];
            foreach (string n in AppDataFolderNames)
                if (string.Equals(first, n, StringComparison.OrdinalIgnoreCase)) { folderName = n; return true; }
            return false;
        }

        /// <summary>
        /// U3 composite organize plan: several buckets (sources -> destination) in ONE plan, so one click runs
        /// them and one Undo reverses them. Every bucket is planned with all the usual checks (PlanMoveOrCopy),
        /// then merged; across buckets, a source may appear once and two items may not land on the same path.
        /// One operation for all buckets (move or copy) and one drive, so the executor runs it unchanged.
        /// </summary>
        public LocalPlan PlanOrganize(string operation, IList<OrganizeBucket> buckets, string conflictMode = "rename", System.Threading.CancellationToken ct = default, int maxBuckets = 20)
        {
            bool isMove = !string.Equals(operation, "copy", StringComparison.OrdinalIgnoreCase);
            var plan = new LocalPlan { OperationType = isMove ? "move" : "copy" };
            if (buckets == null || buckets.Count == 0)
            {
                plan.BlockedReasons.Add(L.T("バケット（振り分け先）がありません。"));
                return RegisterPlan(plan);
            }
            if (buckets.Count > maxBuckets)
            {
                plan.BlockedReasons.Add(L.F("バケットは 1 回 20 個までです（{0} 個）。", buckets.Count));
                return RegisterPlan(plan);
            }

            var profile = ProfileSource?.Invoke();
            if (profile?.LoadError != null)
            {
                // H4: the never-organize list is unknown while the profile file is broken: plan nothing.
                plan.BlockedReasons.Add(L.F("整理プロファイル (organization_profile.json) を読み込めません。設定で修正してください: {0}", profile.LoadError));
                return RegisterPlan(plan);
            }
            int copyFiles = 0;   // H13: summed over all buckets
            long diskBytes = 0;
            var destRoots = new List<string>();
            var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (var b in buckets)
            {
                string name = string.IsNullOrWhiteSpace(b.Name) ? L.F("バケット{0}", ++n) : b.Name.Trim();
                string dest = b.DestinationDir;
                if (string.IsNullOrWhiteSpace(dest) && !string.IsNullOrWhiteSpace(b.ProfileDestination))
                {
                    dest = ResolveProfileDestination(profile, b, out string perr);
                    if (dest == null) { plan.BlockedReasons.Add(L.F("バケット「{0}」: {1}", name, perr)); continue; }
                }
                if (string.IsNullOrWhiteSpace(dest)) { plan.BlockedReasons.Add(L.F("バケット「{0}」: 保存先がありません。", name)); continue; }
                if (b.Sources == null || b.Sources.Count == 0) { plan.BlockedReasons.Add(L.F("バケット「{0}」: 対象がありません。", name)); continue; }

                // U12: explicit user layouts (Code\Photo-App\code) may create missing levels too, not only profile destinations.
                // Archiving files from several folders keeps each one's folder (training logs of two models
                // must not end up mixed in one Archive\2025 folder).
                string bucketMode = b.ConflictMode;
                if (bucketMode == null && string.Equals(b.ProfileDestination, "archive", StringComparison.OrdinalIgnoreCase)
                    && b.Sources.Select(x => Path.GetDirectoryName((x ?? "").TrimEnd('\\'))).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2)
                    bucketMode = "keep_parent_folder";
                ct.ThrowIfCancellationRequested();   // 8.5 / M19: Stop between buckets
                var sub = PlanMoveOrCopy(operation, b.Sources, dest, b.GroupBy ?? "none", bucketMode ?? conflictMode, null, allowProfileParents: true, ct: ct);
                _plans.TryRemove(sub.PlanId, out _);
                foreach (string r in sub.BlockedReasons) plan.BlockedReasons.Add(L.F("バケット「{0}」: {1}", name, r));
                foreach (string w in sub.Warnings) AddWarningOnce(plan, w);
                if (!string.IsNullOrEmpty(sub.DestinationRoot)) destRoots.Add(sub.DestinationRoot);
                copyFiles += sub.CopyFileCount;
                diskBytes += sub.DiskSpaceBytes;
                foreach (var it in sub.Items)
                {
                    it.Bucket = name;
                    if (!string.IsNullOrEmpty(it.Source) && !seenSources.Add(it.Source))
                    { it.Status = "blocked"; it.Reason = L.T("同じ項目が複数のバケットに含まれています。 / In more than one bucket."); }
                    else if (it.Status == "ok" && !string.IsNullOrEmpty(it.Destination) && !seenDest.Add(it.Destination))
                    {
                        if (string.Equals(bucketMode ?? conflictMode, "rename", StringComparison.OrdinalIgnoreCase))
                        {
                            // H13: conflict_mode "rename" means rename, also across buckets: "a (2).txt".
                            it.Destination = MakeUniqueDestPath(it.Destination, seenDest);
                            seenDest.Add(it.Destination);
                        }
                        else
                        { it.Status = "blocked"; it.Reason = L.T("他のバケットの項目と保存先が同じ名前になります。 / Same destination as another bucket's item."); }
                    }
                    plan.Items.Add(it);
                }
            }

            // A source inside another bucket's folder would be moved twice.
            var dirSources = new HashSet<string>(plan.Items.Where(i => i.IsDirectory && i.Status == "ok" && i.Source != null).Select(i => i.Source.TrimEnd('\\')), StringComparer.OrdinalIgnoreCase);
            foreach (var it in plan.Items.Where(i => i.Status == "ok" && i.Source != null))
            {
                // The new place counts as well: a folder that another bucket moves away would be made again, half empty.
                foreach (string at in new[] { it.Source, it.Destination })
                    for (string p = Path.GetDirectoryName((at ?? "").TrimEnd('\\') is string x && x.Length > 0 ? x : null); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                        if (dirSources.Contains(p)) { it.Status = "blocked"; it.Reason = L.T("別のバケットで移動するフォルダの中にあります。 / Inside a folder another bucket moves."); break; }
            }

            var drives = destRoots.Select(d => Path.GetPathRoot(d) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (drives.Count > 1)
                plan.BlockedReasons.Add(L.T("すべてのバケットの保存先は同じドライブにしてください。 / All buckets must be on one drive."));
            plan.DestinationRoot = CommonAncestor(destRoots) ?? destRoots.FirstOrDefault();

            var ok = plan.Items.Where(i => i.Status == "ok").ToList();
            plan.TotalBytes = ok.Sum(i => i.SizeBytes);
            if (ok.Count > _config.MaxFilesPerOp)
                plan.BlockedReasons.Add(L.F("対象が {0:N0} 件あり、1 回の上限 ({1:N0} 件) を超えています。", ok.Count, _config.MaxFilesPerOp));
            else if (copyFiles > _config.MaxFilesPerOp)
                plan.BlockedReasons.Add(L.F("コピー／別ドライブ移動の対象ファイル数が {0} となり上限 ({1:N0} 件) を超えています。", L.F("{0:N0} 件", copyFiles), _config.MaxFilesPerOp));
            // H13: cloud-only files leaving OneDrive count too (diskBytes), and free space is checked for all buckets together.
            long crossBytes = Math.Max(diskBytes, ok.Where(i => !isMove || !i.IsSameVolumeMove).Sum(i => i.SizeBytes));
            if (diskBytes > 0 && drives.Count == 1)
            {
                long required = (long)(diskBytes * 1.05);
                try
                {
                    var di = new DriveInfo(drives[0]);
                    if (di.IsReady && di.AvailableFreeSpace < required)
                        plan.BlockedReasons.Add(L.F("保存先ドライブ ({0}) の空き容量が不足しています（必要: 約 {1} / 空き: {2}）。", di.Name, FormatBytes(required), FormatBytes(di.AvailableFreeSpace)));
                }
                catch { }
            }
            if (crossBytes > _config.MaxBytesPerOp)
                plan.BlockedReasons.Add(L.F("コピー／別ドライブ移動の合計サイズ ({0}) が上限 ({1}) を超えています。", FormatBytes(crossBytes), FormatBytes(_config.MaxBytesPerOp)));
            return RegisterPlan(plan);
        }

        private static string CommonAncestor(List<string> dirs)
        {
            if (dirs == null || dirs.Count == 0) return null;
            var parts = dirs.Select(d => d.TrimEnd('\\').Split('\\')).ToList();
            int len = parts.Min(p => p.Length);
            int k = 0;
            while (k < len && parts.All(p => string.Equals(p[k], parts[0][k], StringComparison.OrdinalIgnoreCase))) k++;
            if (k == 0) return null;
            string common = string.Join("\\", parts[0].Take(k));
            return common.EndsWith(":") ? common + "\\" : common;
        }

        /// <summary>Fills a profile pattern such as Documents\Code\{language} from the bucket's values.</summary>
        internal static string ResolveProfileDestination(OrganizationProfile profile, OrganizeBucket b, out string error)
        {
            error = null;
            var d = profile?.Destinations.FirstOrDefault(x => string.Equals(x.Name, b.ProfileDestination, StringComparison.OrdinalIgnoreCase));
            if (d == null)
            {
                error = L.F("整理プロファイルに「{0}」という整理先がありません（使えるもの: {1}）。", b.ProfileDestination, string.Join(", ", profile?.Destinations.Select(x => x.Name) ?? Enumerable.Empty<string>()));
                return null;
            }
            var filled = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(d.Pattern, @"\{(\w+)\}"))
            {
                string key = m.Groups[1].Value;
                b.Values.TryGetValue(key, out string v);
                v = v?.Trim();
                if (string.IsNullOrEmpty(v)) { error = L.F("整理先「{0}」には {1} の値が必要です。", d.Name, key); return null; }
                if (key == "language")
                {
                    string folder = profile.LanguageFolders.FirstOrDefault(kv => string.Equals(kv.Key, v, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Value, v, StringComparison.OrdinalIgnoreCase)).Value;
                    if (folder == null) { error = L.F("言語「{0}」は整理プロファイルの言語フォルダにありません（{1}）。", v, string.Join(", ", profile.LanguageFolders.Keys)); return null; }
                    v = folder;
                }
                else if (key == "year" && !System.Text.RegularExpressions.Regex.IsMatch(v, @"^(19|20)\d\d$")) { error = L.F("year は 4 桁の年で指定してください: {0}", v); return null; }
                if (v.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || v == "." || v == "..") { error = L.F("{0} に使えない文字が含まれています: {1}", key, v); return null; }
                // M3: device names (CON, NUL …), Bidi controls and trailing dots/spaces make unusable or disguised folders.
                if (AlphaGrouper.IsReservedWindowsName(v) || TextFolding.ContainsBidiControl(v) || v.EndsWith(".") || v.EndsWith(" "))
                { error = L.F("{0} に使えない文字が含まれています: {1}", key, TextFolding.EscapeBidi(v)); return null; }
                filled[key] = v;
            }
            // M3: one pass, so a value such as "{year}" is inserted literally instead of being expanded again.
            return System.Text.RegularExpressions.Regex.Replace(d.Pattern, @"\{(\w+)\}", m => filled.TryGetValue(m.Groups[1].Value, out string fv) ? fv : m.Value);
        }

        internal bool IsInScriptGroup(string filePath)
        {
            // a user CONTAINER folder (Documents\Code holding Python\, Cpp\ or real projects, an inbox
            // folder, the base of a profile destination) is not a script group: its loose scripts can be sorted.
            string parent = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(parent) && IsContainerFolder(parent)) return false;
            return ScriptGroups.IsInScriptGroup(filePath, _guard.LevelARoots, _scriptCountCache);
        }

        private readonly Dictionary<string, bool> _containerCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Folder contents and the organization profile can change between plans.</summary>
        private void ClearFolderCaches()
        {
            lock (_scriptCountCache) _scriptCountCache.Clear();
            lock (_containerCache) _containerCache.Clear();
        }

        internal bool IsContainerFolder(string dir)
        {
            dir = LocalPathGuard.TrimTrailing(dir);
            lock (_containerCache)
                if (_containerCache.TryGetValue(dir, out bool cached)) return cached;
            bool result = false;
            var prof = ProfileSource?.Invoke();
            if (prof != null)
            {
                if ((prof.InboxFolders ?? new List<string>()).Any(f => string.Equals(LocalPathGuard.TrimTrailing(f ?? ""), dir, StringComparison.OrdinalIgnoreCase)))
                    result = true;
                // The literal part of a destination pattern before its first {placeholder} (Documents\Code\{language} -> Documents\Code).
                foreach (var d in prof.Destinations ?? new List<ProfileDestination>())
                {
                    if (result || string.IsNullOrEmpty(d?.Pattern)) break;
                    int brace = d.Pattern.IndexOf('{');
                    string literal = brace < 0 ? d.Pattern : d.Pattern.Substring(0, brace);
                    literal = LocalPathGuard.TrimTrailing(literal.TrimEnd('\\', '/'));
                    if (literal.Length > 0 && string.Equals(literal, dir, StringComparison.OrdinalIgnoreCase)) result = true;
                }
            }
            if (!result)
            {
                // Sub-folders named like language buckets (Python, Cpp, CSharp …) or detected projects.
                var langNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Python", "Cpp", "C++", "CSharp", "C#", "Node", "JavaScript", "TypeScript", "Java", "Go", "Rust" };
                if (prof?.LanguageFolders != null) foreach (var v in prof.LanguageFolders.Values) if (!string.IsNullOrEmpty(v)) langNames.Add(v);
                try
                {
                    foreach (string sub in Directory.EnumerateDirectories(dir).Take(500))
                    {
                        if (langNames.Contains(Path.GetFileName(sub)) || !string.IsNullOrEmpty(_index?.TryGetProjectType(sub))) { result = true; break; }
                    }
                }
                catch { }
            }
            lock (_containerCache) _containerCache[dir] = result;
            return result;
        }

        // BUG-03: cloud placeholders can only be hydrated while the sync provider is running.
        private static bool IsCloudProviderRunning()
        {
            try
            {
                var procs = System.Diagnostics.Process.GetProcessesByName("OneDrive");
                bool running = procs.Length > 0;
                foreach (var pr in procs) pr.Dispose();
                return running;
            }
            catch { return true; }
        }

        // BUG-12: blocked items must still report folder vs file. Never probe UNC/device paths.
        private static bool BlockedIsDir(string raw)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith(@"\\") || raw.StartsWith("//") || !Path.IsPathRooted(raw)) return false;
                return Directory.Exists(raw);
            }
            catch { return false; }
        }

        public LocalPlan PlanMoveOrCopy(
            string operation,
            IEnumerable<string> rawSources,
            string rawDestinationDir,
            string groupBy = "none",
            string conflictMode = "rename",
            string driftNote = null,
            bool allowProfileParents = false,
            CancellationToken ct = default)
        {
            ClearFolderCaches();
            bool isMove = string.Equals(operation, "move", StringComparison.OrdinalIgnoreCase);
            var plan = new LocalPlan
            {
                OperationType = isMove ? "move" : "copy",
                DriftNote = driftNote,
            };

            if (!_guard.CheckWriteDestinationAllowed(rawDestinationDir, out string destRoot, out string destErr))
            {
                plan.BlockedReasons.Add(destErr);
                return RegisterPlan(plan);
            }
            plan.DestinationRoot = destRoot;
            if (File.Exists(destRoot))
            {
                // M3: the destination names an existing FILE, not a folder.
                plan.BlockedReasons.Add(L.F("保存先はフォルダではなくファイルです: {0}", destRoot));
                return RegisterPlan(plan);
            }

            // Leaf-only auto-create rule (v10): require parent of destRoot to exist!
            if (!Directory.Exists(destRoot))
            {
                string parent = Path.GetDirectoryName(destRoot);
                // U3/U12: profile destinations (Archive\{year}) and explicit user layouts (Code\Photo-App\code)
                // may create up to 3 missing levels under an existing folder, never directly under a drive root.
                if (allowProfileParents && !string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                {
                    string anc = parent; int missing = 1;
                    while (!string.IsNullOrEmpty(anc) && !Directory.Exists(anc)) { anc = Path.GetDirectoryName(anc); missing++; }
                    if (!string.IsNullOrEmpty(anc) && missing <= 3 && !string.Equals(Path.GetPathRoot(anc), anc, StringComparison.OrdinalIgnoreCase))
                        parent = anc;
                }
                if (Directory.Exists(parent ?? ""))
                {
                    // List every folder that will be created, so a typo can't quietly make a stray tree.
                    string rel = destRoot.Substring(parent.TrimEnd('\\').Length).TrimStart('\\');
                    AddWarningOnce(plan, L.F("新規作成: {0}\\{1} / New folder(s) will be created.", Path.GetFileName(parent.TrimEnd('\\')), rel));
                }
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                {
                    plan.BlockedReasons.Add(L.F("保存先の親フォルダが存在しません: {0}（存在しない階層を複数自動作成することはできません）", parent));
                    return RegisterPlan(plan);
                }
                // Every folder that will be created (not only the last one) must have a valid name: Code\CON\code is refused.
                for (string lvl = destRoot; !string.IsNullOrEmpty(lvl) && !Directory.Exists(lvl); lvl = Path.GetDirectoryName(lvl))
                {
                    if (AlphaGrouper.IsReservedWindowsName(Path.GetFileName(lvl)))
                    {
                        plan.BlockedReasons.Add(L.F("保存先フォルダ名に Windows 予約名は使用できません: {0}", Path.GetFileName(lvl)));
                        return RegisterPlan(plan);
                    }
                }
                plan.CreatesNewLeafFolder = true;
            }

            var profile = ProfileSource?.Invoke();
            if (profile?.LoadError != null)
            {
                // H4: the never-organize list is unknown while the profile file is broken: plan nothing.
                plan.BlockedReasons.Add(L.F("整理プロファイル (organization_profile.json) を読み込めません。設定で修正してください: {0}", profile.LoadError));
                return RegisterPlan(plan);
            }
            if (profile?.NeverOrganizeHit(destRoot, includeAncestors: false) is string neverDest)
            {
                plan.BlockedReasons.Add(L.F("保存先は整理プロファイルの「整理しないフォルダ」({0}) の中です。設定の「整理プロファイル」で変更できます。 / Destination is inside a never-organize folder.", neverDest));
                return RegisterPlan(plan);
            }
            // M8: with several new levels (Documents\New1\New2) check the TOP new folder: its parent is the
            // managed one (checking only the leaf compared against a folder that does not exist yet).
            string topNewFolder = destRoot;
            for (string up = Path.GetDirectoryName(topNewFolder); !string.IsNullOrEmpty(up) && !Directory.Exists(up); up = Path.GetDirectoryName(up))
                topNewFolder = up;
            if (!Directory.Exists(destRoot) && (profile?.NewFolderWarning(topNewFolder) ?? profile?.NewFolderWarning(destRoot)) is string newFolderWarn)
                AddWarningOnce(plan, newFolderWarn);

            // Canonicalize & deduplicate sources (top-most root wins — never move a child alongside its parent folder!)
            var rawList = (rawSources ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            if (rawList.Count > _config.MaxFilesPerOp)
            {
                plan.BlockedReasons.Add(L.F("対象が {0:N0} 件あり、1 回の上限 ({1:N0} 件) を超えています。条件を絞り込むか、年度・種類ごとに分割して実行してください。", rawList.Count, _config.MaxFilesPerOp));
                return RegisterPlan(plan);
            }

            var resolved = new List<(string Raw, string Canon, bool IsDir)>();
            foreach (string raw in rawList)
            {
                ct.ThrowIfCancellationRequested();
                if (isMove)
                {
                    if (!_guard.CheckMoveSourceAllowed(raw, out string c, out string err))
                    {
                        plan.Items.Add(new LocalPlanItem { Source = raw, IsDirectory = BlockedIsDir(raw), Status = "blocked", Reason = err });
                        continue;
                    }
                    if (IsSourcePrivateOrHardlinkPrivate(c))
                    {
                        plan.Items.Add(new LocalPlanItem { Source = raw, IsDirectory = BlockedIsDir(raw), Status = "blocked", Reason = L.T("非公開対象 (privatePaths) 内のファイル・フォルダは移動元として指定できません。") });
                        continue;
                    }
                    bool isDir = Directory.Exists(c);
                    resolved.Add((raw, c, isDir));
                }
                else
                {
                    if (!_guard.TryCanonicalize(raw, mustExist: true, out string c, out uint cTag, out bool cIsReparse, out string err))
                    {
                        plan.Items.Add(new LocalPlanItem { Source = raw, IsDirectory = BlockedIsDir(raw), Status = "blocked", Reason = err });
                        continue;
                    }
                    if (cIsReparse && !Win32Native.IsAllowedWalkReparseTag(cTag))
                    {
                        // F6: a symlink / junction as the copy source (only OneDrive placeholders and dedup are fine).
                        plan.Items.Add(new LocalPlanItem { Source = raw, IsDirectory = BlockedIsDir(raw), Status = "blocked", Reason = L.T("シンボリックリンク・ジャンクションはコピー元・ZIP 圧縮元として指定できません。") });
                        continue;
                    }
                    if (IsSourcePrivateOrHardlinkPrivate(c))
                    {
                        plan.Items.Add(new LocalPlanItem { Source = raw, IsDirectory = BlockedIsDir(raw), Status = "blocked", Reason = L.T("非公開対象 (privatePaths) 内のファイル・フォルダはコピー元として指定できません。") });
                        continue;
                    }
                    if (LocalPathGuard.GetDepthBelowDriveRoot(c) < 1 || _guard.IsLevelBProtected(c, out _))
                    {
                        // C6: never copy a whole drive or a secret/system folder (.ssh, .aws, AppData, Windows).
                        plan.Items.Add(new LocalPlanItem { Source = raw, IsDirectory = BlockedIsDir(raw), Status = "blocked", Reason = L.T("安全保護: ドライブ全体やシステム・機密フォルダはコピー元として指定できません。") });
                        continue;
                    }
                    resolved.Add((raw, c, Directory.Exists(c)));
                }
            }

            // Deduplicate nested paths (if both folder A and file A\x.pdf are in sources, keep only A)
            var deduped = new List<(string Raw, string Canon, bool IsDir)>();
            var dirRoots = resolved.Where(r => r.IsDir).OrderBy(r => r.Canon.Length).ToList();
            var seenCanon = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in resolved)
            {
                if (!seenCanon.Add(r.Canon)) continue;
                bool coveredByParent = dirRoots.Any(d =>
                    !string.Equals(d.Canon, r.Canon, StringComparison.OrdinalIgnoreCase) &&
                    LocalPathGuard.IsSameOrDescendant(d.Canon, r.Canon));
                if (!coveredByParent) deduped.Add(r);
            }

            // H1: Batched project/app interior protection for moves (loose files/subfolders inside a project or app cannot be moved individually)
            var insideProjectOrApp = isMove && _index != null
                ? _index.GetPathsInsideProjectOrApp(deduped.Select(r => r.Canon))
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Check multi-drive preserve_folders
            bool multiDrive = deduped.Select(r => Path.GetPathRoot(r.Canon)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            var reservedDest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Opt 1 speed: compute destination volume GUID once and cache source volume GUID per parent folder
            string destVolGuid = Win32Native.TryGetVolumeGuid(destRoot, out string dvg, out _) ? dvg : null;
            string destDriveRoot = Path.GetPathRoot(destRoot) ?? "";
            var parentVolCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            bool IsSameVolumeCached(string path, bool isDir, string parentDir)
            {
                if (string.IsNullOrEmpty(destVolGuid))
                    return string.Equals(Path.GetPathRoot(path) ?? "", destDriveRoot, StringComparison.OrdinalIgnoreCase);
                string cacheKey = isDir ? path : (string.IsNullOrEmpty(parentDir) ? path : parentDir);
                if (!parentVolCache.TryGetValue(cacheKey, out string srcVol))
                {
                    srcVol = Win32Native.TryGetVolumeGuid(cacheKey, out string vg, out _) ? vg : null;
                    parentVolCache[cacheKey] = srcVol;
                }
                return !string.IsNullOrEmpty(srcVol) && string.Equals(srcVol, destVolGuid, StringComparison.OrdinalIgnoreCase);
            }

            var destCloudKind = _guard.GetCloudRootKind(destRoot, out string destCloudRoot);
            if (destCloudKind == CloudRootKind.SharePointShortcut)
                AddWarningOnce(plan, L.T("⚠ 保存先が共有 SharePoint フォルダです。ここへ移動・コピーするとチーム全員に公開されます。"));

            var lockCandidates = new List<LocalPlanItem>();
            var itemFileCounts = new Dictionary<LocalPlanItem, int>();
            // BUG-03: cloud-only items whose bytes must be downloaded (copy, cross-drive move, or a same-volume
            // move that leaves the cloud sync root, e.g. C:\...\OneDrive -> C:\...\Documents).
            var cloudHydrateItems = new HashSet<LocalPlanItem>();
            bool fileCountTruncated = false;

            foreach (var src in deduped)
            {
                ct.ThrowIfCancellationRequested();
                if (isMove && insideProjectOrApp.Contains(src.Canon))
                {
                    plan.Items.Add(new LocalPlanItem
                    {
                        Source = src.Canon,
                        IsDirectory = src.IsDir,
                        Status = "blocked",
                        Reason = L.T("安全保護: プロジェクトまたはアプリ／ゲーム内部の個別ファイル・サブフォルダは移動できません（プロジェクト単位で移動してください）。"),
                    });
                    continue;
                }

                // Organization profile: never-organize folders (and folders containing one) are never moved.
                if (isMove && profile?.NeverOrganizeHit(src.Canon, includeAncestors: true) is string never)
                {
                    plan.Items.Add(new LocalPlanItem
                    {
                        Source = src.Canon,
                        IsDirectory = src.IsDir,
                        Status = "blocked",
                        Reason = L.F("整理プロファイル: 「整理しないフォルダ」({0}) のため移動できません。コピーは可能です。 / Never-organize folder.", never),
                    });
                    continue;
                }

                // App-data protection: apps keep settings in fixed Documents subfolders (Camtasia presets, Zoom
                // recordings, game saves). Moving them breaks the app silently; copying is fine.
                if (isMove && IsAppDataFolder(src.Canon, out string appFolder))
                {
                    plan.Items.Add(new LocalPlanItem
                    {
                        Source = src.Canon,
                        IsDirectory = src.IsDir,
                        Status = "blocked",
                        Reason = L.F("安全保護: 「{0}」はアプリが使うデータフォルダのため、移動するとアプリが壊れます。コピーは可能です。 / App data folder: moving it breaks the app.", appFolder),
                    });
                    continue;
                }

                // Script-folder protection: a folder holding 3+ source files of one language (e.g. CVT with
                // model.py / dataset.py / train.py) is a script group even without .git or a manifest. Moving
                // single scripts out breaks their imports, so only the whole folder may be moved.
                if (isMove && !src.IsDir && IsInScriptGroup(src.Canon))
                {
                    plan.Items.Add(new LocalPlanItem
                    {
                        Source = src.Canon,
                        IsDirectory = false,
                        Status = "blocked",
                        Reason = L.T("安全保護: 同じ言語のスクリプトが3個以上あるフォルダ（スクリプト群）から個別ファイルは移動できません。フォルダごと移動してください。 / Part of a script folder: move the whole folder instead."),
                    });
                    continue;
                }

                string srcParent = Path.GetDirectoryName(src.Canon) ?? "";
                if (!string.IsNullOrEmpty(srcParent))
                    plan.SourceBreakdown[srcParent] = plan.SourceBreakdown.TryGetValue(srcParent, out int cnt) ? cnt + 1 : 1;

                // Overlap guards:
                // (a) Skip items already inside destination. BUG-02: with group_by, direct children of
                // destRoot (in-place organize: Code -> Code\Cpp, Downloads -> Downloads\PDF) are NOT skipped
                // here; they are re-checked against their computed group folder below.
                bool insideDest = LocalPathGuard.IsSameOrDescendant(destRoot, src.Canon);
                bool directChildOfDest = string.Equals((srcParent ?? "").TrimEnd('\\'), destRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                bool groupingRequested = !string.IsNullOrWhiteSpace(groupBy) && !string.Equals(groupBy, "none", StringComparison.OrdinalIgnoreCase) &&
                                         !string.Equals(conflictMode, "preserve_folders", StringComparison.OrdinalIgnoreCase);
                // Detected projects are self-contained units: with group_by they are re-sorted at any depth
                // (Code\Image Processing\proj -> Code\Python\proj); H1 still blocks nested-inside-project items.
                bool isProjectUnit = src.IsDir && !string.IsNullOrEmpty(_index?.TryGetProjectType(src.Canon));
                if (insideDest && !(groupingRequested && (directChildOfDest || isProjectUnit)))
                {
                    plan.Items.Add(new LocalPlanItem { Source = src.Canon, IsDirectory = src.IsDir, Status = "skip", Reason = L.T("既に保存先フォルダ内にあります。") });
                    continue;
                }
                // (b) Block destination inside source folder (moving C:\Work into C:\Work\Sub!)
                if (src.IsDir && LocalPathGuard.IsSameOrDescendant(src.Canon, destRoot))
                {
                    plan.Items.Add(new LocalPlanItem { Source = src.Canon, IsDirectory = true, Status = "blocked", Reason = L.T("フォルダを自分自身の配下へ移動・コピーすることはできません。") });
                    continue;
                }

                // Live cloud attributes (v10 #5: never rely on cached is_cloud_only!)
                uint attrs = Win32Native.GetLiveFileAttributes(src.Canon);
                bool isCloudOnly = Win32Native.IsCloudOnlyAttributes(attrs);
                bool sameVol = IsSameVolumeCached(src.Canon, src.IsDir, srcParent);
                bool isSameVolFolderMove = isMove && src.IsDir && sameVol;

                // C1: Cross-drive folder move MUST be refused if folder contains junctions/symlinks or unreadable subfolders!
                if (isMove && src.IsDir && !sameVol)
                {
                    var crossCheck = InspectDirectoryForCrossDriveMove(src.Canon, ct);
                    if (crossCheck.HasNonAllowedReparse)
                    {
                        plan.Items.Add(new LocalPlanItem
                        {
                            Source = src.Canon,
                            IsDirectory = true,
                            Status = "blocked",
                            Reason = L.F("安全保護 (C1): フォルダ内にジャンクションまたはシンボリックリンク ({0}) が含まれているため、別ドライブへの移動はできません（コピーをご利用ください）。", crossCheck.SampleProblemPath),
                        });
                        continue;
                    }
                    if (crossCheck.HasUnreadableDir)
                    {
                        plan.Items.Add(new LocalPlanItem
                        {
                            Source = src.Canon,
                            IsDirectory = true,
                            Status = "blocked",
                            Reason = L.F("安全保護 (C1): 読み取れないサブフォルダ ({0}) が含まれているため、別ドライブへの移動はできません。", crossCheck.SampleProblemPath),
                        });
                        continue;
                    }
                }

                long sizeBytes = 0;
                long createdMs = 0, modifiedMs = 0;
                int thisItemFiles = 0;
                if (src.IsDir)
                {
                    var di = new DirectoryInfo(src.Canon);
                    createdMs = new DateTimeOffset(di.CreationTimeUtc).ToUnixTimeMilliseconds();
                    modifiedMs = new DateTimeOffset(di.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    // Only walk folder size for copies or cross-drive moves (same-volume folder move is O(1)!)
                    if (!isSameVolFolderMove)
                    {
                        sizeBytes = EstimateDirectoryBytes(src.Canon, ref thisItemFiles, 200000, out bool trunc);
                        if (trunc) fileCountTruncated = true;
                    }
                }
                else
                {
                    var fi = new FileInfo(src.Canon);
                    sizeBytes = fi.Length;
                    createdMs = new DateTimeOffset(fi.CreationTimeUtc).ToUnixTimeMilliseconds();
                    modifiedMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    if (!isSameVolFolderMove) thisItemFiles = 1;
                }

                // Cloud-leave / SharePoint warnings
                var srcCloudKind = _guard.GetCloudRootKind(src.Canon, out string srcCloudRoot);
                if (isMove && srcCloudKind == CloudRootKind.SharePointShortcut &&
                    !string.Equals(srcCloudRoot, destCloudRoot, StringComparison.OrdinalIgnoreCase))
                {
                    AddWarningOnce(plan, L.T("⚠ 共有 SharePoint フォルダからの移動は、チーム全員の環境からもファイルが削除されます（コピーを推奨）。"));
                }
                else if (isMove && (srcCloudKind == CloudRootKind.PersonalOneDrive || srcCloudKind == CloudRootKind.BusinessOneDrive) &&
                    !string.Equals(srcCloudRoot, destCloudRoot, StringComparison.OrdinalIgnoreCase))
                {
                    AddWarningOnce(plan, L.T("⚠ OneDrive フォルダの外へ移動すると、クラウド側（他端末）からも削除されます（コピーを推奨）。"));
                }

                // Compute destination path with group_by & conflict_mode
                string name = Path.GetFileName(src.Canon);
                string targetDir = destRoot;
                if (string.Equals(conflictMode, "preserve_folders", StringComparison.OrdinalIgnoreCase))
                {
                    string relDir = BuildRelativeFolder(srcParent, multiDrive);
                    targetDir = string.IsNullOrEmpty(relDir) ? destRoot : Path.Combine(destRoot, relDir);
                }
                else if (string.Equals(conflictMode, "keep_parent_folder", StringComparison.OrdinalIgnoreCase))
                {
                    // Archive\2025\<the file's own folder name>\file (no full path rebuild).
                    string parentName = Path.GetFileName((srcParent ?? "").TrimEnd('\\'));
                    targetDir = string.IsNullOrEmpty(parentName) || AlphaGrouper.IsReservedWindowsName(parentName) ? destRoot : Path.Combine(destRoot, parentName);
                }
                else
                {
                    string projType = src.IsDir ? _index?.TryGetProjectType(src.Canon) : null;
                    string grp = _grouper.ComputeGroupSubfolder(groupBy, name, src.IsDir, createdMs, modifiedMs, projType);
                    if (!string.IsNullOrEmpty(grp))
                        targetDir = Path.Combine(destRoot, grp);
                }

                string candidateDest = Path.Combine(targetDir, name);
                // H10: group_by / keep_parent_folder / preserve_folders can put an item into a never-organize
                // folder that lies under destRoot: check each item's own destination, not only destRoot.
                if (profile?.NeverOrganizeHit(candidateDest, includeAncestors: false) is string neverItem)
                {
                    plan.Items.Add(new LocalPlanItem { Source = src.Canon, IsDirectory = src.IsDir, Status = "blocked", Reason = L.F("保存先は整理プロファイルの「整理しないフォルダ」({0}) の中です。設定の「整理プロファイル」で変更できます。 / Destination is inside a never-organize folder.", neverItem) });
                    continue;
                }

                // BUG-02: in-place group_by — skip only items already in their computed group folder
                // (also covers an existing group folder such as Code\Cpp mapping to itself).
                if (insideDest && (string.Equals(targetDir, destRoot, StringComparison.OrdinalIgnoreCase) ||
                                   LocalPathGuard.IsSameOrDescendant(targetDir, src.Canon) ||
                                   string.Equals(candidateDest, src.Canon, StringComparison.OrdinalIgnoreCase) ||
                                   // Plain sub-folders of destRoot (no project marker) are likely existing group
                                   // folders (Code\Cpp, Downloads\PDF): never re-sort them into another group.
                                   (src.IsDir && string.IsNullOrEmpty(_index?.TryGetProjectType(src.Canon)))))
                {
                    plan.Items.Add(new LocalPlanItem { Source = src.Canon, IsDirectory = src.IsDir, Status = "skip", Reason = L.T("既に保存先（分類先）フォルダ内にあります。") });
                    continue;
                }
                if (src.IsDir && LocalPathGuard.IsSameOrDescendant(src.Canon, candidateDest))
                {
                    plan.Items.Add(new LocalPlanItem { Source = src.Canon, IsDirectory = true, Status = "blocked", Reason = L.T("フォルダを自分自身の配下へ移動・コピーすることはできません。") });
                    continue;
                }

                // Conflict resolution (intra-plan reserved set + live disk!)
                bool existsOnDisk = File.Exists(candidateDest) || Directory.Exists(candidateDest);
                bool existsInPlan = reservedDest.Contains(candidateDest);

                if (existsOnDisk || existsInPlan)
                {
                    if (string.Equals(conflictMode, "skip_duplicates", StringComparison.OrdinalIgnoreCase) && !src.IsDir && existsOnDisk && File.Exists(candidateDest))
                    {
                        if (isCloudOnly || Win32Native.IsLiveCloudOnly(candidateDest))
                        {
                            AddWarningOnce(plan, L.T("⚠ クラウド専用ファイルはダウンロードを防ぐため重複ハッシュ判定を行わず、自動リネーム扱いにしました。"));
                            candidateDest = MakeUniqueDestPath(candidateDest, reservedDest);
                        }
                        else if (AreIdenticalFilesCollisionOnly(src.Canon, candidateDest, ct))
                        {
                            plan.Items.Add(new LocalPlanItem
                            {
                                Source = src.Canon,
                                Destination = candidateDest,
                                SizeBytes = sizeBytes,
                                Status = "skip",
                                Reason = L.T("保存先に内容が完全一致するファイル (SHA-256) が存在するためスキップ。"),
                            });
                            continue;
                        }
                        else
                        {
                            candidateDest = MakeUniqueDestPath(candidateDest, reservedDest);
                        }
                    }
                    else
                    {
                        candidateDest = MakeUniqueDestPath(candidateDest, reservedDest);
                    }
                }

                // H11: the net472 executor cannot handle 248+ character paths: refuse in the plan, not mid-run.
                // H11: a folder that is copied file by file (copy, cross-drive move) also needs its deepest file to fit.
                if (src.IsDir && !isSameVolFolderMove && candidateDest.Length < 248 &&
                    candidateDest.Length + MaxRelativePathLength(src.Canon, 50000) >= 248)
                {
                    plan.Items.Add(new LocalPlanItem { Source = src.Canon, Destination = candidateDest, IsDirectory = true, Status = "blocked", Reason = L.T("フォルダ内のファイルの保存先パスが長すぎます（248 文字以上）。保存先を短い場所にしてください。") });
                    continue;
                }
                if (candidateDest.Length >= 248)
                {
                    plan.Items.Add(new LocalPlanItem { Source = src.Canon, Destination = candidateDest, IsDirectory = src.IsDir, Status = "blocked", Reason = L.T("パスが長すぎます（248 文字以上）。保存先を短い場所にしてください。") });
                    continue;
                }
                reservedDest.Add(candidateDest);

                // Path length warning (Explorer/Office compatibility near 260 chars)
                if (candidateDest.Length >= 240)
                    AddWarningOnce(plan, L.T("⚠ 一部の保存先パスが 240 文字以上になります（エクスプローラーや一部アプリで開けない場合があります）。"));

                // Real external links check (.xlsx xl/externalLinks/ or DXF XREF)
                bool hasLinks = isMove && !src.IsDir && Win32SafeOps.HasRealExternalLinks(src.Canon);
                if (hasLinks)
                    AddWarningOnce(plan, L.T("⚠ 外部リンクを含む Excel / CAD ファイルが含まれています。移動すると参照リンクが切れる可能性があります。"));

                var planItem = new LocalPlanItem
                {
                    Source = src.Canon,
                    Destination = candidateDest,
                    IsDirectory = src.IsDir,
                    SizeBytes = sizeBytes,
                    Status = "ok",
                    IsSameVolumeMove = isMove && sameVol,
                    HasExternalLinks = hasLinks,
                    IsCloudOnly = isCloudOnly,
                };
                plan.Items.Add(planItem);
                itemFileCounts[planItem] = thisItemFiles;
                if (isCloudOnly && (!isMove || !sameVol || string.IsNullOrEmpty(srcCloudRoot) ||
                                    !string.Equals(srcCloudRoot, destCloudRoot, StringComparison.OrdinalIgnoreCase)))
                {
                    if (profile != null && profile.CloudOnlyPolicy == "skip" && planItem.Status == "ok")
                    {
                        planItem.Status = "skip";
                        planItem.Reason = L.T("クラウド専用ファイルのためスキップ（整理プロファイル: ダウンロードしない）。 / Cloud-only: skipped by profile.");
                    }
                    else cloudHydrateItems.Add(planItem);
                }

                if (isMove && !src.IsDir && !isCloudOnly && src.Canon.Length < 260)
                    lockCandidates.Add(planItem);
            }

            // Opt 1 speed: ONE batched Restart Manager check instead of N separate sessions (45s -> <0.5s!)
            if (isMove && lockCandidates.Count > 0)
            {
                var lockedMap = Win32SafeOps.FindLockedFilesBatch(lockCandidates.Select(x => x.Source).ToList());
                foreach (var lc in lockCandidates)
                {
                    if (lockedMap.TryGetValue(lc.Source, out var lockers) && lockers.Count > 0)
                    {
                        lc.Status = "blocked";
                        lc.Reason = L.F("使用中のため移動できません ({0})", string.Join(", ", lockers));
                    }
                }
            }

            // Compute totals & caps strictly over remaining ok items (after lock checks!)
            long bytesNeedingDiskSpace = 0;
            long cloudDownloadBytes = 0;
            int nonSameVolFileCount = 0;
            plan.TotalBytes = 0;
            foreach (var it in plan.Items)
            {
                if (it.Status != "ok") continue;
                plan.TotalBytes += it.SizeBytes;
                if (!it.IsSameVolumeMove)
                {
                    bytesNeedingDiskSpace += it.SizeBytes;
                    if (itemFileCounts.TryGetValue(it, out int fc)) nonSameVolFileCount += fc;
                }
                else if (cloudHydrateItems.Contains(it))
                {
                    bytesNeedingDiskSpace += it.SizeBytes; // leaving the sync root forces a full download
                }
                if (cloudHydrateItems.Contains(it)) cloudDownloadBytes += it.SizeBytes;
            }

            // Warnings for creation-date reset on copies / cross-drive moves
            // Flattening warning: files from several folders into one, with duplicate names auto-renamed.
            if (!string.Equals(conflictMode, "preserve_folders", StringComparison.OrdinalIgnoreCase))
            {
                var okFiles = plan.Items.Where(i => i.Status == "ok" && !i.IsDirectory && i.Destination != null).ToList();
                int folders = okFiles.Select(i => Path.GetDirectoryName(i.Source) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count();
                int renamed = okFiles.Count(i => !string.Equals(Path.GetFileName(i.Source), Path.GetFileName(i.Destination), StringComparison.OrdinalIgnoreCase));
                if (folders >= 3 && renamed > 0)
                    AddWarningOnce(plan, L.F("⚠ {0} 個のフォルダのファイルを1つのフォルダにまとめるため、同名の {1} 件が「(2)」などに自動リネームされます。元のフォルダ構成を残すには conflict_mode: \"preserve_folders\" を使ってください。 / Flattening {2} folders renames {3} duplicate names; use preserve_folders to keep the structure.", folders, renamed, folders, renamed));
            }

            if (!isMove && (groupBy ?? "").IndexOf("created", StringComparison.OrdinalIgnoreCase) >= 0)
                AddWarningOnce(plan, L.T("⚠ Windows ではコピーしたファイルの作成日が新しくなるため、作成日グループ整理は移動 (Move) を推奨します。"));
            if (isMove && plan.Items.Any(i => i.Status == "ok" && !i.IsSameVolumeMove && i.IsDirectory))
                AddWarningOnce(plan, L.T("⚠ 別ドライブへのフォルダ移動はコピー後に元フォルダを削除します（途中中止時は元フォルダを保持してロールバックします）。"));
            if (cloudDownloadBytes > 0)
            {
                AddWarningOnce(plan, L.F("⚠ クラウド専用ファイルが含まれています（実行時に約 {0} のダウンロードが発生します。オフライン時は失敗します）。", FormatBytes(cloudDownloadBytes)));
                if (!IsCloudProviderRunning())
                    AddWarningOnce(plan, L.T("⚠ OneDrive が起動していないため、クラウド専用ファイルは失敗します。OneDrive を起動するか、先にファイルをダウンロードしてください。 / OneDrive is not running: start OneDrive or download the files first."));
            }

            // Caps for copies / cross-drive moves (same-volume O(1) folder moves bypass 5,000-file copy cap!)
            if (nonSameVolFileCount > _config.MaxFilesPerOp)
            {
                string countLabel = fileCountTruncated ? L.F("{0:N0} 件以上", nonSameVolFileCount) : L.F("{0:N0} 件", nonSameVolFileCount);
                plan.BlockedReasons.Add(L.F("コピー／別ドライブ移動の対象ファイル数が {0} となり上限 ({1:N0} 件) を超えています。", countLabel, _config.MaxFilesPerOp));
            }
            if (bytesNeedingDiskSpace > _config.MaxBytesPerOp)
                plan.BlockedReasons.Add(L.F("コピー／別ドライブ移動の合計サイズ ({0}) が上限 ({1}) を超えています。", FormatBytes(bytesNeedingDiskSpace), FormatBytes(_config.MaxBytesPerOp)));

            plan.CopyFileCount = nonSameVolFileCount; // H13: PlanOrganize sums these across buckets
            plan.DiskSpaceBytes = bytesNeedingDiskSpace;
            // Free disk space check (1.05x headroom, no cloud double-counting) on copies and cross-drive moves
            if (bytesNeedingDiskSpace > 0)
            {
                long required = (long)(bytesNeedingDiskSpace * 1.05);
                try
                {
                    var di = new DriveInfo(Path.GetPathRoot(destRoot));
                    if (di.IsReady && di.AvailableFreeSpace < required)
                    {
                        plan.BlockedReasons.Add(L.F("保存先ドライブ ({0}) の空き容量が不足しています（必要: 約 {1} / 空き: {2}）。", di.Name, FormatBytes(required), FormatBytes(di.AvailableFreeSpace)));
                    }
                }
                catch { }
            }

            return RegisterPlan(plan);
        }

        // ---- 3. plan_rename (single & batch)

        public LocalPlan PlanRename(IEnumerable<(string Source, string NewName)> pairs, bool preserveExtension = true, bool fromLlm = true, CancellationToken ct = default)
        {
            var renameProfile = ProfileSource?.Invoke();
            var plan = new LocalPlan { OperationType = "rename" };
            if (renameProfile?.LoadError != null)
            {
                // F9: fail closed like PlanOrganize / PlanMoveOrCopy: the never-organize list is unknown.
                plan.BlockedReasons.Add(L.F("整理プロファイル (organization_profile.json) を読み込めません。設定で修正してください: {0}", renameProfile.LoadError));
                return RegisterPlan(plan);
            }
            var validated = new List<(string Src, string Dst, bool IsDir, bool ExtChanged)>();
            var pairList = (pairs ?? Enumerable.Empty<(string Source, string NewName)>()).ToList();
            if (pairList.Count > _config.MaxFilesPerOp)   // M3: same per-operation cap as the other planners
            {
                plan.BlockedReasons.Add(L.F("対象が {0:N0} 件あり、1 回の上限 ({1:N0} 件) を超えています。", pairList.Count, _config.MaxFilesPerOp));
                return RegisterPlan(plan);
            }
            var seenRenameSrc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // M3

            // Pre-collect canonical sources so swap/cycle destinations (A->B, B->A) aren't falsely blocked as "already exists"!
            var batchSrcSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in pairList)
            {
                if (_guard.CheckMoveSourceAllowed(p.Source, out string c, out _))
                    batchSrcSet.Add(c);
            }

            foreach (var pair in pairList)
            {
                ct.ThrowIfCancellationRequested();
                if (!_guard.CheckMoveSourceAllowed(pair.Source, out string canonSrc, out string err))
                {
                    plan.Items.Add(new LocalPlanItem { Source = pair.Source, IsDirectory = BlockedIsDir(pair.Source), Status = "blocked", Reason = err });
                    continue;
                }
                if (!seenRenameSrc.Add(canonSrc))
                {
                    // M3: the same file twice would be renamed twice (the second step fails halfway through the batch).
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, IsDirectory = BlockedIsDir(canonSrc), Status = "blocked", Reason = L.T("同じファイル・フォルダが複数回指定されています。") });
                    continue;
                }
                if (fromLlm && IsSourcePrivateOrHardlinkPrivate(canonSrc))
                {
                    plan.Items.Add(new LocalPlanItem { Source = pair.Source, IsDirectory = BlockedIsDir(pair.Source), Status = "blocked", Reason = L.T("非公開対象 (privatePaths) 内のファイルは AI からの一括リネームを禁止しています。") });
                    continue;
                }
                if (fromLlm && _index != null && _index.IsPathInsideProjectOrApp(canonSrc))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, IsDirectory = BlockedIsDir(canonSrc), Status = "blocked", Reason = L.T("安全保護: プロジェクトまたはアプリ／ゲーム内部のファイル・サブフォルダは AI から名前変更できません。") });
                    continue;
                }
                if (renameProfile?.NeverOrganizeHit(canonSrc, includeAncestors: true) is string neverRen)
                {
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, IsDirectory = BlockedIsDir(canonSrc), Status = "blocked", Reason = L.F("整理プロファイル: 「整理しないフォルダ」({0}) 内は名前変更できません。 / Never-organize folder.", neverRen) });
                    continue;
                }

                string newName = (pair.NewName ?? "").Trim();
                if (string.IsNullOrEmpty(newName) || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    newName.Contains("\\") || newName.Contains("/") || newName.EndsWith(".") || newName.EndsWith(" "))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, IsDirectory = BlockedIsDir(canonSrc), Status = "blocked", Reason = L.F("無効なファイル名です: '{0}'", TextFolding.EscapeBidi(newName)) });
                    continue;
                }
                if (TextFolding.ContainsBidiControl(newName))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, IsDirectory = BlockedIsDir(canonSrc), Status = "blocked", Reason = L.T("制御文字 (Bidi) を含む名前には変更できません。") });
                    continue;
                }
                if (AlphaGrouper.IsReservedWindowsName(newName))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, IsDirectory = BlockedIsDir(canonSrc), Status = "blocked", Reason = L.F("Windows 予約名には変更できません: '{0}'", newName) });
                    continue;
                }

                bool isDir = Directory.Exists(canonSrc);
                string oldName = Path.GetFileName(canonSrc);
                string oldExt = isDir ? "" : Path.GetExtension(oldName);
                string newExt = isDir ? "" : Path.GetExtension(newName);
                bool extChanged = !isDir && !string.Equals(oldExt, newExt, StringComparison.OrdinalIgnoreCase);

                if (extChanged && preserveExtension && string.IsNullOrEmpty(newExt) && !string.IsNullOrEmpty(oldExt))
                {
                    newName += oldExt;
                    extChanged = false;
                }

                string parent = Path.GetDirectoryName(canonSrc);
                string dest = Path.Combine(parent, newName);
                // F11: the new name itself must be an allowed destination (not a protected / private / never-organize name).
                bool caseOnlyRename = string.Equals(canonSrc, dest, StringComparison.OrdinalIgnoreCase);
                if (!caseOnlyRename)
                {
                    if (!_guard.CheckWriteDestinationAllowed(dest, out _, out string destRenErr))
                    {
                        plan.Items.Add(new LocalPlanItem { Source = canonSrc, Destination = dest, IsDirectory = isDir, Status = "blocked", Reason = destRenErr });
                        continue;
                    }
                    if (_guard.IsPrivatePath(dest, resolveLinks: true))
                    {
                        plan.Items.Add(new LocalPlanItem { Source = canonSrc, Destination = dest, IsDirectory = isDir, Status = "blocked", Reason = L.T("非公開対象 (privatePaths) の名前には変更できません。") });
                        continue;
                    }
                    if (renameProfile?.NeverOrganizeHit(dest, includeAncestors: false) is string neverDestRen)
                    {
                        plan.Items.Add(new LocalPlanItem { Source = canonSrc, Destination = dest, IsDirectory = isDir, Status = "blocked", Reason = L.F("整理プロファイル: 「整理しないフォルダ」({0}) 内は名前変更できません。 / Never-organize folder.", neverDestRen) });
                        continue;
                    }
                }

                if (string.Equals(canonSrc, dest, StringComparison.Ordinal))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, Destination = dest, IsDirectory = isDir, Status = "skip", Reason = L.T("変更前と同じ名前です。") });
                    continue;
                }

                // Stripping (1) / - Copy when the original already exists -> flag as likely duplicate (v10)
                // Skip collision block if dest is another source being moved out in the same swap/cycle batch!
                bool isCaseOnly = string.Equals(canonSrc, dest, StringComparison.OrdinalIgnoreCase);
                bool isSwapTarget = batchSrcSet.Contains(dest);
                if (!isCaseOnly && !isSwapTarget && (File.Exists(dest) || Directory.Exists(dest)))
                {
                    bool strippedCopy = StripCopySuffixRx.IsMatch(Path.GetFileNameWithoutExtension(oldName));
                    string reason = strippedCopy
                        ? L.T("同名の元ファイルが既に存在します（重複ファイルの可能性があります。find_duplicates / plan_recycle で確認してください）。")
                        : L.T("変更先と同名のファイル・フォルダが既に存在します。");
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, Destination = dest, IsDirectory = isDir, Status = "blocked", Reason = reason });
                    continue;
                }

                if (dest.Length >= 248)
                {
                    // H11: refuse 248+ character paths up front.
                    plan.Items.Add(new LocalPlanItem { Source = canonSrc, Destination = dest, IsDirectory = isDir, Status = "blocked", Reason = L.T("パスが長すぎます（248 文字以上）。保存先を短い場所にしてください。") });
                    continue;
                }
                if (extChanged)
                    AddWarningOnce(plan, L.T("⚠ 拡張子が変更されるファイルがあります。意図した変更か確認してください。"));
                if (dest.Length >= 240)
                    AddWarningOnce(plan, L.T("⚠ 変更後のパスが 240 文字以上になります。"));
                if (!isDir && Win32SafeOps.HasRealExternalLinks(canonSrc))
                    AddWarningOnce(plan, L.T("⚠ 外部リンクを含む Excel / CAD ファイルの名前変更はリンク切れを起こす可能性があります。"));

                validated.Add((canonSrc, dest, isDir, extChanged));
            }

            // Bottom-up ordering: deeper paths first so renaming a child + its parent folder succeeds cleanly!
            validated = validated.OrderByDescending(v => v.Src.Length).ToList();

            // Detect intra-plan duplicate destinations & swap/cycle collisions (A->B and B->A)
            var destSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // The other file of the batch may be the one that keeps its name (blocked or unchanged): then its place is taken.
            for (bool again = true; again;)
            {
                var leaving = new HashSet<string>(validated.Select(v => v.Src), StringComparer.OrdinalIgnoreCase);
                again = false;
                foreach (var v in validated.Where(x => !leaving.Contains(x.Dst) && batchSrcSet.Contains(x.Dst) && (File.Exists(x.Dst) || Directory.Exists(x.Dst))).ToList())
                {
                    plan.Items.Add(new LocalPlanItem { Source = v.Src, Destination = v.Dst, IsDirectory = v.IsDir, Status = "blocked", Reason = L.T("変更先と同名のファイル・フォルダが既に存在します。") });
                    validated.Remove(v);
                    again = true;
                }
            }
            var srcSet = new HashSet<string>(validated.Select(v => v.Src), StringComparer.OrdinalIgnoreCase);
            var renameLockCandidates = new List<LocalPlanItem>();
            foreach (var v in validated)
            {
                bool isCaseOnly = string.Equals(v.Src, v.Dst, StringComparison.OrdinalIgnoreCase);
                if (!destSet.Add(v.Dst))
                {
                    plan.Items.Add(new LocalPlanItem { Source = v.Src, Destination = v.Dst, IsDirectory = v.IsDir, Status = "blocked", Reason = L.T("同じ変更先名がバッチ内で重複しています。") });
                    continue;
                }
                // Direct NTFS case-only rename in OneDrive does NOT use temp staging (v10);
                // two-step temp staging ONLY for swaps/cycles (when Dst is another item's Src)!
                bool needsTemp = !isCaseOnly && srcSet.Contains(v.Dst);
                var rit = new LocalPlanItem
                {
                    Source = v.Src,
                    Destination = v.Dst,
                    IsDirectory = v.IsDir,
                    Status = "ok",
                    NeedsTwoStepTemp = needsTemp,
                    ExtensionChanged = v.ExtChanged,
                };
                plan.Items.Add(rit);
                if (!v.IsDir && v.Src.Length < 260 && !Win32Native.IsLiveCloudOnly(v.Src))
                    renameLockCandidates.Add(rit);
            }

            if (renameLockCandidates.Count > 0)
            {
                var lockedMap = Win32SafeOps.FindLockedFilesBatch(renameLockCandidates.Select(x => x.Source).ToList());
                foreach (var lc in renameLockCandidates)
                {
                    if (lockedMap.TryGetValue(lc.Source, out var lockers) && lockers.Count > 0)
                    {
                        lc.Status = "blocked";
                        lc.Reason = L.F("使用中のため名前変更できません ({0})", string.Join(", ", lockers));
                    }
                }
            }

            return RegisterPlan(plan);
        }

        // ---- 4. plan_recycle (Recycle Bin ONLY + live empty-folder check)

        public LocalPlan PlanRecycle(
            IEnumerable<string> rawTargets,
            bool emptyFoldersOnly = false,
            string emptySearchRoot = null,
            IEnumerable<string> keepPaths = null,
            bool allowBuildOutputs = false,
            Action<LocalOperationProgress> onProgress = null,
            CancellationToken ct = default)
        {
            ClearFolderCaches();
            var plan = new LocalPlan { OperationType = "recycle", EmptyFoldersOnly = emptyFoldersOnly, AllowBuildOutputs = allowBuildOutputs };
            var targets = new List<string>();

            var explicitTargets = (rawTargets ?? Enumerable.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            if (emptyFoldersOnly && explicitTargets.Count > 0)
            {
                targets.AddRange(explicitTargets);   // e.g. the after-move sweep: each is re-checked as empty below
            }
            else if (emptyFoldersOnly)
            {
                if (!_guard.TryCanonicalize(emptySearchRoot, mustExist: true, out string rootCanon, out _, out _, out string rErr))
                {
                    plan.BlockedReasons.Add(rErr);
                    return RegisterPlan(plan);
                }
                CollectLiveEmptyFolders(rootCanon, targets, ct);
            }
            else
            {
                targets.AddRange(rawTargets ?? Enumerable.Empty<string>());
            }

            if (targets.Count > _config.MaxFilesPerOp)
            {
                plan.BlockedReasons.Add(L.F("対象が {0:N0} 件あり、1 回の上限 ({1:N0} 件) を超えています。", targets.Count, _config.MaxFilesPerOp));
                return RegisterPlan(plan);
            }

            // Duplicate-group kept-copy guard (v10 §4): verify >= 1 kept local, non-private, non-cloud-only,
            // non-pending copy remains on disk AND matches each target's SHA-256 (not same hardlink)!
            var keepList = (keepPaths ?? Enumerable.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
            var validKeptFiles = new List<(string Canon, string VolGuid, byte[] FileId, long Size, string Sha256)>();
            var keptByHash = new Dictionary<(long Size, string Sha256), List<(string Canon, string VolGuid, byte[] FileId)>>();
            HashProgress hashing = null;   // A7: the comparison reads every byte: show it, and stop when asked
            if (keepList.Count > 0)
            {
                var canonTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string t in targets)
                    if (_guard.TryCanonicalize(t, mustExist: false, out string tc, out _, out _, out _)) canonTargets.Add(tc);

                var eligibleKeeps = new List<string>();
                var seenKeep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string kp in keepList)
                {
                    if (!_guard.TryCanonicalize(kp, mustExist: true, out string ck, out _, out _, out _)) continue;
                    if (!seenKeep.Add(ck)) continue;
                    if (!File.Exists(ck)) continue;
                    if (IsSourcePrivateOrHardlinkPrivate(ck)) continue;
                    if (Win32Native.IsLiveCloudOnly(ck)) continue;
                    if (canonTargets.Contains(ck)) continue;
                    if (IsTargetedByOtherPendingPlan(ck)) continue;
                    eligibleKeeps.Add(ck);
                }

                hashing = new HashProgress(eligibleKeeps.Concat(canonTargets), onProgress);
                var keptBag = new System.Collections.Concurrent.ConcurrentBag<(string Canon, string VolGuid, byte[] FileId, long Size, string Sha256)>();
                System.Threading.Tasks.Parallel.ForEach(
                    eligibleKeeps,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Math.Min(4, Environment.ProcessorCount)), CancellationToken = ct },
                    ck =>
                    {
                        string kHash = TryComputeFileSha256(ck, out long kLen, hashing, ct);
                        if (string.IsNullOrEmpty(kHash)) return;
                        Win32Native.TryGetVolumeGuid(ck, out string kvg, out string kvm);
                        bool kRefs = string.Equals(Win32Native.GetFileSystemName(kvm), "ReFS", StringComparison.OrdinalIgnoreCase);
                        Win32Native.TryGetFileIdBlob(ck, kRefs, out byte[] kFid);
                        keptBag.Add((ck, kvg, kFid, kLen, kHash));
                    });
                validKeptFiles.AddRange(keptBag);
                foreach (var k in validKeptFiles)
                {
                    var key = (k.Size, k.Sha256);
                    if (!keptByHash.TryGetValue(key, out var list)) { list = new List<(string, string, byte[])>(); keptByHash[key] = list; }
                    list.Add((k.Canon, k.VolGuid, k.FileId));
                }
                if (validKeptFiles.Count == 0)
                {
                    plan.BlockedReasons.Add(L.T("重複削除の安全保護: 残す原本（ローカル保存済み・非公開外・クラウド専用外・他計画未予約）が 1 件も確認できないため、ごみ箱への移動を中止しました。"));
                    return RegisterPlan(plan);
                }
            }

            AddWarningOnce(plan, L.T("ℹ ごみ箱へ移動します（完全削除は行いません）。ごみ箱を空にした場合や同名ファイルを複数回削除した場合は「元に戻す」ができないことがあります。"));

            string serverInstallDir = LocalPathGuard.TrimTrailing(AppDomain.CurrentDomain.BaseDirectory ?? "");
            var uniqueRawTargets = targets.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var preCanonList = new List<(string Raw, string Canon, string Err)>();
            foreach (string raw in uniqueRawTargets)
            {
                ct.ThrowIfCancellationRequested();
                if (_guard.CheckRecycleSourceAllowed(raw, allowBuildOutputs, out string c, out string err, out _))
                    preCanonList.Add((raw, c, null));
                else
                    preCanonList.Add((raw, null, err));
            }
            var insideProjSet = _index != null
                ? _index.GetPathsInsideProjectOrApp(preCanonList.Where(x => x.Canon != null).Select(x => x.Canon))
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var recycleLockCandidates = new List<LocalPlanItem>();
            var recycleSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // M3
            var recycleProfile = ProfileSource?.Invoke();                               // M3
            if (recycleProfile?.LoadError != null)
            {
                // F9: fail closed like PlanOrganize / PlanMoveOrCopy: the never-organize list is unknown.
                plan.BlockedReasons.Add(L.F("整理プロファイル (organization_profile.json) を読み込めません。設定で修正してください: {0}", recycleProfile.LoadError));
                return RegisterPlan(plan);
            }
            var volTotals = new Dictionary<string, (string RepPath, long TotalBytes, long MaxCapBytes)>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in preCanonList)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Canon == null)
                {
                    plan.Items.Add(new LocalPlanItem { Source = entry.Raw, Status = "blocked", Reason = entry.Err });
                    continue;
                }
                string canon = entry.Canon;
                bool isDir = Directory.Exists(canon);
                // M3: "C:\a" and "c:/A/" are one item (raw strings were de-duplicated, canonical paths were not).
                if (!recycleSeen.Add(canon)) continue;
                if (!isDir && !File.Exists(canon))
                {
                    // M3: removed since the plan's list was made: skip instead of throwing later.
                    plan.Items.Add(new LocalPlanItem { Source = canon, Status = "skip", Reason = L.T("指定されたファイルまたはフォルダが見つかりません。") });
                    continue;
                }
                if (recycleProfile?.NeverOrganizeHit(canon, includeAncestors: true) is string neverRec)
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, IsDirectory = isDir, Status = "blocked", Reason = L.F("整理プロファイル: 「整理しないフォルダ」({0}) 内は削除できません。 / Never-organize folder.", neverRec) });
                    continue;
                }
                if (IsAppDataFolder(canon, out string appFolder))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, IsDirectory = isDir, Status = "blocked", Reason = L.F("安全保護: アプリのデータフォルダ ({0}) 内は削除できません。", appFolder) });
                    continue;
                }
                if (!isDir && !emptyFoldersOnly && IsInScriptGroup(canon))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, Status = "blocked", Reason = L.T("安全保護: スクリプト群（同じフォルダの複数のソースファイル）の一部は個別に削除できません。") });
                    continue;
                }

                // C4: never recycle a private item or a folder that contains one.
                if (IsSourcePrivateOrHardlinkPrivate(canon))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, IsDirectory = isDir, Status = "blocked", Reason = L.T("非公開対象 (privatePaths) を含むファイル・フォルダは削除できません。") });
                    continue;
                }

                // H1: Block recycling project/app interiors, .git repo roots, and server's own install folder
                if (insideProjSet.Contains(canon))
                {
                    if (_guard.IsDisposableBuildOutput(canon, out string buildLabel))
                    {
                        if (!allowBuildOutputs)
                        {
                            plan.Items.Add(new LocalPlanItem
                            {
                                Source = canon,
                                IsDirectory = isDir,
                                Status = "blocked",
                                Reason = L.F("安全保護: ビルド出力フォルダ ({0}) は既定で保護されています。再生成できるため削除してよいとユーザーが明示した場合は、allow_build_outputs: true で plan_recycle を再実行してください。", buildLabel),
                            });
                            continue;
                        }
                    }
                    else
                    {
                        plan.Items.Add(new LocalPlanItem { Source = canon, IsDirectory = isDir, Status = "blocked", Reason = L.T("安全保護: プロジェクトまたはアプリ／ゲーム内部のファイル・フォルダは個別に削除できません。") });
                        continue;
                    }
                }
                if (!string.IsNullOrEmpty(serverInstallDir) &&
                    (LocalPathGuard.IsSameOrDescendant(serverInstallDir, canon) || LocalPathGuard.IsSameOrDescendant(canon, serverInstallDir)))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, IsDirectory = isDir, Status = "blocked", Reason = L.T("安全保護: LocalFiles.Mcp 自身のインストールフォルダはごみ箱へ移動できません。") });
                    continue;
                }
                if (isDir && (IsGitRepositoryRootOrDotGit(canon) || ContainsGitRepository(canon, 4)))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, IsDirectory = true, Status = "blocked", Reason = L.T("安全保護: Git リポジトリ（.git を含むフォルダ）はごみ箱へ移動できません。") });
                    continue;
                }

                if (emptyFoldersOnly && isDir && !IsLiveEmptyTree(canon))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, IsDirectory = true, Status = "skip", Reason = L.T("隠しファイル等が残っているため空フォルダではありません。") });
                    continue;
                }

                string name = Path.GetFileName(canon);
                if (!isDir && (name.StartsWith("~$", StringComparison.Ordinal) ||
                    name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".!qB", StringComparison.OrdinalIgnoreCase)))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, Status = "blocked", Reason = L.T("使用中またはダウンロード途中のファイルはごみ箱へ移動できません。") });
                    continue;
                }

                // Duplicates: require a matching SHA-256 kept copy (and not the same hardlink!) for every target file
                if (keepList.Count > 0 && !isDir)
                {
                    if (Win32Native.IsLiveCloudOnly(canon))
                    {
                        plan.Items.Add(new LocalPlanItem { Source = canon, Status = "blocked", Reason = L.T("クラウド専用ファイルは内容ハッシュ照合ができないため重複削除の対象外です。") });
                        continue;
                    }
                    string tHash = TryComputeFileSha256(canon, out long tLen, hashing, ct);
                    Win32Native.TryGetVolumeGuid(canon, out string tvg, out string tvm);
                    bool tRefs = string.Equals(Win32Native.GetFileSystemName(tvm), "ReFS", StringComparison.OrdinalIgnoreCase);
                    Win32Native.TryGetFileIdBlob(canon, tRefs, out byte[] tFid);

                    List<(string Canon, string VolGuid, byte[] FileId)> matchedKeeps = null;
                    bool hasMatchingKeep = !string.IsNullOrEmpty(tHash) && keptByHash.TryGetValue((tLen, tHash), out matchedKeeps) && matchedKeeps.Count > 0;

                    if (!hasMatchingKeep)
                    {
                        plan.Items.Add(new LocalPlanItem
                        {
                            Source = canon,
                            SizeBytes = tLen,
                            Status = "blocked",
                            Reason = L.T("重複削除の安全保護: このファイルと SHA-256 が完全一致する原本が keep_paths 内に確認できません。"),
                        });
                        continue;
                    }
                    bool onlyHardlinkKeep = matchedKeeps.All(k => IsSameHardlink(tvg, tFid, k.VolGuid, k.FileId));
                    if (onlyHardlinkKeep)
                        AddWarningOnce(plan, L.T("ℹ 対象ファイルの一部は原本と同じ実体を共有するハードリンクのため、削除してもディスク空き容量は増えません。"));
                }

                // C2: Real recursive folder size + readability / truncation / >=260 char child path checks!
                long size;
                if (isDir)
                {
                    var dirInfo = ComputeDirectoryRecycleInfo(canon, ct: ct);
                    if (dirInfo.HasUnreadableDir || dirInfo.Truncated || dirInfo.HasNonAllowedReparse)
                    {
                        plan.Items.Add(new LocalPlanItem
                        {
                            Source = canon,
                            IsDirectory = true,
                            Status = "blocked",
                            Reason = L.F("安全保護 (C2): フォルダ内の正確な合計サイズを確認できないためごみ箱へ移動できません（{0}）。", dirInfo.ProblemReason),
                        });
                        continue;
                    }
                    if (dirInfo.HasLongPath)
                    {
                        plan.Items.Add(new LocalPlanItem
                        {
                            Source = canon,
                            IsDirectory = true,
                            SizeBytes = dirInfo.TotalBytes,
                            Status = "blocked",
                            Reason = L.F("安全保護 (C2): フォルダ内に 260 文字以上のパス ({0}) が含まれるため Windows ごみ箱 (IFileOperation) では安全に処理できません。", dirInfo.SampleProblemPath),
                        });
                        continue;
                    }
                    size = dirInfo.TotalBytes;
                }
                else
                {
                    size = new FileInfo(canon).Length;
                }

                var rb = Win32SafeOps.CheckRecycleBinAvailable(canon, size);
                if (!rb.Allowed)
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, IsDirectory = isDir, SizeBytes = size, Status = "blocked", Reason = rb.BlockReason });
                    continue;
                }
                if (rb.MayEvictOlderItems)
                    AddWarningOnce(plan, L.T("⚠ ごみ箱の空き容量が少ないため、実行するとごみ箱内の古い項目が自動削除される可能性があります。"));

                var cloudKind = _guard.GetCloudRootKind(canon, out _);
                if (cloudKind == CloudRootKind.SharePointShortcut)
                    AddWarningOnce(plan, L.T("⚠ 共有 SharePoint フォルダ内の削除はチーム全員から削除され、Web 側のごみ箱に移動されます。"));
                else if (cloudKind != CloudRootKind.None)
                    AddWarningOnce(plan, L.T("⚠ OneDrive 上のクラウド専用ファイルはローカルごみ箱ではなく OneDrive Web ごみ箱へ移動される場合があります。"));

                var recItem = new LocalPlanItem { Source = canon, IsDirectory = isDir, SizeBytes = size, Status = "ok" };
                plan.Items.Add(recItem);
                if (!isDir && canon.Length < 260 && !Win32Native.IsLiveCloudOnly(canon))
                    recycleLockCandidates.Add(recItem);
            }

            if (recycleLockCandidates.Count > 0)
            {
                var lockedMap = Win32SafeOps.FindLockedFilesBatch(recycleLockCandidates.Select(x => x.Source).ToList());
                foreach (var lc in recycleLockCandidates)
                {
                    if (lockedMap.TryGetValue(lc.Source, out var lockers) && lockers.Count > 0)
                    {
                        lc.Status = "blocked";
                        lc.Reason = L.F("使用中のため削除できません ({0})", string.Join(", ", lockers));
                    }
                }
            }

            // C2: Compute total size and check cumulative per-volume total against Recycle Bin MaxCapacity!
            plan.TotalBytes = 0;
            foreach (var it in plan.Items)
            {
                if (it.Status != "ok") continue;
                plan.TotalBytes += it.SizeBytes;
                string volKey = Win32Native.TryGetVolumeGuid(it.Source, out string vg, out _) ? vg : (Path.GetPathRoot(it.Source) ?? "");
                if (!volTotals.TryGetValue(volKey, out var cur))
                    volTotals[volKey] = (it.Source, it.SizeBytes, 0);
                else
                    volTotals[volKey] = (cur.RepPath, cur.TotalBytes + it.SizeBytes, cur.MaxCapBytes);
            }
            foreach (var kv in volTotals)
            {
                var volCheck = Win32SafeOps.CheckRecycleBinAvailable(kv.Value.RepPath, kv.Value.TotalBytes);
                if (!volCheck.Allowed)
                {
                    plan.BlockedReasons.Add(L.F("安全保護 (C2): 同一ボリューム上の削除合計サイズ ({0}) がごみ箱の容量上限を超えています（{1}）。", FormatBytes(kv.Value.TotalBytes), volCheck.BlockReason));
                }
                else if (volCheck.MayEvictOlderItems)
                {
                    AddWarningOnce(plan, L.T("⚠ 今回の合計削除サイズにより、ごみ箱内の古い項目が自動削除される可能性があります。"));
                }
            }

            return RegisterPlan(plan);
        }

        private bool IsTargetedByOtherPendingPlan(string canonicalPath)
        {
            PruneExpiredPlans();
            foreach (var p in _plans.Values)
            {
                if (p.Items == null) continue;
                foreach (var it in p.Items)
                {
                    if (it.Status == "ok" && !string.IsNullOrEmpty(it.Source) &&
                        string.Equals(it.Source, canonicalPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private void CollectLiveEmptyFolders(string root, List<string> results, CancellationToken ct)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0 && results.Count < _config.MaxFilesPerOp)
            {
                ct.ThrowIfCancellationRequested();
                string cur = stack.Pop();
                if (_guard.IsLevelBProtected(cur, out _, blockAncestors: false)) continue;
                try
                {
                    string[] subDirs = Directory.GetDirectories(cur);
                    foreach (string d in subDirs)
                    {
                        uint attrs = Win32Native.GetLiveFileAttributes(d);
                        if ((attrs & Win32Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0) continue;
                        if (_guard.IsLevelARoot(d) || _guard.IsLevelBProtected(d, out _, blockAncestors: false)) continue;
                        string name = Path.GetFileName(d);
                        if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                        // F5: never list (or look inside) a private folder; a folder that CONTAINS one is searched
                        // for other empty folders but is never a target itself.
                        if (_guard.IsPrivatePath(d, resolveLinks: true)) continue;
                        if (_guard.IsAncestorOfPrivatePath(d)) { stack.Push(d); continue; }

                        if (IsLiveEmptyTree(d))
                            results.Add(d);   // top-most folder holding only empty folders
                        else
                            stack.Push(d);
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// True when the folder holds no files at all: only (nested) empty folders, no hidden files, no links.
        /// Recycling such a folder loses no data. Capped at 500 entries.
        /// </summary>
        internal static bool IsLiveEmptyTree(string dirPath, int maxEntries = 500)
        {
            try
            {
                int n = 0;
                var stack = new Stack<string>();
                stack.Push(dirPath);
                while (stack.Count > 0)
                {
                    foreach (string e in Directory.EnumerateFileSystemEntries(stack.Pop()))
                    {
                        if (++n > maxEntries) return false;
                        var attrs = File.GetAttributes(e);
                        if ((attrs & FileAttributes.Directory) == 0) return false;
                        // OneDrive folders carry a cloud reparse tag: allowed; junctions/symlinks are not "empty".
                        if ((attrs & FileAttributes.ReparsePoint) != 0 && !Win32Native.IsAllowedWalkReparseTag(Win32Native.GetReparseTag(e))) return false;
                        stack.Push(e);
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsLiveDirectoryTrulyEmpty(string dirPath)
        {
            try
            {
                return !Directory.EnumerateFileSystemEntries(dirPath).Any();
            }
            catch
            {
                return false;
            }
        }

        // ---- 5. plan_archive (Zip) & plan_extract (Unzip with MotW, CP932/0x7075, hostile-entry & Zip-Bomb guards)

        public LocalPlan PlanArchive(IEnumerable<string> rawSources, string rawZipDest, CancellationToken ct = default)
        {
            var plan = new LocalPlan { OperationType = "archive" };
            if (!_guard.CheckWriteDestinationAllowed(rawZipDest, out string zipDest, out string destErr))
            {
                plan.BlockedReasons.Add(destErr);
                return RegisterPlan(plan);
            }
            if (!zipDest.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                zipDest += ".zip";
            if (File.Exists(zipDest) || Directory.Exists(zipDest))   // M3: a folder named "x.zip" also blocks the file
            {
                plan.BlockedReasons.Add(L.F("同名の ZIP ファイルが既に存在します（上書き禁止）: {0}", zipDest));
                return RegisterPlan(plan);
            }
            if (AlphaGrouper.IsReservedWindowsName(Path.GetFileName(zipDest)) || TextFolding.ContainsBidiControl(Path.GetFileName(zipDest)))
            {
                // M3: CON.zip, NUL.zip … are device names on Windows; Bidi controls disguise the extension.
                plan.BlockedReasons.Add(L.F("無効なファイル名です: '{0}'", TextFolding.EscapeBidi(Path.GetFileName(zipDest))));
                return RegisterPlan(plan);
            }
            string parent = Path.GetDirectoryName(zipDest);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                plan.BlockedReasons.Add(L.F("保存先の親フォルダが存在しません: {0}", parent));
                return RegisterPlan(plan);
            }

            plan.DestinationRoot = zipDest;
            int fileCount = 0;
            bool archiveCountTruncated = false;
            foreach (string raw in rawSources ?? Enumerable.Empty<string>())
            {
                ct.ThrowIfCancellationRequested();
                if (!_guard.TryCanonicalize(raw, mustExist: true, out string canon, out uint aTag, out bool aIsReparse, out string err))
                {
                    plan.Items.Add(new LocalPlanItem { Source = raw, Status = "blocked", Reason = err });
                    continue;
                }
                if (aIsReparse && !Win32Native.IsAllowedWalkReparseTag(aTag))   // F6
                {
                    plan.Items.Add(new LocalPlanItem { Source = raw, Destination = zipDest, Status = "blocked", Reason = L.T("シンボリックリンク・ジャンクションはコピー元・ZIP 圧縮元として指定できません。") });
                    continue;
                }
                if (IsSourcePrivateOrHardlinkPrivate(canon))
                {
                    plan.Items.Add(new LocalPlanItem { Source = raw, Destination = zipDest, Status = "blocked", Reason = L.T("非公開対象 (privatePaths) 内のファイル・フォルダは ZIP 圧縮元として指定できません。") });
                    continue;
                }
                if (LocalPathGuard.GetDepthBelowDriveRoot(canon) < 1 || _guard.IsLevelBProtected(canon, out _))
                {
                    // C6: never zip a whole drive or a secret/system folder.
                    plan.Items.Add(new LocalPlanItem { Source = raw, Destination = zipDest, Status = "blocked", Reason = L.T("安全保護: ドライブ全体やシステム・機密フォルダは ZIP 圧縮元として指定できません。") });
                    continue;
                }
                bool isDir = Directory.Exists(canon);
                // Block self-zipping loop (destination .zip inside source folder!)
                if (isDir && LocalPathGuard.IsSameOrDescendant(canon, zipDest))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, Destination = zipDest, IsDirectory = true, Status = "blocked", Reason = L.T("圧縮対象のフォルダ内に ZIP ファイルを保存することはできません（無限ループ防止）。") });
                    continue;
                }
                if (Win32Native.IsLiveCloudOnly(canon))
                {
                    plan.Items.Add(new LocalPlanItem { Source = canon, Destination = zipDest, IsDirectory = isDir, Status = "blocked", Reason = L.T("クラウド専用ファイルは ZIP 圧縮できません（先にダウンロードしてください）。") });
                    continue;
                }
                long sz;
                if (isDir)
                {
                    sz = EstimateDirectoryBytes(canon, ref fileCount, 200000, out bool trunc);
                    if (trunc) archiveCountTruncated = true;
                }
                else
                {
                    sz = new FileInfo(canon).Length;
                    fileCount++;
                }
                plan.TotalBytes += sz;
                plan.Items.Add(new LocalPlanItem { Source = canon, Destination = zipDest, IsDirectory = isDir, SizeBytes = sz, Status = "ok" });
            }

            if (fileCount > _config.MaxFilesPerOp)
            {
                string countLabel = archiveCountTruncated ? L.F("{0:N0} 件以上", fileCount) : L.F("{0:N0} 件", fileCount);
                plan.BlockedReasons.Add(L.F("圧縮対象のファイル数が {0} となり上限 ({1:N0} 件) を超えています。", countLabel, _config.MaxFilesPerOp));
            }
            if (plan.TotalBytes > _config.MaxBytesPerOp)
                plan.BlockedReasons.Add(L.F("圧縮対象の合計サイズが上限 ({0}) を超えています。", FormatBytes(_config.MaxBytesPerOp)));

            return RegisterPlan(plan);
        }

        public LocalPlan PlanExtract(string rawZipPath, string rawDestDir, bool confirmLargeCount = false, CancellationToken ct = default)
        {
            var plan = new LocalPlan { OperationType = "extract", AllowLargeExtract = confirmLargeCount };
            if (!_guard.TryCanonicalize(rawZipPath, mustExist: true, out string zipPath, out _, out _, out string zErr))
            {
                plan.BlockedReasons.Add(zErr);
                return RegisterPlan(plan);
            }

            string ext = Path.GetExtension(zipPath);
            if (ext.Equals(".7z", StringComparison.OrdinalIgnoreCase) || ext.Equals(".rar", StringComparison.OrdinalIgnoreCase))
            {
                plan.BlockedReasons.Add(L.F("未対応のアーカイブ形式です ({0})。現在は .zip 形式のみ展開できます。", ext));
                return RegisterPlan(plan);
            }
            if (!ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                plan.BlockedReasons.Add(L.F("展開できるのは .zip ファイルのみです: {0}", Path.GetFileName(zipPath)));
                return RegisterPlan(plan);
            }
            if (IsSourcePrivateOrHardlinkPrivate(zipPath))
            {
                // C4: a private archive must not be unpacked into a visible folder.
                plan.BlockedReasons.Add(L.T("非公開対象 (privatePaths) 内の ZIP ファイルは展開できません。"));
                return RegisterPlan(plan);
            }
            if (Win32Native.IsLiveCloudOnly(zipPath))
            {
                plan.BlockedReasons.Add(L.T("クラウド専用 ZIP ファイルです。先に OneDrive からダウンロードしてから展開してください。"));
                return RegisterPlan(plan);
            }

            if (!_guard.CheckWriteDestinationAllowed(rawDestDir, out string destDir, out string dErr))
            {
                plan.BlockedReasons.Add(dErr);
                return RegisterPlan(plan);
            }
            string parent = Path.GetDirectoryName(destDir);
            if (!Directory.Exists(destDir) && (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)))
            {
                plan.BlockedReasons.Add(L.F("展開先の親フォルダが存在しません: {0}", parent));
                return RegisterPlan(plan);
            }
            if (!Directory.Exists(destDir)) plan.CreatesNewLeafFolder = true;
            plan.DestinationRoot = destDir;

            // Inspect ZIP safely (detect encryption, Zip-Slip, hostile names, case collisions, Zip-Bomb ratio)
            long zipDiskSize = new FileInfo(zipPath).Length;
            long totalUncompressed = 0;
            int entryCount = 0;
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var checkedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var extractProfile = ProfileSource?.Invoke();

            try
            {
                var inspected = ZipEncodingHelper.InspectZipEntries(zipPath);
                foreach (var entry in inspected)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.IsEncrypted)
                    {
                        plan.BlockedReasons.Add(L.T("パスワード付き（暗号化）ZIP は展開できません。"));
                        return RegisterPlan(plan);
                    }
                    if (IsMacOsJunkEntry(entry.DecodedName)) continue;

                    if (!ValidateSafeZipEntryName(entry.DecodedName, destDir, out string safeFullPath, out string entryErr))
                    {
                        plan.BlockedReasons.Add(L.F("危険な ZIP エントリを検出したため中止しました: {0} ({1})", TextFolding.EscapeBidi(entry.DecodedName), entryErr));
                        return RegisterPlan(plan);
                    }
                    if (entry.IsSymlink)
                    {
                        plan.BlockedReasons.Add(L.F("シンボリックリンクを含む ZIP は展開できません: {0}", TextFolding.EscapeBidi(entry.DecodedName)));
                        return RegisterPlan(plan);
                    }
                    // The destination may be fine while an entry goes into AppData, .ssh, a private folder or through a junction below it.
                    if (!_guard.CheckWriteInside(safeFullPath, entry.IsDirectory, checkedDirs, out string placeErr))
                    {
                        plan.BlockedReasons.Add(L.F("危険な ZIP エントリを検出したため中止しました: {0} ({1})", TextFolding.EscapeBidi(entry.DecodedName), placeErr));
                        return RegisterPlan(plan);
                    }
                    if (extractProfile?.NeverOrganizeHit(safeFullPath, includeAncestors: false) is string neverZip)
                    {
                        plan.BlockedReasons.Add(L.F("保存先は整理プロファイルの「整理しないフォルダ」({0}) の中です。", neverZip));
                        return RegisterPlan(plan);
                    }
                    if (!entry.IsDirectory && !seenNames.Add(safeFullPath))
                    {
                        plan.BlockedReasons.Add(L.F("大文字・小文字のみ異なる重複エントリが含まれています (Linux ZIP): {0}", TextFolding.EscapeBidi(entry.DecodedName)));
                        return RegisterPlan(plan);
                    }
                    if (!entry.IsDirectory && File.Exists(safeFullPath))
                    {
                        plan.BlockedReasons.Add(L.F("展開先に同名ファイルが既に存在します（上書き禁止）: {0}", safeFullPath));
                        return RegisterPlan(plan);
                    }

                    if (!entry.IsDirectory)
                    {
                        entryCount++;
                        // M1: ZIP64 sizes can overflow a long sum (negative total bypassed the bomb check).
                        totalUncompressed = entry.UncompressedLength < 0 || totalUncompressed > long.MaxValue - entry.UncompressedLength
                            ? long.MaxValue : totalUncompressed + entry.UncompressedLength;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                plan.BlockedReasons.Add(L.F("ZIP ファイルを読み取れませんでした（破損または未対応形式）: {0}", ex.Message));
                return RegisterPlan(plan);
            }

            // Zip-Bomb detection: extreme compression ratio (> 100x with > 100 MB) OR > MaxBytesPerOp
            if (totalUncompressed > _config.MaxBytesPerOp ||
                (totalUncompressed > 100L * 1024 * 1024 && zipDiskSize > 0 && (double)totalUncompressed / zipDiskSize > 100.0))
            {
                plan.BlockedReasons.Add(L.F("Zip-Bomb 保護: 展開後サイズ ({0}) または圧縮率が安全上限を超えています。", FormatBytes(totalUncompressed)));
                return RegisterPlan(plan);
            }

            if (entryCount > _config.MaxFilesPerOp && !confirmLargeCount)
            {
                plan.BlockedReasons.Add(L.F("ZIP 内に {0:N0} 個のファイルが含まれています（通常上限 {1:N0} 件）。データセット等を意図して展開する場合は confirm_large_count: true を指定してください。", entryCount, _config.MaxFilesPerOp));
                return RegisterPlan(plan);
            }

            try
            {
                var di = new DriveInfo(Path.GetPathRoot(destDir));
                long need = (long)(totalUncompressed * 1.05);
                if (di.IsReady && di.AvailableFreeSpace < need)
                    plan.BlockedReasons.Add(L.F("展開先ドライブの空き容量が不足しています（必要: 約 {0} / 空き: {1}）。", FormatBytes(need), FormatBytes(di.AvailableFreeSpace)));
            }
            catch { }

            plan.TotalBytes = totalUncompressed;
            plan.Items.Add(new LocalPlanItem
            {
                Source = zipPath,
                Destination = destDir,
                IsDirectory = true,
                SizeBytes = totalUncompressed,
                Status = "ok",
            });

            return RegisterPlan(plan);
        }

        internal static bool IsMacOsJunkEntry(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            string n = name.Replace('\\', '/').TrimStart('/');
            if (n.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || n.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))
                return true;
            string leaf = Path.GetFileName(n.TrimEnd('/'));
            return leaf.StartsWith("._", StringComparison.Ordinal);
        }

        /// <summary>
        /// Strict hostile-entry validator for ZIP extraction (v10 #22):
        ///   - Normalizes NFD -> NFC (prevents Chōme duplicates on Windows!)
        ///   - Rejects .., \, drive roots, UNC, \\?\, ADS :, ASCII :, reserved names, trailing dots/spaces
        /// </summary>
        internal static bool ValidateSafeZipEntryName(string entryName, string destDir, out string fullPath, out string error)
        {
            fullPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(entryName)) { error = L.T("空の名前"); return false; }

            // Normalize NFD -> NFC for Windows consistency (v10 #22)
            string nfc = TextFolding.SafeNormalize(entryName, NormalizationForm.FormC);
            if (nfc.StartsWith("/", StringComparison.Ordinal) || nfc.StartsWith("\\", StringComparison.Ordinal))
            {
                error = L.T("絶対パスは禁止されています");
                return false;
            }
            if (nfc.IndexOf(':') >= 0)
            {
                error = L.T("コロン (ドライブ指定または ADS) は禁止されています");
                return false;
            }
            if (TextFolding.ContainsBidiControl(nfc))
            {
                error = L.T("Bidi 制御文字は禁止されています");
                return false;
            }

            string[] segs = nfc.Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0) { error = L.T("空のパス"); return false; }

            foreach (string seg in segs)
            {
                if (seg == "." || seg == "..") { error = L.T("ディレクトリトラバーサル (..)"); return false; }
                if (seg.EndsWith(".", StringComparison.Ordinal) || seg.EndsWith(" ", StringComparison.Ordinal))
                {
                    error = L.F("末尾のドット・空白: '{0}'", seg);
                    return false;
                }
                if (AlphaGrouper.IsReservedWindowsName(seg))
                {
                    error = L.F("Windows 予約名: '{0}'", seg);
                    return false;
                }
                if (seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    error = L.F("無効な文字: '{0}'", seg);
                    return false;
                }
            }

            string combined = Path.GetFullPath(Path.Combine(destDir, Path.Combine(segs)));
            string destFull = LocalPathGuard.TrimTrailing(Path.GetFullPath(destDir));
            if (!LocalPathGuard.IsSameOrDescendant(destFull, combined))
            {
                error = L.T("展開先フォルダ外へのパス逸脱 (Zip-Slip)");
                return false;
            }

            fullPath = combined;
            return true;
        }

        // ---- Helpers

        private static bool AreIdenticalFilesCollisionOnly(string fileA, string fileB, CancellationToken ct)
        {
            try
            {
                var fa = new FileInfo(fileA);
                var fb = new FileInfo(fileB);
                if (fa.Length != fb.Length) return false;
                string ha = TryComputeFileSha256(fileA, out _, null, ct);
                return ha != null && ha == TryComputeFileSha256(fileB, out _, null, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return false;
            }
        }

        private static string MakeUniqueDestPath(string path, HashSet<string> reserved)
        {
            string dir = Path.GetDirectoryName(path) ?? "";
            string stem = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            for (int n = 2; n < 100000; n++)
            {
                string cand = Path.Combine(dir, $"{stem} ({n}){ext}");
                if (!reserved.Contains(cand) && !File.Exists(cand) && !Directory.Exists(cand))
                    return cand;
            }
            return Path.Combine(dir, $"{stem}_{Guid.NewGuid().ToString("N").Substring(0, 6)}{ext}");
        }

        private static string BuildRelativeFolder(string folder, bool includeDriveLetter)
        {
            if (string.IsNullOrEmpty(folder)) return "";
            string root = Path.GetPathRoot(folder) ?? "";
            string rest = folder.Length > root.Length ? folder.Substring(root.Length).TrimStart('\\') : "";
            if (includeDriveLetter && root.Length >= 1 && char.IsLetter(root[0]))
                return string.IsNullOrEmpty(rest) ? root[0].ToString().ToUpperInvariant() : Path.Combine(root[0].ToString().ToUpperInvariant(), rest);
            return rest;
        }

        private bool IsSourcePrivateOrHardlinkPrivate(string canonicalPath) => IsPrivateSource(_guard, _index, canonicalPath);

        /// <summary>Also asked by the executor: a source can change between making and running a plan.</summary>
        internal static bool IsPrivateSource(LocalPathGuard _guard, LocalIndexService _index, string canonicalPath)
        {
            if (string.IsNullOrEmpty(canonicalPath)) return false;
            if (_guard.IsPrivatePath(canonicalPath, resolveLinks: true)) return true;
            if (_guard.IsAncestorOfPrivatePath(canonicalPath)) return true; // C4: a folder that contains a private folder
            if (_index == null || _guard.PrivatePaths.Count == 0 || !File.Exists(canonicalPath)) return false;
            if (!Win32Native.TryGetVolumeGuid(canonicalPath, out string vg, out string mount)) return false;
            string fs = Win32Native.GetFileSystemName(mount);
            bool isRefs = string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
            bool isNtfsOrRefs = isRefs || string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase);
            if (!isNtfsOrRefs) return false;
            return Win32Native.TryGetFileIdBlob(canonicalPath, isRefs, out byte[] fid) &&
                   _index.IsAnyHardlinkPrivate(vg, fid);
        }

        /// <summary>M3: a .git folder up to <paramref name="depth"/> levels below (recycling a parent takes the repo too).</summary>
        private static bool ContainsGitRepository(string dir, int depth)
        {
            if (depth <= 0) return false;
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { return false; }
            foreach (string s in subs)
            {
                try { if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                if (IsGitRepositoryRootOrDotGit(s)) return true;
                string n = Path.GetFileName(s);
                if (n.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                if (ContainsGitRepository(s, depth - 1)) return true;
            }
            return false;
        }

        private static bool IsGitRepositoryRootOrDotGit(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath)) return false;
            string name = Path.GetFileName(LocalPathGuard.TrimTrailing(dirPath));
            if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)) return true;
            string dotGit = Path.Combine(dirPath, ".git");
            return Directory.Exists(dotGit) || File.Exists(dotGit);
        }

        /// <summary>Progress of comparing file contents: bytes over all files of the check. Used from several threads.</summary>
        private sealed class HashProgress
        {
            private readonly Action<LocalOperationProgress> _report;
            private readonly int _files;
            private readonly long _bytes;
            private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
            private long _done, _lastMs = -1000;
            private int _filesDone;

            public HashProgress(IEnumerable<string> files, Action<LocalOperationProgress> report)
            {
                _report = report;
                if (report == null) return;
                foreach (string f in files)
                    try { var fi = new FileInfo(f); if (fi.Exists) { _files++; _bytes += fi.Length; } } catch { }
            }

            public void FileDone() => Interlocked.Increment(ref _filesDone);

            public void Add(int bytes, string file)
            {
                if (_report == null) return;
                long done = Interlocked.Add(ref _done, bytes), now = _sw.ElapsedMilliseconds, last = Interlocked.Read(ref _lastMs);
                if (now - last < 250 || Interlocked.CompareExchange(ref _lastMs, now, last) != last) return;
                _report(new LocalOperationProgress { Phase = "compare", Done = Math.Min(_files, Volatile.Read(ref _filesDone) + 1), Total = _files,
                    BytesDone = Math.Min(done, _bytes), BytesTotal = _bytes, CurrentItem = file });
            }
        }

        private static string TryComputeFileSha256(string filePath, out long length, HashProgress progress, CancellationToken ct)
        {
            length = 0;
            try
            {
                length = new FileInfo(filePath).Length;
                using (var sha = SHA256.Create())
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
                {
                    byte[] buf = new byte[1024 * 1024];
                    int n;
                    while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        sha.TransformBlock(buf, 0, n, null, 0);
                        progress?.Add(n, filePath);
                    }
                    sha.TransformFinalBlock(buf, 0, 0);
                    progress?.FileDone();
                    return BitConverter.ToString(sha.Hash).Replace("-", "");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return null;
            }
        }

        private static bool IsSameHardlink(string volA, byte[] fidA, string volB, byte[] fidB)
        {
            if (string.IsNullOrEmpty(volA) || string.IsNullOrEmpty(volB)) return false;
            if (fidA == null || fidB == null || fidA.Length == 0 || fidA.Length != fidB.Length) return false;
            return string.Equals(volA, volB, StringComparison.OrdinalIgnoreCase) && fidA.SequenceEqual(fidB);
        }

        internal sealed class DirectoryRecycleInfo
        {
            public long TotalBytes;
            public int EntryCount;
            public bool Truncated;
            public bool HasUnreadableDir;
            public bool HasNonAllowedReparse;
            public bool HasLongPath;
            public string SampleProblemPath;
            public string ProblemReason;
        }

        internal static DirectoryRecycleInfo ComputeDirectoryRecycleInfo(string dir, int maxEntries = 200000, CancellationToken ct = default)
        {
            var info = new DirectoryRecycleInfo();
            if (dir.Length >= 260)
            {
                info.HasLongPath = true;
                info.SampleProblemPath = dir;
                info.ProblemReason = L.T("260 文字以上のパス");
                return info;
            }

            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string cur = stack.Pop();
                var entries = Win32Native.EnumerateDirectoryFast(cur, isNtfsOrRefs: false, isRefs: false, out bool complete, out int err, out _);
                if (!complete)
                {
                    info.HasUnreadableDir = true;
                    info.SampleProblemPath = cur;
                    info.ProblemReason = L.F("読み取り不能なサブフォルダ (Win32 error {0}): {1}", err, cur);
                    return info;
                }
                foreach (var e in entries)
                {
                    string child = Path.Combine(cur, e.Name);
                    if (child.Length >= 260)
                    {
                        info.HasLongPath = true;
                        info.SampleProblemPath = child;
                        info.ProblemReason = L.F("260 文字以上のパス: {0}", child);
                        return info;
                    }
                    if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag))
                    {
                        info.HasNonAllowedReparse = true;
                        info.SampleProblemPath = child;
                        info.ProblemReason = L.F("ジャンクション／シンボリックリンク: {0}", child);
                        return info;
                    }
                    info.EntryCount++;
                    if (info.EntryCount > maxEntries)
                    {
                        info.Truncated = true;
                        info.SampleProblemPath = child;
                        info.ProblemReason = L.F("項目数が計測上限 ({0:N0} 件) を超えました", maxEntries);
                        return info;
                    }
                    if (e.IsDirectory) stack.Push(child);
                    else info.TotalBytes += Math.Max(0, e.SizeBytes);
                }
            }
            return info;
        }

        internal sealed class CrossDriveDirInspection
        {
            public bool HasNonAllowedReparse;
            public bool HasUnreadableDir;
            public string SampleProblemPath;
        }

        /// <summary>H11: length of the longest path below <paramref name="dir"/>, relative to it (stops after maxEntries).</summary>
        internal static int MaxRelativePathLength(string dir, int maxEntries)
        {
            int max = 0, seen = 0;
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0 && seen < maxEntries)
            {
                string cur = stack.Pop();
                List<FastDirEntry> entries;
                try { entries = Win32Native.EnumerateDirectoryFast(cur, isNtfsOrRefs: false, isRefs: false); }
                catch { continue; }
                foreach (var e in entries)
                {
                    seen++;
                    string child = Path.Combine(cur, e.Name);
                    max = Math.Max(max, child.Length - dir.Length);
                    if (e.IsDirectory && (!e.IsReparsePoint || Win32Native.IsAllowedWalkReparseTag(e.ReparseTag))) stack.Push(child);
                }
            }
            return max;
        }

        internal static CrossDriveDirInspection InspectDirectoryForCrossDriveMove(string dir, CancellationToken ct = default)
        {
            var res = new CrossDriveDirInspection();
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string cur = stack.Pop();
                var entries = Win32Native.EnumerateDirectoryFast(cur, isNtfsOrRefs: false, isRefs: false, out bool complete, out _, out _);
                if (!complete)
                {
                    res.HasUnreadableDir = true;
                    res.SampleProblemPath = cur;
                    return res;
                }
                foreach (var e in entries)
                {
                    string child = Path.Combine(cur, e.Name);
                    if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag))
                    {
                        res.HasNonAllowedReparse = true;
                        res.SampleProblemPath = child;
                        return res;
                    }
                    if (e.IsDirectory) stack.Push(child);
                }
            }
            return res;
        }

        private static long EstimateDirectoryBytes(string dir, ref int fileCount, int stopAtFiles, out bool truncated)
        {
            long total = 0;
            truncated = false;
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                try
                {
                    foreach (var e in Win32Native.EnumerateDirectoryFast(cur, isNtfsOrRefs: false, isRefs: false))
                    {
                        if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                        if (e.IsDirectory) stack.Push(Path.Combine(cur, e.Name));
                        else
                        {
                            total += Math.Max(0, e.SizeBytes);
                            fileCount++;
                            if (fileCount >= stopAtFiles) { truncated = true; return total; }
                        }
                    }
                }
                catch { }
            }
            return total;
        }

        private static void AddWarningOnce(LocalPlan plan, string msg)
        {
            if (!plan.Warnings.Contains(msg)) plan.Warnings.Add(msg);
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }

        public void Dispose()
        {
            _grouper.Dispose();
        }
    }

    internal sealed class ZipEntryMeta
    {
        public string RawName { get; set; }
        public string DecodedName { get; set; }
        public long UncompressedLength { get; set; }
        public bool IsDirectory { get; set; }
        public bool IsEncrypted { get; set; }
        public bool IsSymlink { get; set; }
    }

    /// <summary>
    /// Reads ZIP central directory headers directly so we accurately support:
    ///   1. Info-ZIP Unicode Path Extra Field (0x7075, written by 7-Zip / WinRAR)
    ///   2. UTF-8 General Purpose Bit 11 (0x0800)
    ///   3. Strict UTF-8 (Mac zips without bit 11)
    ///   4. Shift-JIS / CP932 fallback (Japanese Windows Explorer / Lhaplus zips!)
    ///   5. Encryption bit (0x0001) & Unix symlink external attribute (0xA000) detection!
    /// </summary>
    internal static class ZipEncodingHelper
    {
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly Encoding Cp932;

        static ZipEncodingHelper()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Cp932 = Encoding.GetEncoding(932);
        }

        public static List<ZipEntryMeta> InspectZipEntries(string zipPath)
        {
            var list = new List<ZipEntryMeta>();
            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var br = new BinaryReader(fs))
            {
                // Locate End of Central Directory (EOCD: 0x06054b50) in last 65 KB
                long searchStart = Math.Max(0, fs.Length - 65557);
                fs.Position = searchStart;
                byte[] tail = br.ReadBytes((int)(fs.Length - searchStart));
                int eocdPos = -1, loosePos = -1;
                for (int i = tail.Length - 22; i >= 0; i--)
                {
                    if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                    {
                        // M1: the record's comment must end exactly at the end of the file; a signature inside a
                        // crafted comment is not the real end record.
                        int commentLen = BitConverter.ToUInt16(tail, i + 20);
                        if (loosePos < 0) loosePos = i;
                        if (i + 22 + commentLen != tail.Length) continue;
                        eocdPos = i;
                        break;
                    }
                }
                if (eocdPos < 0) eocdPos = loosePos;   // writers that append bytes after the record: last signature
                if (eocdPos < 0)
                    throw new InvalidDataException(L.T("ZIP セントラルディレクトリが見つかりません。"));

                long totalEntries = BitConverter.ToUInt16(tail, eocdPos + 10);
                long cdOffset = BitConverter.ToUInt32(tail, eocdPos + 16);

                // Real ZIP64 End of Central Directory Locator (0x07064b50) + ZIP64 EOCD (0x06064b50)
                if (totalEntries == 0xFFFF || cdOffset == 0xFFFFFFFF)
                {
                    if (eocdPos >= 20 &&
                        tail[eocdPos - 20] == 0x50 && tail[eocdPos - 19] == 0x4B &&
                        tail[eocdPos - 18] == 0x06 && tail[eocdPos - 17] == 0x07)
                    {
                        long zip64EocdOffset = BitConverter.ToInt64(tail, eocdPos - 12);
                        if (zip64EocdOffset >= 0 && zip64EocdOffset + 56 <= fs.Length)
                        {
                            fs.Position = zip64EocdOffset;
                            uint z64Sig = br.ReadUInt32();
                            if (z64Sig != 0x06064B50)
                                throw new InvalidDataException(L.T("ZIP64 セントラルディレクトリ署名が不正です。"));
                            br.ReadInt64(); // record size
                            br.ReadUInt16(); // version made by
                            br.ReadUInt16(); // version needed
                            br.ReadUInt32(); // disk number
                            br.ReadUInt32(); // start disk
                            br.ReadInt64(); // entries on this disk
                            totalEntries = br.ReadInt64();
                            br.ReadInt64(); // cd size
                            cdOffset = br.ReadInt64();
                        }
                        else
                        {
                            throw new InvalidDataException(L.T("ZIP64 EOCD オフセットが不正です。"));
                        }
                    }
                    else
                    {
                        throw new InvalidDataException(L.T("ZIP64 EOCD ロケータが見つかりません。"));
                    }
                }

                if (cdOffset < 0 || cdOffset > fs.Length || totalEntries < 0 || totalEntries > 5_000_000)
                    throw new InvalidDataException(L.T("ZIP セントラルディレクトリのオフセットまたはエントリ数が不正です。"));

                fs.Position = cdOffset;
                for (long i = 0; i < totalEntries; i++)
                {
                    if (fs.Position + 46 > fs.Length) break;
                    uint sig = br.ReadUInt32();
                    if (sig != 0x02014B50) break;
                    ushort versionMadeBy = br.ReadUInt16();
                    br.ReadUInt16(); // version needed
                    ushort gpFlags = br.ReadUInt16();
                    br.ReadUInt16(); // compression
                    br.ReadUInt32(); // mod time/date
                    br.ReadUInt32(); // crc32
                    uint compSize32 = br.ReadUInt32();
                    uint uncompSize32 = br.ReadUInt32();
                    ushort nameLen = br.ReadUInt16();
                    ushort extraLen = br.ReadUInt16();
                    ushort commentLen = br.ReadUInt16();
                    br.ReadUInt16(); // disk start
                    br.ReadUInt16(); // internal attrs
                    uint extAttrs = br.ReadUInt32();
                    br.ReadUInt32(); // local header offset

                    byte[] nameBytes = br.ReadBytes(nameLen);
                    byte[] extraBytes = br.ReadBytes(extraLen);
                    if (commentLen > 0) fs.Position += commentLen;

                    long uncompSize = uncompSize32;
                    if (uncompSize32 == 0xFFFFFFFF || compSize32 == 0xFFFFFFFF)
                    {
                        if (TryReadZip64UncompressedSize(extraBytes, uncompSize32 == 0xFFFFFFFF, out long z64Uncomp))
                            uncompSize = z64Uncomp;
                    }

                    string decoded = TryReadInfoZipUnicodePath(extraBytes) ?? DecodeEntryBytes(nameBytes, (gpFlags & 0x0800) != 0);
                    bool isUnix = (versionMadeBy >> 8) == 3;
                    uint unixMode = (extAttrs >> 16) & 0xF000;
                    bool isSymlink = isUnix && unixMode == 0xA000;

                    list.Add(new ZipEntryMeta
                    {
                        RawName = decoded,
                        DecodedName = decoded,
                        UncompressedLength = uncompSize,
                        IsDirectory = decoded.EndsWith("/") || decoded.EndsWith("\\"),
                        IsEncrypted = (gpFlags & 0x0001) != 0,
                        IsSymlink = isSymlink,
                    });
                }
            }
            return list;
        }

        private static bool TryReadZip64UncompressedSize(byte[] extra, bool needUncomp, out long uncompSize)
        {
            uncompSize = 0;
            if (!needUncomp || extra == null || extra.Length < 12) return false;
            int pos = 0;
            while (pos + 4 <= extra.Length)
            {
                ushort headerId = BitConverter.ToUInt16(extra, pos);
                ushort dataSize = BitConverter.ToUInt16(extra, pos + 2);
                pos += 4;
                if (pos + dataSize > extra.Length) break;
                if (headerId == 0x0001 && dataSize >= 8)
                {
                    // Per APPNOTE 4.5.3: Original Size appears first when its 32-bit field is 0xFFFFFFFF
                    uncompSize = BitConverter.ToInt64(extra, pos);
                    return uncompSize >= 0;
                }
                pos += dataSize;
            }
            return false;
        }

        private static string TryReadInfoZipUnicodePath(byte[] extra)
        {
            if (extra == null || extra.Length < 9) return null;
            int pos = 0;
            while (pos + 4 <= extra.Length)
            {
                ushort headerId = BitConverter.ToUInt16(extra, pos);
                ushort dataSize = BitConverter.ToUInt16(extra, pos + 2);
                pos += 4;
                if (pos + dataSize > extra.Length) break;
                if (headerId == 0x7075 && dataSize >= 5 && extra[pos] == 1)
                {
                    return Encoding.UTF8.GetString(extra, pos + 5, dataSize - 5);
                }
                pos += dataSize;
            }
            return null;
        }

        private static string DecodeEntryBytes(byte[] bytes, bool utf8Flag)
        {
            if (utf8Flag) return Encoding.UTF8.GetString(bytes);
            try { return StrictUtf8.GetString(bytes); }
            catch { return Cp932.GetString(bytes); }
        }
    }
}
