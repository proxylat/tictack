using System;
using System.Diagnostics.Tracing;
using System.Threading;

namespace Corpus
{
    // Zero-overhead in-process telemetry consumed out-of-proc via
    //   dotnet-counters monitor -p <pid> --counters Corpus
    // Always-on Interlocked ops cost nanoseconds; Stopwatch timing at call
    // sites runs only when IsEnabled() is true.
    [EventSource(Name = "Corpus")]
    public sealed class CorpusEventSource : EventSource
    {
        public static readonly CorpusEventSource Log = new CorpusEventSource();

        private long _chunksRead;
        private long _chunksWritten;
        private long _chunksDeduped;
        private long _bytesIn;
        private long _bytesStored;
        private long _gcReclaimedBytes;

        private readonly IncrementingPollingCounter _chunksReadCounter;
        private readonly IncrementingPollingCounter _chunksWrittenCounter;
        private readonly IncrementingPollingCounter _chunksDedupedCounter;
        private readonly IncrementingPollingCounter _bytesInCounter;
        private readonly IncrementingPollingCounter _bytesStoredCounter;
        private readonly IncrementingPollingCounter _gcReclaimedCounter;

        private readonly EventCounter _vssSnapshotMs;
        private readonly EventCounter _ntfsBitmapMs;
        private readonly EventCounter _usnDeltaMs;
        private readonly EventCounter _mftParseMs;
        private readonly EventCounter _chunkSplitMs;
        private readonly EventCounter _compressMs;
        private readonly EventCounter _deltaEncodeMs;
        private readonly EventCounter _rsParityMs;
        private readonly EventCounter _packWriteMs;
        private readonly EventCounter _exportMs;
        private readonly EventCounter _verifyMs;
        private readonly EventCounter _gcMs;

        private CorpusEventSource()
        {
            _chunksReadCounter = new IncrementingPollingCounter("chunks-read", this, () => Interlocked.Read(ref _chunksRead))
            {
                DisplayName = "Chunks read",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _chunksWrittenCounter = new IncrementingPollingCounter("chunks-written", this, () => Interlocked.Read(ref _chunksWritten))
            {
                DisplayName = "Chunks written",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _chunksDedupedCounter = new IncrementingPollingCounter("chunks-deduped", this, () => Interlocked.Read(ref _chunksDeduped))
            {
                DisplayName = "Chunks deduped",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _bytesInCounter = new IncrementingPollingCounter("bytes-in", this, () => Interlocked.Read(ref _bytesIn))
            {
                DisplayName = "Bytes in",
                DisplayUnits = "B",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _bytesStoredCounter = new IncrementingPollingCounter("bytes-stored", this, () => Interlocked.Read(ref _bytesStored))
            {
                DisplayName = "Bytes stored",
                DisplayUnits = "B",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _gcReclaimedCounter = new IncrementingPollingCounter("gc-reclaimed-bytes", this, () => Interlocked.Read(ref _gcReclaimedBytes))
            {
                DisplayName = "GC reclaimed bytes",
                DisplayUnits = "B",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };

            _vssSnapshotMs = NewTimer("vss-snapshot-ms", "VSS snapshot");
            _ntfsBitmapMs = NewTimer("ntfs-bitmap-ms", "NTFS $Bitmap");
            _usnDeltaMs = NewTimer("usn-delta-ms", "NTFS USN delta");
            _mftParseMs = NewTimer("mft-parse-ms", "NTFS $MFT parse");
            _chunkSplitMs = NewTimer("chunk-split-ms", "Chunk split");
            _compressMs = NewTimer("compress-ms", "Compress");
            _deltaEncodeMs = NewTimer("delta-encode-ms", "Zstd delta encode");
            _rsParityMs = NewTimer("rs-parity-ms", "RS parity");
            _packWriteMs = NewTimer("pack-write-ms", "Pack write");
            _exportMs = NewTimer("export-ms", "Export");
            _verifyMs = NewTimer("verify-ms", "Verify");
            _gcMs = NewTimer("gc-ms", "GC");
        }

        private EventCounter NewTimer(string name, string display) => new(name, this)
        {
            DisplayName = display,
            DisplayUnits = "ms"
        };

        // Every public helper must stay [NonEvent] so EventSource does not
        // treat it as an ETW event method and silently disable counters.
        [NonEvent]
        public void ChunkRead(long bytes)
        {
            Interlocked.Increment(ref _chunksRead);
            Interlocked.Add(ref _bytesIn, bytes);
        }

        [NonEvent]
        public void ChunkWritten(long plainBytes, long storedBytes)
        {
            Interlocked.Increment(ref _chunksWritten);
            Interlocked.Add(ref _bytesIn, plainBytes);
            Interlocked.Add(ref _bytesStored, storedBytes);
        }

        [NonEvent]
        public void ChunkDeduped(long plainBytes)
        {
            Interlocked.Increment(ref _chunksDeduped);
            Interlocked.Add(ref _bytesIn, plainBytes);
        }

        [NonEvent]
        public void GcReclaimed(long bytes) => Interlocked.Add(ref _gcReclaimedBytes, bytes);

        [NonEvent] public void VssSnapshotCompleted(double ms) => _vssSnapshotMs.WriteMetric((float)ms);
        [NonEvent] public void NtfsBitmapCompleted(double ms) => _ntfsBitmapMs.WriteMetric((float)ms);
        [NonEvent] public void UsnDeltaCompleted(double ms) => _usnDeltaMs.WriteMetric((float)ms);
        [NonEvent] public void MftParseCompleted(double ms) => _mftParseMs.WriteMetric((float)ms);
        [NonEvent] public void ChunkSplitCompleted(double ms) => _chunkSplitMs.WriteMetric((float)ms);
        [NonEvent] public void CompressCompleted(double ms) => _compressMs.WriteMetric((float)ms);
        [NonEvent] public void DeltaEncodeCompleted(double ms) => _deltaEncodeMs.WriteMetric((float)ms);
        [NonEvent] public void RsParityCompleted(double ms) => _rsParityMs.WriteMetric((float)ms);
        [NonEvent] public void PackWriteCompleted(double ms) => _packWriteMs.WriteMetric((float)ms);
        [NonEvent] public void ExportCompleted(double ms) => _exportMs.WriteMetric((float)ms);
        [NonEvent] public void VerifyCompleted(double ms) => _verifyMs.WriteMetric((float)ms);
        [NonEvent] public void GcCompleted(double ms) => _gcMs.WriteMetric((float)ms);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _chunksReadCounter.Dispose();
                _chunksWrittenCounter.Dispose();
                _chunksDedupedCounter.Dispose();
                _bytesInCounter.Dispose();
                _bytesStoredCounter.Dispose();
                _gcReclaimedCounter.Dispose();
                _vssSnapshotMs.Dispose();
                _ntfsBitmapMs.Dispose();
                _usnDeltaMs.Dispose();
                _mftParseMs.Dispose();
                _chunkSplitMs.Dispose();
                _compressMs.Dispose();
                _deltaEncodeMs.Dispose();
                _rsParityMs.Dispose();
                _packWriteMs.Dispose();
                _exportMs.Dispose();
                _verifyMs.Dispose();
                _gcMs.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
