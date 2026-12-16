#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

public enum MediaBackendType { OsCodec, Ffmpeg }

public enum MediaBackendPreference
{
    /// <summary>Prefer Media Foundation on Windows or GStreamer on Linux, then FFmpeg.</summary>
    OsCodecThenFfmpeg,

    /// <summary>Use OS codecs only. Disable FFmpeg for both audio and video.</summary>
    OsCodecOnly,

    /// <summary>FFmpeg first, then OS-native codec fallback.</summary>
    FfmpegThenOsCodec,

    /// <summary>FFmpeg only; OS-native codecs are not used.</summary>
    FfmpegOnly
}

/// <summary>Video requests include the audio track of the same stream.</summary>
public enum MediaTranscodeKind { Audio, Video }

public sealed record MediaTranscodeRequest(
    Uri SourceUrl,
    IReadOnlyDictionary<string, string> Headers,
    MediaTranscodeKind Kind = MediaTranscodeKind.Audio);

public interface IFfmpegExecutableProvider
{
    string? ResolveExecutablePath();
}

/// <summary>
/// Converts one request into a format Chromium can play. Throw before the first write to let the next backend try.
/// </summary>
public interface IMediaTranscodeBackend
{
    MediaTranscodeKind Kind { get; }
    MediaBackendType Type { get; }
    string OutputContentType { get; }
    bool IsAvailable();
    Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken);
}

public enum VideoQuality { Low, Eco, Balanced, High, Original }

public sealed class AudioTranscodeSettings
{
    /// <summary>Overrides <see cref="MediaTranscodeOptions.Preference"/> for audio when set.</summary>
    public MediaBackendPreference? Preference { get; set; }
    public bool Enabled { get; set; }
}

public sealed class VideoTranscodeSettings
{
    private int _limit = 1;

    public bool Enabled { get; set; }
    /// <summary>Overrides <see cref="MediaTranscodeOptions.Preference"/> for video when set.</summary>
    public MediaBackendPreference? Preference { get; set; }
    public VideoQuality Quality { get; set; } = VideoQuality.Balanced;
    /// <summary>Prefer the Linux GStreamer VP9 hardware encoder when available.</summary>
    public bool PreferHardwareEncoding { get; set; } = true;
    public int MaxConcurrentStreams
    {
        get => _limit;
        set
        {
            Slots = new SemaphoreSlim(value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value)));
            _limit = value;
        }
    }

    internal SemaphoreSlim Slots { get; private set; } = new(1);
}

/// <summary>Configure before creating browsers. Audio and video are independently opt-in.</summary>
public sealed class MediaTranscodeOptions
{
    public AudioTranscodeSettings Audio { get; } = new();
    public VideoTranscodeSettings Video { get; } = new();
    public bool Enabled => Audio.Enabled || Video.Enabled;
    public MediaBackendPreference Preference { get; set; } = MediaBackendPreference.OsCodecThenFfmpeg;
    public IFfmpegExecutableProvider? FfmpegSource { get; set; }
    public IReadOnlyList<IMediaTranscodeBackend>? CustomBackends { get; set; }
}
