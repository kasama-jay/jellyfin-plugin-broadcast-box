using System.Buffers.Binary;
using System.Text;

namespace Jellyfin.Plugin.BroadcastBox.Services;

// A streaming Matroska feed carries raw video and PCM to one FFmpeg stdin. Unlike separate
// inputs, this needs no sockets and cannot deadlock waiting for FFmpeg to open a second pipe.
internal sealed class RawMediaMuxer(Stream output, int width, int height)
{
    internal const int FramesPerSecond = 30;
    internal const int SampleRate = 48000;
    internal const int Channels = 2;
    internal const int AudioBytesPerFrame = SampleRate / FramesPerSecond * Channels * sizeof(short);
    private const int TimestampScale = 1000; // nanoseconds per tick (one microsecond)
    private readonly byte[] _prefix = new byte[64];
    private long _frame;

    internal Task WriteHeaderAsync(CancellationToken cancellationToken)
    {
        using var header = new MemoryStream();
        WriteElement(header, 0x1A45DFA3, ebml =>
        {
            WriteUInt(ebml, 0x4286, 1); // EBMLVersion
            WriteUInt(ebml, 0x42F7, 1); // EBMLReadVersion
            WriteUInt(ebml, 0x42F2, 4); // EBMLMaxIDLength
            WriteUInt(ebml, 0x42F3, 8); // EBMLMaxSizeLength
            WriteBytes(ebml, 0x4282, "matroska"u8);
            WriteUInt(ebml, 0x4287, 4); // DocTypeVersion
            WriteUInt(ebml, 0x4285, 2); // DocTypeReadVersion
        });
        header.Write([0x18, 0x53, 0x80, 0x67, 0xFF]); // Segment, unknown size
        WriteElement(header, 0x1549A966, info =>
        {
            WriteUInt(info, 0x2AD7B1, TimestampScale);
            WriteBytes(info, 0x4D80, "Broadcast Box"u8); // MuxingApp
            WriteBytes(info, 0x5741, "Broadcast Box"u8); // WritingApp
        });
        WriteElement(header, 0x1654AE6B, tracks =>
        {
            WriteElement(tracks, 0xAE, video =>
            {
                WriteTrack(video, 1, 1, "V_MS/VFW/FOURCC"u8);
                WriteUInt(video, 0x23E383, 1_000_000_000 / FramesPerSecond); // DefaultDuration
                WriteBytes(video, 0x63A2, VideoCodecPrivate());
                WriteElement(video, 0xE0, settings =>
                {
                    WriteUInt(settings, 0xB0, (ulong)width);
                    WriteUInt(settings, 0xBA, (ulong)height);
                });
            });
            WriteElement(tracks, 0xAE, audio =>
            {
                WriteTrack(audio, 2, 2, "A_PCM/INT/LIT"u8);
                WriteElement(audio, 0xE1, settings =>
                {
                    Span<byte> sampleRate = stackalloc byte[sizeof(double)];
                    BinaryPrimitives.WriteDoubleBigEndian(sampleRate, SampleRate);
                    WriteBytes(settings, 0xB5, sampleRate);
                    WriteUInt(settings, 0x9F, Channels);
                    WriteUInt(settings, 0x6264, 16); // BitDepth
                });
            });
        });
        return output.WriteAsync(header.ToArray(), cancellationToken).AsTask();
    }

    internal async Task WriteFrameAsync(byte[] video, byte[] audio, CancellationToken cancellationToken)
    {
        // Each Cluster contains two SimpleBlocks with relative timestamp zero. Timestamps
        // advance on every output tick, even when the source frame and samples are held.
        var timestamp = (ulong)(_frame++ * (1_000_000_000 / TimestampScale) / FramesPerSecond);
        var timestampLength = ByteCount(timestamp);
        var clusterSize = 2 + timestampLength + BlockSize(video.Length) + BlockSize(audio.Length);
        var prefixLength = WriteFramePrefix(timestamp, clusterSize, video.Length);
        await output.WriteAsync(_prefix.AsMemory(0, prefixLength), cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(video, cancellationToken).ConfigureAwait(false);
        var blockLength = WriteBlockPrefix(_prefix, 2, audio.Length);
        await output.WriteAsync(_prefix.AsMemory(0, blockLength), cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(audio, cancellationToken).ConfigureAwait(false);
    }

    private int WriteFramePrefix(ulong timestamp, int clusterSize, int videoSize)
    {
        using var prefix = new MemoryStream(_prefix, writable: true);
        WriteIdAndSize(prefix, 0x1F43B675, clusterSize);
        WriteUInt(prefix, 0xE7, timestamp);
        var offset = (int)prefix.Position;
        return offset + WriteBlockPrefix(_prefix.AsSpan(offset), 1, videoSize);
    }

    private byte[] VideoCodecPrivate()
    {
        // BITMAPINFOHEADER for top-down planar I420 as recognized by FFmpeg's Matroska demuxer.
        using var data = new MemoryStream();
        using var header = new BinaryWriter(data, Encoding.ASCII, leaveOpen: true);
        header.Write(40);
        header.Write(width);
        header.Write(height);
        header.Write((ushort)1);
        header.Write((ushort)12);
        header.Write("I420"u8);
        header.Write(width * height * 3 / 2);
        for (var i = 0; i < 4; i++)
        {
            header.Write(0);
        }

        return data.ToArray();
    }

    private static void WriteTrack(Stream output, ulong number, ulong type, ReadOnlySpan<byte> codec)
    {
        WriteUInt(output, 0xD7, number); // TrackNumber
        WriteUInt(output, 0x73C5, number); // TrackUID
        WriteUInt(output, 0x83, type); // TrackType
        WriteBytes(output, 0x86, codec); // CodecID
    }

    private static int BlockSize(int payload) => 1 + SizeLength(payload + 4) + 4 + payload;

    private static int WriteBlockPrefix(Span<byte> destination, byte track, int payload)
    {
        destination[0] = 0xA3;
        var sizeLength = WriteSize(destination[1..], payload + 4);
        destination[1 + sizeLength] = (byte)(0x80 | track);
        destination[2 + sizeLength] = 0;
        destination[3 + sizeLength] = 0;
        destination[4 + sizeLength] = 0x80; // keyframe
        return 5 + sizeLength;
    }

    private static void WriteElement(Stream output, uint id, Action<Stream> writeChildren)
    {
        using var children = new MemoryStream();
        writeChildren(children);
        WriteBytes(output, id, children.GetBuffer().AsSpan(0, (int)children.Length));
    }

    private static void WriteBytes(Stream output, uint id, ReadOnlySpan<byte> bytes)
    {
        WriteIdAndSize(output, id, bytes.Length);
        output.Write(bytes);
    }

    private static void WriteUInt(Stream output, uint id, ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        WriteBytes(output, id, bytes[^ByteCount(value)..]);
    }

    private static void WriteIdAndSize(Stream output, uint id, int length)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, id);
        output.Write(bytes[^ByteCount(id)..]);
        output.Write(bytes[..WriteSize(bytes, length)]);
    }

    private static int WriteSize(Span<byte> output, int size)
    {
        var length = SizeLength(size);
        var value = (1UL << (7 * length)) | (uint)size;
        for (var i = length - 1; i >= 0; i--)
        {
            output[i] = (byte)value;
            value >>= 8;
        }

        return length;
    }

    private static int SizeLength(int size)
    {
        var length = 1;
        while ((ulong)size >= (1UL << (7 * length)) - 1)
        {
            length++;
        }

        return length;
    }

    private static int ByteCount(ulong value)
        => (System.Numerics.BitOperations.Log2(value | 1) / 8) + 1;
}
