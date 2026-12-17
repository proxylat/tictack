using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TicTack
{
    // One owner for the cmd.exe /c vs /bin/sh -c launch, the 10-minute kill,
    // the whole-tree kill, and concurrent pipe draining. Redirected pipes must
    // be drained while waiting or a verbose child deadlocks on a full buffer.
    internal static class ProcessRunner
    {
        public const int TimeoutMs = 600000;

        // argv-safe quote for a path embedded in a command string: the child
        // parses with CommandLineToArgvW rules, where \" is an escaped quote
        // — so a backslash-terminated path (a drive root like "S:\") must
        // double it or the closing quote is eaten (dism then reports
        // "missing a required servicing command" — VM-proven). Use for every
        // quoted path arg; harmless when no trailing slash is present.
        public static string QuoteArg(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return "\"" + value + (value.EndsWith('\\') ? "\\" : "") + "\"";
        }

        public static ProcessStartInfo CreateStartInfo(string command, string workingDir, bool redirect)
        {
            var psi = new ProcessStartInfo
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = redirect,
                RedirectStandardOutput = redirect,
                RedirectStandardError = redirect
            };
            if (OperatingSystem.IsWindows())
            {
                psi.FileName = "cmd.exe";
                psi.Arguments = "/c " + command;
            }
            else
            {
                psi.FileName = "/bin/sh";
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
            }
            return psi;
        }

        internal static string[]? AppContainerWritePaths(string workingDir, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return null;
            try
            {
                var fullWork = Path.GetFullPath(workingDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                // Never grant an AppContainer write/delete ACLs on the service binary directory or an ancestor of it.
                if (string.Equals(fullWork, fullBase, cmp)
                    || fullBase.StartsWith(fullWork + Path.DirectorySeparatorChar, cmp))
                    return null;
                return new[] { workingDir };
            }
            catch { return null; }
        }

        private static (Process? Proc, AppContainer.AppContainerProcess? Ac) StartChild(
            string command, string workingDir, bool redirect, bool useAppContainer, string? sandboxName)
        {
            if (useAppContainer)
            {
                var readPaths = string.IsNullOrWhiteSpace(workingDir) ? null : new[] { workingDir };
                var writePaths = AppContainerWritePaths(workingDir, AppDomain.CurrentDomain.BaseDirectory);
                var ac = AppContainer.TryStart(
                    sandboxName ?? "job",
                    "cmd.exe /c " + command,
                    workingDir,
                    readPaths,
                    writePaths,
                    allowNetwork: true,
                    redirect: redirect);
                // Fail closed when AppContainer isolation was explicitly requested.
                return ac != null ? (ac.Process, ac) : (null, null);
            }
            return (Process.Start(CreateStartInfo(command, workingDir, redirect)), null);
        }

        public static ProcessStartInfo CreateDirectStartInfo(string fileName, IReadOnlyList<string> args, string workingDir, bool redirect)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = redirect,
                RedirectStandardOutput = redirect,
                RedirectStandardError = redirect
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
            return psi;
        }

        // Splits a CommandLineToArgvW-style argument string (matching QuoteArg)
        // into argv tokens so legacy string-typed runners can avoid a shell.
        public static IReadOnlyList<string> SplitArgs(string arguments)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(arguments)) return result;
            var cur = new StringBuilder();
            bool inQuotes = false;
            bool hasToken = false;
            int i = 0;
            while (i < arguments.Length)
            {
                char c = arguments[i];
                if (!inQuotes && char.IsWhiteSpace(c))
                {
                    if (hasToken)
                    {
                        result.Add(cur.ToString());
                        cur.Clear();
                        hasToken = false;
                    }
                    i++;
                    continue;
                }
                hasToken = true;
                if (c == '\\')
                {
                    int bs = 0;
                    while (i < arguments.Length && arguments[i] == '\\') { bs++; i++; }
                    if (i < arguments.Length && arguments[i] == '"')
                    {
                        cur.Append('\\', bs / 2);
                        if ((bs & 1) == 0) inQuotes = !inQuotes;
                        else cur.Append('"');
                        i++;
                    }
                    else
                    {
                        cur.Append('\\', bs);
                    }
                    continue;
                }
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    i++;
                    continue;
                }
                cur.Append(c);
                i++;
            }
            if (hasToken)
                result.Add(cur.ToString());
            return result;
        }

        public static Task<(int ExitCode, string Stdout, string Stderr, bool TimedOut)> RunDirectAsync(
            string fileName, IReadOnlyList<string> args, string workingDir, bool redirect, int timeoutMs = TimeoutMs,
            CancellationToken ct = default)
        {
            var p = Process.Start(CreateDirectStartInfo(fileName, args, workingDir, redirect));
            if (p == null)
                return Task.FromResult((-1, string.Empty, string.Empty, false));
            return WaitAndDrainAsync(p, null, redirect, timeoutMs, lowPriority: false, IntPtr.Zero, ct);
        }

        public static Task<(int ExitCode, string Stdout, string Stderr, bool TimedOut)> RunAsync(
            string command, string workingDir, bool redirect, int timeoutMs = TimeoutMs,
            bool lowPriority = false, bool sandbox = false, string? sandboxLevel = null, string? sandboxName = null,
            CancellationToken ct = default)
        {
            bool useAppContainer = OperatingSystem.IsWindows()
                && string.Equals(sandboxLevel, "appcontainer", StringComparison.OrdinalIgnoreCase);
            var (p, acProc) = StartChild(command, workingDir, redirect, useAppContainer, sandboxName);
            if (p == null) return Task.FromResult((-1, string.Empty, string.Empty, false));

            var childJob = (sandbox || useAppContainer) ? ChildJobSandbox.Assign(p) : IntPtr.Zero;
            return WaitAndDrainAsync(p, acProc, redirect, timeoutMs, lowPriority, childJob, ct);
        }

        private static async Task<(int ExitCode, string Stdout, string Stderr, bool TimedOut)> WaitAndDrainAsync(
            Process p, AppContainer.AppContainerProcess? acProc, bool redirect, int timeoutMs,
            bool lowPriority, IntPtr childJob, CancellationToken ct)
        {
            try
            {
                if (lowPriority)
                {
                    try { p.PriorityClass = ProcessPriorityClass.Idle; } catch { }
                }

                Task<string>? stdout = null, stderr = null;
                if (redirect)
                {
                    stdout = (acProc?.Stdout ?? p.StandardOutput).ReadToEndAsync(ct);
                    stderr = (acProc?.Stderr ?? p.StandardError).ReadToEndAsync(ct);
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(timeoutMs);
                try
                {
                    await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    if (stdout != null) await DrainAsync(stdout).ConfigureAwait(false);
                    if (stderr != null) await DrainAsync(stderr).ConfigureAwait(false);
                    return (-1, string.Empty, string.Empty, true);
                }

                var outText = stdout != null ? await DrainAsync(stdout).ConfigureAwait(false) : string.Empty;
                var errText = stderr != null ? await DrainAsync(stderr).ConfigureAwait(false) : string.Empty;
                return (p.ExitCode, outText, errText, false);
            }
            finally
            {
                ChildJobSandbox.Close(childJob);
                if (acProc != null) acProc.Dispose();
                else p.Dispose();
            }
        }

        private static async Task<string> DrainAsync(Task<string> read)
        {
            try { return await read.ConfigureAwait(false); }
            catch { return string.Empty; }
        }

        private static class ChildJobSandbox
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                public long PerProcessUserTimeLimit;
                public long PerJobUserTimeLimit;
                public uint LimitFlags;
                public nuint MinimumWorkingSetSize;
                public nuint MaximumWorkingSetSize;
                public uint ActiveProcessLimit;
                public nuint Affinity;
                public uint PriorityClass;
                public uint SchedulingClass;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct IO_COUNTERS
            {
                public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
                public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
                public IO_COUNTERS IoInfo;
                public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_BASIC_UI_RESTRICTIONS { public uint UIRestrictionsClass; }

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int cb);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_BASIC_UI_RESTRICTIONS info, int cb);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool CloseHandle(IntPtr hObject);

            public static IntPtr Assign(Process proc)
            {
                if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
                try
                {
                    var job = CreateJobObjectW(IntPtr.Zero, null);
                    if (job == IntPtr.Zero) return IntPtr.Zero;
                    var ex = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    ex.BasicLimitInformation.LimitFlags = 0x2000; // KILL_ON_JOB_CLOSE
                    _ = SetInformationJobObject(job, 9, ref ex, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
                    var ui = new JOBOBJECT_BASIC_UI_RESTRICTIONS { UIRestrictionsClass = 0xFF };
                    _ = SetInformationJobObject(job, 4, ref ui, Marshal.SizeOf<JOBOBJECT_BASIC_UI_RESTRICTIONS>());
                    _ = AssignProcessToJobObject(job, proc.Handle);
                    return job;
                }
                catch { return IntPtr.Zero; }
            }

            public static void Close(IntPtr job)
            {
                if (job != IntPtr.Zero && OperatingSystem.IsWindows())
                    _ = CloseHandle(job);
            }
        }
    }
}
