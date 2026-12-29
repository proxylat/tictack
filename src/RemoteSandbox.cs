using System;
using System.Runtime.InteropServices;

namespace TicTack
{
    internal static class RemoteSandbox
    {
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
        private const int TokenIntegrityLevel = 25;
        private const uint SE_GROUP_INTEGRITY = 0x00000020;
        private const uint SECURITY_MANDATORY_LOW_RID = 0x00001000;

        private const int PR_SET_NO_NEW_PRIVS = 38;
        private const int RLIMIT_NPROC = 6;
        private const int SYS_landlock_create_ruleset = 444;
        private const int SYS_landlock_add_rule = 445;
        private const int SYS_landlock_restrict_self = 446;
        private const uint LANDLOCK_RULE_PATH_BENEATH = 1;
        private const ulong LANDLOCK_ACCESS_FS_READ_FILE = 1UL << 2;
        private const ulong LANDLOCK_ACCESS_FS_READ_DIR = 1UL << 3;
        private const ulong LANDLOCK_ACCESS_FS_EXECUTE = 1UL << 0;
        private const ulong LANDLOCK_ACCESS_FS_WRITE_FILE = 1UL << 1;
        private const ulong LANDLOCK_ACCESS_FS_REMOVE_DIR = 1UL << 4;
        private const ulong LANDLOCK_ACCESS_FS_REMOVE_FILE = 1UL << 5;
        private const ulong LANDLOCK_ACCESS_FS_MAKE_CHAR = 1UL << 6;
        private const ulong LANDLOCK_ACCESS_FS_MAKE_DIR = 1UL << 7;
        private const ulong LANDLOCK_ACCESS_FS_MAKE_REG = 1UL << 8;
        private const ulong LANDLOCK_ACCESS_FS_MAKE_SOCK = 1UL << 9;
        private const ulong LANDLOCK_ACCESS_FS_MAKE_FIFO = 1UL << 10;
        private const ulong LANDLOCK_ACCESS_FS_MAKE_BLOCK = 1UL << 11;
        private const ulong LANDLOCK_ACCESS_FS_MAKE_SYM = 1UL << 12;
        private const int O_PATH = 0x200000;
        private const int O_CLOEXEC = 0x80000;

        [StructLayout(LayoutKind.Sequential)]
        private struct LandlockRulesetAttr
        {
            public ulong HandledAccessFs;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct LandlockPathBeneathAttr
        {
            public ulong AllowedAccess;
            public int ParentFd;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RLimit
        {
            public ulong RlimCur;
            public ulong RlimMax;
        }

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
        private struct TOKEN_MANDATORY_LABEL
        {
            public SID_AND_ATTRIBUTES Label;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AllocateAndInitializeSid(
            ref SID_IDENTIFIER_AUTHORITY pIdentifierAuthority, byte nSubAuthorityCount,
            uint dwSubAuthority0, uint dwSubAuthority1, uint dwSubAuthority2, uint dwSubAuthority3,
            uint dwSubAuthority4, uint dwSubAuthority5, uint dwSubAuthority6, uint dwSubAuthority7,
            out IntPtr pSid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern IntPtr FreeSid(IntPtr pSid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern int GetLengthSid(IntPtr pSid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, ref TOKEN_MANDATORY_LABEL tokenInformation, int tokenInformationLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, IntPtr newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("libc", SetLastError = true)]
        private static extern int prctl(int option, ulong arg2, ulong arg3, ulong arg4, ulong arg5);

        [DllImport("libc", SetLastError = true)]
        private static extern int setrlimit(int resource, ref RLimit rlim);

        [DllImport("libc", SetLastError = true)]
        private static extern long syscall(long number, IntPtr a1, nuint a2, uint a3);

        [DllImport("libc", SetLastError = true)]
        private static extern long syscall(long number, int fd, uint ruleType, IntPtr attr, uint flags);

        [DllImport("libc", SetLastError = true)]
        private static extern long syscall(long number, int fd, uint flags);

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern int open(string pathname, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);

        public static bool Apply(ILogger log, string? rootPath = null, string sandboxLevel = "low")
        {
            ProcessHardening.Apply(log, blockChildProcesses: true);
            if (OperatingSystem.IsWindows())
                return ApplyWindows(log, sandboxLevel);
            if (OperatingSystem.IsLinux())
                return ApplyLinux(log, rootPath);
            return true;
        }

        private static bool ApplyWindows(ILogger log, string sandboxLevel)
        {
            try
            {
                var currentProc = new IntPtr(-1); // GetCurrentProcess() pseudo-handle: valid even after lowering integrity.
                uint access = TOKEN_ADJUST_PRIVILEGES | TOKEN_ADJUST_DEFAULT;
                if (!OpenProcessToken(currentProc, access, out var tok))
                    throw new InvalidOperationException("OpenProcessToken failed (win32 " + Marshal.GetLastWin32Error() + ")");

                bool integrityOk;
                try
                {
                    if (!AdjustTokenPrivileges(tok, true, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero)
                        || Marshal.GetLastWin32Error() != 0)
                    {
                        throw new InvalidOperationException("AdjustTokenPrivileges failed (win32 " + Marshal.GetLastWin32Error() + ")");
                    }
                    // Always lower integrity to Low (including "restricted" level) so the token never stays at Medium/High/SYSTEM.
                    integrityOk = ApplyLowIntegrity(tok, log);
                }
                finally
                {
                    CloseHandle(tok);
                }

                var job = ChildJobSandbox.Assign(currentProc, activeProcessLimit: 1);
                if (job == IntPtr.Zero)
                    throw new InvalidOperationException("JobObject sandbox assignment failed.");
                log.Info($"Remote agent Windows sandbox applied (level={sandboxLevel}, low-integrity, privileges stripped, JobObject active-process=1).");
                return integrityOk;
            }
            catch (Exception ex)
            {
                log.Warn("Remote agent Windows sandbox partial: " + ex.Message);
                return false;
            }
        }

        private static bool ApplyLowIntegrity(IntPtr token, ILogger log)
        {
            var auth = new SID_IDENTIFIER_AUTHORITY { b5 = 16 }; // SECURITY_MANDATORY_LABEL_AUTHORITY
            if (!AllocateAndInitializeSid(ref auth, 1, SECURITY_MANDATORY_LOW_RID, 0, 0, 0, 0, 0, 0, 0, out var sid))
            {
                log.Warn("Low integrity SID allocation failed (win32 " + Marshal.GetLastWin32Error() + ")");
                return false;
            }
            try
            {
                var tml = new TOKEN_MANDATORY_LABEL
                {
                    Label = new SID_AND_ATTRIBUTES { Sid = sid, Attributes = SE_GROUP_INTEGRITY }
                };
                int len = Marshal.SizeOf<TOKEN_MANDATORY_LABEL>() + GetLengthSid(sid);
                if (!SetTokenInformation(token, TokenIntegrityLevel, ref tml, len))
                {
                    log.Warn("Low integrity level apply skipped (win32 " + Marshal.GetLastWin32Error() + ")");
                    return false;
                }
                return true;
            }
            finally
            {
                _ = FreeSid(sid);
            }
        }

        public static IntPtr CreateChildJob(System.Diagnostics.Process proc) =>
            ChildJobSandbox.Assign(proc.Handle);

        public static void CloseChildJob(IntPtr job) =>
            ChildJobSandbox.Close(job);

        private static bool ApplyLinux(ILogger log, string? rootPath)
        {
            try
            {
                if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0)
                {
                    log.Warn("Remote agent Linux sandbox partial: prctl(PR_SET_NO_NEW_PRIVS) failed (errno " + Marshal.GetLastWin32Error() + ")");
                    return false;
                }
                // Do not set RLIMIT_NPROC=0: on Linux it caps pthread_create (threads),
                // causing the .NET threadpool to abort with OOM on incoming connections.
                bool landlock = !string.IsNullOrEmpty(rootPath) && TryApplyLandlock(rootPath);
                log.Info("Remote agent Linux sandbox applied (NO_NEW_PRIVS" + (landlock ? ", Landlock=ro" : "") + ").");
                return string.IsNullOrEmpty(rootPath) || landlock;
            }
            catch (Exception ex)
            {
                log.Warn("Remote agent Linux sandbox partial: " + ex.Message);
                return false;
            }
        }

        private const ulong LANDLOCK_CREATE_RULESET_VERSION = 1UL << 0;
        private const ulong LANDLOCK_ACCESS_FS_REFER = 1UL << 13;
        private const ulong LANDLOCK_ACCESS_FS_TRUNCATE = 1UL << 14;
        private const ulong LANDLOCK_ACCESS_FS_IOCTL_DEV = 1UL << 15;

        private static bool TryApplyLandlock(string rootPath)
        {
            int abi = (int)syscall(SYS_landlock_create_ruleset, IntPtr.Zero, 0, (int)LANDLOCK_CREATE_RULESET_VERSION);
            if (abi < 1) return false;

            ulong readOnly = LANDLOCK_ACCESS_FS_READ_FILE | LANDLOCK_ACCESS_FS_READ_DIR;
            ulong handled = readOnly
                | LANDLOCK_ACCESS_FS_EXECUTE | LANDLOCK_ACCESS_FS_WRITE_FILE
                | LANDLOCK_ACCESS_FS_REMOVE_DIR | LANDLOCK_ACCESS_FS_REMOVE_FILE
                | LANDLOCK_ACCESS_FS_MAKE_CHAR | LANDLOCK_ACCESS_FS_MAKE_DIR
                | LANDLOCK_ACCESS_FS_MAKE_REG | LANDLOCK_ACCESS_FS_MAKE_SOCK
                | LANDLOCK_ACCESS_FS_MAKE_FIFO | LANDLOCK_ACCESS_FS_MAKE_BLOCK
                | LANDLOCK_ACCESS_FS_MAKE_SYM;
            if (abi >= 2) handled |= LANDLOCK_ACCESS_FS_REFER;
            if (abi >= 3) handled |= LANDLOCK_ACCESS_FS_TRUNCATE;
            if (abi >= 5) handled |= LANDLOCK_ACCESS_FS_IOCTL_DEV;

            var rsAttr = new LandlockRulesetAttr { HandledAccessFs = handled };
            int rsFd;
            unsafe
            {
                rsFd = (int)syscall(SYS_landlock_create_ruleset, (IntPtr)(&rsAttr), (nuint)Marshal.SizeOf<LandlockRulesetAttr>(), 0);
            }
            if (rsFd < 0) return false;

            try
            {
                if (!AddLandlockReadPath(rsFd, rootPath, readOnly))
                    return false;
                // Allow reading public CA certs only (never /etc/ssl/private).
                AddLandlockReadPath(rsFd, "/etc/ssl/certs", readOnly);
                AddLandlockReadPath(rsFd, "/usr/share/ca-certificates", readOnly);
                return syscall(SYS_landlock_restrict_self, rsFd, 0) == 0;
            }
            finally
            {
                _ = close(rsFd);
            }
        }

        private static bool AddLandlockReadPath(int rulesetFd, string path, ulong access)
        {
            int fd = open(path, O_PATH | O_CLOEXEC);
            if (fd < 0) return false;
            try
            {
                var pb = new LandlockPathBeneathAttr { AllowedAccess = access, ParentFd = fd };
                unsafe
                {
                    return syscall(SYS_landlock_add_rule, rulesetFd, LANDLOCK_RULE_PATH_BENEATH, (IntPtr)(&pb), 0) == 0;
                }
            }
            finally
            {
                _ = close(fd);
            }
        }
    }
}
