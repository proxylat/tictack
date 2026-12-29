using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace Corpus
{
    // Pack file layout (all integers little-endian):
    //   blobs:  [storedLen u32][plainLen u32][codec u8][digest 32B][payload storedLen B] * N
    //   index:  [digest 32B][offset u64][stored u32][plain u32][codec u8] * N
    //   trailer: [indexOffset u64][count u32][magic "CPK1" 4B]
    // Blobs stream first so the writer never seeks; the trailing index lets a
    // reader locate any blob from its (pack, offset, stored) row. The magic
    // proves the seal finished — a crash mid-seal leaves a .tmp, never a pack.
    // Corpus ships zero crypto: per-pack encryption is an external shell hook
    // (see PackHook), applied to each sealed pack, never per chunk.
    public sealed class PackWriter : IDisposable
    {
        public const long DefaultMaxPackBytes = 16L * 1024 * 1024;

        internal const int BlobHeaderBytes = 41;

        private readonly string _packsDir;
        private readonly long _maxPackBytes;
        private readonly string? _encryptHook;
        private readonly int _eccOverheadPercent;
        private readonly bool _wormMode;
        private readonly Action<string>? _onPackSealed;
        private readonly List<(byte[] Digest, long Offset, uint Stored, uint Plain, byte Codec)> _index = new List<(byte[] Digest, long Offset, uint Stored, uint Plain, byte Codec)>();
        private FileStream? _stream;
        private string? _tmpPath;
        private string? _packName;
        private long _currentSize;
        private bool _disposed;
        public int SealedPackCount { get; private set; }

        public PackWriter(string packsDir, long maxPackBytes = DefaultMaxPackBytes, string? encryptHook = null, int eccOverheadPercent = 0, bool wormMode = false, Action<string>? onPackSealed = null)
        {
            ArgumentNullException.ThrowIfNull(packsDir);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPackBytes);
            if (eccOverheadPercent < 0 || eccOverheadPercent > 50) throw new ArgumentOutOfRangeException(nameof(eccOverheadPercent));
            _packsDir = packsDir;
            _maxPackBytes = maxPackBytes;
            _encryptHook = string.IsNullOrWhiteSpace(encryptHook) ? null : encryptHook;
            _eccOverheadPercent = eccOverheadPercent;
            _wormMode = wormMode;
            _onPackSealed = onPackSealed;
            Directory.CreateDirectory(_packsDir);
        }

        // Offset is the blob start. Rotates when the next blob would overflow
        // the pack; a lone oversized blob still fits (it starts a fresh pack).
        public (string PackName, long Offset) Add(byte[] digest32, byte[] payload, int plainSize, byte codec)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(digest32);
            ArgumentNullException.ThrowIfNull(payload);
            if (digest32.Length != 32) throw new ArgumentException("digest must be 32 bytes", nameof(digest32));
            ArgumentOutOfRangeException.ThrowIfNegative(plainSize);

            var nextBlob = (long)BlobHeaderBytes + payload.Length;
            if (_stream != null && _currentSize > 0 && _currentSize + nextBlob > _maxPackBytes)
                SealCurrent();
            if (_stream == null)
                OpenNew();

            var offset = _currentSize;
            Span<byte> header = stackalloc byte[9];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4), (uint)plainSize);
            header[8] = codec;
            _stream!.Write(header);
            _stream.Write(digest32, 0, 32);
            if (payload.Length > 0)
                _stream.Write(payload, 0, payload.Length);
            var copy = new byte[32];
            Buffer.BlockCopy(digest32, 0, copy, 0, 32);
            _index.Add((copy, offset, (uint)payload.Length, (uint)plainSize, codec));
            _currentSize += nextBlob;
            return (_packName!, offset);
        }

        public void Complete()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SealCurrent();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SealCurrent();
        }

        private void OpenNew()
        {
            while (true)
            {
                var name = "pack-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant() + ".pack";
                var tmp = Path.Combine(_packsDir, name + ".tmp");
                if (File.Exists(tmp) || File.Exists(Path.Combine(_packsDir, name)))
                    continue;
                _packName = name;
                _tmpPath = tmp;
                _stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                _currentSize = 0;
                return;
            }
        }

        private void SealCurrent()
        {
            var stream = _stream;
            if (stream == null) return;
            var indexOffset = _currentSize;
            Span<byte> entry = stackalloc byte[17];
            foreach (var (digest, offset, stored, plain, codec) in _index)
            {
                stream.Write(digest, 0, 32);
                BinaryPrimitives.WriteUInt64LittleEndian(entry, (ulong)offset);
                BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(8), stored);
                BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(12), plain);
                entry[16] = codec;
                stream.Write(entry);
            }
            Span<byte> trailer = stackalloc byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(trailer, (ulong)indexOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.Slice(8), (uint)_index.Count);
            trailer[12] = (byte)'C';
            trailer[13] = (byte)'P';
            trailer[14] = (byte)'K';
            trailer[15] = (byte)'1';
            stream.Write(trailer);
            // fsync before rename: the sealed pack survives power loss.
            stream.Flush(true);
            stream.Dispose();
            _stream = null;
            var sealedName = _packName!;
            var tmpPath = _tmpPath!;
            var sealedPath = Path.Combine(_packsDir, sealedName);
            // Reset BEFORE hook/rename: a failure leaves a clean writer.
            _tmpPath = null;
            _packName = null;
            _index.Clear();
            _currentSize = 0;
            File.Move(tmpPath, sealedPath);
            AtomicFile.SyncParentDir(sealedPath);
            if (_encryptHook != null)
                PackHook.Seal(_encryptHook, sealedPath);
            // Parity covers the final bytes (post-hook ciphertext when
            // encrypted); a missing sidecar just reads like an old pack.
            if (_eccOverheadPercent > 0)
                PackEcc.WriteSidecar(sealedPath, _eccOverheadPercent);
            if (_wormMode)
                Hardening.SealWormFile(sealedPath);
            SealedPackCount++;
            _onPackSealed?.Invoke(sealedName);
        }
    }

    public sealed record PackBlob(byte[] Payload, byte Codec);

    public static class PackReader
    {
        public static PackBlob ReadBlob(string packPath, long offset, int storedBytes)
        {
            try
            {
                return ReadBlobCore(packPath, offset, storedBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // ECC second chance: a repairable pack bitflip throws here
                // (length/crc/truncation); one repair + single re-read.
                // No sidecar or unrecoverable = the original throw stands.
                if (!PackEcc.TryRepairPack(packPath))
                    throw;
                return ReadBlobCore(packPath, offset, storedBytes);
            }
        }

        public const int MaxPackBlobBytes = 256 * 1024 * 1024;
        private const uint MaxIndexEntries = 4_000_000;

        private static PackBlob ReadBlobCore(string packPath, long offset, int storedBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(storedBytes);
            if (storedBytes > MaxPackBlobBytes)
                throw new InvalidDataException($"pack blob storedBytes {storedBytes} exceeds cap {MaxPackBlobBytes}");
            using (var stream = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Seek(offset, SeekOrigin.Begin);
                Span<byte> header = stackalloc byte[9];
                Fill(stream, header);
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) != (uint)storedBytes)
                    throw new InvalidDataException("stored length mismatch at offset " + offset);
                var codec = header[8];
                stream.Seek(offset + PackWriter.BlobHeaderBytes, SeekOrigin.Begin);
                var payload = new byte[storedBytes];
                var pfilled = 0;
                while (pfilled < storedBytes)
                {
                    var n = stream.Read(payload, pfilled, storedBytes - pfilled);
                    if (n == 0) throw new InvalidDataException("truncated pack payload at offset " + offset);
                    pfilled += n;
                }
                return new PackBlob(payload, codec);
            }
        }

        // Legacy shim: old callers/tests read V1 payloads through this.
        public static byte[] ReadPayload(string packPath, long offset, int storedBytes, out byte codec)
        {
            var blob = ReadBlob(packPath, offset, storedBytes);
            codec = blob.Codec;
            return blob.Payload;
        }

        // Header-only peek: the codec byte without a full payload read.
        // Capture uses it to reuse an indexed chunk's kind (whole vs delta)
        // without paying a decode on the hot path.
        public static byte PeekCodec(string packPath, long offset)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            using (var stream = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Seek(offset, SeekOrigin.Begin);
                Span<byte> header = stackalloc byte[9];
                Fill(stream, header);
                return header[8];
            }
        }

        private static void Fill(Stream stream, Span<byte> buf)
        {
            var filled = 0;
            while (filled < buf.Length)
            {
                var n = stream.Read(buf.Slice(filled));
                if (n == 0) throw new InvalidDataException("truncated pack blob header");
                filled += n;
            }
        }

        // Reads the CPK1 trailing index of a sealed pack without touching blob payloads.
        public static IReadOnlyList<(byte[] Digest, long Offset, int Stored, int Plain)> ReadIndex(string packPath)
        {
            using var stream = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < 16)
                throw new InvalidDataException("Pack too small for CPK1 trailer: " + packPath);
            stream.Seek(-16, SeekOrigin.End);
            Span<byte> trailer = stackalloc byte[16];
            Fill(stream, trailer);
            if (trailer[12] != (byte)'C' || trailer[13] != (byte)'P' || trailer[14] != (byte)'K' || trailer[15] != (byte)'1')
                throw new InvalidDataException("Invalid CPK1 magic in pack: " + packPath);

            long indexOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(trailer);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(trailer.Slice(8));
            if (count > MaxIndexEntries
                || indexOffset < 0
                || indexOffset > stream.Length - 16
                || (long)count * 49L > (stream.Length - 16) - indexOffset)
                throw new InvalidDataException("Corrupt CPK1 index bounds in pack: " + packPath);

            stream.Seek(indexOffset, SeekOrigin.Begin);
            var rows = new List<(byte[] Digest, long Offset, int Stored, int Plain)>((int)count);
            Span<byte> tail = stackalloc byte[17];
            for (uint i = 0; i < count; i++)
            {
                var digest = new byte[32];
                Fill(stream, digest);
                Fill(stream, tail);
                long offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail);
                int stored = (int)BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(8));
                int plain = (int)BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(12));
                rows.Add((digest, offset, stored, plain));
            }
            return rows;
        }
    }

    internal static class PackPathGuard
    {
        public static string ResolveContained(string packsDir, string packName)
        {
            if (string.IsNullOrWhiteSpace(packName)
                || packName.Contains('/')
                || packName.Contains('\\')
                || packName.Contains('\0')
                || packName.Contains("..", StringComparison.Ordinal)
                || Path.IsPathRooted(packName))
                throw new InvalidDataException($"unsafe pack name in chunk index: '{packName}'");
            var root = Path.GetFullPath(packsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(packsDir, packName));
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(root, cmp))
                throw new InvalidDataException($"pack path escapes packs directory: '{packName}'");
            return full;
        }

        public static int CheckedStoredBytes(long storedBytes)
        {
            if (storedBytes < 0 || storedBytes > PackReader.MaxPackBlobBytes)
                throw new InvalidDataException($"chunk stored_bytes out of range: {storedBytes}");
            return (int)storedBytes;
        }
    }
}
