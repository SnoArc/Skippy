using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LocalFiles.Mcp;
using Microsoft.Win32;

namespace LocalFiles.Startup
{
    internal static class Program
    {
        private const int WM_QUERYENDSESSION = 0x0011;
        private const int WM_ENDSESSION = 0x0016;
        private const int WM_POWERBROADCAST = 0x0218;
        private const int PBT_APMSUSPEND = 0x0004;
        private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterSuspendResumeNotification(IntPtr hRecipient, int flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterSuspendResumeNotification(IntPtr handle);

        private const string TaskName = "LocalFilesMcpStartupIndex";
        private const string RunValueName = "LocalFilesMcpStartup";

        private static bool OnMainsPower()
        {
            try { return SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Offline; } catch { return true; }
        }

        private static bool McpServerRunning()
        {
            try
            {
                var ps = Process.GetProcessesByName("LocalFiles.Mcp");
                bool any = ps.Length > 0;
                foreach (var p in ps) p.Dispose();
                return any;
            }
            catch { return false; }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                SQLitePCL.Batteries_V2.Init();

                int delaySeconds = 45;
                string configPath = null;
                string indexDbPath = null;
                bool register = false;
                bool unregister = false;

                for (int i = 0; i < (args?.Length ?? 0); i++)
                {
                    switch (args[i])
                    {
                        case "--delay-seconds":
                            if (i + 1 < args.Length && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d))
                                delaySeconds = Math.Max(0, d);
                            break;
                        case "--config":
                            if (i + 1 < args.Length) configPath = args[++i];
                            break;
                        case "--index-db":
                            if (i + 1 < args.Length) indexDbPath = args[++i];
                            break;
                        case "--register-startup":
                            register = true;
                            break;
                        case "--unregister-startup":
                            unregister = true;
                            break;
                    }
                }

                if (register) return RegisterStartup(delaySeconds) ? 0 : 1;
                if (unregister) return UnregisterStartup() ? 0 : 1;

                // Set BelowNormal CPU + Background I/O priority so boot & user work stay silky smooth
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                try { Win32Native.SetPriorityClass(Win32Native.GetCurrentProcess(), Win32Native.PROCESS_MODE_BACKGROUND_BEGIN); } catch { }

                // H26: one background starter per user session (a duplicate HKCU\Run entry starts two).
                using (var single = new Mutex(true, @"Local\Skippy.LocalFiles.Startup", out bool firstInstance))
                {
                if (!firstInstance) return 0;
                // H26: not disposed while the work task may still use its token (see the end of this block).
                var cts = new CancellationTokenSource();
                using (var hiddenWindow = new ShutdownMonitorWindow(cts))
                {
                    // Ensure HWND is created (top-level hidden window, NEVER shown!) so Windows delivers
                    // broadcast WM_QUERYENDSESSION / WM_ENDSESSION and RegisterSuspendResumeNotification!
                    IntPtr _ = hiddenWindow.Handle;

                    // M6: this process runs in background (low-priority I/O) mode and holds the index write lock for a
                    // whole scan, so Skippy's own server (normal priority) would wait behind it. As soon as that
                    // server is running it does the scanning and extraction itself: stop here and let it have the lock.
                    Task yieldWatch = Task.Run(async () =>
                    {
                        while (!cts.IsCancellationRequested)
                        {
                            if (McpServerRunning())
                            {
                                try { cts.Cancel(); } catch { }
                                break;
                            }
                            try { await Task.Delay(2000, cts.Token).ConfigureAwait(false); } catch { break; }
                        }
                    });

                    Task work = Task.Run(async () =>
                    {
                        try
                        {
                            if (delaySeconds > 0)
                                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cts.Token).ConfigureAwait(false);

                            var config = LocalMcpConfig.Load(configPath);
                            if (!config.IsValid)
                            {
                                Console.Error.WriteLine("[LocalFiles.Startup] Invalid config (fail-closed): " + config.LoadError);
                                return;
                            }
                            var guard = new LocalPathGuard(config);
                            if (guard.PrivacyConfigError != null)   // as the server: without the private folders nothing is indexed
                            {
                                Console.Error.WriteLine("[LocalFiles.Startup] Invalid private paths (fail-closed): " + guard.PrivacyConfigError);
                                return;
                            }
                            using (var index = new LocalIndexService(indexDbPath ?? LocalMcpConfig.DefaultIndexDbPath, config, guard))
                            {
                                if (!index.ShouldSkipAutomaticScan() && !McpServerRunning())   // M6
                                {
                                    await index.ScanRootsAsync(null, cts.Token).ConfigureAwait(false);
                                }

                                // Incremental content extraction (Option B): run ONLY on AC power and pause mid-run if unplugged!
                                // H26: desktops report PowerLineStatus.Unknown (no battery): treat that as mains power.
                                // H26: LocalFiles.Mcp (Skippy open) does its own extraction: never run both at once.
                                if (!cts.IsCancellationRequested && OnMainsPower() && !McpServerRunning())
                                {
                                    using (var content = new LocalContentIndexService(
                                        // F20: with --index-db, keep the content database next to it (not the default one).
                                        indexDbPath != null ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(indexDbPath)) ?? ".", Path.GetFileName(LocalMcpConfig.DefaultContentDbPath)) : LocalMcpConfig.DefaultContentDbPath,
                                        config, guard, index))
                                    {
                                        await content.RefreshIncrementalAsync(
                                            cts.Token,
                                            shouldPause: () => !OnMainsPower() || McpServerRunning()).ConfigureAwait(false);
                                    }
                                }
                            }
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine("[LocalFiles.Startup] Scan error: " + ex.Message);
                        }
                        finally
                        {
                            try { hiddenWindow.BeginInvoke(new Action(Application.ExitThread)); } catch { }
                        }
                    });

                    // H26: if the work already finished, its ExitThread may have run before the loop existed.
                    if (!work.IsCompleted) Application.Run();
                    try { cts.Cancel(); } catch { }
                    // H26: bounded wait (shutdown must not hang); dispose the token only once nothing uses it.
                    bool finished = false;
                    try { finished = work.Wait(TimeSpan.FromSeconds(3)); } catch { finished = true; }
                    if (finished) cts.Dispose();
                }
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[LocalFiles.Startup] Fatal error: " + ex);
                return 1;
            }
        }

        /// <summary>
        /// Hidden top-level window (never shown, 0x0, WS_EX_TOOLWINDOW) that reliably receives
        /// Windows broadcast shutdown (WM_QUERYENDSESSION) and sleep (PBT_APMSUSPEND) notifications.
        /// Cancels the background scan immediately and returns TRUE so Windows shutdown is never blocked.
        /// </summary>
        private sealed class ShutdownMonitorWindow : Form
        {
            private readonly CancellationTokenSource _cts;
            private IntPtr _powerNotify = IntPtr.Zero;

            public ShutdownMonitorWindow(CancellationTokenSource cts)
            {
                _cts = cts;
                ShowInTaskbar = false;
                FormBorderStyle = FormBorderStyle.FixedToolWindow;
                StartPosition = FormStartPosition.Manual;
                Location = new System.Drawing.Point(-32000, -32000);
                Size = new System.Drawing.Size(0, 0);
                Opacity = 0;
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                try { _powerNotify = RegisterSuspendResumeNotification(Handle, DEVICE_NOTIFY_WINDOW_HANDLE); }
                catch { _powerNotify = IntPtr.Zero; }
            }

            protected override void OnHandleDestroyed(EventArgs e)
            {
                if (_powerNotify != IntPtr.Zero)
                {
                    try { UnregisterSuspendResumeNotification(_powerNotify); } catch { }
                    _powerNotify = IntPtr.Zero;
                }
                base.OnHandleDestroyed(e);
            }

            protected override void WndProc(ref Message m)
            {
                // F20: WM_ENDSESSION with wParam = 0 means the shutdown was cancelled: keep running.
                if (m.Msg == WM_QUERYENDSESSION || (m.Msg == WM_ENDSESSION && m.WParam != IntPtr.Zero))
                {
                    try { _cts.Cancel(); } catch { }
                    m.Result = new IntPtr(1); // Allow Windows shutdown immediately (< 1 s)
                    return;
                }
                // F20: compare as IntPtr (ToInt32 can throw OverflowException on x64).
                if (m.Msg == WM_POWERBROADCAST && m.WParam == (IntPtr)PBT_APMSUSPEND)
                {
                    try { _cts.Cancel(); } catch { }
                }
                base.WndProc(ref m);
            }
        }

        /// <summary>
        /// Registers logon startup via Task Scheduler XML with DisallowStartIfOnBatteries=false
        /// (v10 #2: laptops unplugged at logon still run!), falling back to HKCU\...\Run if IT policy blocks schtasks.
        /// </summary>
        private static bool RegisterStartup(int delaySeconds)
        {
            string exePath = typeof(Program).Assembly.Location;
            string xmlPath = Path.Combine(Path.GetTempPath(), $"localfiles_startup_{Guid.NewGuid():N}.xml");
            try
            {
                string xml = TaskXml(exePath, delaySeconds);
                File.WriteAllText(xmlPath, xml, System.Text.Encoding.Unicode);
                var psi = new ProcessStartInfo("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{xmlPath}\" /F")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,   // F20: no redirection (an undrained pipe could block schtasks)
                };
                using (var p = Process.Start(psi))
                {
                    bool exited = p.WaitForExit(10000);
                    if (!exited) { try { p.Kill(); } catch { } }
                    if (exited && p.ExitCode == 0)
                    {
                        RemoveRunKey();
                        return true;
                    }
                }
            }
            catch { }
            finally
            {
                try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { }
            }

            // Fallback: HKCU\Software\Microsoft\Windows\CurrentVersion\Run
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
                {
                    key?.SetValue(RunValueName, $"\"{exePath}\" --delay-seconds {delaySeconds}");
                    return key != null;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[LocalFiles.Startup] Failed to register startup: " + ex.Message);
                return false;
            }
        }

        /// <summary>The user by SID: the name of an account of Microsoft or of a company is not always known to the scheduler.</summary>
        internal static string TaskXml(string exePath, int delaySeconds)
        {
            string sid;
            using (var me = System.Security.Principal.WindowsIdentity.GetCurrent()) sid = me.User.Value;
            return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{sid}</UserId>
      <Delay>PT{delaySeconds}S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{sid}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <Enabled>true</Enabled>
    <Hidden>true</Hidden>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{SecurityElementEscape("\"" + exePath + "\"")}</Command>
      <Arguments>--delay-seconds 0</Arguments>
    </Exec>
  </Actions>
</Task>";
        }

        /// <returns>True when neither the task nor the Run entry is left.</returns>
        private static bool UnregisterStartup()
        {
            int? Schtasks(string args)
            {
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo("schtasks.exe", args) { UseShellExecute = false, CreateNoWindow = true }))
                        return p != null && p.WaitForExit(5000) ? p.ExitCode : (int?)null;
                }
                catch { return null; }
            }
            Schtasks($"/Delete /TN \"{TaskName}\" /F");
            RemoveRunKey();
            bool taskLeft = (Schtasks($"/Query /TN \"{TaskName}\"") ?? 0) == 0;   // no answer: not known to be gone
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                return !taskLeft && key?.GetValue(RunValueName) == null;
        }

        private static void RemoveRunKey()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
                    key?.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
            catch { }
            // The uninstaller can run as another user (administrator): the entries of the users signed in now, as far as they may be changed.
            foreach (string sid in Registry.Users.GetSubKeyNames())
            {
                try
                {
                    using (var key = Registry.Users.OpenSubKey(sid + @"\Software\Microsoft\Windows\CurrentVersion\Run"))
                    {
                        if (!(key?.GetValue(RunValueName) is string v) || v.IndexOf(typeof(Program).Assembly.Location, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    }
                    using (var key = Registry.Users.OpenSubKey(sid + @"\Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
                        key?.DeleteValue(RunValueName, throwOnMissingValue: false);
                }
                catch { }
            }
        }

        private static string SecurityElementEscape(string s) =>
            System.Security.SecurityElement.Escape(s ?? "");
    }
}
