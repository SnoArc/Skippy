using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LocalFiles.Mcp
{
    internal static class Program
    {
        private const int STD_INPUT_HANDLE = -10;
        private const int STD_OUTPUT_HANDLE = -11;
        private const int ERROR_IO_PENDING = 997;
        private const int ERROR_BROKEN_PIPE = 109;
        private const int ERROR_HANDLE_EOF = 38;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr hFile, IntPtr lpBuffer, int nNumberOfBytesToRead, out int lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr hFile, IntPtr lpBuffer, int nNumberOfBytesToWrite, out int lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(IntPtr hFile, IntPtr lpOverlapped, out int lpNumberOfBytesTransferred, bool bWait);

        [DllImport("kernel32.dll")]
        private static extern int GetFileType(IntPtr hFile);
        private const int FILE_TYPE_DISK = 1;

        // The place in the file when input comes from a file ("server.exe < requests.txt"). A pipe has none.
        private static long _inputOffset;

        // Work that changes files is finished when Skippy goes away; everything else is stopped.
        private static readonly string[] FinishedAnyway = { "execute_plan", "undo_operation", "update_references" };

        private static int Main(string[] args)
        {
            try
            {
                if (args != null && args.Any(a => string.Equals(a, "--extract-worker", StringComparison.OrdinalIgnoreCase)))
                {
                    return ExtractWorker.RunStdioLoop();
                }

                SQLitePCL.Batteries_V2.Init();
                var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                var options = ParseArgs(args);

                IntPtr hIn = GetStdHandle(STD_INPUT_HANDLE);
                IntPtr hOut = GetStdHandle(STD_OUTPUT_HANDLE);

                using (var server = new LocalMcpServer(options))
                {
                    RunPipeLoop(server, hIn, hOut, utf8);
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[LocalFiles.Mcp] Fatal error: " + ex);
                return 1;
            }
        }

        private static void RunPipeLoop(LocalMcpServer server, IntPtr hIn, IntPtr hOut, Encoding utf8)
        {
            byte[] buf = new byte[4096];
            var lineBuf = new MemoryStream();
            var writeLock = new object();
            var activeRequests = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
            var inFlight = new ConcurrentDictionary<int, Task>();
            var stoppable = new ConcurrentDictionary<int, CancellationTokenSource>();
            int taskSeq = 0;

            using (var readEvent = new ManualResetEvent(false))
            using (var writeEvent = new ManualResetEvent(false))
            {
                void WriteLineThreadSafe(string text)
                {
                    if (string.IsNullOrEmpty(text)) return;
                    byte[] outBytes = utf8.GetBytes(text + "\n");
                    lock (writeLock)
                    {
                        WriteAll(hOut, outBytes, writeEvent);
                    }
                }

                server.SendNotification = WriteLineThreadSafe;

                while (true)
                {
                    int n = ReadChunk(hIn, buf, readEvent);
                    if (n <= 0) break;

                    for (int i = 0; i < n; i++)
                    {
                        byte b = buf[i];
                        if (b == (byte)'\n')
                        {
                            string line = utf8.GetString(lineBuf.GetBuffer(), 0, (int)lineBuf.Length).TrimEnd('\r');
                            lineBuf.SetLength(0);
                            if (string.IsNullOrWhiteSpace(line)) continue;

                            if (TryHandleCancelNotification(line, activeRequests))
                                continue;

                            if (IsAsyncToolCall(line, out string rpcKey, out string tool))
                            {
                                var cts = new CancellationTokenSource();
                                if (!string.IsNullOrEmpty(rpcKey)) activeRequests[rpcKey] = cts;
                                int tid = Interlocked.Increment(ref taskSeq);
                                if (!FinishedAnyway.Contains(tool)) stoppable[tid] = cts;
                                Task worker = Task.Run(async () =>
                                {
                                    try
                                    {
                                        string resp = await server.HandleLineAsync(line, cts.Token).ConfigureAwait(false);
                                        if (resp != null) WriteLineThreadSafe(resp);
                                    }
                                    finally
                                    {
                                        // M4: remove only OUR entry; a later request with the same id may have replaced it.
                                        if (!string.IsNullOrEmpty(rpcKey))
                                            ((ICollection<KeyValuePair<string, CancellationTokenSource>>)activeRequests).Remove(new KeyValuePair<string, CancellationTokenSource>(rpcKey, cts));
                                        stoppable.TryRemove(tid, out _);
                                        cts.Dispose();
                                        inFlight.TryRemove(tid, out _);
                                    }
                                });
                                inFlight[tid] = worker;
                                // M4: a very fast call can finish (and run its finally) before it was registered.
                                if (worker.IsCompleted) inFlight.TryRemove(tid, out _);
                            }
                            else
                            {
                                string resp = server.HandleLineAsync(line).GetAwaiter().GetResult();
                                if (resp != null) WriteLineThreadSafe(resp);
                            }
                        }
                        else
                        {
                            lineBuf.WriteByte(b);
                        }
                    }
                }

                var remaining = inFlight.Values;
                if (remaining.Count > 0)
                {
                    // Nobody reads the answers any more: a scan of hours must not keep the index locked.
                    try
                    {
                        if (!Task.WaitAll(remaining.ToArray(), 5000))
                            foreach (var cts in stoppable.Values) { try { cts.Cancel(); } catch { } }
                    }
                    catch { }
                    try { Task.WaitAll(remaining.ToArray()); }
                    catch { }
                }
            }
        }

        private static bool TryHandleCancelNotification(string jsonLine, ConcurrentDictionary<string, CancellationTokenSource> active)
        {
            try
            {
                using (var doc = JsonDocument.Parse(jsonLine))
                {
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var mEl) || mEl.ValueKind != JsonValueKind.String)
                        return false;
                    string method = mEl.GetString();
                    if (method != "notifications/cancel" && method != "notifications/cancelled")
                        return false;

                    string targetId = null;
                    if (root.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                    {
                        if (pEl.TryGetProperty("rpc_id", out var rEl)) targetId = rEl.ToString();
                        else if (pEl.TryGetProperty("requestId", out var qEl)) targetId = qEl.ToString();
                    }

                    if (!string.IsNullOrEmpty(targetId))
                    {
                        if (active.TryGetValue(targetId, out var cts))
                        {
                            try { cts.Cancel(); } catch { }
                        }
                    }
                    else
                    {
                        foreach (var kv in active)
                        {
                            try { kv.Value.Cancel(); } catch { }
                        }
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsAsyncToolCall(string jsonLine, out string rpcKey, out string tool)
        {
            rpcKey = null;
            tool = null;
            try
            {
                using (var doc = JsonDocument.Parse(jsonLine))
                {
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var mEl) || mEl.ValueKind != JsonValueKind.String)
                        return false;
                    if (mEl.GetString() != "tools/call") return false;
                    if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null && idEl.ValueKind != JsonValueKind.Undefined)
                        rpcKey = idEl.ToString();
                    if (root.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object
                        && pEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                        tool = nEl.GetString();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static int ReadChunk(IntPtr handle, byte[] buffer, ManualResetEvent evt)
        {
            evt.Reset();
            int ovSize = Marshal.SizeOf(typeof(NativeOverlapped));
            IntPtr ovPtr = Marshal.AllocHGlobal(ovSize);
            GCHandle bufPin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                bool file = GetFileType(handle) == FILE_TYPE_DISK;
                var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
                if (file) { ov.OffsetLow = unchecked((int)_inputOffset); ov.OffsetHigh = (int)(_inputOffset >> 32); }
                Marshal.StructureToPtr(ov, ovPtr, fDeleteOld: false);

                if (ReadFile(handle, bufPin.AddrOfPinnedObject(), buffer.Length, out int bytesRead, ovPtr))
                {
                    if (file) _inputOffset += bytesRead;
                    return bytesRead;
                }

                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_IO_PENDING)
                {
                    if (GetOverlappedResult(handle, ovPtr, out bytesRead, bWait: true))
                    {
                        if (file) _inputOffset += bytesRead;
                        return bytesRead;
                    }
                    err = Marshal.GetLastWin32Error();
                }

                if (err == ERROR_BROKEN_PIPE || err == ERROR_HANDLE_EOF)
                    return 0;

                throw new IOException($"ReadFile failed with Win32 error {err}");
            }
            finally
            {
                if (bufPin.IsAllocated) bufPin.Free();
                Marshal.FreeHGlobal(ovPtr);
            }
        }

        private static void WriteAll(IntPtr handle, byte[] data, ManualResetEvent evt)
        {
            int ovSize = Marshal.SizeOf(typeof(NativeOverlapped));
            IntPtr ovPtr = Marshal.AllocHGlobal(ovSize);
            GCHandle dataPin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                IntPtr basePtr = dataPin.AddrOfPinnedObject();
                int offset = 0;
                while (offset < data.Length)
                {
                    evt.Reset();
                    var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
                    if (GetFileType(handle) == FILE_TYPE_DISK) ov.OffsetLow = ov.OffsetHigh = -1;   // both -1: at the end of the file
                    Marshal.StructureToPtr(ov, ovPtr, fDeleteOld: false);

                    IntPtr slicePtr = IntPtr.Add(basePtr, offset);
                    int remaining = data.Length - offset;
                    int written;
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
                    if (written <= 0) throw new IOException("WriteFile wrote 0 bytes.");
                    offset += written;
                }
            }
            finally
            {
                if (dataPin.IsAllocated) dataPin.Free();
                Marshal.FreeHGlobal(ovPtr);
            }
        }

        private static LocalMcpServerOptions ParseArgs(string[] args)
        {
            // F22: Undo through MCP always needs the UI's confirm token (not only with --ui-confirm-only).
            var opts = new LocalMcpServerOptions { RequireUndoConfirmToken = true };
            if (args == null) return opts;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--config":
                        if (i + 1 < args.Length) opts.ConfigPath = args[++i];
                        break;
                    case "--index-db":
                        if (i + 1 < args.Length) opts.IndexDbPath = args[++i];
                        break;
                    case "--content-db":
                        if (i + 1 < args.Length) opts.ContentDbPath = args[++i];
                        break;
                    case "--audit-log":
                        if (i + 1 < args.Length) opts.AuditLogPath = args[++i];
                        break;
                    case "--data-root":
                        if (i + 1 < args.Length) LocalMcpConfig.DataRootOverride = System.IO.Path.GetFullPath(args[++i]);
                        break;
                    case "--confirm-secret":
                        if (i + 1 < args.Length) opts.ConfirmSecret = args[++i];
                        break;
                    case "--ui-confirm-only":
                        opts.UiConfirmOnly = true;
                        opts.RequireUndoConfirmToken = true; // H2
                        break;
                    case "--protect-path":
                        // H2: Skippy protects its install dir and AppData this way.
                        if (i + 1 < args.Length) opts.ExtraProtectedPaths.Add(args[++i]);
                        break;
                    case "--no-auto-scan":
                        opts.DisableAutoScan = true;
                        break;
                    case "--no-watchers":
                        opts.DisableWatchers = true;
                        break;
                    case "--lang":
                        // U14: server messages in English when Skippy's UI is English.
                        if (i + 1 < args.Length) L.English = string.Equals(args[++i], "en", StringComparison.OrdinalIgnoreCase);
                        break;
                }
            }
            return opts;
        }
    }
}
