using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalFiles.Mcp
{
    /// <summary>
    /// Search/grouping text normalization, LIKE escaping (fold BEFORE escape!), Bidi escaping,
    /// and strict Japanese/ISO date parsing.
    /// IMPORTANT: FoldForSearch uses NFKC and is strictly for comparison/grouping keys — NEVER
    /// apply it to real filesystem paths written to disk.
    /// </summary>
    public static class TextFolding
    {
        private static readonly Dictionary<char, char> VariantKanji = new Dictionary<char, char>
        {
            ['﨑'] = '崎',
            ['髙'] = '高',
            ['邊'] = '辺',
            ['邉'] = '辺',
            ['齋'] = '斉',
            ['齊'] = '斉',
            ['澤'] = '沢',
            ['廣'] = '広',
            ['櫻'] = '桜',
            ['濱'] = '浜',
            ['國'] = '国',
            ['舊'] = '旧',
            ['學'] = '学',
            ['會'] = '会',
            ['體'] = '体',
            ['圖'] = '図',
            ['鐵'] = '鉄',
            ['黑'] = '黒',
            ['瀨'] = '瀬',
            ['嶋'] = '島',
            ['嶌'] = '島',
            ['德'] = '徳',
            ['惠'] = '恵',
            ['眞'] = '真',
            ['實'] = '実',
            ['渡'] = '渡',
            ['栁'] = '柳',
            ['榮'] = '栄',
            ['萬'] = '万',
            ['條'] = '条',
            ['塚'] = '塚',
            ['塚'] = '塚',
            ['祥'] = '祥',
            ['福'] = '福',
            ['神'] = '神',
            ['都'] = '都',
            ['侮'] = '侮',
            ['僧'] = '僧',
            ['免'] = '免',
            ['勉'] = '勉',
            ['勤'] = '勤',
            ['卑'] = '卑',
            ['喝'] = '喝',
            ['嘆'] = '嘆',
            ['器'] = '器',
            ['塀'] = '塀',
            ['墨'] = '墨',
            ['層'] = '層',
            ['屮'] = '屮',
            ['悔'] = '悔',
            ['慨'] = '慨',
            ['憎'] = '憎',
            ['懲'] = '懲',
            ['敏'] = '敏',
            ['既'] = '既',
            ['暑'] = '暑',
            ['梅'] = '梅',
            ['海'] = '海',
            ['渚'] = '渚',
            ['漢'] = '漢',
            ['煮'] = '煮',
            ['爫'] = '爫',
            ['琢'] = '琢',
            ['碑'] = '碑',
            ['社'] = '社',
            ['祉'] = '祉',
            ['祈'] = '祈',
            ['祐'] = '祐',
            ['祖'] = '祖',
            ['祝'] = '祝',
            ['禍'] = '禍',
            ['禎'] = '禎',
            ['穀'] = '穀',
            ['突'] = '突',
            ['節'] = '節',
            ['練'] = '練',
            ['縉'] = '縉',
            ['繁'] = '繁',
            ['署'] = '署',
            ['者'] = '者',
            ['臭'] = '臭',
            ['艹'] = '艹',
            ['艹'] = '艹',
            ['著'] = '著',
            ['褐'] = '褐',
            ['視'] = '視',
            ['謁'] = '謁',
            ['謹'] = '謹',
            ['賓'] = '賓',
            ['贈'] = '贈',
            ['辶'] = '辶',
            ['逸'] = '逸',
            ['難'] = '難',
            ['響'] = '響',
            ['頻'] = '頻',
        };

        /// <summary>
        /// string.Normalize throws for half of a surrogate pair, which Windows allows in file names and damaged files hold:
        /// that half becomes U+FFFD, so one such name does not end the scan of the whole PC.
        /// </summary>
        public static string SafeNormalize(string s, NormalizationForm form)
        {
            try { return s.Normalize(form); }
            catch (ArgumentException)
            {
                var sb = new StringBuilder(s);
                for (int i = 0; i < sb.Length; i++)
                {
                    if (!char.IsSurrogate(sb[i])) continue;
                    if (char.IsHighSurrogate(sb[i]) && i + 1 < sb.Length && char.IsLowSurrogate(sb[i + 1])) i++;
                    else sb[i] = '\uFFFD';
                }
                try { return sb.ToString().Normalize(form); }
                catch (ArgumentException) { return sb.ToString(); }   // U+FFFE and the like
            }
        }

        /// <summary>
        /// Produces the folded comparison key (`name_fold`) used for case/width/kana/variant-kanji
        /// insensitive search. NEVER use this as a filesystem path or primary key!
        /// </summary>
        public static string FoldForSearch(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;

            // Step 1: NFKC composes Mac NFD (カ+゙ -> ガ, o+macron -> ō), converts half-width
            // katakana (ｴﾚﾍﾞｰﾀｰ -> エレベーター), full-width ASCII/digits/spaces, etc.
            string nfkc = TextFolding.SafeNormalize(input, NormalizationForm.FormKC);

            var sb = new StringBuilder(nfkc.Length);
            bool prevSpace = false;

            for (int i = 0; i < nfkc.Length; i++)
            {
                char c = nfkc[i];

                // Unify whitespace (including full-width ideographic space U+3000) to single ASCII space
                if (char.IsWhiteSpace(c) || c == '\u3000')
                {
                    if (!prevSpace)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                prevSpace = false;

                // Unify wave dash / full-width tilde
                if (c == '\u301C' || c == '\uFF5E' || c == '~')
                {
                    sb.Append('~');
                    continue;
                }

                // Unify hyphen / minus / en-dash / em-dash / horizontal bar / katakana-hiragana prolonged? No, keep ー (U+30FC) distinct!
                if (c == '\u2010' || c == '\u2011' || c == '\u2012' || c == '\u2013' ||
                    c == '\u2014' || c == '\u2015' || c == '\u2212' || c == '\uFF0D')
                {
                    sb.Append('-');
                    continue;
                }

                // Katakana (ァ..ヶ, U+30A1..U+30F6) -> Hiragana (ぁ..ゖ, U+3041..U+3096)
                if (c >= '\u30A1' && c <= '\u30F6')
                {
                    sb.Append((char)(c - 0x60));
                    continue;
                }

                // Variant kanji normalization
                if (VariantKanji.TryGetValue(c, out char mapped))
                {
                    sb.Append(mapped);
                    continue;
                }

                sb.Append(char.ToLowerInvariant(c));
            }

            return sb.ToString();
        }

        /// <summary>
        /// Folds the query FIRST (so NFKC turns ５０％ -> 50% and ＿ -> _), THEN escapes
        /// SQL LIKE metacharacters (\, %, _) using ESCAPE '\'.
        /// </summary>
        public static string FoldAndEscapeLike(string query)
        {
            string folded = FoldForSearch(query);
            return EscapeLike(folded);
        }

        public static string EscapeLike(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value
                .Replace(@"\", @"\\")
                .Replace("%", @"\%")
                .Replace("_", @"\_");
        }

        /// <summary>
        /// Escapes Unicode Bidi override/isolate control characters (e.g. U+202E RLO) so a hostile
        /// filename like "invoice\u202egpj.exe" cannot visually spoof "invoiceexe.jpg" on Plan Cards.
        /// </summary>
        public static string EscapeBidi(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
            bool hasBidi = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (IsBidiControl(text[i])) { hasBidi = true; break; }
            }
            if (!hasBidi) return text;

            var sb = new StringBuilder(text.Length + 16);
            foreach (char c in text)
            {
                if (IsBidiControl(c))
                    sb.AppendFormat(CultureInfo.InvariantCulture, "[U+{0:X4}]", (int)c);
                else
                    sb.Append(c);
            }
            return sb.ToString();
        }

        public static bool ContainsBidiControl(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++)
                if (IsBidiControl(text[i])) return true;
            return false;
        }

        private static bool IsBidiControl(char c) =>
            (c >= '\u202A' && c <= '\u202E') ||
            (c >= '\u2066' && c <= '\u2069') ||
            c == '\u200E' || c == '\u200F' || c == '\u061C';

        /// <summary>
        /// Converts a user glob pattern (e.g. "*.py", "report_2026*.pdf") into a folded SQL LIKE
        /// pattern. Folds literal segments first, escapes SQL wildcards, then maps * -> % and ? -> _.
        /// </summary>
        public static string GlobToFoldedLike(string glob)
        {
            if (string.IsNullOrWhiteSpace(glob)) return "%";
            var sb = new StringBuilder(glob.Length * 2);
            var literal = new StringBuilder();

            void FlushLiteral()
            {
                if (literal.Length == 0) return;
                sb.Append(FoldAndEscapeLike(literal.ToString()));
                literal.Clear();
            }

            foreach (char c in glob.Trim())
            {
                if (c == '*' || c == '＊')
                {
                    FlushLiteral();
                    sb.Append('%');
                }
                else if (c == '?' || c == '？')
                {
                    FlushLiteral();
                    sb.Append('_');
                }
                else
                {
                    literal.Append(c);
                }
            }
            FlushLiteral();
            return sb.ToString();
        }

        // ---- Strict Filename Date Parsing (v10: never misparses R2 / R00000 revision numbers!)

        private static readonly Regex RxIso8 = new Regex(
            @"(?<!\d)(19[89]\d|20[0-3]\d)[\-_\./]?(0[1-9]|1[0-2])[\-_\./]?(0[1-9]|[12]\d|3[01])(?!\d)",
            RegexOptions.Compiled);

        private static readonly Regex RxIso6 = new Regex(
            @"(?<!\d)(\d{2})(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(?=[\s_\-\.\u3000]|$)",
            RegexOptions.Compiled);

        private static readonly Regex RxJpEraFull = new Regex(
            @"(令和|平成|昭和)(元|\d{1,2})年(?:(\d{1,2})月(?:(\d{1,2})日)?)?",
            RegexOptions.Compiled);

        // Strict Reiwa/Heisei shorthand (plan: R8年, R8.04, 令和8年, 令和元年, H23.08 — never R2 / R00000 /
        // drawing revisions such as R2.10). Two accepted shapes:
        //   (a) Kanji-year form: R8年 / R8年4月 / R8年4月1日 (H likewise) — unambiguous, always accepted.
        //   (b) Dotted form: <R|H><Y>.<MM>[.<DD>] where MM (and DD) are EXACTLY two digits AND
        //       either MM is zero-padded (01–09) or the era year itself is written with two digits
        //       (R08.10, H23.10). A single-digit era year with an un-padded two-digit "month"
        //       (R2.10, R3.11, H2.12) is indistinguishable from a revision number and is REJECTED.
        //   Single-digit months (R8.4) are rejected, and the era year must not exceed the current
        //   era year + 1 (so R9.04 in 2026 = R8 is accepted, R30.01 is not).
        private static readonly Regex RxJpEraKanjiYear = new Regex(
            @"(?<![A-Za-z0-9])([RH])(\d{1,2})年(?:(\d{1,2})月(?:(\d{1,2})日)?)?",
            RegexOptions.Compiled);

        private static readonly Regex RxJpEraDotted = new Regex(
            @"(?<![A-Za-z0-9.])([RH])(\d{1,2})\.(\d{2})(?:\.(\d{2}))?(?![0-9]|\.[0-9])",
            RegexOptions.Compiled);

        /// <summary>
        /// Returns true if a dotted era shorthand (R8.04 / H23.08 / R08.10.15) is date-like under the
        /// strict rule documented on <see cref="RxJpEraDotted"/>. Exposed for tests/documentation.
        /// </summary>
        public static bool IsDottedEraTokenDateLike(string yearDigits, string monthDigits)
        {
            if (string.IsNullOrEmpty(yearDigits) || monthDigits == null || monthDigits.Length != 2) return false;
            if (monthDigits[0] == '0') return monthDigits[1] >= '1' && monthDigits[1] <= '9';
            // Month 10–12: only when the era year is written with two digits (R08.10, H23.10)
            return yearDigits.Length == 2 && (monthDigits == "10" || monthDigits == "11" || monthDigits == "12");
        }

        /// <summary>
        /// Attempts to extract a real calendar date embedded in a filename (e.g. 230415_意匠図.pdf,
        /// 2025-07-28_見積.xlsx, 令和元年5月, R8.04, H23.08). Rejects invalid month/day and drawing
        /// revision codes like R2 or R00000.
        /// </summary>
        public static bool TryParseFilenameDate(string fileName, out DateTime dateLocal)
        {
            dateLocal = default;
            if (string.IsNullOrWhiteSpace(fileName)) return false;

            string norm = TextFolding.SafeNormalize(fileName, NormalizationForm.FormKC);

            // 1. Full Japanese era (令和元年, 平成7年7月, 令和8年4月1日)
            var mEra = RxJpEraFull.Match(norm);
            if (mEra.Success)
            {
                string era = mEra.Groups[1].Value;
                int eraYear = mEra.Groups[2].Value == "元" ? 1 : int.Parse(mEra.Groups[2].Value, CultureInfo.InvariantCulture);
                int year = EraToGregorian(era, eraYear);
                int month = mEra.Groups[3].Success ? int.Parse(mEra.Groups[3].Value, CultureInfo.InvariantCulture) : 1;
                int day = mEra.Groups[4].Success ? int.Parse(mEra.Groups[4].Value, CultureInfo.InvariantCulture) : 1;
                if (TryBuildValidDate(year, month, day, out dateLocal)) return true;
            }

            // 2a. Strict shorthand era with 年 (R8年, R8年4月, H23年8月1日)
            foreach (Match mK in RxJpEraKanjiYear.Matches(norm))
            {
                string era = mK.Groups[1].Value == "R" ? "令和" : "平成";
                int eraYear = int.Parse(mK.Groups[2].Value, CultureInfo.InvariantCulture);
                if (!IsPlausibleEraYear(era, eraYear)) continue;
                int year = EraToGregorian(era, eraYear);
                int month = mK.Groups[3].Success ? int.Parse(mK.Groups[3].Value, CultureInfo.InvariantCulture) : 1;
                int day = mK.Groups[4].Success ? int.Parse(mK.Groups[4].Value, CultureInfo.InvariantCulture) : 1;
                if (TryBuildValidDate(year, month, day, out dateLocal)) return true;
            }

            // 2b. Strict dotted shorthand (R8.04, H23.08, R08.10.15 — never R2, R00000, R2.10, R8.4)
            foreach (Match mD in RxJpEraDotted.Matches(norm))
            {
                string yDigits = mD.Groups[2].Value;
                string mDigits = mD.Groups[3].Value;
                if (!IsDottedEraTokenDateLike(yDigits, mDigits)) continue;
                string era = mD.Groups[1].Value == "R" ? "令和" : "平成";
                int eraYear = int.Parse(yDigits, CultureInfo.InvariantCulture);
                if (!IsPlausibleEraYear(era, eraYear)) continue;
                int year = EraToGregorian(era, eraYear);
                int month = int.Parse(mDigits, CultureInfo.InvariantCulture);
                int day = mD.Groups[4].Success ? int.Parse(mD.Groups[4].Value, CultureInfo.InvariantCulture) : 1;
                if (TryBuildValidDate(year, month, day, out dateLocal)) return true;
            }

            // 3. 8-digit ISO (YYYYMMDD / YYYY-MM-DD / YYYY.MM.DD)
            var m8 = RxIso8.Match(norm);
            if (m8.Success)
            {
                int y = int.Parse(m8.Groups[1].Value, CultureInfo.InvariantCulture);
                int mo = int.Parse(m8.Groups[2].Value, CultureInfo.InvariantCulture);
                int d = int.Parse(m8.Groups[3].Value, CultureInfo.InvariantCulture);
                if (TryBuildValidDate(y, mo, d, out dateLocal)) return true;
            }

            // 4. 6-digit YYMMDD followed by delimiter (e.g. 230415_意匠図.pdf)
            var m6 = RxIso6.Match(norm);
            if (m6.Success)
            {
                int yy = int.Parse(m6.Groups[1].Value, CultureInfo.InvariantCulture);
                int y = yy >= 85 ? 1900 + yy : 2000 + yy;
                int mo = int.Parse(m6.Groups[2].Value, CultureInfo.InvariantCulture);
                int d = int.Parse(m6.Groups[3].Value, CultureInfo.InvariantCulture);
                if (TryBuildValidDate(y, mo, d, out dateLocal)) return true;
            }

            return false;
        }

        private static int EraToGregorian(string era, int eraYear)
        {
            if (eraYear < 1) return -1;
            switch (era)
            {
                case "令和": return eraYear <= 30 ? 2018 + eraYear : -1;
                case "平成": return eraYear <= 31 ? 1988 + eraYear : -1;
                case "昭和": return eraYear <= 64 ? 1925 + eraYear : -1;
                default: return -1;
            }
        }

        private static bool IsPlausibleEraYear(string era, int eraYear)
        {
            if (eraYear < 1) return false;
            if (era == "令和") return eraYear <= DateTime.Now.Year - 2018 + 1; // current Reiwa year + 1
            if (era == "平成") return eraYear <= 31;
            return true;
        }

        private static bool TryBuildValidDate(int year, int month, int day, out DateTime result)
        {
            result = default;
            if (year < 1985 || year > DateTime.Now.Year + 2) return false;
            if (month < 1 || month > 12) return false;
            if (day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
            result = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local);
            return true;
        }

        /// <summary>
        /// Parses flexible user date strings in local time (JST):
        ///   "this_year", "last_year", "last_7_days", "last_30_days", "today",
        ///   "YYYY", "YYYY-MM", "YYYY-MM-DD".
        /// When isEnd == true, expands to inclusive end-of-period (e.g. "2026-12" -> 2026-12-31 23:59:59.999).
        /// Returns UTC ticks (Unix milliseconds) for exact comparison against stored UTC timestamps.
        /// </summary>
        public static long? ParseFlexibleDateBoundUtcMs(string raw, bool isEnd, DateTime? nowLocalOverride = null)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            DateTime now = nowLocalOverride ?? DateTime.Now;
            string s = raw.Trim().ToLowerInvariant().Replace('/', '-');

            DateTime local;
            switch (s)
            {
                case "today":
                    local = isEnd
                        ? new DateTime(now.Year, now.Month, now.Day, 23, 59, 59, 999, DateTimeKind.Local)
                        : new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, 0, DateTimeKind.Local);
                    return new DateTimeOffset(local).ToUnixTimeMilliseconds();

                case "this_year":
                    local = isEnd
                        ? new DateTime(now.Year, 12, 31, 23, 59, 59, 999, DateTimeKind.Local)
                        : new DateTime(now.Year, 1, 1, 0, 0, 0, 0, DateTimeKind.Local);
                    return new DateTimeOffset(local).ToUnixTimeMilliseconds();

                case "last_year":
                    local = isEnd
                        ? new DateTime(now.Year - 1, 12, 31, 23, 59, 59, 999, DateTimeKind.Local)
                        : new DateTime(now.Year - 1, 1, 1, 0, 0, 0, 0, DateTimeKind.Local);
                    return new DateTimeOffset(local).ToUnixTimeMilliseconds();

                // last_N_days = exactly N calendar days INCLUDING today (today + the N-1 previous days)
                case "last_7_days":
                case "past_week":
                    local = isEnd
                        ? new DateTime(now.Year, now.Month, now.Day, 23, 59, 59, 999, DateTimeKind.Local)
                        : now.Date.AddDays(-6);
                    local = DateTime.SpecifyKind(local, DateTimeKind.Local);
                    return new DateTimeOffset(local).ToUnixTimeMilliseconds();

                case "last_30_days":
                case "past_month":
                    local = isEnd
                        ? new DateTime(now.Year, now.Month, now.Day, 23, 59, 59, 999, DateTimeKind.Local)
                        : now.Date.AddDays(-29);
                    local = DateTime.SpecifyKind(local, DateTimeKind.Local);
                    return new DateTimeOffset(local).ToUnixTimeMilliseconds();
            }

            string[] parts = s.Split(new[] { '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int y1) && y1 >= 1900 && y1 <= 2200)
            {
                local = isEnd
                    ? new DateTime(y1, 12, 31, 23, 59, 59, 999, DateTimeKind.Local)
                    : new DateTime(y1, 1, 1, 0, 0, 0, 0, DateTimeKind.Local);
                return new DateTimeOffset(local).ToUnixTimeMilliseconds();
            }

            if (parts.Length == 2
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int y2)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m2)
                && y2 >= 1900 && y2 <= 2200 && m2 >= 1 && m2 <= 12)
            {
                int lastDay = DateTime.DaysInMonth(y2, m2);
                local = isEnd
                    ? new DateTime(y2, m2, lastDay, 23, 59, 59, 999, DateTimeKind.Local)
                    : new DateTime(y2, m2, 1, 0, 0, 0, 0, DateTimeKind.Local);
                return new DateTimeOffset(local).ToUnixTimeMilliseconds();
            }

            if (parts.Length == 3
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int y3)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m3)
                && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int d3)
                && y3 >= 1900 && y3 <= 2200 && m3 >= 1 && m3 <= 12 && d3 >= 1 && d3 <= DateTime.DaysInMonth(y3, m3))
            {
                local = isEnd
                    ? new DateTime(y3, m3, d3, 23, 59, 59, 999, DateTimeKind.Local)
                    : new DateTime(y3, m3, d3, 0, 0, 0, 0, DateTimeKind.Local);
                return new DateTimeOffset(local).ToUnixTimeMilliseconds();
            }

            throw new ArgumentException($"日付の形式が正しくありません: '{raw}'（例: 2026, 2026-12, 2026-12-01, this_year, last_7_days）");
        }
    }
}
