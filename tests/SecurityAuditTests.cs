using System;
using System.IO;
using System.Runtime.InteropServices;
using Xunit;

namespace TicTack.Tests
{
    public class SecurityAuditTests
    {
        [Fact]
        public void QuoteArg_RoundTripsEmbeddedQuotesAndDoubleBackslashes()
        {
            foreach (var raw in new[] { "a\"b", @"C:\dir\\", @"C:\dir\" + "\"x\\\"", "plain" })
            {
                var quoted = ProcessRunner.QuoteArg(raw);
                var tokens = ProcessRunner.SplitArgs(quoted);
                Assert.Single(tokens);
                Assert.Equal(raw, tokens[0]);
            }
        }

        [Fact]
        public void FileIdentity_ByHandleInfo_MatchesNative52ByteLayout()
        {
            Assert.Equal(52, Marshal.SizeOf<FileIdentity.ByHandleInfo>());
            Assert.Equal(44, (int)Marshal.OffsetOf<FileIdentity.ByHandleInfo>(nameof(FileIdentity.ByHandleInfo.FileIndexHigh)));
            Assert.Equal(48, (int)Marshal.OffsetOf<FileIdentity.ByHandleInfo>(nameof(FileIdentity.ByHandleInfo.FileIndexLow)));
        }

        [Fact]
        public void AppContainer_BuildProfileName_AvoidsSeparatorAndPrefixCollisions()
        {
            Assert.NotEqual(AppContainer.BuildProfileName("job:a"), AppContainer.BuildProfileName("job/a"));
            var longPrefix = new string('x', 70);
            Assert.NotEqual(AppContainer.BuildProfileName(longPrefix + "1"), AppContainer.BuildProfileName(longPrefix + "2"));
        }

        [Fact]
        public void AppContainerWritePaths_RejectsBaseDirAndAllowsSibling()
        {
            var tag = Guid.NewGuid().ToString("n");
            var baseDir = Path.Combine(Path.GetTempPath(), "ac-base-" + tag);
            var siblingDir = Path.Combine(Path.GetTempPath(), "ac-work-" + tag);
            Assert.Null(ProcessRunner.AppContainerWritePaths(baseDir, baseDir));
            Assert.Null(ProcessRunner.AppContainerWritePaths(Path.Combine(baseDir, "plugins"), baseDir));
            Assert.Null(ProcessRunner.AppContainerWritePaths(Path.GetTempPath(), baseDir));
            Assert.Equal(new[] { siblingDir }, ProcessRunner.AppContainerWritePaths(siblingDir, baseDir));
        }

        [Fact]
        public void Config_TryParseEndpoint_And_SanitizeEndpointDir_BlockTraversal()
        {
            Assert.False(Config.TryParseEndpoint("../../escape:9000", out _, out _));
            Assert.False(Config.TryParseEndpoint("a\\b:9000", out _, out _));
            Assert.False(Config.TryParseEndpoint("a/b:9000", out _, out _));
            Assert.DoesNotContain("..", Config.SanitizeEndpointDir("../../escape:9000"), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("TicTackSv", true)]
        [InlineData(@"..\Other", false)]
        [InlineData("Bad Name", false)]
        [InlineData("a/b", false)]
        public void ServiceTuning_IsValidServiceName_RejectsTraversalAndSpaces(string name, bool expected)
        {
            Assert.Equal(expected, ServiceTuning.IsValidServiceName(name));
        }

        [Theory]
        [InlineData("evil;Mode=Memory.db")]
        [InlineData("a'b;c=d.db")]
        [InlineData("plain.db")]
        public void SqliteBootstrap_ConnectionString_EscapesSemicolons(string path)
        {
            var cs = SqliteBootstrap.ConnectionString(path, SqliteSchema.State);
            var parsed = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(cs);
            Assert.Equal(path, parsed.DataSource);
        }

        [Fact]
        public void PathUtil_TryRelative_And_EnsureExtended_BlockEscapes()
        {
            Assert.False(PathUtil.TryRelative("/a/src/../secret/f", "/a/src", out _));
            var longRel = @"C:rel\" + new string('a', 260);
            Assert.Equal(longRel, PathUtil.EnsureExtended(longRel, isWindows: true));
            var longDev = @"\\.\C:\" + new string('a', 260);
            Assert.Equal(longDev, PathUtil.EnsureExtended(longDev, isWindows: true));
        }

        [Theory]
        [InlineData("dir/file.txt:stream", false)]
        [InlineData("a\0b", false)]
        [InlineData("a\nb", false)]
        [InlineData("dir/normal.txt", true)]
        public void RemoteSource_IsSafeRelativePath_RejectsAdsAndControlChars(string path, bool expected)
        {
            Assert.Equal(expected, RemoteFileMonitor.IsSafeRelativePath(path));
        }

        [Fact]
        public void RetentionPolicy_KeepLast_NotDisplacedByUnparseableOrPinned()
        {
            var now = new DateTime(2026, 6, 1, 12, 0, 0);
            var files = new[]
            {
                new VersionFile("junk1.txt", default, false, false),
                new VersionFile("junk2.txt", default, false, false),
                new VersionFile("v3.txt", now.AddHours(-1), true, false),
                new VersionFile("v2.txt", now.AddHours(-2), true, false),
                new VersionFile("v1.txt", now.AddHours(-3), true, false),
            };
            var policy = new RetentionPolicy { KeepLast = 2, KeepWithin = TimeSpan.FromDays(9999999) };
            var decisions = policy.Evaluate(files, now);
            Assert.Contains(decisions, d => d.Path == "v3.txt" && d.Keep);
            Assert.Contains(decisions, d => d.Path == "v2.txt" && d.Keep);
        }

        [Fact]
        public void SrcLock_IsPidDead_And_IsSelfIdentity_RequireLocalMachine()
        {
            Assert.False(SrcLock.IsPidDead("OTHER-HOST-XYZ:999999"));
            Assert.False(SrcLock.IsSelfIdentity("OTHER-HOST-XYZ:" + Environment.ProcessId, Environment.ProcessId));
        }

        [Fact]
        public void VolumeResolver_OnlySubstitutesLeadingLabel()
        {
            var map = new[] { ("Data", "E:") };
            Assert.Equal(@"C:\Users\u\[Data]\f", VolumeResolver.Resolve(@"C:\Users\u\[Data]\f", map));
            Assert.Equal(@"E:\f", VolumeResolver.Resolve(@"[Data]\f", map));
        }

        [Fact]
        public void DriveGuard_SelectReady_EnforcesSeparatorBoundary()
        {
            var drives = new (string Root, bool Ready)[]
            {
                ("/", true),
                ("/mnt", true),
                ("/mnt2", false),
            };
            Assert.False(DriveGuard.SelectReady("/mnt2/a", drives));
        }

        [Fact]
        public void NetCheck_ParseHostPort_HandlesBareIpv6AndStripsUserInfo()
        {
            Assert.Equal(("::1", 443), NetCheck.ParseHostPort("::1"));
            Assert.Equal(("example.com", 443), NetCheck.ParseHostPort("https://user:pass@example.com/path"));
        }

        [Theory]
        [InlineData("../outside", "WARN")]
        [InlineData("error", "ERROR")]
        [InlineData("INFO", "INFO")]
        [InlineData(null, "WARN")]
        public void DesktopAlert_SanitizeLevel_AllowlistsValues(string? raw, string expected)
        {
            Assert.Equal(expected, DesktopAlert.SanitizeLevel(raw));
        }

        [Theory]
        [InlineData("a\0\u0007b", "ab")]
        [InlineData("x<y>&z", "x&lt;y&gt;&amp;z")]
        public void DesktopAlert_EscapeXml_StripsControlCharsAndEscapesMarkup(string raw, string expected)
        {
            Assert.Equal(expected, DesktopAlert.EscapeXml(raw));
        }

        [Fact]
        public void UsnMonitor_TryParseRecord_RejectsBadOffsetAndPathSeparators()
        {
            var buf = new byte[128];
            Assert.False(UsnJournalMonitor.TryParseRecord(buf, -1, out _));
            BitConverter.TryWriteBytes(buf.AsSpan(0, 4), 80u);
            BitConverter.TryWriteBytes(buf.AsSpan(4, 2), (ushort)2);
            BitConverter.TryWriteBytes(buf.AsSpan(56, 2), (ushort)4);
            BitConverter.TryWriteBytes(buf.AsSpan(58, 2), (ushort)16); // nameOff < 60
            Assert.False(UsnJournalMonitor.TryParseRecord(buf, 0, out _));
        }
    }
}
