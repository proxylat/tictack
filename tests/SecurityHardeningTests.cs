using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using Xunit;

namespace TicTack.Tests
{
    public class SecurityHardeningTests : IDisposable
    {
        private readonly string _tempDir;

        public SecurityHardeningTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "tictack-sec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void ConfigGuard_FlagsPermissiveFiles_AndStrictFails()
        {
            if (OperatingSystem.IsWindows()) return; // POSIX mode bits test

            var log = new ListLogger();
            var cfg = Path.Combine(_tempDir, "config.yaml");
            var key = Path.Combine(_tempDir, "psk.key");
            File.WriteAllText(cfg, "sources: []");
            File.WriteAllText(key, "super-secret");

            File.SetUnixFileMode(cfg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite);
            File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

            Assert.True(ConfigGuard.CheckConfigFile(cfg, log, strict: false));
            Assert.False(ConfigGuard.CheckConfigFile(cfg, log, strict: true));
            Assert.False(ConfigGuard.CheckSecretFile(key, log, strict: true));

            File.SetUnixFileMode(cfg, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.True(ConfigGuard.CheckConfigFile(cfg, log, strict: true));
            Assert.True(ConfigGuard.CheckSecretFile(key, log, strict: true));
        }

        [Fact]
        public void ProcessHardening_Apply_DoesNotThrow()
        {
            var log = new ListLogger();
            ProcessHardening.Apply(log, blockChildProcesses: false);
            Assert.Empty(log.Errors);
        }

        [Fact]
        public void RemoteAgent_AuthLockout_BansPeerAfterFiveFailures()
        {
            var root = Path.Combine(_tempDir, "root");
            Directory.CreateDirectory(root);
            var psk = RemoteProto.ResolvePsk("real-secret", null, null);
            var wrong = RemoteProto.ResolvePsk("wrong-secret", null, null);
            var log = new ListLogger();

            using var agent = new RemoteAgentServer(root, "127.0.0.1:0", "127.0.0.1", 4, useTls: false, psk: psk, log: log);
            agent.Start();

            for (int i = 0; i < 5; i++)
            {
                using var tcp = new TcpClient();
                tcp.Connect("127.0.0.1", agent.LocalPort);
                Assert.ThrowsAny<Exception>(() => RemoteProto.AuthClient(tcp.GetStream(), tcp.Client, wrong));
            }

            // 6th attempt even with valid PSK should be dropped immediately on accept while banned.
            using (var bannedTcp = new TcpClient())
            {
                bannedTcp.Connect("127.0.0.1", agent.LocalPort);
                Assert.ThrowsAny<Exception>(() => RemoteProto.AuthClient(bannedTcp.GetStream(), bannedTcp.Client, psk));
            }
            Assert.Contains(log.Warnings, w => w.Contains("banning peer", StringComparison.Ordinal));
            Assert.Contains(log.Warnings, w => w.Contains("dropped banned peer", StringComparison.Ordinal));
            Assert.DoesNotContain(log.Warnings, w => w.Contains("max_clients", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void RemoteAgent_TraversalAbuse_TriggersBan()
        {
            var root = Path.Combine(_tempDir, "root-trav");
            Directory.CreateDirectory(root);
            var psk = RemoteProto.ResolvePsk("trav-secret", null, null);
            var log = new ListLogger();

            using var agent = new RemoteAgentServer(root, "127.0.0.1:0", "127.0.0.1", 4, useTls: false, psk: psk, log: log);
            agent.Start();

            for (int i = 0; i < 5; i++)
            {
                using var tcp = new TcpClient();
                tcp.Connect("127.0.0.1", agent.LocalPort);
                RemoteProto.AuthClient(tcp.GetStream(), tcp.Client, psk);
                RemoteProto.SendFrame(tcp.GetStream(), tcp.Client, (uint)RemoteOp.Stat, System.Text.Encoding.UTF8.GetBytes("../escape.txt"));
                Assert.ThrowsAny<Exception>(() => RemoteProto.ReadFrame(tcp.GetStream()));
            }

            using (var bannedTcp = new TcpClient())
            {
                bannedTcp.Connect("127.0.0.1", agent.LocalPort);
                Assert.ThrowsAny<Exception>(() => RemoteProto.AuthClient(bannedTcp.GetStream(), bannedTcp.Client, psk));
            }
            Assert.Contains(log.Warnings, w => w.Contains("banning peer", StringComparison.Ordinal));
            Assert.Contains(log.Warnings, w => w.Contains("dropped banned peer", StringComparison.Ordinal));
            Assert.DoesNotContain(log.Warnings, w => w.Contains("max_clients", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void RemoteSync_MissingOrEmptyPsk_IsRejectedEverywhere()
        {
            var root = Path.Combine(_tempDir, "psk-root");
            var dest = Path.Combine(_tempDir, "psk-dest");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(dest);
            var log = new ListLogger();

            var agentCfg = new TicTackConfig
            {
                RemoteSync = new RemoteSystemConfig
                {
                    Listen = "127.0.0.1:27200",
                    Root = root
                }
            };
            Assert.False(Config.Validate(agentCfg, log));
            Assert.Contains(log.Errors, e => e.Contains("PSK", StringComparison.OrdinalIgnoreCase));

            log.Errors.Clear();
            var clientCfg = new TicTackConfig
            {
                RemoteSync = new RemoteSystemConfig
                {
                    Host = "127.0.0.1:27200",
                    Destination = dest
                }
            };
            Assert.False(Config.Validate(clientCfg, log));
            Assert.Contains(log.Errors, e => e.Contains("PSK", StringComparison.OrdinalIgnoreCase));

            Assert.Throws<ArgumentException>(() => new RemoteAgentServer(root, "127.0.0.1:0", "127.0.0.1", 2, false, Array.Empty<byte>(), log));
            Assert.Throws<ArgumentException>(() => new RemoteFileAccessor("127.0.0.1:27200", false, Array.Empty<byte>()));
            Assert.Throws<ArgumentException>(() => new RemoteFileMonitor("127.0.0.1:27200", false, Array.Empty<byte>(), 5, log));
            Assert.Throws<System.Security.Authentication.AuthenticationException>(() => RemoteProto.AuthServer(Stream.Null, null, Array.Empty<byte>()));
            Assert.Throws<System.Security.Authentication.AuthenticationException>(() => RemoteProto.AuthClient(Stream.Null, null, Array.Empty<byte>()));
        }

        [Fact]
        public void FileAccessor_OpenRead_RejectsSymlinkAndOutsideRoot()
        {
            var root = Path.Combine(_tempDir, "jail-root");
            var outside = Path.Combine(_tempDir, "jail-outside");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(outside);

            var insideFile = Path.Combine(root, "good.txt");
            var outsideFile = Path.Combine(outside, "secret.txt");
            File.WriteAllText(insideFile, "inside");
            File.WriteAllText(outsideFile, "outside");

            var accessor = new FileAccessor();
            using (var s = FileAccessor.OpenReadWithinRoot(insideFile, root))
            {
                Assert.True(s.CanRead);
            }
            Assert.Throws<UnauthorizedAccessException>(() => FileAccessor.OpenReadWithinRoot(outsideFile, root));

            var linkPath = Path.Combine(root, "escape.txt");
            try
            {
                File.CreateSymbolicLink(linkPath, outsideFile);
                Assert.Throws<UnauthorizedAccessException>(() => accessor.OpenRead(linkPath));
                Assert.Throws<UnauthorizedAccessException>(() => FileAccessor.OpenReadWithinRoot(linkPath, root));
            }
            catch (IOException)
            {
                // Unprivileged Windows without Developer Mode cannot create symlinks.
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task SyncPipeline_SkipsOutsideSymlink_WhileSyncingNormalFiles()
        {
            var src = Path.Combine(_tempDir, "sync-src");
            var dst = Path.Combine(_tempDir, "sync-dst");
            var outside = Path.Combine(_tempDir, "sync-outside");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(dst);
            Directory.CreateDirectory(outside);

            var normalFile = Path.Combine(src, "normal.txt");
            var outsideSecret = Path.Combine(outside, "secret.txt");
            File.WriteAllText(normalFile, "normal-data");
            File.WriteAllText(outsideSecret, "secret-data");

            var linkPath = Path.Combine(src, "leak.txt");
            bool symlinkCreated = false;
            try
            {
                File.CreateSymbolicLink(linkPath, outsideSecret);
                symlinkCreated = true;
            }
            catch (IOException)
            {
                // Unprivileged Windows without Developer Mode cannot create symlinks.
            }

            var srcCfg = new SourceConfig
            {
                Path = src,
                Destination = dst,
                DebounceSeconds = 0.1
            };
            var cfg = new TicTackConfig
            {
                Sources = { srcCfg }
            };
            var log = new ListLogger();
            var accessor = new FileAccessor();
            var copy = new CopyAction(accessor, FileDurability.RenameOnly, log);

            if (symlinkCreated)
            {
                var directArgs = new FileActionArgs(new FileChangedEventArgs(ChangeType.Created, linkPath), src, dst);
                var directRes = await copy.ExecuteAsync(directArgs, System.Threading.CancellationToken.None);
                Assert.False(directRes.Success);
                Assert.False(File.Exists(Path.Combine(dst, "leak.txt")));
            }

            using var pipeline = Program.BuildPipeline(srcCfg, cfg, log);
            Assert.True(await pipeline.RunOnceAsync());

            Assert.True(File.Exists(Path.Combine(dst, "normal.txt")));
            Assert.Equal("normal-data", File.ReadAllText(Path.Combine(dst, "normal.txt")));
            if (symlinkCreated)
                Assert.False(File.Exists(Path.Combine(dst, "leak.txt")));
        }

        private sealed class ListLogger : ILogger
        {
            public List<string> Errors { get; } = new List<string>();
            public System.Collections.Concurrent.ConcurrentQueue<string> Warnings { get; } = new();
            public void Debug(string msg) { }
            public void Info(string msg) { }
            public void Warn(string msg) => Warnings.Enqueue(msg);
            public void Error(string msg, Exception? ex = null) => Errors.Add(msg);
        }

        [Fact]
        public void DesktopAlert_CreateToastStartInfo_IsolatesXmlInEnvironment()
        {
            var psi = DesktopAlert.CreateToastStartInfo("$(whoami)`\"", "msg & \"test\"", 10);
            Assert.True(psi.Environment.TryGetValue("TICTACK_TOAST_XML", out var xml));
            Assert.Contains("$(whoami)", xml);
            Assert.DoesNotContain(psi.ArgumentList, a => a.Contains("$(whoami)", StringComparison.Ordinal));
            Assert.Contains("$env:TICTACK_TOAST_XML", psi.ArgumentList[^1]);
        }

        [Fact]
        public void DesktopAlert_FallbackNotificationTimeout_IsZeroForPersistentStacking()
        {
            Assert.Equal(0, DesktopAlert.FallbackNotificationTimeoutSeconds);
        }

        [Fact]
        public void ProcessHardening_ApplyEcoQos_DoesNotThrow()
        {
            var log = new ListLogger();
            ProcessHardening.ApplyEcoQos(log);
            Assert.Empty(log.Errors);
        }

        [Fact]
        public void ProcessRunner_AppContainerWritePaths_RefusesBaseDirectory()
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            Assert.Null(ProcessRunner.AppContainerWritePaths(baseDir, baseDir));
            var parent = Path.GetDirectoryName(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!;
            Assert.Null(ProcessRunner.AppContainerWritePaths(parent, baseDir));

            var work = Path.Combine(Path.GetTempPath(), "tictack-ac-work");
            var allowed = ProcessRunner.AppContainerWritePaths(work, baseDir);
            Assert.NotNull(allowed);
            Assert.Single(allowed!);
        }

        [Fact]
        public void PathUtil_TryRelative_RejectsSiblingPrefixMismatch()
        {
            var sep = Path.DirectorySeparatorChar;
            var root = $"{sep}backup{sep}dest";
            var sibling = $"{sep}backup{sep}dest2{sep}file.txt";
            Assert.False(PathUtil.TryRelative(sibling, root, out _));
            Assert.True(PathUtil.TryRelative($"{root}{sep}sub{sep}file.txt", root, out var rel));
            Assert.Equal($"sub{sep}file.txt", rel);
        }
    }
}
