#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

internal readonly record struct VideoProfile(int Width, int Height, int Fps, int Kbps)
{
    public static VideoProfile For(VideoQuality quality) => quality switch
    {
        VideoQuality.Low => new(640, 360, 15, 500),
        VideoQuality.Eco => new(854, 480, 15, 700),
        VideoQuality.Balanced => new(854, 480, 24, 900),
        VideoQuality.High => new(1280, 720, 30, 2000),
        VideoQuality.Original => new(0, 0, 0, 3000),
        _ => throw new ArgumentOutOfRangeException(nameof(quality))
    };

    public bool KeepsSource => Height == 0;
    public int MaxInputHeight => KeepsSource ? int.MaxValue : Height;
    public int KeyframeInterval => Fps > 0 ? 2 * Fps : 60;
}

/// <summary>Feeds the original transport stream to an encoder process and returns WebM.</summary>
// Only compressed TS crosses the process boundary. Do not pass media URLs or headers on the command line.
internal abstract class WebMVideoBackend(VideoQuality quality) : IMediaTranscodeBackend
{
    protected VideoProfile Profile { get; } = VideoProfile.For(quality);
    public MediaTranscodeKind Kind => MediaTranscodeKind.Video;
    public string OutputContentType => "video/webm";
    public abstract MediaBackendType Type { get; }
    public abstract bool IsAvailable();
    public abstract Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken);

    protected Task RunAsync(string executable, string arguments, MediaTranscodeRequest request, Stream output,
        CancellationToken ct, Action? onStarted = null)
        => MediaProcess.RunAsync(new ProcessStartInfo(executable, arguments), output, ct,
            async (stdin, token) =>
            {
                // Keep both tracks on the original timeline: the demuxer needs the presentation timestamps.
                await foreach (var segment in HlsStreamReader.ReadVideoAsync(request, Profile.MaxInputHeight, token).ConfigureAwait(false))
                    await stdin.WriteAsync(segment, token).ConfigureAwait(false);
            },
            async (stdout, token) =>
            {
                var header = await ReadWebMHeaderAsync(stdout, token).ConfigureAwait(false);
                onStarted?.Invoke();
                return header;
            });

    private static async Task<ReadOnlyMemory<byte>> ReadWebMHeaderAsync(Stream stdout, CancellationToken ct)
    {
        // Some encoders write an EBML header even when decoding fails. Do not commit
        // the CEF response until we also have a WebM media cluster and both tracks.
        var prefix = new byte[64 * 1024];
        var length = 0;
        while (length < prefix.Length)
        {
            var read = await stdout.ReadAsync(prefix.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
            if (prefix.AsSpan(0, length).IndexOf((ReadOnlySpan<byte>)[0x1f, 0x43, 0xb6, 0x75]) < 0) continue;
            if (prefix.AsSpan(0, length).IndexOf("V_VP"u8) < 0 || prefix.AsSpan(0, length).IndexOf("A_OPUS"u8) < 0) break;
            return prefix.AsMemory(0, length);
        }
        throw new InvalidDataException("No playable WebM video and audio received.");
    }
}
