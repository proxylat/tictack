using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TicTack
{
    // OS-level process mitigations shared by TicTackSv and Corpus:
    // blocks UNC/low-IL DLL hijacking & AppInit hooks on Windows, and
    // disables ptrace/core-dump memory inspection on Linux.
    internal static class ProcessHardening
    {
        private const int ProcessASLRPolicy = 1;
        private const int ProcessDynamicCodePolicy = 2;
        private const int ProcessStrictHandleCheckPolicy = 3;
        private const int ProcessExtensionPointDisablePolicy = 6;
        private const int ProcessImageLoadPolicy = 10;
        private const int ProcessChildProcessPolicy = 13;

        private const uint ImageLoadNoRemoteImages = 0x1;
        private const uint ImageLoadNoLowMandatoryLabel = 0x2;
        private const uint ImageLoadPreferSystem32 = 0x4;

        private const int PR_SET_DUMPABLE = 4;
        private const int ProcessPowerThrottling = 4;
        private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
        private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
        private const uint PROCESS_MODE_BACKGROUND_BEGIN = 0x00100000;
        private const int PRIO_PROCESS = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetDllDirectoryW(string lpPathName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetDefaultDllDirectories(uint directoryFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool HeapSetInformation(IntPtr heapHandle, int heapInformationClass, IntPtr heapInformation, nuint heapInformationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessMitigationPolicy(int mitigationPolicy, ref uint lpBuffer, nuint dwLength);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref PROCESS_POWER_THROTTLING_STATE processInformation, int processInformationSize);

        [DllImport("libc", SetLastError = true)]
        private static extern int prctl(int option, ulong arg2, ulong arg3, ulong arg4, ulong arg5);

        [DllImport("libc", SetLastError = true)]
        private static extern int setpriority(int which, uint who, int prio);

        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern long Syscall3(long number, int arg1, int arg2, int arg3);

        public static void ApplyEcoQos(ILogger log)
        {
            if (OperatingSystem.IsWindows()) ApplyWindowsEcoQos(log);
            else if (OperatingSystem.IsLinux()) ApplyLinuxEcoQos(log);
        }

        private static void ApplyWindowsEcoQos(ILogger log)
        {
            try
            {
                var state = new PROCESS_POWER_THROTTLING_STATE
                {
                    Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                    StateMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                };
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                _ = SetProcessInformation(proc.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
                // Background mode lowers CPU, I/O, and memory priority so sync I/O never starves foreground apps or VMs.
                if (SetPriorityClass(GetCurrentProcess(), PROCESS_MODE_BACKGROUND_BEGIN))
                    log.Info("EcoQoS applied (Windows efficiency mode + background I/O & memory priority).");
                else
                {
                    proc.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal;
                    log.Info("EcoQoS applied (Windows efficiency mode + BelowNormal priority).");
                }
            }
            catch (Exception ex) { log.Warn("EcoQoS apply skipped: " + ex.Message); }
        }

        private static void ApplyLinuxEcoQos(ILogger log)
        {
            try
            {
                var niceOk = setpriority(PRIO_PROCESS, 0, 10) == 0;
                long ioprioSys = RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => 251, Architecture.Arm64 => 30, _ => -1 };
                var ioOk = ioprioSys > 0 && Syscall3(ioprioSys, 1, 0, (2 << 13) | 7) == 0;
                if (niceOk || ioOk)
                    log.Info($"EcoQoS applied (Linux{(niceOk ? " nice +10" : "")}{(ioOk ? " low I/O priority" : "")}).");
            }
            catch (Exception ex) { log.Warn("EcoQoS apply skipped: " + ex.Message); }
        }

        public static void Apply(ILogger log, bool blockChildProcesses = false)
        {
            if (OperatingSystem.IsWindows())
            {
                ApplyWindows(log, blockChildProcesses);
                return;
            }
            if (OperatingSystem.IsLinux())
                ApplyLinux(log);
        }

        private static void ApplyWindows(ILogger log, bool blockChildProcesses)
        {
            try
            {
                var applied = new System.Collections.Generic.List<string>(8);
                var skipped = new System.Collections.Generic.List<string>(4);
                void Track(string name, bool ok) => (ok ? applied : skipped).Add(name);

                Track("DllDir", SetDllDirectoryW("") && SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_DEFAULT_DIRS));
                Track("HeapTerminate", HeapSetInformation(IntPtr.Zero, 1 /* HeapEnableTerminationOnCorruption */, IntPtr.Zero, 0));

                uint aslrFlags = 0x1 | 0x2 | 0x4; // BottomUp | ForceRelocate | HighEntropy
                Track("ASLR", SetProcessMitigationPolicy(ProcessASLRPolicy, ref aslrFlags, sizeof(uint)));

                uint handleFlags = 0x1 | 0x2; // RaiseExceptionOnInvalidHandleReference | HandleExceptionsPermanentlyEnabled
                Track("StrictHandle", SetProcessMitigationPolicy(ProcessStrictHandleCheckPolicy, ref handleFlags, sizeof(uint)));

                uint imageFlags = ImageLoadNoRemoteImages | ImageLoadNoLowMandatoryLabel | ImageLoadPreferSystem32;
                Track("ImageLoad", SetProcessMitigationPolicy(ProcessImageLoadPolicy, ref imageFlags, sizeof(uint)));

                uint extFlags = 1;
                Track("ExtensionPoint", SetProcessMitigationPolicy(ProcessExtensionPointDisablePolicy, ref extFlags, sizeof(uint)));

                if (blockChildProcesses)
                {
                    uint childFlags = 1;
                    Track("NoChildProcess", SetProcessMitigationPolicy(ProcessChildProcessPolicy, ref childFlags, sizeof(uint)));
                }

                if (!RuntimeFeature.IsDynamicCodeSupported)
                {
                    uint dynFlags = 1;
                    Track("ACG", SetProcessMitigationPolicy(ProcessDynamicCodePolicy, ref dynFlags, sizeof(uint)));
                }
                log.Debug("Process mitigations applied (" + string.Join(", ", applied) + ").");
                if (skipped.Count > 0)
                    log.Warn("Process mitigations unavailable (" + string.Join(", ", skipped) + ").");
            }
            catch (Exception ex)
            {
                log.Warn("Process mitigations partial: " + ex.Message);
            }
        }

        private static void ApplyLinux(ILogger log)
        {
            try
            {
                if (prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) == 0)
                    log.Debug("Process dumpable disabled (PR_SET_DUMPABLE=0).");
                else
                    log.Warn("Process dumpable disable failed (errno " + Marshal.GetLastWin32Error() + ").");
            }
            catch (Exception ex)
            {
                log.Warn("Process dumpable disable failed: " + ex.Message);
            }
        }
    }
}
