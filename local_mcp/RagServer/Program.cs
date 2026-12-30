using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace RagServer
{
    internal static class Program
    {
        private const int STD_INPUT_HANDLE = -10;
        private const int STD_OUTPUT_HANDLE = -11;
        private const uint FILE_TYPE_PIPE = 0x0003;
        private const int ERROR_IO_PENDING = 997;
        private const int ERROR_BROKEN_PIPE = 109;
        private const int ERROR_HANDLE_EOF = 38;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetFileType(IntPtr hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr hFile, IntPtr lpBuffer, int nNumberOfBytesToRead, out int lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr hFile, IntPtr lpBuffer, int nNumberOfBytesToWrite, out int lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(IntPtr hFile, IntPtr lpOverlapped, out int lpNumberOfBytesTransferred, bool bWait);

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public static int Main(string[] args)
        {
            Console.InputEncoding = Utf8NoBom;
            Console.OutputEncoding = Utf8NoBom;
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            if (args.Length == 0 || args[0] == "--serve")
                return RunServer(args);

            string cmd = args[0].ToLowerInvariant();
            if (cmd == "--parity-test" && args.Length >= 3)
                return RunParityTest(args[1], args[2]);

            IntPtr hOut = GetStdHandle(STD_OUTPUT_HANDLE);
            bool outIsPipe = GetFileType(hOut) == FILE_TYPE_PIPE;
            Console.SetOut(Console.Error);

            using (var writeEvt = new ManualResetEvent(false))
            {
                try
                {
                    var store = new RagStore();
                    object result;
                    if (cmd == "extract")
                    {
                        string url = GetArg(args, "--url");
                        string file = GetArg(args, "--file");
                        if (!string.IsNullOrWhiteSpace(url)) result = RagExtract.ExtractUrl(url, store, RagRepeats.Load(GetArg(args, "--repeats")));
                        else if (!string.IsNullOrWhiteSpace(file)) result = RagExtract.ExtractFile(file);
                        else throw new ArgumentException("extract requires --url or --file");
                    }
                    else if (cmd == "repeats")
                    {
                        string url = GetArg(args, "--url") ?? throw new ArgumentException("repeats requires --url");
                        string outPath = GetArg(args, "--out") ?? throw new ArgumentException("repeats requires --out");
                        // Pages to compare with: the ones of this import, and what the section already has from the site.
                        var known = new List<string>();
                        if (GetArg(args, "--urls") is string list && File.Exists(list)) known.AddRange(File.ReadAllLines(list));
                        known.AddRange(RagRepeats.Sources(store, GetArg(args, "--section")));
                        result = RagRepeats.Learn(url, known, outPath);
                    }
                    else if (cmd == "links")
                    {
                        string url = GetArg(args, "--url") ?? throw new ArgumentException("links requires --url");
                        int depth = int.TryParse(GetArg(args, "--depth"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) ? d : 1;
                        int max = int.TryParse(GetArg(args, "--max"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) ? m : 500;
                        result = RagExtract.SiteLinks(url, depth, max);
                    }
                    else if (cmd == "check")
                    {
                        string sid = GetArg(args, "--section") ?? throw new ArgumentException("check requires --section");
                        string docId = GetArg(args, "--doc");
                        result = RagExtract.CheckUpdates(store, sid, docId);
                    }
                    else if (cmd == "backup") result = RagBackup.Create(store, GetArg(args, "--out"));
                    else if (cmd == "backup-info") result = RagBackup.Info(store, GetArg(args, "--in"));
                    else if (cmd == "restore")
                        result = RagBackup.Restore(store, GetArg(args, "--in"), (GetArg(args, "--sections") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
                    else
                    {
                        throw new ArgumentException($"Unknown command '{args[0]}'. Expected --serve, extract, repeats, links, check, backup, backup-info, or restore.");
                    }
                    WriteLineStdOut(hOut, JsonSerializer.Serialize(result, RagStore.CompactJson), writeEvt, outIsPipe);
                    return 0;
                }
                catch (Exception ex)
                {
                    WriteLineStdOut(hOut, JsonSerializer.Serialize(new { ok = false, error = ex is RagDataException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}" }, RagStore.CompactJson), writeEvt, outIsPipe);
                    return 0;
                }
            }
        }

        private static string GetArg(string[] args, string flag)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            return null;
        }

        private static string FindModelsDir(string[] args)
        {
            var candidates = new List<string>
            {
                GetArg(args, "--models"),
                Environment.GetEnvironmentVariable("PRAG_MODELS_DIR"),
                Path.Combine(Directory.GetCurrentDirectory(), "models"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..", "backend", "models"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Skippy", "Skippy", "models"),
            };
            foreach (string c in candidates)
            {
                if (string.IsNullOrWhiteSpace(c)) continue;
                try
                {
                    string full = Path.GetFullPath(c);
                    if (File.Exists(Path.Combine(full, "multilingual-e5-small", "model.onnx"))
                        && File.Exists(Path.Combine(full, "japanese-reranker-xsmall-v2", "model.onnx")))
                        return full;
                }
                catch { }
            }
            throw new DirectoryNotFoundException("ONNX models folder (multilingual-e5-small & japanese-reranker-xsmall-v2) was not found. Set PRAG_MODELS_DIR or place models under backend/models.");
        }

        private static int RunServer(string[] args)
        {
            IntPtr hIn = GetStdHandle(STD_INPUT_HANDLE);
            IntPtr hOut = GetStdHandle(STD_OUTPUT_HANDLE);
            bool inIsPipe = GetFileType(hIn) == FILE_TYPE_PIPE;
            bool outIsPipe = GetFileType(hOut) == FILE_TYPE_PIPE;
            // Keep stdout strictly for protocol JSON lines
            Console.SetOut(Console.Error);

            var store = new RagStore();
            // Beside the start: a shared folder that cannot be reached takes a long time to say so. (It takes the same lock as every change.)
            new Thread(() => { try { store.CleanTrash(); } catch { } }) { IsBackground = true, Name = "clean up" }.Start();

            OnnxRagModels models;
            try
            {
                string modelsDir = FindModelsDir(args);
                models = new OnnxRagModels(modelsDir);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[RagServer] Startup failed: {ex.Message}");
                return 1;
            }

            using (models)
            using (var readEvt = new ManualResetEvent(false))
            using (var writeEvt = new ManualResetEvent(false))
            {
                WriteLineStdOut(hOut, "{\"ready\":true}", writeEvt, outIsPipe);

                byte[] buf = new byte[4096];
                var lineBuf = new MemoryStream();

                void HandleLine(string line)
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    object requestId = null;
                    try
                    {
                        using (var doc = JsonDocument.Parse(line))
                        {
                            var root = doc.RootElement;
                            if (root.TryGetProperty("request_id", out var rid))
                                requestId = rid.ValueKind == JsonValueKind.Number ? (object)rid.GetInt64()
                                    : rid.ValueKind == JsonValueKind.String ? rid.GetString() : null;

                            object outObj;
                            if (root.TryGetProperty("op", out var opEl) && opEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(opEl.GetString()))
                            {
                                outObj = store.RunOp(root, models);
                            }
                            else if (root.TryGetProperty("rag", out var ragEl) && ragEl.ValueKind == JsonValueKind.True)
                            {
                                var queries = new List<string>();
                                if (root.TryGetProperty("queries", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
                                    foreach (var q in qArr.EnumerateArray())
                                        if (q.ValueKind == JsonValueKind.String) queries.Add(q.GetString());
                                if (queries.Count == 0 && root.TryGetProperty("query", out var qStr) && qStr.ValueKind == JsonValueKind.String)
                                    queries.Add(qStr.GetString());
                                JsonElement sel = root.TryGetProperty("selection", out var sEl) ? sEl : default;
                                int k = root.TryGetProperty("k", out var kEl) && kEl.ValueKind == JsonValueKind.Number ? kEl.GetInt32() : 6;
                                string hist = (RagStore.Str(root, "history_context") ?? "").Trim();
                                outObj = RagSearch.RagContext(store, models, queries, sel, k, hist);
                            }
                            else
                            {
                                outObj = new { error = "Unsupported request (expected 'rag' or 'op')." };
                            }

                            // Attach request_id into the serialized JSON object
                            string bodyJson = JsonSerializer.Serialize(outObj, RagStore.CompactJson);
                            using (var outDoc = JsonDocument.Parse(bodyJson))
                            using (var ms = new MemoryStream())
                            using (var jw = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = RagStore.CompactJson.Encoder }))
                            {
                                jw.WriteStartObject();
                                foreach (var prop in outDoc.RootElement.EnumerateObject()) prop.WriteTo(jw);
                                jw.WritePropertyName("request_id");
                                if (requestId is long l) jw.WriteNumberValue(l);
                                else if (requestId is string s) jw.WriteStringValue(s);
                                else jw.WriteNullValue();
                                jw.WriteEndObject();
                                jw.Flush();
                                WriteLineStdOut(hOut, Utf8NoBom.GetString(ms.ToArray()), writeEvt, outIsPipe);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteLineStdOut(hOut, JsonSerializer.Serialize(new
                        {
                            error = ex is RagDataException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}",
                            request_id = requestId,
                        }, RagStore.CompactJson), writeEvt, outIsPipe);
                    }
                }

                while (true)
                {
                    int n = ReadChunk(hIn, buf, readEvt, inIsPipe);
                    if (n <= 0) break;

                    for (int i = 0; i < n; i++)
                    {
                        byte b = buf[i];
                        if (b == (byte)'\n')
                        {
                            string line = Utf8NoBom.GetString(lineBuf.GetBuffer(), 0, (int)lineBuf.Length).TrimEnd('\r');
                            lineBuf.SetLength(0);
                            HandleLine(line);
                        }
                        else
                        {
                            lineBuf.WriteByte(b);
                        }
                    }
                }

                if (lineBuf.Length > 0)
                {
                    string tail = Utf8NoBom.GetString(lineBuf.GetBuffer(), 0, (int)lineBuf.Length).TrimEnd('\r');
                    HandleLine(tail);
                }
            }
            return 0;
        }

        private static void WriteLineStdOut(IntPtr hOut, string text, ManualResetEvent evt, bool useOverlapped)
        {
            byte[] data = Utf8NoBom.GetBytes((text ?? "") + "\n");
            WriteAll(hOut, data, evt, useOverlapped);
        }

        private static int ReadChunk(IntPtr handle, byte[] buffer, ManualResetEvent evt, bool useOverlapped)
        {
            GCHandle bufPin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            IntPtr ovPtr = IntPtr.Zero;
            try
            {
                if (!useOverlapped)
                {
                    if (ReadFile(handle, bufPin.AddrOfPinnedObject(), buffer.Length, out int syncRead, IntPtr.Zero))
                        return syncRead;
                    int syncErr = Marshal.GetLastWin32Error();
                    if (syncErr == ERROR_BROKEN_PIPE || syncErr == ERROR_HANDLE_EOF) return 0;
                    throw new IOException($"ReadFile failed with Win32 error {syncErr}");
                }

                evt.Reset();
                ovPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
                var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
                Marshal.StructureToPtr(ov, ovPtr, fDeleteOld: false);

                if (ReadFile(handle, bufPin.AddrOfPinnedObject(), buffer.Length, out int bytesRead, ovPtr))
                    return bytesRead;

                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_IO_PENDING)
                {
                    if (GetOverlappedResult(handle, ovPtr, out bytesRead, bWait: true))
                        return bytesRead;
                    err = Marshal.GetLastWin32Error();
                }

                if (err == ERROR_BROKEN_PIPE || err == ERROR_HANDLE_EOF)
                    return 0;

                throw new IOException($"ReadFile failed with Win32 error {err}");
            }
            finally
            {
                if (bufPin.IsAllocated) bufPin.Free();
                if (ovPtr != IntPtr.Zero) Marshal.FreeHGlobal(ovPtr);
            }
        }

        private static void WriteAll(IntPtr handle, byte[] data, ManualResetEvent evt, bool useOverlapped)
        {
            GCHandle dataPin = GCHandle.Alloc(data, GCHandleType.Pinned);
            IntPtr ovPtr = useOverlapped ? Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped))) : IntPtr.Zero;
            try
            {
                IntPtr basePtr = dataPin.AddrOfPinnedObject();
                int offset = 0;
                while (offset < data.Length)
                {
                    IntPtr slicePtr = IntPtr.Add(basePtr, offset);
                    int remaining = data.Length - offset;
                    int written;

                    if (!useOverlapped)
                    {
                        if (!WriteFile(handle, slicePtr, remaining, out written, IntPtr.Zero))
                            throw new IOException($"WriteFile failed with Win32 error {Marshal.GetLastWin32Error()}");
                    }
                    else
                    {
                        evt.Reset();
                        var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
                        Marshal.StructureToPtr(ov, ovPtr, fDeleteOld: false);

                        if (!WriteFile(handle, slicePtr, remaining, out written, ovPtr))
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == ERROR_IO_PENDING)
                            {
                                if (!GetOverlappedResult(handle, ovPtr, out written, bWait: true))
                                    throw new IOException($"WriteFile GetOverlappedResult failed with Win32 error {Marshal.GetLastWin32Error()}");
                            }
                            else
                            {
                                throw new IOException($"WriteFile failed with Win32 error {err}");
                            }
                        }
                    }

                    if (written <= 0) throw new IOException("WriteFile wrote 0 bytes.");
                    offset += written;
                }
            }
            finally
            {
                if (dataPin.IsAllocated) dataPin.Free();
                if (ovPtr != IntPtr.Zero) Marshal.FreeHGlobal(ovPtr);
            }
        }

        private static int RunParityTest(string modelsDir, string refJsonPath)
        {
            var sw = Stopwatch.StartNew();
            using (var models = new OnnxRagModels(modelsDir))
            {
                long loadMs = sw.ElapsedMilliseconds;
                using (var doc = JsonDocument.Parse(File.ReadAllText(refJsonPath, Encoding.UTF8)))
                {
                    var root = doc.RootElement;
                    var texts = root.GetProperty("texts").EnumerateArray().Select(e => e.GetString()).ToList();
                    var e5RefIds = root.GetProperty("e5_ids").EnumerateArray().Select(a => a.EnumerateArray().Select(x => x.GetInt64()).ToArray()).ToList();
                    var ptEmbs = root.GetProperty("pt_embs").EnumerateArray().Select(a => a.EnumerateArray().Select(x => x.GetSingle()).ToArray()).ToList();
                    var pairs = root.GetProperty("pairs").EnumerateArray().Select(a => (a[0].GetString(), a[1].GetString())).ToList();
                    var rrRefIds = root.GetProperty("rr_ids").EnumerateArray().Select(a => a.EnumerateArray().Select(x => x.GetInt64()).ToArray()).ToList();
                    var ptRr = root.GetProperty("pt_rr").EnumerateArray().Select(x => x.GetSingle()).ToList();

                    int e5Exact = 0;
                    for (int i = 0; i < texts.Count; i++)
                        if (models.TokenizeE5(texts[i]).SequenceEqual(e5RefIds[i])) e5Exact++;
                    int rrExact = 0;
                    for (int i = 0; i < pairs.Count; i++)
                        if (models.TokenizeRerank(pairs[i].Item1, pairs[i].Item2).SequenceEqual(rrRefIds[i])) rrExact++;

                    sw.Restart();
                    var csEmbs = models.EmbedBatch(texts);
                    long embMs = sw.ElapsedMilliseconds;
                    var sims = new double[texts.Count];
                    for (int i = 0; i < texts.Count; i++)
                    {
                        double dot = 0;
                        for (int d = 0; d < csEmbs[i].Length; d++) dot += csEmbs[i][d] * ptEmbs[i][d];
                        sims[i] = Math.Round(dot, 5);
                    }

                    sw.Restart();
                    var csRr = new float[pairs.Count];
                    for (int i = 0; i < pairs.Count; i++)
                        csRr[i] = models.RerankBatch(pairs[i].Item1, new[] { pairs[i].Item2 })[0];
                    long rrMs = sw.ElapsedMilliseconds;

                    long ramMb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
                    long gcMb = GC.GetTotalMemory(true) / (1024 * 1024);
                    Console.WriteLine($"Load: {loadMs} ms | WorkingSet: {ramMb} MB (Managed GC: {gcMb} MB) | Embed(5): {embMs} ms | Rerank(4): {rrMs} ms");
                    Console.WriteLine($"Token exact match: E5={e5Exact}/{texts.Count}, RR={rrExact}/{pairs.Count}");
                    Console.WriteLine($"E5 C# ONNX vs PyTorch cosine sims: [{string.Join(", ", sims)}]");
                    Console.WriteLine($"RR PyTorch: [{string.Join(", ", ptRr.Select(x => Math.Round(x, 5)))}]");
                    Console.WriteLine($"RR C# ONNX: [{string.Join(", ", csRr.Select(x => Math.Round(x, 5)))}]");
                }
            }
            return 0;
        }
    }
}
