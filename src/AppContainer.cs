using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using static TicTack.AppContainerNative;

namespace TicTack
{
    // Profileless Windows AppContainer launcher (CreateAppContainerToken +
    // DeriveAppContainerSidFromAppContainerName + SeChangeNotifyPrivilege +
    // STARTUPINFOEXW mitigation policies). Zero MpsSvc/ProfSvc dependency.
    internal static class AppContainer
    {
        public static string BuildProfileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "TicTack.default";
            var hashBytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name));
            var suffix = Convert.ToHexString(hashBytes, 0, 6).ToLowerInvariant();
            var sb = new StringBuilder("TicTack.");
            const int maxPrefix = 64 - 1 - 12; // reserve "." + 12-char hash suffix
            foreach (char ch in name)
            {
                if (sb.Length >= maxPrefix) break;
                if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
                    sb.Append(ch);
                else
                    sb.Append('_');
            }
            sb.Append('.').Append(suffix);
            return sb.ToString();
        }

        public static bool IsCurrentProcessAppContainer()
        {
            if (!OperatingSystem.IsWindows()) return false;
            if (!OpenProcessToken(new IntPtr(-1), TOKEN_QUERY, out var tok)) return false;
            try
            {
                return GetTokenInformation(tok, TokenIsAppContainer, out var isAc, sizeof(uint), out _) && isAc != 0;
            }
            finally
            {
                _ = CloseHandle(tok);
            }
        }

        private static bool ModifyAcl(string path, IntPtr sid, uint accessMode, uint permissions)
        {
            if (string.IsNullOrWhiteSpace(path) || sid == IntPtr.Zero) return false;
            if (!Directory.Exists(path) && !File.Exists(path)) return false;
            if (GetNamedSecurityInfoW(path, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, out var oldDacl, IntPtr.Zero, out var sd) != 0)
                return false;
            try
            {
                var ea = new EXPLICIT_ACCESS_W
                {
                    grfAccessPermissions = permissions,
                    grfAccessMode = accessMode,
                    grfInheritance = accessMode == GRANT_ACCESS ? SUB_CONTAINERS_AND_OBJECTS_INHERIT : 0,
                    Trustee = new TRUSTEE_W
                    {
                        TrusteeForm = TRUSTEE_IS_SID,
                        TrusteeType = TRUSTEE_IS_WELL_KNOWN_GROUP,
                        ptstrName = sid,
                    },
                };
                if (SetEntriesInAclW(1, ref ea, oldDacl, out var newDacl) != 0 || newDacl == IntPtr.Zero)
                    return false;
                try
                {
                    return SetNamedSecurityInfoW(path, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                        IntPtr.Zero, IntPtr.Zero, newDacl, IntPtr.Zero) == 0;
                }
                finally
                {
                    _ = LocalFree(newDacl);
                }
            }
            finally
            {
                if (sd != IntPtr.Zero) _ = LocalFree(sd);
            }
        }

        private static bool GrantAcl(string path, IntPtr sid, bool writable)
        {
            uint perms = FILE_GENERIC_READ | FILE_GENERIC_EXECUTE;
            if (writable)
                perms |= FILE_GENERIC_WRITE | FILE_DELETE_CHILD | DELETE;
            return ModifyAcl(path, sid, GRANT_ACCESS, perms);
        }

        private static void RevokeAcl(string path, IntPtr sid) =>
            _ = ModifyAcl(path, sid, REVOKE_ACCESS, 0);

        public sealed class AppContainerProcess : IDisposable
        {
            private readonly IntPtr _processHandle;
            private bool _disposed;
            public int Id { get; }
            public IntPtr Handle => _processHandle;
            public StreamReader? Stdout { get; }
            public StreamReader? Stderr { get; }
            internal string? ProfileName { get; init; }
            internal List<string>? GrantedPaths { get; init; }

            private bool HasLiveHandle => _processHandle != IntPtr.Zero && OperatingSystem.IsWindows();

            public AppContainerProcess(int processId, StreamReader? stdout, StreamReader? stderr, IntPtr processHandle)
            {
                Id = processId;
                Stdout = stdout;
                Stderr = stderr;
                _processHandle = processHandle;
            }

            public void SetLowPriority()
            {
                if (HasLiveHandle) _ = SetPriorityClass(_processHandle, IDLE_PRIORITY_CLASS);
            }

            public void WaitForExit()
            {
                if (HasLiveHandle) _ = WaitForSingleObject(_processHandle, INFINITE);
            }

            public Task WaitForExitAsync(CancellationToken ct)
            {
                if (_processHandle == IntPtr.Zero || !OperatingSystem.IsWindows())
                    return Task.CompletedTask;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var waitEvt = new ManualResetEvent(false)
                {
                    SafeWaitHandle = new SafeWaitHandle(_processHandle, ownsHandle: false)
                };
                RegisteredWaitHandle? regWait = null;
                CancellationTokenRegistration ctReg = default;
                regWait = ThreadPool.RegisterWaitForSingleObject(
                    waitEvt,
                    (_, _) =>
                    {
                        ctReg.Dispose();
                        waitEvt.Dispose();
                        tcs.TrySetResult();
                    },
                    null,
                    Timeout.Infinite,
                    executeOnlyOnce: true);
                ctReg = ct.Register(() =>
                {
                    regWait?.Unregister(null);
                    waitEvt.Dispose();
                    tcs.TrySetCanceled(ct);
                });
                return tcs.Task;
            }

            public void Kill()
            {
                if (HasLiveHandle) _ = TerminateProcess(_processHandle, 1);
            }

            public int GetExitCode()
            {
                if (HasLiveHandle && GetExitCodeProcess(_processHandle, out var code))
                    return unchecked((int)code);
                return -1;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                Stdout?.Dispose();
                Stderr?.Dispose();
                if (HasLiveHandle)
                    _ = CloseHandle(_processHandle);
                if (ProfileName != null && GrantedPaths is { Count: > 0 } && OperatingSystem.IsWindows())
                {
                    if (DeriveAppContainerSidFromAppContainerName(ProfileName, out var sid) == 0 && sid != IntPtr.Zero)
                    {
                        try
                        {
                            foreach (var p in GrantedPaths)
                                RevokeAcl(p, sid);
                        }
                        finally { _ = FreeSid(sid); }
                    }
                }
            }
        }

        private static IntPtr CreateToken(IntPtr acSid, bool allowNetwork, ILogger? log)
        {
            var capSids = new List<IntPtr>();
            IntPtr capsBuf = IntPtr.Zero;
            try
            {
                if (allowNetwork)
                {
                    var appAuth = new SID_IDENTIFIER_AUTHORITY { b5 = 15 };
                    // S-1-15-3-1 (internetClient) + S-1-15-3-3 (privateNetworkClientServer)
                    if (AllocateAndInitializeSid(ref appAuth, 2, 3, 1, 0, 0, 0, 0, 0, 0, out var inetSid))
                        capSids.Add(inetSid);
                    if (AllocateAndInitializeSid(ref appAuth, 2, 3, 3, 0, 0, 0, 0, 0, 0, out var privSid))
                        capSids.Add(privSid);
                }

                int saaSize = Marshal.SizeOf<SID_AND_ATTRIBUTES>();
                if (capSids.Count > 0)
                {
                    capsBuf = Marshal.AllocHGlobal(saaSize * capSids.Count);
                    for (int i = 0; i < capSids.Count; i++)
                    {
                        var saa = new SID_AND_ATTRIBUTES { Sid = capSids[i], Attributes = SE_GROUP_ENABLED };
                        Marshal.StructureToPtr(saa, IntPtr.Add(capsBuf, i * saaSize), false);
                    }
                }

                var sc = new SECURITY_CAPABILITIES { AppContainerSid = acSid, Capabilities = capsBuf, CapabilityCount = (uint)capSids.Count };
                if (!CreateAppContainerToken(IntPtr.Zero, ref sc, out var acTok) || acTok == IntPtr.Zero)
                {
                    log?.Debug("AppContainer CreateAppContainerToken failed (win32 " + Marshal.GetLastWin32Error() + ")");
                    return IntPtr.Zero;
                }

                if (LookupPrivilegeValueW(null, "SeChangeNotifyPrivilege", out var luid))
                {
                    var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                    _ = AdjustTokenPrivileges(acTok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
                return acTok;
            }
            finally
            {
                if (capsBuf != IntPtr.Zero) Marshal.FreeHGlobal(capsBuf);
                foreach (var c in capSids) _ = FreeSid(c);
            }
        }

        private static bool SetupPipes(ref STARTUPINFOEXW si, out IntPtr outR, out IntPtr outW, out IntPtr errR, out IntPtr errW)
        {
            outR = outW = errR = errW = IntPtr.Zero;
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
            if (!CreatePipe(out outR, out outW, ref sa, 0) || !CreatePipe(out errR, out errW, ref sa, 0))
                return false;
            _ = SetHandleInformation(outR, HANDLE_FLAG_INHERIT, 0);
            _ = SetHandleInformation(errR, HANDLE_FLAG_INHERIT, 0);
            si.StartupInfo.dwFlags = (int)STARTF_USESTDHANDLES;
            si.StartupInfo.hStdOutput = outW;
            si.StartupInfo.hStdError = errW;
            return true;
        }

        private static IntPtr AllocAttrList(IntPtr[]? inheritedHandles, out IntPtr mitPtr, out IntPtr handlesPtr)
        {
            mitPtr = IntPtr.Zero;
            handlesPtr = IntPtr.Zero;
            int count = inheritedHandles is { Length: > 0 } ? 2 : 1;
            nuint listSize = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref listSize);
            if (listSize == 0) return IntPtr.Zero;
            var attrList = Marshal.AllocHGlobal((int)listSize);
            if (!InitializeProcThreadAttributeList(attrList, count, 0, ref listSize))
            {
                Marshal.FreeHGlobal(attrList);
                return IntPtr.Zero;
            }
            mitPtr = Marshal.AllocHGlobal(sizeof(ulong));
            Marshal.WriteInt64(mitPtr, unchecked((long)MITIGATION_POLICY_0));
            if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY, mitPtr, (nuint)sizeof(ulong), IntPtr.Zero, IntPtr.Zero))
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
                Marshal.FreeHGlobal(mitPtr);
                mitPtr = IntPtr.Zero;
                return IntPtr.Zero;
            }
            if (inheritedHandles is { Length: > 0 })
            {
                int bytes = IntPtr.Size * inheritedHandles.Length;
                handlesPtr = Marshal.AllocHGlobal(bytes);
                for (int i = 0; i < inheritedHandles.Length; i++)
                    Marshal.WriteIntPtr(handlesPtr, i * IntPtr.Size, inheritedHandles[i]);
                if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handlesPtr, (nuint)bytes, IntPtr.Zero, IntPtr.Zero))
                {
                    DeleteProcThreadAttributeList(attrList);
                    Marshal.FreeHGlobal(attrList);
                    Marshal.FreeHGlobal(mitPtr);
                    Marshal.FreeHGlobal(handlesPtr);
                    mitPtr = IntPtr.Zero;
                    handlesPtr = IntPtr.Zero;
                    return IntPtr.Zero;
                }
            }
            return attrList;
        }

        private readonly record struct SpawnContext(
            IntPtr Token, string CommandLine, string? WorkingDir, bool Redirect, string ProfileName, List<string> GrantedPaths);

        private static AppContainerProcess? SpawnWithMitigations(in SpawnContext ctx, ILogger? log)
        {
            IntPtr outR = IntPtr.Zero, outW = IntPtr.Zero, errR = IntPtr.Zero, errW = IntPtr.Zero;
            IntPtr attrList = IntPtr.Zero, mitPtr = IntPtr.Zero, handlesPtr = IntPtr.Zero;
            try
            {
                var si = new STARTUPINFOEXW();
                si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEXW>();
                IntPtr[]? inherited = null;
                if (ctx.Redirect)
                {
                    if (!SetupPipes(ref si, out outR, out outW, out errR, out errW)) return null;
                    inherited = new[] { outW, errW };
                }

                attrList = AllocAttrList(inherited, out mitPtr, out handlesPtr);
                if (attrList == IntPtr.Zero) return null;
                si.lpAttributeList = attrList;

                uint flags = EXTENDED_STARTUPINFO_PRESENT | (ctx.Redirect ? CREATE_NO_WINDOW : 0);
                if (!CreateProcessAsUserW(ctx.Token, null, (ctx.CommandLine + '\0').ToCharArray(), IntPtr.Zero, IntPtr.Zero, ctx.Redirect, flags, IntPtr.Zero, ctx.WorkingDir, ref si, out var pi))
                {
                    log?.Debug("AppContainer CreateProcessAsUserW failed (win32 " + Marshal.GetLastWin32Error() + ")");
                    return null;
                }

                _ = CloseHandle(pi.hThread);
                if (outW != IntPtr.Zero) { _ = CloseHandle(outW); outW = IntPtr.Zero; }
                if (errW != IntPtr.Zero) { _ = CloseHandle(errW); errW = IntPtr.Zero; }

                if (!ctx.Redirect)
                    return new AppContainerProcess(pi.dwProcessId, null, null, pi.hProcess) { ProfileName = ctx.ProfileName, GrantedPaths = ctx.GrantedPaths };

                var outReader = new StreamReader(new FileStream(new SafeFileHandle(outR, ownsHandle: true), FileAccess.Read), Encoding.UTF8);
                var errReader = new StreamReader(new FileStream(new SafeFileHandle(errR, ownsHandle: true), FileAccess.Read), Encoding.UTF8);
                outR = errR = IntPtr.Zero;
                return new AppContainerProcess(pi.dwProcessId, outReader, errReader, pi.hProcess) { ProfileName = ctx.ProfileName, GrantedPaths = ctx.GrantedPaths };
            }
            finally
            {
                ClosePipeHandles(outW, errW, outR, errR, attrList, mitPtr, handlesPtr);
            }
        }

        private static void ClosePipeHandles(IntPtr outW, IntPtr errW, IntPtr outR, IntPtr errR, IntPtr attrList, IntPtr mitPtr, IntPtr handlesPtr)
        {
            if (outW != IntPtr.Zero) _ = CloseHandle(outW);
            if (errW != IntPtr.Zero) _ = CloseHandle(errW);
            if (outR != IntPtr.Zero) _ = CloseHandle(outR);
            if (errR != IntPtr.Zero) _ = CloseHandle(errR);
            if (attrList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
            if (mitPtr != IntPtr.Zero) Marshal.FreeHGlobal(mitPtr);
            if (handlesPtr != IntPtr.Zero) Marshal.FreeHGlobal(handlesPtr);
        }

        private static void GrantAllPaths(IReadOnlyList<string>? paths, IntPtr acSid, bool writable, List<string> granted)
        {
            if (paths == null) return;
            foreach (var p in paths)
            {
                if (GrantAcl(p, acSid, writable)) granted.Add(p);
            }
        }

        public static AppContainerProcess? TryStart(
            string profileName,
            string commandLine,
            string? workingDir,
            IReadOnlyList<string>? readPaths,
            IReadOnlyList<string>? writePaths,
            bool allowNetwork,
            bool redirect,
            ILogger? log = null)
        {
            if (!OperatingSystem.IsWindows()) return null;
            var resolvedProfile = BuildProfileName(profileName);
            if (DeriveAppContainerSidFromAppContainerName(resolvedProfile, out var acSid) != 0 || acSid == IntPtr.Zero)
                return null;

            IntPtr acTok = IntPtr.Zero;
            var granted = new List<string>();
            AppContainerProcess? result = null;
            try
            {
                acTok = CreateToken(acSid, allowNetwork, log);
                if (acTok == IntPtr.Zero) return null;
                GrantAllPaths(readPaths, acSid, writable: false, granted);
                GrantAllPaths(writePaths, acSid, writable: true, granted);
                result = SpawnWithMitigations(new SpawnContext(acTok, commandLine, workingDir, redirect, resolvedProfile, granted), log);
                return result;
            }
            catch (Exception ex)
            {
                log?.Debug("AppContainer launch unavailable: " + ex.Message);
                return null;
            }
            finally
            {
                if (result == null)
                {
                    foreach (var p in granted) RevokeAcl(p, acSid);
                }
                if (acTok != IntPtr.Zero) _ = CloseHandle(acTok);
                _ = FreeSid(acSid);
            }
        }
    }
}
