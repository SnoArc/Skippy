using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LocalFiles.Mcp
{
    internal sealed class RecyclePrecheckResult
    {
        public bool Allowed { get; set; }
        public string BlockReason { get; set; }
        public bool MayEvictOlderItems { get; set; }
        public long MaxCapacityBytes { get; set; }
        public long CurrentBinBytes { get; set; }
    }

    internal sealed class RecycleOutcome
    {
        public bool Recycled { get; set; }
        public string Error { get; set; }
        public bool PermanentDeleteDetected { get; set; }
        public string RecycledItemPath { get; set; }
    }

    /// <summary>
    /// Phase 2 Win32 safety primitives:
    ///   - Restart Manager API (RmGetList) for non-disruptive locked-file detection
    ///   - Recycle Bin pre-checks (NoRecycleFiles policy, NukeOnDelete, MaxCapacity, SHQueryRecycleBin)
    ///   - Dedicated-STA IFileOperation (FOF_ALLOWUNDO | FOF_NO_UI) + PostDeleteItem sink verification
    ///   - Mark of the Web (Zone.Identifier ADS) read & propagation
    ///   - Real external-link checks (.xlsx xl/externalLinks/ and DXF XREF)
    /// </summary>
    internal static class Win32SafeOps
    {
        // ---- Restart Manager API (rstrtmgr.dll)

        private const int ERROR_MORE_DATA = 234;
        private const int RmRebootReasonNone = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct RM_UNIQUE_PROCESS
        {
            public int dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string strServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, System.Text.StringBuilder strSessionKey);   // Windows writes the key

        private static System.Text.StringBuilder NewSessionKey() => new System.Text.StringBuilder(Guid.NewGuid().ToString("N"), 64);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
            uint nApplications, IntPtr rgApplications, uint nServices, string[] rgsServiceNames);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
            [In, Out] RM_PROCESS_INFO[] rgAffectedApps, ref uint lpdwRebootReasons);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint pSessionHandle);

        /// <summary>
        /// Safely detects which running applications hold an open lock on a file using Windows
        /// Restart Manager (never opens the file with FileShare.None, so .pst / SQLite DBs aren't disrupted!).
        /// </summary>
        public static List<string> GetLockingProcessNames(string filePath)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return result;
            if (Win32Native.IsLiveCloudOnly(filePath)) return result;

            uint handle = 0;
            try
            {
                if (RmStartSession(out handle, 0, NewSessionKey()) != 0) return result;

                string[] resources = { filePath };
                if (RmRegisterResources(handle, 1, resources, 0, IntPtr.Zero, 0, null) != 0) return result;

                uint needed = 0, count = 0, reasons = RmRebootReasonNone;
                int rc = RmGetList(handle, out needed, ref count, null, ref reasons);
                if (rc == ERROR_MORE_DATA && needed > 0)
                {
                    var infos = new RM_PROCESS_INFO[needed];
                    count = needed;
                    if (RmGetList(handle, out needed, ref count, infos, ref reasons) == 0)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            string app = !string.IsNullOrWhiteSpace(infos[i].strAppName)
                                ? infos[i].strAppName
                                : $"PID {infos[i].Process.dwProcessId}";
                            if (!result.Contains(app)) result.Add(app);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (handle != 0) { try { RmEndSession(handle); } catch { } }
            }
            return result;
        }

        /// <summary>
        /// Batched Restart Manager lock check (speed Opt 1). One RM session per chunk; a chunk that reports
        /// zero processes is clean. A chunk that reports lockers (or fails to register) is split in half
        /// recursively down to single files, so we get exact locked paths without one session per file.
        /// Paths of 260+ characters are skipped (the runtime move gives a clear error for them).
        /// </summary>
        public static Dictionary<string, List<string>> FindLockedFilesBatch(IReadOnlyList<string> paths, int chunkSize = 150)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (paths == null || paths.Count == 0) return result;
            if (chunkSize < 1) chunkSize = 150;

            var candidates = new List<string>(paths.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in paths)
            {
                if (string.IsNullOrWhiteSpace(p) || p.Length >= 260) continue;
                if (seen.Add(p)) candidates.Add(p);
            }

            for (int i = 0; i < candidates.Count; i += chunkSize)
            {
                int n = Math.Min(chunkSize, candidates.Count - i);
                var slice = candidates.GetRange(i, n);
                ProbeSliceRecursive(slice, result);
            }
            return result;
        }

        private static void ProbeSliceRecursive(List<string> slice, Dictionary<string, List<string>> result)
        {
            if (slice.Count == 0) return;
            bool registered = TryGetLockersForSet(slice, out List<string> lockers);
            if (registered && lockers.Count == 0) return; // whole slice clean

            if (slice.Count == 1)
            {
                // A single file that failed to register (vanished / access denied) is not reported as locked.
                if (registered && lockers.Count > 0) result[slice[0]] = lockers;
                return;
            }
            int half = slice.Count / 2;
            ProbeSliceRecursive(slice.GetRange(0, half), result);
            ProbeSliceRecursive(slice.GetRange(half, slice.Count - half), result);
        }

        /// <summary>Returns false if the RM session could not be started or the resources could not be registered.</summary>
        private static bool TryGetLockersForSet(List<string> files, out List<string> lockers)
        {
            lockers = new List<string>();
            uint handle = 0;
            try
            {
                if (RmStartSession(out handle, 0, NewSessionKey()) != 0) { handle = 0; return false; }
                string[] arr = files.ToArray();
                if (RmRegisterResources(handle, (uint)arr.Length, arr, 0, IntPtr.Zero, 0, null) != 0) return false;

                uint needed = 0, count = 0, reasons = RmRebootReasonNone;
                int rc = RmGetList(handle, out needed, ref count, null, ref reasons);
                if (rc == 0) return true; // no processes
                if (rc != ERROR_MORE_DATA || needed == 0) return false;

                // M5: the list can grow between the two calls (ERROR_MORE_DATA again). Retry; if it keeps
                // growing, the files ARE in use: report that instead of "not locked".
                RM_PROCESS_INFO[] infos = null;
                int rc2 = ERROR_MORE_DATA;
                for (int attempt = 0; attempt < 3 && rc2 == ERROR_MORE_DATA; attempt++)
                {
                    infos = new RM_PROCESS_INFO[needed + 4];
                    count = (uint)infos.Length;
                    rc2 = RmGetList(handle, out needed, ref count, infos, ref reasons);
                }
                if (rc2 == ERROR_MORE_DATA) { lockers.Add(L.T("（複数のプロセス）")); return true; }
                if (rc2 != 0) return false;
                for (int i = 0; i < count; i++)
                {
                    string app = !string.IsNullOrWhiteSpace(infos[i].strAppName)
                        ? infos[i].strAppName
                        : $"PID {infos[i].Process.dwProcessId}";
                    if (!lockers.Contains(app)) lockers.Add(app);
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (handle != 0) { try { RmEndSession(handle); } catch { } }
            }
        }

        // ---- Recycle Bin Policy, Capacity & Current Usage Pre-Check

        // shellapi.h wraps SHQUERYRBINFO in pshpack1.h only on 32-bit builds; x64 uses natural (8-byte) alignment.
        [StructLayout(LayoutKind.Sequential)]
        private struct SHQUERYRBINFO64
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct SHQUERYRBINFO32
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
        private static extern int SHQueryRecycleBin64(string pszRootPath, ref SHQUERYRBINFO64 pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
        private static extern int SHQueryRecycleBin32(string pszRootPath, ref SHQUERYRBINFO32 pSHQueryRBInfo);

        internal static int ShQueryRbInfoSize =>
            IntPtr.Size == 8 ? Marshal.SizeOf(typeof(SHQUERYRBINFO64)) : Marshal.SizeOf(typeof(SHQUERYRBINFO32));

        private static bool TryQueryRecycleBin(string root, out long bytes, out long items)
        {
            bytes = 0; items = 0;
            try
            {
                if (IntPtr.Size == 8)
                {
                    var rb = new SHQUERYRBINFO64 { cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO64)) };
                    if (SHQueryRecycleBin64(root, ref rb) != 0) return false;
                    bytes = rb.i64Size; items = rb.i64NumItems;
                }
                else
                {
                    var rb = new SHQUERYRBINFO32 { cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO32)) };
                    if (SHQueryRecycleBin32(root, ref rb) != 0) return false;
                    bytes = rb.i64Size; items = rb.i64NumItems;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Windows default Recycle Bin size when no per-volume MaxCapacity is stored: ~5% of the volume
        /// (newer builds use 5–10%; we use the low end so the pre-check never under-estimates the risk).
        /// </summary>
        internal static long DefaultRecycleCapacityBytes(string volumeRoot)
        {
            // M5: DriveInfo only knows drive letters; a volume mounted in a folder (C:\Mount\Data\) would be
            // measured as C:. GetDiskFreeSpaceEx measures the volume the path really belongs to.
            try
            {
                string root = (volumeRoot ?? "").EndsWith(@"\", StringComparison.Ordinal) ? volumeRoot : volumeRoot + @"\";
                if (GetDiskFreeSpaceExW(root, out _, out ulong total, out _) && total > 0) return (long)(total / 20);
            }
            catch { }
            try
            {
                var di = new DriveInfo(volumeRoot);
                if (di.IsReady && di.TotalSize > 0) return di.TotalSize / 20;
            }
            catch { }
            return 0;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName, out ulong lpFreeBytesAvailable, out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);

        /// <summary>
        /// Verifies BEFORE calling IFileOperation that the target volume supports the Recycle Bin,
        /// NoRecycleFiles policy is not set, NukeOnDelete is 0, and itemSizeBytes fits within MaxCapacity.
        /// Also warns when recycling would push older items out of the Recycle Bin (v10 #18 & #19).
        /// </summary>
        public static RecyclePrecheckResult CheckRecycleBinAvailable(string canonicalPath, long itemSizeBytes)
        {
            var res = new RecyclePrecheckResult();
            if (string.IsNullOrWhiteSpace(canonicalPath))
            {
                res.BlockReason = L.T("パスが空です。");
                return res;
            }
            if (itemSizeBytes < 0)
            {
                res.BlockReason = L.T("サイズを確認できなかったため、完全削除を防ぐためごみ箱への移動を中止しました。");
                return res;
            }

            if (canonicalPath.Length >= 260)
            {
                res.BlockReason = L.T("パスが 260 文字以上のため Windows ごみ箱 (IFileOperation) で処理できません。");
                return res;
            }

            // 1. Check Group Policy NoRecycleFiles (HKCU and HKLM)
            if (ReadDwordPolicy(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoRecycleFiles") == 1 ||
                ReadDwordPolicy(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoRecycleFiles") == 1)
            {
                res.BlockReason = L.T("Windows ポリシー (NoRecycleFiles) によりごみ箱が無効化されているため削除できません。");
                return res;
            }

            if (!Win32Native.TryGetVolumeGuid(canonicalPath, out string volGuid, out string volMount))
            {
                res.BlockReason = L.T("ボリュームを特定できないためごみ箱へ移動できません。");
                return res;
            }

            // 2. Refuse removable / non-NTFS drives where Recycle Bin is typically unsupported or silently permanent
            DriveType dt = Win32Native.GetDriveTypeForRoot(volMount);
            string fs = Win32Native.GetFileSystemName(volMount);
            bool isNtfsOrRefs = string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase);
            if (dt != DriveType.Fixed || !isNtfsOrRefs)
            {
                res.BlockReason = L.F("ごみ箱非対応ドライブ ({0} / {1} / {2}) のため、完全削除を防ぐため中止しました。", volMount, fs, dt);
                return res;
            }

            // 3. Check per-volume BitBucket registry settings (NukeOnDelete & MaxCapacity in MB)
            string guidBraced = ExtractBracedGuid(volGuid);
            long maxCapBytes = -1;
            bool capacityStoredZero = false;   // M5
            if (!string.IsNullOrEmpty(guidBraced))
            {
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{guidBraced}"))
                    {
                        if (key != null)
                        {
                            object nuke = key.GetValue("NukeOnDelete");
                            if (nuke is int n && n != 0)
                            {
                                res.BlockReason = L.F("ドライブ {0} のごみ箱設定が「ごみ箱に移動しないで今すぐ削除」になっているため中止しました。", volMount);
                                return res;
                            }
                            object capMb = key.GetValue("MaxCapacity");
                            if (capMb is int mb && mb > 0)
                                maxCapBytes = (long)mb * 1024L * 1024L;
                            else if (capMb is int mb0 && mb0 == 0)
                                capacityStoredZero = true;
                        }
                    }
                }
                catch { }
            }

            // Query current Recycle Bin usage on this volume
            if (TryQueryRecycleBin(volMount, out long binBytes, out _))
                res.CurrentBinBytes = binBytes;

            // No stored MaxCapacity (key never created until the user opens Recycle Bin properties):
            // fall back to the Windows default instead of skipping the capacity check entirely.
            // M5: MaxCapacity stored as 0 means "no room": every file would be deleted for good. Only a missing
            // value falls back to the Windows default.
            if (capacityStoredZero)
            {
                res.BlockReason = L.F("ドライブ {0} のごみ箱の最大サイズが 0 に設定されているため、完全削除を防ぐため中止しました。", volMount);
                return res;
            }
            if (maxCapBytes <= 0)
                maxCapBytes = DefaultRecycleCapacityBytes(volMount);
            if (maxCapBytes <= 0)
            {
                res.BlockReason = L.F("ドライブ {0} のごみ箱容量を確認できないため、完全削除を防ぐため中止しました。", volMount);
                return res;
            }

            {
                res.MaxCapacityBytes = maxCapBytes;
                if (itemSizeBytes > maxCapBytes)
                {
                    res.BlockReason = L.F("ファイルサイズ ({0:N0} MB) がごみ箱上限 ({1:N0} MB) を超えるため、完全削除を防ぐため中止しました。", itemSizeBytes / (1024 * 1024), maxCapBytes / (1024 * 1024));
                    return res;
                }
                if (res.CurrentBinBytes + itemSizeBytes > maxCapBytes)
                    res.MayEvictOlderItems = true;
            }

            res.Allowed = true;
            return res;
        }

        private static int ReadDwordPolicy(RegistryKey hive, string subKey, string name)
        {
            try
            {
                using (var k = hive.OpenSubKey(subKey))
                {
                    if (k?.GetValue(name) is int v) return v;
                }
            }
            catch { }
            return 0;
        }

        private static string ExtractBracedGuid(string volumeGuid)
        {
            if (string.IsNullOrEmpty(volumeGuid)) return null;
            int a = volumeGuid.IndexOf('{');
            int b = volumeGuid.IndexOf('}');
            return a >= 0 && b > a ? volumeGuid.Substring(a, b - a + 1) : null;
        }

        // ---- Dedicated-STA COM IFileOperation + IFileOperationProgressSink::PostDeleteItem

        private const uint FOF_NOCONFIRMATION = 0x0010;
        private const uint FOF_ALLOWUNDO = 0x0040;
        private const uint FOF_SILENT = 0x0004;
        private const uint FOF_NOERRORUI = 0x0400;
        private const uint FOFX_RECYCLEONDELETE = 0x00080000;
        private const uint FOF_WANTNUKEWARNING = 0x4000;
        private const uint FOF_NO_UI = FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI;
        private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x0080;
        private const int E_ABORT = unchecked((int)0x80004004);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [ComImport]
        [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid bhid, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            [PreserveSig] int GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [ComImport]
        [Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperationProgressSink
        {
            [PreserveSig] int StartOperations();
            [PreserveSig] int FinishOperations(int hrResult);
            [PreserveSig] int PreRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrRename, IShellItem psiNewlyCreated);
            [PreserveSig] int PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrMove, IShellItem psiNewlyCreated);
            [PreserveSig] int PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrCopy, IShellItem psiNewlyCreated);
            [PreserveSig] int PreDeleteItem(uint dwFlags, IShellItem psiItem);
            [PreserveSig] int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem psiNewlyCreated);
            [PreserveSig] int PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem psiNewItem);
            [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
            [PreserveSig] int ResetTimer();
            [PreserveSig] int PauseTimer();
            [PreserveSig] int ResumeTimer();
        }

        [ComImport]
        [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation
        {
            [PreserveSig] int Advise(IFileOperationProgressSink pfops, out uint pdwCookie);
            [PreserveSig] int Unadvise(uint dwCookie);
            [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
            [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
            [PreserveSig] int SetProgressDialog(IntPtr popd);
            [PreserveSig] int SetProperties(IntPtr pproparray);
            [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);
            [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
            [PreserveSig] int ApplyPropertiesToItems(IntPtr punkItems);
            [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IFileOperationProgressSink pfopsItem);
            [PreserveSig] int RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
            [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IFileOperationProgressSink pfopsItem);
            [PreserveSig] int MoveItems(IntPtr punkItems, IShellItem psiDestinationFolder);
            [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IFileOperationProgressSink pfopsItem);
            [PreserveSig] int CopyItems(IntPtr punkItems, IShellItem psiDestinationFolder);
            [PreserveSig] int DeleteItem(IShellItem psiItem, IFileOperationProgressSink pfopsItem);
            [PreserveSig] int DeleteItems(IntPtr punkItems);
            [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, IFileOperationProgressSink pfopsItem);
            [PreserveSig] int PerformOperations();
            [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
        }

        private sealed class RecycleVerifySink : IFileOperationProgressSink
        {
            private const uint SIGDN_FILESYSPATH = 0x80058000;
            public bool GotPostDelete { get; private set; }
            public int DeleteHr { get; private set; }
            public bool LandedInRecycleBin { get; private set; }
            public string RecycledPath { get; private set; }

            public int StartOperations() => 0;
            public int FinishOperations(int hrResult) => 0;
            public int PreRenameItem(uint f, IShellItem i, string n) => 0;
            public int PostRenameItem(uint f, IShellItem i, string n, int hr, IShellItem c) => 0;
            public int PreMoveItem(uint f, IShellItem i, IShellItem d, string n) => 0;
            public int PostMoveItem(uint f, IShellItem i, IShellItem d, string n, int hr, IShellItem c) => 0;
            public int PreCopyItem(uint f, IShellItem i, IShellItem d, string n) => 0;
            public int PostCopyItem(uint f, IShellItem i, IShellItem d, string n, int hr, IShellItem c) => 0;
            public bool GotPreDelete { get; private set; }
            public bool VetoedPermanentDelete { get; private set; }

            // If the shell is NOT going to recycle this item (too big, unsupported volume, policy), it calls
            // PreDeleteItem without TSF_DELETE_RECYCLE_IF_POSSIBLE. Returning a failure HRESULT cancels the
            // delete, so the item is never destroyed silently.
            public int PreDeleteItem(uint dwFlags, IShellItem i)
            {
                GotPreDelete = true;
                if ((dwFlags & TSF_DELETE_RECYCLE_IF_POSSIBLE) == 0)
                {
                    VetoedPermanentDelete = true;
                    return E_ABORT;
                }
                return 0;
            }

            public int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem psiNewlyCreated)
            {
                GotPostDelete = true;
                DeleteHr = hrDelete;
                if (hrDelete >= 0 && psiNewlyCreated != null)
                {
                    LandedInRecycleBin = true;
                    try
                    {
                        if (psiNewlyCreated.GetDisplayName(SIGDN_FILESYSPATH, out string p) == 0)
                            RecycledPath = p;
                    }
                    catch { }
                }
                return 0;
            }

            public int PreNewItem(uint f, IShellItem d, string n) => 0;
            public int PostNewItem(uint f, IShellItem d, string n, string t, uint a, int hr, IShellItem c) => 0;
            public int UpdateProgress(uint tot, uint cur) => 0;
            public int ResetTimer() => 0;
            public int PauseTimer() => 0;
            public int ResumeTimer() => 0;
        }

        /// <summary>
        /// Sends a single file or folder to the Windows Recycle Bin on a dedicated STA thread using
        /// IFileOperation (FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOF_NO_UI). Verifies via
        /// PostDeleteItem that the item actually landed in the Recycle Bin (v10 #18).
        /// </summary>
        public static RecycleOutcome SendToRecycleBinVerified(string canonicalPath)
        {
            var outcome = new RecycleOutcome();
            var thread = new Thread(() =>
            {
                IFileOperation fileOp = null;
                IShellItem item = null;
                uint cookie = 0;
                try
                {
                    var clsid = new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"); // CLSID_FileOperation
                    Type t = Type.GetTypeFromCLSID(clsid);
                    fileOp = (IFileOperation)Activator.CreateInstance(t);
                    var sink = new RecycleVerifySink();
                    fileOp.Advise(sink, out cookie);
                    // FOF_WANTNUKEWARNING: if something still slips past the PreDeleteItem veto, the shell asks
                    // instead of permanently deleting silently (it overrides FOF_NOCONFIRMATION for this case only).
                    fileOp.SetOperationFlags(FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOF_NO_UI | FOF_WANTNUKEWARNING);

                    var iidShellItem = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                    int hrCreate = SHCreateItemFromParsingName(canonicalPath, IntPtr.Zero, iidShellItem, out item);
                    if (hrCreate < 0 || item == null)
                    {
                        outcome.Error = $"SHCreateItemFromParsingName failed (0x{hrCreate:X8})";
                        return;
                    }

                    int hrDel = fileOp.DeleteItem(item, null);
                    if (hrDel < 0)
                    {
                        outcome.Error = $"DeleteItem failed (0x{hrDel:X8})";
                        return;
                    }

                    int hrPerf = fileOp.PerformOperations();
                    bool aborted = false;
                    try { fileOp.GetAnyOperationsAborted(out aborted); } catch { }
                    bool stillExists = File.Exists(canonicalPath) || Directory.Exists(canonicalPath);

                    if (sink.VetoedPermanentDelete)
                    {
                        outcome.Error = L.T("Windows がこの項目をごみ箱ではなく完全削除しようとしたため、削除を中止しました（ごみ箱の容量不足またはごみ箱非対応の場所）。");
                        return;
                    }
                    if (sink.GotPostDelete && sink.DeleteHr >= 0 && !sink.LandedInRecycleBin && !stillExists)
                    {
                        outcome.PermanentDeleteDetected = true;
                        outcome.Error = L.T("ごみ箱へ移動されず完全削除が検出されたため、残りの処理を即座に中止しました。");
                        return;
                    }
                    if (hrPerf < 0)
                    {
                        outcome.Error = $"IFileOperation.PerformOperations failed (0x{hrPerf:X8})";
                        return;
                    }
                    if (aborted)
                    {
                        outcome.Error = L.T("ごみ箱への移動が中止されました。");
                        return;
                    }
                    if (!sink.GotPostDelete)
                    {
                        outcome.Error = stillExists
                            ? L.T("ごみ箱への移動が行われませんでした（Windows から完了通知がありません）。")
                            : L.T("ごみ箱への移動を確認できませんでした（Windows から完了通知がありません）。ごみ箱を確認してください。");
                        if (!stillExists) outcome.PermanentDeleteDetected = true; // gone without a verified recycle: stop the batch
                        return;
                    }
                    if (sink.DeleteHr < 0)
                    {
                        outcome.Error = L.F("ごみ箱への移動に失敗しました (0x{0:X8})。", sink.DeleteHr);
                        return;
                    }
                    if (stillExists)
                    {
                        outcome.Error = L.T("ごみ箱への移動後も元の項目が残っています。");
                        return;
                    }

                    outcome.Recycled = true;
                    outcome.RecycledItemPath = sink.RecycledPath;
                }
                catch (Exception ex)
                {
                    outcome.Error = ex.Message;
                }
                finally
                {
                    if (fileOp != null && cookie != 0) { try { fileOp.Unadvise(cookie); } catch { } }
                    if (item != null) { try { Marshal.ReleaseComObject(item); } catch { } }
                    if (fileOp != null) { try { Marshal.ReleaseComObject(fileOp); } catch { } }
                }
            })
            {
                IsBackground = true,
                Name = "LocalFiles.IFileOperation.STA",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return outcome;
        }

        // ---- Mark of the Web (Zone.Identifier Alternate Data Stream)

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ_WRITE = 0x00000003;
        private const uint OPEN_EXISTING = 3;
        private const uint CREATE_ALWAYS = 2;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        // The added name counts for the length limit too.
        private static string ZonePath(string filePath) => Win32Native.ToLongPath(filePath + ":Zone.Identifier");

        public static byte[] ReadZoneIdentifier(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            try
            {
                using (var h = CreateFileW(ZonePath(filePath), GENERIC_READ, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) return null;
                    using (var fs = new FileStream(h, FileAccess.Read))
                    using (var ms = new MemoryStream())
                    {
                        fs.CopyTo(ms);
                        return ms.Length > 0 ? ms.ToArray() : null;
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        public static void WriteZoneIdentifier(string filePath, byte[] zoneBytes)
        {
            if (string.IsNullOrWhiteSpace(filePath) || zoneBytes == null || zoneBytes.Length == 0) return;
            try
            {
                using (var h = CreateFileW(ZonePath(filePath), GENERIC_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, CREATE_ALWAYS, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) return;
                    using (var fs = new FileStream(h, FileAccess.Write))
                    {
                        fs.Write(zoneBytes, 0, zoneBytes.Length);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Checks whether an .xlsx actually contains external workbook links (xl/externalLinks/)
        /// or a .dxf contains external XREF definitions (v10 #21: avoids noisy warnings on plain Excel files!).
        /// </summary>
        public static bool HasRealExternalLinks(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
            if (Win32Native.IsLiveCloudOnly(filePath)) return false;
            string ext = Path.GetExtension(filePath);
            try
            {
                if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase))
                {
                    using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            if (entry.FullName.StartsWith("xl/externalLinks/", StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                    }
                }
                else if (ext.Equals(".dxf", StringComparison.OrdinalIgnoreCase))
                {
                    using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.ASCII))
                        return DxfHasXrefBlock(sr);
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// ASCII DXF is a sequence of (group code, value) line pairs. An external reference is a BLOCK entity
        /// in the BLOCKS section whose group-70 flags have bit 4 (0x04, "xref") set. Plain text containing the
        /// word "XREF" (layer names, comments, MTEXT) no longer triggers a warning.
        /// </summary>
        internal static bool DxfHasXrefBlock(TextReader sr)
        {
            const int MaxPairs = 2_000_000;
            bool inBlocks = false, inBlock = false;
            string section = null;
            bool expectSectionName = false;
            for (int pairs = 0; pairs < MaxPairs; pairs++)
            {
                string codeLine = sr.ReadLine();
                string value = sr.ReadLine();
                if (codeLine == null || value == null) break;
                if (!int.TryParse(codeLine.Trim(), out int code)) continue;
                value = value.Trim();

                if (code == 0)
                {
                    inBlock = false;
                    if (value == "SECTION") { expectSectionName = true; continue; }
                    if (value == "ENDSEC") { inBlocks = false; section = null; continue; }
                    if (value == "EOF") break;
                    if (inBlocks && value == "BLOCK") inBlock = true;
                    continue;
                }
                if (expectSectionName && code == 2)
                {
                    section = value;
                    inBlocks = section == "BLOCKS";
                    expectSectionName = false;
                    continue;
                }
                if (inBlock && code == 70 && int.TryParse(value, out int flags) && (flags & 0x04) != 0)
                    return true;
                if (section == "ENTITIES" || section == "OBJECTS") break; // BLOCKS precedes these
            }
            return false;
        }

        // ---- Direct MoveFileEx (case-only directory rename; .NET Framework Directory.Move refuses it)

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExNative(string lpExistingFileName, string lpNewFileName, uint dwFlags);

        /// <summary>Renames a file or directory without replacing an existing target. Supports case-only renames.</summary>
        public static void MovePathNoReplace(string src, string dst)
        {
            if (!MoveFileExNative(Win32Native.ToLongPath(src), Win32Native.ToLongPath(dst), 0))
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException(L.F("名前変更に失敗しました: {0} → {1} (Win32 {2})", Path.GetFileName(src), Path.GetFileName(dst), err), unchecked((int)0x80070000 | err));
            }
        }
    }
}
