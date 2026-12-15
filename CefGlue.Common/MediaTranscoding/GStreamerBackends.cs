#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

internal static class GStreamer
{
    public const string Launcher = "gst-launch-1.0";

    // One listing answers every lookup. Asking per element would start 20 processes.
    private static readonly Lazy<HashSet<string>> Elements = new(ListElements);

    public static bool Has(params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
            if (!Elements.Value.Contains(name)) return false;
        return true;
    }

    // Lines look like "vpx:  vp8enc: On2 VP8 Encoder".
    internal static HashSet<string> ParseElements(string listing) => listing.Split('\n')
        .Select(line => line.Split(':', 3))
        .Where(parts => parts.Length == 3)
        .Select(parts => parts[1].Trim())
        .ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> ListElements()
    {
        if (!OperatingSystem.IsLinux()) return [];
        try
        {
            using var process = Process.Start(new ProcessStartInfo("gst-inspect-1.0")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            process.BeginErrorReadLine();
            var listing = process.StandardOutput.ReadToEndAsync();
            // The first run after installing plugins rebuilds the GStreamer registry.
            if (listing.Wait(TimeSpan.FromSeconds(15))) return ParseElements(listing.Result);
            MediaProcess.Kill(process);
        }
        catch { /* GStreamer tools are not installed. */ }
        return [];
    }
}

/// <summary>
/// Decodes AAC to lossless Ogg/FLAC at the native sample rate and channel count,
/// or to Ogg/Opus or MP3 if <c>flacenc</c> is absent.
/// </summary>
internal sealed class GStreamerAudioBackend : IMediaTranscodeBackend
{
    private static readonly Lazy<(string Encoder, string ContentType)?> Output = new(SelectOutput);

    public MediaTranscodeKind Kind => MediaTranscodeKind.Audio;
    public MediaBackendType Type => MediaBackendType.OsCodec;
    public string OutputContentType => Output.Value?.ContentType ?? "audio/ogg";
    public bool IsAvailable() => Output.Value != null;

    private static (string, string)? SelectOutput()
    {
        const string ogg = "oggmux max-delay=100000000 max-page-delay=100000000";
        if (!GStreamer.Has("fdsrc", "aacparse", "avdec_aac", "audioconvert", "fdsink")) return null;
        if (GStreamer.Has("oggmux", "flacenc")) return ($"flacenc quality=0 ! {ogg}", "audio/ogg");
        if (GStreamer.Has("audioresample", "oggmux", "opusenc")) return ($"audioresample ! opusenc bitrate=128000 ! {ogg}", "audio/ogg");
        if (GStreamer.Has("audioresample", "lamemp3enc")) return ("audioresample ! lamemp3enc target=bitrate bitrate=192", "audio/mpeg");
        return null;
    }

    public Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
    {
        var encoder = Output.Value?.Encoder ?? throw new NotSupportedException("No GStreamer audio encoder available.");
        return MediaProcess.RunAsync(new ProcessStartInfo(GStreamer.Launcher,
                $"-q fdsrc fd=0 ! aacparse ! avdec_aac ! audioconvert ! {encoder} ! fdsink fd=1"),
            output, cancellationToken, async (stdin, ct) =>
            {
                await foreach (var audio in HlsStreamReader.ReadAudioAsync(request, ct).ConfigureAwait(false))
                    await stdin.WriteAsync(audio, ct).ConfigureAwait(false);
            });
    }
}

internal sealed class GStreamerVideoBackend(VideoQuality quality, bool preferHardware = true) : WebMVideoBackend(quality)
{
    public override MediaBackendType Type => MediaBackendType.OsCodec;

    private bool Hardware => preferHardware && GStreamer.Has("vavp9enc");
    private static bool Software => GStreamer.Has("vp8enc");

    public override bool IsAvailable() => (Hardware || Software) &&
        GStreamer.Has("fdsrc", "fdsink", "tsdemux", "h264parse", "aacparse", "avdec_h264", "avdec_aac", "audioconvert",
            "audioresample", "opusenc", "queue", "videoconvert", "videoscale", "videorate", "webmmux");

    internal string Pipeline(bool hardware)
    {
        var format = hardware ? "NV12" : "I420";
        var sizing = Profile.KeepsSource ? "" :
            $"videorate max-rate={Profile.Fps} ! videoscale ! video/x-raw,width=[2,{Profile.Width}],height=[2,{Profile.Height}],pixel-aspect-ratio=1/1 ! ";
        var encoder = hardware
            ? $"vavp9enc bitrate={Profile.Kbps}"
            : $"vp8enc deadline=1 cpu-used=8 threads=2 lag-in-frames=0 keyframe-max-dist={Profile.KeyframeInterval} target-bitrate={Profile.Kbps * 1000}";
        return "-q fdsrc fd=0 ! tsdemux name=demux latency=0 " +
               "webmmux name=mux streamable=true max-cluster-duration=500000000 ! fdsink fd=1 sync=false " +
               "demux. ! video/x-h264 ! queue ! h264parse ! avdec_h264 max-threads=2 ! " +
               $"{sizing}videoconvert ! video/x-raw,format={format} ! {encoder} ! queue ! mux.video_0 " +
               "demux. ! audio/mpeg ! queue ! aacparse ! avdec_aac ! audioconvert ! audioresample ! " +
               "audio/x-raw,rate=48000,channels=2 ! opusenc bitrate=128000 ! queue ! mux.audio_0";
    }

    public override async Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
    {
        if (Hardware)
        {
            // Never append a second container to an already committed WebM response.
            var started = false;
            try
            {
                await RunAsync(GStreamer.Launcher, Pipeline(hardware: true), request, output, cancellationToken,
                    () => started = true).ConfigureAwait(false);
                return;
            }
            catch when (Software && !started && !cancellationToken.IsCancellationRequested) { }
        }
        await RunAsync(GStreamer.Launcher, Pipeline(hardware: false), request, output, cancellationToken).ConfigureAwait(false);
    }
}
