#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>Decodes AAC to 16-bit PCM WAV at the native sample rate and channel count.</summary>
internal sealed class MediaFoundationAudioBackend : IMediaTranscodeBackend
{
    public MediaTranscodeKind Kind => MediaTranscodeKind.Audio;
    public MediaBackendType Type => MediaBackendType.OsCodec;
    public string OutputContentType => "audio/wav";
    public bool IsAvailable() => MediaFoundationReader.AudioAvailable;

    public async Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
    {
        using var session = MediaFoundationReader.Start();
        PcmFormat? format = null;
        var samples = new byte[MediaFoundationReader.MaxAudioBytes];
        var splicer = new AdtsOverlapSplicer();
        await foreach (var segment in HlsStreamReader.ReadAudioAsync(request, cancellationToken).ConfigureAwait(false))
        {
            PcmFormat actual = default;
            await splicer.DecodeAsync(segment, samples,
                data =>
                {
                    var reader = new MediaFoundationReader(data, video: false);
                    try
                    {
                        actual = reader.ConfigureAudio(format);
                        return reader;
                    }
                    catch
                    {
                        reader.Dispose();
                        throw;
                    }
                },
                (reader, buffer, ct) => reader.ReadAudio(buffer, ct)?.Length ?? 0,
                async (pcm, ct) =>
                {
                    if (format == null)
                    {
                        format = actual;
                        await output.WriteAsync(WavHeader(actual), ct).ConfigureAwait(false);
                    }
                    await output.WriteAsync(pcm, ct).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>RIFF/WAVE header for a 16-bit PCM stream of unknown length.</summary>
    internal static byte[] WavHeader(PcmFormat format)
    {
        var header = new byte[44];
        var frameSize = format.Channels * 2;
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), uint.MaxValue);
        "WAVEfmt "u8.CopyTo(header.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), 16); // chunk size
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(20), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(22), format.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24), format.Rate);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), format.Rate * frameSize);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(32), (short)frameSize);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(34), 16); // bits per sample
        "data"u8.CopyTo(header.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), uint.MaxValue);
        return header;
    }
}

// A WebM encoder is unnecessary when the renderer can accept decoded MediaStream tracks.
internal sealed class MediaFoundationVideoBackend(VideoQuality quality) : IMediaTranscodeBackend
{
    private readonly VideoProfile _profile = VideoProfile.For(quality);

    public MediaTranscodeKind Kind => MediaTranscodeKind.Video;
    public MediaBackendType Type => MediaBackendType.OsCodec;
    public string OutputContentType => MediaFrameWriter.ContentType;
    public bool IsAvailable() => MediaFoundationReader.VideoAvailable;

    internal static (int Width, int Height) Fit(int width, int height, VideoProfile profile)
    {
        if (width is < 2 or > 4096 || height is < 2 or > 2160 || (width | height) % 2 != 0)
            throw new InvalidDataException("Invalid NV12 source dimensions.");
        if (profile.KeepsSource) return (width, height);
        var scale = Math.Min(1d, Math.Min((double)profile.Width / width, (double)profile.Height / height));
        return (Math.Max(2, (int)Math.Round(width * scale / 2) * 2), Math.Max(2, (int)Math.Round(height * scale / 2) * 2));
    }

    public async Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
    {
        using var session = MediaFoundationReader.Start();
        var writer = new MediaFrameWriter(output);
        var audio = new byte[MediaFoundationReader.MaxAudioBytes];
        var video = Array.Empty<byte>();
        var splicer = new AdtsOverlapSplicer();
        PcmFormat? format = null;
        long audioEnd = 0, videoEnd = 0;
        var firstSegment = true;
        await foreach (var segment in HlsStreamReader.ReadVideoAsync(request, _profile.MaxInputHeight, cancellationToken).ConfigureAwait(false))
        {
            using var reader = new MediaFoundationReader(segment, video: true);
            var pcm = reader.ConfigureAudio(format);
            var frameBytes = pcm.Channels * 2;
            format = pcm;
            var (width, height) = reader.ConfigureVideo(_profile);
            var length = width * height * 3 / 2;
            if (video.Length != length) video = new byte[length];

            // Prime both decoders before committing the response. Keep just one sample per track.
            var a = reader.ReadAudio(audio, cancellationToken);
            var v = reader.ReadVideo(video, long.MinValue, cancellationToken);
            if (a == null || v == null || v.Value.Length != length || a.Value.Length % frameBytes != 0)
                throw new InvalidDataException("Expected packed NV12 and 16-bit PCM.");

            var adts = TransportStream.ExtractAudio(segment);
            using var primed = splicer.TryOpenPrimed(adts, audio, data =>
            {
                var r = new MediaFoundationReader(data, video: false);
                try
                {
                    r.ConfigureAudio(pcm);
                    return r;
                }
                catch
                {
                    r.Dispose();
                    throw;
                }
            }, (r, buf, ct) => r.ReadAudio(buf, ct)?.Length ?? 0, cancellationToken, out var skipBytes);

            var audioPts = a.Value.Time;
            DecodedSample? NextPrimedAudio()
            {
                while (primed!.ReadAudio(audio, cancellationToken) is { } s)
                {
                    var skip = Math.Min(skipBytes, s.Length);
                    skipBytes -= skip;
                    var count = s.Length - skip;
                    if (count == 0) continue;
                    if (skip > 0) Buffer.BlockCopy(audio, skip, audio, 0, count);
                    var pts = audioPts;
                    audioPts += count * TimeSpan.TicksPerSecond / (frameBytes * pcm.Rate);
                    return new(pts, count);
                }
                return null;
            }

            if (primed != null)
            {
                reader.DisableAudio();
                a = NextPrimedAudio();
            }
            else splicer.RecordTail(adts);

            var baseOffset = firstSegment ? -Math.Min(audioPts, v.Value.Time) : audioEnd - audioPts;
            firstSegment = false;
            var nextVideo = v.Value.Time;
            while (a != null || v != null)
            {
                var isVideo = a == null || (v != null && v.Value.Time <= a.Value.Time);
                var sample = (isVideo ? v : a)!.Value;
                var floor = isVideo ? videoEnd : audioEnd;
                var rawTime = checked(sample.Time + baseOffset);
                if (rawTime < Math.Min(audioEnd, videoEnd) - TimeSpan.TicksPerSecond ||
                    rawTime > Math.Max(audioEnd, videoEnd) + 5 * TimeSpan.TicksPerSecond)
                    throw new InvalidDataException("Discontinuous media timestamp.");
                var time = Math.Max(floor, rawTime);

                if (isVideo)
                {
                    if (sample.Length != length) throw new InvalidDataException("Invalid NV12 frame.");
                    await writer.WriteAsync(video, width, height, 0, time, cancellationToken).ConfigureAwait(false);
                    videoEnd = time + 10;
                    // Drop frames before copying them out of MF. Keep the cadence independent of rounding.
                    if (_profile.Fps > 0)
                    {
                        var interval = TimeSpan.TicksPerSecond / _profile.Fps;
                        nextVideo = Math.Max(nextVideo + interval, sample.Time + 1);
                    }
                    v = reader.ReadVideo(video, _profile.Fps > 0 ? nextVideo - 1000 : long.MinValue, cancellationToken);
                }
                else
                {
                    if (sample.Length % frameBytes != 0) throw new InvalidDataException("Invalid PCM sample.");
                    await writer.WriteAsync(audio.AsMemory(0, sample.Length), 0, pcm.Channels, pcm.Rate, time, cancellationToken).ConfigureAwait(false);
                    audioEnd = time + sample.Length * TimeSpan.TicksPerSecond / (frameBytes * pcm.Rate);
                    a = primed != null ? NextPrimedAudio() : reader.ReadAudio(audio, cancellationToken);
                }
            }
        }
    }
}

/// <summary>
/// Eliminates AAC MDCT reset glitches between HLS segments by warming up each new segment's decoder
/// with the last few ADTS frames of the previous segment and skipping their already-emitted PCM bytes.
/// </summary>
internal sealed class AdtsOverlapSplicer(int maxTailFrames = 6)
{
    private byte[] _tail = [];

    public void RecordTail(ReadOnlyMemory<byte> adts) =>
        _tail = TransportStream.GetAdtsTail(adts, maxTailFrames).ToArray();

    public TReader? TryOpenPrimed<TReader>(ReadOnlyMemory<byte> segment, byte[] scratch, Func<byte[], TReader> open,
        Func<TReader, byte[], CancellationToken, int> read, CancellationToken ct, out int skipBytes) where TReader : class, IDisposable
    {
        skipBytes = 0;
        if (_tail.Length == 0 || !TransportStream.IsAdts(segment.Span)) return null;
        try
        {
            using (var tailReader = open(_tail))
            {
                int count;
                while ((count = read(tailReader, scratch, ct)) > 0) skipBytes += count;
            }
            if (skipBytes <= 0) return null;
            var combined = new byte[_tail.Length + segment.Length];
            _tail.CopyTo(combined, 0);
            segment.Span.CopyTo(combined.AsSpan(_tail.Length));
            var reader = open(combined);
            _tail = TransportStream.GetAdtsTail(combined, maxTailFrames).ToArray();
            return reader;
        }
        catch when (!ct.IsCancellationRequested)
        {
            skipBytes = 0;
            return null;
        }
    }

    public async Task DecodeAsync<TReader>(ReadOnlyMemory<byte> segment, byte[] buffer, Func<byte[], TReader> open,
        Func<TReader, byte[], CancellationToken, int> read, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write,
        CancellationToken ct) where TReader : class, IDisposable
    {
        using var primed = TryOpenPrimed(segment, buffer, open, read, ct, out var skipBytes);
        using var direct = primed == null ? open(segment.ToArray()) : null;
        if (primed == null) RecordTail(segment);
        var active = primed ?? direct!;
        int length;
        while ((length = read(active, buffer, ct)) > 0)
        {
            var skip = Math.Min(skipBytes, length);
            skipBytes -= skip;
            if (skip < length) await write(buffer.AsMemory(skip, length - skip), ct).ConfigureAwait(false);
        }
    }
}

// Wire format consumed by MediaPlayback.js. Each little-endian 20-byte header describes
// one packed NV12 picture (width, height) or interleaved s16 sample (0, channels, rate).
internal sealed class MediaFrameWriter(Stream output)
{
    public const string ContentType = "application/x-cefglue-frames";
    public static bool IsUsedBy(IMediaTranscodeBackend backend) => backend.OutputContentType == ContentType;

    private readonly byte[] _header = new byte[20];

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, int width, int heightOrChannels, int rate,
        long ticks, CancellationToken ct)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_header, data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(_header.AsSpan(4), checked((ushort)width));
        BinaryPrimitives.WriteUInt16LittleEndian(_header.AsSpan(6), checked((ushort)heightOrChannels));
        BinaryPrimitives.WriteInt32LittleEndian(_header.AsSpan(8), rate);
        BinaryPrimitives.WriteInt64LittleEndian(_header.AsSpan(12), ticks / 10);
        await output.WriteAsync(_header, ct).ConfigureAwait(false);
        await output.WriteAsync(data, ct).ConfigureAwait(false);
    }
}
