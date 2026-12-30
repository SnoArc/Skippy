using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Computes safe subfolder group names for plan_local_results:
    ///   - alpha: strips configurable prefixes ((仮称), 【様式-1】, leading brackets/punctuation),
    ///     normalizes NFKC (key only), strips Latin diacritics (É->E), folds small kana & dakuten
    ///     (が/ｶﾞ->か行, ぱ->は行, ヴ->あ行, skips leading ー), and resolves Kanji readings via
    ///     Windows IFELanguage (MSIME.Japan) on a dedicated STA thread with an in-memory cache.
    ///   - type: dot-files (.gitignore) -> その他; Windows reserved names (CON/AUX/NUL/COM1..9/LPT1..9) -> _AUX.
    ///   - created_year / created_year_month / modified_year / modified_year_month / year_type / project_type:
    ///     clamps bogus years (< 1985 or > now + 1 day) to その他.
    /// </summary>
    public sealed class AlphaGrouper : IDisposable
    {
        private static readonly HashSet<string> ReservedWindowsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        private static readonly Regex LeadingBracketBlock = new Regex(
            @"^(?:【[^】]{1,24}】|\[[^\]]{1,24}\]|\(仮称[)）]|（仮称[)）])+",
            RegexOptions.Compiled);

        private readonly List<string> _stripPrefixes;
        private readonly ConcurrentDictionary<string, string> _kanjiCache = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private int _noAnswer;   // times in a row that the Japanese input did not answer
        private readonly StaImeWorker _imeWorker;

        public AlphaGrouper(IEnumerable<string> stripPrefixes = null)
        {
            _stripPrefixes = new List<string>();
            if (stripPrefixes != null)
            {
                foreach (string p in stripPrefixes)
                    if (!string.IsNullOrEmpty(p)) _stripPrefixes.Add(p);
            }
            _imeWorker = new StaImeWorker();
        }

        public static bool IsReservedWindowsName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            string stem = name.Trim().TrimEnd('.');
            int dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            return ReservedWindowsNames.Contains(stem);
        }

        public static string SafeTypeFolderName(string fileName, bool isDirectory)
        {
            if (isDirectory) return "フォルダ";
            if (string.IsNullOrEmpty(fileName)) return "その他";
            int lastDot = fileName.LastIndexOf('.');
            // Dot-files like .gitignore or .env have NO extension (lastDot == 0)
            if (lastDot <= 0 || lastDot >= fileName.Length - 1) return "その他";
            string ext = fileName.Substring(lastDot + 1).Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(ext)) return "その他";
            if (ReservedWindowsNames.Contains(ext)) return "_" + ext;
            foreach (char c in Path.GetInvalidFileNameChars())
                ext = ext.Replace(c, '_');
            return ext;
        }

        public string ComputeGroupSubfolder(
            string groupBy,
            string fileName,
            bool isDirectory,
            long createdUtcMs,
            long modifiedUtcMs,
            string projectType)
        {
            string mode = (groupBy ?? "none").Trim().ToLowerInvariant();
            switch (mode)
            {
                case "":
                case "none":
                    return "";
                case "alpha":
                    return GetAlphaBucket(fileName);
                case "type":
                    return SafeTypeFolderName(fileName, isDirectory);
                case "created_year":
                    return FormatSafeYear(createdUtcMs);
                case "created_year_month":
                    return FormatSafeYearMonth(createdUtcMs);
                case "year":
                case "modified_year":
                    return FormatSafeYear(modifiedUtcMs);
                case "year_month":
                case "modified_year_month":
                    return FormatSafeYearMonth(modifiedUtcMs);
                case "year_type":
                    return Path.Combine(FormatSafeYear(modifiedUtcMs), SafeTypeFolderName(fileName, isDirectory));
                case "project_type":
                    return FormatProjectTypeFolder(projectType);
                default:
                    return "";
            }
        }

        public string GetAlphaBucket(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "その他";

            // Strip configured prefixes (e.g. (仮称), （仮称）) and leading bracket blocks like 【様式-1】
            string s = name.Trim();
            bool changed = true;
            while (changed && s.Length > 0)
            {
                changed = false;
                foreach (string pref in _stripPrefixes)
                {
                    if (s.StartsWith(pref, StringComparison.OrdinalIgnoreCase))
                    {
                        s = s.Substring(pref.Length).TrimStart();
                        changed = true;
                    }
                }
                var m = LeadingBracketBlock.Match(s);
                if (m.Success && m.Length > 0)
                {
                    s = s.Substring(m.Length).TrimStart();
                    changed = true;
                }
            }

            // Normalize NFKC (for grouping key only — never written back as filename!)
            s = TextFolding.SafeNormalize(s, NormalizationForm.FormKC);

            // Skip leading punctuation / spaces / prolonged sound mark ー
            int idx = 0;
            while (idx < s.Length && IsSkippableLeadingChar(s[idx]))
                idx++;
            if (idx >= s.Length) return "その他";

            string tail = s.Substring(idx);
            char first = tail[0];

            // Digits (full-width already folded to ASCII 0-9 by NFKC)
            if (first >= '0' && first <= '9') return "0-9";

            // Latin letters (strip diacritics via FormD: É -> E)
            char latin = TryGetAsciiLatinUpper(first);
            if (latin != '\0') return latin.ToString();

            // Kana directly
            string kanaRow = TryMapKanaToGojuonRow(first);
            if (kanaRow != null) return kanaRow;

            // Kanji -> resolve reading via dedicated STA IFELanguage (MSIME.Japan)
            if (IsCjkIdeograph(first))
            {
                string prefix = TakeKanjiRun(tail, maxChars: 12);
                if (!_kanjiCache.TryGetValue(prefix, out string reading) && _noAnswer < 3)   // it hangs: do not wait 2 s for every name
                {
                    reading = _imeWorker.GetPhoneticReading(prefix);
                    if (reading == null) Interlocked.Increment(ref _noAnswer);
                    else { _kanjiCache[prefix] = reading; Interlocked.Exchange(ref _noAnswer, 0); }
                }
                if (!string.IsNullOrEmpty(reading))
                {
                    string rNorm = TextFolding.SafeNormalize(reading, NormalizationForm.FormKC);
                    for (int i = 0; i < rNorm.Length; i++)
                    {
                        string row = TryMapKanaToGojuonRow(rNorm[i]);
                        if (row != null) return row;
                    }
                }
            }

            return "その他";
        }

        private static bool IsSkippableLeadingChar(char c) =>
            char.IsWhiteSpace(c) || c == '【' || c == '】' || c == '「' || c == '」' ||
            c == '『' || c == '』' || c == '(' || c == ')' || c == '[' || c == ']' ||
            c == '#' || c == '_' || c == '-' || c == '・' || c == 'ー' || c == '.' || c == '、';

        private static char TryGetAsciiLatinUpper(char c)
        {
            if (c >= 'A' && c <= 'Z') return c;
            if (c >= 'a' && c <= 'z') return char.ToUpperInvariant(c);
            string decomp = c.ToString().Normalize(NormalizationForm.FormD);
            if (decomp.Length > 0)
            {
                char baseCh = char.ToUpperInvariant(decomp[0]);
                if (baseCh >= 'A' && baseCh <= 'Z') return baseCh;
            }
            return '\0';
        }

        private static bool IsCjkIdeograph(char c) =>
            (c >= '\u4E00' && c <= '\u9FFF') ||
            (c >= '\u3400' && c <= '\u4DBF') ||
            (c >= '\uF900' && c <= '\uFAFF');

        private static string TakeKanjiRun(string s, int maxChars)
        {
            int len = Math.Min(s.Length, maxChars);
            int end = 0;
            while (end < len && (IsCjkIdeograph(s[end]) || (s[end] >= '\u3041' && s[end] <= '\u30FA')))
                end++;
            return end > 0 ? s.Substring(0, end) : s.Substring(0, 1);
        }

        /// <summary>
        /// Maps Hiragana/Katakana (incl. small kana, dakuten/handakuten, ヴ -> あ行) to Gojuon row.
        /// </summary>
        internal static string TryMapKanaToGojuonRow(char c)
        {
            // Fold Katakana (ァ..ヶ, ヴ) -> Hiragana (ぁ..ゖ, ゔ)
            if (c >= '\u30A1' && c <= '\u30F6') c = (char)(c - 0x60);
            if (c < '\u3041' || c > '\u3096') return null;

            // Strip dakuten / handakuten via NFD decomposition (が -> か + ゙, ぱ -> は + ゚, ゔ -> う + ゙)
            string d = c.ToString().Normalize(NormalizationForm.FormD);
            char baseKana = d[0];

            if (baseKana >= 'ぁ' && baseKana <= 'お') return "あ行";
            if ((baseKana >= 'か' && baseKana <= 'こ') || baseKana == 'ゕ' || baseKana == 'ゖ') return "か行";
            if (baseKana >= 'さ' && baseKana <= 'そ') return "さ行";
            if (baseKana >= 'た' && baseKana <= 'と') return "た行";
            if (baseKana >= 'な' && baseKana <= 'の') return "な行";
            if (baseKana >= 'は' && baseKana <= 'ほ') return "は行";
            if (baseKana >= 'ま' && baseKana <= 'も') return "ま行";
            if (baseKana >= 'ゃ' && baseKana <= 'よ') return "や行";
            if (baseKana >= 'ら' && baseKana <= 'ろ') return "ら行";
            if (baseKana >= 'ゎ' && baseKana <= 'ん') return "わ行";
            return null;
        }

        private static string FormatSafeYear(long unixMs)
        {
            if (!TryValidLocalDate(unixMs, out DateTime local)) return "その他";
            return local.Year.ToString("0000", CultureInfo.InvariantCulture);
        }

        private static string FormatSafeYearMonth(long unixMs)
        {
            if (!TryValidLocalDate(unixMs, out DateTime local)) return "その他";
            return local.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        private static bool TryValidLocalDate(long unixMs, out DateTime local)
        {
            local = default;
            if (unixMs <= 0) return false;
            try
            {
                local = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().DateTime;
                if (local.Year < 1985 || local > DateTime.Now.AddDays(1)) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string FormatProjectTypeFolder(string projectType)
        {
            if (string.IsNullOrWhiteSpace(projectType)) return "その他";
            switch (projectType.Trim().ToLowerInvariant())
            {
                case "unity": return "Unity";
                case "unreal": return "Unreal";
                case "godot": return "Godot";
                case "rpgmaker": return "RPGMaker";
                case "csharp": return "CSharp";
                case "cpp": return "Cpp";
                case "mixed": return "CSharp_Cpp";
                case "python": return "Python";
                case "node": return "Node";
                case "rust": return "Rust";
                case "go": return "Go";
                case "java": return "Java";
                case "mobile": return "Mobile";
                case "ruby": return "Ruby";
                case "php": return "PHP";
                case "zig": return "Zig";
                case "elixir": return "Elixir";
                case "r": return "R";
                case "dataset": return "Dataset";
                case "ml_model": return "AI Model";
                case "library": return "Library";
                case "git": return "Git";
                default: return "その他";
            }
        }

        public void Dispose()
        {
            _imeWorker.Dispose();
        }

        /// <summary>
        /// Dedicated STA thread owning COM IFELanguage ("MSIME.Japan") so COM calls never fail
        /// on MTA ThreadPool workers and never write anything to stdout.
        /// </summary>
        private sealed class StaImeWorker : IDisposable
        {
            private readonly BlockingCollection<(string Input, System.Threading.Tasks.TaskCompletionSource<string> Done)> _queue =
                new BlockingCollection<(string, System.Threading.Tasks.TaskCompletionSource<string>)>();
            private readonly Thread _thread;
            private volatile bool _disposed;

            public StaImeWorker()
            {
                _thread = new Thread(RunLoop)
                {
                    IsBackground = true,
                    Name = "LocalFiles.IFELanguage.STA",
                };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
            }

            /// <summary>"" when there is no reading, null when the Japanese input did not answer in time.</summary>
            public string GetPhoneticReading(string kanjiText)
            {
                if (_disposed || string.IsNullOrEmpty(kanjiText)) return "";
                // Not something to dispose here: a late answer would then end the thread for good.
                var done = new System.Threading.Tasks.TaskCompletionSource<string>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    _queue.Add((kanjiText, done));
                    return done.Task.Wait(2000) ? done.Task.Result ?? "" : null;
                }
                catch { return ""; }
            }

            private void RunLoop()
            {
                IFELanguage ime = null;
                bool opened = false;
                try
                {
                    Type t = Type.GetTypeFromProgID("MSIME.Japan");
                    if (t != null)
                    {
                        ime = Activator.CreateInstance(t) as IFELanguage;
                        if (ime != null && ime.Open() == 0) opened = true;
                    }
                }
                catch
                {
                    ime = null;
                }

                try
                {
                    foreach (var item in _queue.GetConsumingEnumerable())
                    {
                        string reading = "";
                        try
                        {
                            if (opened && ime != null)
                            {
                                int hr = ime.GetPhonetic(item.Input, 1, -1, out string phonetic);
                                if (hr == 0 && !string.IsNullOrEmpty(phonetic)) reading = phonetic;
                            }
                        }
                        catch { }
                        item.Done.TrySetResult(reading);
                    }
                }
                finally
                {
                    if (ime != null)
                    {
                        try { if (opened) ime.Close(); } catch { }
                        try { Marshal.ReleaseComObject(ime); } catch { }
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { _queue.CompleteAdding(); } catch { }
                try { _thread.Join(1000); } catch { }
                _queue.Dispose();
            }

            [ComImport]
            [Guid("019F7152-E6DB-11D0-83C3-00C04FDDB82E")]
            [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IFELanguage
            {
                [PreserveSig] int Open();
                [PreserveSig] int Close();
                [PreserveSig] int GetJMorphResult(uint dwRequest, uint dwCMode, int cwchInput,
                    [MarshalAs(UnmanagedType.LPWStr)] string pwchInput, IntPtr pfCInfo, out IntPtr ppResult);
                [PreserveSig] int GetConversionModeCaps(ref uint pdwCaps);
                [PreserveSig] int GetPhonetic([MarshalAs(UnmanagedType.BStr)] string str, int start, int length,
                    [MarshalAs(UnmanagedType.BStr)] out string result);
            }
        }
    }
}
