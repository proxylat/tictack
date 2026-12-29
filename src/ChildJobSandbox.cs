using System;
using System.Runtime.InteropServices;

namespace TicTack
{
    internal static class ChildJobSandbox
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInfo
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInfo
        {
            public BasicLimitInfo Basic;
            public IoCounters Io;
            public nuint ProcessMemLimit, JobMemLimit, PeakProcessMem, PeakJobMem;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicUiRestrictions { public uint UIRestrictionsClass; }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref ExtendedLimitInfo info, int cb);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref BasicUiRestrictions info, int cb);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static IntPtr Assign(IntPtr processHandle, uint activeProcessLimit = 0)
        {
            if (!OperatingSystem.IsWindows() || processHandle == IntPtr.Zero) return IntPtr.Zero;
            IntPtr job = IntPtr.Zero;
            bool ok = false;
            try
            {
                job = CreateJobObjectW(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return IntPtr.Zero;
                var ex = new ExtendedLimitInfo();
                ex.Basic.LimitFlags = 0x2000 | (activeProcessLimit > 0 ? 0x0008u : 0u);
                ex.Basic.ActiveProcessLimit = activeProcessLimit;
                var ui = new BasicUiRestrictions { UIRestrictionsClass = 0xFF };
                ok = SetInformationJobObject(job, 9, ref ex, Marshal.SizeOf<ExtendedLimitInfo>())
                    && SetInformationJobObject(job, 4, ref ui, Marshal.SizeOf<BasicUiRestrictions>())
                    && AssignProcessToJobObject(job, processHandle);
                return ok ? job : IntPtr.Zero;
            }
            catch { return IntPtr.Zero; }
            finally { if (!ok && job != IntPtr.Zero) _ = CloseHandle(job); }
        }

        public static void Close(IntPtr job)
        {
            if (job != IntPtr.Zero && OperatingSystem.IsWindows()) _ = CloseHandle(job);
        }
    }
}
