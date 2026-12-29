using System;
using System.IO;
using System.Reflection;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.NoEmit;

namespace TicTack.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        var hasArtifacts = Array.Exists(
            args,
            static a => string.Equals(a, "--artifacts", StringComparison.OrdinalIgnoreCase)
                || a.StartsWith("--artifacts=", StringComparison.OrdinalIgnoreCase));
        IConfig config = hasArtifacts
            ? DefaultConfig.Instance
            : DefaultConfig.Instance.WithArtifactsPath(Path.Combine("perf-out", "bdn"));
        // BenchmarkDotNet 0.15.8 crashes in CsProjCoreToolchain on .NET 11 (RuntimeMoniker.NotRecognized).
        var job = Environment.Version.Major >= 11
            ? Job.ShortRun.WithToolchain(InProcessNoEmitToolchain.Instance)
            : Job.ShortRun;
        config = ManualConfig.Create(config).AddJob(job);
        BenchmarkSwitcher.FromAssembly(Assembly.GetExecutingAssembly()).Run(args, config);
    }
}
