using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Executes confirmed LocalPlan operations with:
    ///   - Write-ahead local_audit.jsonl logging (in_progress -> completed/cancelled/undone)
    ///   - 1 MB chunked cancellable copy & cross-drive folder move with timestamp preservation
    ///   - Direct NTFS case-only rename & two-step temp staging for swaps/cycles
    ///   - Verified Recycle Bin deletion (aborts immediately on PermanentDeleteDetected)
    ///   - Mark-of-the-Web (Zone.Identifier) propagation + streaming Zip-Bomb cap on extract
    ///   - Windows Defender Controlled Folder Access guidance on access-denied in Known Folders
    ///   - LIFO Recycle-Bin Undo with user-edit protection & confirmed large-copy fallback
    /// </summary>
    public sealed class LocalOperationExecutor
    {
        private const int CopyBufferBytes = 1024 * 1024; // 1 MB chunked cancellable copy

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        private readonly LocalMcpConfig _config;
        private readonly LocalPathGuard _guard;
        private readonly LocalIndexService _index;
        private readonly LocalContentIndexService _content;
        private readonly string _auditLogPath;
        private readonly object _auditLock = new object();

        public LocalOperationExecutor(
            LocalMcpConfig config,
            LocalPathGuard guard,
            LocalIndexService index,
            string auditLogPath = null,
            LocalContentIndexService content = null)
        {
            _config = config ?? new LocalMcpConfig();
            _guard = guard ?? new LocalPathGuard(_config);
            _index = index;
            _content = content;
            _auditLogPath = string.IsNullOrWhiteSpace(auditLogPath) ? LocalMcpConfig.DefaultAuditLogPath : auditLogPath;
            LocalMcpConfig.EnsurePrivateDataDir(Path.GetDirectoryName(_auditLogPath));
        }

        public string AuditLogPath => _auditLogPath;

        public LocalExecuteResult Execute(LocalPlan plan, Action<LocalOperationProgress> onProgress, CancellationToken ct)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));

            string opId = "loc_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var okItems = plan.Items.Where(i => i.Status == "ok").ToList();
            var result = new LocalExecuteResult
            {
                OpId = opId,
                OperationType = plan.OperationType,
                TotalFiles = okItems.Count,
                TotalBytes = plan.TotalBytes,
                Skipped = plan.SkippedCount,
            };

            // Execute-time recheck: refuse when destination mutex cannot be acquired (never silently proceed!)
            NamedMutexLease destLock = null;
            if (!string.IsNullOrWhiteSpace(plan.DestinationRoot))
            {
                destLock = AcquireDestinationLock(plan.DestinationRoot, out string lockErr);
                if (destLock == null)
                {
                    result.Failed = Math.Max(1, okItems.Count);
                    result.Errors.Add(lockErr ?? L.T("別の操作が同じ保存先フォルダを使用中のため実行できませんでした。完了後にもう一度お試しください。"));
                    result.Summary = result.Errors[0];
                    return result;
                }
            }

            using (destLock)
            {
                // Execute-time recheck: free disk space for copy, cross-drive move, archive, extract
                if (!RecheckFreeDiskSpace(plan, okItems, out string spaceErr))
                {
                    result.Failed = Math.Max(1, okItems.Count);
                    result.Errors.Add(spaceErr);
                    result.Summary = spaceErr;
                    return result;
                }

                // Execute-time recheck: batched Restart Manager lock check before move / recycle / rename
                var lockedNow = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                if (plan.OperationType == "move" || plan.OperationType == "recycle" || plan.OperationType == "rename")
                {
                    var lockPaths = okItems
                        .Where(i => !i.IsDirectory && !string.IsNullOrEmpty(i.Source) && i.Source.Length < 260 && !i.IsCloudOnly && File.Exists(i.Source))
                        .Select(i => i.Source)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (lockPaths.Count > 0)
                        lockedNow = Win32SafeOps.FindLockedFilesBatch(lockPaths);
                }

                var audit = new LocalAuditEntry
                {
                    OpId = opId,
                    TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    OperationType = plan.OperationType,
                    State = "in_progress",
                };

                // Write-ahead header BEFORE touching disk so crash recovery always sees in_progress!
                AppendAuditRecord(audit);

                var affectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long bytesDone = 0;

                // Fix C: cache destination volume GUID once and source volume GUID per parent folder
                string destVolGuid = !string.IsNullOrEmpty(plan.DestinationRoot) && Win32Native.TryGetVolumeGuid(plan.DestinationRoot, out string dvg, out _)
                    ? dvg : null;
                var parentVolCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                using (var stepWriter = OpenStepAuditWriter())
                {
                    try
                    {
                        if (plan.OperationType == "rename")
                        {
                            ExecuteRename(okItems, lockedNow, audit, stepWriter, result, affectedPaths, onProgress, ct);
                        }
                        else if (plan.OperationType == "archive")
                        {
                            ExecuteArchive(plan, okItems, audit, stepWriter, result, affectedPaths, ref bytesDone, onProgress, ct);
                        }
                        else if (plan.OperationType == "extract")
                        {
                            ExecuteExtract(plan, okItems, audit, stepWriter, result, affectedPaths, ref bytesDone, onProgress, ct);
                        }
                        else
                        {
                            ExecuteStandardItems(plan, okItems, lockedNow, destVolGuid, parentVolCache, audit, stepWriter, result, affectedPaths, ref bytesDone, onProgress, ct);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        result.Cancelled = true;
                    }
                }

                audit.State = result.Cancelled ? "cancelled" : "completed";
                AppendAuditRecord(audit);

                // Ensure any auto-created group folders are also synced into local_index.db
                foreach (string cd in audit.CreatedDirs) affectedPaths.Add(cd);
                SyncIndexesAfterAudit(audit, isUndo: false, affectedPaths);

                result.Ok = !result.Cancelled && result.Failed == 0;
                result.Summary = BuildExecuteSummary(result);
                return result;
            }
        }

        /// <summary>Copies a prepared (staged) file to its destination; refuses to overwrite; recorded for Undo.</summary>
        private void WriteGeneratedFile(LocalPlanItem item, LocalAuditEntry audit, StreamWriter stepWriter, HashSet<string> affectedPaths, ref long bytesDone)
        {
            if (!_guard.CheckWriteDestinationAllowed(item.Destination, out string canon, out string err))
                throw new UnauthorizedAccessException(err);
            if (File.Exists(canon) || Directory.Exists(canon))
                throw new IOException(L.F("保存先に同じ名前のファイルがあります（上書きしません）: {0}", canon));
            if (string.IsNullOrEmpty(item.Source) || !File.Exists(item.Source))
                throw new FileNotFoundException(L.T("一覧 CSV の準備ファイルが見つかりません。計画を作り直してください。"), item.Source);
            var step = UnfinishedStep(item.Source, canon);
            step.Generated = true;
            WriteStepAudit(stepWriter, audit, step);
            // Scan S2: folders created for the CSV are recorded on the operation, so Undo removes them (when empty)
            // at the end, after every file of the plan is back.
            EnsureParentDirectoryTracked(canon, audit.CreatedDirs);
            CopyFileChunked(item.Source, canon, step.PartialToken, null, ref bytesDone, 0, 0, 1, null, CancellationToken.None);
            var fi = new FileInfo(canon);
            long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            step.SizeBytes = fi.Length;
            step.DestModifiedUtcMs = mtime;
            step.CreatedFiles = new List<string> { canon };
            step.CreatedFileSizes = new List<long> { fi.Length };
            step.CreatedFileMtimesMs = new List<long> { mtime };
            step.Phase = null;
            step.PartialToken = null;
            audit.Items.Add(step);
            WriteStepAudit(stepWriter, audit, step);
            affectedPaths.Add(canon);
            try   // the staged copy (and its own staging folder) is no longer needed
            {
                File.Delete(item.Source);
                string stagedDir = Path.GetDirectoryName(item.Source);
                if (Directory.Exists(stagedDir) && !Directory.EnumerateFileSystemEntries(stagedDir).Any()) Directory.Delete(stagedDir);
            }
            catch { }
        }

        private static bool RecheckFreeDiskSpace(LocalPlan plan, List<LocalPlanItem> okItems, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(plan.DestinationRoot)) return true;
            if (plan.OperationType != "copy" && plan.OperationType != "move" &&
                plan.OperationType != "archive" && plan.OperationType != "extract")
                return true;

            long needBytes = 0;
            if (plan.OperationType == "move")
            {
                foreach (var it in okItems)
                    if (!it.IsSameVolumeMove) needBytes += Math.Max(0, it.SizeBytes);
            }
            else
            {
                foreach (var it in okItems) needBytes += Math.Max(0, it.SizeBytes);
            }
            if (needBytes <= 0) return true;

            long required = (long)(needBytes * 1.05);
            try
            {
                string root = Path.GetPathRoot(plan.DestinationRoot);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady && di.AvailableFreeSpace < required)
                    {
                        error = L.F("実行前チェック: 保存先ドライブ ({0}) の空き容量が不足しています（必要: 約 {1:F1} MB / 空き: {2:F1} MB）。", di.Name, required / (1024.0 * 1024.0), di.AvailableFreeSpace / (1024.0 * 1024.0));
                        return false;
                    }
                }
            }
            catch { }
            return true;
        }

        private void ExecuteStandardItems(
            LocalPlan plan,
            List<LocalPlanItem> okItems,
            Dictionary<string, List<string>> lockedNow,
            string destVolGuid,
            Dictionary<string, string> parentVolCache,
            LocalAuditEntry audit,
            StreamWriter stepWriter,
            LocalExecuteResult result,
            HashSet<string> affectedPaths,
            ref long bytesDone,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            var recycleVolCumulative = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < okItems.Count; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    result.Cancelled = true;
                    break;
                }

                var item = okItems[i];
                ReportProgress(onProgress, plan.OperationType, i, okItems.Count, bytesDone, plan.TotalBytes, item.Source ?? item.Destination);

                try
                {
                    if (!string.IsNullOrEmpty(item.Source) && lockedNow.TryGetValue(item.Source, out var lockers) && lockers.Count > 0)
                        throw new IOException(L.F("使用中のため処理できません ({0})", string.Join(", ", lockers)));

                    // a generated file (batch CSV) inside a copy / move plan is written, never moved.
                    if (item.Generated && plan.OperationType != "pipeline_report")
                    {
                        WriteGeneratedFile(item, audit, stepWriter, affectedPaths, ref bytesDone);
                        result.Succeeded++;
                        continue;
                    }

                    switch (plan.OperationType)
                    {
                        case "create_folder":
                            if (!_guard.CheckWriteDestinationAllowed(item.Destination, out string cfCanon, out string cfErr))
                                throw new UnauthorizedAccessException(cfErr);
                            if (!Directory.Exists(cfCanon))
                            {
                                var cfStep = new LocalAuditItem { Destination = cfCanon, IsDirectory = true, Phase = "intent" };
                                WriteStepAudit(stepWriter, audit, cfStep);
                                Directory.CreateDirectory(cfCanon);
                                audit.CreatedDirs.Add(cfCanon);
                                cfStep.Phase = null;
                                audit.Items.Add(cfStep);
                                WriteStepAudit(stepWriter, audit, cfStep);
                                affectedPaths.Add(cfCanon);
                            }
                            result.Succeeded++;
                            break;

                        case "pipeline_report":
                            // Pipeline guide v3 §6 / tracker 1.9: copy the prepared CSV index; never overwrite.
                            WriteGeneratedFile(item, audit, stepWriter, affectedPaths, ref bytesDone);
                            result.Succeeded++;
                            break;

                        case "move":
                            ExecuteMoveItem(item, destVolGuid, parentVolCache, audit, stepWriter, affectedPaths, ref bytesDone, plan.TotalBytes, i, okItems.Count, onProgress, ct);
                            result.Succeeded++;
                            break;

                        case "copy":
                            ExecuteCopyItem(item, audit, stepWriter, affectedPaths, ref bytesDone, plan.TotalBytes, i, okItems.Count, onProgress, ct);
                            result.Succeeded++;
                            break;

                        case "recycle":
                            if (!_guard.CheckRecycleSourceAllowed(item.Source, plan.AllowBuildOutputs, out string rcCanon, out string rcErr, out _))
                                throw new UnauthorizedAccessException(rcErr);
                            if (plan.EmptyFoldersOnly && item.IsDirectory && !LocalOperationPlanner.IsLiveEmptyTree(rcCanon))
                                throw new IOException(L.F("実行前チェック: フォルダが空ではなくなったためごみ箱への移動を中止しました: {0}", rcCanon));

                            long rcSize;
                            if (item.IsDirectory)
                            {
                                var dirInfo = LocalOperationPlanner.ComputeDirectoryRecycleInfo(rcCanon);
                                if (dirInfo.HasUnreadableDir || dirInfo.Truncated || dirInfo.HasNonAllowedReparse || dirInfo.HasLongPath)
                                    throw new IOException(L.F("安全保護 (C2): フォルダをごみ箱へ安全に移動できません（{0}）。", dirInfo.ProblemReason));
                                rcSize = dirInfo.TotalBytes;
                            }
                            else
                            {
                                if (!File.Exists(rcCanon)) throw new FileNotFoundException(L.T("削除対象が見つかりません。"), rcCanon);
                                rcSize = new FileInfo(rcCanon).Length;
                            }

                            string rcVolKey = Win32Native.TryGetVolumeGuid(rcCanon, out string rvg, out _) ? rvg : (Path.GetPathRoot(rcCanon) ?? "");
                            long newCum = (recycleVolCumulative.TryGetValue(rcVolKey, out long prevCum) ? prevCum : 0) + rcSize;
                            var pre = Win32SafeOps.CheckRecycleBinAvailable(rcCanon, newCum);
                            if (!pre.Allowed)
                                throw new IOException(pre.BlockReason);

                            var rcStep = new LocalAuditItem { Source = rcCanon, IsDirectory = item.IsDirectory, SizeBytes = rcSize, Phase = "intent" };
                            WriteStepAudit(stepWriter, audit, rcStep);

                            var rb = Win32SafeOps.SendToRecycleBinVerified(rcCanon);
                            if (rb.PermanentDeleteDetected)
                            {
                                result.Failed++;
                                result.Errors.Add(rb.Error);
                                result.Cancelled = true;
                                return; // Abort ALL remaining items immediately!
                            }
                            if (!rb.Recycled)
                                throw new IOException(rb.Error ?? L.T("ごみ箱への移動に失敗しました。"));

                            recycleVolCumulative[rcVolKey] = newCum;
                            rcStep.RecycledPath = rb.RecycledItemPath;
                            rcStep.Phase = null;
                            audit.Items.Add(rcStep);
                            WriteStepAudit(stepWriter, audit, rcStep);
                            affectedPaths.Add(rcCanon);
                            bytesDone += rcSize;
                            result.Succeeded++;
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    result.Cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    result.Failed++;
                    result.Errors.Add(FormatExecutionError(item.Source ?? item.Destination, item.Destination, ex));
                }
            }

            ReportProgress(onProgress, plan.OperationType, result.Succeeded, okItems.Count, bytesDone, plan.TotalBytes, "");
        }

        private static bool IsSameVolumeCached(string src, bool isDir, string destVolGuid, string dst, Dictionary<string, string> parentVolCache)
        {
            if (string.IsNullOrEmpty(destVolGuid))
                return LocalPathGuard.IsSameVolume(src, dst);
            string key = isDir ? src : (Path.GetDirectoryName(src) ?? src);
            if (!parentVolCache.TryGetValue(key, out string srcVg))
            {
                srcVg = Win32Native.TryGetVolumeGuid(key, out string vg, out _) ? vg : null;
                parentVolCache[key] = srcVg;
            }
            return !string.IsNullOrEmpty(srcVg) && string.Equals(srcVg, destVolGuid, StringComparison.OrdinalIgnoreCase);
        }

        private void ExecuteMoveItem(
            LocalPlanItem item,
            string destVolGuid,
            Dictionary<string, string> parentVolCache,
            LocalAuditEntry audit,
            StreamWriter stepWriter,
            HashSet<string> affectedPaths,
            ref long bytesDone,
            long totalBytes,
            int index,
            int totalItems,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            if (!_guard.CheckMoveSourceAllowed(item.Source, out string src, out string srcErr))
                throw new UnauthorizedAccessException(srcErr);
            if (!_guard.CheckWriteDestinationAllowed(item.Destination, out string dst, out string dstErr))
                throw new UnauthorizedAccessException(dstErr);
            if (File.Exists(dst) || Directory.Exists(dst))
                throw new IOException(L.F("移動先に既に存在します（上書き禁止）: {0}", dst));

            EnsureParentDirectoryTracked(dst, audit.CreatedDirs);

            bool sameVol = !TestForceCrossDrive && IsSameVolumeCached(src, item.IsDirectory, destVolGuid, dst, parentVolCache);
            if (item.IsDirectory)
            {
                if (sameVol)
                {
                    var step = new LocalAuditItem { Source = src, Destination = dst, IsDirectory = true, SizeBytes = item.SizeBytes, Phase = "intent" };
                    WriteStepAudit(stepWriter, audit, step);
                    Directory.Move(src, dst);
                    step.Phase = null;
                    audit.Items.Add(step);
                    WriteStepAudit(stepWriter, audit, step);
                    affectedPaths.Add(src);
                    affectedPaths.Add(dst);
                    bytesDone += item.SizeBytes;
                }
                else
                {
                    // C1: Cross-drive folder move — refuse junctions/symlinks/unreadable dirs, copy verified pairs,
                    // log SourceRetained=true BEFORE deleting ONLY the exact verified copied files (never DeleteDirectoryTreeSafe!).
                    var crossCheck = LocalOperationPlanner.InspectDirectoryForCrossDriveMove(src);
                    if (crossCheck.HasNonAllowedReparse || crossCheck.HasUnreadableDir)
                        throw new IOException(L.F("安全保護 (C1): ジャンクション・シンボリックリンクまたは読み取り不能フォルダ ({0}) が含まれるため別ドライブへ移動できません。", crossCheck.SampleProblemPath));

                    var copiedPairs = new List<CopiedFileRecord>();
                    var createdDirs = new List<string>();
                    var visitedSrcDirs = new List<string>();
                    // A4: recorded before the first byte, so Undo can clean up after a forced stop during the copy.
                    string token = NewPartialToken();
                    WriteStepAudit(stepWriter, audit, new LocalAuditItem { Source = src, Destination = dst, IsDirectory = true, SizeBytes = item.SizeBytes, SourceRetained = true, PartialToken = token, Phase = "intent" });
                    try
                    {
                        CopyDirectoryRecursive(src, dst, token, copiedPairs, createdDirs, visitedSrcDirs, failOnReparseOrError: true, ref bytesDone, totalBytes, index, totalItems, onProgress, ct, p => _guard.IsPrivatePath(p));
                    }
                    catch
                    {
                        TryRollbackPartialDirectory(dst, copiedPairs.Select(x => x.DstFile).ToList(), createdDirs);
                        throw;
                    }

                    // H8: Persist SourceRetained=true with CreatedFiles/Sizes/Mtimes BEFORE touching source!
                    var step = new LocalAuditItem
                    {
                        Source = src,
                        Destination = dst,
                        IsDirectory = true,
                        SizeBytes = item.SizeBytes,
                        CreatedFiles = copiedPairs.Select(p => p.DstFile).ToList(),
                        CreatedFileSizes = copiedPairs.Select(p => p.ExpectedSize).ToList(),
                        CreatedFileMtimesMs = copiedPairs.Select(p => p.DstMtimeMs).ToList(),
                        CreatedDirs = createdDirs,
                        SourceRetained = true,
                        Phase = "intent",
                    };
                    audit.Items.Add(step);
                    WriteStepAudit(stepWriter, audit, step);

                    bool allSourceDeleted = DeleteCopiedSourceFilesVerified(copiedPairs, visitedSrcDirs, out string deleteNote);
                    step.SourceRetained = !allSourceDeleted;
                    step.Phase = null;
                    WriteStepAudit(stepWriter, audit, step);

                    affectedPaths.Add(src);
                    affectedPaths.Add(dst);
                    foreach (var p in copiedPairs) affectedPaths.Add(p.DstFile);
                    if (!allSourceDeleted)
                        throw new IOException(L.F("コピーは完了しましたが一部コピー元を安全のため保持しました（{0}）。元に戻す (Undo) でコピー先を安全に取り消せます。", deleteNote));
                }
            }
            else
            {
                if (sameVol)
                {
                    var step = new LocalAuditItem { Source = src, Destination = dst, IsDirectory = false, SizeBytes = item.SizeBytes, Phase = "intent" };
                    WriteStepAudit(stepWriter, audit, step);
                    File.Move(src, dst);
                    bytesDone += item.SizeBytes;
                    var fi = new FileInfo(dst);
                    step.SizeBytes = fi.Length;
                    step.DestModifiedUtcMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    step.Phase = null;
                    audit.Items.Add(step);
                    WriteStepAudit(stepWriter, audit, step);
                    affectedPaths.Add(src);
                    affectedPaths.Add(dst);
                }
                else
                {
                    // H8 + TOCTOU: verify copy, log SourceRetained=true BEFORE deleting source, only delete dst if we created it!
                    var srcFiBefore = new FileInfo(src);
                    long expectedLen = srcFiBefore.Length;
                    DateTime cUtc = srcFiBefore.CreationTimeUtc;
                    DateTime mUtc = srcFiBefore.LastWriteTimeUtc;
                    long expectedSrcMtimeMs = new DateTimeOffset(mUtc).ToUnixTimeMilliseconds();

                    var step = UnfinishedStep(src, dst);   // A4: recorded before the first byte
                    step.SourceRetained = true;
                    WriteStepAudit(stepWriter, audit, step);
                    CopyFileChunked(src, dst, step.PartialToken, cUtc, ref bytesDone, totalBytes, index, totalItems, onProgress, ct);

                    var dstFi = new FileInfo(dst);
                    if (!dstFi.Exists || dstFi.Length != expectedLen)
                    {
                        try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                        throw new IOException(L.F("コピー後のサイズ検証に失敗したため移動元を保持しました: {0}", src));
                    }

                    step.SizeBytes = dstFi.Length;
                    step.DestModifiedUtcMs = new DateTimeOffset(dstFi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    step.PartialToken = null;
                    audit.Items.Add(step);
                    WriteStepAudit(stepWriter, audit, step);

                    // Verify source did not change while copying before deleting it
                    var srcFiAfter = new FileInfo(src);
                    long afterMtimeMs = new DateTimeOffset(srcFiAfter.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    if (srcFiAfter.Length != expectedLen || Math.Abs(afterMtimeMs - expectedSrcMtimeMs) > 2000)
                        throw new IOException(L.F("コピー中に移動元ファイルが変更されたため移動元を保持しました: {0}", src));

                    if ((srcFiAfter.Attributes & FileAttributes.ReadOnly) != 0)
                        srcFiAfter.Attributes &= ~FileAttributes.ReadOnly;
                    File.Delete(src);

                    step.SourceRetained = false;
                    step.Phase = null;
                    WriteStepAudit(stepWriter, audit, step);
                    affectedPaths.Add(src);
                    affectedPaths.Add(dst);
                }
            }
        }

        /// <summary>
        /// The checks of the planner once more for something that is read (copy, ZIP): between making and running the plan it can
        /// have been replaced by a link to a private or protected place.
        /// </summary>
        private string RecheckReadSource(string planned)
        {
            if (!_guard.TryCanonicalize(planned, mustExist: true, out string src, out uint tag, out bool isReparse, out string err))
                throw new UnauthorizedAccessException(err);
            if (isReparse && !Win32Native.IsAllowedWalkReparseTag(tag))
                throw new UnauthorizedAccessException(L.T("シンボリックリンク・ジャンクションはコピー元・ZIP 圧縮元として指定できません。"));
            if (LocalPathGuard.GetDepthBelowDriveRoot(src) < 1 || _guard.IsLevelBProtected(src, out _))
                throw new UnauthorizedAccessException(L.T("安全保護: ドライブ全体やシステム・機密フォルダはコピー元として指定できません。"));
            if (LocalOperationPlanner.IsPrivateSource(_guard, _index, src))
                throw new UnauthorizedAccessException(L.T("非公開対象 (privatePaths) 内のファイル・フォルダはコピー元として指定できません。"));
            return src;
        }

        /// <summary>A private file or folder inside a folder that is copied or zipped, also a second name (hard link) of a private file.</summary>
        private bool IsPrivateInside(string path) =>
            _guard.PrivatePaths.Count > 0 && (_guard.IsPrivatePath(path) || (File.Exists(path) && LocalOperationPlanner.IsPrivateSource(_guard, _index, path)));

        private void ExecuteCopyItem(
            LocalPlanItem item,
            LocalAuditEntry audit,
            StreamWriter stepWriter,
            HashSet<string> affectedPaths,
            ref long bytesDone,
            long totalBytes,
            int index,
            int totalItems,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            string src = item.Generated ? item.Source : RecheckReadSource(item.Source);   // generated: our own staged file
            if (!_guard.CheckWriteDestinationAllowed(item.Destination, out string dst, out string dstErr))
                throw new UnauthorizedAccessException(dstErr);
            if (File.Exists(dst) || Directory.Exists(dst))
                throw new IOException(L.F("コピー先に既に存在します（上書き禁止）: {0}", dst));

            EnsureParentDirectoryTracked(dst, audit.CreatedDirs);

            if (item.IsDirectory)
            {
                var copiedPairs = new List<CopiedFileRecord>();
                var createdDirs = new List<string>();
                var visitedSrcDirs = new List<string>();
                // A4: recorded before the first byte, so Undo can clean up after a forced stop during the copy.
                string token = NewPartialToken();
                WriteStepAudit(stepWriter, audit, new LocalAuditItem { Source = src, Destination = dst, IsDirectory = true, SizeBytes = item.SizeBytes, PartialToken = token, Phase = "intent" });
                try
                {
                    CopyDirectoryRecursive(src, dst, token, copiedPairs, createdDirs, visitedSrcDirs, failOnReparseOrError: false, ref bytesDone, totalBytes, index, totalItems, onProgress, ct, IsPrivateInside);
                }
                catch
                {
                    TryRollbackPartialDirectory(dst, copiedPairs.Select(x => x.DstFile).ToList(), createdDirs);
                    throw;
                }
                var step = new LocalAuditItem
                {
                    Source = src,
                    Destination = dst,
                    IsDirectory = true,
                    SizeBytes = item.SizeBytes,
                    CreatedFiles = copiedPairs.Select(p => p.DstFile).ToList(),
                    CreatedFileSizes = copiedPairs.Select(p => p.ExpectedSize).ToList(),
                    CreatedFileMtimesMs = copiedPairs.Select(p => p.DstMtimeMs).ToList(),
                    CreatedDirs = createdDirs,
                };
                audit.Items.Add(step);
                WriteStepAudit(stepWriter, audit, step);
                affectedPaths.Add(dst);
                foreach (var p in copiedPairs) affectedPaths.Add(p.DstFile);
            }
            else
            {
                var step = UnfinishedStep(src, dst);   // A4: recorded before the first byte
                WriteStepAudit(stepWriter, audit, step);
                CopyFileChunked(src, dst, step.PartialToken, null, ref bytesDone, totalBytes, index, totalItems, onProgress, ct);
                var fi = new FileInfo(dst);
                step.SizeBytes = fi.Length;
                step.DestModifiedUtcMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                step.PartialToken = null;
                step.Phase = null;
                audit.Items.Add(step);
                WriteStepAudit(stepWriter, audit, step);
                affectedPaths.Add(dst);
            }
        }

        private sealed class PendingRenameOp
        {
            public string OriginalSource;
            public string CurrentPath;
            public string TargetDest;
            public bool IsDirectory;
            public bool IsStaged;
            public LocalAuditItem AuditItem;
            public int Order;   // Undo: 0 = ran last
        }

        /// <summary>
        /// C3: Dependency-ordered batch rename.
        ///   - An item is ready when no other pending item still occupies its TargetDest AND no other pending
        ///     item is a strict descendant of its CurrentPath (children always rename before their parent).
        ///   - Only ONE item per cycle is staged to a temp name; write-ahead step records are persisted before
        ///     each move; if a cycle fails midway, any staged TempPath is rolled back to its OriginalSource.
        ///   - Case-only directory renames use Win32SafeOps.MovePathNoReplace (Directory.Move throws on net472!).
        /// </summary>
        private void ExecuteRename(
            List<LocalPlanItem> okItems,
            Dictionary<string, List<string>> lockedNow,
            LocalAuditEntry audit,
            StreamWriter stepWriter,
            LocalExecuteResult result,
            HashSet<string> affectedPaths,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            var pending = new List<PendingRenameOp>();
            foreach (var it in okItems)
            {
                if (!string.IsNullOrEmpty(it.Source) && lockedNow.TryGetValue(it.Source, out var lockers) && lockers.Count > 0)
                {
                    result.Failed++;
                    result.Errors.Add(L.F("{0}: 使用中のため名前変更できません ({1})", Path.GetFileName(it.Source), string.Join(", ", lockers)));
                    continue;
                }
                if (!_guard.CheckMoveSourceAllowed(it.Source, out string canonSrc, out string err))
                {
                    result.Failed++;
                    result.Errors.Add($"{Path.GetFileName(it.Source ?? "")}: {err}");
                    continue;
                }
                pending.Add(new PendingRenameOp
                {
                    OriginalSource = canonSrc,
                    CurrentPath = canonSrc,
                    TargetDest = it.Destination,
                    IsDirectory = it.IsDirectory,
                });
            }

            int done = 0;
            int total = pending.Count;

            while (pending.Count > 0)
            {
                if (ct.IsCancellationRequested)
                {
                    RollbackStagedRenames(pending, audit, stepWriter);
                    result.Cancelled = true;
                    break;
                }

                // Ready = no OTHER pending item currently occupies TargetDest (ignoring self case-only)
                //         AND no OTHER pending item is a strict descendant of CurrentPath
                PendingRenameOp ready = null;
                foreach (var cand in pending.OrderByDescending(p => p.CurrentPath.Length))
                {
                    bool destOccupiedByPending = pending.Any(other =>
                        !ReferenceEquals(other, cand) &&
                        string.Equals(other.CurrentPath, cand.TargetDest, StringComparison.OrdinalIgnoreCase));
                    if (destOccupiedByPending) continue;

                    bool hasPendingChild = cand.IsDirectory && pending.Any(other =>
                        !ReferenceEquals(other, cand) &&
                        !string.Equals(other.CurrentPath, cand.CurrentPath, StringComparison.OrdinalIgnoreCase) &&
                        LocalPathGuard.IsSameOrDescendant(cand.CurrentPath, other.CurrentPath));
                    if (hasPendingChild) continue;

                    ready = cand;
                    break;
                }

                if (ready != null)
                {
                    pending.Remove(ready);
                    ReportProgress(onProgress, "rename", done++, total, 0, 0, ready.OriginalSource);
                    try
                    {
                        if (ready.AuditItem == null)
                        {
                            ready.AuditItem = new LocalAuditItem
                            {
                                Source = ready.OriginalSource,
                                Destination = ready.TargetDest,
                                IsDirectory = ready.IsDirectory,
                                Phase = "intent",
                            };
                            audit.Items.Add(ready.AuditItem);
                        }
                        else
                        {
                            ready.AuditItem.Phase = "intent";
                        }
                        WriteStepAudit(stepWriter, audit, ready.AuditItem);

                        MoveSinglePathSafe(ready.CurrentPath, ready.TargetDest, ready.IsDirectory);

                        ready.AuditItem.TempPath = null;
                        ready.AuditItem.Phase = null;
                        WriteStepAudit(stepWriter, audit, ready.AuditItem);
                        affectedPaths.Add(ready.OriginalSource);
                        affectedPaths.Add(ready.TargetDest);
                        result.Succeeded++;
                    }
                    catch (Exception ex)
                    {
                        // If this item was staged at a temp path and original source is free, move it back!
                        if (ready.IsStaged && PathExistsAny(ready.CurrentPath, ready.IsDirectory) && !PathExistsAny(ready.OriginalSource, ready.IsDirectory))
                        {
                            try
                            {
                                MoveSinglePathSafe(ready.CurrentPath, ready.OriginalSource, ready.IsDirectory);
                                if (ready.AuditItem != null)
                                {
                                    ready.AuditItem.TempPath = null;
                                    ready.AuditItem.Phase = "reverted";
                                    WriteStepAudit(stepWriter, audit, ready.AuditItem);
                                }
                            }
                            catch { }
                        }
                        result.Failed++;
                        result.Errors.Add(FormatExecutionError(ready.OriginalSource, ready.TargetDest, ex));
                    }
                    continue;
                }

                // Cycle detected: stage ONLY ONE cycle member (no pending children, not yet staged) to a temp name!
                var cyclePick = pending
                    .Where(p => !p.IsStaged && (!p.IsDirectory || !pending.Any(o => !ReferenceEquals(o, p) && LocalPathGuard.IsSameOrDescendant(p.CurrentPath, o.CurrentPath))))
                    .OrderByDescending(p => p.CurrentPath.Length)
                    .FirstOrDefault();

                if (cyclePick == null)
                {
                    // Unresolvable deadlock (e.g., all remaining items failed/blocked)
                    RollbackStagedRenames(pending, audit, stepWriter);
                    foreach (var stuck in pending)
                    {
                        result.Failed++;
                        result.Errors.Add(L.F("{0}: 名前変更の循環競合を解消できませんでした。", Path.GetFileName(stuck.OriginalSource)));
                    }
                    break;
                }

                string parent = Path.GetDirectoryName(cyclePick.CurrentPath) ?? "";
                string ext = cyclePick.IsDirectory ? "" : Path.GetExtension(cyclePick.OriginalSource);
                string tmp = Path.Combine(parent, ".__lf_swap_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ext);
                try
                {
                    cyclePick.AuditItem = new LocalAuditItem
                    {
                        Source = cyclePick.OriginalSource,
                        Destination = cyclePick.TargetDest,
                        TempPath = tmp,
                        IsDirectory = cyclePick.IsDirectory,
                        Phase = "staged",
                    };
                    audit.Items.Add(cyclePick.AuditItem);
                    WriteStepAudit(stepWriter, audit, cyclePick.AuditItem);

                    MoveSinglePathSafe(cyclePick.CurrentPath, tmp, cyclePick.IsDirectory);
                    cyclePick.CurrentPath = tmp;
                    cyclePick.IsStaged = true;
                }
                catch (Exception ex)
                {
                    pending.Remove(cyclePick);
                    if (cyclePick.AuditItem != null)
                    {
                        cyclePick.AuditItem.TempPath = null;
                        cyclePick.AuditItem.Phase = "failed";
                        WriteStepAudit(stepWriter, audit, cyclePick.AuditItem);
                    }
                    result.Failed++;
                    result.Errors.Add(FormatExecutionError(cyclePick.OriginalSource, cyclePick.TargetDest, ex));
                }
            }

            // Safety net: if any staged item somehow survived, attempt recovery back to OriginalSource
            RollbackStagedRenames(pending, audit, stepWriter);
        }

        private void RollbackStagedRenames(List<PendingRenameOp> pending, LocalAuditEntry audit, StreamWriter stepWriter)
        {
            foreach (var p in pending.Where(x => x.IsStaged))
            {
                if (PathExistsAny(p.CurrentPath, p.IsDirectory) && !PathExistsAny(p.OriginalSource, p.IsDirectory))
                {
                    try
                    {
                        MoveSinglePathSafe(p.CurrentPath, p.OriginalSource, p.IsDirectory);
                        p.CurrentPath = p.OriginalSource;
                        p.IsStaged = false;
                        if (p.AuditItem != null)
                        {
                            p.AuditItem.TempPath = null;
                            p.AuditItem.Phase = "reverted";
                            WriteStepAudit(stepWriter, audit, p.AuditItem);
                        }
                    }
                    catch { }
                }
            }
        }

        private static bool PathExistsAny(string path, bool isDir) =>
            !string.IsNullOrEmpty(path) && (isDir ? Directory.Exists(path) : File.Exists(path));

        private static void MoveSinglePathSafe(string src, string dst, bool isDir)
        {
            bool isCaseOnly = string.Equals(src, dst, StringComparison.OrdinalIgnoreCase);
            if (isCaseOnly)
            {
                Win32SafeOps.MovePathNoReplace(src, dst);
                return;
            }
            if (isDir) Directory.Move(src, dst);
            else File.Move(src, dst);
        }

        private void ExecuteArchive(
            LocalPlan plan,
            List<LocalPlanItem> okItems,
            LocalAuditEntry audit,
            StreamWriter stepWriter,
            LocalExecuteResult result,
            HashSet<string> affectedPaths,
            ref long bytesDone,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            string zipDest = plan.DestinationRoot;
            if (!_guard.CheckWriteDestinationAllowed(zipDest, out _, out string zipDestErr))
            {
                result.Failed++;
                result.Errors.Add(zipDestErr);
                return;
            }
            if (File.Exists(zipDest))
            {
                result.Failed++;
                result.Errors.Add(L.F("同名の ZIP ファイルが既に存在します: {0}", zipDest));
                return;
            }

            // A4: written under a temporary name, renamed when complete.
            var step = new LocalAuditItem { Destination = zipDest, IsDirectory = false, PartialToken = NewPartialToken(), Phase = "intent" };
            WriteStepAudit(stepWriter, audit, step);
            string partial = PartialPath(zipDest, step.PartialToken);
            bool createdZip = false;
            var skippedCloud = new List<string>(); // H12
            var unreadable = new List<string>();
            try
            {
                using (var fs = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    createdZip = true;
                    using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
                    {
                        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < okItems.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var item = okItems[i];
                            ReportProgress(onProgress, "archive", i, okItems.Count, bytesDone, plan.TotalBytes, item.Source);
                            string src = RecheckReadSource(item.Source);

                            if (item.IsDirectory)
                            {
                                string baseName = Path.GetFileName(LocalPathGuard.TrimTrailing(item.Source));
                                AddDirectoryToZip(za, src, baseName, usedNames, ref bytesDone, plan.TotalBytes, i, okItems.Count, onProgress, ct, skippedCloud, unreadable, IsPrivateInside);
                            }
                            else
                            {
                                if (Win32Native.IsLiveCloudOnly(src))
                                    throw new IOException(L.T("クラウド専用ファイルは ZIP 圧縮できません（先にダウンロードしてください）。"));
                                string entryName = MakeUniqueZipEntryName(Path.GetFileName(item.Source), usedNames);
                                AddFileToZip(za, src, entryName, ref bytesDone, plan.TotalBytes, i, okItems.Count, onProgress, ct);
                            }
                            result.Succeeded++;
                        }
                    }
                }
                // H12: say so when cloud-only files inside a folder were left out, instead of a silent incomplete ZIP.
                if (skippedCloud.Count > 0)
                {
                    // F18: an incomplete ZIP is not a success: count the skipped files and mark the run as failed.
                    result.Skipped += skippedCloud.Count;
                    result.Failed++;
                }
                if (skippedCloud.Count > 0)
                    result.Errors.Add(L.F("クラウド専用ファイル {0} 件は ZIP に含まれていません（先に OneDrive からダウンロードしてください）。例: {1}", skippedCloud.Count, skippedCloud[0]));
                if (unreadable.Count > 0)
                {
                    result.Skipped += unreadable.Count;
                    result.Failed++;
                    result.Errors.Add(L.F("読み取れなかったフォルダ {0} 件の中身は ZIP に含まれていません。元のファイルは削除しないでください。例: {1}", unreadable.Count, unreadable[0]));
                }

                var fi = new FileInfo(partial);
                step.SizeBytes = fi.Length;
                step.DestModifiedUtcMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                WriteStepAudit(stepWriter, audit, step);   // size and time first: Undo then knows the ZIP is ours
                RenamePartial(partial, zipDest);
                step.PartialToken = null;
                step.Phase = null;
                audit.Items.Add(step);
                WriteStepAudit(stepWriter, audit, step);
                affectedPaths.Add(zipDest);
            }
            catch (OperationCanceledException)
            {
                if (createdZip) TryDeleteFile(partial);
                result.Cancelled = true;
            }
            catch (Exception ex)
            {
                if (createdZip) TryDeleteFile(partial);
                result.Failed++;
                result.Errors.Add(FormatExecutionError(zipDest, zipDest, ex));
            }
        }

        private void ExecuteExtract(
            LocalPlan plan,
            List<LocalPlanItem> okItems,
            LocalAuditEntry audit,
            StreamWriter stepWriter,
            LocalExecuteResult result,
            HashSet<string> affectedPaths,
            ref long bytesDone,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            if (okItems.Count == 0) return;
            var item = okItems[0];
            string zipPath = item.Source;
            string destDir = item.Destination;

            var createdFiles = new List<string>();
            var createdFileSizes = new List<long>();
            var createdFileMtimes = new List<long>();
            var createdDirs = new List<string>();
            bool destCreated = false;   // M1: a folder that already existed is never removed by rollback

            try
            {
                // M1: re-check the destination at execute time (the folder may have become a link / protected).
                if (!_guard.CheckWriteDestinationAllowed(destDir, out _, out string destErr))
                    throw new IOException(destErr);
                zipPath = RecheckReadSource(zipPath);
                if (!Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                    audit.CreatedDirs.Add(destDir);
                    createdDirs.Add(destDir);
                    destCreated = true;
                }
                string token = NewPartialToken();   // A4: recorded before the first file
                WriteStepAudit(stepWriter, audit, new LocalAuditItem { Source = zipPath, Destination = destDir, IsDirectory = true, PartialToken = token, Phase = "intent" });

                // Read Mark of the Web (Zone.Identifier ADS) from the source ZIP to propagate onto every extracted file (v10)
                byte[] motw = Win32SafeOps.ReadZoneIdentifier(zipPath);

                // Inspect central directory using ZIP64 + 0x7075 / UTF-8 / CP932 decoding, re-checking encryption & symlinks!
                var metaList = ZipEncodingHelper.InspectZipEntries(zipPath);
                foreach (var m in metaList)
                {
                    if (m.IsEncrypted)
                        throw new IOException(L.T("パスワード付き（暗号化）ZIP は展開できません。"));
                    // M1: __MACOSX junk is skipped below, exactly as the planner does: don't refuse it here.
                    if (m.IsSymlink && !LocalOperationPlanner.IsMacOsJunkEntry(m.DecodedName))
                        throw new IOException(L.F("シンボリックリンクを含む ZIP は展開できません: {0}", m.DecodedName));
                }

                long cumulativeWritten = 0;
                var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var checkedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
                {
                    int totalEntries = za.Entries.Count;
                    if (metaList.Count != totalEntries)   // names, encryption and links are checked by position
                        throw new IOException(L.F("ZIP ファイルを読み取れませんでした（破損または未対応形式）: {0}", Path.GetFileName(zipPath)));
                    int fileEntries = metaList.Count(m => !m.IsDirectory && !LocalOperationPlanner.IsMacOsJunkEntry(m.DecodedName));
                    if (fileEntries > _config.MaxFilesPerOp && !plan.AllowLargeExtract)   // the ZIP was replaced after the plan
                        throw new IOException(L.F("対象が {0:N0} 件あり、1 回の上限 ({1:N0} 件) を超えています。条件を絞り込むか、年度・種類ごとに分割して実行してください。", fileEntries, _config.MaxFilesPerOp));
                    for (int i = 0; i < totalEntries; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = za.Entries[i];
                        ZipEntryMeta meta = i < metaList.Count ? metaList[i] : null;
                        string decodedName = (meta != null && !string.IsNullOrEmpty(meta.DecodedName))
                            ? meta.DecodedName
                            : entry.FullName;

                        if (LocalOperationPlanner.IsMacOsJunkEntry(decodedName)) continue;

                        if (!LocalOperationPlanner.ValidateSafeZipEntryName(decodedName, destDir, out string targetPath, out string vErr))
                            throw new IOException(L.F("安全でない ZIP エントリのため中止しました: {0} ({1})", decodedName, vErr));

                        bool isDir = decodedName.EndsWith("/") || decodedName.EndsWith("\\");
                        if (!_guard.CheckWriteInside(targetPath, isDir, checkedDirs, out string placeErr))
                            throw new IOException(L.F("安全でない ZIP エントリのため中止しました: {0} ({1})", decodedName, placeErr));
                        if (isDir)
                        {
                            if (!Directory.Exists(targetPath))
                            {
                                Directory.CreateDirectory(targetPath);
                                createdDirs.Add(targetPath);
                            }
                            continue;
                        }

                        if (!seenTargets.Add(targetPath))
                            throw new IOException(L.F("大文字・小文字のみ異なる重複エントリが含まれています: {0}", decodedName));
                        if (File.Exists(targetPath))
                            throw new IOException(L.F("展開先に同名ファイルが既に存在します（上書き禁止）: {0}", targetPath));

                        EnsureParentDirectoryTracked(targetPath, createdDirs);
                        ReportProgress(onProgress, "extract", i, totalEntries, bytesDone, plan.TotalBytes, decodedName);

                        long declaredEntryMax = Math.Max(entry.Length, meta?.UncompressedLength ?? 0);
                        long entryWritten = 0;
                        byte[] buf = new byte[CopyBufferBytes];
                        string partial = PartialPath(targetPath, token);
                        using (var inStream = entry.Open())
                        using (var outStream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            // Add to createdFiles IMMEDIATELY after CreateNew succeeds so rollback always cleans up partials!
                            createdFiles.Add(partial);
                            int read;
                            while ((read = inStream.Read(buf, 0, buf.Length)) > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                entryWritten += read;
                                cumulativeWritten += read;
                                // Per-entry declared-size cap + cumulative streaming Zip-Bomb protection!
                                if (declaredEntryMax >= 0 && entryWritten > declaredEntryMax)
                                    throw new IOException(L.F("Zip-Bomb 保護: エントリ '{0}' の実展開サイズがヘッダ宣言サイズ ({1:N0} B) を超えました。", decodedName, declaredEntryMax));
                                if (cumulativeWritten > _config.MaxBytesPerOp)
                                    throw new IOException(L.F("Zip-Bomb 保護: 実展開サイズが安全上限 ({0} GB) を超えました。", _config.MaxBytesPerOp / (1024L * 1024 * 1024)));
                                outStream.Write(buf, 0, read);
                                bytesDone += read;
                            }
                        }

                        // Propagate Mark of the Web (Zone.Identifier) onto extracted file
                        if (motw != null)
                            Win32SafeOps.WriteZoneIdentifier(partial, motw);
                        RenamePartial(partial, targetPath);
                        createdFiles[createdFiles.Count - 1] = targetPath;

                        var fi = new FileInfo(targetPath);
                        createdFileSizes.Add(fi.Length);
                        createdFileMtimes.Add(new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds());
                        affectedPaths.Add(targetPath);
                    }
                }

                var step = new LocalAuditItem
                {
                    Source = zipPath,
                    Destination = destDir,
                    IsDirectory = true,
                    SizeBytes = cumulativeWritten,
                    CreatedFiles = createdFiles,
                    CreatedFileSizes = createdFileSizes,
                    CreatedFileMtimesMs = createdFileMtimes,
                    CreatedDirs = createdDirs,
                };
                audit.Items.Add(step);
                WriteStepAudit(stepWriter, audit, step);
                affectedPaths.Add(destDir);
                result.Succeeded = 1;
            }
            catch (OperationCanceledException)
            {
                TryRollbackPartialDirectory(destCreated ? destDir : null, createdFiles, createdDirs);
                result.Cancelled = true;
            }
            catch (Exception ex)
            {
                TryRollbackPartialDirectory(destCreated ? destDir : null, createdFiles, createdDirs);
                result.Failed++;
                result.Errors.Add(FormatExecutionError(zipPath, destDir, ex));
            }
        }

        // ---- LIFO Recycle-Bin Undo

        private static readonly object s_undoGate = new object();

        public LocalUndoResult UndoOperation(
            string opId,
            bool confirmPermanentCopyUndo = false,
            Action<LocalOperationProgress> onProgress = null,
            CancellationToken ct = default)
        {
            // M2: two Undos at once (chat + history window) could work on the same files.
            if (!Monitor.TryEnter(s_undoGate))
                return new LocalUndoResult { OpId = opId, Summary = L.T("別の「元に戻す」を実行中です。終わってからもう一度お試しください。") };
            try { return UndoOperationCore(opId, confirmPermanentCopyUndo, onProgress, ct); }
            finally { Monitor.Exit(s_undoGate); }
        }

        private LocalUndoResult UndoOperationCore(
            string opId,
            bool confirmPermanentCopyUndo,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            var res = new LocalUndoResult { OpId = opId };
            var entries = LoadLatestAuditStates();
            // H8: Allow undo of in_progress entries left behind after a crash!
            var target = string.IsNullOrWhiteSpace(opId)
                ? entries.LastOrDefault(e => !e.Undone && e.OperationType != "recycle" && (e.State == "completed" || e.State == "cancelled" || e.State == "in_progress"
                    || (e.State == "partially_undone" && NotUndonePaths(e).Count > 0)))
                : entries.FirstOrDefault(e => string.Equals(e.OpId, opId, StringComparison.Ordinal));

            if (target == null)
            {
                res.Summary = L.T("元に戻せる操作履歴が見つかりません。");
                return res;
            }
            res.OpId = target.OpId;
            if (target.Undone)
            {
                res.Summary = L.F("操作 {0} は既に元に戻されています。", target.OpId);
                return res;
            }

            // Enforce LIFO newest-first order across overlapping paths (v10 #9)!
            // Newer recycle entries cannot be undone via MCP, so never let them permanently block older Undos.
            int targetIdx = entries.IndexOf(target);
            var targetPaths = CollectAllPaths(target);
            for (int j = entries.Count - 1; j > targetIdx; j--)
            {
                var newer = entries[j];
                if (newer.Undone || newer.State == "undone" || newer.OperationType == "recycle") continue;
                var newerPaths = newer.State == "partially_undone" ? NotUndonePaths(newer) : CollectAllPaths(newer);
                if (HasPathOverlap(targetPaths, newerPaths))
                {
                    res.Summary = L.F("より新しい操作 ({0} / {1}) が同じパスを参照しているため、先に {2} を元に戻してください（LIFO 順）。", newer.OpId, newer.OperationType, newer.OpId);
                    res.Errors.Add(res.Summary);
                    return res;
                }
            }

            if (target.OperationType == "recycle")
            {
                res.Summary = L.T("ごみ箱へ移動したファイルは Windows の「ごみ箱」を開いて右クリック →「元に戻す」から復元してください。");
                return res;
            }

            var affectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                switch (target.OperationType)
                {
                    case "move":
                    case "rename":
                        UndoMoveOrRename(target, confirmPermanentCopyUndo, res, affectedPaths, onProgress, ct);
                        break;

                    case "copy":
                    case "archive":
                    case "extract":
                    case "pipeline_report":
                        UndoCreatedFiles(target, confirmPermanentCopyUndo, res, affectedPaths, onProgress, ct);
                        break;

                    case "create_folder":
                        // M2: after a crash the entry is rebuilt from step records, which carry each folder as
                        // Destination but not the entry-level CreatedDirs list: use both.
                        UndoCreatedFoldersOnly((target.CreatedDirs ?? new List<string>())
                            .Concat((target.Items ?? new List<LocalAuditItem>()).Where(x => x.IsDirectory && !string.IsNullOrEmpty(x.Destination) && x.Phase != "intent").Select(x => x.Destination))
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToList(), res, affectedPaths);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                res.Cancelled = true;
            }

            // Clean up any auto-created group directories that are now empty
            bool finished = !res.Cancelled && !res.NeedsPermanentCopyConfirm;
            if (finished) RemoveEmptyDirsReverse(target.CreatedDirs, affectedPaths);
            if (finished && res.Failed == 0)
            {
                target.Undone = true;
                target.State = "undone";
                AppendAuditRecord(target);
            }
            else if (res.Reversed > 0)
            {
                // M2: a partly undone operation must not block older Undos forever (LIFO check skips it);
                // it can still be retried itself. B4: also after Stop, so the log says which items are back.
                target.State = "partially_undone";
                AppendAuditRecord(target);
            }

            SyncIndexesAfterAudit(target, isUndo: true, affectedPaths);

            res.Ok = !res.Cancelled && !res.NeedsPermanentCopyConfirm && res.Failed == 0;
            if (string.IsNullOrEmpty(res.Summary))
            {
                res.Summary = res.NeedsPermanentCopyConfirm
                    ? L.T("コピーしたファイルがごみ箱の上限サイズを超えています。原本と内容一致を確認済みのため、confirm_permanent_copy_undo: true を指定してコピーのみ完全削除できます。")
                    : L.F("元に戻しました（復元/取消: {0} 件", res.Reversed) +
                      (res.SkippedEdited > 0 ? L.F(" / 編集済みのため保持: {0} 件", res.SkippedEdited) : "") +
                      (res.Failed > 0 ? L.F(" / 失敗: {0} 件", res.Failed) : "") + (L.English ? ")." : "）。");   // L1
            }
            return res;
        }

        private void UndoMoveOrRename(LocalAuditEntry entry, bool confirmPermanentCopyUndo, LocalUndoResult res, HashSet<string> affected, Action<LocalOperationProgress> onProgress, CancellationToken ct)
        {
            var items = (entry.Items ?? new List<LocalAuditItem>()).AsEnumerable().Reverse().ToList();
            var pendingUndo = new List<PendingRenameOp>();

            // Phase 0 (C3 & H8 crash recovery):
            //  - Recover any left-behind TempPath back to Source!
            //  - For cross-drive moves with SourceRetained == true (source still intact), recycle only the verified destination copy!
            foreach (var it in items)
            {
                if (ct.IsCancellationRequested) { res.Cancelled = true; return; }
                if (it.Phase == "reverted" || it.Phase == "failed") continue;

                // a generated file (batch CSV) of a move plan is recycled if unchanged, never "moved back".
                if (it.Generated)
                {
                    RemovePartial(it, res, affected);
                    if ((it.Phase != "intent" || it.DestModifiedUtcMs > 0) && File.Exists(it.Destination)
                        && !RecycleCreatedFileOrFallback(it.Destination, null, it.SizeBytes, it.DestModifiedUtcMs, confirmPermanentCopyUndo, res, affected))
                        return;
                    continue;
                }

                if (!string.IsNullOrEmpty(it.TempPath) && PathExistsAny(it.TempPath, it.IsDirectory))
                {
                    if (PathExistsAny(it.Source, it.IsDirectory))
                    {
                        // H8: a crashed swap (A -> tmp, B -> A, crash): A is held by B until B's own undo frees it.
                        // Let the dependency graph below order "tmp -> A" after "A -> B".
                        pendingUndo.Add(new PendingRenameOp
                        {
                            OriginalSource = it.TempPath,
                            CurrentPath = it.TempPath,
                            TargetDest = it.Source,
                            IsDirectory = it.IsDirectory,
                            AuditItem = it,
                        });
                        continue;
                    }
                    try
                    {
                        if (PathExistsAny(it.Source, it.IsDirectory))
                            throw new IOException(L.F("元の場所に既にファイルが存在するため一時ファイルから戻せません: {0}", it.Source));
                        MoveSinglePathSafe(it.TempPath, it.Source, it.IsDirectory);
                        affected.Add(it.TempPath);
                        affected.Add(it.Source);
                        it.TempPath = null;
                        it.Phase = "reverted";
                        res.Reversed++;
                    }
                    catch (Exception ex)
                    {
                        res.Failed++;
                        res.Errors.Add(FormatExecutionError(it.TempPath, it.Source, ex));
                    }
                    continue;
                }

                if (it.SourceRetained)
                {
                    // Cross-drive move crashed/stopped before source was deleted: keep intact source & recycle verified copy!
                    if (it.IsDirectory && it.PartialToken != null)
                    {
                        try
                        {
                            if (!UndoUnfinishedFolder(it, confirmPermanentCopyUndo, res, affected)) return;   // stopped during the copy: the source is complete
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            res.Failed++;
                            res.Errors.Add(FormatExecutionError(it.Source, it.Destination, ex));
                        }
                        continue;
                    }
                    RemovePartial(it, res, affected);
                    if (it.CreatedFiles != null && it.CreatedFiles.Count > 0)
                    {
                        for (int ci = it.CreatedFiles.Count - 1; ci >= 0; ci--)
                        {
                            string cf = it.CreatedFiles[ci];
                            if (!File.Exists(cf)) continue;
                            long expSz = (it.CreatedFileSizes != null && ci < it.CreatedFileSizes.Count) ? it.CreatedFileSizes[ci] : -1;
                            long expMt = (it.CreatedFileMtimesMs != null && ci < it.CreatedFileMtimesMs.Count) ? it.CreatedFileMtimesMs[ci] : -1;
                            // C1: the source delete may have run partway. Restore any source file that is already gone before recycling the copy.
                            if (it.IsDirectory && !RestoreMissingSourceFile(it.Source, it.Destination, cf, res))
                                return;
                            if (!RecycleCreatedFileOrFallback(cf, null, expSz, expMt, confirmPermanentCopyUndo, res, affected))
                                return;
                        }
                        RemoveEmptyDirsReverse(it.CreatedDirs, affected);
                    }
                    else if (!it.IsDirectory && File.Exists(it.Destination))
                    {
                        // F13: a crash between deleting the source and recording it leaves SourceRetained = true with no
                        // source: put the copy back (verified) before recycling it, or the only copy would be lost.
                        if (!File.Exists(it.Source) && !RestoreSingleSource(it.Destination, it.Source, res))
                            return;
                        if (!RecycleCreatedFileOrFallback(it.Destination, it.Source, it.SizeBytes, it.DestModifiedUtcMs, confirmPermanentCopyUndo, res, affected))
                            return;
                    }
                    continue;
                }

                // Skip intent-only steps that never actually moved (dest absent while source is still at Source)
                if (it.Phase == "intent" && !PathExistsAny(it.Destination, it.IsDirectory) && PathExistsAny(it.Source, it.IsDirectory))
                    continue;

                pendingUndo.Add(new PendingRenameOp
                {
                    OriginalSource = it.Destination,
                    CurrentPath = it.Destination,
                    TargetDest = it.Source,
                    IsDirectory = it.IsDirectory,
                    AuditItem = it,
                });
            }

            // Dependency-graph reverse execution (handles rename chains, swaps, parent+child, and cross-drive verified undo!)
            int done = 0;
            int total = pendingUndo.Count;
            for (int k = 0; k < total; k++) pendingUndo[k].Order = k;

            // A folder and what is in it go back in the reverse order: the path of a child was written down before its folder got
            // a new name, so the folder has to have its old name again. Whether such a path exists says nothing: after a swap of
            // two folders it is a file of the other one.
            bool Touches(PendingRenameOp dir, PendingRenameOp op)
            {
                bool Below(string folder, string p) => !string.IsNullOrEmpty(folder) && !string.IsNullOrEmpty(p)
                    && !string.Equals(folder, p, StringComparison.OrdinalIgnoreCase) && LocalPathGuard.IsSameOrDescendant(folder, p);
                return dir.IsDirectory && (Below(dir.AuditItem.Source, op.AuditItem.Source) || Below(dir.AuditItem.Source, op.AuditItem.Destination)
                    || Below(dir.AuditItem.Destination, op.AuditItem.Source) || Below(dir.AuditItem.Destination, op.AuditItem.Destination));
            }
            var folders = pendingUndo.Where(p => p.IsDirectory).ToList();
            bool WaitsForLater(PendingRenameOp cand) => folders.Count > 0
                && (cand.IsDirectory ? pendingUndo : folders).Any(o => o.Order < cand.Order && (Touches(o, cand) || Touches(cand, o)));

            var stay = new List<PendingRenameOp>();   // folders that could not go back
            PendingRenameOp last = null;
            while (pendingUndo.Count > 0)
            {
                if (last != null && last.IsDirectory && last.AuditItem.Phase != "reverted") stay.Add(last);
                last = null;
                if (ct.IsCancellationRequested) { PutStagedAway(entry, pendingUndo, res, affected); res.Cancelled = true; break; }

                PendingRenameOp ready = null;
                foreach (var cand in pendingUndo.OrderByDescending(p => p.CurrentPath.Length))
                {
                    bool destOccupiedByPending = pendingUndo.Any(other =>
                        !ReferenceEquals(other, cand) &&
                        string.Equals(other.CurrentPath, cand.TargetDest, StringComparison.OrdinalIgnoreCase));
                    if (destOccupiedByPending || WaitsForLater(cand)) continue;

                    ready = cand;
                    break;
                }

                if (ready != null)
                {
                    pendingUndo.Remove(ready);
                    folders.Remove(ready);
                    last = ready;
                    ReportProgress(onProgress, "undo", done++, total, 0, 0, ready.CurrentPath);
                    try
                    {
                        // Its path means another place as long as the folder has not gone back.
                        if (stay.FirstOrDefault(d => Touches(d, ready)) is PendingRenameOp blocking)
                        {
                            res.Failed++;
                            res.Errors.Add(L.F("フォルダ {0} を戻せなかったため、中の項目も戻していません: {1}", blocking.OriginalSource, ready.CurrentPath));
                            continue;
                        }
                        if (!PathExistsAny(ready.CurrentPath, ready.IsDirectory) && IsAlreadyBack(ready))
                        {
                            // B4: an earlier Undo that was stopped or partly failed already moved this one back.
                            ready.AuditItem.Phase = "reverted";
                            ready.AuditItem.TempPath = null;
                            affected.Add(ready.OriginalSource);
                            affected.Add(ready.TargetDest);
                            continue;
                        }
                        if (!PathExistsAny(ready.CurrentPath, ready.IsDirectory))
                        {
                            res.Failed++;
                            res.Errors.Add(L.F("元に戻す対象が見つかりません（別の操作で移動・名前変更された可能性があります）: {0}", ready.CurrentPath));
                            continue;
                        }
                        bool isCaseOnly = string.Equals(ready.CurrentPath, ready.TargetDest, StringComparison.OrdinalIgnoreCase);
                        // A folder moved to another drive can leave its emptied self behind (open in Explorer): nothing is in the way.
                        if (!isCaseOnly && ready.IsDirectory && Directory.Exists(ready.TargetDest)
                            && (File.GetAttributes(ready.TargetDest) & FileAttributes.ReparsePoint) == 0 && !HoldsAnyFile(ready.TargetDest))
                            RemoveEmptyTree(ready.TargetDest);
                        if (!isCaseOnly && (File.Exists(ready.TargetDest) || Directory.Exists(ready.TargetDest)))
                        {
                            res.Failed++;
                            res.Errors.Add(L.F("元の場所に別のファイル・フォルダが存在するため戻せません: {0}", ready.TargetDest));
                            continue;
                        }

                        string srcParent = Path.GetDirectoryName(ready.TargetDest);
                        if (!string.IsNullOrEmpty(srcParent) && !Directory.Exists(srcParent))
                            Directory.CreateDirectory(srcParent);

                        if (ready.IsDirectory)
                        {
                            if (!TestForceCrossDrive && LocalPathGuard.IsSameVolume(ready.CurrentPath, ready.TargetDest))
                            {
                                MoveSinglePathSafe(ready.CurrentPath, ready.TargetDest, isDir: true);
                            }
                            else
                            {
                                // C1: Cross-drive folder Undo uses the EXACT same verified copy + verified delete (never DeleteDirectoryTreeSafe!)
                                var crossCheck = LocalOperationPlanner.InspectDirectoryForCrossDriveMove(ready.CurrentPath);
                                if (crossCheck.HasNonAllowedReparse || crossCheck.HasUnreadableDir)
                                    throw new IOException(L.F("安全保護 (C1): ジャンクション・シンボリックリンクまたは読み取り不能フォルダ ({0}) が含まれるため別ドライブ Undo を中止しました。", crossCheck.SampleProblemPath));

                                long dummy = 0;
                                var copiedPairs = new List<CopiedFileRecord>();
                                var createdDirs = new List<string>();
                                var visitedSrcDirs = new List<string>();
                                try
                                {
                                    CopyDirectoryRecursive(ready.CurrentPath, ready.TargetDest, NewPartialToken(), copiedPairs, createdDirs, visitedSrcDirs, failOnReparseOrError: true, ref dummy, 0, 0, 1, null, ct, p => _guard.IsPrivatePath(p));
                                }
                                catch
                                {
                                    TryRollbackPartialDirectory(ready.TargetDest, copiedPairs.Select(x => x.DstFile).ToList(), createdDirs);
                                    throw;
                                }
                                if (!DeleteCopiedSourceFilesVerified(copiedPairs, visitedSrcDirs, out string delNote))
                                    throw new IOException(L.F("元の場所への復元コピーは完了しましたが一部移動先を保持しました（{0}）。", delNote));
                            }
                        }
                        else
                        {
                            if (!TestForceCrossDrive && LocalPathGuard.IsSameVolume(ready.CurrentPath, ready.TargetDest))
                            {
                                MoveSinglePathSafe(ready.CurrentPath, ready.TargetDest, isDir: false);
                            }
                            else
                            {
                                var fiCur = new FileInfo(ready.CurrentPath);
                                long expectedLen = fiCur.Length;
                                DateTime cUtc = fiCur.CreationTimeUtc;
                                DateTime mUtc = fiCur.LastWriteTimeUtc;
                                long expectedMtimeMs = new DateTimeOffset(mUtc).ToUnixTimeMilliseconds();
                                CopyBack(ready.CurrentPath, ready.TargetDest, cUtc, ct);
                                var fiBack = new FileInfo(ready.TargetDest);
                                var fiCurAfter = new FileInfo(ready.CurrentPath);
                                long afterMtimeMs = new DateTimeOffset(fiCurAfter.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                                if (!fiBack.Exists || fiBack.Length != expectedLen ||
                                    fiCurAfter.Length != expectedLen || Math.Abs(afterMtimeMs - expectedMtimeMs) > 2000)
                                    throw new IOException(L.F("Undo コピー検証に失敗したため元ファイルを保持しました: {0}", ready.CurrentPath));
                                if ((fiCurAfter.Attributes & FileAttributes.ReadOnly) != 0)
                                    fiCurAfter.Attributes &= ~FileAttributes.ReadOnly;
                                File.Delete(ready.CurrentPath);
                            }
                        }

                        affected.Add(ready.OriginalSource);
                        affected.Add(ready.TargetDest);
                        ready.AuditItem.Phase = "reverted";
                        ready.AuditItem.TempPath = null;
                        res.Reversed++;
                    }
                    catch (Exception ex)
                    {
                        if (ready.IsStaged && PathExistsAny(ready.CurrentPath, ready.IsDirectory) && !PathExistsAny(ready.OriginalSource, ready.IsDirectory))
                        {
                            try { MoveSinglePathSafe(ready.CurrentPath, ready.OriginalSource, ready.IsDirectory); ready.AuditItem.TempPath = null; WriteUndoStep(entry, ready.AuditItem); } catch { }
                        }
                        res.Failed++;
                        res.Errors.Add(FormatExecutionError(ready.OriginalSource, ready.TargetDest, ex));
                    }
                    continue;
                }

                // Cycle in reverse rename: stage ONLY ONE item to temp
                var cyclePick = pendingUndo
                    .Where(p => !p.IsStaged && !WaitsForLater(p) && PathExistsAny(p.CurrentPath, p.IsDirectory))
                    .OrderByDescending(p => p.CurrentPath.Length)
                    .FirstOrDefault();
                if (cyclePick == null)
                {
                    PutStagedAway(entry, pendingUndo, res, affected);
                    foreach (var stuck in pendingUndo)
                    {
                        res.Failed++;
                        res.Errors.Add(L.F("元に戻す処理で循環競合を解消できませんでした: {0}", stuck.OriginalSource));
                    }
                    break;
                }

                string parent = Path.GetDirectoryName(cyclePick.CurrentPath) ?? "";
                string ext = cyclePick.IsDirectory ? "" : Path.GetExtension(cyclePick.OriginalSource);
                string tmp = Path.Combine(parent, ".__lf_undo_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ext);
                try
                {
                    // Written down first: after a crash the next Undo finds the file under this name.
                    cyclePick.AuditItem.TempPath = tmp;
                    WriteUndoStep(entry, cyclePick.AuditItem);
                    MoveSinglePathSafe(cyclePick.CurrentPath, tmp, cyclePick.IsDirectory);
                    cyclePick.CurrentPath = tmp;
                    cyclePick.IsStaged = true;
                }
                catch (Exception ex)
                {
                    cyclePick.AuditItem.TempPath = null;
                    last = cyclePick;
                    pendingUndo.Remove(cyclePick);
                    folders.Remove(cyclePick);
                    res.Failed++;
                    res.Errors.Add(FormatExecutionError(cyclePick.OriginalSource, cyclePick.TargetDest, ex));
                }
            }
        }

        private void WriteUndoStep(LocalAuditEntry entry, LocalAuditItem item)
        {
            string line = JsonSerializer.Serialize(new LocalAuditEntry { OpId = entry.OpId, TimestampUtc = entry.TimestampUtc, OperationType = entry.OperationType, State = entry.State, RecordKind = "step", Step = item }, JsonOpts);
            lock (_auditLock) AppendAuditLineShared(line);
        }

        /// <summary>The Undo stops here: nothing may stay under its temporary name. Back to the old name when that is free, else to
        /// the new one; when both are taken the name is in the log and the next Undo goes on from there.</summary>
        private void PutStagedAway(LocalAuditEntry entry, List<PendingRenameOp> pending, LocalUndoResult res, HashSet<string> affected)
        {
            foreach (var p in pending.Where(x => x.IsStaged && PathExistsAny(x.CurrentPath, x.IsDirectory)).ToList())
            {
                bool back = !File.Exists(p.TargetDest) && !Directory.Exists(p.TargetDest);
                string to = back ? p.TargetDest : p.OriginalSource;
                if (!back && (File.Exists(to) || Directory.Exists(to))) continue;
                try
                {
                    MoveSinglePathSafe(p.CurrentPath, to, p.IsDirectory);
                    p.AuditItem.TempPath = null;
                    affected.Add(p.OriginalSource);
                    affected.Add(p.TargetDest);
                    if (back) { p.AuditItem.Phase = "reverted"; res.Reversed++; pending.Remove(p); }
                    WriteUndoStep(entry, p.AuditItem);
                }
                catch (Exception ex) { res.Errors.Add(FormatExecutionError(p.CurrentPath, to, ex)); }
            }
        }

        private void UndoCreatedFiles(LocalAuditEntry entry, bool confirmPermanentCopyUndo, LocalUndoResult res, HashSet<string> affected, Action<LocalOperationProgress> onProgress, CancellationToken ct)
        {
            var items = (entry.Items ?? new List<LocalAuditItem>()).AsEnumerable().Reverse().ToList();
            for (int i = 0; i < items.Count; i++)
            {
                if (ct.IsCancellationRequested) { res.Cancelled = true; break; }
                var it = items[i];
                ReportProgress(onProgress, "undo", i, items.Count, 0, 0, it.Destination);

                if (it.PartialToken != null && it.IsDirectory)
                {
                    bool goOn = true;
                    try
                    {
                        goOn = entry.OperationType == "extract"
                            ? UndoUnfinishedExtract(entry, it, res, affected)
                            : UndoUnfinishedFolder(it, confirmPermanentCopyUndo, res, affected);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))   // a damaged ZIP, a folder that cannot be read
                    {
                        res.Failed++;
                        res.Errors.Add(FormatExecutionError(it.Source, it.Destination, ex));
                    }
                    if (!goOn) return;
                    continue;
                }
                RemovePartial(it, res, affected);
                if (it.Phase == "intent" && it.DestModifiedUtcMs == 0) continue;   // never finished: a file with that name is not ours

                // M2: an empty folder copy / empty ZIP has no CreatedFiles but did create folders: undo those too.
                if ((it.CreatedFiles != null && it.CreatedFiles.Count > 0) || (it.CreatedDirs != null && it.CreatedDirs.Count > 0))
                {
                    for (int ci = (it.CreatedFiles?.Count ?? 0) - 1; ci >= 0; ci--)
                    {
                        string cf = it.CreatedFiles[ci];
                        if (!File.Exists(cf)) continue;
                        long expSz = (it.CreatedFileSizes != null && ci < it.CreatedFileSizes.Count) ? it.CreatedFileSizes[ci] : -1;
                        long expMt = (it.CreatedFileMtimesMs != null && ci < it.CreatedFileMtimesMs.Count) ? it.CreatedFileMtimesMs[ci] : -1;
                        // M2: for a folder copy, the original of each file lives at the same relative path under Source,
                        // so confirm_permanent_copy_undo can verify it (it was null and always refused).
                        string orig = null;
                        if (it.IsDirectory && !string.IsNullOrEmpty(it.Source) && Directory.Exists(it.Source))
                        {
                            string rel = GetRelativeUnder(it.Destination, cf);
                            if (rel != null) orig = Path.Combine(it.Source, rel);
                        }
                        if (!RecycleCreatedFileOrFallback(cf, orig, expSz, expMt, confirmPermanentCopyUndo, res, affected))
                            return; // Stop on NeedsPermanentCopyConfirm OR PermanentDeleteDetected!
                    }
                    RemoveEmptyDirsReverse(it.CreatedDirs, affected);
                    continue;
                }

                if (!it.IsDirectory && File.Exists(it.Destination))
                {
                    if (!RecycleCreatedFileOrFallback(it.Destination, it.Source, it.SizeBytes, it.DestModifiedUtcMs, confirmPermanentCopyUndo, res, affected))
                        return;
                }
            }
        }

        /// <summary>Returns false when Undo MUST abort remaining items (NeedsPermanentCopyConfirm or PermanentDeleteDetected).</summary>
        private bool RecycleCreatedFileOrFallback(
            string createdPath,
            string originalSource,
            long expectedSize,
            long expectedMtimeMs,
            bool confirmPermanentCopyUndo,
            LocalUndoResult res,
            HashSet<string> affected)
        {
            try
            {
                var fi = new FileInfo(createdPath);
                long actualMtimeMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();

                // Protect user edits: NEVER remove a copy / extracted file the user has edited since creation!
                if (expectedSize >= 0 && expectedMtimeMs > 0 &&
                    (fi.Length != expectedSize || Math.Abs(actualMtimeMs - expectedMtimeMs) > 2000))
                {
                    res.SkippedEdited++;
                    return true;
                }

                // Clear ReadOnly attribute before recycling
                if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
                    fi.Attributes &= ~FileAttributes.ReadOnly;

                var pre = Win32SafeOps.CheckRecycleBinAvailable(createdPath, fi.Length);
                if (!pre.Allowed)
                {
                    // Huge copy exceeding Recycle Bin MaxCapacity (v10 #20): offer confirmed permanent delete ONLY if verified against original!
                    if (pre.MaxCapacityBytes > 0 && fi.Length > pre.MaxCapacityBytes && !string.IsNullOrEmpty(originalSource) && File.Exists(originalSource))
                    {
                        if (!confirmPermanentCopyUndo)
                        {
                            res.NeedsPermanentCopyConfirm = true;
                            return false;
                        }
                        if (VerifyIdenticalHash(createdPath, originalSource))
                        {
                            File.Delete(createdPath);
                            affected.Add(createdPath);
                            res.Reversed++;
                            return true;
                        }
                        res.SkippedEdited++;
                        return true;
                    }
                    res.Failed++;
                    res.Errors.Add(pre.BlockReason);
                    return true;
                }

                var rb = Win32SafeOps.SendToRecycleBinVerified(createdPath);
                if (rb.PermanentDeleteDetected)
                {
                    res.Failed++;
                    res.Errors.Add(rb.Error ?? L.F("ごみ箱に入らず完全削除を検出したため残りの元に戻す処理を中止しました: {0}", createdPath));
                    res.Cancelled = true;
                    return false; // Immediately abort remaining items!
                }
                if (!rb.Recycled)
                {
                    res.Failed++;
                    res.Errors.Add(rb.Error ?? L.F("ごみ箱への移動に失敗しました: {0}", createdPath));
                    return true;
                }
                affected.Add(createdPath);
                res.Reversed++;
                return true;
            }
            catch (Exception ex)
            {
                res.Failed++;
                res.Errors.Add(FormatExecutionError(createdPath, null, ex));
                return true;
            }
        }

        private static void UndoCreatedFoldersOnly(List<string> dirs, LocalUndoResult res, HashSet<string> affected)
        {
            foreach (string d in (dirs ?? new List<string>()).OrderByDescending(x => x.Length))
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    if (Directory.EnumerateFileSystemEntries(d).Any())
                    {
                        res.SkippedEdited++;
                        continue;
                    }
                    Directory.Delete(d, recursive: false);
                    affected.Add(d);
                    res.Reversed++;
                }
                catch (Exception ex)
                {
                    res.Failed++;
                    res.Errors.Add(ex.Message);
                }
            }
        }

        // ---- Audit Log Helpers

        public List<LocalAuditEntry> ListRecentOperations(int limit = 10)
        {
            var latest = LoadLatestAuditStates();
            latest.Reverse();
            return latest.Take(Math.Max(1, Math.Min(50, limit))).ToList();
        }

        private void SyncIndexesAfterAudit(LocalAuditEntry entry, bool isUndo, HashSet<string> affectedPaths)
        {
            var moves = new List<(string Source, string Destination, bool IsDirectory)>();
            var deleted = new List<string>();

            if (entry != null && entry.Items != null)
            {
                if (entry.OperationType == "move" || entry.OperationType == "rename")
                {
                    foreach (var it in entry.Items)
                    {
                        if (string.IsNullOrEmpty(it.Source) || string.IsNullOrEmpty(it.Destination)) continue;
                        // M2: only steps that really ended where they claim (failed / reverted renames stay put).
                        // B4: an Undo marks what it put back as "reverted"; items that could not go back are not touched here.
                        if (it.Phase == "failed") continue;
                        if (isUndo ? !it.SourceRetained && !(it.Phase == "reverted" && affectedPaths.Contains(it.Source)) : it.Phase == "reverted") continue;
                        string endedAt = isUndo ? it.Source : it.Destination;
                        if (!File.Exists(endedAt) && !Directory.Exists(endedAt)) continue;
                        if (isUndo) moves.Add((it.Destination, it.Source, it.IsDirectory));
                        else moves.Add((it.Source, it.Destination, it.IsDirectory));
                    }
                }
                else if (entry.OperationType == "recycle" && !isUndo)
                {
                    foreach (var it in entry.Items)
                        if (!string.IsNullOrEmpty(it.Source)) deleted.Add(it.Source);
                }
                else if ((entry.OperationType == "copy" || entry.OperationType == "archive" || entry.OperationType == "extract" || entry.OperationType == "pipeline_report") && isUndo)
                {
                    foreach (var it in entry.Items)
                    {
                        if (it.CreatedFiles != null) deleted.AddRange(it.CreatedFiles);
                        else if (!string.IsNullOrEmpty(it.Destination)) deleted.Add(it.Destination);
                    }
                }
            }

            try { _index?.SyncMovesAndPaths(moves, affectedPaths); }
            catch (Exception ex) { Console.Error.WriteLine("[LocalFiles.Mcp] Index sync warning: " + ex.Message); }

            try { _content?.SyncMovedOrDeletedPaths(moves, deleted); }
            catch (Exception ex) { Console.Error.WriteLine("[LocalFiles.Mcp] Content index sync warning: " + ex.Message); }
        }

        /// <summary>
        /// U9 history: past operations newest first, with whether Undo is possible now (blocked by a newer operation
        /// on the same paths, or a Recycle Bin operation that is restored from the Bin instead). Read-only.
        /// </summary>
        public List<(LocalAuditEntry Entry, string BlockedBy)> ListOperations(string query, int limit, Func<string, bool> isPrivate = null)
        {
            if (isPrivate == null) isPrivate = p => _guard.IsPrivatePath(p);
            var entries = LoadLatestAuditStates().Where(e => e.RecordKind == null || e.RecordKind != "step").ToList();
            var result = new List<(LocalAuditEntry, string)>();
            var pathsCache = new Dictionary<int, List<string>>();
            List<string> PathsOf(int idx) => pathsCache.TryGetValue(idx, out var p) ? p
                : (pathsCache[idx] = entries[idx].State == "partially_undone" ? NotUndonePaths(entries[idx]) : CollectAllPaths(entries[idx]));
            for (int i = entries.Count - 1; i >= 0 && result.Count < limit; i--)
            {
                var e = entries[i];
                if (!string.IsNullOrWhiteSpace(query) && !string.Equals(e.OpId, query.Trim(), StringComparison.OrdinalIgnoreCase)
                    // F12: only non-private items can match, so a query for a private file name never confirms it.
                    && !(e.Items ?? new List<LocalAuditItem>()).Any(it => ((it.Source ?? "").IndexOf(query.Trim(), StringComparison.OrdinalIgnoreCase) >= 0
                            || (it.Destination ?? "").IndexOf(query.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                        && !isPrivate(it.Source ?? "") && !isPrivate(it.Destination ?? "")))
                    continue;
                string blockedBy = null;
                if (e.OperationType == "recycle") blockedBy = "recycle_bin";
                else if (!e.Undone && e.State != "undone")
                {
                    for (int j = entries.Count - 1; j > i; j--)
                    {
                        var newer = entries[j];
                        if (newer.Undone || newer.State == "undone" || newer.OperationType == "recycle") continue;
                        if (HasPathOverlap(PathsOf(i), PathsOf(j))) { blockedBy = newer.OpId; break; }
                    }
                }
                result.Add((e, blockedBy));
            }
            return result;
        }

        /// <summary>Latest state of one operation from the audit log, or null.</summary>
        public LocalAuditEntry FindAuditEntry(string opId) =>
            string.IsNullOrWhiteSpace(opId) ? null : LoadLatestAuditStates().FirstOrDefault(e => string.Equals(e.OpId, opId, StringComparison.Ordinal));

        private List<LocalAuditEntry> LoadLatestAuditStates()
        {
            var ordered = new List<LocalAuditEntry>();
            var byId = new Dictionary<string, int>(StringComparer.Ordinal);
            lock (_auditLock)
            {
                if (!File.Exists(_auditLogPath)) return ordered;
                foreach (string line in ReadAuditLinesShared())
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var e = JsonSerializer.Deserialize<LocalAuditEntry>(line);
                        if (e == null || string.IsNullOrEmpty(e.OpId)) continue;

                        if (string.Equals(e.RecordKind, "step", StringComparison.OrdinalIgnoreCase) && e.Step != null)
                        {
                            if (!byId.TryGetValue(e.OpId, out int idx))
                            {
                                var host = new LocalAuditEntry
                                {
                                    OpId = e.OpId,
                                    TimestampUtc = e.TimestampUtc,
                                    OperationType = e.OperationType,
                                    State = e.State ?? "in_progress",
                                };
                                byId[e.OpId] = ordered.Count;
                                ordered.Add(host);
                                idx = ordered.Count - 1;
                            }
                            MergeAuditStep(ordered[idx], e.Step);
                            foreach (string cd in e.CreatedDirs ?? new List<string>())   // A4: folders made before a crash
                                if (!ordered[idx].CreatedDirs.Contains(cd, StringComparer.OrdinalIgnoreCase)) ordered[idx].CreatedDirs.Add(cd);
                            continue;
                        }

                        if (byId.TryGetValue(e.OpId, out int existingIdx))
                            ordered[existingIdx] = e;
                        else
                        {
                            byId[e.OpId] = ordered.Count;
                            ordered.Add(e);
                        }
                    }
                    catch { }
                }
            }
            return ordered;
        }

        private static void MergeAuditStep(LocalAuditEntry entry, LocalAuditItem step)
        {
            if (entry.Items == null) entry.Items = new List<LocalAuditItem>();
            for (int i = entry.Items.Count - 1; i >= 0; i--)
            {
                var cur = entry.Items[i];
                if (string.Equals(cur.Source ?? "", step.Source ?? "", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(cur.Destination ?? "", step.Destination ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    entry.Items[i] = step;
                    return;
                }
            }
            entry.Items.Add(step);
        }

        /// <summary>H7: append while another writer (an open step writer) holds the file.</summary>
        private void AppendAuditLineShared(string line)
        {
            using (var fs = new FileStream(_auditLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            using (var w = new StreamWriter(fs, new UTF8Encoding(false)))
                w.Write(line + Environment.NewLine);
        }

        /// <summary>H7: read while an execute holds the file open for writing (File.ReadLines would fail).</summary>
        private IEnumerable<string> ReadAuditLinesShared()
        {
            using (var fs = new FileStream(_auditLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, Encoding.UTF8))
            {
                string line;
                while ((line = r.ReadLine()) != null) yield return line;
            }
        }

        private StreamWriter OpenStepAuditWriter()
        {
            try
            {
                var fs = new FileStream(_auditLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                return new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch
            {
                return null;
            }
        }

        private void WriteStepAudit(StreamWriter writer, LocalAuditEntry parent, LocalAuditItem step)
        {
            if (parent == null || step == null) return;
            var rec = new LocalAuditEntry
            {
                OpId = parent.OpId,
                TimestampUtc = parent.TimestampUtc,
                OperationType = parent.OperationType,
                State = parent.State,
                RecordKind = "step",
                Step = step,
                CreatedDirs = parent.CreatedDirs != null && parent.CreatedDirs.Count > parent.LoggedDirs ? parent.CreatedDirs.Skip(parent.LoggedDirs).ToList() : null,
                Items = null,
            };
            parent.LoggedDirs = parent.CreatedDirs?.Count ?? 0;
            string line = JsonSerializer.Serialize(rec, JsonOpts);
            lock (_auditLock)
            {
                if (writer != null) writer.WriteLine(line);
                else AppendAuditLineShared(line);
            }
        }

        private void AppendAuditRecord(LocalAuditEntry entry)
        {
            string line = JsonSerializer.Serialize(entry, JsonOpts);
            lock (_auditLock)
            {
                AppendAuditLineShared(line);
            }
        }

        // ---- File / Directory / Zip Helpers

        private sealed class CopiedFileRecord
        {
            public string SrcFile;
            public string DstFile;
            public long ExpectedSize;
            public long ExpectedSrcMtimeMs;
            public long DstMtimeMs;
        }

        // ---- A4: a file gets its real name only when it is complete

        /// <summary>Tests only: treat every move as a move to another drive.</summary>
        internal static bool TestForceCrossDrive { get; set; }

        private static string NewPartialToken() => Guid.NewGuid().ToString("N").Substring(0, 8);

        /// <summary>Names an unfinished file can have: the short one only where the normal one would pass 260 characters.</summary>
        private static string[] PartialNames(string token) => new[] { "~nc_" + token + ".tmp", "~" + token.Substring(0, 3) };

        internal static string PartialPath(string finalPath, string token)
        {
            string dir = Path.GetDirectoryName(finalPath) ?? "";
            string path = Path.Combine(dir, PartialNames(token)[0]);
            return path.Length >= 260 && finalPath.Length < 260 ? Path.Combine(dir, PartialNames(token)[1]) : path;
        }

        /// <summary>The write-ahead record of a single file copy. Size and time are the source's: the finished copy has the same.</summary>
        private static LocalAuditItem UnfinishedStep(string src, string dst)
        {
            var fi = new FileInfo(src);
            return new LocalAuditItem
            {
                Source = src,
                Destination = dst,
                IsDirectory = false,
                SizeBytes = fi.Length,
                DestModifiedUtcMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                PartialToken = NewPartialToken(),
                Phase = "intent",
            };
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>Gives a complete file its real name. Never overwrites. A virus scanner may hold a new file for a moment.</summary>
        private static void RenamePartial(string partial, string finalPath)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(partial, finalPath); return; }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 10
                    && File.Exists(partial) && !File.Exists(finalPath) && !Directory.Exists(finalPath))
                {
                    Thread.Sleep(200);
                }
            }
        }

        /// <summary>Copies under a temporary name and renames at the end. After an error or a cancel nothing is left.
        /// The copy gets the source's modified time (and <paramref name="creationUtc"/> when given).</summary>
        private static void CopyFileChunked(
            string src,
            string dst,
            string token,
            DateTime? creationUtc,
            ref long bytesDone,
            long totalBytes,
            int itemIdx,
            int totalItems,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            DateTime modifiedUtc = File.GetLastWriteTimeUtc(src);
            string partial = PartialPath(dst, token);
            bool created = false;
            try
            {
                byte[] buf = new byte[CopyBufferBytes];
                using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    int read;
                    while ((read = input.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        output.Write(buf, 0, read);
                        bytesDone += read;
                        ReportProgress(onProgress, "copy", itemIdx, totalItems, bytesDone, totalBytes, src);
                    }
                }
                if (creationUtc.HasValue) File.SetCreationTimeUtc(partial, creationUtc.Value);
                File.SetLastWriteTimeUtc(partial, modifiedUtc);
                RenamePartial(partial, dst);
            }
            catch
            {
                if (created) TryDeleteFile(partial);
                throw;
            }
        }

        /// <summary>Undo: copies a file back to its original place. The temporary name depends only on that place, so what an
        /// Undo stopped by force left there is replaced on the next try.</summary>
        private static void CopyBack(string from, string to, DateTime? creationUtc, CancellationToken ct)
        {
            string token;
            using (var sha = SHA256.Create())
                token = "u" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(to.ToLowerInvariant()))).Replace("-", "").Substring(0, 9);
            TryDeleteFile(PartialPath(to, token));
            long done = 0;
            CopyFileChunked(from, to, token, creationUtc, ref done, 0, 0, 1, null, ct);
        }

        /// <summary>Undo after a crash: removes the unfinished file of a single-file step. Nothing is lost: its source is still there.</summary>
        private static void RemovePartial(LocalAuditItem it, LocalUndoResult res, HashSet<string> affected)
        {
            if (it.PartialToken == null || it.IsDirectory || string.IsNullOrEmpty(it.Destination)) return;
            RemovePartialIn(Path.GetDirectoryName(it.Destination), it.PartialToken, res, affected);
        }

        private static void RemovePartialIn(string dir, string token, LocalUndoResult res, HashSet<string> affected)
        {
            foreach (string name in PartialNames(token))
            {
                string p = Path.Combine(dir ?? "", name);
                if (!File.Exists(p)) continue;
                try
                {
                    File.Delete(p);
                    affected.Add(p);
                    res.Reversed++;
                }
                catch (Exception ex)
                {
                    res.Failed++;
                    res.Errors.Add($"{p}: {ex.Message}");
                }
            }
        }

        /// <summary>Undo after a crash in the middle of a folder copy. The source is complete, so every file that is still equal to
        /// its source is our copy; anything else in the folder was added or edited later and stays. False = stop the Undo.</summary>
        private bool UndoUnfinishedFolder(LocalAuditItem it, bool confirmPermanentCopyUndo, LocalUndoResult res, HashSet<string> affected)
        {
            if (!Directory.Exists(it.Destination)) return true;
            var dirs = new List<string> { it.Destination };
            for (int i = 0; i < dirs.Count; i++)
            {
                RemovePartialIn(dirs[i], it.PartialToken, res, affected);
                foreach (string file in Directory.GetFiles(dirs[i]))
                {
                    string rel = GetRelativeUnder(it.Destination, file);
                    var orig = rel == null ? null : new FileInfo(Path.Combine(it.Source, rel));
                    if (orig == null || !orig.Exists) { res.SkippedEdited++; continue; }
                    if (!RecycleCreatedFileOrFallback(file, orig.FullName, orig.Length, new DateTimeOffset(orig.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                        confirmPermanentCopyUndo, res, affected))
                        return false;
                }
                foreach (string sub in Directory.GetDirectories(dirs[i]))
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) dirs.Add(sub);
            }
            RemoveEmptyDirsReverse(dirs, affected);
            return true;
        }

        /// <summary>Undo after a crash in the middle of an extract: only files that are in the ZIP with the same size and were
        /// created after the start go to the Recycle Bin. False = stop the Undo.</summary>
        private bool UndoUnfinishedExtract(LocalAuditEntry entry, LocalAuditItem it, LocalUndoResult res, HashSet<string> affected)
        {
            if (!Directory.Exists(it.Destination)) return true;
            if (!File.Exists(it.Source))
            {
                res.Failed++;
                res.Errors.Add(L.F("元の ZIP が見つからないため、展開済みのファイルを確認できません。フォルダを直接ご確認ください: {0}", it.Destination));
                return true;
            }
            DateTime.TryParse(entry.TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var startUtc);
            if (startUtc > DateTime.MinValue.AddSeconds(2)) startUtc = startUtc.AddSeconds(-2);
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { it.Destination };
            var files = new List<(string Path, long Size)>();
            foreach (var m in ZipEncodingHelper.InspectZipEntries(it.Source))
            {
                if (LocalOperationPlanner.IsMacOsJunkEntry(m.DecodedName)) continue;
                if (!LocalOperationPlanner.ValidateSafeZipEntryName(m.DecodedName, it.Destination, out string target, out _)) continue;
                bool isDir = m.DecodedName.EndsWith("/") || m.DecodedName.EndsWith("\\");
                if (!isDir) files.Add((target, m.UncompressedLength));
                string d = isDir ? target.TrimEnd('\\') : Path.GetDirectoryName(target);
                while (d != null && GetRelativeUnder(it.Destination, d) != null && dirs.Add(d)) d = Path.GetDirectoryName(d);
            }
            foreach (string d in dirs)
                if (Directory.Exists(d)) RemovePartialIn(d, it.PartialToken, res, affected);
            foreach (var (path, size) in files)
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) continue;
                if (fi.Length != size || fi.CreationTimeUtc < startUtc) { res.SkippedEdited++; continue; }
                if (!RecycleCreatedFileOrFallback(path, null, -1, -1, false, res, affected)) return false;
            }
            // The target folder itself goes with entry.CreatedDirs (only when the extract made it).
            RemoveEmptyDirsReverse(dirs.Where(d => !string.Equals(d, it.Destination, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(d) && Directory.GetCreationTimeUtc(d) >= startUtc).ToList(), affected);
            return true;
        }

        /// <summary>B4: the item is no longer at the new place but is at its original one (same size): an earlier Undo did it.</summary>
        private static bool IsAlreadyBack(PendingRenameOp op)
        {
            if (op.AuditItem == null || op.IsStaged || !PathExistsAny(op.TargetDest, op.IsDirectory)) return false;
            return op.IsDirectory || op.AuditItem.SizeBytes <= 0 || new FileInfo(op.TargetDest).Length == op.AuditItem.SizeBytes;
        }

        private static void CopyDirectoryRecursive(
            string srcDir,
            string dstDir,
            string token,
            List<CopiedFileRecord> copiedPairs,
            List<string> createdDirs,
            List<string> visitedSrcDirs,
            bool failOnReparseOrError,
            ref long bytesDone,
            long totalBytes,
            int itemIdx,
            int totalItems,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct,
            Func<string, bool> isPrivate = null)
        {
            DateTime dirCreateUtc = Directory.GetCreationTimeUtc(srcDir);
            DateTime dirModUtc = Directory.GetLastWriteTimeUtc(srcDir);

            if (!Directory.Exists(dstDir))
            {
                Directory.CreateDirectory(dstDir);
                createdDirs.Add(dstDir);
            }
            visitedSrcDirs.Add(srcDir);

            var entries = Win32Native.EnumerateDirectoryFast(srcDir, isNtfsOrRefs: false, isRefs: false, out bool complete, out int win32Err, out _);
            if (!complete)
            {
                if (failOnReparseOrError)
                    throw new IOException(L.F("フォルダを読み取れませんでした (Win32 error {0}): {1}", win32Err, srcDir));
                return;
            }

            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                string s = Path.Combine(srcDir, e.Name);
                if (isPrivate != null && isPrivate(s)) continue;   // F5: defensive: never copy a private descendant
                string d = Path.Combine(dstDir, e.Name);
                if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag))
                {
                    if (failOnReparseOrError)
                        throw new IOException(L.F("ジャンクションまたはシンボリックリンクが検出されました: {0}", s));
                    continue;
                }
                if (e.IsDirectory)
                {
                    CopyDirectoryRecursive(s, d, token, copiedPairs, createdDirs, visitedSrcDirs, failOnReparseOrError, ref bytesDone, totalBytes, itemIdx, totalItems, onProgress, ct, isPrivate);
                }
                else
                {
                    var sFi = new FileInfo(s);
                    long expectedLen = sFi.Length;
                    DateTime cUtc = sFi.CreationTimeUtc;
                    DateTime mUtc = sFi.LastWriteTimeUtc;
                    long srcMtimeMs = new DateTimeOffset(mUtc).ToUnixTimeMilliseconds();
                    CopyFileChunked(s, d, token, cUtc, ref bytesDone, totalBytes, itemIdx, totalItems, onProgress, ct);
                    var dFi = new FileInfo(d);
                    copiedPairs.Add(new CopiedFileRecord
                    {
                        SrcFile = s,
                        DstFile = d,
                        ExpectedSize = expectedLen,
                        ExpectedSrcMtimeMs = srcMtimeMs,
                        DstMtimeMs = new DateTimeOffset(dFi.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                    });
                }
            }

            // Preserve folder creation & modified timestamps bottom-up after children are written
            try
            {
                Directory.SetCreationTimeUtc(dstDir, dirCreateUtc);
                Directory.SetLastWriteTimeUtc(dstDir, dirModUtc);
            }
            catch { }
        }

        /// <summary>
        /// C1: Deletes ONLY the exact source files that were copied, after verifying:
        ///   (1) the destination copy exists with matching length,
        ///   (2) the source file is NOT a non-allowlisted reparse point, and
        ///   (3) the source file's length and mtime are unchanged since copying.
        /// Then removes emptied source folders bottom-up with non-recursive Directory.Delete.
        /// NEVER follows junctions/symlinks and NEVER calls Directory.Delete(recursive: true)!
        /// </summary>
        private static bool DeleteCopiedSourceFilesVerified(
            List<CopiedFileRecord> copiedPairs,
            List<string> visitedSrcDirs,
            out string note)
        {
            note = null;
            int retainedCount = 0;

            foreach (var p in copiedPairs)
            {
                try
                {
                    if (!File.Exists(p.DstFile) || new FileInfo(p.DstFile).Length != p.ExpectedSize)
                    {
                        retainedCount++;
                        continue;
                    }
                    if (!File.Exists(p.SrcFile)) continue;

                    uint liveAttrs = Win32Native.GetLiveFileAttributes(p.SrcFile);
                    if ((liveAttrs & Win32Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        uint tag = Win32Native.GetReparseTag(p.SrcFile);
                        if (!Win32Native.IsAllowedWalkReparseTag(tag))
                        {
                            retainedCount++;
                            continue;
                        }
                    }

                    var srcFi = new FileInfo(p.SrcFile);
                    long curMtimeMs = new DateTimeOffset(srcFi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    if (srcFi.Length != p.ExpectedSize || Math.Abs(curMtimeMs - p.ExpectedSrcMtimeMs) > 2000)
                    {
                        retainedCount++;
                        continue;
                    }

                    if ((srcFi.Attributes & FileAttributes.ReadOnly) != 0)
                        srcFi.Attributes &= ~FileAttributes.ReadOnly;
                    File.Delete(p.SrcFile);
                }
                catch
                {
                    retainedCount++;
                }
            }

            // Remove emptied source directories bottom-up, non-recursively, never touching reparse points!
            foreach (string d in visitedSrcDirs.OrderByDescending(x => x.Length))
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    uint dAttrs = Win32Native.GetLiveFileAttributes(d);
                    if ((dAttrs & Win32Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0 &&
                        !Win32Native.IsAllowedWalkReparseTag(Win32Native.GetReparseTag(d)))
                        continue;
                    if (!Directory.EnumerateFileSystemEntries(d).Any())
                        Directory.Delete(d, recursive: false);
                }
                catch { }
            }

            if (retainedCount > 0)
            {
                note = L.F("{0} 件のソースファイルが変更または検証不一致のため残存", retainedCount);
                return false;
            }
            return true;
        }

        private static void AddDirectoryToZip(
            ZipArchive za,
            string srcDir,
            string entryPrefix,
            HashSet<string> usedNames,
            ref long bytesDone,
            long totalBytes,
            int itemIdx,
            int totalItems,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct,
            List<string> skippedCloud,
            List<string> unreadable,
            Func<string, bool> isPrivate)
        {
            var entries = Win32Native.EnumerateDirectoryFast(srcDir, isNtfsOrRefs: true, isRefs: false, out bool complete, out _, out _);
            if (!complete) unreadable.Add(srcDir);
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                if (e.IsCloudOnly) { skippedCloud.Add(Path.Combine(srcDir, e.Name)); continue; }
                string s = Path.Combine(srcDir, e.Name);
                if (isPrivate != null && isPrivate(s)) continue;   // F5: never zip a private descendant
                string rel = string.IsNullOrEmpty(entryPrefix) ? e.Name : entryPrefix + "/" + e.Name;
                if (e.IsDirectory)
                    AddDirectoryToZip(za, s, rel, usedNames, ref bytesDone, totalBytes, itemIdx, totalItems, onProgress, ct, skippedCloud, unreadable, isPrivate);
                else
                    AddFileToZip(za, s, MakeUniqueZipEntryName(rel, usedNames), ref bytesDone, totalBytes, itemIdx, totalItems, onProgress, ct);
            }
        }

        private static void AddFileToZip(
            ZipArchive za,
            string filePath,
            string entryName,
            ref long bytesDone,
            long totalBytes,
            int itemIdx,
            int totalItems,
            Action<LocalOperationProgress> onProgress,
            CancellationToken ct)
        {
            var entry = za.CreateEntry(entryName, CompressionLevel.Optimal);
            try { entry.LastWriteTime = File.GetLastWriteTime(filePath); } catch { }
            byte[] buf = new byte[CopyBufferBytes];
            using (var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = entry.Open())
            {
                int read;
                while ((read = input.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buf, 0, read);
                    bytesDone += read;
                    ReportProgress(onProgress, "archive", itemIdx, totalItems, bytesDone, totalBytes, filePath);
                }
            }
        }

        private static string MakeUniqueZipEntryName(string entryName, HashSet<string> used)
        {
            string norm = entryName.Replace('\\', '/');
            if (used.Add(norm)) return norm;
            string dir = Path.GetDirectoryName(norm)?.Replace('\\', '/') ?? "";
            string stem = Path.GetFileNameWithoutExtension(norm);
            string ext = Path.GetExtension(norm);
            for (int n = 2; n < 100000; n++)
            {
                string cand = string.IsNullOrEmpty(dir) ? $"{stem} ({n}){ext}" : $"{dir}/{stem} ({n}){ext}";
                if (used.Add(cand)) return cand;
            }
            return norm;
        }

        private static void EnsureParentDirectoryTracked(string filePath, List<string> createdDirs)
        {
            string parent = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(parent) || Directory.Exists(parent)) return;

            var toCreate = new Stack<string>();
            string cur = parent;
            while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
            {
                toCreate.Push(cur);
                cur = Path.GetDirectoryName(cur);
            }
            while (toCreate.Count > 0)
            {
                string d = toCreate.Pop();
                Directory.CreateDirectory(d);
                if (!createdDirs.Contains(d, StringComparer.OrdinalIgnoreCase))
                    createdDirs.Add(d);
            }
        }

        private static void TryRollbackPartialDirectory(string rootDir, List<string> createdFiles, List<string> createdDirs)
        {
            foreach (string f in createdFiles.AsEnumerable().Reverse())
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
            foreach (string d in createdDirs.OrderByDescending(x => x.Length))
            {
                try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
            }
            try { if (Directory.Exists(rootDir) && !Directory.EnumerateFileSystemEntries(rootDir).Any()) Directory.Delete(rootDir); } catch { }
        }

        /// <summary>F13: copies <paramref name="copy"/> back to <paramref name="source"/> and checks the size. False (error
        /// recorded) when it fails, so the copy is kept.</summary>
        internal static bool RestoreSingleSource(string copy, string source, LocalUndoResult res)
        {
            try
            {
                string dir = Path.GetDirectoryName(source);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                // A4: under a temporary name first. A half file at the source would look like the source on the next Undo,
                // and the only complete copy would then be recycled.
                CopyBack(copy, source, null, CancellationToken.None);
                if (new FileInfo(source).Length != new FileInfo(copy).Length)
                    throw new IOException(L.T("復元したファイルのサイズが一致しません"));
                return true;
            }
            catch (Exception ex)
            {
                res.Failed++;
                res.Errors.Add(L.F("コピー元を復元できなかったため、コピー先を保持しました: {0} ({1})", source, ex.Message));
                return false;
            }
        }

        /// <summary>C1: for a directory step whose source delete may have run partway, copy the created file back to its source path when that file is missing. Returns false (with an error recorded) if it cannot be restored, so the copy is kept.</summary>
        internal static bool RestoreMissingSourceFile(string srcRoot, string dstRoot, string createdFile, LocalUndoResult res)
        {
            string rel = GetRelativeUnder(dstRoot, createdFile);
            if (rel == null) return true; // not under the destination root: nothing to map back
            string srcFile = Path.Combine(srcRoot, rel);
            if (File.Exists(srcFile)) return true;
            try
            {
                string dir = Path.GetDirectoryName(srcFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                CopyBack(createdFile, srcFile, null, CancellationToken.None);   // A4: never a half file at the source
                if (new FileInfo(srcFile).Length != new FileInfo(createdFile).Length)
                    throw new IOException(L.T("復元したファイルのサイズが一致しません"));
                return true;
            }
            catch (Exception ex)
            {
                res.Failed++;
                res.Errors.Add(L.F("コピー元を復元できなかったため、コピー先を保持しました: {0} ({1})", srcFile, ex.Message));
                return false;
            }
        }

        private static string GetRelativeUnder(string root, string path)
        {
            string r = root.TrimEnd('\\', '/') + "\\";
            return path.StartsWith(r, StringComparison.OrdinalIgnoreCase) ? path.Substring(r.Length) : null;
        }

        private static void RemoveEmptyDirsReverse(List<string> dirs, HashSet<string> affected)
        {
            if (dirs == null) return;
            foreach (string d in dirs.OrderByDescending(x => x.Length))
            {
                try
                {
                    if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any())
                    {
                        Directory.Delete(d, recursive: false);
                        affected.Add(d);
                    }
                }
                catch { }
            }
        }

        /// <summary>False only when the folder and everything below it could be read and holds folders alone.</summary>
        private static bool HoldsAnyFile(string dir)
        {
            try
            {
                foreach (string f in Directory.EnumerateFileSystemEntries(dir))
                {
                    var a = File.GetAttributes(f);
                    if ((a & FileAttributes.Directory) == 0 || (a & FileAttributes.ReparsePoint) != 0 || HoldsAnyFile(f)) return true;
                }
                return false;
            }
            catch { return true; }
        }

        private static void RemoveEmptyTree(string dir)
        {
            try
            {
                foreach (string sub in Directory.GetDirectories(dir)) RemoveEmptyTree(sub);
                Directory.Delete(dir, recursive: false);
            }
            catch { }
        }

        private static bool VerifyIdenticalHash(string a, string b)
        {
            try
            {
                var fa = new FileInfo(a);
                var fb = new FileInfo(b);
                if (fa.Length != fb.Length) return false;
                using (var sha = SHA256.Create())
                using (var sa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    return sha.ComputeHash(sa).SequenceEqual(sha.ComputeHash(sb));
                }
            }
            catch { return false; }
        }

        /// <summary>
        /// After a partly finished Undo: the paths of what is still at its new place and can still be put back. An item that is
        /// gone cannot be undone any more and must not hold up the Undo of older operations for ever.
        /// </summary>
        private static List<string> NotUndonePaths(LocalAuditEntry e)
        {
            var list = new List<string>();
            foreach (var it in e.Items ?? new List<LocalAuditItem>())
            {
                if (it.Phase == "reverted" || it.Phase == "failed") continue;
                var made = (it.CreatedFiles ?? new List<string>()).Where(File.Exists).ToList();
                bool there = PathExistsAny(it.Destination, it.IsDirectory) || (!string.IsNullOrEmpty(it.TempPath) && PathExistsAny(it.TempPath, it.IsDirectory));
                if (it.CreatedFiles?.Count > 0 ? made.Count == 0 : !there) continue;
                if (!string.IsNullOrEmpty(it.Source)) list.Add(it.Source);
                if (!string.IsNullOrEmpty(it.Destination)) list.Add(it.Destination);
                list.AddRange(made);
            }
            return list;
        }

        private static List<string> CollectAllPaths(LocalAuditEntry e)
        {
            var list = new List<string>();
            if (e.CreatedDirs != null) list.AddRange(e.CreatedDirs);
            if (e.Items != null)
            {
                foreach (var it in e.Items)
                {
                    if (!string.IsNullOrEmpty(it.Source)) list.Add(it.Source);
                    if (!string.IsNullOrEmpty(it.Destination)) list.Add(it.Destination);
                    if (it.CreatedFiles != null) list.AddRange(it.CreatedFiles);
                }
            }
            return list;
        }

        private static bool HasPathOverlap(List<string> a, List<string> b)
        {
            // M4: O((N + M) * depth) with ancestor sets instead of comparing every pair (N * M).
            string Key(string p) => LocalPathGuard.TrimTrailing(p ?? "").Replace('/', '\\').ToLowerInvariant();
            IEnumerable<string> SelfAndAncestors(string p)
            {
                for (string cur = Key(p); !string.IsNullOrEmpty(cur); )
                {
                    yield return cur;
                    int cut = cur.LastIndexOf('\\');
                    if (cut <= 0) yield break;
                    string up = cur.Substring(0, cut);
                    if (up.Length == 2 && up[1] == ':') { yield return up + "\\"; yield break; }
                    cur = up;
                }
            }
            var setB = new HashSet<string>(b.Where(x => !string.IsNullOrEmpty(x)).Select(Key), StringComparer.Ordinal);
            var ancB = new HashSet<string>(b.Where(x => !string.IsNullOrEmpty(x)).SelectMany(SelfAndAncestors), StringComparer.Ordinal);
            foreach (string pa in a)
            {
                if (string.IsNullOrEmpty(pa)) continue;
                if (ancB.Contains(Key(pa))) return true;                          // pa is the same as / above some pb
                if (SelfAndAncestors(pa).Any(setB.Contains)) return true;         // some pb is above pa
            }
            return false;
        }

        private string FormatExecutionError(string src, string dst, Exception ex)
        {
            // M5: never put a private file's name (or a path inside the exception text) into an error.
            bool privateHit = _guard.IsPrivatePath(src ?? "") || _guard.IsPrivatePath(dst ?? "");
            string shownName = privateHit ? L.T("（非公開の項目）") : Path.GetFileName(src ?? dst ?? "");
            string exMsg = privateHit ? _guard.RedactPrivatePathsInText(ex.Message, new PrivacyRedactor()) : ex.Message;
            string baseMsg = $"{shownName}: {exMsg}";
            // Detect Windows Defender Controlled Folder Access (E_ACCESSDENIED on ANY Known Folder or descendant!)
            if (ex is UnauthorizedAccessException || (ex is IOException && (uint)ex.HResult == 0x80070005))
            {
                string check = dst ?? src ?? "";
                // A folder move is denied when any file inside is open in another program (editor, IDE,
                // terminal, Explorer preview). That is far more common than Controlled Folder Access.
                bool isFolder = Directory.Exists(src ?? "") || Directory.Exists(dst ?? "");
                if (isFolder)
                {
                    baseMsg += L.T("（フォルダ内のファイルが他のアプリ（Visual Studio・VS Code・ターミナル・エクスプローラー等）で開かれている可能性があります。そのアプリを閉じてから、もう一度実行してください / a file inside is probably open in another program: close it and retry）");
                }
                else if (!string.IsNullOrEmpty(check) &&
                    _guard.LevelARoots.Any(r => LocalPathGuard.IsSameOrDescendant(r, check)))
                {
                    baseMsg += L.T("（Windows セキュリティの「コントロールされたフォルダー アクセス」でブロックされている可能性があります。設定 → ランサムウェア防止 → アプリを許可 から LocalFiles.Mcp.exe を許可してください）");
                }
            }
            // BUG-03: cloud placeholder (OneDrive) errors -> actionable message.
            uint hr = (uint)ex.HResult;
            if ((hr & 0xFFFF0000u) == 0x80070000u)
            {
                uint code = hr & 0xFFFFu;
                if (code == 362) // ERROR_CLOUD_FILE_PROVIDER_NOT_RUNNING
                    baseMsg = L.F("{0}: OneDrive が起動していないため、クラウド専用ファイルを処理できません。OneDrive を起動するか、先にファイルをダウンロードしてください。 (OneDrive is not running: start OneDrive or download the file first.)", shownName);
                else if (code >= 358 && code <= 399) // ERROR_CLOUD_FILE_* range
                    baseMsg += L.T("（クラウド専用ファイルのダウンロードに失敗しました。OneDrive の状態とネットワークを確認してください / cloud file download failed）");
            }
            return baseMsg;
        }

        private static string BuildExecuteSummary(LocalExecuteResult r)
        {
            string verb = r.OperationType switch
            {
                "move" => L.T("移動"),
                "copy" => L.T("コピー"),
                "create_folder" => L.T("フォルダ作成"),
                "rename" => L.T("名前変更"),
                "recycle" => L.T("ごみ箱へ移動"),
                "archive" => L.T("ZIP 圧縮"),
                "extract" => L.T("ZIP 展開"),
                "pipeline_report" => L.T("一覧 CSV 作成"),
                _ => L.T("処理"),
            };
            if (r.Cancelled)
                return L.F("{0}を途中で中止しました（完了: {1} 件 / 失敗: {2} 件）。操作 ID: {3}", verb, r.Succeeded, r.Failed, r.OpId);
            return L.F("{0}完了（成功: {1} 件", verb, r.Succeeded) +
                   (r.Skipped > 0 ? L.F(" / スキップ: {0} 件", r.Skipped) : "") +
                   (r.Failed > 0 ? L.F(" / 失敗: {0} 件", r.Failed) : "") +
                   L.F("）。操作 ID: {0}", r.OpId);
        }

        private static void ReportProgress(Action<LocalOperationProgress> cb, string phase, int done, int total, long bytesDone, long bytesTotal, string currentItem)
        {
            if (cb == null) return;
            try
            {
                cb(new LocalOperationProgress
                {
                    Phase = phase,
                    Done = done,
                    Total = total,
                    BytesDone = bytesDone,
                    BytesTotal = bytesTotal,
                    CurrentItem = currentItem,
                });
            }
            catch { }
        }

        private static NamedMutexLease AcquireDestinationLock(string destRoot, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(destRoot)) return null;
            try
            {
                string norm = LocalPathGuard.TrimTrailing(Path.GetFullPath(destRoot)).ToLowerInvariant();
                using (var sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(norm));
                    var sb = new StringBuilder(16);
                    for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2", CultureInfo.InvariantCulture));
                    var lease = new NamedMutexLease(@"Local\Skippy_DestLock_" + sb, TimeSpan.FromSeconds(10));
                    if (!lease.Acquired)
                    {
                        lease.Dispose();
                        error = L.T("別の操作が同じ保存先フォルダを占有しているため実行できませんでした（10 秒タイムアウト）。完了後に再実行してください。");
                        return null;
                    }
                    return lease;
                }
            }
            catch (Exception ex)
            {
                error = L.T("保存先フォルダの排他ロック取得に失敗しました: ") + ex.Message;
                return null;
            }
        }

        private sealed class NamedMutexLease : IDisposable
        {
            private readonly Mutex _mutex;
            public bool Acquired { get; private set; }

            public NamedMutexLease(string name, TimeSpan timeout)
            {
                _mutex = new Mutex(false, name);
                try { Acquired = _mutex.WaitOne(timeout); }
                catch (AbandonedMutexException) { Acquired = true; }
            }

            public void Dispose()
            {
                if (Acquired) { try { _mutex.ReleaseMutex(); } catch { } Acquired = false; }
                _mutex.Dispose();
            }
        }
    }
}
