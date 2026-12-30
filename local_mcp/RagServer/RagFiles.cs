using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RagServer
{
    /// <summary>A knowledge base file cannot be trusted or saved. The message is written for the user.</summary>
    internal sealed class RagDataException : IOException
    {
        public RagDataException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// Safe file access for the knowledge base, which may be shared by several PCs:
    /// a file that exists but cannot be read is an error (never "empty"), saving replaces the file in one step,
    /// and every change holds one lock per root folder.
    /// </summary>
    internal static class RagFiles
    {
        public const string LockName = "_write.lock";
        public const int LockTimeoutMs = 60000;
        internal static int ReadRetryMs = 2000;
        private const int ReplaceRetryMs = 10000;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private static bool English => string.Equals(Environment.GetEnvironmentVariable("PRAG_LANG"), "en", StringComparison.OrdinalIgnoreCase);
        internal static string Msg(string jp, string en) => English ? en : jp;

        /// <summary>For the user's own files: they may be open in Excel or Word at the same time.</summary>
        internal static FileStream OpenShared(string path) =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        /// <summary>As <see cref="OpenShared"/>; waits up to 2 seconds while another PC or program has the file.</summary>
        internal static FileStream OpenPatiently(string file)
        {
            for (int i = 0; ; i++)
                try { return OpenShared(file); }
                catch (IOException ex) when (IsBusy(ex)) { if (i >= 20) throw Unreadable(file, ex); Thread.Sleep(100); }
        }

        /// <summary>NFKC. Half of a character pair (damaged files, text cut in the middle) makes string.Normalize throw: it becomes U+FFFD.</summary>
        public static string Nfkc(string s)
        {
            try { return s.Normalize(NormalizationForm.FormKC); }
            catch (ArgumentException)
            {
                var sb = new StringBuilder(s);
                for (int i = 0; i < sb.Length; i++)
                {
                    if (!char.IsSurrogate(sb[i])) continue;
                    if (char.IsHighSurrogate(sb[i]) && i + 1 < sb.Length && char.IsLowSurrogate(sb[i + 1])) i++;
                    else sb[i] = '\uFFFD';
                }
                try { return sb.ToString().Normalize(NormalizationForm.FormKC); }
                catch (ArgumentException) { return sb.ToString(); }
            }
        }

        public static RagDataException Unreadable(string path, Exception inner = null)
        {
            string bak = File.Exists(path + ".bak")
                ? Msg($"\nファイルが壊れている場合は、同じフォルダの「{Path.GetFileName(path)}.bak」から元に戻せます。",
                      $"\nIf the file is damaged, restore it from \"{Path.GetFileName(path)}.bak\" in the same folder.")
                : "";
            return new RagDataException(
                Msg($"ナレッジベースのファイルを読み込めないため、中止しました。\n{path}\nほかの PC やソフトが使用中の場合は、少し待ってからもう一度お試しください。",
                    $"Stopped because a knowledge base file cannot be read.\n{path}\nIf another PC or program is using it, wait a moment and try again.") + bak, inner);
        }

        /// <summary>The whole text, or null when the file does not exist. Throws when it exists but cannot be read.</summary>
        public static string ReadText(string path)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, StrictUtf8))
                        return sr.ReadToEnd();
                }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                catch (DecoderFallbackException ex) { throw Unreadable(path, ex); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (sw.ElapsedMilliseconds >= ReadRetryMs) throw Unreadable(path, ex);
                }
                Thread.Sleep(100);
            }
        }

        /// <summary>Reads and parses; null when the file does not exist, an exception when it is damaged or locked.</summary>
        public static T Read<T>(string path, Func<string, T> parse) where T : class
        {
            string text = ReadText(path);
            if (text == null) return null;
            T value;
            try { value = parse(text); }
            catch (Exception ex) { throw Unreadable(path, ex); }
            return value ?? throw Unreadable(path);
        }

        /// <summary>Saves an index file (registry / docs / redactions), keeping the previous version as .bak.</summary>
        public static void WriteIndex(string path, string content)
        {
            try { if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true); } catch { }
            WriteText(path, content);
        }

        public static void WriteText(string path, string content)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Utf8NoBom);
            Replace(tmp, path);
        }

        /// <summary>Puts tmp in place of dest in one step: dest is never missing, not even for a moment.</summary>
        public static void Replace(string tmp, string dest)
        {
            var sw = Stopwatch.StartNew();
            while (!MoveFileEx(tmp, dest, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
            {
                int err = Marshal.GetLastWin32Error();
                if (sw.ElapsedMilliseconds >= ReplaceRetryMs)
                {
                    try { File.Delete(tmp); } catch { }
                    throw new RagDataException(Msg($"ナレッジベースのファイルを保存できません（エラー {err}）。\n{dest}",
                                                   $"Cannot save a knowledge base file (error {err}).\n{dest}"));
                }
                Thread.Sleep(50);
            }
        }

        /// <summary>
        /// Takes the root folder's write lock (one byte of _write.lock), which also works between PCs on a shared folder.
        /// Windows frees it when the process ends. Returns null when it stays busy for timeoutMs.
        /// </summary>
        public static IDisposable TryLock(string root, int timeoutMs)
        {
            string path = Path.Combine(root, LockName);
            var sw = Stopwatch.StartNew();
            var rnd = new Random(Guid.NewGuid().GetHashCode());
            while (true)
            {
                FileStream fs = null;
                try
                {
                    fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                    fs.Lock(0, 1);
                    return fs;
                }
                catch (IOException ex) when (IsBusy(ex))
                {
                    fs?.Dispose();
                    if (sw.ElapsedMilliseconds >= timeoutMs) return null;
                }
                catch
                {
                    fs?.Dispose();
                    throw;
                }
                Thread.Sleep(rnd.Next(20, 80));
            }
        }

        public static IDisposable Lock(string root)
        {
            Directory.CreateDirectory(root);
            return TryLock(root, LockTimeoutMs) ?? throw new RagDataException(
                Msg("ほかの PC または別の画面がナレッジベースを変更中です。少し待ってからもう一度お試しください。",
                    "Another PC or window is changing the knowledge base. Wait a moment and try again."));
        }

        internal static bool IsBusy(IOException ex)
        {
            int code = ex.HResult & 0xFFFF;
            return code == 32 || code == 33; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        }

        private const int MOVEFILE_REPLACE_EXISTING = 0x1;
        private const int MOVEFILE_WRITE_THROUGH = 0x8;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string existing, string dest, int flags);
    }
}
