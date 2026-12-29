using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace Corpus
{
    // production delta codec: zstd patch-from (.NET 11 System.IO.Compression).
    // The base chunk is loaded as the compression prefix, so the patch
    // only stores what differs — a 1-byte edit on a 1MiB chunk compresses
    // to ~1KiB instead of a second full copy. Production CodecId is 2 (the
    // first delta id; DeltaCodec.cs reserves >= 2 for delta codecs).
    public sealed class ZstdDeltaCodec : IDeltaCodec, IDisposable
    {
        public byte CodecId => 2;
        private const int MaxWindowBytes = 1 << 23;
        private const int WindowLog2 = 23;

        private readonly int _level;
        private readonly ThreadLocal<ZstandardEncoder> _encoders;
        private readonly ThreadLocal<ZstandardDecoder> _decoders;

        public ZstdDeltaCodec(int level = 3)
        {
            _level = level;
            _encoders = new ThreadLocal<ZstandardEncoder>(NewEncoder, trackAllValues: true);
            _decoders = new ThreadLocal<ZstandardDecoder>(() => new ZstandardDecoder(new ZstandardDecompressionOptions
            {
                MaxWindowLog2 = WindowLog2,
            }), trackAllValues: true);
        }

        public void Dispose()
        {
            if (_encoders.IsValueCreated || _encoders.Values.Count > 0)
            {
                foreach (var c in _encoders.Values) c.Dispose();
            }
            if (_decoders.IsValueCreated || _decoders.Values.Count > 0)
            {
                foreach (var d in _decoders.Values) d.Dispose();
            }
            _encoders.Dispose();
            _decoders.Dispose();
        }

        private ZstandardEncoder NewEncoder() =>
            new(new ZstandardCompressionOptions
            {
                Quality = _level,
                WindowLog2 = WindowLog2,
                EnableLongDistanceMatching = true,
                AppendChecksum = false,
            });

        // Best-effort: false when the patch is no smaller than the raw
        // bytes (Store compares against whole-compressed itself) and on
        // ANY error — a failed patch must fall back to whole, never fail
        // the image.
        public bool TryCreatePatch(byte[] baseWhole, byte[] current, out byte[] patch)
        {
            patch = Array.Empty<byte>();
            try
            {
                if (baseWhole.Length == 0 || current.Length == 0 || baseWhole.Length > MaxWindowBytes)
                    return false;
                var enc = _encoders.Value!;
                enc.Reset();
                enc.SetPrefix(baseWhole);
                enc.SetSourceLength(current.Length);
                var bound = checked((int)ZstandardEncoder.GetMaxCompressedLength(current.Length));
                var buf = ArrayPool<byte>.Shared.Rent(bound);
                try
                {
                    var status = enc.Compress(current, buf, out var consumed, out var written, isFinalBlock: true);
                    if (status != OperationStatus.Done || consumed != current.Length || written <= 0)
                        return false;
                    if (written >= current.Length)
                        return false;
                    patch = new byte[written];
                    Buffer.BlockCopy(buf, 0, patch, 0, written);
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
            catch (Exception)
            {
                patch = Array.Empty<byte>();
                return false;
            }
        }

        // Reconstruction: throws InvalidDataException on corrupt input
        // (the DeltaChunkReader names the chunk).
        public byte[] ApplyPatch(byte[] baseWhole, byte[] patch)
        {
            ArgumentNullException.ThrowIfNull(baseWhole);
            ArgumentNullException.ThrowIfNull(patch);
            if (patch.Length == 0)
                throw new InvalidDataException("empty delta patch");
            var cap = Compression.MaxDecompressedBytes;
            try
            {
                var dec = _decoders.Value!;
                dec.Reset();
                dec.SetPrefix(baseWhole);

                if (ZstandardDecoder.TryGetMaxDecompressedLength(patch, out var maxLen) && maxLen > 0)
                {
                    var effectiveCap = cap > 0 ? cap : 256 * 1024 * 1024;
                    if (maxLen > effectiveCap)
                        throw new InvalidDataException($"delta patch claims {maxLen} bytes, exceeding cap {effectiveCap}");
                    if (maxLen <= int.MaxValue)
                    {
                        var rented = ArrayPool<byte>.Shared.Rent((int)maxLen);
                        try
                        {
                            var status = dec.Decompress(patch, rented, out var consumed, out var written);
                            if (status == OperationStatus.Done && consumed == patch.Length)
                            {
                                if (written == 0)
                                    throw new InvalidDataException("delta patch decoded to empty");
                                var exact = new byte[written];
                                Buffer.BlockCopy(rented, 0, exact, 0, written);
                                return exact;
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(rented);
                        }
                        dec.Reset();
                        dec.SetPrefix(baseWhole);
                    }
                }

                using var input = new MemoryStream(patch, writable: false);
                using var z = new ZstandardStream(input, dec, leaveOpen: true);
                var result = Compression.ReadBounded(z, cap, patch.Length);
                if (result.Length == 0)
                    throw new InvalidDataException("delta patch decoded to empty");
                return result;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"corrupt delta patch ({ex.Message})", ex);
            }
        }
    }
}
