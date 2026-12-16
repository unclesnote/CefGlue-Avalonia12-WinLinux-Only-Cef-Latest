#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using static Xilium.CefGlue.Common.MediaTranscoding.MediaFoundationNative;

namespace Xilium.CefGlue.Common.MediaTranscoding;

internal readonly record struct PcmFormat(int Rate, short Channels);
internal readonly record struct DecodedSample(long Time, int Length);

// A seekable, memory-only source reader per self-contained HLS segment.
// The reader never sees a network URL. Release every sample before awaiting a slow consumer.
internal sealed class MediaFoundationReader : IDisposable
{
    public const int MaxAudioBytes = 256 * 1024;
    private static readonly Lazy<bool> Aac = new(() => Probe(MFT_CATEGORY_AUDIO_DECODER, MFMediaType_Audio, MFAudioFormat_AAC));
    private static readonly Lazy<bool> H264 = new(() => Probe(MFT_CATEGORY_VIDEO_DECODER, MFMediaType_Video, MFVideoFormat_H264));
    public static bool AudioAvailable => OperatingSystem.IsWindows() && Aac.Value;
    public static bool VideoAvailable => AudioAvailable && H264.Value;

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr, IntPtr.Zero);
    }

    private static bool Probe(Guid category, Guid major, Guid subtype)
    {
        try
        {
            using var session = Start();
            var input = new MFT_REGISTER_TYPE_INFO { guidMajorType = major, guidSubtype = subtype };
            Check(MFTEnumEx(category, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER,
                ref input, IntPtr.Zero, out var items, out var count));
            try
            {
                for (var i = 0; i < count; i++)
                    Marshal.Release(Marshal.ReadIntPtr(items, i * IntPtr.Size));
                return count != 0;
            }
            finally { Marshal.FreeCoTaskMem(items); }
        }
        catch { return false; }
    }

    // Balance one startup per playback, including cancellation between segments.
    public static IDisposable Start()
    {
        Check(MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET));
        return new Session();
    }

    private sealed class Session : IDisposable
    {
        public void Dispose() => MFShutdown();
    }

    private IStream? _stream;
    private IMFByteStream? _bytes;
    private IMFSourceReader? _reader;
    private bool _audioEnded, _videoEnded;
    private PcmFormat _pcm;
    private (int Width, int Height) _size;

    public MediaFoundationReader(byte[] data, bool video)
    {
        IMFAttributes? options = null;
        try
        {
            _stream = SHCreateMemStream(data, (uint)data.Length) ?? throw new IOException("Cannot create media stream.");
            Check(MFCreateMFByteStreamOnStream(_stream, out _bytes));
            var attributes = (IMFAttributes)_bytes;
            Check(attributes.SetString(MF_BYTESTREAM_ORIGIN_NAME, video ? "segment.ts" : "segment.aac"));
            // Use the Windows MPEG-2 byte-stream handler's registered MIME type.
            Check(attributes.SetString(MF_BYTESTREAM_CONTENT_TYPE, video ? "video/mpeg" : "audio/aac"));
            if (video)
            {
                Check(MFCreateAttributes(out options, 1));
                Check(options.SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1));
            }
            Check(MFCreateSourceReaderFromByteStream(_bytes, options, out _reader));
            Check(_reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false));
            Check(_reader.SetStreamSelection(MF_SOURCE_READER_FIRST_AUDIO_STREAM, true));
            if (video) Check(_reader.SetStreamSelection(MF_SOURCE_READER_FIRST_VIDEO_STREAM, true));
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { Release(options); }
    }

    private static void Release(object? value)
    {
        if (value != null && OperatingSystem.IsWindows()) Marshal.ReleaseComObject(value);
    }

    public void Dispose()
    {
        Release(_reader);
        Release(_bytes);
        Release(_stream);
        _reader = null;
        _bytes = null;
        _stream = null;
    }

    private T GetFormat<T>(uint stream, bool native, Func<IMFAttributes, T> read)
    {
        IMFMediaType? type = null;
        try
        {
            Check(native ? _reader!.GetNativeMediaType(stream, 0, out type) : _reader!.GetCurrentMediaType(stream, out type));
            return read((IMFAttributes)type);
        }
        finally { Release(type); }
    }

    private void SetFormat(uint stream, Guid major, Guid subtype, Action<IMFAttributes> configure)
    {
        Check(MFCreateMediaType(out var type));
        try
        {
            var attributes = (IMFAttributes)type;
            Check(attributes.SetGUID(MF_MT_MAJOR_TYPE, major));
            Check(attributes.SetGUID(MF_MT_SUBTYPE, subtype));
            configure(attributes);
            Check(_reader!.SetCurrentMediaType(stream, IntPtr.Zero, type));
        }
        finally { Release(type); }
    }

    private static PcmFormat ReadPcmFormat(IMFAttributes type)
    {
        Check(type.GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, out var rate));
        Check(type.GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, out var channels));
        if (rate is < 8000 or > 192000 || channels is < 1 or > 8) throw new InvalidDataException("Invalid audio format.");
        return new((int)rate, (short)channels);
    }

    public PcmFormat ConfigureAudio(PcmFormat? previous)
    {
        const uint stream = MF_SOURCE_READER_FIRST_AUDIO_STREAM;
        var target = previous ?? GetFormat(stream, true, ReadPcmFormat);
        SetFormat(stream, MFMediaType_Audio, MFAudioFormat_PCM, type =>
        {
            Check(type.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, (uint)target.Channels));
            Check(type.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)target.Rate));
            Check(type.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16));
            Check(type.SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)target.Channels * 2));
            Check(type.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(target.Rate * target.Channels * 2)));
        });
        var actual = GetFormat(stream, false, ReadPcmFormat);
        if (previous.HasValue && actual != previous) throw new InvalidDataException("Audio format changed.");
        _pcm = actual;
        return actual;
    }

    private static (int Width, int Height) ReadSize(IMFAttributes type)
    {
        Check(type.GetUINT64(MF_MT_FRAME_SIZE, out var size));
        return ((int)(size >> 32), (int)size);
    }

    public (int Width, int Height) ConfigureVideo(VideoProfile profile)
    {
        const uint stream = MF_SOURCE_READER_FIRST_VIDEO_STREAM;
        var (width, height) = GetFormat(stream, true, ReadSize);
        var target = MediaFoundationVideoBackend.Fit(width, height, profile);
        SetFormat(stream, MFMediaType_Video, MFVideoFormat_NV12, type =>
            Check(type.SetUINT64(MF_MT_FRAME_SIZE, (ulong)target.Width << 32 | (uint)target.Height)));
        if (GetFormat(stream, false, ReadSize) != target) throw new InvalidDataException("Unsupported video size.");
        _size = target;
        return target;
    }

    public DecodedSample? ReadAudio(byte[] buffer, CancellationToken ct) =>
        Read(MF_SOURCE_READER_FIRST_AUDIO_STREAM, buffer, ref _audioEnded, long.MinValue, ct);

    public void DisableAudio()
    {
        _audioEnded = true;
        Check(_reader!.SetStreamSelection(MF_SOURCE_READER_FIRST_AUDIO_STREAM, false));
    }

    public DecodedSample? ReadVideo(byte[] buffer, long earliest, CancellationToken ct) =>
        Read(MF_SOURCE_READER_FIRST_VIDEO_STREAM, buffer, ref _videoEnded, earliest, ct);

    private DecodedSample? Read(uint stream, byte[] buffer, ref bool ended, long earliest, CancellationToken ct)
    {
        while (!ended)
        {
            ct.ThrowIfCancellationRequested();
            IMFSample? sample = null;
            try
            {
                Check(_reader!.ReadSample(stream, 0, out _, out var flags, out var time, out sample));
                const uint error = 1, outputTypeChanged = 0x20;
                if ((flags & error) != 0) throw new InvalidDataException("Media decoder failed.");
                // Some decoders publish additional metadata with their first sample.
                if ((flags & outputTypeChanged) != 0 && !MatchesOutput(stream))
                    throw new InvalidDataException("Decoded format changed during playback.");
                ended = (flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0;
                if (sample == null || time < earliest) continue;
                var length = Copy(sample, buffer);
                if (length != 0) return new(time, length);
            }
            finally { Release(sample); }
        }
        return null;
    }

    private bool MatchesOutput(uint stream) => GetFormat(stream, false, type =>
    {
        Check(type.GetGUID(MF_MT_SUBTYPE, out var subtype));
        if (stream == MF_SOURCE_READER_FIRST_VIDEO_STREAM)
            return subtype == MFVideoFormat_NV12 && ReadSize(type) == _size;
        Check(type.GetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, out var bits));
        return subtype == MFAudioFormat_PCM && bits == 16 && ReadPcmFormat(type) == _pcm;
    });

    private static int Copy(IMFSample sample, byte[] destination)
    {
        Check(sample.ConvertToContiguousBuffer(out var buffer));
        try
        {
            // Let MF remove surface padding without a second copy back on Unlock.
            if (buffer is IMF2DBuffer surface)
            {
                Check(surface.GetContiguousLength(out var length));
                if (length != destination.Length) throw new InvalidDataException("Invalid NV12 surface size.");
                Check(surface.ContiguousCopyTo(destination, length));
                return (int)length;
            }
            Check(buffer.Lock(out var data, out _, out var size));
            try
            {
                if (size > destination.Length) throw new InvalidDataException("Oversized decoded sample.");
                Marshal.Copy(data, destination, 0, (int)size);
                return (int)size;
            }
            finally { buffer.Unlock(); }
        }
        finally { Release(buffer); }
    }
}
