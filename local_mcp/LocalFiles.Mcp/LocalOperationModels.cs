using System;
using System.Collections.Generic;

namespace LocalFiles.Mcp
{
    public sealed class LocalPlanItem
    {
        /// <summary>U3: bucket name in a composite organize plan (null in ordinary plans).</summary>
        public string Bucket { get; set; }
        public string Source { get; set; }
        public string Destination { get; set; }
        public bool IsDirectory { get; set; }
        public long SizeBytes { get; set; }
        /// <summary>Pipeline output (tracker 1.10): a prepared file (Source = staged copy) written once, never moved back.</summary>
        public bool Generated { get; set; }
        public string Status { get; set; } = "ok";     // ok | skip | blocked
        public string Reason { get; set; }
        public bool IsSameVolumeMove { get; set; }
        public bool NeedsTwoStepTemp { get; set; }
        public bool ExtensionChanged { get; set; }
        public bool HasExternalLinks { get; set; }
        public bool IsCloudOnly { get; set; }
    }

    public sealed class LocalPlan
    {
        public string PlanId { get; set; }
        public string ConfirmToken { get; set; }
        public string OperationType { get; set; }      // move | copy | create_folder | rename | recycle | archive | extract
        public DateTime CreatedUtc { get; set; }
        public bool CanExecute { get; set; }
        public long TotalBytes { get; set; }
        /// <summary>H13: files a copy / cross-drive move really writes (folders counted recursively) and the
        /// bytes that need disk space (incl. cloud files leaving the sync root). Internal: not serialized.</summary>
        internal int CopyFileCount { get; set; }
        internal long DiskSpaceBytes { get; set; }
        public int ActionableCount { get; set; }
        public int SkippedCount { get; set; }
        public int BlockedCount { get; set; }
        public string DestinationRoot { get; set; }
        public bool CreatesNewLeafFolder { get; set; }
        public string DriftNote { get; set; }
        public bool AllowLargeExtract { get; set; }
        /// <summary>plan_recycle(empty_folders_only): execute re-checks that every folder is still empty.</summary>
        public bool EmptyFoldersOnly { get; set; }
        /// <summary>plan_recycle(allow_build_outputs=true): explicit opt-in for recycling disposable developer build output folders.</summary>
        public bool AllowBuildOutputs { get; set; }
        public Dictionary<string, int> SourceBreakdown { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public List<string> Warnings { get; set; } = new List<string>();
        public List<string> BlockedReasons { get; set; } = new List<string>();
        public List<LocalPlanItem> Items { get; set; } = new List<LocalPlanItem>();
        public List<LocalImpactRef> Impact { get; set; } = new List<LocalImpactRef>();
        public bool ImpactPartial { get; set; }
    }

    /// <summary>U3: one bucket of a composite organize plan: these sources go to this destination.</summary>
    public sealed class OrganizeBucket
    {
        public string Name { get; set; }
        public List<string> Sources { get; set; } = new List<string>();
        public string DestinationDir { get; set; }
        public string ProfileDestination { get; set; }   // profile destination name, e.g. "code"
        public Dictionary<string, string> Values { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // language, year
        public string GroupBy { get; set; }
        public string ConflictMode { get; set; }       // per bucket; null = the plan's conflict_mode
    }

    /// <summary>Something that still points at a path a plan will move or rename.</summary>
    public sealed class LocalImpactRef
    {
        public string Source { get; set; }       // the moved path that is referenced
        public string Location { get; set; }     // file, shortcut or setting holding the reference
        public string Kind { get; set; }         // shortcut | startup_shortcut | file | app_config | app_setting | venv
        public int Line { get; set; }
        public bool InsideMovedFolder { get; set; }
    }

    public sealed class LocalAuditItem
    {
        public string Source { get; set; }
        public string Destination { get; set; }
        public bool IsDirectory { get; set; }
        public long SizeBytes { get; set; }
        /// <summary>A generated file (pipeline CSV): Undo recycles it if unchanged, whatever the operation type.</summary>
        public bool Generated { get; set; }
        public long DestModifiedUtcMs { get; set; }
        public string TempPath { get; set; }
        public string RecycledPath { get; set; }
        public List<string> CreatedFiles { get; set; }
        /// <summary>Size / mtime of each CreatedFiles entry at creation (parallel lists) so Undo never recycles a file the user edited.</summary>
        public List<long> CreatedFileSizes { get; set; }
        public List<long> CreatedFileMtimesMs { get; set; }
        public List<string> CreatedDirs { get; set; }
        /// <summary>Cross-drive move: the copy is complete but the source (or part of it) is still on disk.</summary>
        public bool SourceRetained { get; set; }
        /// <summary>Set while a copy / ZIP / extract runs: files are written under a "~nc_…" name built from this token and get
        /// their real name when complete. Still set after a crash = the item is unfinished; Undo removes what is there.</summary>
        public string PartialToken { get; set; }
        /// <summary>Write-ahead step phase: "intent" (about to act), "staged" (moved to TempPath), "reverted" (back at Source), "failed", or null (done).</summary>
        public string Phase { get; set; }
    }

    public sealed class LocalAuditEntry
    {
        public string OpId { get; set; }
        public string TimestampUtc { get; set; }
        public string OperationType { get; set; }
        public string State { get; set; }              // in_progress | completed | cancelled | undone
        public bool Undone { get; set; }
        public List<string> CreatedDirs { get; set; } = new List<string>();
        /// <summary>How many of CreatedDirs are already in the log (step records carry only the new ones).</summary>
        [System.Text.Json.Serialization.JsonIgnore] public int LoggedDirs { get; set; }
        public List<LocalAuditItem> Items { get; set; } = new List<LocalAuditItem>();
        /// <summary>null = full snapshot of the entry; "step" = one per-item write-ahead record merged on load.</summary>
        public string RecordKind { get; set; }
        public LocalAuditItem Step { get; set; }
    }

    public sealed class LocalOperationProgress
    {
        public string Phase { get; set; }
        public int Done { get; set; }
        public int Total { get; set; }
        public long BytesDone { get; set; }
        public long BytesTotal { get; set; }
        public string CurrentItem { get; set; }
    }

    public sealed class LocalExecuteResult
    {
        public bool Ok { get; set; }
        public bool Cancelled { get; set; }
        public string OpId { get; set; }
        public string OperationType { get; set; }
        public int Succeeded { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public int TotalFiles { get; set; }
        public long TotalBytes { get; set; }
        public string Summary { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
    }

    public sealed class LocalUndoResult
    {
        public bool Ok { get; set; }
        public bool Cancelled { get; set; }
        public bool NeedsPermanentCopyConfirm { get; set; }
        public string OpId { get; set; }
        public int Reversed { get; set; }
        public int SkippedEdited { get; set; }
        public int Remaining { get; set; }
        public int Failed { get; set; }
        public string Summary { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
    }
}
