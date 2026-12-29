using System;
using System.IO;
using System.Text;
using BenchmarkDotNet.Attributes;
using Corpus;

namespace TicTack.Benchmarks;

[MemoryDiagnoser]
public class CorpusBenchmarks : IDisposable
{
    private byte[] _textChunk = null!;
    private byte[] _baseChunk = null!;
    private byte[] _mutatedChunk = null!;
    private byte[] _zstdPayload = null!;
    private ZstdDeltaCodec _delta = null!;

    [GlobalSetup]
    public void Setup()
    {
        const int size = 1024 * 1024;
        _textChunk = new byte[size];
        var pat = Encoding.ASCII.GetBytes("Windows\\System32\\ntoskrnl.exe - Corpus benchmark payload 0123456789ABCDEF\n");
        for (int i = 0; i < size; i++)
            _textChunk[i] = pat[i % pat.Length];

        _baseChunk = (byte[])_textChunk.Clone();
        _mutatedChunk = (byte[])_textChunk.Clone();
        for (int i = 0; i < size; i += 4096)
            _mutatedChunk[i] ^= 0x5A;

        (_zstdPayload, _) = Compression.Encode(_textChunk, 3);
        _delta = new ZstdDeltaCodec(3);
    }

    [Benchmark]
    public (byte[] Payload, byte Codec) ZstdEncode1ML3() => Compression.Encode(_textChunk, 3);

    [Benchmark]
    public byte[] ZstdDecode1M() => Compression.Decode(_zstdPayload, Compression.CodecZstd);

    [Benchmark]
    public bool ZstdDeltaEncode1M() => _delta.TryCreatePatch(_baseChunk, _mutatedChunk, out _);

    [Benchmark]
    public int BuzhashSplit1M()
    {
        using var ms = new MemoryStream(_textChunk, writable: false);
        var (min, max) = Chunker.BuzHashBounds(256 * 1024);
        var count = 0;
        foreach (var _ in Chunker.ReadVariable(ms, 256 * 1024, min, max))
            count++;
        return count;
    }

    public void Dispose()
    {
        _delta?.Dispose();
        GC.SuppressFinalize(this);
    }
}
