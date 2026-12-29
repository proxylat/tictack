using System;
using System.IO;
using Xunit;

namespace Corpus.Tests
{
    public class SecurityAuditTests
    {
        [Fact]
        public void PackPathGuard_RejectsTraversalAndOutOfRangeStoredBytes()
        {
            var dir = Path.Combine(Path.GetTempPath(), "corpus-packs-" + Guid.NewGuid().ToString("n"));
            Assert.Throws<InvalidDataException>(() => PackPathGuard.ResolveContained(dir, "../outside.pack"));
            Assert.Throws<InvalidDataException>(() => PackPathGuard.ResolveContained(dir, @"sub\evil.pack"));
            Assert.Throws<InvalidDataException>(() => PackPathGuard.CheckedStoredBytes(-1));
            Assert.Throws<InvalidDataException>(() => PackPathGuard.CheckedStoredBytes(5_000_000_000L));
        }

        [Fact]
        public void WimScript_BuildIni_RejectsIniInjection()
        {
            Assert.Throws<ArgumentException>(() => WimScript.BuildIni(new[] { "ok\r\n[ExclusionException]\r\nevil" }));
            Assert.Throws<ArgumentException>(() => WimScript.BuildIni(new[] { "[ExclusionException]" }));
            var ok = WimScript.BuildIni(new[] { @"\pagefile.sys" });
            Assert.Contains(@"\pagefile.sys", ok, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(long.MaxValue)]
        [InlineData(long.MaxValue - 1024)]
        [InlineData(0)]
        public void AlignedCapacity_RejectsInvalidAndOverflowBounds(long length)
        {
            Assert.Throws<InvalidDataException>(() => VhdxExporter.AlignedCapacity(length));
            Assert.Throws<InvalidDataException>(() => OvfExporter.AlignedCapacity(length));
            Assert.Equal(1024L * 1024, VhdxExporter.AlignedCapacity(1));
        }

        [Fact]
        public void VolumeBitmap_WindowBits_RejectsNegativeSize()
        {
            Assert.Equal(0, VolumeBitmap.WindowBits(ok: true, bitmapSize: -10, ret: 32));
        }

        [Theory]
        [InlineData(16_777_216)]
        [InlineData(2)]
        [InlineData(-1)]
        public void PartitionTable_ParseEntries_RejectsOutOfRangeCount(int count)
        {
            var buf = new byte[128];
            Assert.Throws<ArgumentException>(() => PartitionTable.ParseEntries(buf, count));
            Assert.Empty(PartitionTable.ParseEntries(buf, 1));
        }
    }

    public sealed class StoreExportSecurityTests
    {
        [Fact]
        public void ExportToStream_RejectsPackPathTraversalFromIndex()
        {
            var dir = Path.Combine(Path.GetTempPath(), "corpus-sec-export-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(dir);
            try
            {
                var storeRoot = Path.Combine(dir, "store");
                var dbPath = Path.Combine(dir, "chunks.db");
                var volPath = Path.Combine(dir, "vol.img");
                var payload = new byte[128 * 1024];
                new Random(42).NextBytes(payload);
                File.WriteAllBytes(volPath, payload);

                using (var store = new Store(storeRoot, dbPath, 1, 1, new TestLogger()))
                using (var src = new FileBlockSource(volPath))
                    store.Image(src, "sec");

                using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "UPDATE chunks SET pack = '../outside.pack'";
                    cmd.ExecuteNonQuery();
                }

                using var store2 = new Store(storeRoot, dbPath, 1, 1, new TestLogger());
                using var ms = new MemoryStream();
                var ex = Assert.Throws<InvalidDataException>(() => store2.ExportToStream(1, ms));
                Assert.Contains("pack", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
