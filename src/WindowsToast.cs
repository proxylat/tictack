using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace TicTack
{
    internal static class WindowsToast
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatus(IntPtr hService, out ServiceStatus lpServiceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
        {
            public uint dwServiceType, dwCurrentState, dwControlsAccepted;
            public uint dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
        }

        internal static string EscapeXml(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length);
            foreach (var ch in s)
            {
                if (ch < 0x20 && ch != '\t' && ch != '\n' && ch != '\r') continue;
                sb.Append(ch switch
                {
                    '&' => "&amp;",
                    '<' => "&lt;",
                    '>' => "&gt;",
                    '"' => "&quot;",
                    '\'' => "&apos;",
                    _ => ch.ToString(),
                });
            }
            return sb.ToString();
        }

        private static bool IsWpnServiceRunning()
        {
            if (!OperatingSystem.IsWindows()) return false;
            var scm = OpenSCManagerW(null, null, 0x0001);
            if (scm == IntPtr.Zero) return false;
            try
            {
                var svc = OpenServiceW(scm, "WpnService", 0x0004);
                if (svc == IntPtr.Zero) return false;
                try { return QueryServiceStatus(svc, out var st) && st.dwCurrentState == 4; }
                finally { CloseServiceHandle(svc); }
            }
            catch { return false; }
            finally { CloseServiceHandle(scm); }
        }

        internal static ProcessStartInfo CreateToastStartInfo(string title, string message, int timeoutSeconds)
        {
            var xml = $"<toast><visual><binding template='ToastText02'><text id='1'>{EscapeXml(title)}</text><text id='2'>{EscapeXml(message)}</text></binding></visual></toast>";
            var exp = timeoutSeconds > 0
                ? $"$t.ExpirationTime = [DateTimeOffset]::Now.AddSeconds({timeoutSeconds});"
                : string.Empty;
            var script =
                "$reg = 'HKCU:\\Software\\Classes\\AppUserModelId\\TicTack';" +
                "if (-not (Test-Path $reg)) { New-Item -Path $reg -Force | Out-Null; Set-ItemProperty -Path $reg -Name DisplayName -Value 'TicTack' };" +
                "[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null;" +
                "[Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null;" +
                "$x = New-Object Windows.Data.Xml.Dom.XmlDocument;" +
                "$x.LoadXml($env:TICTACK_TOAST_XML);" +
                "$t = New-Object Windows.UI.Notifications.ToastNotification $x;" +
                exp +
                "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('TicTack').Show($t);";
            var psExe = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
                : "powershell.exe";
            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            psi.Environment["TICTACK_TOAST_XML"] = xml;
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(script);
            return psi;
        }

        internal static bool TrySend(string title, string message, int timeoutSeconds)
        {
            if (!IsWpnServiceRunning()) return false;
            try
            {
                using var proc = Process.Start(CreateToastStartInfo(title, message, timeoutSeconds));
                if (proc == null) return false;
                var drainOut = proc.StandardOutput.ReadToEndAsync();
                var drainErr = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(5000))
                {
                    try { proc.Kill(entireProcessTree: true); }
                    catch (Exception ex) { Trace.TraceWarning("Toast process kill failed: " + ex.Message); }
                    return false;
                }
                _ = Task.WhenAll(drainOut, drainErr).Wait(500);
                return proc.ExitCode == 0;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Toast dispatch failed: " + ex.Message);
                return false;
            }
        }
    }
}
