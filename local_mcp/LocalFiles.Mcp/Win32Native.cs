using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LocalFiles.Mcp
{
    internal sealed class MountedVolumeInfo
    {
        public string VolumeGuid { get; set; }     // e.g. \\?\Volume{...}\
        public string MountPath { get; set; }      // e.g. C:\ or C:\Data\
        public string FileSystem { get; set; }     // NTFS, ReFS, FAT32, exFAT, ...
        public DriveType DriveType { get; set; }
        public bool IsNtfsOrRefs =>
            string.Equals(FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(FileSystem, "ReFS", StringComparison.OrdinalIgnoreCase);
        public bool IsRefs =>
            string.Equals(FileSystem, "ReFS", StringComparison.OrdinalIgnoreCase);
    }

    internal struct FastDirEntry
    {
        public string Name;
        public uint Attributes;
        public uint ReparseTag;
        public long SizeBytes;
        public long AllocBytes;
        public long CreatedUtcMs;
        public long ModifiedUtcMs;
        public byte[] FileId; // 8 bytes on NTFS, 16 bytes on ReFS, null on FAT32/exFAT

        public bool IsDirectory => (Attributes & Win32Native.FILE_ATTRIBUTE_DIRECTORY) != 0;
        public bool IsReparsePoint => (Attributes & Win32Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        public bool IsHiddenOrSystem => (Attributes & (Win32Native.FILE_ATTRIBUTE_HIDDEN | Win32Native.FILE_ATTRIBUTE_SYSTEM)) != 0;
        public bool IsCloudOnly => Win32Native.IsCloudOnlyAttributes(Attributes);
    }

    /// <summary>
    /// Win32 P/Invoke helpers for fast, hydration-safe directory enumeration, reparse-tag
    /// inspection, canonical handle-based path resolution, volume GUIDs, WSL case sensitivity,
    /// Known Folder lookup, and unprivileged USN journal probing.
    /// </summary>
    internal static class Win32Native
    {
        public const uint FILE_ATTRIBUTE_READONLY = 0x00000001;
        public const uint FILE_ATTRIBUTE_HIDDEN = 0x00000002;
        public const uint FILE_ATTRIBUTE_SYSTEM = 0x00000004;
        public const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
        public const uint FILE_ATTRIBUTE_OFFLINE = 0x00001000;
        public const uint FILE_ATTRIBUTE_RECALL_ON_OPEN = 0x00040000;
        public const uint FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000;
        public const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;

        public const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
        public const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;
        public const uint IO_REPARSE_TAG_DEDUP = 0x80000013;
        public const uint IO_REPARSE_TAG_APPEXECLINK = 0x8000001B;

        private const uint FILE_SHARE_ALL = 0x00000001 | 0x00000002 | 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        private const uint FILE_LIST_DIRECTORY = 0x00000001;
        private const uint FILE_READ_ATTRIBUTES = 0x00000080;
        private const uint VOLUME_NAME_DOS = 0x0;

        private const int FileIdBothDirectoryInfo = 10;
        private const int FileIdBothDirectoryRestartInfo = 11;
        private const int FileIdExtdDirectoryInfo = 19;
        private const int FileIdExtdDirectoryRestartInfo = 20;
        private const int FileCaseSensitiveInfo = 23;

        private const int ERROR_NO_MORE_FILES = 18;
        private const int ERROR_HANDLE_EOF = 38;
        private const int ERROR_MORE_DATA = 234;
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;
        public const int ERROR_ACCESS_DENIED = 5;
        private const int FileIdInfoClass = 18;

        public const uint PROCESS_MODE_BACKGROUND_BEGIN = 0x00100000;
        public const uint PROCESS_MODE_BACKGROUND_END = 0x00200000;

        // Known Folder GUIDs
        public static readonly Guid FOLDERID_Profile = new Guid("5E6C858F-0E22-4760-9AFE-EA3317B67173");
        public static readonly Guid FOLDERID_Desktop = new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
        public static readonly Guid FOLDERID_Documents = new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7");
        public static readonly Guid FOLDERID_Downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        public static readonly Guid FOLDERID_Pictures = new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB");
        public static readonly Guid FOLDERID_Videos = new Guid("18989B1D-99B5-455B-841C-AB7C74E4DDFC");
        public static readonly Guid FOLDERID_Music = new Guid("4BD8D571-6D19-48D3-BE97-422220080E43");
        public static readonly Guid FOLDERID_SkyDrive = new Guid("A52BBA46-E9E1-435F-B3D9-28DAA648C0F6");
        public static readonly Guid FOLDERID_SavedGames = new Guid("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4");
        public static readonly Guid FOLDERID_Screenshots = new Guid("B7BEDE81-DF94-4682-A7D8-57A52620B86F");
        public static readonly Guid FOLDERID_CameraRoll = new Guid("AB5FB87B-7CE2-4F83-915D-550846C9537B");

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathNameW(
            string lpszShortPath,
            StringBuilder lpszLongPath,
            uint cchBuffer);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributesW(string lpFileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(
            SafeFileHandle hFile,
            int fileInformationClass,
            IntPtr lpFileInformation,
            uint dwBufferSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumePathNameW(
            string lpszFileName,
            StringBuilder lpszVolumePathName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeNameForVolumeMountPointW(
            string lpszVolumeMountPoint,
            StringBuilder lpszVolumeName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstVolumeW(StringBuilder lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextVolumeW(IntPtr hFindVolume, StringBuilder lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindVolumeClose(IntPtr hFindVolume);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumePathNamesForVolumeNameW(
            string lpszVolumeName,
            char[] lpszVolumePathNames,
            uint cchBufferLength,
            out uint lpcchReturnLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformationW(
            string lpRootPathName,
            StringBuilder lpVolumeNameBuffer,
            int nVolumeNameSize,
            out uint lpVolumeSerialNumber,
            out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags,
            StringBuilder lpFileSystemNameBuffer,
            int nFileSystemNameSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetDriveTypeW(string lpRootPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetKnownFolderPath(
            [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
            uint dwFlags,
            IntPtr hToken,
            out IntPtr ppszPath);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        /// <summary>
        /// Fail-closed reparse-tag allowlist (v10):
        /// Walk ONLY Cloud Files placeholders (OneDrive/Dropbox/Google Drive: 0x9000001A..0x9000F01A)
        /// and NTFS Data Deduplication (0x80000013). Skip ALL other reparse tags (symlinks,
        /// junctions/mount points, app execution aliases, WSL LX_SYMLINK, AF_UNIX, ProjFS, unknown).
        /// </summary>
        public static bool IsAllowedWalkReparseTag(uint tag)
        {
            // 0 = the tag of a link could not be read: callers ask only about reparse points, so this is never a plain file.
            if (tag == IO_REPARSE_TAG_DEDUP) return true;
            // Microsoft Cloud Files tags: 0x9000001A through 0x9000F01A (mask out bits 12..15)
            if ((tag & 0xFFFF0FFF) == 0x9000001A) return true;
            return false;
        }

        public static bool IsCloudReparseTag(uint tag) =>
            tag != 0 && (tag & 0xFFFF0FFF) == 0x9000001A;

        public static bool IsCloudOnlyAttributes(uint attrs) =>
            attrs != INVALID_FILE_ATTRIBUTES &&
            (attrs & (FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | FILE_ATTRIBUTE_RECALL_ON_OPEN)) != 0;

        public static uint GetLiveFileAttributes(string path)
        {
            if (string.IsNullOrEmpty(path)) return INVALID_FILE_ATTRIBUTES;
            return GetFileAttributesW(ToLongPath(path));
        }

        public static bool IsLiveCloudOnly(string path) =>
            IsCloudOnlyAttributes(GetLiveFileAttributes(path));

        public static string ToLongPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
                return path;
            if (path.Length >= 248 && path.Length >= 3 && path[1] == ':' && path[2] == '\\')
                return @"\\?\" + path;
            return path;
        }

        public static string GetKnownFolderPath(Guid folderId)
        {
            IntPtr pPath = IntPtr.Zero;
            try
            {
                int hr = SHGetKnownFolderPath(folderId, 0, IntPtr.Zero, out pPath);
                if (hr == 0 && pPath != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pPath);
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (pPath != IntPtr.Zero) Marshal.FreeCoTaskMem(pPath);
            }
        }

        /// <summary>
        /// Resolves the canonical final path of an existing file or folder via GetFinalPathNameByHandle
        /// opened with zero access, all sharing, BACKUP_SEMANTICS and OPEN_REPARSE_POINT (so it works
        /// on locked files/folders and never hydrates OneDrive cloud placeholders). Also returns the
        /// live attributes and reparse tag if it is a reparse point.
        /// </summary>
        public static bool TryGetCanonicalFinalPath(string path, out string finalPath, out uint reparseTag, out bool isReparsePoint)
        {
            finalPath = null;
            reparseTag = 0;
            isReparsePoint = false;
            if (string.IsNullOrWhiteSpace(path)) return false;

            string openPath = ToLongPath(path);
            uint attrs = GetFileAttributesW(openPath);
            if (attrs == INVALID_FILE_ATTRIBUTES) return false;
            isReparsePoint = (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;

            // Step 1: inspect reparse tag without traversing (OPEN_REPARSE_POINT, access=0)
            if (isReparsePoint)
            {
                reparseTag = TryReadReparseTag(openPath);
            }

            // Step 2: resolve final path. For non-cloud reparse points (symlinks/junctions), resolve
            // the target (without OPEN_REPARSE_POINT) so PathGuard sees if a junction points into System32!
            // For cloud placeholders, keep OPEN_REPARSE_POINT so we NEVER hydrate the file!
            uint flags = FILE_FLAG_BACKUP_SEMANTICS;
            if (isReparsePoint && IsCloudReparseTag(reparseTag))
                flags |= FILE_FLAG_OPEN_REPARSE_POINT;

            using (var handle = CreateFileW(openPath, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, flags, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    // H3: a broken/unreachable symlink or junction must not resolve to its own (unchecked) link path.
                    if (isReparsePoint && !IsCloudReparseTag(reparseTag)) return false;
                    // Fallback: try with OPEN_REPARSE_POINT if target is broken/inaccessible
                    using (var h2 = CreateFileW(openPath, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
                        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
                    {
                        if (h2.IsInvalid) return false;
                        finalPath = ReadFinalPath(h2);
                        return !string.IsNullOrEmpty(finalPath);
                    }
                }
                finalPath = ReadFinalPath(handle);
                return !string.IsNullOrEmpty(finalPath);
            }
        }

        private static string ReadFinalPath(SafeFileHandle handle)
        {
            var sb = new StringBuilder(512);
            uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
            if (len == 0) return null;
            if (len >= sb.Capacity)
            {
                sb = new StringBuilder((int)len + 2);
                len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                if (len == 0) return null;
            }
            string raw = sb.ToString();
            if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + raw.Substring(8);
            if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
                return raw.Substring(4);
            return raw;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILE_ATTRIBUTE_TAG_INFO
        {
            public uint FileAttributes;
            public uint ReparseTag;
        }

        private const int FileAttributeTagInfo = 9;

        private static uint TryReadReparseTag(string openPath)
        {
            using (var h = CreateFileW(openPath, FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (h.IsInvalid) return 0;
                int sz = Marshal.SizeOf(typeof(FILE_ATTRIBUTE_TAG_INFO));
                IntPtr ptr = Marshal.AllocHGlobal(sz);
                try
                {
                    if (GetFileInformationByHandleEx(h, FileAttributeTagInfo, ptr, (uint)sz))
                    {
                        var info = Marshal.PtrToStructure<FILE_ATTRIBUTE_TAG_INFO>(ptr);
                        return info.ReparseTag;
                    }
                    return 0;
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
        }

        public static string ExpandShortPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            var sb = new StringBuilder(512);
            uint len = GetLongPathNameW(ToLongPath(path), sb, (uint)sb.Capacity);
            if (len == 0) return path;
            if (len >= sb.Capacity)
            {
                sb = new StringBuilder((int)len + 2);
                len = GetLongPathNameW(ToLongPath(path), sb, (uint)sb.Capacity);
                if (len == 0) return path;
            }
            string s = sb.ToString();
            return s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s.Substring(4) : s;
        }

        /// <summary>
        /// Returns true if the directory has WSL per-directory case sensitivity enabled.
        /// </summary>
        public static bool IsDirectoryCaseSensitive(string dirPath)
        {
            using (var h = CreateFileW(ToLongPath(dirPath), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero,
                OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                IntPtr ptr = Marshal.AllocHGlobal(4);
                try
                {
                    if (GetFileInformationByHandleEx(h, FileCaseSensitiveInfo, ptr, 4))
                    {
                        uint flags = (uint)Marshal.ReadInt32(ptr);
                        return (flags & 1) != 0; // FILE_CS_FLAG_CASE_SENSITIVE_DIR
                    }
                    return false;
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
        }

        private static bool TryQueryCaseSensitive(SafeFileHandle h, out bool caseSensitive)
        {
            caseSensitive = false;
            IntPtr ptr = Marshal.AllocHGlobal(4);
            try
            {
                if (!GetFileInformationByHandleEx(h, FileCaseSensitiveInfo, ptr, 4)) return false;
                caseSensitive = (((uint)Marshal.ReadInt32(ptr)) & 1) != 0;
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        /// <summary>
        /// Reads the reparse tag of a path without following it (0 when not a reparse point or on error).
        /// </summary>
        public static uint GetReparseTag(string path)
        {
            if (string.IsNullOrEmpty(path)) return 0;
            return TryReadReparseTag(ToLongPath(path));
        }

        /// <summary>
        /// Reads the NTFS (64-bit, matches FileIdBothDirectoryInfo) or ReFS (128-bit, matches
        /// FileIdExtdDirectoryInfo) file ID through a zero-data-access handle opened with
        /// OPEN_REPARSE_POINT, so cloud placeholders are NEVER hydrated. Returns false on FAT/exFAT
        /// callers should not ask (position-based IDs are unstable there).
        /// </summary>
        public static bool TryGetFileIdBlob(string path, bool isRefs, out byte[] fileId)
        {
            fileId = null;
            if (string.IsNullOrEmpty(path)) return false;
            using (var h = CreateFileW(ToLongPath(path), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                const int sz = 24; // FILE_ID_INFO: ULONGLONG VolumeSerialNumber + FILE_ID_128 FileId
                IntPtr ptr = Marshal.AllocHGlobal(sz);
                try
                {
                    if (!GetFileInformationByHandleEx(h, FileIdInfoClass, ptr, sz)) return false;
                    byte[] id = new byte[16];
                    Marshal.Copy(IntPtr.Add(ptr, 8), id, 0, 16);
                    if (isRefs)
                    {
                        fileId = id;
                    }
                    else
                    {
                        fileId = new byte[8];
                        Buffer.BlockCopy(id, 0, fileId, 0, 8); // NTFS 64-bit ID, little-endian like BitConverter.GetBytes(long)
                    }
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
        }

        public static bool TryGetVolumeGuid(string path, out string volumeGuid, out string volumeMountPath)
        {
            volumeGuid = null;
            volumeMountPath = null;
            if (string.IsNullOrWhiteSpace(path)) return false;

            // H21: 260+ character paths need the \\?\ form on net472.
            string query = path.Length >= 248 ? ToLongPath(path) : path;
            var mount = new StringBuilder(Math.Max(512, query.Length + 8));
            if (!GetVolumePathNameW(query, mount, (uint)mount.Capacity))
                return false;

            volumeMountPath = mount.ToString();
            if (volumeMountPath.StartsWith(@"\\?\", StringComparison.Ordinal) && volumeMountPath.Length > 5 && volumeMountPath[5] == ':')
                volumeMountPath = volumeMountPath.Substring(4);   // \\?\C:\ -> C:\
            if (!volumeMountPath.EndsWith(@"\", StringComparison.Ordinal))
                volumeMountPath += @"\";

            var guid = new StringBuilder(128);
            if (!GetVolumeNameForVolumeMountPointW(volumeMountPath, guid, (uint)guid.Capacity))
                return false;

            volumeGuid = guid.ToString();
            return !string.IsNullOrEmpty(volumeGuid);
        }

        public static string GetFileSystemName(string volumeMountRoot)
        {
            if (string.IsNullOrWhiteSpace(volumeMountRoot)) return string.Empty;
            string root = volumeMountRoot.EndsWith(@"\", StringComparison.Ordinal) ? volumeMountRoot : volumeMountRoot + @"\";
            var fs = new StringBuilder(64);
            var vol = new StringBuilder(260);
            if (GetVolumeInformationW(root, vol, vol.Capacity, out _, out _, out _, fs, fs.Capacity))
                return fs.ToString();
            return string.Empty;
        }

        public static DriveType GetDriveTypeForRoot(string rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) return DriveType.Unknown;
            string r = rootPath.EndsWith(@"\", StringComparison.Ordinal) ? rootPath : rootPath + @"\";
            return (DriveType)GetDriveTypeW(r);
        }

        /// <summary>
        /// Enumerates all mounted fixed local volumes (both drive letters AND folder-mounted
        /// volumes like C:\Data\), skipping unmounted system/recovery partitions (e.g. Windows RE tools).
        /// </summary>
        public static List<MountedVolumeInfo> EnumerateMountedFixedVolumes()
        {
            return EnumerateMountedLocalVolumes(includeRemovable: false);
        }

        /// <summary>
        /// Enumerates mounted local volumes (drive letters AND folder mounts). With
        /// <paramref name="includeRemovable"/>, DriveType.Removable volumes (USB sticks, SD cards) are included
        /// too, but only when media is present and a file system is readable (a locked BitLocker volume or an
        /// empty card reader reports no file system and is skipped as offline).
        /// </summary>
        public static List<MountedVolumeInfo> EnumerateMountedLocalVolumes(bool includeRemovable)
        {
            var result = new List<MountedVolumeInfo>();
            var volBuf = new StringBuilder(128);
            IntPtr hFind = FindFirstVolumeW(volBuf, (uint)volBuf.Capacity);
            if (hFind == IntPtr.Zero || hFind == new IntPtr(-1))
                return result;

            try
            {
                do
                {
                    string guid = volBuf.ToString();
                    var pathsBuf = new char[1024];
                    if (!GetVolumePathNamesForVolumeNameW(guid, pathsBuf, (uint)pathsBuf.Length, out uint retLen))
                    {
                        if (Marshal.GetLastWin32Error() == ERROR_MORE_DATA && retLen > 0)
                        {
                            pathsBuf = new char[retLen + 2];
                            if (!GetVolumePathNamesForVolumeNameW(guid, pathsBuf, (uint)pathsBuf.Length, out retLen))
                                continue;
                        }
                        else
                        {
                            continue;
                        }
                    }

                    // Multi-sz list of mount paths (empty for unmounted recovery partitions!)
                    int idx = 0;
                    while (idx < pathsBuf.Length && pathsBuf[idx] != '\0')
                    {
                        int end = Array.IndexOf(pathsBuf, '\0', idx);
                        if (end <= idx) break;
                        string mountPath = new string(pathsBuf, idx, end - idx);
                        idx = end + 1;

                        DriveType dt = GetDriveTypeForRoot(mountPath);
                        if (dt != DriveType.Fixed && !(includeRemovable && dt == DriveType.Removable)) continue;

                        string fs = GetFileSystemName(mountPath);
                        if (dt == DriveType.Removable && string.IsNullOrEmpty(fs)) continue; // no media / locked
                        result.Add(new MountedVolumeInfo
                        {
                            VolumeGuid = guid,
                            MountPath = mountPath.EndsWith(@"\", StringComparison.Ordinal) ? mountPath : mountPath + @"\",
                            FileSystem = fs,
                            DriveType = dt,
                        });
                    }
                }
                while (FindNextVolumeW(hFind, volBuf, (uint)volBuf.Capacity));
            }
            finally
            {
                FindVolumeClose(hFind);
            }
            return result;
        }

        public static long GetAllocationSize(string path, long fallbackLogicalSize)
        {
            uint low = GetCompressedFileSizeW(ToLongPath(path), out uint high);
            if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0)
                return fallbackLogicalSize;
            return ((long)high << 32) | low;
        }

        /// <summary>
        /// Enumerates a directory in one fast kernel pass using FileIdBothDirectoryInfo (NTFS)
        /// or FileIdExtdDirectoryInfo (ReFS 128-bit IDs). Reads name, size, allocation size,
        /// created/modified timestamps, attributes, reparse tag (from EaSize / ReparsePointTag),
        /// and FileId without opening child files or hydrating cloud placeholders.
        /// </summary>
        /// <summary>H21: fallback listing through System.IO for file systems without file-ID directory classes.</summary>
        private static bool TryManagedListing(string dirPath, List<FastDirEntry> entries)
        {
            try
            {
                foreach (var fsi in new DirectoryInfo(ToLongPath(dirPath)).EnumerateFileSystemInfos())
                {
                    // F4: one unreadable entry must not abort the whole listing, and a link keeps its real reparse
                    // tag (tag 0 counted as "allowed", so the fallback walked into symlinks / junctions).
                    try
                    {
                        long ToMs(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();
                        var attrs = fsi.Attributes;
                        uint tag = 0;
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            tag = GetReparseTag(fsi.FullName);
                            if (tag == 0) tag = 0xA000000C;   // tag unreadable: treat as a symlink (never walked)
                        }
                        long size = 0;
                        if (fsi is FileInfo fi) { try { size = fi.Length; } catch { size = 0; } }
                        entries.Add(new FastDirEntry
                        {
                            Name = fsi.Name,
                            Attributes = (uint)attrs,
                            ReparseTag = tag,
                            SizeBytes = size,
                            AllocBytes = size,
                            CreatedUtcMs = ToMs(fsi.CreationTimeUtc),
                            ModifiedUtcMs = ToMs(fsi.LastWriteTimeUtc),
                        });
                    }
                    catch { }
                }
                return true;
            }
            catch { return false; }
        }

        public static List<FastDirEntry> EnumerateDirectoryFast(string dirPath, bool isNtfsOrRefs, bool isRefs)
        {
            // Legacy behavior (used by executor / analysis code): never throws, returns an empty or
            // partial list on error. Index scans must use the overload that reports completeness!
            return EnumerateDirectoryFast(dirPath, isNtfsOrRefs, isRefs, out _, out _, out _);
        }

        /// <summary>
        /// Same as <see cref="EnumerateDirectoryFast(string,bool,bool)"/> but reports whether the listing is
        /// COMPLETE. <paramref name="complete"/> is false when the directory could not be opened (access denied,
        /// device not ready, delete pending, cloud provider not running, ...) or when the listing failed partway.
        /// A directory that has genuinely vanished (not found while its parent still exists) counts as complete
        /// (empty). <paramref name="caseSensitive"/> reports the WSL per-directory case-sensitivity flag.
        /// Never throws.
        /// </summary>
        public static List<FastDirEntry> EnumerateDirectoryFast(
            string dirPath, bool isNtfsOrRefs, bool isRefs,
            out bool complete, out int win32Error, out bool caseSensitive)
        {
            var entries = new List<FastDirEntry>();
            complete = false;
            win32Error = 0;
            caseSensitive = false;
            if (string.IsNullOrEmpty(dirPath)) return entries;

            using (var hDir = CreateFileW(
                ToLongPath(dirPath),
                FILE_LIST_DIRECTORY,
                FILE_SHARE_ALL,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero))
            {
                if (hDir.IsInvalid)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    if (win32Error == ERROR_FILE_NOT_FOUND || win32Error == ERROR_PATH_NOT_FOUND)
                    {
                        // Vanished between the parent listing and now? Only "complete" if the parent is still there
                        // (a disconnected USB drive / offline volume also reports PATH_NOT_FOUND!).
                        string parent = null;
                        try { parent = Path.GetDirectoryName(dirPath.TrimEnd('\\')); } catch { }
                        complete = GetLiveFileAttributes(dirPath) == INVALID_FILE_ATTRIBUTES &&
                                   !string.IsNullOrEmpty(parent) &&
                                   GetLiveFileAttributes(parent) != INVALID_FILE_ATTRIBUTES;
                    }
                    return entries;
                }

                caseSensitive = TryQueryCaseSensitive(hDir, out bool cs) ? cs : IsDirectoryCaseSensitive(dirPath);

                const int bufSize = 64 * 1024;
                IntPtr buf = Marshal.AllocHGlobal(bufSize);
                try
                {
                    bool first = true;
                    while (true)
                    {
                        int infoClass = isRefs
                            ? (first ? FileIdExtdDirectoryRestartInfo : FileIdExtdDirectoryInfo)
                            : (first ? FileIdBothDirectoryRestartInfo : FileIdBothDirectoryInfo);
                        bool wasFirst = first;
                        first = false;

                        if (!GetFileInformationByHandleEx(hDir, infoClass, buf, (uint)bufSize))
                        {
                            int err = Marshal.GetLastWin32Error();
                            // H21: virtual file systems (Google Drive, Box …) may not support the file-ID listing
                            // classes at all: fall back to a plain managed listing (no file IDs).
                            if (wasFirst && (err == 1 || err == 50 || err == 87 || err == 124))
                            {
                                complete = TryManagedListing(dirPath, entries);
                                if (!complete) win32Error = err;
                                break;
                            }
                            if (err == ERROR_NO_MORE_FILES || err == ERROR_HANDLE_EOF ||
                                (wasFirst && err == ERROR_FILE_NOT_FOUND))
                            {
                                complete = true; // normal end of listing
                            }
                            else
                            {
                                win32Error = err; // listing failed partway -> INCOMPLETE (never prune!)
                            }
                            break;
                        }

                        int offset = 0;
                        while (true)
                        {
                            IntPtr cur = IntPtr.Add(buf, offset);
                            int nextOffset = Marshal.ReadInt32(cur, 0);

                            if (isRefs)
                            {
                                // FILE_ID_EXTD_DIR_INFO layout (x64):
                                //  0: NextEntryOffset (4)
                                //  4: FileIndex (4)
                                //  8: CreationTime (8)
                                // 16: LastAccessTime (8)
                                // 24: LastWriteTime (8)
                                // 32: ChangeTime (8)
                                // 40: EndOfFile (8)
                                // 48: AllocationSize (8)
                                // 56: FileAttributes (4)
                                // 60: FileNameLength (4)
                                // 64: EaSize (4)
                                // 68: ReparsePointTag (4)
                                // 72: FileId (16 bytes)
                                // 88: FileName (WCHAR[])
                                long ctime = Marshal.ReadInt64(cur, 8);
                                long mtime = Marshal.ReadInt64(cur, 24);
                                long eof = Marshal.ReadInt64(cur, 40);
                                long alloc = Marshal.ReadInt64(cur, 48);
                                uint attrs = (uint)Marshal.ReadInt32(cur, 56);
                                int nameLenBytes = Marshal.ReadInt32(cur, 60);
                                uint reparseTag = (uint)Marshal.ReadInt32(cur, 68);
                                byte[] idBytes = new byte[16];
                                Marshal.Copy(IntPtr.Add(cur, 72), idBytes, 0, 16);
                                string name = Marshal.PtrToStringUni(IntPtr.Add(cur, 88), nameLenBytes / 2);

                                if (name != "." && name != "..")
                                {
                                    entries.Add(new FastDirEntry
                                    {
                                        Name = name,
                                        Attributes = attrs,
                                        ReparseTag = (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 ? reparseTag : 0,
                                        SizeBytes = eof,
                                        AllocBytes = alloc,
                                        CreatedUtcMs = FileTimeToUnixMs(ctime),
                                        ModifiedUtcMs = FileTimeToUnixMs(mtime),
                                        FileId = idBytes,
                                    });
                                }
                            }
                            else
                            {
                                // FILE_ID_BOTH_DIR_INFO layout (x64):
                                //  0: NextEntryOffset (4)
                                //  4: FileIndex (4)
                                //  8: CreationTime (8)
                                // 16: LastAccessTime (8)
                                // 24: LastWriteTime (8)
                                // 32: ChangeTime (8)
                                // 40: EndOfFile (8)
                                // 48: AllocationSize (8)
                                // 56: FileAttributes (4)
                                // 60: FileNameLength (4)
                                // 64: EaSize (4) -- holds ReparseTag when FILE_ATTRIBUTE_REPARSE_POINT is set!
                                // 68: ShortNameLength (1) + padding (1) + ShortName (24) + padding (2) = 28 -> 96
                                // 96: FileId (8)
                                // 104: FileName (WCHAR[])
                                long ctime = Marshal.ReadInt64(cur, 8);
                                long mtime = Marshal.ReadInt64(cur, 24);
                                long eof = Marshal.ReadInt64(cur, 40);
                                long alloc = Marshal.ReadInt64(cur, 48);
                                uint attrs = (uint)Marshal.ReadInt32(cur, 56);
                                int nameLenBytes = Marshal.ReadInt32(cur, 60);
                                uint eaOrTag = (uint)Marshal.ReadInt32(cur, 64);
                                long fileId64 = Marshal.ReadInt64(cur, 96);
                                string name = Marshal.PtrToStringUni(IntPtr.Add(cur, 104), nameLenBytes / 2);

                                if (name != "." && name != "..")
                                {
                                    entries.Add(new FastDirEntry
                                    {
                                        Name = name,
                                        Attributes = attrs,
                                        ReparseTag = (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 ? eaOrTag : 0,
                                        SizeBytes = eof,
                                        AllocBytes = alloc,
                                        CreatedUtcMs = FileTimeToUnixMs(ctime),
                                        ModifiedUtcMs = FileTimeToUnixMs(mtime),
                                        FileId = isNtfsOrRefs ? BitConverter.GetBytes(fileId64) : null,
                                    });
                                }
                            }

                            if (nextOffset == 0) break;
                            offset += nextOffset;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            return entries;
        }

        private static long FileTimeToUnixMs(long fileTime)
        {
            if (fileTime <= 0) return 0;
            try
            {
                return new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime)).ToUnixTimeMilliseconds();
            }
            catch
            {
                return 0;
            }
        }

        public const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
        // CTL_CODE(FILE_DEVICE_FILE_SYSTEM = 9, 234, METHOD_NEITHER = 3, FILE_ANY_ACCESS = 0)
        public const uint FSCTL_READ_UNPRIVILEGED_USN_JOURNAL = 0x000903AB;

        /// <summary>
        /// Phase 1 spike: tests whether FSCTL_READ_UNPRIVILEGED_USN_JOURNAL actually works on this volume
        /// WITHOUT Administrator rights. Opens the volume ROOT DIRECTORY (not the volume device, which needs
        /// admin), queries the journal ID with FSCTL_QUERY_USN_JOURNAL, then performs a real zero-wait
        /// FSCTL_READ_UNPRIVILEGED_USN_JOURNAL read starting at NextUsn. Returns true only if that read
        /// succeeds. Never throws. (The delta reader itself is not implemented; scans use the walk.)
        /// </summary>
        public static bool TryProbeUnprivilegedUsn(string volumeGuid, out ulong journalId, out long nextUsn)
        {
            journalId = 0;
            nextUsn = 0;
            if (string.IsNullOrWhiteSpace(volumeGuid)) return false;

            try
            {
                // \\?\Volume{GUID}\ (trailing backslash) opens the root directory of the volume.
                string rootDir = volumeGuid.EndsWith(@"\", StringComparison.Ordinal) ? volumeGuid : volumeGuid + @"\";
                using (var h = CreateFileW(rootDir, FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero))
                {
                    if (h.IsInvalid) return false;
                    IntPtr outBuf = Marshal.AllocHGlobal(4096);
                    IntPtr inBuf = Marshal.AllocHGlobal(40);
                    try
                    {
                        // USN_JOURNAL_DATA_V0/V1/V2: UsnJournalID(8) FirstUsn(8) NextUsn(8) ...
                        if (!DeviceIoControl(h, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, outBuf, 80, out uint ret, IntPtr.Zero) || ret < 24)
                            return false;
                        ulong jid = (ulong)Marshal.ReadInt64(outBuf, 0);
                        long next = Marshal.ReadInt64(outBuf, 16);

                        // READ_USN_JOURNAL_DATA_V0: StartUsn(8) ReasonMask(4) ReturnOnlyOnClose(4) Timeout(8) BytesToWaitFor(8) UsnJournalID(8)
                        Marshal.WriteInt64(inBuf, 0, next);
                        Marshal.WriteInt32(inBuf, 8, unchecked((int)0xFFFFFFFF));
                        Marshal.WriteInt32(inBuf, 12, 0);
                        Marshal.WriteInt64(inBuf, 16, 0);
                        Marshal.WriteInt64(inBuf, 24, 0); // BytesToWaitFor = 0 -> never blocks
                        Marshal.WriteInt64(inBuf, 32, unchecked((long)jid));
                        if (!DeviceIoControl(h, FSCTL_READ_UNPRIVILEGED_USN_JOURNAL, inBuf, 40, outBuf, 4096, out uint readRet, IntPtr.Zero) ||
                            readRet < 8)
                            return false;

                        journalId = jid;
                        nextUsn = next;
                        return true;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(inBuf);
                        Marshal.FreeHGlobal(outBuf);
                    }
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
