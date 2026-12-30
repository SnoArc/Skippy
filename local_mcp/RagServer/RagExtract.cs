using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExcelDataReader;
using HtmlAgilityPack;
using UglyToad.PdfPig;

namespace RagServer
{
    /// <summary>
    /// The document reader: extract (--file / --url), links (--url --depth --max),
    /// and check (--section [--doc]). Zero Python required.
    /// </summary>
    internal static class RagExtract
    {
        private const int MaxSheetRows = 3000;
        private const string UserAgent = "Mozilla/5.0 (Skippy document import)";

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        private static readonly Encoding Cp932;

        private static readonly Regex FencedRx = new Regex(@"(?<!`)(`{3,})(?!`)[\s\S]*?(?<!`)\1(?!`)", RegexOptions.Compiled);
        private static readonly Regex SpaceRunRx = new Regex(@"[ \t\u3000]+", RegexOptions.Compiled);
        private static readonly Regex DotLeadersRx = new Regex(@"\s*[.．・…‥·]{5,}\s*", RegexOptions.Compiled);
        private static readonly Regex MultiBlankRx = new Regex(@"\n{3,}", RegexOptions.Compiled);
        private static readonly Regex ControlRx = new Regex(@"[\x00-\x08\x0b\x0c\x0e-\x1f]", RegexOptions.Compiled);
        private static readonly Regex ExtARx = new Regex(@"[\u3400-\u4DBF]", RegexOptions.Compiled);
        private static readonly Regex GapsRx = new Regex(@"(昭和|平成|令和|第|表|図)\s+(年|号|章|条|節|項|月)", RegexOptions.Compiled);
        private static readonly Regex SpacedRx = new Regex(@"(?:\b[a-zA-Z] ){3,}", RegexOptions.Compiled);
        private static readonly Regex HeadingStyleRx = new Regex(@"^(?:Heading|見出し)\s*([1-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlCommentRx = new Regex(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex OnlyNumPunctRx = new Regex(@"^[-\d\s._ー－()（）]+$", RegexOptions.Compiled);
        private static readonly Regex MetaCharsetRx = new Regex(@"charset\s*=\s*[""']?([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex LinkSkipRx = new Regex(
            @"/(login|logout|signin|signup|register|account|cart|search|contact|privacy|terms|policy|"
            + @"about|feed|rss|tag|tags|category|categories|author|comments?|share|wp-admin|wp-login|wp-json)(/|$)|"
            + @"\.(jpg|jpeg|png|gif|svg|webp|zip|exe|mp4|mp3|css|js)$|[?&](replytocom|share|print|lang)=",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> KnownCodeLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cpp", "c++", "c", "python", "py", "javascript", "js", "typescript", "ts",
            "bash", "sh", "shell", "json", "yaml", "yml", "xml", "html", "css", "sql",
            "rust", "go", "java", "csharp", "cs", "cmake", "powershell", "ps1", "markdown", "md",
        };

        static RagExtract()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Cp932 = Encoding.GetEncoding(932);
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; } catch { }
        }

        private const long MaxDownloadBytes = 100L * 1024 * 1024;   // URL pages / PDFs added to the knowledge base
        private const long MaxTextFileBytes = 50L * 1024 * 1024;    // local .txt / .md / .csv / .json / .html read whole

        /// <summary>Scan R2: reads a whole text-like file only up to <see cref="MaxTextFileBytes"/>.</summary>
        private static byte[] ReadTextFileCapped(string path)
        {
            using (var fs = RagFiles.OpenShared(path))
            {
                long len = fs.Length;
                if (len > MaxTextFileBytes)
                    throw new InvalidDataException($"File is too large to import as text ({len / (1024 * 1024)} MB > {MaxTextFileBytes / (1024 * 1024)} MB).");
                var ms = new MemoryStream((int)len);
                fs.CopyTo(ms);
                return ms.ToArray();
            }
        }

        internal static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = false,   // WebRedirects follows them
            };
            // Scan R1: a huge or endless response fails cleanly instead of filling memory (HttpClient default: 2 GB).
            var client = new HttpClient(new WebRedirects(handler)) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MaxDownloadBytes };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            return client;
        }

        private static string CleanProse(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = RagFiles.Nfkc(s).Replace("\r", "");
            s = SpaceRunRx.Replace(s, " ");
            s = DotLeadersRx.Replace(s, " … ");
            return MultiBlankRx.Replace(s, "\n\n");
        }

        public static string CleanMarkdown(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", "");
            var sb = new StringBuilder(s.Length);
            int from = 0;
            foreach (Match m in FencedRx.Matches(s))
            {
                sb.Append(CleanProse(s.Substring(from, m.Index - from))).Append(m.Value);
                from = m.Index + m.Length;
            }
            sb.Append(CleanProse(s.Substring(from)));
            return MultiBlankRx.Replace(sb.ToString(), "\n\n").Trim();
        }

        public static bool BrokenTextLayer(string md, int pages = 0)
        {
            if (string.IsNullOrEmpty(md)) return false;
            int spaced = SpacedRx.Matches(md).Count;
            return ControlRx.Matches(md).Count >= 20
                || ExtARx.Matches(md).Count >= 50
                || GapsRx.Matches(md).Count >= 15
                || (spaced >= 15 && spaced >= 0.5 * Math.Max(pages, 1));
        }

        private static string TableMd(List<List<string>> rawRows)
        {
            var rows = rawRows
                .Select(r => r.Select(c => (c ?? "").Replace("|", "/").Replace("\r", "").Replace("\n", " ").Trim()).ToList())
                .Where(r => r.Any(c => c.Length > 0))
                .ToList();
            if (rows.Count == 0) return "";
            int w = rows.Max(r => r.Count);
            foreach (var r in rows) while (r.Count < w) r.Add("");
            var lines = new List<string>(rows.Count + 1)
            {
                "| " + string.Join(" | ", rows[0]) + " |",
                "|" + string.Concat(Enumerable.Repeat("---|", w)),
            };
            for (int i = 1; i < rows.Count; i++)
                lines.Add("| " + string.Join(" | ", rows[i]) + " |");
            return string.Join("\n", lines);
        }

        private static string DecodeBytes(byte[] raw, string charsetHint = null)
        {
            if (raw == null || raw.Length == 0) return "";
            // Windows Notepad ("Unicode") and Excel ("Unicode text") write UTF-16 with a mark in front.
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE) return Encoding.Unicode.GetString(raw, 2, (raw.Length - 2) & ~1);
            if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(raw, 2, (raw.Length - 2) & ~1);
            if (!string.IsNullOrWhiteSpace(charsetHint))
            {
                try { return Encoding.GetEncoding(charsetHint.Trim('"', '\'', ' ')).GetString(raw); } catch { }
            }
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            try { return StrictUtf8.GetString(raw); } catch { }
            try { return Cp932.GetString(raw); } catch { }
            return Encoding.UTF8.GetString(raw);
        }

        // ---- HTML -> Markdown ----

        private static string DetectCodeLang(HtmlNode pre)
        {
            var classes = new List<string>();
            void Collect(HtmlNode n)
            {
                string cls = n?.GetAttributeValue("class", null);
                if (!string.IsNullOrWhiteSpace(cls))
                    classes.AddRange(cls.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries));
            }
            Collect(pre);
            Collect(pre.SelectSingleNode(".//code"));
            foreach (string cls in classes)
            {
                string low = cls.ToLowerInvariant();
                foreach (string pref in new[] { "language-", "lang-", "brush:" })
                {
                    if (low.StartsWith(pref, StringComparison.Ordinal))
                    {
                        string lang = low.Substring(pref.Length).Trim();
                        if (lang.Length > 0) return lang == "c++" ? "cpp" : lang;
                    }
                }
                if (KnownCodeLangs.Contains(low)) return low == "c++" ? "cpp" : low;
            }
            return "";
        }

        private static readonly HashSet<string> BlockTags = new HashSet<string>(StringComparer.Ordinal)
        {
            "p", "div", "ul", "ol", "li", "dl", "dt", "dd", "table", "tr", "blockquote", "section", "article", "h1", "h2", "h3", "h4", "h5", "h6",
        };

        private static string InlineMd(HtmlNode el)
        {
            var pieces = new List<string>();
            void Break() { if (pieces.Count > 0 && !pieces[pieces.Count - 1].TrimEnd(' ', '\t').EndsWith("\n", StringComparison.Ordinal)) pieces.Add("\n"); }
            void Rec(HtmlNode node)
            {
                foreach (var c in node.ChildNodes)
                {
                    if (c.NodeType == HtmlNodeType.Comment) continue;
                    if (c.NodeType == HtmlNodeType.Text)
                    {
                        pieces.Add(HtmlEntity.DeEntitize(c.InnerText));
                        continue;
                    }
                    string name = c.Name.ToLowerInvariant();
                    if (name == "br") pieces.Add("\n");
                    else if (name == "code")
                    {
                        string txt = HtmlEntity.DeEntitize(c.InnerText).Trim();
                        if (txt.Length > 0)
                        {
                            string ticks = txt.Contains("`") ? "``" : "`";
                            string pad = (txt.StartsWith("`", StringComparison.Ordinal) || txt.EndsWith("`", StringComparison.Ordinal)) ? " " : "";
                            pieces.Add($"{ticks}{pad}{txt}{pad}{ticks}");
                        }
                    }
                    else if (name == "pre")
                    {
                        string raw = HtmlEntity.DeEntitize(c.InnerText).Replace("\r", "").Trim('\n');
                        if (!string.IsNullOrWhiteSpace(raw))
                            pieces.Add($"\n```{DetectCodeLang(c)}\n{raw}\n```\n");
                    }
                    else if (BlockTags.Contains(name))   // a list in a list, paragraphs in a cell: each on its line
                    {
                        Break();
                        if (name == "li") pieces.Add("- ");
                        Rec(c);
                        Break();
                    }
                    else Rec(c);
                }
            }
            Rec(el);
            string text = string.Join("", pieces);
            text = Regex.Replace(text, @"[ \t\r]+", " ");
            text = Regex.Replace(text, @" *\n *", "\n");
            return text.Trim();
        }

        /// <summary>The part of a page that is imported: without scripts, menus marked as such, forms and the like.</summary>
        internal static HtmlNode PageBody(string html, out string title)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html ?? "");
            title = HtmlEntity.DeEntitize(doc.DocumentNode.SelectSingleNode("//title")?.InnerText ?? "").Trim();

            var stripTags = new[] { "script", "style", "noscript", "nav", "footer", "header", "aside", "form", "iframe", "svg" };
            foreach (string tag in stripTags)
            {
                var nodes = doc.DocumentNode.SelectNodes("//" + tag);
                if (nodes != null)
                    foreach (var n in nodes.ToList()) n.Remove();
            }

            return doc.DocumentNode.SelectSingleNode("//main")
                ?? doc.DocumentNode.SelectSingleNode("//article")
                ?? doc.DocumentNode.SelectSingleNode("//body")
                ?? doc.DocumentNode;
        }

        /// <param name="repeats">Blocks that are on every page of the site (RagRepeats): left out.</param>
        public static (string Title, string Markdown) HtmlToMarkdown(string html, HashSet<string> repeats = null)
        {
            var body = PageBody(html, out string title);
            var doc = body.OwnerDocument;
            if (repeats != null && repeats.Count > 0) RagRepeats.Remove(body, repeats);

            var lines = new List<string>();
            void Walk(HtmlNode el)
            {
                foreach (var c in el.ChildNodes)
                {
                    if (c.NodeType == HtmlNodeType.Comment) continue;
                    if (c.NodeType == HtmlNodeType.Text)
                    {
                        string t = HtmlEntity.DeEntitize(c.InnerText).Trim();
                        if (t.Length > 0) lines.Add(t);
                        continue;
                    }
                    string name = c.Name.ToLowerInvariant();
                    if (name.Length == 2 && name[0] == 'h' && name[1] >= '1' && name[1] <= '6')
                    {
                        string t = Regex.Replace(HtmlEntity.DeEntitize(c.InnerText), @"\s+", " ").Trim();
                        if (t.Length > 0) lines.Add("\n" + new string('#', name[1] - '0') + " " + t + "\n");
                    }
                    else if (name == "pre")
                    {
                        var brs = c.SelectNodes(".//br");
                        if (brs != null) foreach (var br in brs.ToList()) br.ParentNode.ReplaceChild(doc.CreateTextNode("\n"), br);
                        string raw = HtmlEntity.DeEntitize(c.InnerText).Replace("\r", "").Trim('\n');
                        if (!string.IsNullOrWhiteSpace(raw))
                        {
                            string lang = DetectCodeLang(c);
                            string fence = raw.Contains("```") ? "````" : "```";
                            lines.Add($"\n{fence}{lang}\n{raw}\n{fence}\n");
                        }
                    }
                    else if (name == "table")
                    {
                        var rows = new List<List<string>>();
                        var trs = c.SelectNodes(".//tr");
                        if (trs != null)
                        {
                            foreach (var tr in trs)
                            {
                                var cells = tr.SelectNodes("./th|./td");
                                if (cells != null)
                                    rows.Add(cells.Select(InlineMd).ToList());
                            }
                        }
                        string md = TableMd(rows);
                        if (md.Length > 0) lines.Add("\n" + md + "\n");
                    }
                    else if (name == "blockquote")
                    {
                        string t = InlineMd(c);
                        if (t.Length > 0)
                            lines.Add("\n" + string.Join("\n", t.Split('\n').Select(ln => "> " + ln)) + "\n");
                    }
                    else if (name == "li")
                    {
                        string t = InlineMd(c);
                        if (t.Length > 0) lines.Add("- " + t);
                    }
                    else if (name == "p" || name == "dd" || name == "dt")
                    {
                        string t = InlineMd(c);
                        if (t.Length > 0) lines.Add("\n" + t + "\n");
                    }
                    else if (name == "br") lines.Add("\n");
                    else Walk(c);
                }
            }
            Walk(body);
            return (title, CleanMarkdown(string.Join("\n", lines)));
        }

        // ---- File extractors ----

        public static Dictionary<string, object> ExtractPdf(string path)
        {
            var parts = new List<string>();
            int totalPages = 0;
            int emptyPages = 0;
            string metaTitle = null;

            using (var fs = RagFiles.OpenShared(path))
            using (var doc = PdfDocument.Open(fs))
            {
                totalPages = doc.NumberOfPages;
                try { metaTitle = doc.Information?.Title; } catch { }
                for (int i = 1; i <= totalPages; i++)
                {
                    var page = doc.GetPage(i);
                    string text = page.Text ?? "";
                    if (string.IsNullOrWhiteSpace(text)) emptyPages++;
                    parts.Add($"<!-- p.{i} -->\n" + CleanMarkdown(text));
                }
            }

            string title = !string.IsNullOrWhiteSpace(metaTitle) ? metaTitle.Trim() : Path.GetFileNameWithoutExtension(path);
            string md = string.Join("\n\n", parts);
            string note = emptyPages > 0 ? $"（{emptyPages}ページは文字がありません。スキャンPDFの場合はOCRが必要です）" : "";
            bool broken = BrokenTextLayer(md, totalPages);
            if (broken)
                note = "（PDFの文字データが壊れています（数字の欠落・文字化け・文字の分断）。OCRで読み直します）";

            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["title"] = title,
                ["markdown"] = md,
                ["chars"] = md.Length,
                ["pages"] = totalPages,
                ["source_type"] = "pdf",
                ["note"] = note,
                ["broken_text"] = broken,
            };
        }

        private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        private const string MathNs = "http://schemas.openxmlformats.org/officeDocument/2006/math";

        /// <summary>The text of a paragraph as Word shows it: no deleted text, field codes or furigana; tabs and line breaks
        /// become spaces. Text boxes anchored in it are returned separately.</summary>
        private static string ParagraphText(OpenXmlElement p, List<string> boxes)
        {
            var sb = new StringBuilder();
            void Rec(OpenXmlElement el)
            {
                foreach (var c in el.ChildElements)
                {
                    if (c.LocalName == "Fallback") continue;   // the same text box again, for old programs
                    if (c.NamespaceUri == MathNs && c.LocalName == "t") { sb.Append(c.InnerText); continue; }
                    if (c.NamespaceUri == WordNs)
                    {
                        switch (c.LocalName)
                        {
                            case "t": sb.Append(c.InnerText); continue;
                            case "tab": case "br": case "cr": case "ptab": sb.Append(' '); continue;
                            case "noBreakHyphen": sb.Append('-'); continue;
                            case "delText": case "instrText": case "delInstrText": case "moveFrom": case "rt": case "pPr": case "rPr": continue;
                            case "txbxContent": BlockTexts(c, boxes, null); continue;
                        }
                    }
                    Rec(c);
                }
            }
            Rec(p);
            return sb.ToString().Trim();
        }

        /// <summary>Paragraphs and tables in reading order, also inside content controls.</summary>
        private static void BlockTexts(OpenXmlElement parent, List<string> lines, Func<Paragraph, int> headingLevel)
        {
            foreach (var el in parent.ChildElements)
            {
                if (el is Paragraph p)
                {
                    var boxes = new List<string>();
                    string t = ParagraphText(p, boxes);
                    int level = headingLevel?.Invoke(p) ?? 0;
                    if (t.Length > 0) lines.Add(level > 0 ? new string('#', Math.Min(level, 6)) + " " + t : t);
                    lines.AddRange(boxes);
                }
                else if (el is DocumentFormat.OpenXml.Wordprocessing.Table tbl)
                {
                    var rows = new List<List<string>>();
                    foreach (var tr in Unwrap(tbl).OfType<TableRow>())
                        rows.Add(Unwrap(tr).OfType<TableCell>().Select(tc =>
                        {
                            var cell = new List<string>();
                            BlockTexts(tc, cell, null);
                            return string.Join(" ", cell);
                        }).ToList());
                    string md = TableMd(rows);
                    if (md.Length > 0) lines.Add(md);
                }
                else if (IsWrapper(el)) BlockTexts(el, lines, headingLevel);
            }
        }

        /// <summary>Content controls, custom XML and tracked insertions: only a frame around the real content.</summary>
        private static bool IsWrapper(OpenXmlElement e) => e.NamespaceUri == WordNs
            && (e.LocalName == "sdt" || e.LocalName == "sdtContent" || e.LocalName == "customXml" || e.LocalName == "ins" || e.LocalName == "moveTo");

        private static IEnumerable<OpenXmlElement> Unwrap(OpenXmlElement parent) =>
            parent.ChildElements.SelectMany(e => IsWrapper(e) ? Unwrap(e) : new[] { e });

        /// <summary>Heading level of a paragraph (0 = none). Japanese Word saves the heading styles as "1", "2" …:
        /// their names are in the style list.</summary>
        private static Func<Paragraph, int> HeadingLevels(MainDocumentPart part)
        {
            var styles = new Dictionary<string, Style>(StringComparer.Ordinal);
            foreach (var st in part?.StyleDefinitionsPart?.Styles?.Elements<Style>() ?? Enumerable.Empty<Style>())
                if (st.StyleId?.Value != null) styles[st.StyleId.Value] = st;
            int Level(string id)
            {
                for (int k = 0; k < 10 && !string.IsNullOrEmpty(id); k++)
                {
                    styles.TryGetValue(id, out var st);
                    var m = HeadingStyleRx.Match(st?.StyleName?.Val?.Value ?? id);
                    if (m.Success) return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (st?.StyleParagraphProperties?.OutlineLevel?.Val?.Value is int o && o >= 0 && o < 9) return o + 1;
                    id = st?.BasedOn?.Val?.Value;
                }
                return 0;
            }
            return p => p.ParagraphProperties?.OutlineLevel?.Val?.Value is int o && o >= 0 && o < 9 ? o + 1
                : Level(p.ParagraphProperties?.ParagraphStyleId?.Val?.Value);
        }

        private static Dictionary<string, object> ExtractDocx(string path)
        {
            var lines = new List<string>();
            using (var fs = RagFiles.OpenShared(path))
            using (var doc = WordprocessingDocument.Open(fs, false))
            {
                var body = doc.MainDocumentPart?.Document?.Body;
                if (body != null) BlockTexts(body, lines, HeadingLevels(doc.MainDocumentPart));
            }
            string md = CleanMarkdown(string.Join("\n\n", lines));
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["title"] = Path.GetFileNameWithoutExtension(path),
                ["markdown"] = md,
                ["chars"] = md.Length,
                ["pages"] = 0,
                ["source_type"] = "word",
            };
        }

        private static readonly Regex QuotedFormatRx = new Regex(@"""[^""]*""|\\.|\[[^\]]*\]", RegexOptions.Compiled);

        /// <summary>The cell as the reader sees it: thousands separators and % only where the cell has them (a year stays 2026),
        /// and all decimals.</summary>
        internal static string FormatCell(object v, string format)
        {
            if (v == null || v == DBNull.Value) return "";
            if (v is bool b) return b ? "TRUE" : "FALSE";
            if (v is DateTime dt)
                return dt.Year < 1901 && dt.TimeOfDay != TimeSpan.Zero ? dt.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : dt.ToString(dt.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            if (v is TimeSpan ts) return $"{(long)Math.Floor(ts.TotalHours)}:{Math.Abs(ts.Minutes):00}";
            if (v is double || v is int || v is long || v is decimal || v is float)
            {
                double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d)) return "";
                string shown = QuotedFormatRx.Replace(format ?? "", "").Split(';')[0];
                bool percent = shown.IndexOf('%') >= 0;
                if (percent) d *= 100;
                string t = Math.Abs(d) < 1e15 && d == Math.Truncate(d) ? d.ToString("0", CultureInfo.InvariantCulture) : d.ToString("G15", CultureInfo.InvariantCulture);
                bool thousands = shown.Contains("#,#") || shown.Contains("#,0") || shown.Contains("0,0");
                if (thousands && t.IndexOf('E') < 0)
                    t = Convert.ToDecimal(t, CultureInfo.InvariantCulture).ToString("#,##0.###############", CultureInfo.InvariantCulture);
                return percent ? t + "%" : t;
            }
            return v.ToString().Trim();
        }

        /// <param name="more">Rows that were left out because the sheet is too long.</param>
        private static string SheetMd(string name, List<List<string>> rawRows, int more)
        {
            var rows = rawRows.Where(r => r.Any(c => !string.IsNullOrEmpty(c))).ToList();
            if (rows.Count == 0) return "";
            int w = rows.Max(r => r.Count);
            foreach (var r in rows) while (r.Count < w) r.Add("");
            var keepCols = Enumerable.Range(0, w).Where(j => rows.Any(r => !string.IsNullOrEmpty(r[j]))).ToList();
            if (keepCols.Count == 0) return "";
            rows = rows.Select(r => keepCols.Select(j => r[j]).ToList()).ToList();
            string md = $"## {name}\n\n" + TableMd(rows);
            return more > 0 ? (md + $"\n\n（ほか {more} 行は省略）") : md;
        }

        private static Dictionary<string, object> ExtractExcel(string path)
        {
            var parts = new List<string>();
            try
            {
                using (var fs = RagFiles.OpenShared(path))
                using (var reader = ExcelReaderFactory.CreateReader(fs))
                {
                    do
                    {
                        var rows = new List<List<string>>();
                        int more = 0;
                        while (reader.Read())
                        {
                            if (rows.Count >= MaxSheetRows)   // only counted
                            {
                                for (int c = 0; c < reader.FieldCount; c++)
                                    if (reader.GetValue(c) is object left && !(left is string text && text.Trim().Length == 0)) { more++; break; }
                                continue;
                            }
                            var r = new List<string>(reader.FieldCount);
                            for (int c = 0; c < reader.FieldCount; c++) r.Add(FormatCell(reader.GetValue(c), reader.GetNumberFormatString(c)));
                            if (r.All(string.IsNullOrEmpty)) continue;
                            rows.Add(r);
                        }
                        string s = SheetMd(reader.Name ?? "Sheet", rows, more);
                        if (s.Length > 0) parts.Add(s);
                    } while (reader.NextResult());
                }
            }
            catch (ExcelDataReader.Exceptions.InvalidPasswordException)
            {
                throw new ArgumentException(RagFiles.Msg("パスワード付きの Excel は読めません。パスワードを外して保存し直してください。",
                    "This Excel file has a password. Save a copy without the password and add that."));
            }

            string md = CleanMarkdown(string.Join("\n\n", parts));
            if (string.IsNullOrEmpty(md)) throw new ArgumentException(RagFiles.Msg("シートに値がありません。", "The sheets are empty."));
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["title"] = Path.GetFileNameWithoutExtension(path),
                ["markdown"] = md,
                ["chars"] = md.Length,
                ["pages"] = 0,
                ["source_type"] = "excel",
            };
        }

        private static List<string> JsonToMdLines(JsonElement v, int depth = 0, string key = "")
        {
            var outList = new List<string>();
            bool IsFlat(JsonElement e) => e.ValueKind != JsonValueKind.Object && e.ValueKind != JsonValueKind.Array;
            string ValStr(JsonElement e) => e.ValueKind == JsonValueKind.Null || e.ValueKind == JsonValueKind.Undefined ? ""
                : e.ValueKind == JsonValueKind.String ? e.GetString().Trim() : e.GetRawText().Trim();

            if (v.ValueKind == JsonValueKind.Object)
            {
                if (!string.IsNullOrEmpty(key) && depth <= 4)
                    outList.Add(new string('#', Math.Min(depth + 1, 6)) + " " + key);
                foreach (var prop in v.EnumerateObject())
                    if (IsFlat(prop.Value)) outList.Add($"- {prop.Name}: {ValStr(prop.Value)}");
                foreach (var prop in v.EnumerateObject())
                    if (!IsFlat(prop.Value)) outList.AddRange(JsonToMdLines(prop.Value, depth + 1, prop.Name));
            }
            else if (v.ValueKind == JsonValueKind.Array)
            {
                if (!string.IsNullOrEmpty(key))
                    outList.Add(new string('#', Math.Min(depth + 1, 6)) + " " + key);
                var items = v.EnumerateArray().Take(MaxSheetRows).ToList();
                if (items.Count > 0 && items.All(x => x.ValueKind == JsonValueKind.Object && x.EnumerateObject().All(p => IsFlat(p.Value))))
                {
                    var cols = new List<string>();
                    var colSet = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var it in items)
                        foreach (var p in it.EnumerateObject())
                            if (colSet.Add(p.Name)) cols.Add(p.Name);
                    var rows = new List<List<string>> { cols };
                    foreach (var it in items)
                        rows.Add(cols.Select(c => it.TryGetProperty(c, out var pv) ? ValStr(pv) : "").ToList());
                    outList.Add(TableMd(rows));
                }
                else
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (IsFlat(items[i])) outList.Add("- " + ValStr(items[i]));
                        else outList.AddRange(JsonToMdLines(items[i], depth + 1, $"{(string.IsNullOrEmpty(key) ? "項目" : key)} {i + 1}"));
                    }
                }
            }
            else outList.Add(ValStr(v));
            return outList;
        }

        internal static long MaxOfficeText = 1024L * 1024 * 1024;

        /// <summary>The size of the text parts of a .docx / .xlsx (a few KB can unpack to gigabytes); 0 for anything else.</summary>
        private static long UnpackedText(string path)
        {
            try
            {
                using (var fs = RagFiles.OpenShared(path))
                using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
                    return zip.Entries.Where(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).Sum(e => e.Length);
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException) { return 0; }   // the reader says why
        }

        /// <summary>A Word / Excel file that cannot be opened gives the reason in plain words, not the library's own message.</summary>
        private static Dictionary<string, object> Office(string path, Func<string, Dictionary<string, object>> read)
        {
            if (UnpackedText(path) > MaxOfficeText)
                throw new ArgumentException(RagFiles.Msg("ファイルの中身が大きすぎて読めません。分けて保存し直してください。",
                    "This file unpacks to more text than can be read. Split it into smaller files."));
            try { return read(path); }
            catch (Exception ex) when (!(ex is ArgumentException || ex is UnauthorizedAccessException || ex is FileNotFoundException || ex is DirectoryNotFoundException
                || (ex is IOException io && RagFiles.IsBusy(io))))
            {
                var head = new byte[4];
                using (var fs = RagFiles.OpenShared(path)) fs.Read(head, 0, 4);
                bool locked = head[0] == 0xD0 && head[1] == 0xCF && !path.EndsWith(".xls", StringComparison.OrdinalIgnoreCase); // a password turns .docx / .xlsx into this container
                throw new ArgumentException(locked
                    ? RagFiles.Msg("パスワード付きのファイルは読めません。パスワードを外して保存し直してください。", "This file has a password. Save a copy without the password and use that.")
                    : RagFiles.Msg("ファイルを開けません。壊れているか、名前と中身の形式が違います。Word / Excel で開いて保存し直してください。",
                        "The file cannot be opened. It is damaged, or its content does not match its name. Open it in Word / Excel and save it again."), ex);
            }
        }

        public static Dictionary<string, object> ExtractFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".pdf") return ExtractPdf(path);
            if (ext == ".docx" || ext == ".docm") return Office(path, ExtractDocx);
            if (ext == ".xlsx" || ext == ".xlsm" || ext == ".xls") return Office(path, ExtractExcel);
            if (ext == ".json")
            {
                string raw = DecodeBytes(ReadTextFileCapped(path));
                using (var doc = JsonDocument.Parse(raw))
                {
                    string md = CleanMarkdown(string.Join("\n", JsonToMdLines(doc.RootElement)));
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true, ["title"] = Path.GetFileNameWithoutExtension(path),
                        ["markdown"] = md, ["chars"] = md.Length, ["pages"] = 0, ["source_type"] = "json",
                    };
                }
            }
            if (ext == ".htm" || ext == ".html")
            {
                var (title, md) = HtmlToMarkdown(DecodeBytes(ReadTextFileCapped(path)));
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["title"] = string.IsNullOrEmpty(title) ? Path.GetFileNameWithoutExtension(path) : title,
                    ["markdown"] = md, ["chars"] = md.Length, ["pages"] = 0, ["source_type"] = "text",
                };
            }
            if (ext == ".txt" || ext == ".md" || ext == ".csv")
            {
                string md = CleanMarkdown(DecodeBytes(ReadTextFileCapped(path)));
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["title"] = Path.GetFileNameWithoutExtension(path),
                    ["markdown"] = md, ["chars"] = md.Length, ["pages"] = 0, ["source_type"] = ext == ".md" ? "md" : "text",
                };
            }
            if (ext == ".doc")
                throw new ArgumentException(RagFiles.Msg("古い .doc 形式は読めません。Word で .docx として保存し直してください。", "The old .doc format cannot be read. Save it as .docx in Word."));
            throw new ArgumentException(RagFiles.Msg($"対応していない形式です: {ext}（PDF / Word .docx / Excel .xlsx .xls / .json / .txt / .md / .csv / .html）",
                $"This format is not supported: {ext} (PDF / Word .docx / Excel .xlsx .xls / .json / .txt / .md / .csv / .html)"));
        }

        // ---- URL extraction, sub-links & update check ----

        private static string PageText(byte[] bytes, string charset)
        {
            if (string.IsNullOrWhiteSpace(charset))
            {
                string head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
                var cm = MetaCharsetRx.Match(head);
                if (cm.Success) charset = cm.Groups[1].Value;
            }
            return DecodeBytes(bytes, charset);
        }

        /// <summary>The HTML of a web page; null when it is something else (a PDF, a picture) or cannot be read.</summary>
        internal static string ReadHtml(HttpClient http, string url)
        {
            using var resp = http.GetAsync(url).GetAwaiter().GetResult();
            var type = resp.Content.Headers.ContentType;
            if (!resp.IsSuccessStatusCode || (type?.MediaType ?? "text/html").IndexOf("html", StringComparison.OrdinalIgnoreCase) < 0) return null;
            return PageText(resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(), type?.CharSet);
        }

        public static Dictionary<string, object> ExtractUrl(string url, RagStore store, HashSet<string> repeats = null)
        {
            using (var http = CreateHttpClient())
            {
                using var resp = http.GetAsync(url).GetAwaiter().GetResult();
                resp.EnsureSuccessStatusCode();
                byte[] bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                string ctype = resp.Content.Headers.ContentType?.MediaType ?? "";
                string charset = resp.Content.Headers.ContentType?.CharSet;

                bool isPdf = ctype.IndexOf("pdf", StringComparison.OrdinalIgnoreCase) >= 0
                    || url.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                    || (bytes.Length >= 5 && bytes[0] == '%' && bytes[1] == 'P' && bytes[2] == 'D' && bytes[3] == 'F' && bytes[4] == '-');

                if (isPdf)
                {
                    string sha = RagStore.Sha256Bytes(bytes);
                    string dlDir = RagStore.DownloadDir;   // on this PC, not beside the shared knowledge base
                    Directory.CreateDirectory(dlDir);
                    string tmp = Path.Combine(dlDir, sha.Substring(0, 16) + ".pdf");
                    File.WriteAllBytes(tmp, bytes);

                    var outDict = ExtractPdf(tmp);
                    string metaTitle = (outDict["title"] as string ?? "").Trim();
                    string tmpStem = Path.GetFileNameWithoutExtension(tmp);
                    if (string.IsNullOrEmpty(metaTitle) || metaTitle == tmpStem
                        || metaTitle.Equals("untitled", StringComparison.OrdinalIgnoreCase)
                        || metaTitle.Equals("microsoft word", StringComparison.OrdinalIgnoreCase)
                        || metaTitle.Length < 4 || OnlyNumPunctRx.IsMatch(metaTitle))
                    {
                        string md = outDict["markdown"] as string ?? "";
                        string stripped = HtmlCommentRx.Replace(md, "");
                        string first = stripped.Split('\n').Select(l => l.Trim())
                            .FirstOrDefault(l => l.Length >= 4 && !OnlyNumPunctRx.IsMatch(l));
                        string urlStem = "";
                        try { urlStem = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(new Uri(url).AbsolutePath)); } catch { }
                        outDict["title"] = !string.IsNullOrEmpty(first)
                            ? (first.Length > 60 ? first.Substring(0, 60) : first)
                            : (!string.IsNullOrEmpty(urlStem) ? urlStem : url);
                    }
                    outDict["source_type"] = "url";
                    outDict["pdf_path"] = tmp;
                    outDict["file_sha256"] = sha;
                    outDict["bytes"] = bytes.Length;
                    outDict["internal"] = WebRedirects.IsInternal(resp.RequestMessage.RequestUri);
                    return outDict;
                }

                string html = PageText(bytes, charset);
                var (title, mdHtml) = HtmlToMarkdown(html);
                // The update check compares the whole page, so its fingerprint is taken before anything is left out.
                string rawSha = RagStore.Sha256Utf8(mdHtml);
                int rawChars = mdHtml.Length;
                if (repeats != null && repeats.Count > 0) mdHtml = RagRepeats.Markdown(html, repeats) ?? mdHtml;
                foreach (string sep in new[] { " | ", "｜" })
                {
                    int idx = title.IndexOf(sep, StringComparison.Ordinal);
                    if (idx >= 0 && title.Length > 30) { title = title.Substring(0, idx).Trim(); break; }
                }
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["title"] = string.IsNullOrEmpty(title) ? url : title,
                    ["markdown"] = mdHtml,
                    ["chars"] = mdHtml.Length,
                    ["raw_sha256"] = rawSha,
                    ["left_out_chars"] = rawChars - mdHtml.Length,
                    ["internal"] = WebRedirects.IsInternal(resp.RequestMessage.RequestUri),   // the name may not show it
                    ["pages"] = 0,
                    ["source_type"] = "url",
                };
            }
        }

        private static string NormalizeUrl(Uri u)
        {
            var ub = new UriBuilder(u) { Fragment = "" };
            ub.Scheme = ub.Scheme.ToLowerInvariant();
            ub.Host = ub.Host.ToLowerInvariant();
            if (string.IsNullOrEmpty(ub.Path)) ub.Path = "/";
            if ((ub.Scheme == "http" && ub.Port == 80) || (ub.Scheme == "https" && ub.Port == 443)) ub.Port = -1;
            return ub.Uri.AbsoluteUri;
        }

        private static List<string> LoadRobotsDisallow(HttpClient http, Uri baseUri)
        {
            var disallows = new List<string>();
            try
            {
                using var r = http.GetAsync($"{baseUri.Scheme}://{baseUri.Authority}/robots.txt").GetAwaiter().GetResult();
                if (!r.IsSuccessStatusCode) return disallows;
                disallows = RobotsDisallow(r.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            }
            catch { }
            return disallows;
        }

        internal static List<string> RobotsDisallow(string txt)
        {
            var disallows = new List<string>();
            {
                bool active = false, names = false;   // names: several "User-agent" lines above the same rules
                foreach (string rawLine in txt.Split('\n'))
                {
                    string line = rawLine.Split('#')[0].Trim();
                    if (line.Length == 0) continue;
                    int colon = line.IndexOf(':');
                    if (colon < 0) continue;
                    string k = line.Substring(0, colon).Trim().ToLowerInvariant();
                    string v = line.Substring(colon + 1).Trim();
                    if (k == "user-agent")
                    {
                        active = (names && active) || v == "*" || (v.Length > 0 && UserAgent.IndexOf(v, StringComparison.OrdinalIgnoreCase) >= 0);
                        names = true;
                        continue;
                    }
                    names = false;
                    if (k == "disallow" && active && v.Length > 0)
                        disallows.Add(v);
                }
            }
            return disallows;
        }

        private const int MaxPagesOpened = 500;   // a search with depth 2 opens every page it found

        private const int MaxOtherLinks = 5000;

        private static bool InMenu(HtmlNode n) => n.Ancestors("nav").Any();

        private static string LinkText(HtmlNode n)
        {
            string s = Regex.Replace(HtmlEntity.DeEntitize(n.InnerText), @"\s+", " ").Trim();
            return s.Length > 120 ? s.Substring(0, 120) : s;
        }

        private sealed class SiteLink
        {
            public string Url, Title, Heading, Group;
            public bool InFolder;
        }

        // "www.example.com/kanji/" for https://www.example.com/kanji/%E4%BA%BA
        private static string LinkGroup(Uri u)
        {
            string dir = u.AbsolutePath.Substring(0, u.AbsolutePath.LastIndexOf('/') + 1);
            return u.Authority + Uri.UnescapeDataString(dir);
        }

        private static string FolderOf(Uri u) => u.AbsolutePath.Substring(0, u.AbsolutePath.LastIndexOf('/') + 1);

        /// <summary>
        /// The pages a page links to. Links in the folder of the start page are followed (depth 2) as before. Links of the start
        /// page to the rest of the site come along with in_folder = false: lists often link to pages in another folder
        /// (/collections/list -> /kanji/x), and the user picks what to import. left_out says how many were dropped and why.
        /// </summary>
        public static object SiteLinks(string startUrl, int depth = 1, int maxPages = 500)
        {
            var startUri = new Uri(startUrl);
            string startNorm = NormalizeUrl(startUri);
            startUri = new Uri(startNorm);
            string prefix = FolderOf(startUri);

            using (var http = CreateHttpClient())
            {
                var disallows = LoadRobotsDisallow(http, startUri);
                bool Allowed(Uri u) => !disallows.Any(d => u.AbsolutePath.StartsWith(d, StringComparison.Ordinal));

                var found = new List<SiteLink>();
                var others = new List<SiteLink>();
                var otherSites = new HashSet<string>(StringComparer.Ordinal);
                var notPages = new HashSet<string>(StringComparer.Ordinal);
                bool limited = false;
                int opened = 0;
                var foundSet = new HashSet<string>(StringComparer.Ordinal);
                var seen = new HashSet<string>(StringComparer.Ordinal) { startNorm };
                var frontier = new List<string> { startNorm };
                int skipped = 0;

                for (int level = 0; level < Math.Max(1, depth); level++)
                {
                    var next = new List<string>();
                    foreach (string page in frontier)
                    {
                        if (found.Count >= maxPages) break;
                        if (opened >= MaxPagesOpened) { limited = true; break; }
                        opened++;
                        var pageUri = new Uri(page);
                        if (!Allowed(pageUri)) { skipped++; continue; }
                        string html, problem = null;
                        try
                        {
                            using var r = http.GetAsync(page).GetAwaiter().GetResult();
                            if (!r.IsSuccessStatusCode) problem = $"HTTP {(int)r.StatusCode}";
                            string ct = r.Content.Headers.ContentType?.MediaType ?? "text/html";
                            if (problem == null && ct.IndexOf("html", StringComparison.OrdinalIgnoreCase) < 0)
                                problem = RagFiles.Msg("ウェブページではありません", "not a web page") + $" ({ct})";
                            html = problem != null ? null : PageText(r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(), r.Content.Headers.ContentType?.CharSet);
                            // Links count from where the page really is: /kanji often leads to /kanji/, example.com to www.example.com.
                            if (html != null && r.RequestMessage?.RequestUri is Uri real && NormalizeUrl(real) != page)
                            {
                                pageUri = new Uri(NormalizeUrl(real));
                                if (page == startNorm)
                                {
                                    bool otherHost = !string.Equals(pageUri.Authority, startUri.Authority, StringComparison.OrdinalIgnoreCase);
                                    startUri = pageUri;
                                    prefix = FolderOf(startUri);
                                    foundSet.Add(startUri.AbsoluteUri);   // the page itself
                                    if (otherHost) disallows = LoadRobotsDisallow(http, startUri);
                                }
                            }
                        }
                        catch (Exception ex) { html = null; problem = ex.GetBaseException().Message; }
                        if (html == null)
                        {
                            // "0 links" would look like an empty site when the first page could not be read at all.
                            if (page == startNorm)
                                throw new InvalidOperationException(RagFiles.Msg("最初のページを開けませんでした: ", "The first page could not be opened: ") + problem);
                            continue;
                        }

                        var doc = new HtmlDocument();
                        doc.LoadHtml(html);
                        foreach (string tag in new[] { "header", "footer", "aside", "form", "script", "style" })
                        {
                            var nodes = doc.DocumentNode.SelectNodes("//" + tag);
                            if (nodes != null) foreach (var n in nodes.ToList()) n.Remove();
                        }
                        string heading = "";
                        foreach (var a in doc.DocumentNode.Descendants())
                        {
                            if (a.Name.Length == 2 && a.Name[0] == 'h' && a.Name[1] >= '1' && a.Name[1] <= '6')
                            {
                                if (!InMenu(a)) heading = LinkText(a);
                                continue;
                            }
                            if (a.Name != "a") continue;
                            // &amp; in an address is &
                            string href = HtmlEntity.DeEntitize(a.GetAttributeValue("href", "")).Trim();
                            if (href.Length == 0 || !Uri.TryCreate(pageUri, href, out var target)) continue;
                            if (target.Scheme != "http" && target.Scheme != "https") continue;
                            string u = NormalizeUrl(target);
                            var tu = new Uri(u);
                            if (!string.Equals(tu.Authority, startUri.Authority, StringComparison.OrdinalIgnoreCase))
                            {
                                if (level == 0) otherSites.Add(u);
                                continue;
                            }
                            bool inFolder = tu.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal);
                            if (!inFolder && (level > 0 || InMenu(a))) continue;
                            if (u == startNorm || foundSet.Contains(u)) continue;
                            if (LinkSkipRx.IsMatch(u)) { notPages.Add(u); continue; }
                            foundSet.Add(u);
                            if (!Allowed(tu)) { skipped++; continue; }

                            var link = new SiteLink { Url = u, Title = LinkText(a), Heading = heading, Group = LinkGroup(tu), InFolder = inFolder };
                            if (!inFolder)
                            {
                                if (others.Count < MaxOtherLinks) others.Add(link); else limited = true;
                                continue;
                            }
                            // The rest of the page is still read for its other links.
                            if (found.Count >= maxPages) { limited = true; continue; }
                            found.Add(link);
                            if (seen.Add(u)) next.Add(u);
                        }
                        if (level < depth - 1) Thread.Sleep(500);
                    }
                    frontier = next;
                    if (frontier.Count == 0 || found.Count >= maxPages) break;
                }

                return new
                {
                    ok = true,
                    start = startNorm,
                    scope = startUri.Authority + prefix,
                    links = found.Concat(others).Select(x => new { url = x.Url, title = x.Title, heading = x.Heading, group = x.Group, in_folder = x.InFolder }).ToList(),
                    robots_skipped = skipped,
                    left_out = new { other_sites = otherSites.Count, not_pages = notPages.Count, robots = skipped },
                    limited,
                };
            }
        }

        private static bool IsRooted(string src)
        {
            try { return !string.IsNullOrEmpty(src) && Path.IsPathRooted(src); } catch (ArgumentException) { return false; }
        }

        public static object CheckUpdates(RagStore store, string sectionId, string docFilter = null)
        {
            string dir = store.SectionDir(sectionId);
            var outDocs = new List<Dictionary<string, object>>();
            using (var http = CreateHttpClient())
            {
                foreach (var x in store.LoadDocs(dir))
                {
                    if (!string.IsNullOrEmpty(docFilter) && x.Id != docFilter) continue;
                    string src = x.Source ?? "";
                    var r = new Dictionary<string, object>
                    {
                        ["id"] = x.Id,
                        ["title"] = x.Title,
                        ["source"] = src,
                        ["source_type"] = x.SourceType ?? "",
                        ["added"] = !string.IsNullOrEmpty(x.Updated) ? x.Updated : (x.Added ?? ""),
                    };
                    try
                    {
                        if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(x.FileSha256))
                        {
                            using var resp = http.GetAsync(src).GetAwaiter().GetResult();
                            resp.EnsureSuccessStatusCode();
                            byte[] b = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                            r["status"] = RagStore.Sha256Bytes(b) != x.FileSha256 ? "changed" : "same";
                        }
                        else if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            var got = ExtractUrl(src, store);
                            if (got.TryGetValue("pdf_path", out var pp) && pp is string pdfPath && File.Exists(pdfPath))
                                try { File.Delete(pdfPath); } catch { }
                            string text = got["markdown"] as string ?? "";
                            string oldSha = x.RawSha256 ?? "";
                            string newSha = RagStore.Sha256Utf8(text);
                            r["status"] = (string.IsNullOrEmpty(oldSha) || oldSha != newSha) ? "changed" : "same";
                            if (string.IsNullOrEmpty(oldSha))
                                r["detail"] = RagFiles.Msg("以前の取り込みに比較用の記録がないため、変更ありとして扱います", "There is no earlier record to compare with, so it is treated as changed");
                        }
                        else if (!string.IsNullOrEmpty(src) && File.Exists(src))
                        {
                            string oldSha = x.FileSha256 ?? "";
                            r["status"] = (string.IsNullOrEmpty(oldSha) || oldSha != RagStore.Sha256File(src)) ? "changed" : "same";
                        }
                        else if (IsRooted(src))   // "貼り付け" or a note typed by the user is not a file
                        {
                            r["status"] = "missing";
                            r["detail"] = RagFiles.Msg("ファイルが見つかりません（移動・削除された可能性）", "The file was not found (it may have been moved or deleted)");
                        }
                        else
                        {
                            r["status"] = "manual";
                            r["detail"] = RagFiles.Msg("貼り付けた資料は自動で確認できません", "Pasted text cannot be checked automatically");
                        }
                    }
                    catch (Exception ex)
                    {
                        r["status"] = "missing";
                        string msg = $"{ex.GetType().Name}: {ex.Message}";
                        r["detail"] = msg.Length > 300 ? msg.Substring(0, 300) : msg;
                    }
                    outDocs.Add(r);
                }
            }
            return new { ok = true, docs = outDocs };
        }
    }
}
