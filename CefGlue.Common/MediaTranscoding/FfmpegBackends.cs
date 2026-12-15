#nullable enable
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>Lossless Ogg/FLAC. FFmpeg opens the URL itself, so it also covers formats <see cref="HlsStreamReader"/> rejects.</summary>
internal sealed class FfmpegAudioBackend(IFfmpegExecutableProvider provider) : IMediaTranscodeBackend
{
    public MediaTranscodeKind Kind => MediaTranscodeKind.Audio;
    public MediaBackendType Type => MediaBackendType.Ffmpeg;
    public string OutputContentType => "audio/ogg";
    public bool IsAvailable() => FfmpegBinarySource.Find(provider) != null;

    public Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
    {
        var executable = FfmpegBinarySource.Find(provider) ?? throw new FileNotFoundException("FFmpeg unavailable.");
        var headers = string.Concat(request.Headers.Select(h => $"{h.Key}: {h.Value}\r\n"));
        return MediaProcess.RunAsync(new ProcessStartInfo(executable,
        [
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5",
            "-headers", headers, "-i", request.SourceUrl.AbsoluteUri,
            "-vn", "-c:a", "flac", "-compression_level", "0",
            "-page_duration", "100000", "-flush_packets", "1", "-f", "ogg", "pipe:1"
        ]), output, cancellationToken);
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
                   "-probesize 1048576 -analyzeduration 1500000 -f mpegts -i pipe:0 -map 0:v:0 -map 0:a:0 " +
                   $"{sizing} -c:v libvpx -threads:v 2 -deadline realtime -cpu-used 8 -lag-in-frames 0 " +
                   $"-g {Profile.KeyframeInterval} -b:v {Profile.Kbps}k -pix_fmt yuv420p " +
                   "-c:a libopus -ac 2 -b:a 128k -f webm -live 1 -cluster_time_limit 500 -flush_packets 1 pipe:1";
        }
    }

    public override Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
        => RunAsync(FfmpegBinarySource.Find(provider) ?? throw new FileNotFoundException("FFmpeg unavailable."),
            Arguments, request, output, cancellationToken);
}
