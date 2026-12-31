using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TicTack
{
    // MoveFileExW returns ERROR_ACCESS_DENIED when a reader holds dst open even with FILE_SHARE_DELETE;
    // FileRenameInfoEx with POSIX semantics replaces it atomically, then flushes the parent directory.
    internal static class WinPosixReplace
    {
        private const int FileRenameInfoEx = 22;
        private const int FileRenameReplaceAndPosix = 0x1 | 0x2;
        private const uint DeleteAccess = 0x00010000;
        private const uint SynchronizeAccess = 0x00100000;
        private const uint FileShareAll = 0x1 | 0x2 | 0x4;
        private const uint OpenExisting = 3;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private static readonly IntPtr InvalidHandle = new(-1);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(IntPtr hFile, int fileInfoClass,
            IntPtr lpFileInformation, uint dwBufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        internal static bool TryReplace(string tmpExt, string dstExt)
        {
            var h = CreateFileW(tmpExt, DeleteAccess | SynchronizeAccess, FileShareAll,
                IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
            if (h == InvalidHandle) return false;
            try
            {
                var nameBytes = Encoding.Unicode.GetBytes(dstExt);
                var lenOff = IntPtr.Size == 8 ? 16 : 8;
                var nameOff = IntPtr.Size == 8 ? 20 : 12;
                var total = nameOff + nameBytes.Length + 2;
                var buf = Marshal.AllocHGlobal(total);
                try
                {
                    for (var i = 0; i < total; i++) Marshal.WriteByte(buf, i, 0);
                    Marshal.WriteInt32(buf, 0, FileRenameReplaceAndPosix);
                    Marshal.WriteInt32(buf, lenOff, nameBytes.Length);
                    Marshal.Copy(nameBytes, 0, IntPtr.Add(buf, nameOff), nameBytes.Length);
                    if (!SetFileInformationByHandle(h, FileRenameInfoEx, buf, (uint)total))
                        return false;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(h); }
            CopyAction.FlushDirectory(Path.GetDirectoryName(dstExt));
            return true;
        }
    }
}
