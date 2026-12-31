namespace Corpus;

public sealed class AttrListWiringTests
{
    private const int Bpr = 1024;
    private const int Bpc = 4096;
    private const uint FileAttr = 0x20;
    private static readonly List<(long StartLcn, long ClusterCount)> MftRuns = [(0, 100)];

    private static ulong Frn(long recNo) => ((ulong)(700 + recNo) << 48) | (ulong)recNo;
    private static long RecNo(ulong fileRef) => (long)(fileRef & 0xFFFF_FFFF_FFFF);

    private static byte[] ResidentList(ulong extFrn, uint attrType = 0x80u)
    {
        using var ms = new MemoryStream(50);
        using var bw = new BinaryWriter(ms);
        bw.Write(0x20u); bw.Write(50u); bw.Write(0L); bw.Write(26u); bw.Write((ushort)24); bw.Write((ushort)0);
        bw.Write(attrType); bw.Write((ushort)26); bw.Write((ushort)0); bw.Write(0L); bw.Write(extFrn); bw.Write((ushort)0);
        return ms.ToArray();
    }

    private static (byte[] Attr, byte[] Cluster) NonResidentList(ulong extFrn, long clusterLcn)
    {
        var runs = MftRecordBuilder.EncodeRuns((1, clusterLcn));
        var a = new byte[64 + runs.Length];
        BitConverter.TryWriteBytes(a.AsSpan(0, 4), 0x20u);
        BitConverter.TryWriteBytes(a.AsSpan(4, 4), (uint)a.Length);
        a[8] = 1;
        BitConverter.TryWriteBytes(a.AsSpan(32, 2), (ushort)64);
        BitConverter.TryWriteBytes(a.AsSpan(48, 8), 26L);
        Buffer.BlockCopy(runs, 0, a, 64, runs.Length);
        var cluster = new byte[Bpc];
        BitConverter.TryWriteBytes(cluster.AsSpan(0, 4), 0x80u);
        BitConverter.TryWriteBytes(cluster.AsSpan(4, 2), (ushort)26);
        BitConverter.TryWriteBytes(cluster.AsSpan(16, 8), extFrn);
        return (a, cluster);
    }

    private static Dictionary<long, byte[]> BaseRecords(out List<MftEnumEntry> entries)
    {
        entries =
        [
            new(Frn(100), 5, "pagefile.sys", FileAttr),
            new(Frn(104), 5, "hiberfil.sys", FileAttr),
        ];
        var records = new Dictionary<long, byte[]>();
        for (var i = 0; i < 16; i++)
            records[i] = MftRecordBuilder.LiveFlags(Bpr, 1, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 10 + i))));
        records[100] = MftRecordBuilder.LiveFlags(Bpr, (ushort)800, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 1100))));
        records[104] = MftRecordBuilder.LiveFlags(Bpr, (ushort)804, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 1104))));
        return records;
    }

    [Fact]
    public void BuildForVolume_ResidentAndNonResident_ResolveViaReaders()
    {
        var records = BaseRecords(out var entries);
        records[100] = MftRecordBuilder.LiveFlags(Bpr, 800, 1, ResidentList(Frn(120)));
        records[120] = MftRecordBuilder.LiveFlags(Bpr, 820, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 5000))));
        var (nrAttr, cluster) = NonResidentList(Frn(121), 900);
        records[104] = MftRecordBuilder.LiveFlags(Bpr, 804, 1, nrAttr);
        records[121] = MftRecordBuilder.LiveFlags(Bpr, 821, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 5001))));

        using var vol = new FakeVol(entries, records, lcn => lcn == 900 ? cluster : throw new IOException("bad lcn"));
        var log = new TestLogger();
        var res = MftExclusionResolver.BuildForVolume(["pagefile.sys", "hiberfil.sys"], vol, log);
        var lcns = res.ExcludedRuns().Select(r => r.StartLcn).ToHashSet();
        Assert.Contains(5000L, lcns);
        Assert.Contains(5001L, lcns);
        Assert.DoesNotContain(log.Messages, m => m.StartsWith("WRN:", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildForVolume_UnreadableExcludedRecord_SkipsOnlyThatRecord()
    {
        var records = BaseRecords(out var entries);
        var (nrAttr, _) = NonResidentList(Frn(121), 999);
        records[104] = MftRecordBuilder.LiveFlags(Bpr, 804, 1, nrAttr);

        using var vol = new FakeVol(entries, records, _ => throw new IOException("corrupt cluster"));
        var log = new TestLogger();
        var res = MftExclusionResolver.BuildForVolume(["pagefile.sys", "hiberfil.sys"], vol, log);
        var lcns = res.ExcludedRuns().Select(r => r.StartLcn).ToHashSet();
        Assert.Contains(1100L, lcns);
        Assert.Contains(log.Messages, m => m.StartsWith("WRN:", StringComparison.Ordinal) && m.Contains("FRN 104", StringComparison.Ordinal));
    }

    [Fact]
    public void ExtentNameIndex_AttrList_UsesClusterReaderAndIsolatesFault()
    {
        var records = BaseRecords(out var entries);
        var (goodAttr, cluster) = NonResidentList(Frn(121), 777);
        var (badAttr, _) = NonResidentList(Frn(122), 888);
        records[100] = MftRecordBuilder.LiveFlags(Bpr, 800, 1, goodAttr);
        records[121] = MftRecordBuilder.LiveFlags(Bpr, 821, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 6100))));
        records[104] = MftRecordBuilder.LiveFlags(Bpr, 804, 1, badAttr);

        using var vol = new FakeVol(entries, records, lcn => lcn == 777 ? cluster : throw new IOException("bad"));
        var idx = ExtentNameIndex.FromVolume(vol);
        Assert.NotNull(idx);
        Assert.Equal("pagefile.sys", idx!.Lookup(6100L * Bpc));
    }

    [Fact]
    public void MftDigest_NonResidentAttrList_StaysIncremental()
    {
        var records = BaseRecords(out var entries);
        var extFrn = (1UL << 48) | 17UL;
        var (nrAttr, cluster) = NonResidentList(extFrn, 500);
        records[16] = MftRecordBuilder.LiveFlags(Bpr, 1, 1, nrAttr);
        records[17] = MftRecordBuilder.LiveFlags(Bpr, 1, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 2000))));
        using var parentVol = new FakeVol(entries, records, lcn => lcn == 500 ? cluster : throw new IOException("bad"), recordCount: 18);
        var log = new TestLogger();
        var (groups, skipRecords) = MftDigest.ComputeGroupsAndRecords(parentVol, parentVol, 1024 * 1024, log);
        var parent = new SnapshotManifest
        {
            Generation = 1,
            Name = "p",
            MftRecordBytes = Bpr,
            MftChunkDigests = groups,
            MftRecordDigests = skipRecords,
            MftRecordDigestVersion = MftDigest.SkipRecordVersion,
        };
        records[17] = MftRecordBuilder.LiveFlags(Bpr, 1, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 3000))));
        using var curVol = new FakeVol(entries, records, lcn => lcn == 500 ? cluster : throw new IOException("bad"), recordCount: 18);
        var plan = MftDigestPlanner.PlanDirty(curVol, parent, 1024 * 1024, log);
        Assert.True(plan != null, string.Join(" | ", log.Messages));
        Assert.Contains((3000L * Bpc) / (1024 * 1024), plan!.Value.Dirty);
    }

    [Fact]
    public void BuildForVolume_DirAttrListIndexAllocation_NeverExcluded()
    {
        var records = BaseRecords(out var entries);
        entries.Add(new(Frn(105), 5, "Temp", MftPathResolver.FileAttributeDirectory));
        entries.Add(new(Frn(106), Frn(105), "junk.tmp", FileAttr));
        records[105] = MftRecordBuilder.LiveFlags(Bpr, 805, 3, ResidentList(Frn(122), 0xA0u));
        records[122] = MftRecordBuilder.LiveFlags(Bpr, 822, 3, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 7000)), type: 0xA0u));
        records[106] = MftRecordBuilder.LiveFlags(Bpr, 806, 1, MftRecordBuilder.DataAttr(true, MftRecordBuilder.EncodeRuns((1, 7001))));

        using var vol = new FakeVol(entries, records, _ => throw new IOException("unused"));
        using var wrapped = new VssBlockSource("fake", 4096, Bpc, _ => vol);
        Assert.NotNull(((IMftVolume)wrapped).ClusterReader);
        var res = MftExclusionResolver.BuildForVolume(["Temp"], wrapped, new TestLogger());
        var lcns = res.ExcludedRuns().Select(r => r.StartLcn).ToHashSet();
        Assert.DoesNotContain(7000L, lcns);
        Assert.Contains(7001L, lcns);
    }

    private sealed class FakeVol(
        IReadOnlyList<MftEnumEntry> entries,
        Dictionary<long, byte[]> records,
        Func<long, byte[]> readCluster,
        long recordCount = 200) : IMftVolume
    {
        public int BytesPerRecord => Bpr;
        public int BytesPerCluster => Bpc;
        public long RecordCount => recordCount;
        public IReadOnlyList<(long StartLcn, long ClusterCount)> MftRuns => AttrListWiringTests.MftRuns;
        public Func<long, byte[]>? ClusterReader => readCluster;
        public IReadOnlyList<MftEnumEntry> Enumerate() => entries;
        public byte[] GetRecordBytes(ulong fileRef) => records[RecNo(fileRef)];
        public void Dispose() { }
    }
}
