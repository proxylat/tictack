using System;
using System.IO;
using System.Text;
using Xunit;

namespace Corpus.Tests
{
    [CollectionDefinition("ChunkIdOverride", DisableParallelization = true)]
    public sealed class ChunkIdOverrideGroup { }

    [Collection("ChunkIdOverride")]
    public sealed class SecurityHardeningCorpusTests : IDisposable
    {
        private readonly string _tempDir;

        public SecurityHardeningCorpusTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "corpus-sec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    foreach (var f in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                    }
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch { }
        }

        [Fact]
        public void WormSeal_SetsReadOnlyOnManifestAndPack()
        {
            var packsDir = Path.Combine(_tempDir, "packs");
            var manifestsDir = Path.Combine(_tempDir, "manifests");
            var key = ChunkId.EnsureKey(_tempDir);

            using (var pw = new PackWriter(packsDir, wormMode: true))
            {
                var data = Encoding.UTF8.GetBytes("worm-test-blob");
                var id = ChunkId.ComputeId(data, key);
                pw.Add(id, data, data.Length, 0);
                pw.Complete();
            }

            var manifest = new SnapshotManifest
            {
                Generation = 1,
                Name = "worm-test",
                ChunkMib = 4,
                VolumeLength = 14,
            };
            var mPath = ManifestStore.Save(manifestsDir, manifest, key, wormMode: true);

            Assert.True((File.GetAttributes(mPath) & FileAttributes.ReadOnly) != 0);
            foreach (var p in Directory.EnumerateFiles(packsDir, "*.pack"))
                Assert.True((File.GetAttributes(p) & FileAttributes.ReadOnly) != 0);
        }

        [Fact]
        public void OffStoreKeyPath_CreatesAndLoadsKeyOutsideStore()
        {
            var storeDir = Path.Combine(_tempDir, "store");
            var extKeyPath = Path.Combine(_tempDir, "keys", "external-id.key");
            Directory.CreateDirectory(storeDir);

            try
            {
                ChunkId.ConfigureOverride(extKeyPath, null);
                var k1 = ChunkId.EnsureKey(storeDir);
                Assert.True(File.Exists(extKeyPath));
                Assert.False(File.Exists(Path.Combine(storeDir, "id.key")));
                var k2 = ChunkId.EnsureKey(storeDir);
                Assert.Equal(k1, k2);
            }
            finally
            {
                ChunkId.ConfigureOverride(null, null);
            }
        }

        [Fact]
        public void AtomicFile_WritesAndLeavesNoTempFiles()
        {
            var path = Path.Combine(_tempDir, "meta.json");
            AtomicFile.WriteAllText(path, "{\"ok\":1}");
            Assert.Equal("{\"ok\":1}", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

            // overwrite: false throws when target already exists and leaves no .tmp behind.
            Assert.ThrowsAny<IOException>(() => AtomicFile.WriteAllText(path, "{\"ok\":2}", overwrite: false));
            Assert.Equal("{\"ok\":1}", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        }

        [Fact]
        public void StoreImage_BelowMinFreeBytes_FailsFastBeforeWriting()
        {
            var storeRoot = Path.Combine(_tempDir, "low-space-store");
            var vol = Path.Combine(_tempDir, "vol.img");
            File.WriteAllBytes(vol, new byte[1024 * 1024]);

            using var store = new Store(storeRoot, Path.Combine(_tempDir, "db.db"), 1, 3, new TestLogger())
            {
                MinFreeBytes = 512L * 1024 * 1024,
                FreeSpaceOverride = _ => 10L * 1024 * 1024,
            };

            Assert.Throws<IOException>(() => store.Image(new FileBlockSource(vol), "low-space"));
        }

        [Fact]
        public void PartitionTable_OversizedGptEntryCount_ThrowsInvalidDataException()
        {
            var img = Path.Combine(_tempDir, "bad-gpt.img");
            var buf = new byte[4096];
            // Protective MBR partition entry: type 0xEE at offset 446+4 = 450
            buf[450] = 0xEE;
            // GPT header at LBA 1 (offset 512): signature "EFI PART"
            System.Text.Encoding.ASCII.GetBytes("EFI PART").CopyTo(buf, 512);
            BitConverter.TryWriteBytes(buf.AsSpan(512 + 12, 4), 92); // headerSize
            BitConverter.TryWriteBytes(buf.AsSpan(512 + 72, 8), 2L); // entriesLba
            BitConverter.TryWriteBytes(buf.AsSpan(512 + 80, 4), int.MaxValue); // entryCount
            BitConverter.TryWriteBytes(buf.AsSpan(512 + 84, 4), 128); // entrySize
            // Compute CRC32 of 92-byte header (with CRC field at +16 zeroed)
            uint crc = PartitionTable.Crc32(buf.AsSpan(512, 92));
            BitConverter.TryWriteBytes(buf.AsSpan(512 + 16, 4), crc);
            File.WriteAllBytes(img, buf);

            using var fs = File.OpenRead(img);
            Assert.Throws<InvalidDataException>(() => PartitionTable.ReadFromStream(fs, 0, buf.Length, new TestLogger()));
        }

        [Fact]
        public void MftAttributeList_SignExtendedValLen_ThrowsInvalidDataException()
        {
            var record = new byte[1024];
            System.Text.Encoding.ASCII.GetBytes("FILE").CopyTo(record, 0);
            BitConverter.TryWriteBytes(record.AsSpan(20, 2), (ushort)56); // first attr offset
            BitConverter.TryWriteBytes(record.AsSpan(24, 4), 1024); // bytes used
            // Attribute at 56: type 0x20 ($ATTRIBUTE_LIST), length 64, resident (0)
            BitConverter.TryWriteBytes(record.AsSpan(56, 4), 0x20u);
            BitConverter.TryWriteBytes(record.AsSpan(60, 4), 64);
            record[64] = 0; // resident
            BitConverter.TryWriteBytes(record.AsSpan(72, 4), 0x80000001u); // valLen (sign-extended if cast to int)
            BitConverter.TryWriteBytes(record.AsSpan(76, 2), (ushort)24); // valOff
            // End marker at 120
            BitConverter.TryWriteBytes(record.AsSpan(120, 4), 0xFFFFFFFFu);

            Assert.Throws<InvalidDataException>(() => MftAttributeList.ReadEntries(record, 4096, null));
        }
    }
}
