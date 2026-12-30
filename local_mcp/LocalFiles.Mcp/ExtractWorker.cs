using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.IO.Compression;
using System.Xml;
using ExcelDataReader;
using Microsoft.Win32.SafeHandles;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace LocalFiles.Mcp
{
    public sealed class ExtractRequest
    {
        public string Path { get; set; }
        public string Ext { get; set; }
        public string Mode { get; set; }            // null/"text" (default) | "pdf_inspect" (per-page PdfPig facts + text)
        public int MaxPages { get; set; } = 500;
        public int MaxChars { get; set; } = 2_000_000;
        public string SnippetQuery { get; set; }
        public int MaxSnippetChars { get; set; } = 200;
        /// <summary>PDF text: after this time, stop and return the pages read so far (Truncated). 0 = read everything.</summary>
        public int StopAfterMs { get; set; }
    }

    public sealed class PdfPageInspectInfo
    {
        public int Page { get; set; }
        public double WidthPt { get; set; }
        public double HeightPt { get; set; }
        public int Rotation { get; set; }
        public int VectorPrimitives { get; set; }
        public int ImageCount { get; set; }
        public bool HasText { get; set; }
        public string Text { get; set; }
    }

    public sealed class ExtractResponse
    {
        // ok | no_text_layer | encrypted | corrupt | unsupported | locked | missing | cloud_only
        // client-side only: timeout | busy | sandbox_unavailable | crashed (the reader stopped, twice: says nothing certain about the file)
        public string Status { get; set; }
        public string Text { get; set; }
        public string Snippet { get; set; }
        public bool SnippetRedacted { get; set; }
        public int PagesRead { get; set; }
        public bool Truncated { get; set; }
        public List<PdfPageInspectInfo> Pages { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// Isolated text extraction worker invoked as `LocalFiles.Mcp.exe --extract-worker`
    /// inside a Win32 Job Object (memory cap, kill-on-close, no child processes) at Low Integrity.
    /// Strict stdout discipline: redirects Console.Out to Console.Error so third-party
    /// parsers (PdfPig/OpenXml/ExcelDataReader) can never corrupt the JSON pipe!
    /// </summary>
    public static class ExtractWorker
    {
        /// <summary>
        /// Hard boundary between Excel rows/cells/sheet names and DOCX paragraphs/cells (and CSV lines).
        /// It is not whitespace, so the CJK collapse never joins text across it; it becomes '\n' afterwards.
        /// </summary>
        internal const char HardBreak = '\u001E';

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        private static readonly Encoding Cp932;

        static ExtractWorker()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Cp932 = Encoding.GetEncoding(932);
        }

        private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenIntegrityLevel = 25;
        private const uint SE_GROUP_INTEGRITY = 0x00000020;
        private const uint SECURITY_MANDATORY_LOW_RID = 0x00001000;

        [StructLayout(LayoutKind.Sequential)]
        private struct SID_AND_ATTRIBUTES
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_MANDATORY_LABEL
        {
            public SID_AND_ATTRIBUTES Label;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr sid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength, out uint returnLength);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

        [DllImport("advapi32.dll")]
        private static extern uint GetLengthSid(IntPtr pSid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        /// <summary>
        /// Lowers the current worker process token from Medium to Low Integrity (S-1-16-4096)
        /// BEFORE parsing any untrusted PDF/Office file (v10 #16: blocks writes to Medium user files & UIPI).
        /// </summary>
        public static bool TryDropToLowIntegrity()
        {
            IntPtr hToken = IntPtr.Zero;
            IntPtr pSid = IntPtr.Zero;
            IntPtr pLabel = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(Win32Native.GetCurrentProcess(), TOKEN_ADJUST_DEFAULT | TOKEN_QUERY, out hToken))
                    return false;
                if (!ConvertStringSidToSidW("S-1-16-4096", out pSid)) // SECURITY_MANDATORY_LOW_RID
                    return false;

                var tml = new TOKEN_MANDATORY_LABEL
                {
                    Label = new SID_AND_ATTRIBUTES { Sid = pSid, Attributes = SE_GROUP_INTEGRITY },
                };
                int structSize = Marshal.SizeOf(typeof(TOKEN_MANDATORY_LABEL));
                uint totalLen = (uint)structSize + GetLengthSid(pSid);
                // H22: allocate the full length passed to SetTokenInformation (it reads totalLen bytes).
                pLabel = Marshal.AllocHGlobal((int)totalLen);
                Marshal.StructureToPtr(tml, pLabel, false);

                return SetTokenInformation(hToken, TokenIntegrityLevel, pLabel, totalLen);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (pLabel != IntPtr.Zero) Marshal.FreeHGlobal(pLabel);
                if (pSid != IntPtr.Zero) LocalFree(pSid);
                if (hToken != IntPtr.Zero) CloseHandle(hToken);
            }
        }

        /// <summary>
        /// Reads the current process token's mandatory integrity RID back and returns true only when it is
        /// Low (0x1000) or below, so the worker can verify that the integrity drop actually took effect.
        /// </summary>
        public static bool IsCurrentProcessLowIntegrity()
        {
            IntPtr hToken = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(Win32Native.GetCurrentProcess(), TOKEN_QUERY, out hToken))
                    return false;
                GetTokenInformation(hToken, TokenIntegrityLevel, IntPtr.Zero, 0, out uint needed);
                if (needed == 0) return false;
                buf = Marshal.AllocHGlobal((int)needed);
                if (!GetTokenInformation(hToken, TokenIntegrityLevel, buf, needed, out _))
                    return false;
                var tml = (TOKEN_MANDATORY_LABEL)Marshal.PtrToStructure(buf, typeof(TOKEN_MANDATORY_LABEL));
                if (tml.Label.Sid == IntPtr.Zero) return false;
                IntPtr pCount = GetSidSubAuthorityCount(tml.Label.Sid);
                byte count = Marshal.ReadByte(pCount);
                if (count == 0) return false;
                IntPtr pRid = GetSidSubAuthority(tml.Label.Sid, (uint)(count - 1));
                uint rid = (uint)Marshal.ReadInt32(pRid);
                return rid <= SECURITY_MANDATORY_LOW_RID;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (hToken != IntPtr.Zero) CloseHandle(hToken);
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "TerminateProcess")]
        private static extern bool EndProcess(IntPtr hProcess, uint uExitCode);

        /// <summary>Out of memory, .NET may fail to look up its own error text and then shows an "Assert Failure" window in front
        /// of the user, with this process waiting behind it. So close at once: the parent starts a new reader.</summary>
        private static void CloseWhenOutOfMemory()
        {
            Marshal.Prelink(typeof(ExtractWorker).GetMethod(nameof(EndProcess), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
            AppDomain.CurrentDomain.FirstChanceException += (s, e) =>
            {
                if (e.Exception is OutOfMemoryException) EndProcess(new IntPtr(-1), 3);   // -1: this process
            };
        }

        public static int RunStdioLoop()
        {
            CloseWhenOutOfMemory();
            // Keep raw stdout for protocol JSON ONLY; redirect Console.Out to stderr so nothing leaks!
            var realOut = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            var realIn = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            Console.SetOut(Console.Error);

            // Drop process integrity level to Low (S-1-16-4096) before parsing any untrusted file,
            // and VERIFY it took effect. If not, refuse every request (the parent reports the failure).
            bool lowIntegrity = TryDropToLowIntegrity() && IsCurrentProcessLowIntegrity();
            if (!lowIntegrity)
                Console.Error.WriteLine("[ExtractWorker] Low integrity could not be applied; refusing to extract.");

            try
            {
                string line;
                while ((line = realIn.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    ExtractResponse resp;
                    if (!lowIntegrity)
                    {
                        resp = new ExtractResponse { Status = "sandbox_unavailable", Error = "low integrity token could not be applied" };
                    }
                    else
                    {
                        try
                        {
                            var req = JsonSerializer.Deserialize<ExtractRequest>(line);
                            resp = req == null
                                ? new ExtractResponse { Status = "corrupt", Error = "empty request" }
                                : ExtractFile(req);
                        }
                        catch (Exception ex)
                        {
                            resp = new ExtractResponse { Status = "corrupt", Error = ex.Message };
                        }
                    }
                    realOut.WriteLine(JsonSerializer.Serialize(resp, JsonOpts));
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[ExtractWorker] Fatal: " + ex.Message);
                return 1;
            }
        }

        public static ExtractResponse ExtractFile(ExtractRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Path))
                return new ExtractResponse { Status = "missing", Error = "path is empty" };
            if (!File.Exists(Win32Native.ToLongPath(req.Path)))   // F2
                return new ExtractResponse { Status = "missing" };
            if (Win32Native.IsLiveCloudOnly(req.Path))
                return new ExtractResponse { Status = "cloud_only" };

            string ext = (req.Ext ?? Path.GetExtension(req.Path).TrimStart('.')).Trim().ToUpperInvariant();
            int maxPages = req.MaxPages > 0 ? req.MaxPages : 500;
            int maxChars = req.MaxChars > 0 ? req.MaxChars : 2_000_000;

            try
            {
                if (string.Equals(req.Mode, "pdf_inspect", StringComparison.OrdinalIgnoreCase))
                    return InspectPdfPages(req.Path, maxPages, maxChars);

                ExtractResponse res;
                switch (ext)
                {
                    case "PDF":
                        res = ExtractPdf(req.Path, maxPages, maxChars, req.SnippetQuery, req.StopAfterMs);
                        break;
                    case "DOCX":
                        // M7: a password-protected .docx/.xlsx is an OLE container, not a ZIP: report "encrypted", not "corrupt".
                        res = IsOleContainer(req.Path) ? new ExtractResponse { Status = "encrypted" } : ExtractDocx(req.Path, maxChars);
                        break;
                    case "XLSX":
                    case "XLS":
                        if (ext == "XLSX" && IsOleContainer(req.Path)) { res = new ExtractResponse { Status = "encrypted" }; break; }
                        try { res = ExtractExcel(req.Path, maxChars); }
                        catch (Exception ex) when (ex.GetType().Name.IndexOf("Password", StringComparison.OrdinalIgnoreCase) >= 0
                            || (ex.Message ?? "").IndexOf("encrypt", StringComparison.OrdinalIgnoreCase) >= 0
                            || (ex.Message ?? "").IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            res = new ExtractResponse { Status = "encrypted", Error = ex.Message };   // M7
                        }
                        break;
                    case "TXT":
                    case "CSV":
                    case "MD":
                    case "DXF":
                        res = ExtractPlainText(req.Path, ext, maxChars);
                        break;
                    default:
                        return new ExtractResponse { Status = "unsupported", Error = $"unsupported extension: {ext}" };
                }

                if (res.Status == "ok" && !string.IsNullOrEmpty(res.Text))
                {
                    // Collapse CJK whitespace inside cells/paragraphs, keeping HardBreak boundaries intact
                    string collapsed = CollapseCjkCore(res.Text);
                    if (!string.IsNullOrWhiteSpace(req.SnippetQuery))
                    {
                        res.Snippet = BuildSnippetFromCollapsed(collapsed, req.SnippetQuery,
                            req.MaxSnippetChars > 0 ? req.MaxSnippetChars : 200, out bool redacted);
                        res.SnippetRedacted = redacted;
                        res.Text = null; // Don't send full body back over pipe when only a snippet was requested
                    }
                    else
                    {
                        res.Text = FinalizeHardBreaks(collapsed);
                    }
                }
                return res;
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                return new ExtractResponse { Status = "locked", Error = ex.Message };
            }
            catch (UnauthorizedAccessException ex)
            {
                return new ExtractResponse { Status = "locked", Error = ex.Message };
            }
            catch (Exception ex)
            {
                return new ExtractResponse { Status = "corrupt", Error = ex.Message };
            }
        }

        private static int s_pdfRequests;

        // Test only, like the delay below: the reader process stops. "used": only when it has served a request before.
        private static void StopForTest(string path)
        {
            s_pdfRequests++;
            string crash = Environment.GetEnvironmentVariable("LFM_TEST_PDF_CRASH");
            if (!string.IsNullOrEmpty(crash) && Path.GetFileName(path).IndexOf("_crash_test_", StringComparison.OrdinalIgnoreCase) >= 0
                && (crash == "always" || (crash == "used" && s_pdfRequests > 1)))
                Process.GetCurrentProcess().Kill();
        }

        private static ExtractResponse ExtractPdf(string path, int maxPages, int maxChars, string snippetQuery = null, int stopAfterMs = 0)
        {
            StopForTest(path);
            // Test-only hang simulation (shared with InspectPdfPages so fast text mode timeout/cancel tests run identically).
            string delayEnv = Environment.GetEnvironmentVariable("LFM_TEST_PDF_INSPECT_DELAY_MS");
            if (!string.IsNullOrEmpty(delayEnv)
                && Path.GetFileName(path).IndexOf("_hang_test_", StringComparison.OrdinalIgnoreCase) >= 0
                && int.TryParse(delayEnv, out int delayMs) && delayMs > 0 && delayMs <= 60_000)
                Thread.Sleep(delayMs);

            var sb = new StringBuilder(4096);
            int pagesRead = 0;
            bool truncated = false;
            string[] snippetTerms = string.IsNullOrWhiteSpace(snippetQuery)
                ? null
                : snippetQuery.Split(new[] { ' ', '　', '、', ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(TextFolding.FoldForSearch)
                    .Where(t => !string.IsNullOrEmpty(t))
                    .ToArray();

            Exception badPage = null;
            var sw = Stopwatch.StartNew();
            try
            {
                // Stream page-by-page with NO 50 MB size cap (v10 #12: large CAD drawing sets still index!)
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var doc = PdfDocument.Open(fs))
                {
                    doc.AddPageFactory<PdfTextPage, PdfTextPageFactory>();
                    int total = doc.NumberOfPages;
                    int limit = Math.Min(total, maxPages);
                    if (total > maxPages) truncated = true;

                    for (int p = 1; p <= limit; p++)
                    {
                        string t;
                        try { t = doc.GetPage<PdfTextPage>(p).Text; }
                        catch (Exception ex) when (!(ex is PdfDocumentEncryptedException) && !(ex is IOException))
                        {
                            badPage = ex;   // the other pages can still be read
                            t = null;
                        }
                        pagesRead++;
                        if (!string.IsNullOrWhiteSpace(t))
                        {
                            if (sb.Length > 0) sb.Append('\n');
                            sb.Append(t);

                            // Short-circuit on first matching page during query-time snippet extraction (<= 1s budget!)
                            if (snippetTerms != null && snippetTerms.Length > 0)
                            {
                                string foldedPage = TextFolding.FoldForSearch(CollapseCjkCore(t));
                                if (snippetTerms.Any(term => foldedPage.IndexOf(term, StringComparison.Ordinal) >= 0)) break;
                            }
                        }
                        if (sb.Length >= maxChars || (stopAfterMs > 0 && sb.Length > 0 && p < limit && sw.ElapsedMilliseconds >= stopAfterMs))
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
            }
            catch (PdfDocumentEncryptedException)
            {
                return new ExtractResponse { Status = "encrypted" };
            }
            catch (Exception ex) when (ex.Message != null && ex.Message.IndexOf("encrypt", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new ExtractResponse { Status = "encrypted", Error = ex.Message };
            }

            string text = sb.ToString();
            if (badPage != null) truncated = true;   // the text is not complete
            if (string.IsNullOrWhiteSpace(text) && badPage != null)
                return new ExtractResponse { Status = "corrupt", Error = badPage.Message, PagesRead = pagesRead };
            if (string.IsNullOrWhiteSpace(text))
                return new ExtractResponse { Status = "no_text_layer", PagesRead = pagesRead, Truncated = truncated };

            if (text.Length > maxChars) { text = text.Substring(0, maxChars); truncated = true; }
            return new ExtractResponse { Status = "ok", Text = text, PagesRead = pagesRead, Truncated = truncated };
        }

        /// <summary>
        /// Phase 2.4: per-page PdfPig inspection (width/height in pt, rotation, vector primitive count, image count,
        /// and text layer) matching Spike S.1 parity numbers, executed inside the Low-Integrity Job Object worker.
        /// </summary>
        private static ExtractResponse InspectPdfPages(string path, int maxPages, int maxChars)
        {
            // Test-only hang simulation: requires BOTH env var AND "_hang_test_" in the filename so real PDFs are never delayed.
            string delayEnv = Environment.GetEnvironmentVariable("LFM_TEST_PDF_INSPECT_DELAY_MS");
            if (!string.IsNullOrEmpty(delayEnv)
                && Path.GetFileName(path).IndexOf("_hang_test_", StringComparison.OrdinalIgnoreCase) >= 0
                && int.TryParse(delayEnv, out int delayMs) && delayMs > 0 && delayMs <= 60_000)
            {
                Thread.Sleep(delayMs);
            }

            var pages = new List<PdfPageInspectInfo>();
            bool truncated = false;
            int textBudget = maxChars;
            try
            {
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var doc = PdfDocument.Open(fs))
                {
                    int total = doc.NumberOfPages;
                    int limit = Math.Min(total, maxPages);
                    if (total > maxPages) truncated = true;

                    for (int p = 1; p <= limit; p++)
                    {
                        var page = doc.GetPage(p);
                        string rawText = page.Text ?? "";
                        bool hasText = !string.IsNullOrWhiteSpace(rawText);
                        string storedText = "";
                        if (hasText && textBudget > 0)
                        {
                            if (rawText.Length > textBudget)
                            {
                                storedText = rawText.Substring(0, textBudget);
                                textBudget = 0;
                                truncated = true;
                            }
                            else
                            {
                                storedText = rawText;
                                textBudget -= rawText.Length;
                            }
                        }

                        int vectors = 0;
                        try
                        {
                            foreach (var pathObj in page.Paths)
                                foreach (var sub in pathObj)
                                    vectors += sub.Commands.Count(c => !(c is PdfSubpath.Move));
                        }
                        catch { }

                        int images = 0;
                        try { images = page.NumberOfImages; } catch { }

                        pages.Add(new PdfPageInspectInfo
                        {
                            Page = p,
                            WidthPt = Math.Round(page.Width, 2),
                            HeightPt = Math.Round(page.Height, 2),
                            Rotation = page.Rotation.Value,
                            VectorPrimitives = vectors,
                            ImageCount = images,
                            HasText = hasText,
                            Text = storedText,
                        });
                    }
                }
            }
            catch (PdfDocumentEncryptedException)
            {
                return new ExtractResponse { Status = "encrypted" };
            }
            catch (Exception ex) when (ex.Message != null && ex.Message.IndexOf("encrypt", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return new ExtractResponse { Status = "encrypted", Error = ex.Message };
            }

            return new ExtractResponse { Status = "ok", PagesRead = pages.Count, Truncated = truncated, Pages = pages };
        }

        // BUG-01: Pure ZipArchive + XmlReader. OpenXml's ZipPackage touches IsolatedStorage/%TEMP%,
        // which the Low Integrity worker cannot access ("Access to the path is denied").
        private const long MaxDocxXmlBytes = 256L * 1024 * 1024;
        private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        private static ExtractResponse ExtractDocx(string path, int maxChars)
        {
            var sb = new StringBuilder(4096);
            bool truncated = false;
            using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
            {
                var entry = zip.GetEntry("word/document.xml");
                if (entry == null)
                    return new ExtractResponse { Status = "corrupt", Error = "word/document.xml not found" };
                if (entry.Length > MaxDocxXmlBytes)
                    return new ExtractResponse { Status = "corrupt", Error = "document.xml exceeds size limit" };

                ReadWordPart(entry, sb, maxChars, ref truncated);
                // Headers and footers often hold the job name; the pipelines read them too, so both find the same files.
                foreach (var part in zip.Entries.Where(e => WordHeaderFooterRx.IsMatch(e.FullName)).OrderBy(e => e.FullName, StringComparer.Ordinal))
                    if (part.Length <= MaxDocxXmlBytes && sb.Length < maxChars) ReadWordPart(part, sb, maxChars, ref truncated);
            }

            string text = sb.ToString();
            if (string.IsNullOrWhiteSpace(text))
                return new ExtractResponse { Status = "no_text_layer" };
            if (text.Length > maxChars) { text = text.Substring(0, maxChars); truncated = true; }
            return new ExtractResponse { Status = "ok", Text = text, Truncated = truncated };
        }

        private static readonly Regex WordHeaderFooterRx = new Regex(@"^word/(header|footer)\d*\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Appends the text of one Word XML part, paragraphs separated by HardBreak.</summary>
        private static void ReadWordPart(ZipArchiveEntry entry, StringBuilder sb, int maxChars, ref bool truncated)
        {
            var para = new StringBuilder(256);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersInDocument = MaxDocxXmlBytes,
            };
            using (var es = entry.Open())
            using (var xr = XmlReader.Create(es, settings))
            {
                bool inText = false;
                // M7: text boxes put a <w:p> inside a <w:p>; keep the outer paragraph's text on a stack
                // instead of clearing it when the inner one starts.
                var outer = new System.Collections.Generic.Stack<StringBuilder>();
                while (xr.Read())
                {
                    if (xr.NodeType == XmlNodeType.Element && xr.NamespaceURI == WordNs)
                    {
                        switch (xr.LocalName)
                        {
                            case "p":
                                if (!xr.IsEmptyElement) { outer.Push(para); para = new StringBuilder(256); }
                                break;
                            case "t": inText = !xr.IsEmptyElement; break;
                            case "tab": para.Append(' '); break;
                            case "br": case "cr": para.Append(' '); break;
                        }
                    }
                    else if (xr.NodeType == XmlNodeType.EndElement && xr.NamespaceURI == WordNs)
                    {
                        if (xr.LocalName == "t") inText = false;
                        else if (xr.LocalName == "p")
                        {
                            // Each paragraph (incl. table-cell paragraphs) separated by HardBreak so
                            // "田中" / "太郎" in adjacent paragraphs never collapse into "田中太郎".
                            if (para.Length > 0 && !string.IsNullOrWhiteSpace(para.ToString()))
                            {
                                if (sb.Length > 0) sb.Append(HardBreak);
                                sb.Append(para);
                                if (sb.Length >= maxChars) { truncated = true; break; }
                            }
                            para = outer.Count > 0 ? outer.Pop() : new StringBuilder(256);
                        }
                    }
                    else if (inText && (xr.NodeType == XmlNodeType.Text || xr.NodeType == XmlNodeType.SignificantWhitespace || xr.NodeType == XmlNodeType.Whitespace))
                    {
                        if (para.Length < maxChars) para.Append(xr.Value);
                        else truncated = true;
                    }
                }
            }
        }

        private static ExtractResponse ExtractExcel(string path, int maxChars)
        {
            var sb = new StringBuilder(4096);
            bool truncated = false;
            using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = ExcelReaderFactory.CreateReader(fs))
            {
                do
                {
                    if (!string.IsNullOrEmpty(reader.Name))
                    {
                        if (sb.Length > 0) sb.Append(HardBreak);
                        sb.Append(reader.Name).Append(HardBreak);
                    }
                    while (reader.Read())
                    {
                        bool anyInRow = false;
                        for (int c = 0; c < reader.FieldCount; c++)
                        {
                            object val = reader.GetValue(c);
                            if (val == null) continue;
                            string s = val.ToString();
                            if (string.IsNullOrWhiteSpace(s)) continue;
                            // Separate Excel cells with " | " so phrases NEVER falsely match across adjacent cells (v10 #11)!
                            if (anyInRow) sb.Append(" | ");
                            sb.Append(s.Trim());
                            anyInRow = true;
                        }
                        // Row boundary survives the CJK collapse (HardBreak is not whitespace)
                        if (anyInRow) sb.Append(HardBreak);
                        if (sb.Length >= maxChars) { truncated = true; break; }
                    }
                    if (truncated) break;
                }
                while (reader.NextResult());
            }

            string text = sb.ToString();
            if (string.IsNullOrWhiteSpace(text.Replace(HardBreak, ' ')))
                return new ExtractResponse { Status = "no_text_layer" };
            if (text.Length > maxChars) { text = text.Substring(0, maxChars); truncated = true; }
            return new ExtractResponse { Status = "ok", Text = text, Truncated = truncated };
        }

        private static ExtractResponse ExtractPlainText(string path, string ext, int maxChars)
        {
            bool isDxf = ext == "DXF";
            byte[] raw;
            using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                int toRead = (int)Math.Min(fs.Length, 5L * 1024 * 1024);
                raw = new byte[toRead];
                int offset = 0;
                while (offset < toRead)
                {
                    int r = fs.Read(raw, offset, toRead - offset);
                    if (r <= 0) break;
                    offset += r;
                }
                if (offset < toRead) Array.Resize(ref raw, offset);
                // M7: the 5 MB slice can end inside a UTF-8 character; strict UTF-8 then failed and the whole
                // text was decoded as CP932 (mojibake). Drop the incomplete tail before decoding.
                if (fs.Length > raw.Length) raw = TrimIncompleteUtf8Tail(raw);
            }

            if (raw.Length == 0) return new ExtractResponse { Status = "no_text_layer" };

            string text = isDxf ? DxfPipelineAdapter.DecodeDxf(raw) : DecodeTextSmart(raw);
            if (string.IsNullOrWhiteSpace(text))
                return new ExtractResponse { Status = "no_text_layer" };
            // The drawing's texts as they are shown (\U+XXXX and MTEXT codes decoded), in front of the raw file.
            if (isDxf) text = DxfPipelineAdapter.ReadableText(text) + "\n" + text;

            // CSV lines are records: never collapse CJK text across rows
            if (ext == "CSV")
                text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\n', HardBreak);

            bool truncated = text.Length > maxChars;
            if (truncated) text = text.Substring(0, maxChars);
            return new ExtractResponse { Status = "ok", Text = text, Truncated = truncated };
        }

        /// <summary>
        /// Decodes text accurately across BOM UTF-8/UTF-16, BOM-less UTF-16LE/BE, strict UTF-8, and CP932 (Shift-JIS / DXF ANSI_932).
        /// </summary>
        public static string DecodeTextSmart(byte[] bytes, bool preferCp932OnDxf = false)
        {
            if (bytes == null || bytes.Length == 0) return "";

            // 1. Check BOMs
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, (bytes.Length - 2) & ~1);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, (bytes.Length - 2) & ~1);

            // 2. Detect BOM-less UTF-16LE / UTF-16BE BEFORE any binary NUL check!
            var u16 = DetectBomlessUtf16(bytes);
            if (u16 == Utf16Kind.LittleEndian)
                return Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1);
            if (u16 == Utf16Kind.BigEndian)
                return Encoding.BigEndianUnicode.GetString(bytes, 0, bytes.Length & ~1);

            // 3. DXF with $DWGCODEPAGE ANSI_932 -> CP932
            if (preferCp932OnDxf)
            {
                string head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
                if (head.IndexOf("ANSI_932", StringComparison.OrdinalIgnoreCase) >= 0)
                    return Cp932.GetString(bytes);
            }

            // 4. Strict UTF-8 -> CP932 fallback
            try { return StrictUtf8.GetString(bytes); }
            catch { return Cp932.GetString(bytes); }
        }

        /// <summary>True when bytes start with a UTF-16 BOM or match BOM-less UTF-16LE/BE (used before binary NUL checks).</summary>
        internal static bool IsUtf16(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 2) return false;
            if ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)) return true;
            return DetectBomlessUtf16(bytes) != Utf16Kind.None;
        }

        /// <summary>M7: true for an OLE compound file (D0 CF 11 E0 …), the container of encrypted Office files.</summary>
        internal static bool IsOleContainer(string path)
        {
            try
            {
                using (var fs = new FileStream(Win32Native.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var h = new byte[4];
                    return fs.Read(h, 0, 4) == 4 && h[0] == 0xD0 && h[1] == 0xCF && h[2] == 0x11 && h[3] == 0xE0;
                }
            }
            catch { return false; }
        }

        /// <summary>M7: removes a UTF-8 sequence cut off at the end of a slice (at most 3 bytes).</summary>
        internal static byte[] TrimIncompleteUtf8Tail(byte[] b)
        {
            int n = b.Length;
            for (int back = 1; back <= 3 && back <= n; back++)
            {
                byte c = b[n - back];
                if ((c & 0xC0) == 0x80) continue;                       // continuation byte: keep looking for the lead
                int need = (c & 0xE0) == 0xC0 ? 2 : (c & 0xF0) == 0xE0 ? 3 : (c & 0xF8) == 0xF0 ? 4 : 1;
                if (need > back) Array.Resize(ref b, n - back);       // lead byte without all its continuation bytes
                return b;
            }
            return b;
        }

        public enum Utf16Kind { None, LittleEndian, BigEndian }

        public static bool LooksLikeUtf16Le(byte[] bytes) => DetectBomlessUtf16(bytes) == Utf16Kind.LittleEndian;

        public static bool LooksLikeUtf16Be(byte[] bytes) => DetectBomlessUtf16(bytes) == Utf16Kind.BigEndian;

        /// <summary>
        /// Heuristic BOM-less UTF-16 detection on the first 512 bytes. A code unit is "valid" when it is
        /// printable ASCII/whitespace, Latin/Greek/Cyrillic, general punctuation/symbols, CJK (incl. U+3000
        /// and 一 U+4E00 whose low byte is 0x00), Hangul, fullwidth forms or a surrogate. Requires >= 90 % valid
        /// units AND at least one zero byte in the high-byte position of that byte order (pure ASCII/UTF-8/CP932
        /// files never contain 0x00 bytes, so they are never mistaken for UTF-16).
        /// </summary>
        public static Utf16Kind DetectBomlessUtf16(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4) return Utf16Kind.None;
            int sample = Math.Min(bytes.Length, 512) & ~1;
            int pairs = sample / 2;
            if (pairs < 2) return Utf16Kind.None;

            int zeroAtOdd = 0, zeroAtEven = 0, validLe = 0, validBe = 0;
            for (int i = 0; i < sample; i += 2)
            {
                byte b0 = bytes[i];
                byte b1 = bytes[i + 1];
                if (b0 == 0) zeroAtEven++;
                if (b1 == 0) zeroAtOdd++;
                if (IsPlausibleUtf16Unit((ushort)(b0 | (b1 << 8)))) validLe++;
                if (IsPlausibleUtf16Unit((ushort)((b0 << 8) | b1))) validBe++;
            }

            bool leOk = zeroAtOdd >= 1 && validLe >= pairs * 0.9;
            bool beOk = zeroAtEven >= 1 && validBe >= pairs * 0.9;
            if (leOk && beOk)
                return zeroAtEven > zeroAtOdd ? Utf16Kind.BigEndian : Utf16Kind.LittleEndian;
            if (leOk) return Utf16Kind.LittleEndian;
            if (beOk) return Utf16Kind.BigEndian;
            return Utf16Kind.None;
        }

        private static bool IsPlausibleUtf16Unit(ushort ch) =>
            ch == '\t' || ch == '\r' || ch == '\n' || ch == 0x000C ||
            (ch >= 0x0020 && ch <= 0x007E) ||
            (ch >= 0x00A0 && ch <= 0x052F) ||   // Latin-1, Latin Ext, IPA, Greek, Cyrillic
            (ch >= 0x2000 && ch <= 0x2BFF) ||   // punctuation, symbols, arrows, ①, box drawing
            (ch >= 0x3000 && ch <= 0x9FFF) ||   // CJK symbols (U+3000), kana, CJK Ext A, unified ideographs (一 U+4E00)
            (ch >= 0xAC00 && ch <= 0xD7AF) ||   // Hangul
            (ch >= 0xD800 && ch <= 0xDFFF) ||   // surrogates (emoji / Ext B)
            (ch >= 0xF900 && ch <= 0xFAFF) ||   // CJK compatibility
            (ch >= 0xFF00 && ch <= 0xFFEF);     // fullwidth / halfwidth forms

        /// <summary>
        /// Collapses whitespace (spaces and line breaks) between adjacent CJK characters (v10 #11),
        /// e.g. "構造計\n算書" -> "構造計算書", while preserving whitespace around Latin words, " | " cell dividers
        /// and HardBreak boundaries (Excel rows/sheets, DOCX paragraphs/cells), which become '\n'.
        /// </summary>
        public static string CollapseCjkLineBreaks(string text) => FinalizeHardBreaks(CollapseCjkCore(text));

        /// <summary>Collapse step that keeps HardBreak markers (idempotent).</summary>
        internal static string CollapseCjkCore(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (IsCollapsibleWhitespace(c))
                {
                    bool hasNewline = false;
                    while (i < text.Length && IsCollapsibleWhitespace(text[i]))
                    {
                        if (text[i] == '\r' || text[i] == '\n') hasNewline = true;
                        i++;
                    }

                    char prev = sb.Length > 0 ? sb[sb.Length - 1] : '\0';
                    char next = i < text.Length ? text[i] : '\0';

                    // Strip whitespace runs directly between two CJK characters (within one cell/paragraph).
                    // HardBreak is not whitespace, so it is never part of a run and never collapsed.
                    if (IsCjkChar(prev) && IsCjkChar(next))
                        continue;
                    if (prev == HardBreak || next == HardBreak || next == '\0' || sb.Length == 0)
                        continue; // drop whitespace adjacent to a hard boundary / at the edges
                    sb.Append(hasNewline ? '\n' : ' ');
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            return sb.ToString();
        }

        internal static string FinalizeHardBreaks(string text) =>
            string.IsNullOrEmpty(text) ? (text ?? "") : text.Replace(HardBreak, '\n');

        private static bool IsCollapsibleWhitespace(char c) =>
            c == '\r' || c == '\n' || c == ' ' || c == '\t' || c == '　' || c == ' ';

        private static bool IsCjkChar(char c) =>
            (c >= '々' && c <= '〇') || // 々 〆 〇
            (c >= '぀' && c <= 'ヿ') || // Hiragana & Katakana
            (c >= '㐀' && c <= '鿿') || // CJK Unified Ideographs + Ext A
            (c >= '豈' && c <= '﫿') || // CJK Compatibility Ideographs
            (c >= 'ｦ' && c <= 'ﾟ');   // Half-width Katakana

        /// <summary>
        /// Builds a ≤ maxChars snippet around the first matching query term. Returns "" when no term
        /// matches (never falls back to the beginning of the document) and when the snippet or its
        /// surroundings contain secret-looking content.
        /// </summary>
        public static string BuildSnippet(string rawText, string query, int maxChars = 200)
            => BuildSnippetFromCollapsed(CollapseCjkCore(rawText), query, maxChars, out _);

        internal static string BuildSnippetFromCollapsed(string collapsed, string query, int maxChars, out bool redacted)
        {
            redacted = false;
            if (string.IsNullOrEmpty(collapsed)) return "";
            maxChars = Math.Max(20, Math.Min(1000, maxChars));
            string[] terms = (query ?? "").Split(new[] { ' ', '　', '、', ',' }, StringSplitOptions.RemoveEmptyEntries);

            int center = -1;
            // 1. Exact (case-insensitive) position in the collapsed text
            foreach (string t in terms)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                int pos = collapsed.IndexOf(t, StringComparison.OrdinalIgnoreCase);
                if (pos >= 0) { center = pos; break; }
            }
            // 2. Folded match mapped proportionally into the collapsed text
            if (center < 0)
            {
                string foldedText = TextFolding.FoldForSearch(collapsed);
                foreach (string t in terms)
                {
                    string ft = TextFolding.FoldForSearch(t);
                    if (string.IsNullOrEmpty(ft)) continue;
                    int pos = foldedText.IndexOf(ft, StringComparison.Ordinal);
                    if (pos >= 0)
                    {
                        center = foldedText.Length > 0 ? (int)((long)pos * collapsed.Length / foldedText.Length) : 0;
                        break;
                    }
                }
            }

            if (center < 0)
                return ""; // H2: never return the beginning of the document when nothing matches

            int start = Math.Max(0, Math.Min(center - maxChars / 3, collapsed.Length - 1));
            int len = Math.Min(maxChars, collapsed.Length - start);
            if (start > 0 && char.IsLowSurrogate(collapsed[start])) { start++; len = Math.Max(0, len - 1); }
            if (len > 0 && start + len < collapsed.Length && char.IsHighSurrogate(collapsed[start + len - 1])) len--;

            // H2: scan the snippet plus a margin on both sides so a key cut at the snippet edge is still caught
            int wStart = Math.Max(0, start - 120);
            int wEnd = Math.Min(collapsed.Length, start + len + 120);
            string window = FinalizeHardBreaks(collapsed.Substring(wStart, wEnd - wStart));
            if (SecretContentScanner.ContainsSecret(window))
            {
                redacted = true;
                return "";
            }

            string slice = FinalizeHardBreaks(collapsed.Substring(start, len)).Replace('\n', ' ').Trim();
            return (start > 0 ? "…" : "") + slice + (start + len < collapsed.Length ? "…" : "");
        }

        private static bool IsSharingViolation(IOException ex)
        {
            int hr = ex.HResult & 0xFFFF;
            return hr == 32 || hr == 33; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        }
    }

    /// <summary>
    /// Manages a persistent sandboxed `LocalFiles.Mcp.exe --extract-worker` child process confined to a
    /// Win32 Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE + 512 MB process memory limit + 1 active process).
    /// The worker is created SUSPENDED, assigned to the job (verified), and only then resumed, so no untrusted
    /// parsing ever runs outside the job. If the worker exe is missing or sandboxing fails, extraction is
    /// SKIPPED (never run in-process); <see cref="Status"/> explains why. Kills and respawns only the worker
    /// if a malformed PDF hangs past the timeout or crashes (v10 #16).
    /// </summary>
    public sealed class SandboxedExtractClient : IDisposable
    {
        private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
        private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
        private const uint JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION = 0x00000400;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        private const int JobObjectExtendedLimitInformation = 9;

        private const uint CREATE_SUSPENDED = 0x00000004;
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const int STARTF_USESTDHANDLES = 0x00000100;
        private const uint HANDLE_FLAG_INHERIT = 0x00000001;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ_WRITE = 0x00000003;
        private const uint OPEN_EXISTING = 3;
        private const uint WAIT_OBJECT_0 = 0;
        private const uint RESUME_FAILED = 0xFFFFFFFF;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(SafeHandle hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, ref SECURITY_ATTRIBUTES lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(
            string lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
            bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        private static readonly TimeSpan SandboxRetryBackoff = TimeSpan.FromMinutes(10);

        private readonly object _lock = new object();
        private readonly string _workerExePath;
        private readonly bool _useInProcess;
        private IntPtr _hJob = IntPtr.Zero;
        private IntPtr _hProcess = IntPtr.Zero;
        private StreamWriter _stdin;
        private StreamReader _stdout;
        private bool _disposed;
        private DateTime _sandboxFailedUntilUtc = DateTime.MinValue;
        private volatile string _status;

        public SandboxedExtractClient(string workerExePath = null, bool forceInProcess = false)
        {
            // forceInProcess is an explicit test-only opt-in; production never falls back to in-process parsing.
            _useInProcess = forceInProcess;
            if (forceInProcess)
            {
                _status = "in_process_forced";
                return;
            }
            string candidate = workerExePath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LocalFiles.Mcp.exe");
            if (File.Exists(candidate))
            {
                _workerExePath = candidate;
                _status = "ready";
            }
            else
            {
                _status = "worker_missing: 抽出ワーカー (LocalFiles.Mcp.exe) が見つからないため本文抽出をスキップしています";
            }
        }

        /// <summary>ready | ok | in_process_forced | worker_missing: … | sandbox_failed: …</summary>
        public string Status => _status;
        internal bool IsInProcess => _useInProcess;
        internal string WorkerExePath => _workerExePath;

        /// <summary>False when extraction cannot run safely right now (missing worker / sandbox failure in backoff).</summary>
        public bool IsAvailable
        {
            get
            {
                if (_useInProcess) return true;
                if (_workerExePath == null) return false;
                return DateTime.UtcNow >= _sandboxFailedUntilUtc;
            }
        }

        public ExtractResponse Extract(ExtractRequest req, int timeoutMs, out bool timedOut, CancellationToken ct = default)
            => ExtractCore(req, timeoutMs, Timeout.Infinite, false, out timedOut, ct);

        /// <summary>
        /// Total-budget variant: the time spent waiting for the worker lock counts against <paramref name="totalBudgetMs"/>.
        /// Returns Status="busy" when the lock cannot be taken within the budget (the worker is serving another request).
        /// </summary>
        public ExtractResponse ExtractWithinBudget(ExtractRequest req, int totalBudgetMs, out bool timedOut, CancellationToken ct = default)
            => ExtractCore(req, totalBudgetMs, totalBudgetMs, true, out timedOut, ct);

        /// <summary>The reader can stop for reasons that have nothing to do with the file (memory used up by files before it,
        /// Windows shutting down). The file gets a second chance with a new reader before it is reported.</summary>
        private ExtractResponse ExtractCore(ExtractRequest req, int timeoutMs, int lockWaitMs, bool budgetIncludesLockWait, out bool timedOut, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            var resp = ExtractOnce(req, timeoutMs, lockWaitMs, budgetIncludesLockWait, out timedOut, ct);
            if (resp.Status != "crashed") return resp;
            if (budgetIncludesLockWait)
            {
                timeoutMs -= (int)sw.ElapsedMilliseconds;
                lockWaitMs = timeoutMs;
                if (timeoutMs <= 0) return resp;
            }
            return ExtractOnce(req, timeoutMs, lockWaitMs, budgetIncludesLockWait, out timedOut, ct);
        }

        private ExtractResponse ExtractOnce(ExtractRequest req, int timeoutMs, int lockWaitMs, bool budgetIncludesLockWait, out bool timedOut, CancellationToken ct)
        {
            timedOut = false;
            ct.ThrowIfCancellationRequested();
            if (_useInProcess)
                return ExtractWorker.ExtractFile(req);
            if (_workerExePath == null)
                return new ExtractResponse { Status = "sandbox_unavailable", Error = _status };
            if (DateTime.UtcNow < _sandboxFailedUntilUtc)
                return new ExtractResponse { Status = "sandbox_unavailable", Error = _status };

            var waitSw = Stopwatch.StartNew();
            bool taken = false;
            try
            {
                if (lockWaitMs < 0) Monitor.Enter(_lock, ref taken);
                else Monitor.TryEnter(_lock, Math.Max(0, lockWaitMs), ref taken);
                if (!taken)
                    return new ExtractResponse { Status = "busy", Error = "extract worker is busy" };

                if (_disposed) return new ExtractResponse { Status = "sandbox_unavailable", Error = "disposed" };

                int effectiveTimeout = budgetIncludesLockWait
                    ? timeoutMs - (int)waitSw.ElapsedMilliseconds
                    : timeoutMs;
                if (effectiveTimeout <= 0)
                    return new ExtractResponse { Status = "busy", Error = "budget exhausted while waiting for the worker" };

                if (!EnsureWorkerStarted(out string startError))
                {
                    _sandboxFailedUntilUtc = DateTime.UtcNow + SandboxRetryBackoff;
                    _status = "sandbox_failed: " + startError;
                    return new ExtractResponse { Status = "sandbox_unavailable", Error = _status };
                }

                try
                {
                    string json = JsonSerializer.Serialize(req, JsonOpts);
                    _stdin.WriteLine(json);
                    _stdin.Flush();

                    var readTask = _stdout.ReadLineAsync();
                    try
                    {
                        if (!readTask.Wait(effectiveTimeout, ct))
                        {
                            timedOut = true;
                            KillWorker();
                            return new ExtractResponse { Status = "timeout", Error = $"extraction exceeded {effectiveTimeout} ms" };
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        KillWorker();
                        throw;
                    }

                    string line = readTask.Result;
                    if (string.IsNullOrEmpty(line))
                    {
                        KillWorker();
                        return new ExtractResponse { Status = "crashed", Error = "worker exited unexpectedly" };
                    }
                    var resp = JsonSerializer.Deserialize<ExtractResponse>(line) ?? new ExtractResponse { Status = "corrupt" };
                    if (resp.Status == "sandbox_unavailable")
                    {
                        // Worker could not verify its Low-Integrity token: refuse and back off.
                        KillWorker();
                        _sandboxFailedUntilUtc = DateTime.UtcNow + SandboxRetryBackoff;
                        _status = "sandbox_failed: " + (resp.Error ?? "low integrity not applied");
                        return resp;
                    }
                    _status = "ok";
                    return resp;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    KillWorker();   // the pipe broke or the answer was cut off
                    return new ExtractResponse { Status = "crashed", Error = ex.Message };
                }
            }
            finally
            {
                if (taken) Monitor.Exit(_lock);
            }
        }

        private bool IsWorkerAlive() =>
            _hProcess != IntPtr.Zero && _stdin != null && WaitForSingleObject(_hProcess, 0) != WAIT_OBJECT_0;

        private bool EnsureWorkerStarted(out string error)
        {
            error = null;
            if (IsWorkerAlive()) return true;
            KillWorker();

            if (_hJob == IntPtr.Zero)
            {
                _hJob = CreateSandboxedJobObject(out error);
                if (_hJob == IntPtr.Zero) return false;
            }

            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)), bInheritHandle = 1 };
            SafeFileHandle stdinRead = null, stdinWrite = null, stdoutRead = null, stdoutWrite = null, nulHandle = null;
            var pi = new PROCESS_INFORMATION();
            bool success = false;
            // H22: parallel workers spawn at the same time; while one worker's child-side pipe ends are inheritable,
            // another CreateProcess(bInheritHandles: true) would copy them, so a crash never closes the pipe.
            // Serialize the window from CreatePipe until those ends are closed in finally.
            lock (s_spawnLock)
            try
            {
                if (!CreatePipe(out stdinRead, out stdinWrite, ref sa, 0) ||
                    !CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0))
                {
                    error = "CreatePipe failed (" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }
                // Parent-side ends must not leak into the child
                SetHandleInformation(stdinWrite, HANDLE_FLAG_INHERIT, 0);
                SetHandleInformation(stdoutRead, HANDLE_FLAG_INHERIT, 0);

                // Worker stderr is discarded (NUL), never mixed into the parent's stdout.
                nulHandle = CreateFileW("NUL", GENERIC_WRITE, FILE_SHARE_READ_WRITE, ref sa, OPEN_EXISTING, 0, IntPtr.Zero);
                if (nulHandle.IsInvalid)
                {
                    error = "open NUL failed (" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }

                var si = new STARTUPINFO
                {
                    cb = Marshal.SizeOf(typeof(STARTUPINFO)),
                    dwFlags = STARTF_USESTDHANDLES,
                    hStdInput = stdinRead.DangerousGetHandle(),
                    hStdOutput = stdoutWrite.DangerousGetHandle(),
                    hStdError = nulHandle.DangerousGetHandle(),
                };
                var cmd = new StringBuilder("\"" + _workerExePath + "\" --extract-worker");
                if (!CreateProcessW(_workerExePath, cmd, IntPtr.Zero, IntPtr.Zero, true,
                        CREATE_SUSPENDED | CREATE_NO_WINDOW, IntPtr.Zero, Path.GetDirectoryName(_workerExePath), ref si, out pi))
                {
                    error = "CreateProcess failed (" + Marshal.GetLastWin32Error() + ")";
                    pi = new PROCESS_INFORMATION();
                    return false;
                }

                // Assign to the Job Object WHILE SUSPENDED and verify before any code of the worker runs
                if (!AssignProcessToJobObject(_hJob, pi.hProcess))
                {
                    error = "AssignProcessToJobObject failed (" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }
                if (ResumeThread(pi.hThread) == RESUME_FAILED)
                {
                    error = "ResumeThread failed (" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }

                _hProcess = pi.hProcess;
                _stdin = new StreamWriter(new FileStream(stdinWrite, FileAccess.Write, 4096, false), new UTF8Encoding(false)) { AutoFlush = true };
                _stdout = new StreamReader(new FileStream(stdoutRead, FileAccess.Read, 4096, false), new UTF8Encoding(false));
                stdinWrite = null;  // owned by the streams now
                stdoutRead = null;
                success = true;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (!success && pi.hProcess != IntPtr.Zero)
                {
                    try { TerminateProcess(pi.hProcess, 1); WaitForSingleObject(pi.hProcess, 2000); } catch { }
                    CloseHandle(pi.hProcess);
                }
                stdinRead?.Dispose();
                stdoutWrite?.Dispose();
                nulHandle?.Dispose();
                stdinWrite?.Dispose();
                stdoutRead?.Dispose();
            }
        }

        private static readonly object s_spawnLock = new object();

        private static IntPtr CreateSandboxedJobObject(out string error)
        {
            error = null;
            IntPtr hJob = CreateJobObjectW(IntPtr.Zero, null);
            if (hJob == IntPtr.Zero)
            {
                error = "CreateJobObject failed (" + Marshal.GetLastWin32Error() + ")";
                return IntPtr.Zero;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_PROCESS_MEMORY |
                                 JOB_OBJECT_LIMIT_ACTIVE_PROCESS | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION,
                    ActiveProcessLimit = 1,
                },
                ProcessMemoryLimit = new UIntPtr(512UL * 1024 * 1024), // 512 MB cap per worker
            };
            int sz = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr ptr = Marshal.AllocHGlobal(sz);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ptr, (uint)sz))
                {
                    error = "SetInformationJobObject failed (" + Marshal.GetLastWin32Error() + ")";
                    CloseHandle(hJob);
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            return hJob;
        }

        private void KillWorker()
        {
            // The process first: closing a pipe can wait for the read that is still running on it.
            if (_hProcess != IntPtr.Zero)
            {
                try
                {
                    if (WaitForSingleObject(_hProcess, 0) != WAIT_OBJECT_0)
                    {
                        TerminateProcess(_hProcess, 1);
                        // Wait for exit so the job's ActiveProcessLimit=1 slot is free before a respawn
                        WaitForSingleObject(_hProcess, 3000);
                    }
                }
                catch { }
                CloseHandle(_hProcess);
            }
            try { _stdin?.Dispose(); } catch { }
            try { _stdout?.Dispose(); } catch { }
            _stdin = null;
            _stdout = null;
            _hProcess = IntPtr.Zero;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                KillWorker();
                if (_hJob != IntPtr.Zero)
                {
                    CloseHandle(_hJob);
                    _hJob = IntPtr.Zero;
                }
            }
        }
    }
}
