using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace LocalFiles.Mcp
{
    public enum CloudRootKind
    {
        None = 0,
        PersonalOneDrive = 1,
        BusinessOneDrive = 2,
        SharePointShortcut = 3,
        VirtualCloudDrive = 4,
    }

    /// <summary>
    /// Replaces paths inside privatePaths (or hardlinks into them) with stable per-snapshot
    /// placeholders (#P1, #P2, ...) across ALL LLM-visible responses and error strings.
    /// </summary>
    public sealed class PrivacyRedactor
    {
        private readonly Dictionary<string, string> _map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private int _seq;

        public string Mask(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            lock (_map)   // A7: quick and long tools use it at the same time
            {
                if (!_map.TryGetValue(path, out string token))
                {
                    token = $"#P{++_seq}";
                    _map[path] = token;
                }
                return token;
            }
        }

        public string SanitizeError(string message, LocalPathGuard guard)
        {
            if (string.IsNullOrEmpty(message) || guard == null) return message;
            return guard.RedactPrivatePathsInText(message, this);
        }
    }

    /// <summary>One configured privatePaths entry with every form it is matched by.</summary>
    public sealed class PrivatePathEntry
    {
        /// <summary>Raw string from local_mcp_config.json.</summary>
        public string Original { get; internal set; }
        /// <summary>Drive-prefix-normalized absolute path (TryNormalizeLocal).</summary>
        public string Normalized { get; internal set; }
        /// <summary>Canonical on-disk path (8.3 expanded, junction route resolved, real case).</summary>
        public string Canonical { get; internal set; }
        /// <summary>8.3 short form of the canonical path (null if none / not on disk).</summary>
        public string ShortForm { get; internal set; }
    }

    /// <summary>
    /// Canonical local-only path validator and 3-level safety shield for LocalFiles.Mcp.
    /// Strictly rejects all UNC paths, mapped network drives (Z: -> NAS), admin/loopback shares,
    /// non-cloud reparse moves, and Level A/B protected system/app/game roots.
    /// </summary>
    public sealed class LocalPathGuard
    {
        private readonly LocalMcpConfig _config;
        private readonly HashSet<string> _levelARootOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Level A roots that hold user content (Desktop, Documents, ... — NOT %USERPROFILE%). Launcher
        // names / content fingerprints are never applied to these roots themselves, and launcher names
        // below them only count when real fingerprints are present.
        private readonly HashSet<string> _knownFolderContentRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _levelBSubtrees = new List<string>();
        private readonly List<string> _privateNormalized = new List<string>();   // every match form (normalized + canonical + 8.3)
        private readonly List<PrivatePathEntry> _privateEntries = new List<PrivatePathEntry>();
        private readonly List<string> _invalidPrivatePaths = new List<string>();
        private readonly Dictionary<string, CloudRootKind> _cloudRoots = new Dictionary<string, CloudRootKind>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _localizedKnownFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DirProbe> _probeCache = new ConcurrentDictionary<string, DirProbe>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _resolvedRunCache = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _rootsLock = new object();
        private readonly string _userProfile;
        private readonly string _userProfileCanon;
        private readonly string _usersRoot;
        private readonly string _usersRootCanon;

        private static readonly string[] KnownLauncherAndToolchainNames =
        {
            "Steam", "SteamLibrary", "steamapps",
            "Battle.net", "Blizzard", "Epic Games", "Riot Games",
            "Ubisoft Game Launcher", "EA Games", "Origin Games",
            "GOG Galaxy", "XboxGames", "WindowsApps", "HoYoPlay", "itch",
            "VirtualBox VMs", "VMware",
            ".cargo", ".rustup", ".gradle", ".m2", ".npm", ".pnpm-store", ".nuget",
            ".conda", ".anaconda", "anaconda3", "miniconda3", "scoop",
        };

        private static readonly HashSet<string> KnownLauncherNameSet =
            new HashSet<string>(KnownLauncherAndToolchainNames, StringComparer.OrdinalIgnoreCase);

        private static readonly string[] ProfileHiveFilePrefixes =
        {
            "NTUSER.DAT", "ntuser.dat", "UsrClass.dat",
        };

        private static readonly string[] ProfileHiveExtensions =
        {
            ".regtrans-ms", ".blf",
        };

        // Protected on EVERY fixed drive root (not only the system drive)
        private static readonly string[] PerFixedDriveProtectedNames =
        {
            "Windows", "Program Files", "Program Files (x86)", "$Recycle.Bin", "System Volume Information",
            "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log", "DumpStack.log.tmp",
            "Config.Msi", "$WINDOWS.~BT", "$Windows.~WS", "$WinREAgent", "$SysReset", "$GetCurrent",
        };

        // Content fingerprints (Level B(c)) — strong markers always count.
        private static readonly HashSet<string> StrongMarkerFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "UnityPlayer.dll", "Battle.net.dll", "unins000.exe", ".build.info",
            "libraryfolder.vdf", "libraryfolders.vdf", "steam.exe", "GameAssembly.dll",
        };

        private static readonly HashSet<string> StrongMarkerExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pak", ".pck", ".wad", ".vpk", ".mpq", ".ucas", ".utoc", // game archives (same set as the index + UE IoStore)
            ".vmx", ".vbox",                                            // VM definitions (VMware / VirtualBox)
        };

        private static readonly HashSet<string> ProjectManifestFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CMakeLists.txt", "Cargo.toml", "package.json", "deno.json", "pyproject.toml", "setup.py",
            "requirements.txt", "Pipfile", "go.mod", "pom.xml", "build.zig", "pubspec.yaml", "Package.swift",
            "Gemfile", "composer.json", "mix.exs", "project.godot", ".git",
        };

        private static readonly HashSet<string> ProjectManifestExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".sln", ".slnx", ".csproj", ".fsproj", ".vbproj", ".vcxproj", ".uproject", ".rpgproject",
        };

        private static readonly HashSet<string> NoDescendDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".git", "$Recycle.Bin", "System Volume Information", "__pycache__",
        };

        /// <summary>Bounded descendant scan limits for the Level B(c) "above" check.</summary>
        public const int AppScanMaxDepth = 4;
        public const int AppScanMaxDirectories = 4000;
        private const int ProbeMaxEntries = 50000;
        private static readonly TimeSpan ProbeCacheTtl = TimeSpan.FromSeconds(60);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

        public LocalPathGuard(LocalMcpConfig config = null)
        {
            _config = config ?? new LocalMcpConfig();
            _userProfile = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Profile)
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            _userProfileCanon = CanonicalIfExists(_userProfile);
            string ur = !string.IsNullOrEmpty(_userProfile) ? SafeParent(_userProfile) : null;
            _usersRoot = (!string.IsNullOrEmpty(ur) && GetDepthBelowDriveRoot(ur) >= 1) ? ur : null;
            string urc = !string.IsNullOrEmpty(_userProfileCanon) ? SafeParent(_userProfileCanon) : null;
            _usersRootCanon = (!string.IsNullOrEmpty(urc) && GetDepthBelowDriveRoot(urc) >= 1
                && !string.Equals(urc, _usersRoot, StringComparison.OrdinalIgnoreCase)) ? urc : null;

            InitKnownAndCloudFolders();
            InitLevelBSubtrees();
            InitPrivatePaths();
        }

        public string UserProfile => _userProfile;
        public IReadOnlyCollection<string> LevelARoots => _levelARootOnly;
        public IReadOnlyList<string> LevelBSubtrees => _levelBSubtrees;
        /// <summary>Every form privatePaths are matched by (normalized + canonical + 8.3 short forms).</summary>
        public IReadOnlyList<string> PrivatePaths => _privateNormalized;
        /// <summary>Configured privatePaths with original and canonical forms kept side by side.</summary>
        public IReadOnlyList<PrivatePathEntry> PrivatePathEntries => _privateEntries;
        /// <summary>privatePaths entries that could not be normalized (each with the reason).</summary>
        public IReadOnlyList<string> InvalidPrivatePaths => _invalidPrivatePaths;
        public IReadOnlyDictionary<string, CloudRootKind> CloudRoots => _cloudRoots;

        /// <summary>Config load error (invalid local_mcp_config.json). Non-null = fail closed.</summary>
        public string ConfigError => _config.LoadError;
        /// <summary>Note when the config was loaded only after repairing lone backslashes.</summary>
        public string ConfigRepairNote => _config.RepairNote;

        /// <summary>
        /// Non-null when privacy cannot be guaranteed: the config failed to load, or a privatePaths
        /// entry could not be normalized. The server should refuse LLM-facing tools and Skippy
        /// should show this message.
        /// </summary>
        public string PrivacyConfigError
        {
            get
            {
                if (_config.LoadError != null) return _config.LoadError;
                if (_invalidPrivatePaths.Count > 0)
                    return L.T("privatePaths に解釈できないパスがあります: ") + string.Join(" / ", _invalidPrivatePaths);
                return null;
            }
        }

        /// <summary>True when the guard runs fail-closed because the config is invalid.</summary>
        public bool IsFailClosed => _config.LoadError != null;

        private static string NormalizeKnown(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try { return TrimTrailing(Path.GetFullPath(raw.Trim())); }
            catch { return null; }
        }

        /// <summary>Canonical on-disk form of an existing path (8.3 expanded, junction resolved), else null.</summary>
        private static string CanonicalIfExists(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                if (Win32Native.TryGetCanonicalFinalPath(path, out string final, out _, out _) &&
                    !string.IsNullOrEmpty(final) && !final.StartsWith(@"\\", StringComparison.Ordinal))
                    return TrimTrailing(Win32Native.ExpandShortPath(final));
            }
            catch { }
            return null;
        }

        private void AddLevelARoot(string p, bool isContentRoot)
        {
            if (string.IsNullOrEmpty(p)) return;
            p = TrimTrailing(p);
            _levelARootOnly.Add(p);
            if (isContentRoot) _knownFolderContentRoots.Add(p);
            string canon = CanonicalIfExists(p);
            if (!string.IsNullOrEmpty(canon) && !string.Equals(canon, p, StringComparison.OrdinalIgnoreCase))
            {
                _levelARootOnly.Add(canon);
                if (isContentRoot) _knownFolderContentRoots.Add(canon);
            }
        }

        private void InitKnownAndCloudFolders()
        {
            string desktop = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Desktop));
            string documents = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Documents));
            string downloads = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Downloads));
            string pictures = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Pictures));
            string videos = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Videos));
            string music = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Music));
            string oneDrive = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_SkyDrive));
            string screenshots = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Screenshots));
            string cameraRoll = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_CameraRoll));

            // Level A — Keep-Root-In-Place: cannot move/recycle the folder itself (or any ancestor of it),
            // CAN organize files inside!
            AddLevelARoot(_userProfile, isContentRoot: false);
            foreach (string p in new[] { desktop, documents, downloads, pictures, videos, music, oneDrive, screenshots, cameraRoll })
                AddLevelARoot(p, isContentRoot: true);
            if (!string.IsNullOrEmpty(videos))
                AddLevelARoot(Path.Combine(videos, "Captures"), isContentRoot: true);
            if (!string.IsNullOrEmpty(pictures))
            {
                AddLevelARoot(Path.Combine(pictures, "Screenshots"), isContentRoot: true);
                AddLevelARoot(Path.Combine(pictures, "Camera Roll"), isContentRoot: true);
            }

            // Localized Japanese Explorer display names -> real Known Folder paths
            if (!string.IsNullOrEmpty(desktop)) _localizedKnownFolders["デスクトップ"] = desktop;
            if (!string.IsNullOrEmpty(documents)) _localizedKnownFolders["ドキュメント"] = documents;
            if (!string.IsNullOrEmpty(downloads)) _localizedKnownFolders["ダウンロード"] = downloads;
            if (!string.IsNullOrEmpty(pictures)) _localizedKnownFolders["ピクチャ"] = pictures;
            if (!string.IsNullOrEmpty(videos)) _localizedKnownFolders["ビデオ"] = videos;
            if (!string.IsNullOrEmpty(music)) _localizedKnownFolders["ミュージック"] = music;

            if (!string.IsNullOrEmpty(oneDrive))
                _cloudRoots[oneDrive] = CloudRootKind.PersonalOneDrive; // refined by the registry below

            // Business/Personal OneDrive & synced SharePoint roots from Windows registry (v10 #24)
            DetectOneDriveBusinessAndSharePointRoots();

            // Google Drive (G: / "Google Drive" volume) and Box Drive (BoxFS)
            DetectVirtualCloudDrives();
        }

        /// <summary>
        /// Classifies a OneDrive sync-engine UrlNamespace. Personal OneDrive (d.docs.live.net) is
        /// NEVER labelled Business. Returns None for an unrecognized namespace.
        /// </summary>
        public static CloudRootKind ClassifyOneDriveUrlNamespace(string urlNamespace)
        {
            if (string.IsNullOrWhiteSpace(urlNamespace)) return CloudRootKind.None;
            string u = urlNamespace.Trim();
            if (u.IndexOf("docs.live.net", StringComparison.OrdinalIgnoreCase) >= 0 ||
                u.IndexOf("onedrive.live.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                u.IndexOf("1drv.ms", StringComparison.OrdinalIgnoreCase) >= 0)
                return CloudRootKind.PersonalOneDrive;
            if (u.IndexOf("-my.sharepoint", StringComparison.OrdinalIgnoreCase) >= 0)
                return CloudRootKind.BusinessOneDrive;
            if (u.IndexOf("sharepoint", StringComparison.OrdinalIgnoreCase) >= 0)
                return CloudRootKind.SharePointShortcut;
            return CloudRootKind.None;
        }

        /// <summary>Classifies an HKCU\Software\Microsoft\OneDrive\Accounts subkey name.</summary>
        public static CloudRootKind ClassifyOneDriveAccountKey(string accountSubKey)
        {
            if (string.IsNullOrWhiteSpace(accountSubKey)) return CloudRootKind.None;
            if (accountSubKey.StartsWith("Business", StringComparison.OrdinalIgnoreCase)) return CloudRootKind.BusinessOneDrive;
            if (accountSubKey.Equals("Personal", StringComparison.OrdinalIgnoreCase)) return CloudRootKind.PersonalOneDrive;
            return CloudRootKind.None;
        }

        /// <summary>
        /// Classifies a mounted volume by label / file system name: Google Drive for desktop
        /// ("Google Drive" label, DriveFS) and Box Drive ("BoxFS") are virtual cloud drives.
        /// </summary>
        public static CloudRootKind ClassifyVirtualCloudVolume(string volumeLabel, string fileSystemName)
        {
            string label = (volumeLabel ?? "").Trim();
            string fs = (fileSystemName ?? "").Trim();
            if (label.StartsWith("Google Drive", StringComparison.OrdinalIgnoreCase) ||
                label.Equals("Google ドライブ", StringComparison.OrdinalIgnoreCase) ||
                fs.IndexOf("GoogleDrive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fs.IndexOf("DriveFS", StringComparison.OrdinalIgnoreCase) >= 0)
                return CloudRootKind.VirtualCloudDrive;
            if (fs.Equals("BoxFS", StringComparison.OrdinalIgnoreCase) ||
                label.Equals("Box Drive", StringComparison.OrdinalIgnoreCase))
                return CloudRootKind.VirtualCloudDrive;
            return CloudRootKind.None;
        }

        private void DetectOneDriveBusinessAndSharePointRoots()
        {
            var fromAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
                {
                    if (accounts != null)
                    {
                        foreach (string sub in accounts.GetSubKeyNames())
                        {
                            using (var acc = accounts.OpenSubKey(sub))
                            {
                                string userFolder = NormalizeKnown(acc?.GetValue("UserFolder") as string);
                                if (string.IsNullOrEmpty(userFolder)) continue;

                                CloudRootKind kind = ClassifyOneDriveAccountKey(sub);
                                if (kind == CloudRootKind.None)
                                {
                                    // Unknown key name: decide by the account's endpoint, default Personal
                                    string endpoint = acc?.GetValue("ServiceEndpointUri") as string;
                                    kind = ClassifyOneDriveUrlNamespace(endpoint);
                                    if (kind == CloudRootKind.None || kind == CloudRootKind.SharePointShortcut)
                                        kind = CloudRootKind.PersonalOneDrive;
                                }
                                _cloudRoots[userFolder] = kind;
                                fromAccounts.Add(userFolder);
                                AddLevelARoot(userFolder, isContentRoot: true);
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (var sp = Registry.CurrentUser.OpenSubKey(@"Software\SyncEngines\Providers\OneDrive"))
                {
                    if (sp != null)
                    {
                        foreach (string sub in sp.GetSubKeyNames())
                        {
                            using (var k = sp.OpenSubKey(sub))
                            {
                                string mountPoint = NormalizeKnown(k?.GetValue("MountPoint") as string);
                                string urlNs = k?.GetValue("UrlNamespace") as string ?? "";
                                if (string.IsNullOrEmpty(mountPoint)) continue;

                                CloudRootKind kind = ClassifyOneDriveUrlNamespace(urlNs);
                                if (fromAccounts.Contains(mountPoint) && kind != CloudRootKind.SharePointShortcut)
                                {
                                    // The Accounts key is authoritative for the account root itself
                                }
                                else if (kind != CloudRootKind.None)
                                {
                                    _cloudRoots[mountPoint] = kind;
                                }
                                else if (!_cloudRoots.ContainsKey(mountPoint))
                                {
                                    // Unknown namespace: warn as Business (two-way team warning is the safer label)
                                    _cloudRoots[mountPoint] = CloudRootKind.BusinessOneDrive;
                                }
                                AddLevelARoot(mountPoint, isContentRoot: true);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void DetectVirtualCloudDrives()
        {
            var candidates = new List<string>();
            try
            {
                foreach (string root in Environment.GetLogicalDrives())
                {
                    DriveType dt = Win32Native.GetDriveTypeForRoot(root);
                    if (dt != DriveType.Fixed && dt != DriveType.Removable) continue;
                    candidates.Add(root);
                }
            }
            catch { }

            // Google Drive for desktop mount letter from registry (policy or per-user)
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using (var k = hive.OpenSubKey(@"Software\Google\DriveFS"))
                    {
                        foreach (string name in new[] { "DefaultMountPoint", "MountPoint" })
                        {
                            string v = (k?.GetValue(name) as string)?.Trim();
                            if (string.IsNullOrEmpty(v) || !char.IsLetter(v[0])) continue;
                            string root = char.ToUpperInvariant(v[0]) + @":\";
                            if (Directory.Exists(root))
                                RegisterVirtualDriveRoot(root);
                        }
                    }
                }
                catch { }
            }

            foreach (string root in candidates)
            {
                if (_cloudRoots.ContainsKey(TrimTrailing(root))) continue;
                try
                {
                    var di = new DriveInfo(root);
                    if (!di.IsReady) continue;
                    if (ClassifyVirtualCloudVolume(di.VolumeLabel, di.DriveFormat) == CloudRootKind.VirtualCloudDrive)
                        RegisterVirtualDriveRoot(root);
                }
                catch { }
            }

            // Box Drive: %USERPROFILE%\Box (BoxFS volume or Box registry key present)
            try
            {
                if (!string.IsNullOrEmpty(_userProfile))
                {
                    string box = Path.Combine(_userProfile, "Box");
                    if (Directory.Exists(box))
                    {
                        bool isBox = false;
                        if (Win32Native.TryGetVolumeGuid(box, out _, out string mount) &&
                            string.Equals(Win32Native.GetFileSystemName(mount), "BoxFS", StringComparison.OrdinalIgnoreCase))
                            isBox = true;
                        if (!isBox)
                        {
                            using (var k1 = Registry.CurrentUser.OpenSubKey(@"Software\Box\Box"))
                            using (var k2 = Registry.LocalMachine.OpenSubKey(@"Software\Box\Box"))
                                isBox = k1 != null || k2 != null;
                        }
                        if (isBox)
                        {
                            _cloudRoots[TrimTrailing(box)] = CloudRootKind.VirtualCloudDrive;
                            AddLevelARoot(box, isContentRoot: true);
                        }
                    }
                }
            }
            catch { }
        }

        private void RegisterVirtualDriveRoot(string root)
        {
            string r = TrimTrailing(root);
            _cloudRoots[r] = CloudRootKind.VirtualCloudDrive;
            foreach (string top in new[] { "My Drive", "マイドライブ", "Shared drives", "共有ドライブ", "Other computers", "パソコン" })
            {
                string p = Path.Combine(r, top);
                try
                {
                    if (Directory.Exists(p)) AddLevelARoot(p, isContentRoot: true);
                }
                catch { }
            }
        }

        private void InitLevelBSubtrees()
        {
            string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var list = new List<string>
            {
                Path.Combine(sysDrive, "Windows"),
                Path.Combine(sysDrive, "Program Files"),
                Path.Combine(sysDrive, "Program Files (x86)"),
                Path.Combine(sysDrive, "ProgramData"),
                Path.Combine(sysDrive, "$Recycle.Bin"),
                Path.Combine(sysDrive, "System Volume Information"),
                Path.Combine(sysDrive, "PerfLogs"),
                Path.Combine(sysDrive, "MSOCache"),
                Path.Combine(sysDrive, "Recovery"),
                Path.Combine(sysDrive, "inetpub"),
                Path.Combine(sysDrive, "Qt"),
                Path.Combine(sysDrive, "vcpkg"),
                Path.Combine(sysDrive, "LLVM"),
                Path.Combine(sysDrive, "NVIDIA"),
                Path.Combine(sysDrive, "Intel"),
                Path.Combine(sysDrive, "AMD"),
                LocalMcpConfig.DefaultDataRoot, // %LocalAppData%\LocalFilesMcp
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Skippy"),
            };

            // OS folders, page/hibernation/swap files and recycle bins on EVERY fixed drive
            try
            {
                foreach (string root in Environment.GetLogicalDrives())
                {
                    if (Win32Native.GetDriveTypeForRoot(root) != DriveType.Fixed) continue;
                    foreach (string name in PerFixedDriveProtectedNames)
                        list.Add(Path.Combine(root, name));
                    try
                    {
                        foreach (string d in Directory.GetDirectories(root, "Program Files*"))
                            list.Add(d);
                    }
                    catch { }
                }
            }
            catch { }

            if (!string.IsNullOrEmpty(_userProfile))
            {
                list.Add(Path.Combine(_userProfile, "AppData"));
                list.Add(Path.Combine(_userProfile, "Saved Games"));
                list.Add(Path.Combine(_userProfile, "go", "pkg")); // Go module/build cache (like .cargo / .nuget / .gradle)
            }
            try
            {
                string goPath = Environment.GetEnvironmentVariable("GOPATH");
                if (!string.IsNullOrWhiteSpace(goPath))
                {
                    foreach (string entry in goPath.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (TryNormalizeLocal(entry, out string gp, out _))
                            list.Add(Path.Combine(gp, "pkg"));
                    }
                }
                string goModCache = Environment.GetEnvironmentVariable("GOMODCACHE");
                if (!string.IsNullOrWhiteSpace(goModCache) && TryNormalizeLocal(goModCache, out string gmc, out _))
                    list.Add(gmc);
            }
            catch { }

            string docs = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Documents));
            if (!string.IsNullOrEmpty(docs))
            {
                list.Add(Path.Combine(docs, "Outlook Files"));
                list.Add(Path.Combine(docs, "My Games"));
                list.Add(Path.Combine(docs, "WindowsPowerShell"));
                list.Add(Path.Combine(docs, "PowerShell"));
                list.Add(Path.Combine(docs, "IISExpress"));
                list.Add(Path.Combine(docs, "My Web Sites"));
                list.Add(Path.Combine(docs, "Arduino"));
                list.Add(Path.Combine(docs, "OneNote Notebooks"));
                // Protect Visual Studio settings folders in Documents (e.g. Visual Studio 2022)
                try
                {
                    if (Directory.Exists(docs))
                    {
                        foreach (string d in Directory.GetDirectories(docs, "Visual Studio*"))
                            list.Add(d);
                    }
                }
                catch { }
            }

            string videos = NormalizeKnown(Win32Native.GetKnownFolderPath(Win32Native.FOLDERID_Videos));
            if (!string.IsNullOrEmpty(videos))
                list.Add(Path.Combine(videos, "NVIDIA"));

            // Protect Teams Chat Files inside every OneDrive root (both EN and JP names!)
            foreach (var kv in _cloudRoots)
            {
                if (kv.Value == CloudRootKind.VirtualCloudDrive) continue;
                list.Add(Path.Combine(kv.Key, "Microsoft Teams Chat Files"));
                list.Add(Path.Combine(kv.Key, "Microsoft Teams チャット ファイル"));
            }

            // Own binary directory (never let LocalFiles.Mcp move its own install folder!)
            try
            {
                string exeDir = Path.GetDirectoryName(typeof(LocalPathGuard).Assembly.Location);
                if (!string.IsNullOrEmpty(exeDir)) list.Add(exeDir);
            }
            catch { }

            // User / server-supplied protectedPaths (the folder Skippy is installed in is appended
            // here by the server), each kept in normalized AND canonical form.
            if (_config.ProtectedPaths != null)
            {
                foreach (string p in _config.ProtectedPaths)
                {
                    if (TryCanonicalize(p, mustExist: false, out string canon, out _, out _, out _))
                        list.Add(canon);
                    if (TryNormalizeLocal(p, out string norm, out _))
                        list.Add(norm);
                }
            }

            foreach (string raw in list)
            {
                string n = NormalizeKnown(raw);
                AddLevelBInternal(n);
                // Also register the canonical form (8.3 / junction-redirected known folders)
                AddLevelBInternal(CanonicalIfExists(n));
            }
        }

        private void AddLevelBInternal(string n)
        {
            if (!string.IsNullOrEmpty(n) && !_levelBSubtrees.Contains(n, StringComparer.OrdinalIgnoreCase))
                _levelBSubtrees.Add(n);
        }

        private void InitPrivatePaths()
        {
            if (_config.PrivatePaths == null) return;
            foreach (string raw in _config.PrivatePaths)
            {
                if (!TryNormalizeLocal(raw, out string norm, out string err))
                {
                    _invalidPrivatePaths.Add($"'{raw}' ({err})");
                    continue;
                }

                var entry = new PrivatePathEntry { Original = raw, Normalized = norm };

                // Canonical form: resolves 8.3 names, junction routes, trailing separators and real case
                if (TryCanonicalize(norm, mustExist: false, out string canon, out _, out _, out _))
                    entry.Canonical = canon;
                else
                    entry.Canonical = ExpandShortSmart(norm);

                if (Directory.Exists(entry.Canonical) || File.Exists(entry.Canonical))
                {
                    string shortForm = GetShortForm(entry.Canonical);
                    if (!string.IsNullOrEmpty(shortForm) && shortForm.IndexOf('~') >= 0 &&
                        !string.Equals(shortForm, entry.Canonical, StringComparison.OrdinalIgnoreCase))
                        entry.ShortForm = shortForm;
                }

                _privateEntries.Add(entry);
                foreach (string f in new[] { entry.Normalized, ExpandShortSmart(entry.Normalized), entry.Canonical, entry.ShortForm })
                {
                    if (string.IsNullOrEmpty(f)) continue;
                    string t = TrimTrailing(f);
                    if (!_privateNormalized.Contains(t, StringComparer.OrdinalIgnoreCase))
                        _privateNormalized.Add(t);
                }
            }
        }

        private static string GetShortForm(string path)
        {
            try
            {
                var sb = new StringBuilder(512);
                uint len = GetShortPathNameW(Win32Native.ToLongPath(path), sb, (uint)sb.Capacity);
                if (len == 0) return null;
                if (len >= sb.Capacity)
                {
                    sb = new StringBuilder((int)len + 2);
                    len = GetShortPathNameW(Win32Native.ToLongPath(path), sb, (uint)sb.Capacity);
                    if (len == 0) return null;
                }
                string s = sb.ToString();
                return TrimTrailing(s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s.Substring(4) : s);
            }
            catch { return null; }
        }

        /// <summary>
        /// Expands 8.3 short components (PRIVAT~1) using the longest existing prefix, keeping a
        /// non-existent tail as typed. Returns the input when nothing can be expanded.
        /// </summary>
        private static string ExpandShortSmart(string path)
        {
            if (string.IsNullOrEmpty(path) || path.IndexOf('~') < 0) return path;
            try
            {
                string cur = path;
                var tail = new Stack<string>();
                while (!string.IsNullOrEmpty(cur))
                {
                    if (Directory.Exists(cur) || File.Exists(cur))
                    {
                        string expanded = TrimTrailing(Win32Native.ExpandShortPath(cur));
                        while (tail.Count > 0) expanded = Path.Combine(expanded, tail.Pop());
                        return TrimTrailing(expanded);
                    }
                    string parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                    tail.Push(Path.GetFileName(cur));
                    cur = parent;
                }
            }
            catch { }
            return path;
        }

        private static bool IsYen(char c) => c == '\u00A5' || c == '\uFFE5';

        private static bool PathExists(string p)
        {
            try { return Directory.Exists(p) || File.Exists(p); }
            catch { return false; }
        }

        /// <summary>
        /// Resolves ¥/￥ that remain after the drive prefix. ¥ is a legal file-name character
        /// (見積¥5000.pdf), so:
        ///   - if the user already used real separators (\ or /) in the body, every ¥ is literal;
        ///   - if ¥ is the ONLY separator style, components are joined literally only where such a
        ///     name actually exists on disk, otherwise ¥ is treated as a separator.
        /// </summary>
        private static string ResolveYenInBody(string prefix, string body, bool bodyHasRealSeparator)
        {
            if (string.IsNullOrEmpty(body) || body.IndexOf('\u00A5') < 0 && body.IndexOf('\uFFE5') < 0)
                return prefix + body;
            if (bodyHasRealSeparator)
                return prefix + body;

            // Split into components keeping the original yen separator chars
            var segs = new List<string>();
            var seps = new List<char>();
            var cur = new StringBuilder();
            foreach (char c in body)
            {
                if (IsYen(c))
                {
                    segs.Add(cur.ToString());
                    seps.Add(c);
                    cur.Clear();
                }
                else cur.Append(c);
            }
            segs.Add(cur.ToString());

            string acc = prefix.TrimEnd('\\');
            bool absolute = prefix.Length >= 2 && prefix[1] == ':';
            int i = 0;
            while (i < segs.Count)
            {
                bool matched = false;
                string baseDir = acc.Length == 2 && acc[1] == ':' ? acc + @"\" : acc;
                if (absolute && segs.Count - i > 1 && PathExists(baseDir))
                {
                    for (int j = segs.Count - 1; j > i; j--)
                    {
                        var sb = new StringBuilder(segs[i]);
                        for (int k = i + 1; k <= j; k++) sb.Append(seps[k - 1]).Append(segs[k]);
                        string cand = baseDir.EndsWith(@"\", StringComparison.Ordinal) ? baseDir + sb : baseDir + @"\" + sb;
                        if (PathExists(cand))
                        {
                            acc = cand;
                            i = j + 1;
                            matched = true;
                            break;
                        }
                    }
                }
                if (!matched)
                {
                    acc = acc.Length == 0 ? segs[i] : (acc.EndsWith(@"\", StringComparison.Ordinal) ? acc + segs[i] : acc + @"\" + segs[i]);
                    i++;
                }
            }
            return acc;
        }

        /// <summary>
        /// Normalizes a user-typed local path with drive-prefix-only full-width conversion:
        ///   - Converts / -> \
        ///   - Converts full-width drive letter + ： + ¥/￥ ONLY in the drive prefix (Ｃ：￥Users -> C:\Users)
        ///   - ¥/￥ elsewhere are literal name characters (見積¥5000.pdf) unless ¥ is the only separator
        ///     style used and no such literal name exists on disk (see ResolveYenInBody)
        ///   - NEVER converts full-width ： inside folder names (01：Ａ.建築図面 stays intact!), never NFKC
        ///   - Maps localized Japanese Known Folder names, both as a bare leading segment
        ///     (デスクトップ\x) and under %USERPROFILE% (C:\Users\me\デスクトップ\x)
        ///   - Rejects UNC, mapped network drives (Z: -> NAS), admin shares, device paths, .., wildcards, trailing dots.
        /// </summary>
        public bool TryNormalizeLocal(string raw, out string normalized, out string error)
        {
            normalized = null;
            error = null;

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = L.T("パスが空です。");
                return false;
            }

            string s = raw.Trim();

            // Drive-prefix-only full-width normalization (v10: NEVER alter full-width ： inside folder names!)
            if (s.Length >= 2)
            {
                char c0 = s[0];
                char c1 = s[1];
                if (c0 >= '\uFF21' && c0 <= '\uFF3A') c0 = (char)(c0 - 0xFEE0); // Ａ-Ｚ
                else if (c0 >= '\uFF41' && c0 <= '\uFF5A') c0 = (char)(c0 - 0xFEE0); // ａ-ｚ
                if (c0 < 0x80 && char.IsLetter(c0) && (c1 == ':' || c1 == '\uFF1A'))
                {
                    s = c0.ToString() + ":" + s.Substring(2);
                    if (s.Length >= 3 && IsYen(s[2]))
                        s = s.Substring(0, 2) + @"\" + s.Substring(3);
                }
            }

            s = s.Replace('/', '\\');

            if (s.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                s.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                error = L.T("デバイスパスは指定できません。");
                return false;
            }

            if (s.StartsWith(@"\\", StringComparison.Ordinal) || (s.Length >= 2 && IsYen(s[0]) && IsYen(s[1])))
            {
                error = L.T("UNC / ネットワークパスは操作できません。");
                return false;
            }

            // Bare localized Known Folder as the leading segment: デスクトップ\x, ドキュメント¥x, ダウンロード
            if (!(s.Length >= 2 && s[1] == ':'))
            {
                int term = -1;
                for (int k = 0; k < s.Length; k++)
                {
                    if (s[k] == '\\' || IsYen(s[k])) { term = k; break; }
                }
                string first = term >= 0 ? s.Substring(0, term) : s;
                string realRoot;
                lock (_rootsLock)
                    _localizedKnownFolders.TryGetValue(first, out realRoot);
                if (!string.IsNullOrEmpty(realRoot))
                {
                    string restBody = term >= 0 ? s.Substring(term + 1) : "";
                    bool restHasSep = restBody.IndexOf('\\') >= 0 || (term >= 0 && s[term] == '\\');
                    s = restBody.Length == 0
                        ? realRoot
                        : ResolveYenInBody(TrimTrailing(realRoot) + @"\", restBody, restHasSep);
                }
            }

            if (s.IndexOf('*') >= 0 || s.IndexOf('?') >= 0)
            {
                error = L.T("パスにワイルドカード (* や ?) は使用できません。");
                return false;
            }

            if (s.Length < 3 || !char.IsLetter(s[0]) || s[1] != ':' || s[2] != '\\')
            {
                error = L.T("ローカルの絶対パス (例: C:\\Users\\...) を指定してください。");
                return false;
            }

            // ¥ after the drive prefix: literal name character unless ¥ is the only separator style
            {
                string body = s.Substring(3);
                s = ResolveYenInBody(s.Substring(0, 3), body, body.IndexOf('\\') >= 0);
            }

            // Reject ASCII colon anywhere after drive prefix (ADS like file.txt:stream or illegal char)
            if (s.IndexOf(':', 2) >= 0)
            {
                error = L.T("ドライブ指定以外に半角コロン (:) は使用できません。");
                return false;
            }

            string[] segments = s.Substring(3).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string seg in segments)
            {
                if (seg == "." || seg == "..")
                {
                    error = L.T("相対パス移動 (.. / .) は使用できません。");
                    return false;
                }
                if (seg.EndsWith(".", StringComparison.Ordinal) || seg.EndsWith(" ", StringComparison.Ordinal))
                {
                    error = L.F("末尾がドットまたは空白のパス名は指定できません: '{0}'", seg);
                    return false;
                }
            }

            string full;
            try
            {
                full = TrimTrailing(Path.GetFullPath(s));
            }
            catch (Exception ex)
            {
                error = L.F("無効なパスです: {0}", ex.Message);
                return false;
            }

            // Map localized Japanese display names under %USERPROFILE% (e.g. C:\Users\me\デスクトップ\foo)
            full = MapLocalizedKnownFolder(full);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))   // a Desktop or Documents that is on a server
            {
                error = L.F("ネットワークドライブ ({0}) は操作できません。", Path.GetPathRoot(full));
                return false;
            }

            // Reject mapped network drives (e.g. Z: -> \\NAS\共有)
            string driveRoot = Path.GetPathRoot(full);
            DriveType dt = Win32Native.GetDriveTypeForRoot(driveRoot);
            if (dt == DriveType.Network)
            {
                error = L.F("ネットワークドライブ ({0}) は操作できません。", driveRoot);
                return false;
            }

            normalized = full;
            return true;
        }

        private string MapLocalizedKnownFolder(string full)
        {
            if (string.IsNullOrEmpty(_userProfile) || _localizedKnownFolders.Count == 0) return full;
            if (!IsSameOrDescendant(_userProfile, full) || string.Equals(full, _userProfile, StringComparison.OrdinalIgnoreCase))
                return full;

            string rel = full.Substring(_userProfile.Length).TrimStart('\\');
            int slash = rel.IndexOf('\\');
            string firstSeg = slash >= 0 ? rel.Substring(0, slash) : rel;
            string rest = slash >= 0 ? rel.Substring(slash + 1) : "";

            string realRoot;
            lock (_rootsLock)
                _localizedKnownFolders.TryGetValue(firstSeg, out realRoot);
            if (!string.IsNullOrEmpty(realRoot))
            {
                // Only remap if the literal Japanese folder does NOT actually exist on disk
                string literal = Path.Combine(_userProfile, firstSeg);
                if (!Directory.Exists(literal))
                    return string.IsNullOrEmpty(rest) ? realRoot : TrimTrailing(Path.Combine(realRoot, rest));
            }
            return full;
        }

        /// <summary>
        /// Resolves canonical final path on disk via GetFinalPathNameByHandle (defeating 8.3 short
        /// names like C:\PROGRA~1, junctions pointing into System32, and subst drives).
        /// For non-existent destination paths, canonicalizes the nearest existing ancestor.
        /// </summary>
        public bool TryCanonicalize(string raw, bool mustExist, out string canonical, out uint reparseTag, out bool isReparsePoint, out string error)
        {
            canonical = null;
            reparseTag = 0;
            isReparsePoint = false;

            if (!TryNormalizeLocal(raw, out string norm, out error))
                return false;

            if (Win32Native.TryGetCanonicalFinalPath(norm, out string final, out reparseTag, out isReparsePoint))
            {
                if (final.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    error = L.T("このパスはネットワーク共有先を参照しているためローカルモードでは操作できません。");
                    return false;
                }
                canonical = TrimTrailing(Win32Native.ExpandShortPath(final));
                return true;
            }

            if (mustExist)
            {
                error = L.T("指定されたファイルまたはフォルダが見つかりません。");
                return false;
            }

            // H3: the path exists but is a link whose target cannot be reached: refuse instead of using the link path.
            try
            {
                var attrs = File.GetAttributes(norm);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    error = L.T("リンク先 (ジャンクション／シンボリックリンク) に到達できないため操作できません。");
                    return false;
                }
            }
            catch { }

            // Walk upward to the nearest existing ancestor and resolve it canonically
            string cur = norm;
            var missingTail = new Stack<string>();
            while (!string.IsNullOrEmpty(cur))
            {
                if (Win32Native.TryGetCanonicalFinalPath(cur, out string ancFinal, out _, out _))
                {
                    if (ancFinal.StartsWith(@"\\", StringComparison.Ordinal))
                    {
                        error = L.T("保存先の上位フォルダがネットワーク共有先を参照しているため操作できません。");
                        return false;
                    }
                    string resolved = TrimTrailing(Win32Native.ExpandShortPath(ancFinal));
                    while (missingTail.Count > 0)
                        resolved = Path.Combine(resolved, missingTail.Pop());
                    canonical = TrimTrailing(resolved);
                    return true;
                }
                // F8: this level exists but could not be resolved: if it is a broken / unreachable link (not a cloud
                // placeholder), refuse instead of treating it as a missing folder under the link's own path.
                try
                {
                    var curAttrs = File.GetAttributes(cur);
                    if ((curAttrs & FileAttributes.ReparsePoint) != 0 && !Win32Native.IsAllowedWalkReparseTag(Win32Native.GetReparseTag(cur)))
                    {
                        error = L.T("リンク先 (ジャンクション／シンボリックリンク) に到達できないため操作できません。");
                        return false;
                    }
                }
                catch { }
                string parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                    break;
                missingTail.Push(Path.GetFileName(cur));
                cur = parent;
            }

            canonical = norm;
            return true;
        }

        // ------------------------------------------------------------------ privacy

        /// <summary>Cheap normalization for matching: / -> \, trailing separators, 8.3 expansion.</summary>
        private static string NormalizeForMatch(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            string c = path.Trim().Replace('/', '\\');
            // M5: a full-width drive letter (ｃ：￥…) is the same drive: fold full-width ASCII in the drive prefix.
            if (c.Length >= 1 && c[0] >= '\uFF21' && c[0] <= '\uFF5A') c = (char)(c[0] - 0xFEE0) + c.Substring(1);
            if (c.Length >= 2 && c[1] == '\uFF1A') c = c[0] + ":" + c.Substring(2);
            if (c.Length >= 3 && c[1] == ':' && IsYen(c[2])) c = c.Substring(0, 2) + @"\" + c.Substring(3);
            c = TrimTrailing(c);
            if (c.IndexOf('~') >= 0) c = ExpandShortSmart(c);
            return c;
        }

        private bool MatchesPrivateForm(string normalizedCandidate)
        {
            if (string.IsNullOrEmpty(normalizedCandidate)) return false;
            foreach (string priv in _privateNormalized)
            {
                if (IsSameOrDescendant(priv, normalizedCandidate)) return true;
            }
            return false;
        }

        /// <summary>
        /// True when the path is inside a privatePaths entry. Matches canonical, original,
        /// 8.3 short, forward-slash and different-case forms (no handle opened; cheap).
        /// </summary>
        public bool IsPrivatePath(string canonicalPath)
        {
            if (string.IsNullOrEmpty(canonicalPath) || _privateNormalized.Count == 0) return false;
            if (MatchesPrivateForm(TrimTrailing(canonicalPath))) return true;
            string n = NormalizeForMatch(canonicalPath);
            return !string.Equals(n, canonicalPath, StringComparison.Ordinal) && MatchesPrivateForm(n);
        }

        /// <summary>C4: true when a privatePaths entry lies strictly inside this folder (moving, copying,
        /// zipping or recycling the folder would take the private folder with it).</summary>
        public bool IsAncestorOfPrivatePath(string canonicalPath)
        {
            if (string.IsNullOrEmpty(canonicalPath) || _privateNormalized.Count == 0) return false;
            string a = TrimTrailing(canonicalPath), n = NormalizeForMatch(canonicalPath);
            foreach (string priv in _privateNormalized)
            {
                if (string.Equals(priv, a, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsSameOrDescendant(a, priv) || IsSameOrDescendant(n, priv)) return true;
            }
            return false;
        }

        /// <summary>
        /// Like <see cref="IsPrivatePath(string)"/>, and when <paramref name="resolveLinks"/> is true also
        /// canonicalizes the path on disk (junction routes / subst / 8.3) before matching.
        /// </summary>
        public bool IsPrivatePath(string path, bool resolveLinks)
        {
            if (IsPrivatePath(path)) return true;
            if (!resolveLinks || string.IsNullOrEmpty(path) || _privateNormalized.Count == 0) return false;
            return TryCanonicalize(path, mustExist: false, out string canon, out _, out _, out _) && MatchesPrivateForm(canon);
        }

        private static bool IsPathRunTerminator(char c) =>
            c < 0x20 || c == '"' || c == '<' || c == '>' || c == '|' || c == '*' || c == '?' || c == ':' || c == 0x7F;

        private static bool IsDrivePathStart(string text, int i)
        {
            if (i + 2 >= text.Length) return false;
            char c0 = text[i];
            if (!((c0 >= 'A' && c0 <= 'Z') || (c0 >= 'a' && c0 <= 'z') ||
                  (c0 >= '\uFF21' && c0 <= '\uFF3A') || (c0 >= '\uFF41' && c0 <= '\uFF5A'))) return false;
            char c1 = text[i + 1];
            if (c1 != ':' && c1 != '\uFF1A') return false;
            char c2 = text[i + 2];
            // No "preceded by a letter" check on purpose: Japanese text glued to a path
            // (ファイルC:\Private\x) must still be detected.
            return c2 == '\\' || c2 == '/' || IsYen(c2);
        }

        /// <summary>
        /// Finds the end (exclusive) of the path that starts at <paramref name="start"/>: the longest
        /// run of characters that are legal in a Windows path (spaces included!), stopping at a quote,
        /// newline/control char, |&lt;&gt;*? or the colon of the next drive path. Trailing characters that
        /// can never end a Windows name (space, '.') and unbalanced closing brackets/quotes are trimmed.
        /// </summary>
        private static int FindPathRunEnd(string text, int start)
        {
            int j = start + 3;
            while (j < text.Length && !IsPathRunTerminator(text[j]) && !(text[j] == '\uFF1A' && j > 0 && IsDrivePathStart(text, j - 1)))
                j++;
            int end = j;
            if (j < text.Length && (text[j] == ':' || text[j] == '\uFF1A') && j - 1 > start + 2 && IsDrivePathStart(text, j - 1))
                end = j - 1; // next "D:\..." begins: exclude its drive letter

            while (end > start + 3)
            {
                char t = text[end - 1];
                string run = text.Substring(start, end - start);
                if (char.IsWhiteSpace(t) || t == '\u3000' || t == '.' || t == '。' || t == '、' || t == ',' || t == ';' || t == '，')
                { end--; continue; }
                if ((t == ')' && Count(run, '(') < Count(run, ')')) ||
                    (t == '）' && Count(run, '（') < Count(run, '）')) ||
                    (t == ']' && Count(run, '[') < Count(run, ']')) ||
                    (t == '」' && Count(run, '「') < Count(run, '」')) ||
                    (t == '』' && Count(run, '『') < Count(run, '』')) ||
                    (t == '\'' && Count(run, '\'') % 2 == 1))
                { end--; continue; }
                break;
            }
            return end;
        }

        private static int Count(string s, char c)
        {
            int n = 0;
            foreach (char x in s) if (x == c) n++;
            return n;
        }

        /// <summary>
        /// Masks every private path occurring in free text (errors, warnings, summaries) with a
        /// #P placeholder. The WHOLE path is masked — names with spaces included — and canonical,
        /// 8.3, forward-slash, full-width-prefix and different-case forms all match. When the config
        /// is invalid (fail-closed) EVERY drive path in the text is masked.
        /// </summary>
        public string RedactPrivatePathsInText(string text, PrivacyRedactor redactor)
        {
            if (string.IsNullOrEmpty(text) || redactor == null) return text;
            bool maskAll = IsFailClosed;
            if (!maskAll && _privateNormalized.Count == 0) return text;

            var sb = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                if (!IsDrivePathStart(text, i))
                {
                    sb.Append(text[i]);
                    i++;
                    continue;
                }

                int end = FindPathRunEnd(text, i);
                string run = text.Substring(i, end - i);
                string key = null;
                if (maskAll || IsPrivateRun(run, out key))
                {
                    // Key = the normalized/canonical form, so C:/X, c:\x and C:\X~1 share one #P token
                    sb.Append(redactor.Mask(key ?? NormalizeForMatch(run)));
                    i = end;
                    continue;
                }
                sb.Append(run);
                i = end;
            }
            return sb.ToString();
        }

        private bool IsPrivateRun(string run, out string key)
        {
            key = null;
            string n = NormalizeForMatch(run);
            // Full-width drive letter (Ｃ：￥...)
            if (n.Length >= 1 && n[0] >= '\uFF21' && n[0] <= '\uFF5A')
            {
                char c0 = (char)(n[0] - 0xFEE0);
                n = c0 + n.Substring(1);
            }
            if (MatchesPrivateForm(n)) { key = n; return true; }

            // Candidate where every ¥ is a separator (user typed ¥ as separator)
            if (n.IndexOf('\u00A5') >= 0 || n.IndexOf('\uFFE5') >= 0)
            {
                string yen = NormalizeForMatch(n.Replace('\u00A5', '\\').Replace('\uFFE5', '\\'));
                if (MatchesPrivateForm(yen)) { key = yen; return true; }
            }

            // Junction / subst route: resolve the longest existing prefix on disk (cached per path)
            if (_resolvedRunCache.TryGetValue(n, out string cachedKey))
            {
                key = cachedKey;
                return cachedKey != null;
            }
            if (_resolvedRunCache.Count > 10000) _resolvedRunCache.Clear();
            _resolvedRunCache[n] = null;
            try
            {
                string cur = n;
                var tail = new Stack<string>();
                int guard = 0;
                while (!string.IsNullOrEmpty(cur) && guard++ < 64)
                {
                    if (PathExists(cur))
                    {
                        string canon = CanonicalIfExists(cur);
                        if (!string.IsNullOrEmpty(canon))
                        {
                            while (tail.Count > 0) canon = Path.Combine(canon, tail.Pop());
                            if (MatchesPrivateForm(canon)) { key = canon; _resolvedRunCache[n] = canon; return true; }
                        }
                        break;
                    }
                    string parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                    tail.Push(Path.GetFileName(cur));
                    cur = parent;
                }
            }
            catch { }
            return false;
        }

        // ------------------------------------------------------------------ Level A / B

        public bool IsLevelARoot(string canonicalPath) =>
            !string.IsNullOrEmpty(canonicalPath) && _levelARootOnly.Contains(TrimTrailing(canonicalPath));

        /// <summary>
        /// True when <paramref name="canonicalPath"/> is a strict ANCESTOR of a Level A root
        /// (e.g. moving D:\Data while Desktop is redirected to D:\Data\Desktop).
        /// </summary>
        public bool IsAncestorOfLevelARoot(string canonicalPath, out string levelARoot)
        {
            levelARoot = null;
            if (string.IsNullOrEmpty(canonicalPath)) return false;
            string c = TrimTrailing(canonicalPath);
            lock (_rootsLock)
            {
                foreach (string root in _levelARootOnly)
                {
                    if (!string.Equals(root, c, StringComparison.OrdinalIgnoreCase) && IsSameOrDescendant(c, root))
                    {
                        levelARoot = root;
                        return true;
                    }
                }
            }
            return false;
        }

        private bool IsInsideKnownFolderContentRoot(string path)
        {
            lock (_rootsLock)
            {
                foreach (string root in _knownFolderContentRoots)
                {
                    if (IsSameOrDescendant(root, path) && !string.Equals(TrimTrailing(root), TrimTrailing(path), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private bool IsKnownFolderContentRoot(string path)
        {
            lock (_rootsLock)
                return _knownFolderContentRoots.Contains(TrimTrailing(path));
        }

        /// <summary>
        /// Launcher / toolchain folder names (SteamLibrary, Battle.net, .cargo, VMware ...). Inside a
        /// Known Folder (Pictures\Steam screenshots, Documents\VMware) the name alone is NOT enough:
        /// real game/app/VM fingerprints must be present within 2 levels.
        /// </summary>
        private bool IsLauncherNameProtected(string dirFullPath, string name)
        {
            if (string.IsNullOrEmpty(name) || !KnownLauncherNameSet.Contains(name)) return false;
            if (!IsInsideKnownFolderContentRoot(dirFullPath)) return true;
            return HasFingerprintsWithin(dirFullPath, 2, 200);
        }

        public bool IsLevelBProtected(string canonicalPath, out string matchedRule, bool blockAncestors = true)
        {
            matchedRule = null;
            if (string.IsNullOrEmpty(canonicalPath)) return false;
            string c = TrimTrailing(canonicalPath);

            // Bidirectional check against all Level B subtrees:
            //   - Always block anything EQUAL TO or INSIDE a protected subtree (sub -> c)
            //   - Block ANCESTORS of a protected subtree (c -> sub) ONLY for move/delete sources
            //     (so writing a file into Documents\ is allowed even though Documents\Outlook Files is protected!).
            foreach (string sub in _levelBSubtrees)
            {
                if (IsSameOrDescendant(sub, c) || (blockAncestors && IsSameOrDescendant(c, sub)))
                {
                    matchedRule = sub;
                    return true;
                }
            }

            // A drive that was plugged in after the start: the same names as in InitLevelBSubtrees.
            if (c.Length > 3 && c[1] == ':')
            {
                int end = c.IndexOf('\\', 3);
                string top = end < 0 ? c.Substring(3) : c.Substring(3, end - 3);
                if ((PerFixedDriveProtectedNames.Contains(top, StringComparer.OrdinalIgnoreCase) || top.StartsWith("Program Files", StringComparison.OrdinalIgnoreCase))
                    && Win32Native.GetDriveTypeForRoot(c.Substring(0, 3)) == DriveType.Fixed)
                {
                    matchedRule = c.Substring(0, 3) + top;
                    return true;
                }
            }

            // Protect all other Windows user profiles under C:\Users\<other> (other accounts, Default, Public,
            // All Users) so broad scans/operations on C:\ never leak or touch another account's files or AppData.
            foreach (string usersBase in new[] { _usersRoot, _usersRootCanon })
            {
                if (string.IsNullOrEmpty(usersBase)) continue;
                if (IsSameOrDescendant(usersBase, c) && !string.Equals(usersBase, c, StringComparison.OrdinalIgnoreCase))
                {
                    string relU = c.Substring(usersBase.Length).TrimStart('\\');
                    int slashU = relU.IndexOf('\\');
                    string segU = slashU >= 0 ? relU.Substring(0, slashU) : relU;
                    string profileDir = Path.Combine(usersBase, segU);
                    if (!string.Equals(profileDir, _userProfile, StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrEmpty(_userProfileCanon) || !string.Equals(profileDir, _userProfileCanon, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedRule = profileDir;
                        return true;
                    }
                }
            }

            // Protect all dot-folders directly inside %USERPROFILE%\.* (.ssh, .aws, .claude, .gemini, .vscode, .docker...)
            foreach (string profile in new[] { _userProfile, _userProfileCanon }.Distinct(StringComparer.OrdinalIgnoreCase))   // the profile can be behind a junction
            {
                if (string.IsNullOrEmpty(profile) || !IsSameOrDescendant(profile, c) || string.Equals(profile, c, StringComparison.OrdinalIgnoreCase)) continue;
                string rel = c.Substring(profile.Length).TrimStart('\\');
                int slash = rel.IndexOf('\\');
                string firstSeg = slash >= 0 ? rel.Substring(0, slash) : rel;

                if (firstSeg.StartsWith(".", StringComparison.Ordinal) && firstSeg.Length > 1)
                {
                    matchedRule = Path.Combine(profile, firstSeg);
                    return true;
                }

                // Protect NTUSER.DAT / registry hive files sitting directly in profile root
                if (slash < 0)
                {
                    foreach (string pref in ProfileHiveFilePrefixes)
                    {
                        if (firstSeg.StartsWith(pref, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedRule = firstSeg;
                            return true;
                        }
                    }
                    foreach (string ext in ProfileHiveExtensions)
                    {
                        if (firstSeg.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedRule = firstSeg;
                            return true;
                        }
                    }
                }
            }

            // Protect known game launcher / toolchain root segments (SteamLibrary, Battle.net, etc.)
            // — but NOT bare names inside Known Folders (Pictures\Steam, Documents\VMware) unless
            // real fingerprints are present there.
            string[] segs = c.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < segs.Length; i++)
            {
                if (!KnownLauncherNameSet.Contains(segs[i])) continue;
                string prefix = string.Join(@"\", segs, 0, i + 1);
                if (IsLauncherNameProtected(prefix, segs[i]))
                {
                    matchedRule = segs[i];
                    return true;
                }
            }

            return false;
        }

        // ------------------------------------------------------------------ Level B(c) fingerprints

        private sealed class DirProbe
        {
            public bool Exists;
            public bool Strong;
            public bool Weak;            // *.exe + (*.dll or _internal\) — ignored inside projects
            public bool ProjectManifest; // Level C project root (manifest / .git / Unity folders)
            public string Rule;
            public List<string> SubDirs; // non-reparse subdirectory names (for bounded descendant scans)
            public DateTime ExpiresUtc;
        }

        /// <summary>Clears the cached directory fingerprint probes (tests / after big moves).</summary>
        public void ClearFingerprintCache() => _probeCache.Clear();

        private DirProbe ProbeDirectory(string dir)
        {
            string key = TrimTrailing(dir);
            if (_probeCache.TryGetValue(key, out DirProbe cached) && cached.ExpiresUtc > DateTime.UtcNow)
                return cached;

            var p = new DirProbe { SubDirs = new List<string>(), ExpiresUtc = DateTime.UtcNow + ProbeCacheTtl };
            try
            {
                var di = new DirectoryInfo(Win32Native.ToLongPath(key));
                if (di.Exists)
                {
                    p.Exists = true;
                    bool hasExe = false, hasDll = false, hasInternal = false, hasAssets = false, hasProjectSettings = false;
                    var exeStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var dataDirs = new List<string>();
                    int n = 0;
                    foreach (var fsi in di.EnumerateFileSystemInfos())
                    {
                        if (++n > ProbeMaxEntries) break;
                        string name = fsi.Name;
                        bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                        bool isReparse = (fsi.Attributes & FileAttributes.ReparsePoint) != 0;
                        if (isDir)
                        {
                            if (name.Equals("_internal", StringComparison.OrdinalIgnoreCase)) hasInternal = true;
                            else if (name.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) { p.Strong = true; p.Rule ??= "steamapps"; }
                            else if (name.Equals("Engine", StringComparison.OrdinalIgnoreCase) &&
                                     Directory.Exists(Path.Combine(key, name, "Binaries"))) { p.Strong = true; p.Rule ??= @"Engine\Binaries"; }
                            else if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) p.ProjectManifest = true;
                            else if (name.Equals("Assets", StringComparison.OrdinalIgnoreCase)) hasAssets = true;
                            else if (name.Equals("ProjectSettings", StringComparison.OrdinalIgnoreCase)) hasProjectSettings = true;
                            else if (name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) && name.Length > 5) dataDirs.Add(name.Substring(0, name.Length - 5));

                            if (!isReparse && p.SubDirs.Count < 5000) p.SubDirs.Add(name);
                        }
                        else
                        {
                            string ext = Path.GetExtension(name);
                            if (StrongMarkerFiles.Contains(name)) { p.Strong = true; p.Rule ??= name; }
                            else if (name.StartsWith("steam_api", StringComparison.OrdinalIgnoreCase) &&
                                     ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)) { p.Strong = true; p.Rule ??= name; }
                            else if (StrongMarkerExts.Contains(ext)) { p.Strong = true; p.Rule ??= "*" + ext; }
                            else if (ProjectManifestFiles.Contains(name) || ProjectManifestExts.Contains(ext) ||
                                     name.StartsWith("build.gradle", StringComparison.OrdinalIgnoreCase))
                                p.ProjectManifest = true;

                            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                            {
                                hasExe = true;
                                exeStems.Add(Path.GetFileNameWithoutExtension(name));
                            }
                            else if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)) hasDll = true;
                        }
                    }

                    if (hasAssets && hasProjectSettings) p.ProjectManifest = true;
                    // Unity player build: Game.exe + Game_Data\
                    foreach (string stem in dataDirs)
                    {
                        if (exeStems.Contains(stem)) { p.Strong = true; p.Rule ??= stem + "_Data"; break; }
                    }
                    if (hasExe && (hasDll || hasInternal))
                    {
                        p.Weak = true;
                        if (p.Rule == null && !p.Strong) p.Rule = hasInternal ? @"*.exe + _internal\" : "*.exe + *.dll";
                    }
                }
            }
            catch { }

            if (_probeCache.Count > 20000) _probeCache.Clear();   // expired entries are not removed one by one
            _probeCache[key] = p;
            return p;
        }

        private bool HasFingerprintsWithin(string dir, int maxDepth, int maxDirs)
        {
            var q = new Queue<(string Dir, int Depth)>();
            q.Enqueue((dir, 0));
            int visited = 0;
            while (q.Count > 0 && visited++ < maxDirs)
            {
                var (d, depth) = q.Dequeue();
                var p = ProbeDirectory(d);
                if (!p.Exists) continue;
                if (p.Strong || (p.Weak && !p.ProjectManifest)) return true;
                if (depth >= maxDepth) continue;
                foreach (string sub in p.SubDirs)
                {
                    if (NoDescendDirNames.Contains(sub)) continue;
                    q.Enqueue((Path.Combine(d, sub), depth + 1));
                }
            }
            return false;
        }

        /// <summary>
        /// Level B(c) check (games, launchers, toolchains, portable apps, VMs) for move / recycle /
        /// write operations. Blocks when the path is
        ///   (1) inside a launcher/toolchain-named folder (SteamLibrary, .cargo ...), or inside a
        ///       folder carrying content fingerprints (UnityPlayer.dll, *.pak, steam_api*.dll, *.vmx,
        ///       Game.exe+Game_Data\, Engine\Binaries\, *.exe+*.dll / _internal\ outside projects), checked
        ///       on the path itself and every ancestor up to the nearest Level A root / drive root; or
        ///   (2) when <paramref name="checkDescendants"/> is true and the path is a folder: an ANCESTOR of
        ///       such a folder (moving D:\Games that contains SteamLibrary). The descendant scan is
        ///       breadth-first, bounded to <see cref="AppScanMaxDepth"/> levels and
        ///       <see cref="AppScanMaxDirectories"/> folders, never follows reparse points, skips
        ///       node_modules/.git, and does not descend into Level C project roots (projects are
        ///       movable as intact units; their bin\Debug exe+dll outputs are not app fingerprints).
        /// Fingerprints are never applied to Known Folder roots themselves (Desktop, Downloads...).
        /// Directory probes are cached for 60 s, so per-item plan checks stay fast.
        /// </summary>
        public bool IsAppOrGameProtected(string canonicalPath, out string rule, bool checkDescendants = true)
        {
            return IsAppOrGameProtected(canonicalPath, out rule, checkDescendants, out _);
        }

        /// <summary>Overload that also reports whether the bounded descendant scan hit its budget.</summary>
        public bool IsAppOrGameProtected(string canonicalPath, out string rule, bool checkDescendants, out bool scanTruncated)
        {
            rule = null;
            scanTruncated = false;
            if (string.IsNullOrEmpty(canonicalPath)) return false;
            string c = TrimTrailing(canonicalPath);
            bool isDir;
            try { isDir = Directory.Exists(c); } catch { isDir = false; }

            // ---- (1) the path itself + ancestors (top-down so project context is known)
            var chain = new List<string>();
            string cur = isDir ? c : SafeParent(c);
            while (!string.IsNullOrEmpty(cur) && GetDepthBelowDriveRoot(cur) >= 1)
            {
                if (IsLevelARoot(cur)) break; // Known Folder roots and everything above them: no fingerprints
                chain.Add(cur);
                cur = SafeParent(cur);
            }
            chain.Reverse();

            bool underProject = false;
            foreach (string dir in chain)
            {
                string name = Path.GetFileName(dir);
                if (KnownLauncherNameSet.Contains(name) && IsLauncherNameProtected(dir, name))
                {
                    rule = name;
                    return true;
                }
                if (IsKnownFolderContentRoot(dir)) continue;
                var p = ProbeDirectory(dir);
                if (!p.Exists) continue;
                underProject |= p.ProjectManifest;
                if (p.Strong || (p.Weak && !underProject))
                {
                    rule = $"{p.Rule} ({dir})";
                    return true;
                }
            }

            if (!checkDescendants || !isDir) return false;

            // ---- (2) bounded descendant scan ("above" protection)
            var q = new Queue<(string Dir, int Depth, bool UnderProject)>();
            var rootProbe = ProbeDirectory(c);
            foreach (string sub in rootProbe.SubDirs)
            {
                if (NoDescendDirNames.Contains(sub)) continue;
                q.Enqueue((Path.Combine(c, sub), 1, underProject));
            }
            int visited = 0;
            while (q.Count > 0)
            {
                if (visited++ >= AppScanMaxDirectories) { scanTruncated = true; break; }
                var (d, depth, parentUnderProject) = q.Dequeue();
                string name = Path.GetFileName(d);
                if (KnownLauncherNameSet.Contains(name) && IsLauncherNameProtected(d, name))
                {
                    rule = $"{name} ({d})";
                    return true;
                }
                if (IsLevelARoot(d)) continue; // handled by the Level A ancestor rule
                var p = ProbeDirectory(d);
                if (!p.Exists) continue;
                bool up = parentUnderProject || p.ProjectManifest;
                if (p.Strong || (p.Weak && !up))
                {
                    rule = $"{p.Rule} ({d})";
                    return true;
                }
                if (p.ProjectManifest) continue; // Level C unit: movable intact, don't flag its build outputs
                if (depth >= AppScanMaxDepth)
                {
                    if (p.SubDirs.Count > 0) scanTruncated = true;
                    continue;
                }
                foreach (string sub in p.SubDirs)
                {
                    if (NoDescendDirNames.Contains(sub)) continue;
                    q.Enqueue((Path.Combine(d, sub), depth + 1, up));
                }
            }
            return false;
        }

        private static string SafeParent(string path)
        {
            try { return Path.GetDirectoryName(path); }
            catch { return null; }
        }

        public CloudRootKind GetCloudRootKind(string canonicalPath, out string cloudRoot)
        {
            cloudRoot = null;
            if (string.IsNullOrEmpty(canonicalPath)) return CloudRootKind.None;

            // Longest-prefix match (so a SharePoint shortcut inside Business OneDrive wins!)
            string bestRoot = null;
            CloudRootKind bestKind = CloudRootKind.None;
            lock (_rootsLock)
            {
                foreach (var kv in _cloudRoots)
                {
                    if (IsSameOrDescendant(kv.Key, canonicalPath))
                    {
                        if (bestRoot == null || kv.Key.Length > bestRoot.Length)
                        {
                            bestRoot = kv.Key;
                            bestKind = kv.Value;
                        }
                    }
                }
            }
            cloudRoot = bestRoot;
            return bestKind;
        }

        private static readonly HashSet<string> BuildOutputDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dist", "build", "out", "Output", "bin", "obj", "target", "Release", "Debug", "x64", "x86",
            "Executable", "Executables", "Artifacts", "installer", "installers", "__pycache__", ".pytest_cache",
        };

        private static readonly HashSet<string> DevTreeAncestorNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Code", "Projects", "Repos", "Workspace", "Workspaces", "Source", "Sources", "Dev",
        };

        private static readonly HashSet<string> DevCueFileExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".py", ".cs", ".cpp", ".cc", ".cxx", ".c", ".h", ".hpp", ".js", ".ts", ".rs", ".go", ".spec", ".sln", ".csproj", ".vcxproj",
        };

        private static readonly HashSet<string> DevCueFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CLAUDE.md", "README.md", "Makefile", "CMakeLists.txt", "package.json", "pyproject.toml", "setup.py", "requirements.txt", "Cargo.toml", "go.mod",
        };

        private static readonly HashSet<string> DevCueSubDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "src", "dev_tools", "scripts", "tests", "test", "include", "lib",
        };

        private static bool IsBuildOutputDirName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (BuildOutputDirNames.Contains(name)) return true;
            return name.StartsWith("build_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("build-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("dist_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("dist-", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True ONLY for a disposable developer build output folder (e.g. dist\, dist\PipelineApp, build_v2\,
        /// Executable\v2\PipelineApp, bin\Release) sitting inside a developer code tree or project, with NO
        /// strong game/app/launcher/VM markers and NO project manifest inside the target itself.
        /// Never true for installed apps, games, Level A/B roots, or project roots.
        /// </summary>
        public bool IsDisposableBuildOutput(string canonicalPath, out string buildLabel)
        {
            buildLabel = null;
            if (string.IsNullOrEmpty(canonicalPath)) return false;
            string c = TrimTrailing(canonicalPath);
            if (GetDepthBelowDriveRoot(c) < 2) return false;
            bool isDir;
            try { isDir = Directory.Exists(c); } catch { isDir = false; }
            if (!isDir)
            {
                // A file (e.g. project-built Setup.exe / .bin) inside a verified disposable build output folder
                bool isFile;
                try { isFile = File.Exists(c); } catch { isFile = false; }
                if (!isFile) return false;
                string parentDir = SafeParent(c);
                if (string.IsNullOrEmpty(parentDir)) return false;
                if (!IsDisposableBuildOutput(parentDir, out string parentLabel)) return false;
                buildLabel = $"{parentLabel}\\{Path.GetFileName(c)}";
                return true;
            }
            if (IsLevelARoot(c) || IsAncestorOfLevelARoot(c, out _) || IsLevelBProtected(c, out _)) return false;

            // Never treat a directory that itself carries a project manifest, src\ subdir, or strong app/game marker as disposable.
            var selfProbe = ProbeDirectory(c);
            if (!selfProbe.Exists || selfProbe.ProjectManifest || selfProbe.Strong) return false;
            if (selfProbe.SubDirs.Any(s => s.Equals("src", StringComparison.OrdinalIgnoreCase))) return false;

            // Bounded check: no strong game/launcher/VM markers inside descendants either.
            var q = new Queue<(string Dir, int Depth)>();
            q.Enqueue((c, 0));
            int visited = 0;
            while (q.Count > 0 && visited++ < AppScanMaxDirectories)
            {
                var (d, depth) = q.Dequeue();
                string dn = Path.GetFileName(d);
                if (KnownLauncherNameSet.Contains(dn) && IsLauncherNameProtected(d, dn)) return false;
                var p = ProbeDirectory(d);
                if (!p.Exists) continue;
                if (p.Strong) return false;
                if (depth > 0 && p.ProjectManifest) return false; // don't dispose a folder containing a nested source project
                if (depth >= AppScanMaxDepth) continue;
                foreach (string sub in p.SubDirs)
                {
                    if (NoDescendDirNames.Contains(sub)) continue;
                    q.Enqueue((Path.Combine(d, sub), depth + 1));
                }
            }

            // Must be a build-output folder or up to 2 levels inside one (e.g. dist\PipelineApp or Executable\v2\PipelineApp).
            string buildAncestor = null;
            string cur = c;
            for (int up = 0; up <= 2 && !string.IsNullOrEmpty(cur) && GetDepthBelowDriveRoot(cur) >= 1; up++)
            {
                if (IsLevelARoot(cur)) break;
                string seg = Path.GetFileName(cur);
                if (IsBuildOutputDirName(seg)) { buildAncestor = cur; break; }
                cur = SafeParent(cur);
            }
            if (buildAncestor == null) return false;

            string projectHost = SafeParent(buildAncestor);
            if (string.IsNullOrEmpty(projectHost) || IsLevelARoot(projectHost) || GetDepthBelowDriveRoot(projectHost) < 1)
                return false;

            // Must sit under a recognizable developer code tree or project host (manifest, dev ancestor like Code\, or dev cues).
            bool inDevTree = false;
            string anc = projectHost;
            while (!string.IsNullOrEmpty(anc) && GetDepthBelowDriveRoot(anc) >= 1)
            {
                if (IsLevelARoot(anc)) break;
                if (DevTreeAncestorNames.Contains(Path.GetFileName(anc))) { inDevTree = true; break; }
                var ap = ProbeDirectory(anc);
                if (ap.Exists && ap.ProjectManifest) { inDevTree = true; break; }
                anc = SafeParent(anc);
            }
            if (!inDevTree)
            {
                try
                {
                    var hostProbe = ProbeDirectory(projectHost);
                    if (hostProbe.Exists && hostProbe.SubDirs.Any(s => DevCueSubDirNames.Contains(s)))
                        inDevTree = true;
                    else
                    {
                        foreach (var fsi in new DirectoryInfo(Win32Native.ToLongPath(projectHost)).EnumerateFiles().Take(200))
                        {
                            if (DevCueFileNames.Contains(fsi.Name) || DevCueFileExts.Contains(fsi.Extension))
                            {
                                inDevTree = true;
                                break;
                            }
                        }
                    }
                }
                catch { }
            }
            if (!inDevTree) return false;

            buildLabel = $"{Path.GetFileName(projectHost)}\\{c.Substring(projectHost.Length).TrimStart('\\')}";
            return true;
        }

        /// <summary>
        /// Recycle-specific source guard: enforces the same Level A/B/reparse/fail-closed rules as
        /// <see cref="CheckMoveSourceAllowed"/> with recycle-accurate wording, and optionally permits
        /// recycling a verified disposable developer build output folder when <paramref name="allowBuildOutputs"/> is true.
        /// </summary>
        public bool CheckRecycleSourceAllowed(
            string rawSource,
            bool allowBuildOutputs,
            out string canonicalSource,
            out string reason,
            out bool canRetryAsBuildOutput)
        {
            reason = null;
            canonicalSource = null;
            canRetryAsBuildOutput = false;
            if (IsFailClosed)
            {
                reason = L.T("設定ファイル (local_mcp_config.json) が不正なため、ファイル操作を停止しています: ") + _config.LoadError;
                return false;
            }

            if (!TryCanonicalize(rawSource, mustExist: true, out canonicalSource, out uint tag, out bool isReparse, out reason))
                return false;

            if (GetDepthBelowDriveRoot(canonicalSource) < 1)
            {
                reason = L.T("ドライブルート自体は移動・削除できません。");
                return false;
            }

            if (isReparse && !Win32Native.IsAllowedWalkReparseTag(tag))
            {
                reason = L.T("シンボリックリンク・ジャンクション・特殊な再解析ポイントはごみ箱へ移動できません。");
                return false;
            }

            if (IsLevelARoot(canonicalSource))
            {
                reason = L.F("安全保護: 既知のルートフォルダ ({0}) 自体は削除できません（中のファイルは整理できます）。", Path.GetFileName(canonicalSource));
                return false;
            }

            if (IsAncestorOfLevelARoot(canonicalSource, out string aRoot))
            {
                reason = L.F("安全保護: 既知のルートフォルダ ({0}) を含むフォルダは削除できません。", aRoot);
                return false;
            }

            if (IsLevelBProtected(canonicalSource, out string rule))
            {
                reason = L.F("安全保護: システム・アプリ・保護対象パス ({0}) はごみ箱へ移動できません。", rule);
                return false;
            }

            if (IsAppOrGameProtected(canonicalSource, out string appRule, checkDescendants: true))
            {
                if (IsDisposableBuildOutput(canonicalSource, out string buildLabel))
                {
                    if (allowBuildOutputs) return true;
                    canRetryAsBuildOutput = true;
                    reason = L.F("安全保護: ビルド出力フォルダ ({0}) は既定で保護されています。再生成できるため削除してよいとユーザーが明示した場合は、allow_build_outputs: true で plan_recycle を再実行してください。", buildLabel);
                    return false;
                }
                reason = L.F("安全保護: ゲーム・アプリ・ツールチェーン ({0}) はごみ箱へ移動できません。", appRule);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Move / recycle / rename source check. Blocks: invalid config (fail-closed), drive roots,
        /// non-cloud reparse points, Level A roots AND their ancestors, Level B subtrees (inside, equal,
        /// above), and Level B(c) game/app/toolchain fingerprints on the path, its ancestors and (for
        /// folders) its descendants (see <see cref="IsAppOrGameProtected(string, out string, bool)"/>).
        /// </summary>
        public bool CheckMoveSourceAllowed(string rawSource, out string canonicalSource, out string reason)
        {
            reason = null;
            canonicalSource = null;
            if (IsFailClosed)
            {
                reason = L.T("設定ファイル (local_mcp_config.json) が不正なため、ファイル操作を停止しています: ") + _config.LoadError;
                return false;
            }

            if (!TryCanonicalize(rawSource, mustExist: true, out canonicalSource, out uint tag, out bool isReparse, out reason))
                return false;

            // Block moving drive root itself (C:\, D:\)
            if (GetDepthBelowDriveRoot(canonicalSource) < 1)
            {
                reason = L.T("ドライブルート自体は移動・削除できません。");
                return false;
            }

            // Block non-cloud reparse points (symlinks, junctions, app aliases, unknown tags)
            if (isReparse && !Win32Native.IsAllowedWalkReparseTag(tag))
            {
                reason = L.T("シンボリックリンク・ジャンクション・特殊な再解析ポイントは移動できません。");
                return false;
            }

            // Level A: cannot move the Known Folder root itself (files inside ARE allowed!)
            if (IsLevelARoot(canonicalSource))
            {
                reason = L.F("安全保護: 既知のルートフォルダ ({0}) 自体は移動できません（中のファイルは整理できます）。", Path.GetFileName(canonicalSource));
                return false;
            }

            // Level A: nor any ANCESTOR of a Known Folder root (Desktop redirected to D:\Data\Desktop -> D:\Data)
            if (IsAncestorOfLevelARoot(canonicalSource, out string aRoot))
            {
                reason = L.F("安全保護: 既知のルートフォルダ ({0}) を含むフォルダは移動できません。", aRoot);
                return false;
            }

            // Level B: bidirectional protection (blocks moving anything inside, above, or equal to protected subtrees)
            if (IsLevelBProtected(canonicalSource, out string rule))
            {
                reason = L.F("安全保護: システム・アプリ・保護対象パス ({0}) の移動は禁止されています。", rule);
                return false;
            }

            // Level B(c): games / launchers / toolchains / portable apps (inside, equal, above)
            if (IsAppOrGameProtected(canonicalSource, out string appRule, checkDescendants: true))
            {
                reason = L.F("安全保護: ゲーム・アプリ・ツールチェーン ({0}) の移動は禁止されています。", appRule);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Write destination check. Blocks invalid config (fail-closed), drive roots, writing EQUAL TO
        /// or INSIDE Level B subtrees, and writing into a game/app/toolchain folder (Level B(c) on the
        /// destination and all its ancestors). Writing into an ANCESTOR of a protected subtree
        /// (Documents\ beside Documents\Outlook Files) stays allowed.
        /// </summary>
        public bool CheckWriteDestinationAllowed(string rawDest, out string canonicalDest, out string reason)
        {
            reason = null;
            canonicalDest = null;
            if (IsFailClosed)
            {
                reason = L.T("設定ファイル (local_mcp_config.json) が不正なため、ファイル操作を停止しています: ") + _config.LoadError;
                return false;
            }

            if (!TryCanonicalize(rawDest, mustExist: false, out canonicalDest, out _, out _, out reason))
                return false;

            // Before any look at the place: "already exists" would tell what is in a private folder. Undo does not come here.
            if (IsPrivatePath(canonicalDest, resolveLinks: true))
            {
                reason = L.T("非公開対象 (privatePaths) の中には保存できません。");
                return false;
            }

            if (GetDepthBelowDriveRoot(canonicalDest) < 1)
            {
                reason = L.T("ドライブルート直下を上書きする指定はできません。");
                return false;
            }

            // Level B check on write destinations: block writing EQUAL TO or INSIDE protected subtrees
            // (blockAncestors: false so writing into Documents\ or %USERPROFILE%\ still works!).
            if (IsLevelBProtected(canonicalDest, out string rule, blockAncestors: false))
            {
                reason = L.F("安全保護: 保護対象パス ({0}) の中には保存できません。", rule);
                return false;
            }

            if (IsAppOrGameProtected(canonicalDest, out string appRule, checkDescendants: false))
            {
                reason = L.F("安全保護: ゲーム・アプリ・ツールチェーン ({0}) の中には保存できません。", appRule);
                return false;
            }

            return true;
        }

        /// <summary>
        /// One file or folder to be written somewhere below an allowed destination (ZIP entries). The destination itself may be
        /// an ancestor of protected places (Documents, the profile folder), so every place below it is checked as well: not
        /// protected, not private, and not reached through a link. <paramref name="checkedDirs"/> remembers the folders that passed.
        /// </summary>
        internal bool CheckWriteInside(string target, bool isDirectory, HashSet<string> checkedDirs, out string reason)
        {
            reason = null;
            string dir = TrimTrailing(isDirectory ? target : Path.GetDirectoryName(target));
            if (!checkedDirs.Contains(dir))
            {
                if (!CheckWriteDestinationAllowed(dir, out string canon, out reason)) return false;
                if (!string.Equals(TrimTrailing(canon), dir, StringComparison.OrdinalIgnoreCase))
                {
                    reason = L.F("安全保護: リンク（ジャンクション）の先には書き込めません: {0}", dir);
                    return false;
                }
                checkedDirs.Add(dir);
            }
            if (isDirectory) return true;
            if (IsLevelBProtected(target, out string rule, blockAncestors: false)) { reason = L.F("安全保護: 保護対象パス ({0}) の中には保存できません。", rule); return false; }
            if (IsPrivatePath(target)) { reason = L.T("非公開対象 (privatePaths) の中には保存できません。"); return false; }
            return true;
        }

        // ------------------------------------------------------------------ test / host hooks

        /// <summary>Registers an extra Level A (keep-root-in-place) Known Folder root (tests / redirected folders).</summary>
        internal void RegisterLevelARoot(string path, bool isContentRoot = true)
        {
            lock (_rootsLock) AddLevelARoot(path, isContentRoot);
            _probeCache.Clear();
        }

        /// <summary>Registers a cloud root (tests / hosts that know extra sync roots).</summary>
        internal void RegisterCloudRoot(string path, CloudRootKind kind)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (_rootsLock) _cloudRoots[TrimTrailing(path)] = kind;
        }

        /// <summary>Registers a localized Known Folder display name (tests).</summary>
        internal void RegisterLocalizedKnownFolder(string displayName, string realPath)
        {
            if (string.IsNullOrEmpty(displayName) || string.IsNullOrEmpty(realPath)) return;
            lock (_rootsLock) _localizedKnownFolders[displayName] = TrimTrailing(realPath);
        }

        // ------------------------------------------------------------------ static helpers

        public static bool IsSameVolume(string canonicalA, string canonicalB)
        {
            if (Win32Native.TryGetVolumeGuid(canonicalA, out string gA, out _) &&
                Win32Native.TryGetVolumeGuid(canonicalB, out string gB, out _))
            {
                return string.Equals(gA, gB, StringComparison.OrdinalIgnoreCase);
            }
            string rA = Path.GetPathRoot(canonicalA);
            string rB = Path.GetPathRoot(canonicalB);
            return !string.IsNullOrEmpty(rA) && string.Equals(rA, rB, StringComparison.OrdinalIgnoreCase);
        }

        public static int GetDepthBelowDriveRoot(string canonicalPath)
        {
            if (string.IsNullOrEmpty(canonicalPath)) return -1;
            string root = Path.GetPathRoot(canonicalPath);
            if (string.IsNullOrEmpty(root)) return -1;
            string trimmed = TrimTrailing(canonicalPath);
            if (string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase)) return 0;
            string rest = trimmed.Substring(root.Length).TrimStart('\\');
            return rest.Length == 0 ? 0 : rest.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries).Length;
        }

        public static bool IsSameOrDescendant(string parentPath, string candidatePath)
        {
            if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(candidatePath)) return false;
            string p = TrimTrailing(parentPath);
            string c = TrimTrailing(candidatePath);
            if (string.Equals(p, c, StringComparison.OrdinalIgnoreCase)) return true;
            if (!p.EndsWith(@"\", StringComparison.Ordinal)) p += @"\";
            return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
        }

        public static string TrimTrailing(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.Length == 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\')
                return path;
            return path.TrimEnd('\\');
        }
    }
}
