using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace TicTack
{
    public static class DesktopAlert
    {
        private const uint WtsCurrentServerHandle = 0;
        private const uint MbOk = 0x00000000;
        private const uint MbYesNo = 0x00000004;
        private const uint MbIconError = 0x00000010;
        private const uint MbIconQuestion = 0x00000020;
        private const uint MbIconWarning = 0x00000030;
        private const int IdYes = 6;

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSSendMessageW(
            IntPtr hServer, uint sessionId,
            string pTitle, int titleLength,
            string pMessage, int messageLength,
            uint style, int timeout,
            out int pResponse, [MarshalAs(UnmanagedType.Bool)] bool bWait);

        private static readonly object Lock = new object();
        private static DateTime _lastAlert;

        private static string? _alertPath;
        private static bool _osNotifications = true;
        private static bool _cmdPrompts;
        private static bool _osPrompts = true;
        private static int _timeoutSeconds = 15;

        public static void Configure(string? path, bool osNotifications = true, bool cmdPrompts = false, bool osPrompts = true, int timeoutSeconds = 15)
        {
            _alertPath = path;
            _osNotifications = osNotifications;
            _cmdPrompts = cmdPrompts;
            _osPrompts = osPrompts;
            _timeoutSeconds = Math.Max(0, timeoutSeconds);
        }

        internal static void SetPath(string? path) => _alertPath = path;

        private static bool TryAcquireAlertSlot(out DateTime now)
        {
            now = DateTime.Now;
            lock (Lock)
            {
                if ((now - _lastAlert).TotalSeconds < 30) return false;
                _lastAlert = now;
                return true;
            }
        }

        private static void EmitAlert(string title, string fileLevel, string fileMessage, string notifyMessage, string notifyLevel, Exception? ex)
        {
            if (!TryAcquireAlertSlot(out var now)) return;
            WriteAlertFile(fileLevel, fileMessage, ex, now);
            if (_osNotifications)
                SendOsNotification(title, notifyMessage, notifyLevel);
        }

        public static void Write(string level, string message, Exception? ex = null) =>
            EmitAlert("TicTack " + level, level, message, message, level, ex);

        public static void Notify(string title, string message, string level = "WARN")
        {
            var safeLevel = SanitizeLevel(level);
            EmitAlert(title, safeLevel, title + ": " + message, message, safeLevel, null);
        }

        internal static string SanitizeLevel(string? level) =>
            level?.ToUpperInvariant() switch
            {
                "INFO" => "INFO",
                "WARN" => "WARN",
                "ERROR" => "ERROR",
                _ => "WARN"
            };

        public static bool PromptYesNo(string title, string message, bool defaultOnTimeout = false)
        {
            if (_cmdPrompts && Environment.UserInteractive && !Console.IsInputRedirected)
                return PromptConsole(title, message, defaultOnTimeout);
            if (_osPrompts && Environment.UserInteractive && !Console.IsInputRedirected)
                return PromptOsDialog(title, message, defaultOnTimeout);
            return defaultOnTimeout;
        }

        internal static FileStream CreateOwnerOnlyFile(string path)
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (OperatingSystem.IsLinux())
                opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            return new FileStream(path, opts);
        }

        private static void WriteAlertFile(string level, string message, Exception? ex, DateTime now)
        {
            var dir = _alertPath;
            if (string.IsNullOrEmpty(dir)) return;

            try
            {
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var safeLevel = SanitizeLevel(level);
                var ts = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var suffix = Guid.NewGuid().ToString("N").Substring(0, 6);
                var path = Path.Combine(dir, "TicTack-" + safeLevel + "-" + ts + "-" + suffix + ".txt");
                using var fs = CreateOwnerOnlyFile(path);
                using var w = new StreamWriter(fs, System.Text.Encoding.UTF8);
                w.WriteLine("TicTack " + safeLevel + " — " + now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                w.WriteLine(new string('-', 50));
                w.WriteLine(message);
                if (ex != null)
                {
                    w.WriteLine();
                    w.WriteLine("Exception:");
                    w.WriteLine(ex.Message);
                }
            }
            catch { }
        }

        // Fallback Windows OK popup (when WpnService toast is unavailable or in service mode):
        // timeout=0 disables auto-dismiss so alerts stay until OK is clicked and stack (bWait=false).
        internal const int FallbackNotificationTimeoutSeconds = 0;

        private static void SendOsNotification(string title, string message, string level)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    if (Environment.UserInteractive && WindowsToast.TrySend(title, message, _timeoutSeconds))
                        return;
                    var sessionId = WTSGetActiveConsoleSessionId();
                    if (sessionId == 0xFFFFFFFF) return;
                    var style = MbOk | (string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase) ? MbIconError : MbIconWarning);
                    WTSSendMessageW((IntPtr)WtsCurrentServerHandle, sessionId,
                        title, title.Length * 2, message, message.Length * 2,
                        style, FallbackNotificationTimeoutSeconds, out _, bWait: false);
                }
                else if (OperatingSystem.IsLinux())
                {
                    SendLinuxNotification(title, message);
                }
            }
            catch { }
        }

        private static void SendLinuxNotification(string title, string message)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            {
                StartNotifySend(null, null, title, message);
                return;
            }
            // Root systemd services lack DBUS_SESSION_BUS_ADDRESS: deliver via each active desktop user's session bus.
            if (!Directory.Exists("/run/user")) return;
            foreach (var dir in Directory.EnumerateDirectories("/run/user"))
            {
                var uidStr = Path.GetFileName(dir);
                if (!int.TryParse(uidStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) || uid < 1000)
                    continue;
                var bus = Path.Combine(dir, "bus");
                if (!File.Exists(bus)) continue;
                var user = LookupLinuxUser(uid);
                if (user != null)
                    StartNotifySend(user, "unix:path=" + bus, title, message);
            }
        }

        private static string? ResolveFixedBinary(params string[] candidates)
        {
            foreach (var c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return null;
        }

        private static void StartNotifySend(string? runAsUser, string? dbusAddr, string title, string message)
        {
            var notifyBin = ResolveFixedBinary("/usr/bin/notify-send", "/bin/notify-send");
            if (notifyBin == null) return;
            var psi = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true };
            if (runAsUser != null && dbusAddr != null && !string.Equals(runAsUser, Environment.UserName, StringComparison.Ordinal))
            {
                if (!string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
                    return;
                var runuserBin = ResolveFixedBinary("/usr/sbin/runuser", "/sbin/runuser");
                var envBin = ResolveFixedBinary("/usr/bin/env", "/bin/env");
                if (runuserBin == null || envBin == null) return;
                psi.FileName = runuserBin;
                psi.ArgumentList.Add("-u");
                psi.ArgumentList.Add(runAsUser);
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add(envBin);
                psi.ArgumentList.Add("DBUS_SESSION_BUS_ADDRESS=" + dbusAddr);
                psi.ArgumentList.Add(notifyBin);
            }
            else
            {
                psi.FileName = notifyBin;
                if (dbusAddr != null)
                    psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = dbusAddr;
            }
            psi.ArgumentList.Add("--app-name=TicTack");
            if (_timeoutSeconds == 0)
                psi.ArgumentList.Add("--urgency=critical");
            else
                psi.ArgumentList.Add("--expire-time=" + (_timeoutSeconds * 1000).ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(title);
            psi.ArgumentList.Add(message);
            using var proc = Process.Start(psi);
        }

        private static string? LookupLinuxUser(int uid)
        {
            var uidText = uid.ToString(CultureInfo.InvariantCulture);
            foreach (var line in File.ReadLines("/etc/passwd"))
            {
                var parts = line.Split(':');
                if (parts.Length >= 3 && string.Equals(parts[2], uidText, StringComparison.Ordinal))
                    return parts[0];
            }
            return null;
        }

        internal static string EscapeXml(string s) => WindowsToast.EscapeXml(s);

        internal static ProcessStartInfo CreateToastStartInfo(string title, string message, int timeoutSeconds) =>
            WindowsToast.CreateToastStartInfo(title, message, timeoutSeconds);

        private static bool PromptConsole(string title, string message, bool defaultOnTimeout)
        {
            try
            {
                Console.WriteLine();
                Console.WriteLine($"[{title}] {message}");
                Console.Write("Proceed? [y/n]: ");
                var readTask = Task.Run(() => Console.ReadLine());
                var waitMs = _timeoutSeconds > 0 ? _timeoutSeconds * 1000 : System.Threading.Timeout.Infinite;
                if (!readTask.Wait(waitMs)) return defaultOnTimeout;
                var ans = (readTask.GetAwaiter().GetResult() ?? string.Empty).Trim().ToLowerInvariant();
                return ans == "y" || ans == "yes" || ans == "c" || ans == "continue";
            }
            catch { return defaultOnTimeout; }
        }

        private static bool PromptOsDialog(string title, string message, bool defaultOnTimeout)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    return PromptWindowsDialog(title, message, defaultOnTimeout);
                if (OperatingSystem.IsLinux())
                    return PromptLinuxZenity(title, message, defaultOnTimeout);
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
            return defaultOnTimeout;
        }

        private static bool PromptWindowsDialog(string title, string message, bool defaultOnTimeout)
        {
            var sessionId = WTSGetActiveConsoleSessionId();
            if (sessionId == 0xFFFFFFFF) return defaultOnTimeout;
            if (WTSSendMessageW((IntPtr)WtsCurrentServerHandle, sessionId,
                title, title.Length * 2, message, message.Length * 2,
                MbYesNo | MbIconQuestion, _timeoutSeconds, out var resp, bWait: true))
                return resp == IdYes;
            return defaultOnTimeout;
        }

        private static bool PromptLinuxZenity(string title, string message, bool defaultOnTimeout)
        {
            var zenityBin = ResolveFixedBinary("/usr/bin/zenity", "/bin/zenity");
            if (zenityBin == null) return defaultOnTimeout;
            var psi = new ProcessStartInfo { FileName = zenityBin, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--question");
            psi.ArgumentList.Add("--no-markup");
            psi.ArgumentList.Add("--title=" + title);
            psi.ArgumentList.Add("--text=" + message);
            if (_timeoutSeconds > 0)
                psi.ArgumentList.Add("--timeout=" + _timeoutSeconds.ToString(CultureInfo.InvariantCulture));
            using var proc = Process.Start(psi);
            if (proc == null) return defaultOnTimeout;
            proc.WaitForExit(_timeoutSeconds > 0 ? (_timeoutSeconds + 5) * 1000 : 300_000);
            return proc.HasExited && proc.ExitCode == 0;
        }
    }
}
