using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace LocalFiles.Mcp
{
    /// <summary>Pipeline guide v3 §4.2: reads the facts of one file (or one unit per sheet). Never changes the file.</summary>
    public interface IPipelineAdapter
    {
        bool CanHandle(string extUpper);
        List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, CancellationToken ct);
    }

    internal static class PipelineAdapters
    {
        // Specific adapters first; the generic one takes every other file type (videos, archives, CAD binaries …).
        public static readonly IPipelineAdapter[] All =
        {
            new ImagePipelineAdapter(),
            new ExcelPipelineAdapter(),
            new OfficeDocPipelineAdapter(),
            new DxfPipelineAdapter(),
            new TextCodePipelineAdapter(),
            new GenericPipelineAdapter(),
        };

        public static IPipelineAdapter For(string extUpper) => All.First(a => a.CanHandle(extUpper));

        public static PipelineUnit BaseUnit(FileInfo fi) => new PipelineUnit
        {
            Path = fi.FullName,
            Name = fi.Name,
            Ext = fi.Extension.TrimStart('.').ToUpperInvariant(),
            SizeBytes = fi.Length,
            ModifiedUtcMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
        };
    }

    /// <summary>Any file type: name, size and dates only (enough for dedup, metadata stages, batches and reports).</summary>
    public sealed class GenericPipelineAdapter : IPipelineAdapter
    {
        public bool CanHandle(string extUpper) => true;
        public List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, CancellationToken ct) =>
            new List<PipelineUnit> { PipelineAdapters.BaseUnit(fi) };
    }

    /// <summary>
    /// Image size, EXIF orientation and date taken from the headers (no GDI+, no full decode; only the needed parts
    /// of the file are read). JPEG (SOFn + APP1 EXIF), PNG, GIF, BMP, WebP, TIFF, HEIC.
    /// </summary>
    public sealed class ImagePipelineAdapter : IPipelineAdapter
    {
        private static readonly HashSet<string> Exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "JPG", "JPEG", "PNG", "GIF", "BMP", "WEBP", "TIF", "TIFF", "HEIC" };

        public bool CanHandle(string extUpper) => Exts.Contains(extUpper);

        /// <summary>True when the run does not look into pictures (names only, or only the text decides).</summary>
        internal static bool SkipsImages(PipelineSpec spec) => spec != null && (spec.MetadataOnly
            || ((spec.Stages?.Any(s => s.HasContentPredicate) ?? false) && !(spec.Stages?.Any(s => s.HasImagePredicate) ?? false)));

        public List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, CancellationToken ct)
        {
            var u = PipelineAdapters.BaseUnit(fi);
            if (SkipsImages(spec)) return new List<PipelineUnit> { u };
            try
            {
                using (var fs = new FileStream(Win32Native.ToLongPath(fi.FullName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    ReadDimensions(fs, u);
            }
            catch (Exception ex) { u.Error = ex.GetType().Name; }
            return new List<PipelineUnit> { u };
        }

        /// <summary>Up to <paramref name="len"/> bytes at a position (fewer at the end of the file).</summary>
        private static byte[] At(Stream s, long pos, int len)
        {
            if (pos < 0 || pos >= s.Length || len <= 0) return new byte[0];
            var buf = new byte[(int)Math.Min(len, s.Length - pos)];
            s.Position = pos;
            int read = 0;
            while (read < buf.Length) { int n = s.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
            if (read < buf.Length) Array.Resize(ref buf, read);
            return buf;
        }

        internal static void ReadDimensions(Stream s, PipelineUnit u)
        {
            byte[] b = At(s, 0, 64);
            int Be16(int o) => (b[o] << 8) | b[o + 1];
            int Be32(int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
            int Le16(int o) => b[o] | (b[o + 1] << 8);
            int Le32(int o) => b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);
            if (b.Length >= 24 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G') { u.Width = Be32(16); u.Height = Be32(20); return; }
            if (b.Length >= 10 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F') { u.Width = Le16(6); u.Height = Le16(8); return; }
            if (b.Length >= 26 && b[0] == 'B' && b[1] == 'M') { u.Width = Le32(18); u.Height = Math.Abs(Le32(22)); return; }
            if (b.Length >= 30 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P')
            {
                string chunk = Encoding.ASCII.GetString(b, 12, 4);
                if (chunk == "VP8 " && b.Length >= 30) { u.Width = Le16(26) & 0x3FFF; u.Height = Le16(28) & 0x3FFF; }
                else if (chunk == "VP8L" && b.Length >= 25) { int v = Le32(21); u.Width = (v & 0x3FFF) + 1; u.Height = ((v >> 14) & 0x3FFF) + 1; }
                else if (chunk == "VP8X" && b.Length >= 30) { u.Width = (b[24] | (b[25] << 8) | (b[26] << 16)) + 1; u.Height = (b[27] | (b[28] << 8) | (b[29] << 16)) + 1; }
                return;
            }
            // Also the raw files of cameras; those of Olympus and Panasonic have a mark of their own instead of 42.
            if (b.Length >= 8 && ((b[0] == 'I' && b[1] == 'I' && ((b[3] == 0 && (b[2] == 42 || b[2] == 0x55)) || (b[2] == 'R' && (b[3] == 'O' || b[3] == 'S'))))
                || (b[0] == 'M' && b[1] == 'M' && b[2] == 0 && b[3] == 42))) { ReadTiff(s, b, u); return; }
            if (b.Length >= 12 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p') { ReadHeic(s, u); return; }
            if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return;   // JPEG only from here on
            int orientation = 1;
            // Segment by segment: colour profiles and embedded previews can put the size hundreds of KB into the file.
            long i = 2;
            for (int seg = 0; seg < 5000; seg++)
            {
                b = At(s, i, 9);
                if (b.Length < 4) break;
                if (b[0] != 0xFF) { i++; continue; }
                int marker = b[1];
                if (marker == 0xFF) { i++; continue; }   // fill byte
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; }
                if (marker == 0xDA || marker == 0xD9) break;   // picture data: no size came before it
                int len = Be16(2);
                if (len < 2) break;
                if (marker == 0xE1 && !u.HasExif && len > 8)
                {
                    byte[] app1 = At(s, i + 4, len - 2);
                    if (app1.Length > 6 && Encoding.ASCII.GetString(app1, 0, 4) == "Exif")
                    {
                        u.HasExif = true;
                        ReadExif(app1, 6, app1.Length, ref orientation, u);
                    }
                }
                bool sof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (sof && b.Length >= 9) { u.Height = Be16(5); u.Width = Be16(7); break; }
                i += 2 + len;
            }
            if (orientation >= 5 && orientation <= 8) { int t = u.Width; u.Width = u.Height; u.Height = t; }   // stored rotated 90°/270°
        }

        /// <summary>TIFF: width and height of the first picture (its directory is often behind the picture data).</summary>
        private static void ReadTiff(Stream s, byte[] head, PipelineUnit u)
        {
            bool le = head[0] == 'I';
            uint U16(byte[] x, int o) => (uint)(le ? x[o] | (x[o + 1] << 8) : (x[o] << 8) | x[o + 1]);
            uint U32(byte[] x, int o) => le ? U16(x, o) | (U16(x, o + 2) << 16) : (U16(x, o) << 16) | U16(x, o + 2);
            long ifd = U32(head, 4);
            byte[] n = At(s, ifd, 2);
            if (n.Length < 2) return;
            byte[] e = At(s, ifd + 2, (int)Math.Min(U16(n, 0), 1000u) * 12);
            uint w = 0, h = 0, orientation = 1, exif = 0;
            for (int o = 0; o + 12 <= e.Length; o += 12)
            {
                uint tag = U16(e, o), type = U16(e, o + 2);
                uint v = type == 3 ? U16(e, o + 8) : U32(e, o + 8);
                if (tag == 256) w = v;
                else if (tag == 257) h = v;
                else if (tag == 0x0112) orientation = v;
                else if (tag == 0x8769) { u.HasExif = true; exif = v; }
            }
            if (exif > 0)
            {
                n = At(s, exif, 2);
                e = n.Length < 2 ? n : At(s, (long)exif + 2, (int)Math.Min(U16(n, 0), 1000u) * 12);
                for (int o = 0; o + 12 <= e.Length; o += 12)
                    if (U16(e, o) == 0x9003) u.DateTaken = Encoding.ASCII.GetString(At(s, U32(e, o + 8), 19));   // yyyy:MM:dd HH:mm:ss
            }
            if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue) return;
            bool turned = orientation >= 5 && orientation <= 8;
            u.Width = (int)(turned ? h : w);
            u.Height = (int)(turned ? w : h);
        }

        /// <summary>HEIC / HEIF: the largest "ispe" (the picture; the others are its tiles and the thumbnail) and its "irot".</summary>
        private static void ReadHeic(Stream s, PipelineUnit u)
        {
            long pos = 0;
            for (int k = 0; k < 100; k++)
            {
                byte[] h = At(s, pos, 16);
                if (h.Length < 8) return;
                uint U32(byte[] x, int o) => ((uint)x[o] << 24) | ((uint)x[o + 1] << 16) | ((uint)x[o + 2] << 8) | x[o + 3];
                long size = U32(h, 0);
                int header = 8;
                if (size == 1 && h.Length >= 16) { size = ((long)U32(h, 8) << 32) | U32(h, 12); header = 16; }
                else if (size == 0) size = s.Length - pos;
                if (size < header) return;
                if (Encoding.ASCII.GetString(h, 4, 4) != "meta") { pos += size; continue; }

                byte[] m = At(s, pos + header + 4, (int)Math.Min(size - header - 4, 4 * 1024 * 1024));
                long w = 0, hh = 0;
                bool turned = false;
                void Walk(int from, int end, int depth)
                {
                    while (from + 8 <= end)
                    {
                        long len = U32(m, from);
                        string type = Encoding.ASCII.GetString(m, from + 4, 4);
                        if (len == 0) len = end - from;
                        if (len < 8 || from + len > end) return;
                        int body = from + 8;
                        if ((type == "iprp" || type == "ipco") && depth < 3) Walk(body, (int)(from + len), depth + 1);
                        else if (type == "ispe" && len >= 20)
                        {
                            long iw = U32(m, body + 4), ih = U32(m, body + 8);
                            if (iw * ih > w * hh && iw <= 1_000_000 && ih <= 1_000_000) { w = iw; hh = ih; }
                        }
                        else if (type == "irot" && len >= 9) turned |= (m[body] & 1) == 1;
                        else if (type == "iinf") u.HasExif = Encoding.ASCII.GetString(m, body, (int)len - 8).Contains("Exif");
                        from += (int)len;
                    }
                }
                Walk(0, m.Length, 0);
                u.Width = (int)(turned ? hh : w);
                u.Height = (int)(turned ? w : hh);
                if (u.HasExif) ReadHeicExif(s, u);
                return;
            }
        }

        /// <summary>The date of a HEIC photo: its EXIF block is one of the items somewhere in the file, "Exif\0\0" and then a TIFF header.</summary>
        private static void ReadHeicExif(Stream s, PipelineUnit u)
        {
            // Piece by piece: six photos are read at once, and the block is mostly near the start.
            const int Piece = 512 * 1024;
            for (long from = 0; from < Math.Min(s.Length, 32L * 1024 * 1024); from += Piece)
            {
                byte[] b = At(s, from, Piece + 16);
                for (int i = 0; i < Piece && i + 14 < b.Length; i++)
                {
                    if (b[i] != 'E' || b[i + 1] != 'x' || b[i + 2] != 'i' || b[i + 3] != 'f' || b[i + 4] != 0 || b[i + 5] != 0) continue;
                    if (!(b[i + 6] == 'I' && b[i + 7] == 'I' && b[i + 8] == 42) && !(b[i + 6] == 'M' && b[i + 7] == 'M' && b[i + 9] == 42)) continue;
                    int orientation = 1;
                    byte[] exif = At(s, from + i + 6, 256 * 1024);
                    ReadExif(exif, 0, exif.Length, ref orientation, u);
                    return;
                }
            }
        }

        private static void ReadExif(byte[] b, int tiff, int end, ref int orientation, PipelineUnit u)
        {
            if (tiff + 8 > end) return;
            bool le = b[tiff] == 'I';
            int U16(int o) => o + 2 <= end ? (le ? b[o] | (b[o + 1] << 8) : (b[o] << 8) | b[o + 1]) : 0;
            int U32(int o) => o + 4 <= end ? (le ? b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24) : (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]) : 0;
            void ReadIfd(int ifd, int depth, ref int orient)
            {
                if (depth > 2 || ifd <= 0 || ifd > end - tiff - 2) return;   // written this way, a made-up position cannot overflow
                int p = tiff + ifd, count = U16(p);
                for (int k = 0; k < count && k < 200; k++)
                {
                    int e = p + 2 + k * 12;
                    if (e + 12 > end) return;
                    int tag = U16(e);
                    if (tag == 0x0112) orient = U16(e + 8);
                    else if (tag == 0x8769) ReadIfd(U32(e + 8), depth + 1, ref orient);   // EXIF sub-IFD
                    else if (tag == 0x9003)
                    {
                        int off = U32(e + 8);
                        if (off >= 0 && off <= end - tiff - 19) u.DateTaken = Encoding.ASCII.GetString(b, tiff + off, 19);   // yyyy:MM:dd HH:mm:ss
                    }
                }
            }
            ReadIfd(U32(tiff + 4), 0, ref orientation);
        }
    }

    /// <summary>
    /// Excel: sheet names, whether formulas exist, and cell text (local only, capped). .xlsx/.xlsm via OpenXml,
    /// .xls via ExcelDataReader. In unit "sheet" mode, one unit per worksheet.
    /// </summary>
    public sealed class ExcelPipelineAdapter : IPipelineAdapter
    {
        private const int MaxChars = 500_000;
        private const long MaxFileBytes = 100L * 1024 * 1024;

        public bool CanHandle(string extUpper) => extUpper == "XLSX" || extUpper == "XLSM" || extUpper == "XLS";

        public List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, CancellationToken ct)
        {
            var file = PipelineAdapters.BaseUnit(fi);
            var sheets = new List<(string Name, bool Formulas, string Text)>();
            try
            {
                if (fi.Length > MaxFileBytes) { file.Error = "too_large"; return new List<PipelineUnit> { file }; }
                // Password-protected .xlsx/.xlsm files are OLE compound containers rather than ZIP archives.
                if ((file.Ext == "XLSX" || file.Ext == "XLSM") && ExtractWorker.IsOleContainer(fi.FullName))
                {
                    file.Error = "encrypted";
                    return new List<PipelineUnit> { file };
                }
                using (var fs = new FileStream(Win32Native.ToLongPath(fi.FullName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (file.Ext == "XLS") ReadXls(fs, sheets, ct);
                    else ReadXlsx(fs, sheets, string.Equals(spec?.Unit, "sheet", StringComparison.OrdinalIgnoreCase), ct);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex.GetType().Name.IndexOf("Password", StringComparison.OrdinalIgnoreCase) >= 0
                || (ex.Message ?? "").IndexOf("encrypt", StringComparison.OrdinalIgnoreCase) >= 0
                || (ex.Message ?? "").IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                file.Error = "encrypted";
            }
            catch (Exception ex) { file.Error = ex.GetType().Name; }

            file.SheetNames = sheets.Select(s => s.Name).ToList();
            file.HasFormulas = sheets.Any(s => s.Formulas);
            if (!string.Equals(spec?.Unit, "sheet", StringComparison.OrdinalIgnoreCase) || sheets.Count == 0)
            {
                file.Text = Cap(string.Join("\n", sheets.Select(s => s.Name + "\n" + s.Text)));
                file.HasText = !string.IsNullOrWhiteSpace(file.Text);
                return new List<PipelineUnit> { file };
            }
            var units = new List<PipelineUnit>();
            for (int i = 0; i < sheets.Count; i++)
            {
                var u = PipelineAdapters.BaseUnit(fi);
                u.UnitIndex = i + 1;
                u.UnitLabel = "Sheet: " + sheets[i].Name;
                u.SheetNames = new List<string> { sheets[i].Name };
                u.HasFormulas = sheets[i].Formulas;
                u.Text = Cap(sheets[i].Text);
                u.HasText = !string.IsNullOrWhiteSpace(u.Text);
                units.Add(u);
            }
            return units;
        }

        private static string Cap(string s) => s == null ? null : (s.Length > MaxChars ? s.Substring(0, MaxChars) : s);

        private const long MaxSharedChars = 40_000_000, MaxWorkbookChars = 5_000_000;

        // Read piece by piece: a workbook of 100 MB takes several GB as an object tree, and four are read at once.
        private static void ReadXlsx(Stream fs, List<(string, bool, string)> sheets, bool perSheet, CancellationToken ct)
        {
            using (var doc = SpreadsheetDocument.Open(fs, false))
            {
                var wb = doc.WorkbookPart;
                if (wb?.Workbook?.Sheets == null) return;
                var shared = new List<string>();
                if (wb.SharedStringTablePart != null)
                    using (var reader = OpenXmlReader.Create(wb.SharedStringTablePart))
                    {
                        long chars = 0;
                        while (reader.Read())
                        {
                            if (reader.ElementType != typeof(SharedStringItem) || !reader.IsStartElement) continue;
                            if ((shared.Count & 4095) == 0) ct.ThrowIfCancellationRequested();
                            string text = chars < MaxSharedChars ? reader.LoadCurrentElement().InnerText : "";
                            chars += text.Length;
                            shared.Add(text);
                        }
                    }
                long budget = MaxChars, all = MaxWorkbookChars;
                foreach (Sheet s in wb.Workbook.Sheets.Elements<Sheet>())
                {
                    if (perSheet) budget = Math.Min(MaxChars, all);   // every sheet is an item of its own: a long first one leaves room for the others
                    ct.ThrowIfCancellationRequested();
                    var sb = new StringBuilder();
                    bool formulas = false;
                    if (s.Id?.Value != null && wb.GetPartById(s.Id.Value) is WorksheetPart wp)
                    {
                        int cells = 0;
                        using (var reader = OpenXmlReader.Create(wp))
                        while (reader.Read())
                        {
                            if (reader.ElementType != typeof(Cell) || !reader.IsStartElement) continue;
                            if ((++cells & 4095) == 0) ct.ThrowIfCancellationRequested();
                            var c = (Cell)reader.LoadCurrentElement();
                            if (c.CellFormula != null) formulas = true;
                            if (budget <= 0) { if (formulas) break; continue; }
                            string v = c.CellValue?.Text ?? c.InlineString?.InnerText;
                            if (v == null) continue;
                            if (c.DataType?.Value == CellValues.SharedString && int.TryParse(v, out int idx) && idx >= 0 && idx < shared.Count) v = shared[idx];
                            sb.Append(v).Append('\n');   // one cell per line: phrases never merge across cells
                            budget -= v.Length + 1;
                            all -= v.Length + 1;
                        }
                    }
                    sheets.Add((s.Name?.Value ?? "", formulas, sb.ToString()));
                }
            }
        }

        private static void ReadXls(Stream fs, List<(string, bool, string)> sheets, CancellationToken ct)
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
            using (var reader = ExcelDataReader.ExcelReaderFactory.CreateReader(fs))
            {
                int budget = MaxChars;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var sb = new StringBuilder();
                    while (reader.Read() && budget > 0)
                        for (int c = 0; c < reader.FieldCount; c++)
                        {
                            object v = reader.GetValue(c);
                            if (v == null) continue;
                            string s = v.ToString();
                            sb.Append(s).Append('\n');
                            budget -= s.Length + 1;
                        }
                    sheets.Add((reader.Name ?? "", false, sb.ToString()));   // formulas are not visible through ExcelDataReader
                } while (reader.NextResult());
            }
        }
    }

    // ---- Phase 2.1: Word (.docx), PowerPoint (.pptx), OpenDocument (.odt / .ods) with streaming zip/XML bomb caps

    internal sealed class XmlSizeCapExceededException : IOException
    {
        public XmlSizeCapExceededException() : base("XML entry exceeded uncompressed size limit.") { }
    }

    /// <summary>Enforces a hard byte cap while decompressing a ZIP entry (defeats forged entry.Length zip bombs).</summary>
    internal sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _totalRead;

        public BoundedReadStream(Stream inner, long maxBytes) { _inner = inner; _maxBytes = maxBytes; }
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _totalRead; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0)
            {
                _totalRead += n;
                if (_totalRead > _maxBytes) throw new XmlSizeCapExceededException();
            }
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Phase 2.1: streaming ZipArchive + XmlReader adapter for .docx (tables + text), .pptx (slides + text),
    /// .odt (tables + text), and .ods (sheet names + formulas + cell text, incl. unit="sheet").
    /// Enforces both entry.Length and streaming decompressed byte caps so zip/XML bombs are refused cleanly.
    /// </summary>
    public sealed class OfficeDocPipelineAdapter : IPipelineAdapter
    {
        public const long MaxFileBytes = 100L * 1024 * 1024;
        public const long MaxXmlEntryBytes = 32L * 1024 * 1024;
        private const int MaxChars = 500_000;
        private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        private const string DrawingNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
        private const string OdfTableNs = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
        private const string OdfTextNs = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
        private static readonly Regex SlideRx = new Regex(@"^ppt/slides/slide(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HeaderFooterRx = new Regex(@"^word/(header|footer)\d*\.xml$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public bool CanHandle(string extUpper) => extUpper == "DOCX" || extUpper == "PPTX" || extUpper == "ODT" || extUpper == "ODS";

        public List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, CancellationToken ct)
        {
            var file = PipelineAdapters.BaseUnit(fi);
            try
            {
                if (fi.Length > MaxFileBytes) { file.Error = "too_large"; return new List<PipelineUnit> { file }; }
                if ((file.Ext == "DOCX" || file.Ext == "PPTX") && ExtractWorker.IsOleContainer(fi.FullName))
                {
                    file.Error = "encrypted";
                    return new List<PipelineUnit> { file };
                }

                using (var fs = new FileStream(Win32Native.ToLongPath(fi.FullName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
                {
                    switch (file.Ext)
                    {
                        case "DOCX":
                            ReadDocx(zip, file, ct);
                            return new List<PipelineUnit> { file };
                        case "PPTX":
                            ReadPptx(zip, file, ct);
                            return new List<PipelineUnit> { file };
                        case "ODT":
                            if (IsOdfEncrypted(zip)) { file.Error = "encrypted"; return new List<PipelineUnit> { file }; }
                            ReadOdt(zip, file, ct);
                            return new List<PipelineUnit> { file };
                        case "ODS":
                            if (IsOdfEncrypted(zip)) { file.Error = "encrypted"; return new List<PipelineUnit> { file }; }
                            return ReadOds(zip, fi, file, spec, ct);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (XmlSizeCapExceededException) { file.Error = "xml_too_large"; }
            catch (XmlException ex) when ((ex.Message ?? "").IndexOf("MaxCharactersInDocument", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                file.Error = "xml_too_large";
            }
            catch (Exception ex) { file.Error = ex.GetType().Name; }
            return new List<PipelineUnit> { file };
        }

        private static XmlReaderSettings SafeXmlSettings() => new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersInDocument = MaxXmlEntryBytes,
        };

        private static XmlReader OpenBoundedXml(ZipArchiveEntry entry)
        {
            if (entry.Length > MaxXmlEntryBytes) throw new XmlSizeCapExceededException();
            var bounded = new BoundedReadStream(entry.Open(), MaxXmlEntryBytes);
            try { return XmlReader.Create(bounded, SafeXmlSettings()); }
            catch { bounded.Dispose(); throw; }
        }

        private static bool IsOdfEncrypted(ZipArchive zip)
        {
            var manifest = zip.GetEntry("META-INF/manifest.xml");
            if (manifest == null || manifest.Length > 2 * 1024 * 1024) return false;
            try
            {
                using (var bounded = new BoundedReadStream(manifest.Open(), 2 * 1024 * 1024))
                using (var sr = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    string txt = sr.ReadToEnd();
                    return txt.IndexOf("encryption-data", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        private static void ReadDocx(ZipArchive zip, PipelineUnit file, CancellationToken ct)
        {
            var doc = zip.GetEntry("word/document.xml");
            if (doc == null) { file.Error = "corrupt"; return; }
            var sb = new StringBuilder(4096);
            int tables = 0;
            ReadWordXml(doc, sb, ref tables, ct);
            foreach (var hf in zip.Entries.Where(e => HeaderFooterRx.IsMatch(e.FullName)).OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
            {
                if (sb.Length >= MaxChars) break;
                int ignoredTables = 0;
                ReadWordXml(hf, sb, ref ignoredTables, ct);
            }
            file.TableCount = tables;
            file.Text = Cap(sb.ToString());
            file.HasText = !string.IsNullOrWhiteSpace(file.Text);
        }

        private static void ReadWordXml(ZipArchiveEntry entry, StringBuilder sb, ref int tables, CancellationToken ct)
        {
            using (var xr = OpenBoundedXml(entry))
            {
                bool inText = false;
                var para = new StringBuilder(256);
                var outer = new Stack<StringBuilder>();
                while (xr.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (xr.NodeType == XmlNodeType.Element && xr.NamespaceURI == WordNs)
                    {
                        switch (xr.LocalName)
                        {
                            case "tbl": tables++; break;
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
                            if (para.Length > 0 && sb.Length < MaxChars)
                            {
                                sb.Append(para).Append('\n');
                            }
                            para = outer.Count > 0 ? outer.Pop() : new StringBuilder(256);
                        }
                    }
                    else if (inText && (xr.NodeType == XmlNodeType.Text || xr.NodeType == XmlNodeType.Whitespace || xr.NodeType == XmlNodeType.SignificantWhitespace))
                    {
                        if (sb.Length + para.Length < MaxChars + 4096) para.Append(xr.Value);
                    }
                }
            }
        }

        private static void ReadPptx(ZipArchive zip, PipelineUnit file, CancellationToken ct)
        {
            var slides = zip.Entries
                .Select(e => new { Entry = e, Match = SlideRx.Match(e.FullName) })
                .Where(x => x.Match.Success)
                .OrderBy(x => int.TryParse(x.Match.Groups[1].Value, out int n) ? n : int.MaxValue)
                .Select(x => x.Entry)
                .ToList();
            file.SlideCount = slides.Count;
            var sb = new StringBuilder(4096);
            foreach (var slide in slides)
            {
                ct.ThrowIfCancellationRequested();
                if (sb.Length >= MaxChars) break;
                using (var xr = OpenBoundedXml(slide))
                {
                    bool inText = false;
                    var para = new StringBuilder(256);
                    while (xr.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (xr.NodeType == XmlNodeType.Element && xr.NamespaceURI == DrawingNs)
                        {
                            if (xr.LocalName == "p" && !xr.IsEmptyElement) para.Clear();
                            else if (xr.LocalName == "t") inText = !xr.IsEmptyElement;
                            else if (xr.LocalName == "br") para.Append(' ');
                        }
                        else if (xr.NodeType == XmlNodeType.EndElement && xr.NamespaceURI == DrawingNs)
                        {
                            if (xr.LocalName == "t") inText = false;
                            else if (xr.LocalName == "p" && para.Length > 0 && sb.Length < MaxChars)
                            {
                                sb.Append(para).Append('\n');
                                para.Clear();
                            }
                        }
                        else if (inText && (xr.NodeType == XmlNodeType.Text || xr.NodeType == XmlNodeType.Whitespace || xr.NodeType == XmlNodeType.SignificantWhitespace))
                        {
                            if (sb.Length + para.Length < MaxChars + 4096) para.Append(xr.Value);
                        }
                    }
                }
            }
            file.Text = Cap(sb.ToString());
            file.HasText = !string.IsNullOrWhiteSpace(file.Text);
        }

        private static void ReadOdt(ZipArchive zip, PipelineUnit file, CancellationToken ct)
        {
            var content = zip.GetEntry("content.xml");
            if (content == null) { file.Error = "corrupt"; return; }
            var sb = new StringBuilder(4096);
            int tables = 0;
            using (var xr = OpenBoundedXml(content))
            {
                int paraDepth = 0;
                var para = new StringBuilder(256);
                while (xr.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (xr.NodeType == XmlNodeType.Element)
                    {
                        if (xr.NamespaceURI == OdfTableNs && xr.LocalName == "table") tables++;
                        else if (xr.NamespaceURI == OdfTextNs)
                        {
                            if ((xr.LocalName == "p" || xr.LocalName == "h") && !xr.IsEmptyElement) paraDepth++;
                            else if (xr.LocalName == "s") para.Append(' ');
                            else if (xr.LocalName == "tab") para.Append(' ');
                            else if (xr.LocalName == "line-break") para.Append('\n');
                        }
                    }
                    else if (xr.NodeType == XmlNodeType.EndElement && xr.NamespaceURI == OdfTextNs && (xr.LocalName == "p" || xr.LocalName == "h"))
                    {
                        if (paraDepth > 0) paraDepth--;
                        if (paraDepth == 0 && para.Length > 0 && sb.Length < MaxChars)
                        {
                            sb.Append(para).Append('\n');
                            para.Clear();
                        }
                    }
                    else if (paraDepth > 0 && (xr.NodeType == XmlNodeType.Text || xr.NodeType == XmlNodeType.SignificantWhitespace))
                    {
                        if (sb.Length + para.Length < MaxChars + 4096) para.Append(xr.Value);
                    }
                }
            }
            file.TableCount = tables;
            file.Text = Cap(sb.ToString());
            file.HasText = !string.IsNullOrWhiteSpace(file.Text);
        }

        private static List<PipelineUnit> ReadOds(ZipArchive zip, FileInfo fi, PipelineUnit file, PipelineSpec spec, CancellationToken ct)
        {
            var content = zip.GetEntry("content.xml");
            if (content == null) { file.Error = "corrupt"; return new List<PipelineUnit> { file }; }
            var sheets = new List<(string Name, bool Formulas, string Text)>();
            int budget = MaxChars;

            using (var xr = OpenBoundedXml(content))
            {
                int tableDepth = 0;
                string curName = null;
                bool curFormulas = false;
                StringBuilder curText = null;
                int paraDepth = 0;
                var para = new StringBuilder(128);

                while (xr.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (xr.NodeType == XmlNodeType.Element)
                    {
                        if (xr.NamespaceURI == OdfTableNs && xr.LocalName == "table")
                        {
                            if (tableDepth == 0)
                            {
                                curName = xr.GetAttribute("name", OdfTableNs) ?? "";
                                curFormulas = false;
                                curText = new StringBuilder(512);
                            }
                            if (!xr.IsEmptyElement) tableDepth++;
                            else if (tableDepth == 0) { sheets.Add((curName, false, "")); curName = null; curText = null; }
                        }
                        else if (tableDepth > 0 && xr.NamespaceURI == OdfTableNs && xr.LocalName == "table-cell")
                        {
                            if (!string.IsNullOrEmpty(xr.GetAttribute("formula", OdfTableNs))) curFormulas = true;
                        }
                        else if (tableDepth > 0 && xr.NamespaceURI == OdfTextNs)
                        {
                            if (xr.LocalName == "p" && !xr.IsEmptyElement) paraDepth++;
                            else if (xr.LocalName == "s" || xr.LocalName == "tab") para.Append(' ');
                        }
                    }
                    else if (xr.NodeType == XmlNodeType.EndElement)
                    {
                        if (xr.NamespaceURI == OdfTextNs && xr.LocalName == "p" && paraDepth > 0)
                        {
                            paraDepth--;
                            if (paraDepth == 0 && para.Length > 0 && curText != null && budget > 0)
                            {
                                curText.Append(para).Append('\n');
                                budget -= para.Length + 1;
                                para.Clear();
                            }
                        }
                        else if (xr.NamespaceURI == OdfTableNs && xr.LocalName == "table" && tableDepth > 0)
                        {
                            tableDepth--;
                            if (tableDepth == 0 && curText != null)
                            {
                                sheets.Add((curName ?? "", curFormulas, curText.ToString()));
                                curName = null; curText = null; curFormulas = false;
                            }
                        }
                    }
                    else if (tableDepth > 0 && paraDepth > 0 && (xr.NodeType == XmlNodeType.Text || xr.NodeType == XmlNodeType.SignificantWhitespace))
                    {
                        if (budget > 0 && para.Length < 4096) para.Append(xr.Value);
                    }
                }
            }

            file.SheetNames = sheets.Select(s => s.Name).ToList();
            file.HasFormulas = sheets.Any(s => s.Formulas);
            if (!string.Equals(spec?.Unit, "sheet", StringComparison.OrdinalIgnoreCase) || sheets.Count == 0)
            {
                file.Text = Cap(string.Join("\n", sheets.Select(s => s.Name + "\n" + s.Text)));
                file.HasText = !string.IsNullOrWhiteSpace(file.Text);
                return new List<PipelineUnit> { file };
            }
            var units = new List<PipelineUnit>();
            for (int i = 0; i < sheets.Count; i++)
            {
                var u = PipelineAdapters.BaseUnit(fi);
                u.UnitIndex = i + 1;
                u.UnitLabel = "Sheet: " + sheets[i].Name;
                u.SheetNames = new List<string> { sheets[i].Name };
                u.HasFormulas = sheets[i].Formulas;
                u.Text = Cap(sheets[i].Text);
                u.HasText = !string.IsNullOrWhiteSpace(u.Text);
                units.Add(u);
            }
            return units;
        }

        private static string Cap(string s) => s == null ? null : (s.Length > MaxChars ? s.Substring(0, MaxChars) : s);
    }

    // ---- Phase 2.2: DXF adapter ($DWGCODEPAGE CP932 / UTF-8, layers, ENTITIES count, TEXT/MTEXT/ATTRIB + \U+XXXX)

    public sealed class DxfPipelineAdapter : IPipelineAdapter
    {
        public const long MaxFileBytes = 50L * 1024 * 1024;
        private const int MaxChars = 500_000;
        private const int MaxLayers = 500;
        private static readonly byte[] BinaryDxfSig = Encoding.ASCII.GetBytes("AutoCAD Binary DXF");
        private static readonly Regex UnicodeEscRx = new Regex(@"\\[Uu]\+([0-9A-Fa-f]{4})", RegexOptions.Compiled);
        private static readonly Regex MtextCtrlRx = new Regex(@"\\[AaCcFfHhLlOoQqTtWw][^;]*;", RegexOptions.Compiled);

        public bool CanHandle(string extUpper) => extUpper == "DXF";

        public List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, CancellationToken ct)
        {
            var u = PipelineAdapters.BaseUnit(fi);
            try
            {
                if (fi.Length > MaxFileBytes) { u.Error = "too_large"; return new List<PipelineUnit> { u }; }
                byte[] bytes;
                using (var fs = new FileStream(Win32Native.ToLongPath(fi.FullName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    bytes = new byte[fs.Length];
                    int read = 0;
                    while (read < bytes.Length) { int n = fs.Read(bytes, read, bytes.Length - read); if (n <= 0) break; read += n; }
                }
                if (StartsWith(bytes, BinaryDxfSig)) { u.Error = "binary_dxf"; return new List<PipelineUnit> { u }; }

                string content = DecodeDxf(bytes);
                ParseDxf(content, u, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { u.Error = ex.GetType().Name; }
            return new List<PipelineUnit> { u };
        }

        private static bool StartsWith(byte[] buf, byte[] prefix)
        {
            if (buf.Length < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; i++) if (buf[i] != prefix[i]) return false;
            return true;
        }

        internal static string DecodeDxf(byte[] bytes)
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
            // Scan the first 64 KB (verbose AutoCAD headers can push $DWGCODEPAGE past 4 KB).
            string head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 65536));
            if (head.IndexOf("ANSI_932", StringComparison.OrdinalIgnoreCase) >= 0
                || head.IndexOf("SHIFT_JIS", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return Encoding.GetEncoding(932).GetString(bytes);
            }
            return ExtractWorker.DecodeTextSmart(bytes, preferCp932OnDxf: true);
        }

        /// <summary>The texts of a decoded DXF file, one per line (also used by the content index).</summary>
        internal static string ReadableText(string content)
        {
            var u = new PipelineUnit();
            ParseDxf(content, u, CancellationToken.None);
            return u.Text ?? "";
        }

        private static void ParseDxf(string content, PipelineUnit u, CancellationToken ct)
        {
            var layers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var text = new StringBuilder(4096);
            int entityCount = 0;
            string section = "";
            bool expectSectionName = false;
            string curEntity = "";

            using (var sr = new StringReader(content))
            {
                string codeLine;
                int pairs = 0;
                while ((codeLine = sr.ReadLine()) != null)
                {
                    string valLine = sr.ReadLine();
                    if (valLine == null) break;
                    if ((++pairs & 4095) == 0) ct.ThrowIfCancellationRequested();
                    if (!int.TryParse(codeLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int code)) continue;
                    string val = valLine.TrimEnd('\r');

                    if (code == 0)
                    {
                        string upper = val.Trim().ToUpperInvariant();
                        if (upper == "SECTION") { expectSectionName = true; curEntity = ""; continue; }
                        if (upper == "ENDSEC") { section = ""; expectSectionName = false; curEntity = ""; continue; }
                        expectSectionName = false;
                        curEntity = upper;
                        if (section == "ENTITIES" && upper != "SEQEND" && upper != "VERTEX") entityCount++;
                        continue;
                    }

                    if (expectSectionName && code == 2)
                    {
                        section = val.Trim().ToUpperInvariant();
                        expectSectionName = false;
                        continue;
                    }

                    if (section == "TABLES" && curEntity == "LAYER" && code == 2)
                    {
                        string ly = DecodeDxfString(val.Trim());
                        if (ly.Length > 0 && layers.Count < MaxLayers) layers.Add(ly);
                    }
                    else if (section == "ENTITIES" || section == "BLOCKS")
                    {
                        if (code == 8)
                        {
                            string ly = DecodeDxfString(val.Trim());
                            if (ly.Length > 0 && layers.Count < MaxLayers) layers.Add(ly);
                        }
                        else if ((code == 1 || code == 3) && text.Length < MaxChars && IsTextEntity(curEntity))
                        {
                            string cleaned = CleanMtext(DecodeDxfString(val));
                            if (!string.IsNullOrWhiteSpace(cleaned))
                                text.Append(cleaned).Append(code == 3 ? "" : "\n");
                        }
                    }
                }
            }

            u.EntityCount = entityCount;
            u.Layers = layers.OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList();
            string s = text.ToString();
            u.Text = s.Length > MaxChars ? s.Substring(0, MaxChars) : s;
            u.HasText = !string.IsNullOrWhiteSpace(u.Text);
        }

        private static bool IsTextEntity(string upper) =>
            upper == "TEXT" || upper == "MTEXT" || upper == "ATTRIB" || upper == "ATTDEF" || upper == "DIMENSION";

        internal static string DecodeDxfString(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOf("\\U+", StringComparison.OrdinalIgnoreCase) < 0) return s;
            return UnicodeEscRx.Replace(s, m =>
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp))
                    return ((char)cp).ToString();
                return m.Value;
            });
        }

        private static string CleanMtext(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\\P", "\n").Replace("\\~", " ");
            s = MtextCtrlRx.Replace(s, "");
            return s.Replace("{", "").Replace("}", "").Replace("\\\\", "\\").Trim();
        }
    }

    // ---- Phase 2.3: Text / code adapter (smart encoding, imports, line count, SecretContentScanner guard)

    public sealed class TextCodePipelineAdapter : IPipelineAdapter
    {
        public const long MaxFileBytes = 5L * 1024 * 1024;
        private const int MaxChars = 500_000;
        private const int MaxImports = 200;

        private static readonly HashSet<string> Exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TXT", "CSV", "TSV", "MD", "MARKDOWN", "LOG", "JSON", "JSONL", "YAML", "YML", "XML", "INI", "CFG", "CONF", "TOML",
            "HTML", "HTM", "CSS", "SCSS", "SQL",
            "PY", "CS", "CPP", "CC", "CXX", "C", "H", "HPP", "HH",
            "JS", "JSX", "TS", "TSX", "JAVA", "GO", "RS", "RB", "PHP",
            "SH", "BASH", "PS1", "BAT", "CMD", "CMAKE", "GRADLE", "PROPS", "TARGETS", "CSPROJ", "VCXPROJ", "SLN", "SLNX",
            "ISS", "SRT", "VTT",
        };

        internal static bool Reads(string extUpper) => Exts.Contains(extUpper);

        private static readonly Regex PyImportRx = new Regex(@"^\s*(?:from\s+([A-Za-z0-9_\.]+)\s+import|import\s+([A-Za-z0-9_\.,\s]+))", RegexOptions.Compiled);
        private static readonly Regex CsUsingRx = new Regex(@"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]*\s*=\s*)?([A-Za-z_][A-Za-z0-9_\.]*)\s*;", RegexOptions.Compiled);
        private static readonly Regex CppIncludeRx = new Regex(@"^\s*#\s*include\s*[<""]([^>"":\r\n]+)[>""]", RegexOptions.Compiled);
        private static readonly Regex JsImportRx = new Regex(@"(?:^\s*import\b.*?\bfrom\s+['""]([^'""]+)['""]|require\s*\(\s*['""]([^'""]+)['""]\s*\))", RegexOptions.Compiled);
        private static readonly Regex JavaImportRx = new Regex(@"^\s*import\s+(?:static\s+)?([A-Za-z_][A-Za-z0-9_\.\*]*)\s*;", RegexOptions.Compiled);
        private static readonly Regex RustUseRx = new Regex(@"^\s*(?:pub\s+)?use\s+([A-Za-z_][A-Za-z0-9_:]*)", RegexOptions.Compiled);
        private static readonly Regex GoImportRx = new Regex(@"^\s*(?:import\s+)?(?:[A-Za-z_\.]+\s+)?""([^""]+)""", RegexOptions.Compiled);

        public bool CanHandle(string extUpper) => Exts.Contains(extUpper);

        public List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, CancellationToken ct)
        {
            var u = PipelineAdapters.BaseUnit(fi);
            try
            {
                // Secret filename check BEFORE opening the file: secrets never enter checkpoints.
                if (LocalContentIndexService.IsSecretFilename(fi.FullName))
                {
                    u.Error = "secret_skipped";
                    return new List<PipelineUnit> { u };
                }
                if (fi.Length > MaxFileBytes) { u.Error = "too_large"; return new List<PipelineUnit> { u }; }

                byte[] bytes;
                using (var fs = new FileStream(Win32Native.ToLongPath(fi.FullName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    bytes = new byte[fs.Length];
                    int read = 0;
                    while (read < bytes.Length) { int n = fs.Read(bytes, read, bytes.Length - read); if (n <= 0) break; read += n; }
                }
                ct.ThrowIfCancellationRequested();

                // Detect UTF-16 BOM / BOM-less BEFORE checking for binary NUL bytes.
                if (!ExtractWorker.IsUtf16(bytes) && Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8192)) >= 0)
                {
                    u.Error = "binary_file";
                    return new List<PipelineUnit> { u };
                }

                string decoded = ExtractWorker.DecodeTextSmart(bytes, preferCp932OnDxf: false);

                // Secret content check BEFORE populating PipelineUnit: zero secret bytes enter checkpoints.
                if (SecretContentScanner.ContainsSecret(decoded))
                {
                    u.Error = "secret_skipped";
                    return new List<PipelineUnit> { u };
                }

                u.LineCount = CountLines(decoded);
                u.Imports = ExtractImports(u.Ext, decoded);
                u.Text = decoded.Length > MaxChars ? decoded.Substring(0, MaxChars) : decoded;
                u.HasText = !string.IsNullOrWhiteSpace(u.Text);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { u.Error = ex.GetType().Name; }
            return new List<PipelineUnit> { u };
        }

        private static int CountLines(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int n = 1;
            for (int i = 0; i < s.Length; i++) if (s[i] == '\n') n++;
            return n;
        }

        internal static List<string> ExtractImports(string extUpper, string text)
        {
            if (string.IsNullOrEmpty(text)) return new List<string>();
            var set = new HashSet<string>(StringComparer.Ordinal);
            using (var sr = new StringReader(text))
            {
                string line;
                int scanned = 0;
                bool inGoBlock = false;
                while ((line = sr.ReadLine()) != null && scanned < 2000 && set.Count < MaxImports)
                {
                    scanned++;
                    switch (extUpper)
                    {
                        case "PY":
                        {
                            var m = PyImportRx.Match(line);
                            if (m.Success)
                            {
                                if (m.Groups[1].Success) set.Add(m.Groups[1].Value.Trim());
                                else if (m.Groups[2].Success)
                                    foreach (string part in m.Groups[2].Value.Split(','))
                                    {
                                        string mod = part.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                                        if (!string.IsNullOrEmpty(mod)) set.Add(mod);
                                    }
                            }
                            break;
                        }
                        case "CS":
                        {
                            var m = CsUsingRx.Match(line);
                            if (m.Success) set.Add(m.Groups[1].Value);
                            break;
                        }
                        case "CPP": case "CC": case "CXX": case "C": case "H": case "HPP": case "HH":
                        {
                            var m = CppIncludeRx.Match(line);
                            if (m.Success) set.Add(m.Groups[1].Value.Trim());
                            break;
                        }
                        case "JS": case "JSX": case "TS": case "TSX":
                        {
                            var m = JsImportRx.Match(line);
                            if (m.Success) set.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                            break;
                        }
                        case "JAVA":
                        {
                            var m = JavaImportRx.Match(line);
                            if (m.Success) set.Add(m.Groups[1].Value);
                            break;
                        }
                        case "RS":
                        {
                            var m = RustUseRx.Match(line);
                            if (m.Success) set.Add(m.Groups[1].Value);
                            break;
                        }
                        case "GO":
                        {
                            string tr = line.Trim();
                            if (tr.StartsWith("import (", StringComparison.Ordinal)) { inGoBlock = true; break; }
                            if (inGoBlock && tr == ")") { inGoBlock = false; break; }
                            if (inGoBlock || tr.StartsWith("import ", StringComparison.Ordinal))
                            {
                                var m = GoImportRx.Match(line);
                                if (m.Success) set.Add(m.Groups[1].Value);
                            }
                            break;
                        }
                    }
                }
            }
            return set.OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
    }

    // ---- Phase 2.4: PdfPig page adapter routed through the sandboxed ExtractWorker (Job Object + Low Integrity)

    public sealed class PdfPigPipelineAdapter : IPipelineAdapter
    {
        private const int MaxFileModeChars = 500_000;
        private readonly SandboxedExtractClient _extractor;
        public int TimeoutMs { get; set; }

        public PdfPigPipelineAdapter(SandboxedExtractClient extractor, int timeoutMs = 30_000)
        {
            _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
            TimeoutMs = Math.Max(50, timeoutMs);
        }

        public bool CanHandle(string extUpper) => extUpper == "PDF";

        public List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, CancellationToken ct) =>
            Extract(fi, spec, TimeoutMs, ct);

        public List<PipelineUnit> Extract(FileInfo fi, PipelineSpec spec, int maxTimeoutMs, CancellationToken ct)
        {
            var file = PipelineAdapters.BaseUnit(fi);
            if (spec != null && spec.MetadataOnly)
                return new List<PipelineUnit> { file };

            ct.ThrowIfCancellationRequested();
            bool needsPdfGeometry = string.Equals(spec?.Unit, "page", StringComparison.OrdinalIgnoreCase)
                || (spec?.Stages?.Any(s => s.HasPdfPredicate) ?? false);
            int baseTimeout = needsPdfGeometry ? TimeoutMs : Math.Min(TimeoutMs, 5_000);
            int effectiveTimeout = Math.Max(50, Math.Min(baseTimeout, maxTimeoutMs > 0 ? maxTimeoutMs : baseTimeout));

            if (!needsPdfGeometry)
            {
                // Fast text-only extraction: skips vector-primitive / image / bounding-box geometry inspection.
                var fastResp = _extractor.Extract(new ExtractRequest
                {
                    Path = fi.FullName,
                    Ext = "PDF",
                    Mode = "text",
                    MaxPages = 150,
                    MaxChars = MaxFileModeChars,
                }, effectiveTimeout, out bool fastTimedOut, ct);

                if (fastTimedOut || string.Equals(fastResp?.Status, "timeout", StringComparison.OrdinalIgnoreCase))
                {
                    file.Error = "timeout";
                    return new List<PipelineUnit> { file };
                }
                if (string.Equals(fastResp?.Status, "no_text_layer", StringComparison.OrdinalIgnoreCase))
                {
                    file.PageCount = fastResp.PagesRead;
                    file.HasText = false;
                    file.Text = "";
                    return new List<PipelineUnit> { file };
                }
                if (fastResp == null || !string.Equals(fastResp.Status, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    file.Error = string.IsNullOrWhiteSpace(fastResp?.Status) ? "corrupt" : fastResp.Status;
                    return new List<PipelineUnit> { file };
                }
                file.PageCount = fastResp.PagesRead;
                file.Text = fastResp.Text ?? "";
                file.HasText = !string.IsNullOrWhiteSpace(file.Text);
                return new List<PipelineUnit> { file };
            }

            var resp = _extractor.Extract(new ExtractRequest
            {
                Path = fi.FullName,
                Ext = "PDF",
                Mode = "pdf_inspect",
                MaxPages = 500,
                MaxChars = 2_000_000,
            }, effectiveTimeout, out bool timedOut, ct);

            if (timedOut || string.Equals(resp?.Status, "timeout", StringComparison.OrdinalIgnoreCase))
            {
                file.Error = "timeout";
                return new List<PipelineUnit> { file };
            }
            if (resp == null || !string.Equals(resp.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                file.Error = string.IsNullOrWhiteSpace(resp?.Status) ? "corrupt" : resp.Status;
                return new List<PipelineUnit> { file };
            }

            var pages = resp.Pages ?? new List<PdfPageInspectInfo>();
            file.PageCount = pages.Count;
            if (pages.Count == 0)
            {
                file.HasText = false;
                return new List<PipelineUnit> { file };
            }

            if (string.Equals(spec?.Unit, "page", StringComparison.OrdinalIgnoreCase))
            {
                var units = new List<PipelineUnit>(pages.Count);
                foreach (var pg in pages)
                {
                    var u = PipelineAdapters.BaseUnit(fi);
                    u.UnitIndex = pg.Page;
                    u.UnitLabel = "p." + pg.Page;
                    u.PageCount = pages.Count;
                    u.WidthPt = pg.WidthPt;
                    u.HeightPt = pg.HeightPt;
                    u.VectorPrimitives = pg.VectorPrimitives;
                    u.ImageCount = pg.ImageCount;
                    u.HasText = pg.HasText;
                    u.Text = pg.Text;
                    units.Add(u);
                }
                return units;
            }

            // unit == "file": aggregate page facts and join page text (capped at 500k chars)
            var widest = pages.OrderByDescending(p => p.WidthPt).First();
            file.WidthPt = widest.WidthPt;
            file.HeightPt = widest.HeightPt;
            file.VectorPrimitives = pages.Max(p => p.VectorPrimitives);
            file.ImageCount = pages.Sum(p => p.ImageCount);
            file.HasText = pages.Any(p => p.HasText);
            var sb = new StringBuilder();
            foreach (var pg in pages)
            {
                if (string.IsNullOrEmpty(pg.Text)) continue;
                if (sb.Length >= MaxFileModeChars) break;
                if (sb.Length > 0) sb.Append('\n');
                int rem = MaxFileModeChars - sb.Length;
                sb.Append(pg.Text.Length > rem ? pg.Text.Substring(0, rem) : pg.Text);
            }
            file.Text = sb.ToString();
            return new List<PipelineUnit> { file };
        }
    }
}
