using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;

namespace TicTack
{
    public class TicTackService : ServiceBase
    {
        private readonly string _configPath;
        private ILogger? _log;
        private List<SyncPipeline>? _pipelines;
        private IDisposable? _remoteAgent;
        private TimerScheduler? _scheduler;
        private Timer? _heartbeat;

        public TicTackService(string configPath)
        {
            _configPath = configPath;
            // Optional side-by-side installs (test services): the SCM name
            // must match before Run registers us, so read it here. Failures
            // fall through to the default; OnStart validates fully.
            var name = "TicTackSv";
            try
            {
                var early = Config.Load(configPath);
                if (early != null && !string.IsNullOrWhiteSpace(early.ServiceName))
                {
                    var candidate = early.ServiceName.Trim();
                    if (ServiceTuning.IsValidServiceName(candidate))
                        name = candidate;
                }
            }
            catch { }
            ServiceName = name;
            CanStop = true;
            CanShutdown = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            try
            {
                var preLog = new BootstrapLogger(console: false, eventLog: true, eventLogSource: ServiceName);
                ProcessHardening.Apply(preLog);

                var cfg = Config.Load(_configPath);
                if (cfg == null)
                    throw new InvalidOperationException("Config not found: " + _configPath);
                cfg.Logging ??= new LoggingConfig();

                if (!ConfigGuard.CheckConfigFile(_configPath, preLog, cfg.StrictConfigPerms))
                    throw new InvalidOperationException("Insecure config permissions under strict_config_perms");
                if (cfg.RemoteSync != null && !ConfigGuard.CheckSecretFile(cfg.RemoteSync.PskFile, preLog, cfg.StrictConfigPerms))
                    throw new InvalidOperationException("Insecure PSK file permissions under strict_config_perms");

                // Buffer pre-mount startup/wait logs in RAM + EventLog so unresolved [Volume] paths
                // never write into System32 while waiting for external/backup drives to mount.
                var bootLog = new BootstrapLogger(console: cfg.Logging.Console, eventLog: true, eventLogSource: ServiceName);
                if (!VolumeResolver.EnsureResolved(cfg, cfg.VolumeWaitMinutes, bootLog))
                    throw new InvalidOperationException("Volume(s) not available; see EventLog for labels.");

                if (!Config.Validate(cfg, bootLog))
                    throw new InvalidOperationException("Invalid configuration");

                var logDir = Path.GetDirectoryName(Path.GetFullPath(_configPath)) ?? AppDomain.CurrentDomain.BaseDirectory;
                var logPath = LoggingPaths.AnchorPath(
                    string.IsNullOrEmpty(cfg.Logging.Path) ? "tictack.log" : cfg.Logging.Path, logDir);
                var alertPath = string.IsNullOrEmpty(cfg.Logging.AlertPath)
                    ? null
                    : LoggingPaths.AnchorPath(cfg.Logging.AlertPath, logDir);
                var backupPath = Path.Combine(LoggingPaths.AnchorPath(Program.StateDbRoot(cfg), logDir), "tictack.log.bak");
                _log = LoggerFactory.Create(cfg.Logging.Level, logPath, cfg.Logging.MaxSizeMb,
                    cfg.Logging.MaxFiles, alertPath, console: cfg.Logging.Console, eventLog: true,
                    backupPath: backupPath, alertEnabled: cfg.Logging.AlertEnabled, eventLogSource: ServiceName,
                    osNotifications: cfg.Logging.OsNotifications, cmdPrompts: cfg.Logging.CmdPrompts ?? false,
                    osPrompts: cfg.Logging.OsPrompts, alertTimeoutSeconds: cfg.Logging.AlertTimeoutSeconds ?? 15,
                    bootstrap: bootLog);

                if (cfg.EcoQos)
                    ProcessHardening.ApplyEcoQos(_log);
                ApplyDelayedAutostart(cfg, _log);
                ServiceTuning.Apply(cfg, _log, ServiceName);

                PowerGuard.Cleanup(cfg, _log);
                DiskCacheGuard.WarnIfWriteCacheEnabled(cfg, _log);

                _log.Info("TicTack Service starting");

                StartSyncEngine(cfg, _log);
            }
            catch (Exception ex)
            {
                FailStart(ex);
                throw;
            }
        }

        // Pipelines + scheduler + watchdog stall timer. Deferred: none here —
        // TimerScheduler owns job timing; pipelines own their own deferreds.
        private void StartSyncEngine(TicTackConfig cfg, ILogger log)
        {
            _remoteAgent = Program.StartRemoteAgentHostIfConfigured(cfg, _configPath, log);
            _pipelines = new List<SyncPipeline>();
            var allSources = new List<SourceConfig>(cfg.Sources ?? new List<SourceConfig>());
            allSources.AddRange(Config.ResolveRemoteSources(cfg));
            foreach (var src in allSources)
            {
                var pipeline = Program.BuildPipeline(src, cfg, log, logMonitorStartup: true);
                pipeline.Start();
                _pipelines.Add(pipeline);
            }

            _scheduler = new TimerScheduler(cfg, log);
            _scheduler.Start();

            if (cfg.Watchdog != null && cfg.Watchdog.Enabled)
            {
                var ms = Math.Max(60000, cfg.Watchdog.IntervalMinutes * 60000);
                var stallAfter = TimeSpan.FromMilliseconds(ms);
                _heartbeat = new Timer(_ =>
                {
                    log.Debug("[HEARTBEAT] Service running");
                    // Stall-while-alive: a faulted processor or a
                    // non-empty queue with no progress for a full
                    // interval means sync is wedged. Error fans out to
                    // tictack.log, the alert_path .txt, and EventLog
                    // via the MultiLogger — no new plumbing.
                    if (_pipelines != null)
                        foreach (var pipeline in _pipelines)
                        {
                            var fault = pipeline.CheckHealth(stallAfter);
                            if (fault != null)
                                log.Error("[WATCHDOG] Source '" + pipeline.SourcePath + "': " + fault);
                        }
                }, null, ms, ms);
            }

            log.Info("TicTack Service started");
        }

        // Applies the config.yaml delayed_autostart toggle to our own SCM
        // record (DelayedAutostart value). Idempotent one-RPC write per
        // start, effective on the next boot; never fails startup.
        private void ApplyDelayedAutostart(TicTackConfig cfg, ILogger log)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                var scm = NativeServiceConfig.OpenSCManager(null, null, 0x0001);
                if (scm == IntPtr.Zero) { log.Debug("DelayedAutostart apply skipped: OpenSCManager failed"); return; }
                try
                {
                    var svc = NativeServiceConfig.OpenService(scm, ServiceName, 0x0002);
                    if (svc == IntPtr.Zero) { log.Debug("DelayedAutostart apply skipped: OpenService failed"); return; }
                    try
                    {
                        var info = new NativeServiceConfig.DelayedAutoStartInfo
                        { Delayed = cfg.DelayedAutostart ? 1 : 0 };
                        if (!NativeServiceConfig.ChangeServiceConfig2(svc, 3, ref info))
                            log.Warn("DelayedAutostart apply failed (win32 " + Marshal.GetLastWin32Error() + ")");
                        else log.Debug("DelayedAutostart set to " + (cfg.DelayedAutostart ? "1 (delayed-auto)" : "0 (auto)"));
                    }
                    finally { NativeServiceConfig.CloseServiceHandle(svc); }
                }
                finally { NativeServiceConfig.CloseServiceHandle(scm); }
            }
            catch (Exception ex) { log.Warn("DelayedAutostart apply failed: " + ex.Message); }
        }

        private static class NativeServiceConfig
        {
            [StructLayout(LayoutKind.Sequential)]
            internal struct DelayedAutoStartInfo { public int Delayed; }

            [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern IntPtr OpenSCManager(string? machine, string? database, int access);

            [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern IntPtr OpenService(IntPtr scm, string name, int access);

            [DllImport("advapi32.dll", SetLastError = true)]
            internal static extern bool ChangeServiceConfig2(IntPtr service, int infoLevel, ref DelayedAutoStartInfo info);

            [DllImport("advapi32.dll", SetLastError = true)]
            internal static extern bool CloseServiceHandle(IntPtr handle);
        }

        // Best-effort crash trail: EventLog + ACL-restricted service directory,
        // never a world-writable temp path.
        private void FailStart(Exception ex)
        {
            var svcName = ServiceTuning.IsValidServiceName(ServiceName) ? ServiceName : "TicTackSv";
            try
            {
                EventLog.WriteEntry(svcName, "OnStart failed: " + ex.Message,
                    EventLogEntryType.Error);
            }
            catch { }
            try
            {
                var logDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "TicTack", "logs");
                Directory.CreateDirectory(logDir);
                var crashLog = Path.Combine(logDir, svcName + "-crash.log");
                File.WriteAllText(crashLog, DateTime.Now + " OnStart failed:\r\n" + ex.Message);
            }
            catch { }
            try
            {
                if (_pipelines != null) foreach (var pipeline in _pipelines) pipeline.Dispose();
            }
            catch { }
            if (_log is IDisposable disposable) disposable.Dispose();
        }

        protected override void OnStop()
        {
            if (_log != null) _log.Info("TicTack Service stopping");
            if (_heartbeat != null) _heartbeat.Dispose();
            if (_scheduler != null) _scheduler.Dispose();
            if (_remoteAgent != null) _remoteAgent.Dispose();
            if (_pipelines != null) foreach (var p in _pipelines) p.Dispose();
            if (_log != null) _log.Info("TicTack Service stopped");
            if (_log is IDisposable disposable) disposable.Dispose();
        }

        protected override void OnShutdown()
        {
            OnStop();
        }
    }
}
