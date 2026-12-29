using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace TicTack
{
    public class AppContainerTests
    {
        [Fact]
        public void BuildProfileName_SanitizesAndBoundsLength()
        {
            Assert.Equal("TicTack.default", AppContainer.BuildProfileName(null));
            Assert.Equal("TicTack.default", AppContainer.BuildProfileName("   "));
            Assert.StartsWith("TicTack.restic_cloud_1.", AppContainer.BuildProfileName("restic cloud/1"), StringComparison.Ordinal);
            var longName = new string('a', 100);
            Assert.Equal(64, AppContainer.BuildProfileName(longName).Length);
        }

        [Fact]
        public void IsCurrentProcessAppContainer_FalseOutsideAppContainer()
        {
            Assert.False(AppContainer.IsCurrentProcessAppContainer());
        }

        [Fact]
        public void TryStart_ReturnsNullOnNonWindows()
        {
            if (OperatingSystem.IsWindows()) return;
            var res = AppContainer.TryStart("test", "echo hi", Path.GetTempPath(), null, null, allowNetwork: false, redirect: true);
            Assert.Null(res);
        }

        [Fact]
        [Trait("Category", "Windows")]
        public async Task ProcessRunner_AppContainerLevel_RunsChildOnWindows()
        {
            if (!OperatingSystem.IsWindows()) return;
            var tmp = Path.Combine(Path.GetTempPath(), "tictack-ac-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var (code, stdout, _, timedOut) = await ProcessRunner.RunAsync(
                    "echo APPCONTAINER_OK",
                    tmp,
                    redirect: true,
                    timeoutMs: 15000,
                    sandbox: true,
                    sandboxLevel: "appcontainer",
                    sandboxName: "unit-test");
                Assert.False(timedOut);
                Assert.Equal(0, code);
                Assert.Contains("APPCONTAINER_OK", stdout, StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
    }
}
