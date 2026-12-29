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
        // Formats a single argument for Windows CommandLineToArgvW parsing:
        // doubles every backslash preceding '"' or end-of-string and escapes
        // embedded '"' as '\"'.
        public static string QuoteArg(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0)
                sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        internal static string CmdExePath =>
            OperatingSystem.IsWindows()
                ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
                : "cmd.exe";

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
                psi.FileName = CmdExePath;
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
                var fullWork = PathGuard.CanonicalizeDir(workingDir);
                var fullBase = PathGuard.CanonicalizeDir(baseDir);
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                // Never grant an AppContainer write/delete ACLs on the service binary directory,
                // an ancestor of it, or a subdirectory inside it.
                if (string.Equals(fullWork, fullBase, cmp)
                    || fullBase.StartsWith(fullWork + Path.DirectorySeparatorChar, cmp)
                    || fullWork.StartsWith(fullBase + Path.DirectorySeparatorChar, cmp))
                    return null;
                return new[] { fullWork };
            }
            catch { return null; }
        }

        private static (Process? Proc, AppContainer.AppContainerProcess? Ac) StartChild(
            string command, string workingDir, bool redirect, bool useAppContainer, string? sandboxName, bool allowNetwork = false)
        {
            if (useAppContainer)
            {
                var readPaths = string.IsNullOrWhiteSpace(workingDir) ? null : new[] { workingDir };
                var writePaths = AppContainerWritePaths(workingDir, AppDomain.CurrentDomain.BaseDirectory);
                var ac = AppContainer.TryStart(
                    sandboxName ?? "job",
                    QuoteArg(CmdExePath) + " /c " + command,
                    workingDir,
                    readPaths,
                    writePaths,
                    allowNetwork: allowNetwork,
                    redirect: redirect);
                // Fail closed when AppContainer isolation was explicitly requested.
                return (null, ac);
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
            if (p == null && acProc == null) return Task.FromResult((-1, string.Empty, string.Empty, false));

            var childJob = (sandbox || useAppContainer)
                ? ChildJobSandbox.Assign(acProc != null ? acProc.Handle : p!.Handle)
                : IntPtr.Zero;
            return WaitAndDrainAsync(p, acProc, redirect, timeoutMs, lowPriority, childJob, ct);
        }

        private const int MaxCapturedChars = 16 * 1024 * 1024;
        private static readonly TimeSpan PostKillDrainTimeout = TimeSpan.FromSeconds(2);

        private static void SetChildLowPriority(Process? p, AppContainer.AppContainerProcess? acProc)
        {
            try
            {
                if (acProc != null) acProc.SetLowPriority();
                else if (p != null) p.PriorityClass = ProcessPriorityClass.Idle;
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static void KillChild(Process? p, AppContainer.AppContainerProcess? acProc)
        {
            try
            {
                if (acProc != null) acProc.Kill();
                else p?.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static async Task<(int ExitCode, string Stdout, string Stderr, bool TimedOut)> WaitAndDrainAsync(
            Process? p, AppContainer.AppContainerProcess? acProc, bool redirect, int timeoutMs,
            bool lowPriority, IntPtr childJob, CancellationToken ct)
        {
            try
            {
                if (lowPriority) SetChildLowPriority(p, acProc);

                var stdout = redirect ? ReadCappedAsync(acProc?.Stdout ?? p!.StandardOutput, MaxCapturedChars, ct) : null;
                var stderr = redirect ? ReadCappedAsync(acProc?.Stderr ?? p!.StandardError, MaxCapturedChars, ct) : null;

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(timeoutMs);
                try
                {
                    var waitTask = acProc != null ? acProc.WaitForExitAsync(timeout.Token) : p!.WaitForExitAsync(timeout.Token);
                    await waitTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    KillChild(p, acProc);
                    if (stdout != null) await DrainBoundedAsync(stdout, PostKillDrainTimeout).ConfigureAwait(false);
                    if (stderr != null) await DrainBoundedAsync(stderr, PostKillDrainTimeout).ConfigureAwait(false);
                    return (-1, string.Empty, string.Empty, true);
                }

                var outText = stdout != null ? await DrainBoundedAsync(stdout, PostKillDrainTimeout).ConfigureAwait(false) : string.Empty;
                var errText = stderr != null ? await DrainBoundedAsync(stderr, PostKillDrainTimeout).ConfigureAwait(false) : string.Empty;
                var exitCode = acProc != null ? acProc.GetExitCode() : p!.ExitCode;
                return (exitCode, outText, errText, false);
            }
            finally
            {
                ChildJobSandbox.Close(childJob);
                if (acProc != null) acProc.Dispose();
                else p?.Dispose();
            }
        }

        internal static async Task<string> ReadCappedAsync(StreamReader reader, int maxChars, CancellationToken ct)
        {
            var sb = new StringBuilder();
            var buf = new char[4096];
            bool truncated = false;
            int n;
            while ((n = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                int remaining = maxChars - sb.Length;
                if (remaining > 0)
                    sb.Append(buf, 0, Math.Min(n, remaining));
                else
                    truncated = true;
            }
            if (truncated)
                sb.Append("\n[output truncated]");
            return sb.ToString();
        }

        private static async Task<string> DrainBoundedAsync(Task<string> read, TimeSpan limit)
        {
            try
            {
                return await read.WaitAsync(limit).ConfigureAwait(false);
            }
            catch { return string.Empty; }
        }
    }
}
