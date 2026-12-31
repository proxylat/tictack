namespace Corpus;

// orchestrated layout-recreate + bootloader reinstall. All drive
// the fake runner (Linux-green); the real runner's Windows gate is pinned by
// the Linux-throws test, the on-box run is a VM step (see lane summary).
public sealed class BootRepairRecoveryTests : IDisposable
{
    private const int Mib = 1024 * 1024;
    private readonly string _dir;
    private readonly string _storeRoot;
    private readonly string _dbPath;

    public BootRepairRecoveryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "CorpusTest_bootrepair_" + Guid.NewGuid());
        _storeRoot = Path.Combine(_dir, "store");
        _dbPath = Path.Combine(_dir, "state", "corpus-chunks.db");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static DiskLayout GoodLayout() => new()
    {
        SchemaVersion = 1,
        Generation = 3,
        DiskNumber = 0,
        DiskGuid = Guid.NewGuid().ToString("D"),
        DiskSizeBytes = 64L * Mib,
        SectorSizeBytes = 512,
        Style = "gpt",
        Partitions = new List<PartitionRecord>
        {
            new()
            {
                PartitionNumber = 1, Name = "EFI system partition",
                TypeGuid = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b", UniqueGuid = Guid.NewGuid().ToString("D"),
                FirstLba = 2048, LastLba = 206847, OffsetBytes = Mib, LengthBytes = 260L * Mib,
                Filesystem = "fat32", PartitionKey = "disk0p1:esp",
            },
            new()
            {
                PartitionNumber = 2, Name = "Microsoft reserved partition",
                TypeGuid = "e3c9e316-0b5c-4db8-817d-f92df00215ae", UniqueGuid = Guid.NewGuid().ToString("D"),
                FirstLba = 206848, LastLba = 239615, OffsetBytes = 261L * Mib, LengthBytes = 16L * Mib,
                Filesystem = "none", Skipped = true, SkipReason = "msr-reserved", PartitionKey = "disk0p2:msr",
            },
            new()
            {
                PartitionNumber = 3, Name = "Basic data partition",
                TypeGuid = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", UniqueGuid = Guid.NewGuid().ToString("D"),
                FirstLba = 239616, LastLba = 251903, OffsetBytes = 277L * Mib, LengthBytes = 6L * Mib,
                Filesystem = "ntfs", PartitionKey = "disk0p3:os",
            },
        },
    };

    [Fact]
    public void Repair_Fake_RecreatesLayoutAndBootloader()
    {
        var log = new TestLogger();
        var fake = new FakeBootRepairRunner();

        Assert.Equal(0, BootRepairOrchestrator.Repair(GoodLayout(), fake, log));

        Assert.Contains(fake.Calls, c => c.StartsWith("ApplyLayout:", StringComparison.Ordinal));
        Assert.Contains("LocateVolumes", fake.Calls);
        Assert.Contains("FirmwareType", fake.Calls);
        Assert.Contains(fake.Calls, c => c.StartsWith("InstallBootloader:", StringComparison.Ordinal));
        Assert.Contains(fake.Calls, c => c.StartsWith("CheckBootFiles:", StringComparison.Ordinal));
        var output = string.Join("\n", log.Messages);
        Assert.Contains("boot files verified", output);
    }

    [Fact]
    public void Repair_RefusesMissingEsp_BeforeAnyCall()
    {
        var layout = GoodLayout();
        layout.Partitions.RemoveAt(0);
        var log = new TestLogger();
        var fake = new FakeBootRepairRunner();

        Assert.Equal(1, BootRepairOrchestrator.Repair(layout, fake, log));
        Assert.Empty(fake.Calls);
        Assert.Contains("ESP", string.Join("\n", log.Messages));
    }

    [Fact]
    public void Repair_RefusesLegacyFirmware_BeforeApply()
    {
        var log = new TestLogger();
        var fake = new FakeBootRepairRunner { Firmware = "Legacy" };

        Assert.Equal(1, BootRepairOrchestrator.Repair(GoodLayout(), fake, log));
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("ApplyLayout:", StringComparison.Ordinal));
        Assert.Contains("Legacy", string.Join("\n", log.Messages));
    }

    [Fact]
    public void Repair_RunnerFailure_Returns1()
    {
        var log = new TestLogger();
        var fake = new FakeBootRepairRunner { ThrowOnApply = true };

        Assert.Equal(1, BootRepairOrchestrator.Repair(GoodLayout(), fake, log));
        Assert.Contains("boot repair failed", string.Join("\n", log.Messages));
    }

    [Fact]
    public void Plan_ContainsDiskpartAndBcdboot()
    {
        var gptPlan = BootRepairOrchestrator.Plan(GoodLayout(), 0);
        Assert.Contains("create partition efi", gptPlan);
        Assert.Contains("/f UEFI /c /nofirmwaresync", gptPlan);

        var mbr = GoodLayout();
        mbr.Style = "mbr";
        var mbrPlan = BootRepairOrchestrator.Plan(mbr, 0);
        Assert.Contains("/f BIOS", mbrPlan);
        Assert.Contains("bootsect /nt60", mbrPlan);
        Assert.DoesNotContain("/c /nofirmwaresync", mbrPlan);
    }

    [Fact]
    public void RestoreDisk_RepairBoot_Fake_Orchestrates()
    {
        // End-to-end through RestoreDisk with a file stand-in target: data
        // restores, then the fake repair runs (no manual printout needed).
        var espPath = Path.Combine(_dir, "esp.img");
        var sysPath = Path.Combine(_dir, "sys.img");
        File.WriteAllBytes(espPath, new byte[1 * Mib]);
        File.WriteAllBytes(sysPath, new byte[2 * Mib]);
        DiskLayout layout;
        using (var store = new Store(_storeRoot, _dbPath, 1, 3, new TestLogger()))
        using (var esp = new FileBlockSource(espPath))
        using (var sys = new FileBlockSource(sysPath))
        {
            // Compact real-scale layout ( extents end at 219 MiB): ESP at the
            // 200 MiB floor, MSR 16 MiB, OS 2 MiB; FirstLba*512 == OffsetBytes.
            layout = store.ImageDisk(0, "disk0", new DiskImageOptions(), new DiskCapturePlan("guid-repair", 232L * Mib, 512,
                new List<PartitionImageInput>
                {
                    new(1, "EFI system partition", "c12a7328-f81f-11d2-ba4b-00a0c93ec93b",
                        Guid.NewGuid().ToString("D"), 2048, 411647, Mib, 200L * Mib, "fat32", false, null, esp, null),
                    new(2, "Microsoft reserved partition", "e3c9e316-0b5c-4db8-817d-f92df00215ae",
                        Guid.NewGuid().ToString("D"), 411648, 444415, 201L * Mib, 16L * Mib, "none", true, "msr-reserved", null, null),
                    new(3, "Basic data partition", "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                        Guid.NewGuid().ToString("D"), 444416, 448511, 217L * Mib, 2L * Mib, "ntfs", false, null, sys, null),
                }));
        }

        // ESP source is 1 MiB but the layout claims 200 MiB: restore streams
        // the 1 MiB manifest and logs the length mismatch (Warn); verify is
        // skipped — this test pins the repair tail, not extent bytes.
        var target = Path.Combine(_dir, "disk.img");
        using (var f = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read))
            f.SetLength(232L * Mib);
        var log = new TestLogger();
        var fake = new FakeBootRepairRunner();
        using (var store = new Store(_storeRoot, _dbPath, 1, 3, log))
        {
            // Disk spec with a file-backed factory: the repair gate sees a
            // disk target, bytes land in the file.
            var orch = new RestoreOrchestrator(store, log, _ => new FileBlockTarget(target));
            using var t = new FileBlockTarget(target);
            var rc = orch.RestoreDisk(new DiskRestoreOptions(
                LayoutGen: layout.Generation, Target: "2", StorePath: _storeRoot, IndexPath: _dbPath,
                ConfirmToken: BootDiskGuard.TargetToken(t.DisplayName, t.Capacity),
                AllowBootDisk: false, SkipVerify: true, DryRun: false, RepairBoot: true, BootRunner: fake));
            Assert.Equal(0, rc);
        }
        Assert.Contains(fake.Calls, c => c.StartsWith("ApplyLayout:", StringComparison.Ordinal));
        Assert.Contains("boot repair: boot files verified", string.Join("\n", log.Messages));
    }

    // Subset-restore fixtures: 4 partitions with distinct fills (ESP 0xE5,
    // OS 0x03, DATA 0xD4) on an 8 MiB disk, so untouched ranges are
    // distinguishable from restored bytes and from the 0xAA prefill.
    private DiskLayout ImageSubsetLayout(string tag)
    {
        var espPath = Path.Combine(_dir, tag + "-esp.img");
        var sysPath = Path.Combine(_dir, tag + "-sys.img");
        var dataPath = Path.Combine(_dir, tag + "-data.img");
        File.WriteAllBytes(espPath, Filled(1 * Mib, 0xE5));
        File.WriteAllBytes(sysPath, Filled(2 * Mib, 0x03));
        File.WriteAllBytes(dataPath, Filled(3 * Mib, 0xD4));
        using var store = new Store(_storeRoot, _dbPath, 1, 3, new TestLogger());
        using var esp = new FileBlockSource(espPath);
        using var sys = new FileBlockSource(sysPath);
        using var data = new FileBlockSource(dataPath);
        return store.ImageDisk(0, "disk0", new DiskImageOptions(), new DiskCapturePlan("guid-subset-" + tag, 8L * Mib, 512,
            new List<PartitionImageInput>
            {
                new(1, "EFI system partition", "c12a7328-f81f-11d2-ba4b-00a0c93ec93b",
                    Guid.NewGuid().ToString("D"), 2048, 4095, Mib, 1L * Mib, "fat32", false, null, esp, null),
                new(2, "Microsoft reserved partition", "e3c9e316-0b5c-4db8-817d-f92df00215ae",
                    Guid.NewGuid().ToString("D"), 4096, 6143, 2L * Mib, 1L * Mib, "none", true, "msr-reserved", null, null),
                new(3, "Basic data partition", "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Guid.NewGuid().ToString("D"), 6144, 10239, 3L * Mib, 2L * Mib, "ntfs", false, null, sys, null),
                new(4, "Basic data partition", "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Guid.NewGuid().ToString("D"), 10240, 16383, 5L * Mib, 3L * Mib, "ntfs", false, null, data, null),
            }));
    }

    private static byte[] Filled(int bytes, byte fill)
    {
        var buf = new byte[bytes];
        Array.Fill(buf, fill);
        return buf;
    }

    private static void AssertRange(byte[] all, long offset, long length, byte fill, string what)
    {
        for (long i = offset; i < offset + length; i++)
            Assert.True(all[i] == fill, $"{what}: byte {i} is 0x{all[i]:X2}, want fill 0x{fill:X2}");
    }

    private int RunSubsetRestore(DiskLayout layout, string target, List<int>? parts, TestLogger log,
        bool dryRun = false, bool repairBoot = false, IBootRepairRunner? runner = null)
    {
        using var store = new Store(_storeRoot, _dbPath, 1, 3, log);
        var orch = new RestoreOrchestrator(store, log, path => new FileBlockTarget(path));
        using var t = new FileBlockTarget(target);
        return orch.RestoreDisk(new DiskRestoreOptions(
            LayoutGen: layout.Generation, Target: target, StorePath: _storeRoot, IndexPath: _dbPath,
            ConfirmToken: BootDiskGuard.TargetToken(t.DisplayName, t.Capacity),
            AllowBootDisk: false, SkipVerify: false, DryRun: dryRun, RepairBoot: repairBoot,
            BootRunner: runner, Partitions: parts));
    }

    [Fact]
    public void RestoreDisk_Partitions_RestoresSubsetOnly()
    {
        var layout = ImageSubsetLayout("only");
        var target = Path.Combine(_dir, "subset.img");
        File.WriteAllBytes(target, Filled(8 * Mib, 0xAA));
        var log = new TestLogger();

        Assert.Equal(0, RunSubsetRestore(layout, target, new List<int> { 3 }, log));

        var all = File.ReadAllBytes(target);
        AssertRange(all, 3L * Mib, 2L * Mib, 0x03, "OS extent");
        AssertRange(all, 1L * Mib, 1L * Mib, 0xAA, "ESP extent (unselected)");
        AssertRange(all, 2L * Mib, 1L * Mib, 0xAA, "MSR extent (structural, no bytes)");
        AssertRange(all, 5L * Mib, 3L * Mib, 0xAA, "DATA extent (unselected)");
        var output = string.Join("\n", log.Messages);
        Assert.Contains("partitions 3 selected", output);
        Assert.Contains("auto-included", output);
    }

    [Fact]
    public void RestoreDisk_Partitions_UnknownNumber_RefusesLoud()
    {
        var layout = ImageSubsetLayout("unknown");
        var target = Path.Combine(_dir, "unknown.img");
        File.WriteAllBytes(target, Filled(8 * Mib, 0xAA));
        var log = new TestLogger();

        Assert.Equal(1, RunSubsetRestore(layout, target, new List<int> { 3, 9 }, log));

        var output = string.Join("\n", log.Messages);
        Assert.Contains("no partition(s) 9", output);
        Assert.Contains("has: 1,2,3,4", output);
        Assert.Equal(0xAA, File.ReadAllBytes(target)[3 * Mib]); // nothing written
    }

    [Fact]
    public void RestoreDisk_Partitions_SkippedOnly_RefusesLoud()
    {
        var layout = ImageSubsetLayout("skipped");
        var target = Path.Combine(_dir, "skipped.img");
        File.WriteAllBytes(target, Filled(8 * Mib, 0xAA));
        var log = new TestLogger();

        Assert.Equal(1, RunSubsetRestore(layout, target, new List<int> { 2 }, log));

        Assert.Contains("selects no data", string.Join("\n", log.Messages));
    }

    [Fact]
    public void RestoreDisk_Partitions_SmallerTarget_PassesFitPreflight()
    {
        // The PE case: a target smaller than the source disk passes when it
        // covers the selected extents (OS ends at 5 MiB of an 8 MiB disk).
        var layout = ImageSubsetLayout("small");
        var target = Path.Combine(_dir, "small.img");
        File.WriteAllBytes(target, Filled(5 * Mib, 0xAA));
        var log = new TestLogger();

        Assert.Equal(0, RunSubsetRestore(layout, target, new List<int> { 3 }, log));

        var all = File.ReadAllBytes(target);
        AssertRange(all, 3L * Mib, 2L * Mib, 0x03, "OS extent");
    }

    [Fact]
    public void RestoreDisk_Partitions_DryRun_ScriptOmitsUnselected()
    {
        var layout = ImageSubsetLayout("dry");
        var target = Path.Combine(_dir, "dry.img");
        File.WriteAllBytes(target, Filled(8 * Mib, 0xAA));
        var log = new TestLogger();

        Assert.Equal(0, RunSubsetRestore(layout, target, new List<int> { 3, 4 }, log, dryRun: true));

        var script = File.ReadAllText(target + ".diskpart.txt");
        Assert.Contains("create partition msr", script); // auto-included structural
        Assert.Equal(2, script.Split("create partition primary").Length - 1); // OS + DATA only
        Assert.DoesNotContain("create partition efi", script);
        Assert.Equal(0xAA, File.ReadAllBytes(target)[3 * Mib]); // dry: no bytes
    }

    [Fact]
    public void Generate_NoFormat_SkipsFormatKeepsExactOffsets()
    {
        var script = DiskpartScript.Generate(GoodLayout(), 0, formatPartitions: false);
        Assert.Contains("create partition efi size=260 offset=1024", script);
        Assert.Contains("create partition msr size=16 offset=267264", script);
        Assert.Contains("create partition primary size=6 offset=283648", script);
        Assert.DoesNotContain("format", script);
    }

    [Fact]
    public void Generate_Default_FormatsPrimaries()
    {
        var script = DiskpartScript.Generate(GoodLayout(), 0);
        Assert.Contains("format fs=fat32 quick", script);
        Assert.Contains("format fs=ntfs quick", script);
    }

    [Fact]
    public void Generate_NonAlignedRefusesLoud()
    {
        var oddLen = GoodLayout();
        oddLen.Partitions[2].LengthBytes = 6L * Mib + 512;
        var ex = Assert.Throws<InvalidDataException>(() => DiskpartScript.Generate(oddLen, 0));
        Assert.Contains("MiB-exact", ex.Message);
        var oddOff = GoodLayout();
        oddOff.Partitions[2].OffsetBytes = 277L * Mib + 512;
        var ex2 = Assert.Throws<InvalidDataException>(() => DiskpartScript.Generate(oddOff, 0));
        Assert.Contains("KiB-exact", ex2.Message);
    }

    [Fact]
    public void Generate_RemovesAutoMsrBeforeCreates()
    {
        // convert gpt auto-creates a front MSR that collides with an
        // offset-exact ESP: the script must delete partition 1 after
        // convert and before the first create (proven on-box 2026-10-15).
        var script = DiskpartScript.Generate(GoodLayout(), 2);
        var convert = script.IndexOf("convert gpt", StringComparison.Ordinal);
        var del = script.IndexOf("delete partition override", StringComparison.Ordinal);
        var firstCreate = script.IndexOf("create partition", StringComparison.Ordinal);
        Assert.True(convert >= 0 && del > convert && firstCreate > del,
            "order must be convert -> delete auto-MSR -> creates:\n" + script);
    }

    [Fact]
    public void Generate_NeverAssignsLetters()
    {
        // A mounted volume locks its disk against raw-sector writes: the
        // first streamed byte dies with UnauthorizedAccessException
        // (proven on-box 2026-10-15). Letters come post-verify from
        // LocateVolumes — both script variants stay letterless.
        foreach (var formatted in new[] { true, false })
        {
            var script = DiskpartScript.Generate(GoodLayout(), 2, formatPartitions: formatted);
            foreach (var line in script.Split('\n'))
                Assert.False(line.TrimStart().StartsWith("assign", StringComparison.OrdinalIgnoreCase),
                    $"variant formatted={formatted} assigns a letter: {line}");
        }
    }

    [Fact]
    public void Generate_UsesTargetDiskNumber_NeverSource()
    {
        // The load-bearing line: layout came from disk 0, target is disk 2 —
        // a `select disk 0` here would clean the live OS. (Caught by dry-run
        // before the first orchestrated cross-disk restore.)
        var script = DiskpartScript.Generate(GoodLayout(), 2);
        Assert.Contains("select disk 2", script);
        Assert.DoesNotContain("select disk 0", script);
    }

    [Fact]
    public void Generate_NegativeTarget_Refuses()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DiskpartScript.Generate(GoodLayout(), -1));
    }

    [Fact]
    public void ApplyPhase_TargetDisk_ReachesScript()
    {
        var log = new TestLogger();
        var fake = new FakeBootRepairRunner();

        Assert.Equal(0, BootRepairOrchestrator.ApplyPhase(GoodLayout(), fake, log, 2));

        Assert.Contains("select disk 2", fake.LastScript);
        Assert.Contains("partition layout recreated on disk 2", string.Join("\n", log.Messages));
    }

    [Fact]
    public void Repair_SameDisk_UsesLayoutNumber()
    {
        var log = new TestLogger();
        var fake = new FakeBootRepairRunner();

        Assert.Equal(0, BootRepairOrchestrator.Repair(GoodLayout(), fake, log));

        Assert.Contains("select disk 0", fake.LastScript);
        Assert.Equal(0, fake.LastLocateDisk);
    }

    [Fact]
    public void BootloaderPhase_ForwardsTargetDisk()
    {
        var log = new TestLogger();
        var fake = new FakeBootRepairRunner();

        Assert.Equal(0, BootRepairOrchestrator.BootloaderPhase(GoodLayout(), fake, log, 5));

        Assert.Equal(5, fake.LastLocateDisk);
        Assert.Contains("target disk 5", string.Join("\n", log.Messages));
    }

    [Theory]
    [InlineData("2", 2)]
    [InlineData("0", 0)]
    [InlineData("\\\\.\\PhysicalDrive2", 2)]
    [InlineData("\\\\.\\physicaldrive0", 0)]
    public void TryParseTargetDisk_DiskSpecs_Parse(string spec, int expected)
    {
        Assert.Equal(expected, RestoreOrchestrator.TryParseTargetDisk(spec));
    }

    [Theory]
    [InlineData("C:\\x.img")]
    [InlineData("disk2")]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("PhysicalDrive")]
    [InlineData("\\\\.\\PhysicalDrive2x")]
    public void TryParseTargetDisk_FilesAndGarbage_Null(string spec)
    {
        Assert.Null(RestoreOrchestrator.TryParseTargetDisk(spec));
    }

    [Fact]
    public void RestoreDisk_RepairBoot_FileTarget_RefusesBeforeLoad()
    {
        // Layout gen 999 cannot exist: the refusal proves the gate runs
        // before the layout even loads (fail fast, nothing planned).
        ImageSubsetLayout("fileboot"); // store + id.key only; gen 999 never loads
        var target = Path.Combine(_dir, "fileboot.img");
        File.WriteAllBytes(target, Filled(8 * Mib, 0xAA));
        var log = new TestLogger();
        using var store = new Store(_storeRoot, _dbPath, 1, 3, log);
        var orch = new RestoreOrchestrator(store, log, path => new FileBlockTarget(path));

        var rc = orch.RestoreDisk(new DiskRestoreOptions(
            LayoutGen: 999, Target: target, StorePath: _storeRoot, IndexPath: _dbPath,
            ConfirmToken: "whatever", RepairBoot: true));

        Assert.Equal(1, rc);
        Assert.Contains("needs a disk target", string.Join("\n", log.Messages));
        Assert.Equal(0xAA, File.ReadAllBytes(target)[0]); // nothing written
    }

    // Shared event list pins the load-bearing order: diskpart clean
    // rewrites the table, so ApplyLayout MUST precede the first byte
    // streamed (streaming first would be destroyed by the recreate).
    private sealed class OrderRunner : IBootRepairRunner
    {
        private readonly List<string> _events;
        public OrderRunner(List<string> events) => _events = events;
        public void ApplyLayout(string diskpartScript) => _events.Add("apply");
        public (string WindowsDir, string EspDir) LocateVolumes(DiskLayout layout, int targetDisk) => ("D:\\Windows", "S:");
        public void InstallBootloader(string windowsDir, string espDir) { }
        public string FirmwareType() => "UEFI";
        public void CheckBootFiles(string espDir) { }
    }

    private sealed class OrderTarget : IBlockTarget
    {
        private readonly FileBlockTarget _inner;
        private readonly List<string> _events;
        public OrderTarget(string path, List<string> events) { _inner = new FileBlockTarget(path); _events = events; }
        public string DisplayName => _inner.DisplayName;
        public long Capacity => _inner.Capacity;
        public Stream OpenWrite() { _events.Add("openwrite"); return _inner.OpenWrite(); }
        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public void RestoreDisk_RepairBoot_AppliesLayoutBeforeFirstByte()
    {
        var espPath = Path.Combine(_dir, "oesp.img");
        var sysPath = Path.Combine(_dir, "osys.img");
        File.WriteAllBytes(espPath, new byte[1 * Mib]);
        File.WriteAllBytes(sysPath, new byte[2 * Mib]);
        DiskLayout layout;
        using (var store = new Store(_storeRoot, _dbPath, 1, 3, new TestLogger()))
        using (var esp = new FileBlockSource(espPath))
        using (var sys = new FileBlockSource(sysPath))
        {
            layout = store.ImageDisk(0, "disk0", new DiskImageOptions(), new DiskCapturePlan("guid-order", 232L * Mib, 512,
                new List<PartitionImageInput>
                {
                    new(1, "EFI system partition", "c12a7328-f81f-11d2-ba4b-00a0c93ec93b",
                        Guid.NewGuid().ToString("D"), 2048, 411647, Mib, 200L * Mib, "fat32", false, null, esp, null),
                    new(2, "Microsoft reserved partition", "e3c9e316-0b5c-4db8-817d-f92df00215ae",
                        Guid.NewGuid().ToString("D"), 411648, 444415, 201L * Mib, 16L * Mib, "none", true, "msr-reserved", null, null),
                    new(3, "Basic data partition", "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                        Guid.NewGuid().ToString("D"), 444416, 448511, 217L * Mib, 2L * Mib, "ntfs", false, null, sys, null),
                }));
        }

        var target = Path.Combine(_dir, "odisk.img");
        using (var f = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read))
            f.SetLength(232L * Mib);
        var log = new TestLogger();
        var events = new List<string>();
        using (var store = new Store(_storeRoot, _dbPath, 1, 3, log))
        {
            var orch = new RestoreOrchestrator(store, log, _ => new OrderTarget(target, events));
            using var t = new FileBlockTarget(target);
            var rc = orch.RestoreDisk(new DiskRestoreOptions(
                LayoutGen: layout.Generation, Target: "2", StorePath: _storeRoot, IndexPath: _dbPath,
                ConfirmToken: BootDiskGuard.TargetToken(t.DisplayName, t.Capacity),
                AllowBootDisk: false, SkipVerify: true, DryRun: false, RepairBoot: true, BootRunner: new OrderRunner(events)));
            Assert.Equal(0, rc);
        }
        var apply = events.IndexOf("apply");
        var firstWrite = events.FindIndex(e => e == "openwrite");
        Assert.True(apply >= 0, "ApplyLayout never ran: " + string.Join(",", events));
        Assert.True(firstWrite >= 0, "no bytes streamed: " + string.Join(",", events));
        Assert.True(apply < firstWrite, "layout applied after streaming started: " + string.Join(",", events));
    }

    [Fact]
    public void WindowsRunner_Linux_ThrowsPlatform()
    {
        if (OperatingSystem.IsWindows())
            return; // On-box run is a VM step, not CI.
        var runner = new WindowsBootRepairRunner(new TestLogger());
        Assert.Throws<PlatformNotSupportedException>(() => runner.ApplyLayout("select disk 0"));
        Assert.Throws<PlatformNotSupportedException>(() => runner.LocateVolumes(GoodLayout(), 0));
        Assert.Throws<PlatformNotSupportedException>(() => runner.InstallBootloader("D:\\Windows", "S:"));
        Assert.Throws<PlatformNotSupportedException>(() => runner.FirmwareType());
        Assert.Throws<PlatformNotSupportedException>(() => runner.CheckBootFiles("S:"));
    }

    [Fact]
    public void FirmwareType_BindsEntryPoint()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Same guard as NativeDisk_GetLengthBytes_BindsEntryPoint: a wrong
        // DllImport (e.g. ExactSpelling on an A/W export) throws
        // EntryPointNotFoundException instead of answering. Burns the
        // 2026-10-15 lesson: GetFirmwareEnvironmentVariable died on-box.
        var type = new WindowsBootRepairRunner(new TestLogger()).FirmwareType();
        Assert.True(type == "UEFI" || type == "Legacy", "firmware type: " + type);
    }

    [Fact]
    public void FindFreeLetter_Empty_ReturnsZ() =>
        Assert.Equal('Z', WindowsBootRepairRunner.FindFreeLetter(new HashSet<char>()));

    [Fact]
    public void FindFreeLetter_TopTaken_WalksDown() =>
        Assert.Equal('Y', WindowsBootRepairRunner.FindFreeLetter(new HashSet<char> { 'Z' }));

    [Fact]
    public void FindFreeLetter_AllButC_ReturnsC()
    {
        var taken = new HashSet<char>();
        for (var c = 'D'; c <= 'Z'; c++) taken.Add(c);
        Assert.Equal('C', WindowsBootRepairRunner.FindFreeLetter(taken));
    }

    [Fact]
    public void FindFreeLetter_Full_ReturnsNull()
    {
        // Full C..Z also proves A/B are never offered (loop never dips).
        var taken = new HashSet<char>();
        for (var c = 'C'; c <= 'Z'; c++) taken.Add(c);
        Assert.Null(WindowsBootRepairRunner.FindFreeLetter(taken));
    }
}
