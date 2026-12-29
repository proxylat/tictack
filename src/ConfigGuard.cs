using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace TicTack
{
    // Audits DACLs / POSIX modes on config.yaml (LPE vector via jobs: commands)
    // and secret files (psk_file, Corpus id.key). Warn-only by default;
    // strict_config_perms: true turns insecure permissions into a hard stop.
    internal static class ConfigGuard
    {
        public static bool CheckConfigFile(string? path, ILogger log, bool strict = false) =>
            CheckPath(path, checkRead: false, "Config file", log, strict);

        public static bool CheckSecretFile(string? path, ILogger log, bool strict = false) =>
            CheckPath(path, checkRead: true, "Secret key file", log, strict);

        private static bool CheckPath(string? path, bool checkRead, string label, ILogger log, bool strict)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return true;

            try
            {
                var attrs = File.GetAttributes(path);
                string? issue = (attrs & FileAttributes.ReparsePoint) != FileAttributes.None
                    ? "path is a symlink or reparse point"
                    : OperatingSystem.IsWindows()
                        ? CheckWindows(path, checkRead)
                        : OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
#pragma warning disable CA1416 // Single-platform TFM (net11.0-windows): analyzer cannot narrow Unix guard
                            ? CheckUnix(path, checkRead)
#pragma warning restore CA1416
                            : null;

                if (issue == null) return true;
                var msg = $"{label} '{path}' has overly permissive permissions ({issue}).";
                if (strict)
                {
                    log.Error(msg + " Refusing to start under strict_config_perms.");
                    return false;
                }
                log.Warn(msg);
                return true;
            }
            catch (Exception ex)
            {
                if (strict)
                {
                    log.Error($"{label} permission check failed for '{path}': {ex.Message}. Refusing to start under strict_config_perms.");
                    return false;
                }
                log.Debug($"{label} permission check skipped for '{path}': {ex.Message}");
                return true;
            }
        }

        [SupportedOSPlatform("windows")]
        private static bool HasDisallowedAce(FileSystemSecurity acl, FileSystemRights badRights, SecurityIdentifier[] blocked)
        {
            var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if ((rule.FileSystemRights & badRights) == default) continue;
                foreach (var sid in blocked)
                {
                    if (rule.IdentityReference.Equals(sid))
                        return true;
                }
            }
            return false;
        }

        [SupportedOSPlatform("windows")]
        private static string? CheckWindows(string path, bool checkRead)
        {
            var blocked = new[]
            {
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            };
            var badRights = FileSystemRights.WriteData | FileSystemRights.AppendData
                | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes
                | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
                | FileSystemRights.Delete | (checkRead ? FileSystemRights.ReadData : default);
            if (HasDisallowedAce(new FileInfo(path).GetAccessControl(), badRights, blocked))
                return checkRead ? "Users/Everyone have read or write access" : "Users/Everyone have write or delete access";

            var parentDir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(parentDir) || !Directory.Exists(parentDir))
                return null;
            var dirBad = FileSystemRights.CreateFiles | FileSystemRights.DeleteSubdirectoriesAndFiles
                | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            return HasDisallowedAce(new DirectoryInfo(parentDir).GetAccessControl(), dirBad, blocked)
                ? "parent directory is writable by Users/Everyone"
                : null;
        }

        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        private static string? CheckUnix(string path, bool checkRead)
        {
            var mode = File.GetUnixFileMode(path);
            var bad = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
            if (checkRead)
                bad |= UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            if ((mode & bad) == UnixFileMode.None)
                return null;
            return checkRead ? "group/other read or write bits set (recommend chmod 600)" : "group/other write bits set (recommend chmod 600/644)";
        }
    }
}
