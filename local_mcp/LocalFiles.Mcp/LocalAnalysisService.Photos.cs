using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LocalFiles.Mcp
{
    /// <summary>Photos by the date they were taken, and photos that look alike. Read-only.</summary>
    public sealed partial class LocalAnalysisService
    {
        private static readonly HashSet<string> MovieExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mov", ".mp4", ".m4v", ".3gp", ".avi", ".mts", ".m2ts",
        };
        /// <summary>Files that belong to a photo of the same name (edits of an iPhone, settings of a photo program).</summary>
        private static readonly HashSet<string> SidecarExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".aae", ".xmp" };

        // ---- the files

        internal sealed class OwnFile
        {
            public string Path;
            public long Size;
            public DateTime ModifiedLocal;
        }

        internal sealed class WalkSkips
        {
            public int Cloud, NeverOrganize, ProjectOrApp, UnreadableFolders;
        }

        /// <summary>The user's own files of these kinds: not private, not in a folder that is never organized, not part of a program, not online-only.</summary>
        private List<OwnFile> OwnFiles(List<string> rawRoots, bool includeSubfolders, Func<string, bool> wanted, WalkSkips skips, CancellationToken ct)
        {
            var never = NeverOrganizeOverride ?? NeverOrganizeFilter();
            var found = new Dictionary<string, OwnFile>(StringComparer.OrdinalIgnoreCase);
            var volumes = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in NormalizeRootsOrDefault(rawRoots))
            {
                if (never(root)) { skips.NeverOrganize++; continue; }
                var vol = DetectVolume(root);
                if (vol.VolumeGuid == null) continue;
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    string cur = stack.Pop();
                    foreach (var e in ListFolder(cur, vol, ref skips.UnreadableFolders))
                    {
                        if (e.IsReparsePoint && !Win32Native.IsAllowedWalkReparseTag(e.ReparseTag)) continue;
                        string full = Path.Combine(cur, e.Name);
                        if (e.IsDirectory)
                        {
                            if (!includeSubfolders || _guard.IsPrivatePath(full) || _guard.IsLevelBProtected(full, out _, blockAncestors: false)) continue;
                            if (e.Name.StartsWith(".", StringComparison.Ordinal) || e.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                            if (never(full)) { skips.NeverOrganize++; continue; }
                            stack.Push(full);
                            continue;
                        }
                        if (!wanted(Path.GetExtension(e.Name)) || _guard.IsPrivatePath(full)) continue;
                        if (e.IsCloudOnly) { skips.Cloud++; continue; }
                        if (IsBuildOrRuntimeSubpath(full)) { skips.ProjectOrApp++; continue; }
                        found[full] = new OwnFile { Path = full, Size = e.SizeBytes, ModifiedLocal = DateTimeOffset.FromUnixTimeMilliseconds(e.ModifiedUtcMs).LocalDateTime };
                        volumes[full] = (vol.VolumeGuid, vol.MountPath);
                    }
                }
            }
            if (_index != null && found.Count > 0)
                foreach (string inside in _index.GetPathsInsideProjectOrApp(found.Keys.ToList(), p => volumes.TryGetValue(p, out var v) ? v : (null, null)) ?? new HashSet<string>())
                    if (found.Remove(inside)) skips.ProjectOrApp++;
            return found.Values.Where(f => !IsHardlinkOfPrivatePath(f.Path)).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // ---- photos by date

        internal sealed class PhotoDates
        {
            public List<OrganizeBucket> Buckets = new List<OrganizeBucket>();
            public int Files, FromCamera, FromName, FromFile, AlreadyThere, NotShown;
            public WalkSkips Skips = new WalkSkips();
        }

        // 20260312, 2026-03-12, 2026_03_12 ... also followed by a time of six digits.
        private static readonly Regex DateInNameRx = new Regex(@"(?<!\d)(?<y>19[89]\d|20\d\d)(?<s>[-_.]?)(?<m>0[1-9]|1[0-2])\k<s>(?<d>0[1-9]|[12]\d|3[01])(?=\D|$|\d{6}(?!\d))", RegexOptions.Compiled);

        internal static DateTime? DateInName(string name, DateTime now)
        {
            foreach (Match m in DateInNameRx.Matches(name ?? ""))
                if (DateTime.TryParseExact(m.Groups["y"].Value + m.Groups["m"].Value + m.Groups["d"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d <= now.AddDays(1))
                    return d;
            return null;
        }

        /// <summary>The date the camera wrote into the picture; null when there is none (screenshots, pictures from chat apps).</summary>
        internal static DateTime? DateTaken(string path, DateTime now)
        {
            var u = new PipelineUnit();
            try
            {
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    ImagePipelineAdapter.ReadDimensions(fs, u);
            }
            catch (Exception) { return null; }
            return DateTime.TryParseExact(u.DateTaken ?? "", "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                && d.Year >= 1985 && d <= now.AddDays(1) ? d : (DateTime?)null;
        }

        /// <summary>One group per year or month under <paramref name="destination"/>: 2026\2026-03. Oldest first, at most <paramref name="max"/> files.</summary>
        internal PhotoDates PhotosByDate(string folder, bool includeSubfolders, string destination, bool byYear, int max, CancellationToken ct)
        {
            var res = new PhotoDates();
            if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("folder");
            var files = OwnFiles(new List<string> { folder }, includeSubfolders, x => PictureExts.Contains(x) || MovieExts.Contains(x) || SidecarExts.Contains(x), res.Skips, ct);
            var now = DateTime.Now;
            string Stem(string p) => Path.Combine(Path.GetDirectoryName(p) ?? "", Path.GetFileNameWithoutExtension(p));

            var camera = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(files.Where(f => PictureExts.Contains(Path.GetExtension(f.Path))),
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(2, Math.Min(6, Environment.ProcessorCount)) },
                f => { if (DateTaken(f.Path, now) is DateTime d) camera.AddOrUpdate(Stem(f.Path), d, (_, other) => d < other ? d : other); });

            // The film of a live photo and the edits of a photo go where the photo goes: one date for all files of one name.
            int Rank(OwnFile f) { string x = Path.GetExtension(f.Path); return PictureExts.Contains(x) ? 0 : MovieExts.Contains(x) ? 1 : 2; }
            var sets = new List<(List<OwnFile> Files, DateTime Date, int From)>();
            foreach (var g in files.GroupBy(f => Stem(f.Path), StringComparer.OrdinalIgnoreCase))
            {
                var lead = g.OrderBy(Rank).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).First();
                if (Rank(lead) == 2) continue;   // edits without their photo
                DateTime date;
                int from;
                if (camera.TryGetValue(g.Key, out var d)) { date = d; from = 0; }
                else if (DateInName(Path.GetFileName(lead.Path), now) is DateTime n) { date = n; from = 1; }
                else { date = lead.ModifiedLocal; from = 2; }
                string dest = Path.Combine(destination, date.ToString("yyyy", CultureInfo.InvariantCulture));
                if (!byYear) dest = Path.Combine(dest, date.ToString("yyyy-MM", CultureInfo.InvariantCulture));
                if (string.Equals(Path.GetDirectoryName(lead.Path), dest.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) { res.AlreadyThere += g.Count(); continue; }
                sets.Add((g.ToList(), date, from));
            }
            // Never a photo in this plan and its film or edits in the next one.
            var dated = new List<(OwnFile File, DateTime Date)>();
            foreach (var set in sets.OrderBy(x => x.Date).ThenBy(x => x.Files[0].Path, StringComparer.OrdinalIgnoreCase))
            {
                if (res.NotShown > 0 || dated.Count + set.Files.Count > max) { res.NotShown += set.Files.Count; continue; }
                dated.AddRange(set.Files.Select(f => (f, set.Date)));
                if (set.From == 0) res.FromCamera += set.Files.Count; else if (set.From == 1) res.FromName += set.Files.Count; else res.FromFile += set.Files.Count;
            }
            res.Files = dated.Count;
            foreach (var g in dated.GroupBy(x => x.Date.ToString(byYear ? "yyyy" : "yyyy-MM", CultureInfo.InvariantCulture)))
            {
                string dest = Path.Combine(destination, g.Key.Substring(0, 4));
                res.Buckets.Add(new OrganizeBucket { Name = g.Key, DestinationDir = byYear ? dest : Path.Combine(dest, g.Key), Sources = g.Select(x => x.File.Path).ToList() });
            }
            return res;
        }

        // ---- photos that look alike

        private const int Side = 32;

        internal sealed class PhotoPrint
        {
            public string Path;
            public long Size;
            public int Width, Height;
            public ulong Across, Down;   // is each point brighter than the one beside / below it
            public byte[] Small;         // 32 x 32, grey
            public double Mean, Spread;
        }

        private static byte[] Shrink(byte[] src, int w, int h, int dw, int dh)
        {
            var dst = new byte[dw * dh];
            for (int y = 0; y < dh; y++)
            {
                int y0 = y * h / dh, y1 = Math.Max(y0 + 1, (y + 1) * h / dh);
                for (int x = 0; x < dw; x++)
                {
                    int x0 = x * w / dw, x1 = Math.Max(x0 + 1, (x + 1) * w / dw);
                    long sum = 0;
                    for (int yy = y0; yy < y1; yy++) for (int xx = x0; xx < x1; xx++) sum += src[yy * w + xx];
                    dst[y * dw + x] = (byte)(sum / ((y1 - y0) * (x1 - x0)));
                }
            }
            return dst;
        }

        /// <summary>Null: Windows cannot read the picture.</summary>
        internal static PhotoPrint ReadPrint(string path)
        {
            try
            {
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length < 100 || fs.Length > 200L * 1024 * 1024) return null;
                    var frame = BitmapFrame.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                    int w = frame.PixelWidth, h = frame.PixelHeight, exif = 1;
                    try { if ((frame.Metadata as BitmapMetadata)?.GetQuery("System.Photo.Orientation") is ushort o) exif = o; } catch (Exception) { }   // the kind of file has no such entry
                    if (w < 64 || h < 64) return null;   // icons
                    if ((long)w * h > 400_000_000 || Math.Max(w, h) / Math.Min(w, h) > 50) return null;   // no photo, and it can take all the memory
                    fs.Position = 0;
                    var img = new BitmapImage();
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    img.DecodePixelWidth = 128;   // a JPEG is read small at once: much faster than the whole picture
                    img.Rotation = exif == 3 || exif == 4 ? Rotation.Rotate180 : exif == 5 || exif == 6 ? Rotation.Rotate90 : exif == 7 || exif == 8 ? Rotation.Rotate270 : Rotation.Rotate0;
                    img.StreamSource = fs;
                    img.EndInit();
                    img.Freeze();
                    var grey = new FormatConvertedBitmap(img, PixelFormats.Gray8, null, 0);
                    int gw = grey.PixelWidth, gh = grey.PixelHeight;
                    if (gw < 9 || gh < 9) return null;
                    var px = new byte[gw * gh];
                    grey.CopyPixels(px, gw, 0);
                    bool turned = exif >= 5 && exif <= 8;
                    var p = new PhotoPrint { Path = path, Size = fs.Length, Width = turned ? h : w, Height = turned ? w : h, Small = Shrink(px, gw, gh, Side, Side) };
                    byte[] a = Shrink(px, gw, gh, 9, 8), d = Shrink(px, gw, gh, 8, 9);
                    for (int y = 0; y < 8; y++)
                        for (int x = 0; x < 8; x++)
                        {
                            if (a[y * 9 + x] > a[y * 9 + x + 1]) p.Across |= 1UL << (y * 8 + x);
                            if (d[y * 8 + x] > d[(y + 1) * 8 + x]) p.Down |= 1UL << (y * 8 + x);
                        }
                    p.Mean = p.Small.Average(v => (double)v);
                    p.Spread = Math.Sqrt(p.Small.Average(v => (v - p.Mean) * (v - p.Mean)));
                    return p;
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>Two names of one file on the disk (hard links) are not two photos.</summary>
        private static string FileKey(string path)
        {
            string root = Path.GetPathRoot(path);
            return Win32Native.TryGetFileIdBlob(path, string.Equals(Win32Native.GetFileSystemName(root), "ReFS", StringComparison.OrdinalIgnoreCase), out byte[] id) && id != null
                ? root.ToUpperInvariant() + BitConverter.ToString(id) : path;
        }

        private static int Bits(ulong v)
        {
            v -= (v >> 1) & 0x5555555555555555UL;
            v = (v & 0x3333333333333333UL) + ((v >> 2) & 0x3333333333333333UL);
            return (int)((((v + (v >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL) >> 56);
        }

        /// <summary>The same moment, or the same picture saved again. Strict on purpose: two pages of text or two plain walls are not alike.</summary>
        internal static bool LookAlike(PhotoPrint a, PhotoPrint b)
        {
            if (Bits(a.Across ^ b.Across) + Bits(a.Down ^ b.Down) > 24) return false;
            double ra = (double)a.Width / a.Height, rb = (double)b.Width / b.Height;
            if (Math.Abs(ra / rb - 1) > 0.03 || a.Spread < 6 || b.Spread < 6) return false;
            double diff = 0;
            for (int i = 0; i < a.Small.Length; i++) diff += Math.Abs((a.Small[i] - a.Mean) - (b.Small[i] - b.Mean));
            return diff / a.Small.Length <= Math.Min(10, 0.22 * Math.Min(a.Spread, b.Spread));
        }

        public object FindSimilarPhotos(List<string> rawRoots, bool includeSubfolders = true, int limit = 100, int timeBudgetSec = 120, CancellationToken ct = default)
        {
            limit = Math.Max(1, Math.Min(300, limit));
            var skips = new WalkSkips();
            var files = OwnFiles(rawRoots, includeSubfolders, PictureExts.Contains, skips, ct);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var prints = new PhotoPrint[files.Count];
            int unchecked_ = 0, unreadable = 0;
            try
            {
                Parallel.For(0, files.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2)) }, i =>
                {
                    if (sw.Elapsed.TotalSeconds > timeBudgetSec) { Interlocked.Increment(ref unchecked_); return; }
                    if (Win32Native.IsLiveCloudOnly(files[i].Path)) { Interlocked.Increment(ref skips.Cloud); return; }
                    if ((prints[i] = ReadPrint(files[i].Path)) == null) Interlocked.Increment(ref unreadable);
                });
            }
            catch (AggregateException ae) when (ae.InnerExceptions.All(x => x is OperationCanceledException)) { throw new OperationCanceledException(ct); }

            // The best one leads its group and is kept: most pixels, then the largest file. Every other one must look like that one,
            // so a long series cannot turn step by step into something else.
            var left = prints.Where(p => p != null).OrderByDescending(p => (long)p.Width * p.Height).ThenByDescending(p => p.Size)
                .ThenBy(p => CopySuffixRx.IsMatch(Path.GetFileNameWithoutExtension(p.Path)) ? 1 : 0).ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList();
            int readable = left.Count;
            var groups = new List<List<PhotoPrint>>();
            var taken = new bool[left.Count];
            for (int i = 0; i < left.Count; i++)
            {
                if (taken[i]) continue;
                ct.ThrowIfCancellationRequested();
                List<PhotoPrint> g = null;
                HashSet<string> same = null;
                for (int k = i + 1; k < left.Count; k++)
                    if (!taken[k] && LookAlike(left[i], left[k]))
                    {
                        taken[k] = true;
                        if (g == null) { g = new List<PhotoPrint> { left[i] }; same = new HashSet<string>(StringComparer.Ordinal) { FileKey(left[i].Path) }; }
                        if (same.Add(FileKey(left[k].Path))) g.Add(left[k]);
                    }
                if (g != null && g.Count > 1) groups.Add(g);
            }
            groups = groups.OrderByDescending(g => g.Skip(1).Sum(p => p.Size)).ThenBy(g => g[0].Path, StringComparer.OrdinalIgnoreCase).ToList();
            return new
            {
                similar = true,
                duplicate_snapshot_id = "similar-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                group_count = groups.Count,
                groups_shown = Math.Min(limit, groups.Count),
                total_duplicate_files = groups.Sum(g => g.Count - 1),
                total_reclaimable_bytes = groups.Sum(g => g.Skip(1).Sum(p => p.Size)),
                photos_checked = readable,
                unreadable_files = unreadable,
                unreadable_folders = skips.UnreadableFolders,
                skipped_cloud_only = skips.Cloud,
                skipped_never_organize = skips.NeverOrganize,
                skipped_project_or_app = skips.ProjectOrApp,
                unchecked_files = unchecked_,
                complete = unchecked_ == 0,
                groups = groups.Take(limit).Select((g, i) => new
                {
                    group_index = i + 1,
                    size_bytes = g[0].Size,
                    copy_count = g.Count - 1,
                    reclaimable_bytes = g.Skip(1).Sum(p => p.Size),
                    recommended_keep = TextFolding.EscapeBidi(g[0].Path),
                    duplicates = g.Skip(1).Select(p => TextFolding.EscapeBidi(p.Path)).ToList(),
                    sizes = g.Select(p => p.Size).ToList(),
                    pixels = g.Select(p => p.Width + "×" + p.Height).ToList(),
                }).ToList(),
            };
        }
    }
}
