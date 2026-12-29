namespace TicTack;

public class AlertTests : IDisposable
{
    public void Dispose() { GC.SuppressFinalize(this); DesktopAlert.Configure(null, osNotifications: false, osPrompts: false); }

    [Fact]
    public void Write_CreatesFileThenCoolsDown()
    {
        // Single method: DesktopAlert has a process-wide 30 s cooldown, so a
        // second test calling Write could suppress this one's file. The logger
        // gate test below never reaches Write and stays independent.
        var dir = Path.Combine(Path.GetTempPath(), "tictack-alert-" + Guid.NewGuid().ToString("N"));
        var marker = "marker-" + Guid.NewGuid();
        try
        {
            DesktopAlert.Configure(dir, osNotifications: false, osPrompts: false);
            DesktopAlert.Write("WARN", marker);

            var files = Directory.GetFiles(dir);
            var file = Assert.Single(files);
            Assert.Contains(marker, File.ReadAllText(file));

            DesktopAlert.Write("WARN", "second-" + Guid.NewGuid());
            // Same-second writes share a filename, so a dead cooldown would
            // overwrite rather than add: content must still be the first write.
            Assert.Single(Directory.GetFiles(dir));
            Assert.Contains(marker, File.ReadAllText(file));

            DesktopAlert.Configure(null, osNotifications: false, osPrompts: false);
            DesktopAlert.Write("WARN", "nowhere"); // no-throw without a path
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void DesktopAlertLogger_BelowMinLevel_WritesNothing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tictack-alertlog-" + Guid.NewGuid().ToString("N"));
        try
        {
            var logger = new DesktopAlertLogger(LogLevel.Error, dir);
            logger.Warn("suppressed by level gate");

            Assert.False(Directory.Exists(dir));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void AlertEnabledFalse_NeverConfiguresPath()
    {
        // Cooldown-safe: no Write call (the 30s global cooldown arms even
        // on the early-return path), just inspect the configured path.
        static string? ConfiguredPath() => (string?)typeof(DesktopAlert)
            .GetField("_alertPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null);
        var dir = Path.Combine(Path.GetTempPath(), "tictack-alertoff-" + Guid.NewGuid().ToString("N"));
        var logPath = Path.GetTempFileName();
        try
        {
            // Stale-path reset: constructing with null clears an earlier path.
            DesktopAlert.Configure(dir, osNotifications: false, osPrompts: false);
            var resetter = new DesktopAlertLogger(LogLevel.Warn, null);
            Assert.Null(ConfiguredPath());

            // Factory hard-off: alert_path set + alert_enabled false => null.
            DesktopAlert.Configure(dir, osNotifications: false, osPrompts: false);
            ((IDisposable)LoggerFactory.Create("info", logPath, 10, 5, dir,
                console: false, eventLog: false, alertEnabled: false)).Dispose();
            Assert.Null(ConfiguredPath());

            // Omitted flag preserves current behavior: path configured.
            ((IDisposable)LoggerFactory.Create("info", logPath, 10, 5, dir,
                console: false, eventLog: false)).Dispose();
            Assert.Equal(dir, ConfiguredPath());
        }
        finally
        {
            DesktopAlert.Configure(null, osNotifications: false, osPrompts: false);
            try { File.Delete(logPath); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SeparateToggles_FailSafeWhenDisabled()
    {
        DesktopAlert.Configure(path: null, osNotifications: false, cmdPrompts: false, osPrompts: false, timeoutSeconds: 0);
        Assert.False(DesktopAlert.PromptYesNo("Test", "Proceed?", defaultOnTimeout: false));
        DesktopAlert.Notify("Test", "Silent when disabled", "WARN");
    }

    [Fact]
    public void LoggingConfig_DefaultsMatchContract_AndEscapeXmlSanitizes()
    {
        var cfg = new LoggingConfig();
        Assert.False(cfg.AlertEnabled);
        Assert.True(cfg.OsNotifications);
        Assert.False(cfg.CmdPrompts);
        Assert.True(cfg.OsPrompts);
        Assert.Equal("a &amp; &lt;b&gt; &quot;c&quot; &apos;d&apos;", DesktopAlert.EscapeXml("a & <b> \"c\" 'd'"));
    }
}
