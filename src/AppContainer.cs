using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TicTack
{
    // Profileless Windows AppContainer launcher (CreateAppContainerToken +
    // DeriveAppContainerSidFromAppContainerName + SeChangeNotifyPrivilege +
    // STARTUPINFOEXW mitigation policies). Zero MpsSvc/ProfSvc dependency.
    internal static class AppContainer
    {
        private const uint SE_GROUP_ENABLED = 0x00000004;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenIsAppContainer = 29;
        private const int SE_FILE_OBJECT = 1;
        private const uint DACL_SECURITY_INFORMATION = 0x00000004;
        private const uint GRANT_ACCESS = 1;
        private const uint SUB_CONTAINERS_AND_OBJECTS_INHERIT = 0x3;
        private const int TRUSTEE_IS_SID = 0;
        private const int TRUSTEE_IS_WELL_KNOWN_GROUP = 5;
        private const uint FILE_GENERIC_READ = 0x00120089;
        private const uint FILE_GENERIC_WRITE = 0x00120116;
        private const uint FILE_GENERIC_EXECUTE = 0x001200A0;
        private const uint FILE_DELETE_CHILD = 0x00000040;
        private const uint DELETE = 0x00010000;
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint STARTF_USESTDHANDLES = 0x00000100;
        private const uint HANDLE_FLAG_INHERIT = 0x00000001;
        private const nuint PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY = 0x00020007;

        // Baseline process mitigation flags matching nvFwd (DEP, SEHOP, HeapTerminate,
        // BottomUp/HighEntropy ASLR, StrictHandleChecks, ExtensionPointDisable,
        // NoRemoteImageLoad, NoLowLabelImageLoad).
        private const ulong MITIGATION_POLICY_0 =
            0x00000001UL | // DEP_ENABLE
            0x00000002UL | // DEP_ATL_THUNK_ENABLE
            0x00000004UL | // SEHOP_ENABLE
            (1UL << 12) |  // HEAP_TERMINATE_ALWAYS_ON
            (1UL << 16) |  // BOTTOM_UP_ASLR_ALWAYS_ON
            (1UL << 20) |  // HIGH_ENTROPY_ASLR_ALWAYS_ON
            (1UL << 24) |  // STRICT_HANDLE_CHECKS_ALWAYS_ON
            (1UL << 32) |  // EXTENSION_POINT_DISABLE_ALWAYS_ON
            (1UL << 52) |  // IMAGE_LOAD_NO_REMOTE_ALWAYS_ON
            (1UL << 56);   // IMAGE_LOAD_NO_LOW_LABEL_ALWAYS_ON

        [StructLayout(LayoutKind.Sequential)]
        private struct SID_IDENTIFIER_AUTHORITY
        {
            public byte b0, b1, b2, b3, b4, b5;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SID_AND_ATTRIBUTES
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_CAPABILITIES
        {
            public IntPtr AppContainerSid;
            public IntPtr Capabilities;
            public uint CapabilityCount;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TRUSTEE_W
        {
            public IntPtr pMultipleTrustee;
            public int MultipleTrusteeOperation;
            public int TrusteeForm;
            public int TrusteeType;
            public IntPtr ptstrName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EXPLICIT_ACCESS_W
        {
            public uint grfAccessPermissions;
            public uint grfAccessMode;
            public uint grfInheritance;
            public TRUSTEE_W Trustee;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOW
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEXW
        {
            public STARTUPINFOW StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        private static extern int DeriveAppContainerSidFromAppContainerName(string pszAppContainerName, out IntPtr ppsidAppContainerSid);

        [DllImport("kernelbase.dll", SetLastError = true)]
        private static extern bool CreateAppContainerToken(IntPtr tokenHandle, ref SECURITY_CAPABILITIES securityCapabilities, out IntPtr tokenOut);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AllocateAndInitializeSid(
            ref SID_IDENTIFIER_AUTHORITY pIdentifierAuthority, byte nSubAuthorityCount,
            uint dwSubAuthority0, uint dwSubAuthority1, uint dwSubAuthority2, uint dwSubAuthority3,
            uint dwSubAuthority4, uint dwSubAuthority5, uint dwSubAuthority6, uint dwSubAuthority7,
            out IntPtr pSid);

        [DllImport("advapi32.dll")]
        private static extern IntPtr FreeSid(IntPtr pSid);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out uint tokenInformation, int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetNamedSecurityInfoW(string pObjectName, int objectType, uint securityInfo, IntPtr ppsidOwner, IntPtr ppsidGroup, out IntPtr ppDacl, IntPtr ppSacl, out IntPtr ppSecurityDescriptor);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint SetEntriesInAclW(uint cCountOfExplicitEntries, ref EXPLICIT_ACCESS_W pListOfExplicitEntries, IntPtr oldAcl, out IntPtr newAcl);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint SetNamedSecurityInfoW(string pObjectName, int objectType, uint securityInfo, IntPtr psidOwner, IntPtr psidGroup, IntPtr pDacl, IntPtr pSacl);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessAsUserW(
            IntPtr hToken, string? lpApplicationName, StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
            uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
            ref STARTUPINFOEXW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref nuint lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, nuint attribute, IntPtr lpValue, nuint cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static string BuildProfileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "TicTack.default";
            var sb = new StringBuilder("TicTack.");
            foreach (char ch in name)
            {
                if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
                    sb.Append(ch);
                else
                    sb.Append('_');
                if (sb.Length >= 64) break;
            }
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

        private static void GrantAcl(string path, IntPtr sid, bool writable)
        {
            if (string.IsNullOrWhiteSpace(path) || sid == IntPtr.Zero) return;
            if (!Directory.Exists(path) && !File.Exists(path)) return;
            if (GetNamedSecurityInfoW(path, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, out var oldDacl, IntPtr.Zero, out var sd) != 0)
                return;
            try
            {
                uint perms = FILE_GENERIC_READ | FILE_GENERIC_EXECUTE;
                if (writable)
                    perms |= FILE_GENERIC_WRITE | FILE_DELETE_CHILD | DELETE;
                var ea = new EXPLICIT_ACCESS_W
                {
                    grfAccessPermissions = perms,
                    grfAccessMode = GRANT_ACCESS,
                    grfInheritance = SUB_CONTAINERS_AND_OBJECTS_INHERIT,
                    Trustee = new TRUSTEE_W
                    {
                        TrusteeForm = TRUSTEE_IS_SID,
                        TrusteeType = TRUSTEE_IS_WELL_KNOWN_GROUP,
                        ptstrName = sid,
                    },
                };
                if (SetEntriesInAclW(1, ref ea, oldDacl, out var newDacl) == 0 && newDacl != IntPtr.Zero)
                {
                    try
                    {
                        _ = SetNamedSecurityInfoW(path, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                            IntPtr.Zero, IntPtr.Zero, newDacl, IntPtr.Zero);
                    }
                    finally
                    {
                        _ = LocalFree(newDacl);
                    }
                }
            }
            finally
            {
                if (sd != IntPtr.Zero) _ = LocalFree(sd);
            }
        }

        public sealed class AppContainerProcess : IDisposable
        {
            public Process Process { get; }
            public StreamReader? Stdout { get; }
            public StreamReader? Stderr { get; }

            public AppContainerProcess(Process process, StreamReader? stdout, StreamReader? stderr)
            {
                Process = process;
                Stdout = stdout;
                Stderr = stderr;
            }

            public void Dispose()
            {
                Stdout?.Dispose();
                Stderr?.Dispose();
                Process.Dispose();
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

        private static IntPtr AllocMitigationAttrList(out IntPtr mitPtr)
        {
            mitPtr = IntPtr.Zero;
            nuint listSize = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref listSize);
            var attrList = Marshal.AllocHGlobal((int)listSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref listSize))
            {
                Marshal.FreeHGlobal(attrList);
                return IntPtr.Zero;
            }
            mitPtr = Marshal.AllocHGlobal(sizeof(ulong));
            Marshal.WriteInt64(mitPtr, unchecked((long)MITIGATION_POLICY_0));
            _ = UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY, mitPtr, (nuint)sizeof(ulong), IntPtr.Zero, IntPtr.Zero);
            return attrList;
        }

        private static AppContainerProcess? SpawnWithMitigations(
            IntPtr acTok, string commandLine, string? workingDir, bool redirect, ILogger? log)
        {
            IntPtr attrList = AllocMitigationAttrList(out var mitPtr);
            if (attrList == IntPtr.Zero) return null;
            IntPtr outR = IntPtr.Zero, outW = IntPtr.Zero, errR = IntPtr.Zero, errW = IntPtr.Zero;
            try
            {
                var si = new STARTUPINFOEXW { lpAttributeList = attrList };
                si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEXW>();
                if (redirect && !SetupPipes(ref si, out outR, out outW, out errR, out errW))
                    return null;

                uint flags = EXTENDED_STARTUPINFO_PRESENT | (redirect ? CREATE_NO_WINDOW : 0);
                if (!CreateProcessAsUserW(acTok, null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, redirect, flags, IntPtr.Zero, workingDir, ref si, out var pi))
                {
                    log?.Debug("AppContainer CreateProcessAsUserW failed (win32 " + Marshal.GetLastWin32Error() + ")");
                    return null;
                }

                _ = CloseHandle(pi.hThread);
                if (outW != IntPtr.Zero) { _ = CloseHandle(outW); outW = IntPtr.Zero; }
                if (errW != IntPtr.Zero) { _ = CloseHandle(errW); errW = IntPtr.Zero; }

                var proc = Process.GetProcessById(pi.dwProcessId);
                _ = CloseHandle(pi.hProcess);
                if (!redirect) return new AppContainerProcess(proc, null, null);

                var outReader = new StreamReader(new FileStream(new SafeFileHandle(outR, ownsHandle: true), FileAccess.Read), Encoding.UTF8);
                var errReader = new StreamReader(new FileStream(new SafeFileHandle(errR, ownsHandle: true), FileAccess.Read), Encoding.UTF8);
                outR = errR = IntPtr.Zero;
                return new AppContainerProcess(proc, outReader, errReader);
            }
            finally
            {
                if (outW != IntPtr.Zero) _ = CloseHandle(outW);
                if (errW != IntPtr.Zero) _ = CloseHandle(errW);
                if (outR != IntPtr.Zero) _ = CloseHandle(outR);
                if (errR != IntPtr.Zero) _ = CloseHandle(errR);
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
                if (mitPtr != IntPtr.Zero) Marshal.FreeHGlobal(mitPtr);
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
            if (DeriveAppContainerSidFromAppContainerName(BuildProfileName(profileName), out var acSid) != 0 || acSid == IntPtr.Zero)
                return null;

            IntPtr acTok = IntPtr.Zero;
            try
            {
                if (readPaths != null) foreach (var p in readPaths) GrantAcl(p, acSid, writable: false);
                if (writePaths != null) foreach (var p in writePaths) GrantAcl(p, acSid, writable: true);
                acTok = CreateToken(acSid, allowNetwork, log);
                return acTok == IntPtr.Zero ? null : SpawnWithMitigations(acTok, commandLine, workingDir, redirect, log);
            }
            catch (Exception ex)
            {
                log?.Debug("AppContainer launch unavailable: " + ex.Message);
                return null;
            }
            finally
            {
                if (acTok != IntPtr.Zero) _ = CloseHandle(acTok);
                _ = FreeSid(acSid);
            }
        }
    }
}
