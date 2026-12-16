#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>
/// Lossless Ogg/FLAC. Streams ADTS via <see cref="HlsStreamReader"/> so .NET's pooled HTTP/TLS sockets
/// handle HLS playlists and channel switches, falling back to FFmpeg's own demuxer for other formats.
/// </summary>
internal sealed class FfmpegAudioBackend(IFfmpegExecutableProvider provider) : IMediaTranscodeBackend
{
    public MediaTranscodeKind Kind => MediaTranscodeKind.Audio;
    public MediaBackendType Type => MediaBackendType.Ffmpeg;
    public string OutputContentType => "audio/ogg";
    public bool IsAvailable() => FfmpegBinarySource.Find(provider) != null;

    public async Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
    {
        var executable = FfmpegBinarySource.Find(provider) ?? throw new FileNotFoundException("FFmpeg unavailable.");
        var committed = false;
        var fallback = false;
        try
        {
            await MediaProcess.RunAsync(new ProcessStartInfo(executable,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-probesize", "32768", "-analyzeduration", "200000",
                "-f", "aac", "-i", "pipe:0",
                "-vn", "-c:a", "flac", "-compression_level", "0",
                "-page_duration", "100000", "-flush_packets", "1", "-f", "ogg", "pipe:1"
            ]), output, cancellationToken,
            async (stdin, ct) =>
            {
                try
                {
                    var checkedFormat = false;
                    await foreach (var audio in HlsStreamReader.ReadAudioAsync(request, ct).ConfigureAwait(false))
                    {
                        if (!checkedFormat)
                        {
                            if (!TransportStream.IsAdts(audio.Span))
                            {
                                fallback = true;
                                throw new NotSupportedException("Expected ADTS audio for piped FFmpeg input.");
                            }
                            checkedFormat = true;
                        }
                        await stdin.WriteAsync(audio, ct).ConfigureAwait(false);
                        await stdin.FlushAsync(ct).ConfigureAwait(false);
                    }
                    if (!checkedFormat)
                    {
                        fallback = true;
                        throw new InvalidDataException("Empty audio stream.");
                    }
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                {
                    fallback = true;
                    throw;
                }
            },
            async (stdout, ct) =>
            {
                var header = new byte[4];
                await stdout.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                if (!header.AsSpan().SequenceEqual("OggS"u8))
                    throw new InvalidDataException("Expected Ogg/FLAC header.");
                committed = true;
                return header;
            }).ConfigureAwait(false);
            return;
        }
        catch when (fallback && !committed && !cancellationToken.IsCancellationRequested)
        {
            // Retry with FFmpeg's own URL demuxer for non-ADTS formats (e.g. fMP4 HLS, MP3, M4A).
        }

        var headers = string.Concat(request.Headers.Select(h => $"{h.Key}: {h.Value}\r\n"));
        await MediaProcess.RunAsync(new ProcessStartInfo(executable,
        [
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-probesize", "262144", "-analyzeduration", "500000",
            "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5",
            "-headers", headers, "-i", request.SourceUrl.AbsoluteUri,
            "-vn", "-c:a", "flac", "-compression_level", "0",
            "-page_duration", "100000", "-flush_packets", "1", "-f", "ogg", "pipe:1"
        ]), output, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class FfmpegVideoBackend(VideoQuality quality, IFfmpegExecutableProvider provider) : WebMVideoBackend(quality)
{
    public override MediaBackendType Type => MediaBackendType.Ffmpeg;
    public override bool IsAvailable() => FfmpegBinarySource.Find(provider) != null;

    private string Arguments
    {
        get
        {
            var sizing = Profile.KeepsSource ? "" :
                $"-vf scale=w='min(iw,{Profile.Width})':h='min(ih,{Profile.Height})':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=fast_bilinear,setsar=1 -fpsmax {Profile.Fps}";
            return "-nostdin -hide_banner -loglevel error -filter_threads 1 -threads:v 2 " +
                   "-probesize 524288 -analyzeduration 500000 -f mpegts -i pipe:0 -map 0:v:0 -map 0:a:0 " +
                   $"{sizing} -c:v libvpx -threads:v 2 -deadline realtime -cpu-used 8 -lag-in-frames 0 " +
                   $"-g {Profile.KeyframeInterval} -b:v {Profile.Kbps}k -pix_fmt yuv420p " +
                   "-c:a libopus -ac 2 -b:a 128k -f webm -live 1 -cluster_time_limit 200 -flush_packets 1 pipe:1";
        }
    }

    public override Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
        => RunAsync(FfmpegBinarySource.Find(provider) ?? throw new FileNotFoundException("FFmpeg unavailable."),
            Arguments, request, output, cancellationToken);
}
