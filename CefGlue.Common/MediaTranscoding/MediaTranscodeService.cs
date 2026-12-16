#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web;
using Xilium.CefGlue.Common.Shared.MediaTranscoding;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>Validates and routes the media requests of one browser, and ends them with its document.</summary>
internal sealed class MediaTranscodeService : IDisposable
{
    private readonly object _lifetimeLock = new();
    private CancellationTokenSource? _lifetime = new();

    // Encoder processes must not outlive the application.
    static MediaTranscodeService() =>
        AppDomain.CurrentDomain.ProcessExit += (_, _) => MediaTranscodeResourceHandler.CancelActiveStreams();

    /// <summary>Secret known only to this browser's injected script.</summary>
    internal string Token { get; } = RandomNumberGenerator.GetHexString(64, lowercase: true);

    public void ConfigureBrowserExtraInfo(CefDictionaryValue extraInfo)
    {
        var options = CefRuntimeLoader.MediaTranscode;
        var video = GetBackends(options, MediaTranscodeKind.Video, OperatingSystem.IsWindows());
        var frames = video.Count > 0 && MediaFrameWriter.IsUsedBy(video[0]) ? 1 :
            video.Any(MediaFrameWriter.IsUsedBy) ? 2 : 0;
        extraInfo.SetString(MediaTranscodeRenderSide.TokenExtraInfoKey, Token);
        extraInfo.SetBool(MediaTranscodeRenderSide.AudioExtraInfoKey, options.Audio.Enabled);
        extraInfo.SetBool(MediaTranscodeRenderSide.VideoExtraInfoKey, options.Video.Enabled);
        extraInfo.SetInt(MediaTranscodeRenderSide.FramesExtraInfoKey, frames);
    }

    // The UI may dispose a view while CEF is still opening a request on the IO thread.
    // A captured token remains cancelled even if Open runs after Dispose.
    public void Dispose() => EndSession(restart: false);

    public void ResetDocument() => EndSession(restart: true);

    private void EndSession(bool restart)
    {
        CancellationTokenSource previous;
        lock (_lifetimeLock)
        {
            if (_lifetime == null) return;
            previous = _lifetime;
            _lifetime = restart ? new() : null;
        }
        // Callbacks can re-enter the request handler. Never run them under the lock.
        using (previous) previous.Cancel();
    }

    /// <summary>Returns the enabled backends in the order to try them. Custom backends precede built-in ones of the same type.</summary>
    internal static IReadOnlyList<IMediaTranscodeBackend> GetBackends(MediaTranscodeOptions options, MediaTranscodeKind kind, bool windows)
    {
        var ffmpeg = options.FfmpegSource ?? FfmpegBinarySource.FromSystemPath();
        IEnumerable<IMediaTranscodeBackend> builtIn = kind switch
        {
            MediaTranscodeKind.Audio when options.Audio.Enabled =>
                [windows ? new MediaFoundationAudioBackend() : new GStreamerAudioBackend(), new FfmpegAudioBackend(ffmpeg)],
            MediaTranscodeKind.Video when options.Video.Enabled =>
                [windows ? new MediaFoundationVideoBackend(options.Video.Quality)
                    : new GStreamerVideoBackend(options.Video.Quality, options.Video.PreferHardwareEncoding),
                 new FfmpegVideoBackend(options.Video.Quality, ffmpeg)],
            _ => []
        };
        var all = (options.CustomBackends ?? []).Where(b => b.Kind == kind).Concat(builtIn);
        var preference = (kind == MediaTranscodeKind.Audio ? options.Audio.Preference : options.Video.Preference)
            ?? options.Preference;
        return preference switch
        {
            MediaBackendPreference.OsCodecOnly => [.. all.Where(b => b.Type == MediaBackendType.OsCodec)],
            MediaBackendPreference.FfmpegOnly => [.. all.Where(b => b.Type == MediaBackendType.Ffmpeg)],
            MediaBackendPreference.FfmpegThenOsCodec => [.. all.OrderBy(b => b.Type != MediaBackendType.Ffmpeg)],
            _ => [.. all.OrderBy(b => b.Type == MediaBackendType.Ffmpeg)]
        };
    }

    /// <summary>Returns null for requests that are not addressed to this service.</summary>
    public MediaTranscodeResourceHandler? TryCreateHandler(CefRequest request)
    {
        // Runs for every resource of every page. Read headers only for our own path.
        var url = request.Url;
        if (!url.Contains(MediaTranscodeRenderSide.StreamPath, StringComparison.Ordinal)) return null;
        var headers = request.GetHeaderMap();
        return TryCreateHandler(url, request.Method, name => headers?.Get(name));
    }

    internal MediaTranscodeResourceHandler? TryCreateHandler(string url, string method, Func<string, string?>? header = null)
    {
        CancellationToken lifetime;
        lock (_lifetimeLock)
        {
            if (_lifetime == null) return null;
            lifetime = _lifetime.Token;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.AbsolutePath != MediaTranscodeRenderSide.StreamPath) return null;
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(query["token"] ?? ""), Encoding.UTF8.GetBytes(Token))) return null;

        if (!Uri.TryCreate(query["url"], UriKind.Absolute, out var source) ||
            (source.Scheme != Uri.UriSchemeHttp && source.Scheme != Uri.UriSchemeHttps) ||
            source.AbsolutePath == MediaTranscodeRenderSide.StreamPath)
            return new(400, "Invalid or unsupported url");

        var options = CefRuntimeLoader.MediaTranscode;
        MediaTranscodeKind kind;
        if (query["media"] == "audio" && options.Audio.Enabled) kind = MediaTranscodeKind.Audio;
        else if (query["media"] == "video" && options.Video.Enabled && HlsPlaylist.IsPlaylist(source)) kind = MediaTranscodeKind.Video;
        else return new(415, "Unsupported or disabled media type");
        if (method != "GET") return new(405, "Expected GET");

        // Only these headers reach the media server and the FFmpeg command line.
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Forward(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !value.AsSpan().ContainsAny('\r', '\n', '\0')) headers[name] = value;
        }
        Forward("User-Agent", header?.Invoke("User-Agent"));
        Forward("Referer", query["referer"] ?? header?.Invoke("Referer"));
        if (header?.Invoke("Origin") is { } origin && origin != "null") Forward("Origin", origin);

        var transport = query["transport"] switch
        {
            "auto" => MediaTransport.Negotiate,
            "frames" => MediaTransport.Frames,
            _ => MediaTransport.Element
        };
        return new(GetBackends(options, kind, OperatingSystem.IsWindows()), new(source, headers, kind), lifetime, transport);
    }
}
