using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace Corpus
{
    // Per-chunk codec framing: zstd when it shrinks, raw passthrough when it
    // doesn't (incompressible chunks must not grow from framing overhead).
    // §12.4: pooled per-thread contexts (no fresh context per chunk);
    // frame checksums off (ChunkId already hashes the plaintext).
    public static class Compression
    {
        public const byte CodecRaw = 0;
        public const byte CodecZstd = 1;
        public const int DefaultMaxDecompressedBytes = 16 * 1024 * 1024;

        // Toggleable decompression-bomb cap (0 = unlimited). Defaults to 16 MiB
        // (twice the max 8 MiB chunk size) to bound untrusted frame inflation.
        public static int MaxDecompressedBytes { get; set; } = DefaultMaxDecompressedBytes;

        // Native contexts are NOT thread-safe — one per worker thread,
        // reused across chunks. Recreated only if the requested level changes.
        private sealed class EncoderSlot
        {
            public int Level;
            public ZstandardEncoder Encoder = null!;
        }

        private static readonly ThreadLocal<EncoderSlot> _encoders = new(() => new EncoderSlot(), trackAllValues: false);

        private static ZstandardEncoder GetEncoder(int level)
        {
            var slot = _encoders.Value!;
            if (slot.Encoder != null && slot.Level == level)
            {
                slot.Encoder.Reset();
                return slot.Encoder;
            }
            slot.Encoder?.Dispose();
            slot.Encoder = new ZstandardEncoder(new ZstandardCompressionOptions
            {
                Quality = level,
                AppendChecksum = false,
            });
            slot.Level = level;
            return slot.Encoder;
        }

        public static (byte[] Payload, byte Codec) Encode(byte[] plain, int level)
        {
            var timed = CorpusEventSource.Log.IsEnabled();
            var sw = timed ? System.Diagnostics.Stopwatch.StartNew() : null;
            var enc = GetEncoder(level);
            var bound = checked((int)ZstandardEncoder.GetMaxCompressedLength(plain.Length));
            var buf = ArrayPool<byte>.Shared.Rent(bound);
            try
            {
                enc.SetSourceLength(plain.Length);
                var status = enc.Compress(plain, buf, out var consumed, out var written, isFinalBlock: true);
                if (status != OperationStatus.Done || consumed != plain.Length || written >= plain.Length)
                    return (plain, CodecRaw);
                var outBuf = new byte[written];
                Buffer.BlockCopy(buf, 0, outBuf, 0, written);
                return (outBuf, CodecZstd);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
                if (sw != null) CorpusEventSource.Log.CompressCompleted(sw.Elapsed.TotalMilliseconds);
            }
        }

        // Order-preserving parallel encode over a bounded window: results[i]
        // is plains[i] encoded. The caller still pack-adds sequentially.
        public static (byte[] Payload, byte Codec)[] EncodeBatch(IReadOnlyList<byte[]> plains, int level)
        {
            var results = new (byte[] Payload, byte Codec)[plains.Count];
            if (plains.Count == 1)
            {
                // Incremental dirty-sets are often tiny — skip the Parallel
                // machinery when there is nothing to parallelize.
                results[0] = Encode(plains[0], level);
                return results;
            }
            Parallel.For(0, plains.Count, i => { results[i] = Encode(plains[i], level); });
            return results;
        }

        public static byte[] Decode(byte[] payload, byte codec, int? maxDecompressedBytes = null)
        {
            if (codec == CodecRaw)
                return payload;
            if (codec != CodecZstd)
                throw new InvalidDataException($"Unknown codec: {codec}");

            var cap = maxDecompressedBytes ?? MaxDecompressedBytes;
            if (ZstandardDecoder.TryGetMaxDecompressedLength(payload, out var maxLen) && maxLen >= 0)
            {
                if (cap > 0 && maxLen > cap)
                    throw new InvalidDataException($"Zstd frame claims {maxLen} bytes, exceeding cap {cap}.");
                if (maxLen <= int.MaxValue)
                {
                    var rented = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, maxLen));
                    try
                    {
                        if (ZstandardDecoder.TryDecompress(payload, rented, out var written))
                        {
                            var exact = new byte[written];
                            Buffer.BlockCopy(rented, 0, exact, 0, written);
                            return exact;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }

            using var input = new MemoryStream(payload, writable: false);
            using var zstd = new ZstandardStream(input, CompressionMode.Decompress, leaveOpen: false);
            return ReadBounded(zstd, cap, payload.Length);
        }

        internal static byte[] ReadBounded(Stream stream, int maxBytes, int initialCapacity = 4096)
        {
            using var output = new MemoryStream(Math.Max(initialCapacity, 64));
            var buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long total = 0;
                int read;
                while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    total += read;
                    if (maxBytes > 0 && total > maxBytes)
                        throw new InvalidDataException($"Zstd decoded output exceeded cap ({maxBytes} bytes).");
                    output.Write(buf, 0, read);
                }
                return output.ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }
}
