#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using Xilium.CefGlue.Common;
using Xilium.CefGlue.Common.MediaTranscoding;

namespace CefGlue.Tests.MediaTranscoding;

public enum MediaTool { GStreamerAudio, OsVideo, Ffmpeg, Windows, NotWindows }

/// <summary>
/// Skips a test if this machine lacks a codec tool. A runtime Assert.Ignore is reported as a failure
/// under the assembly-wide [Timeout].
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresAttribute(params MediaTool[] tools) : NUnitAttribute, IApplyToTest
{
    public void ApplyToTest(Test test)
    {
        if (test.RunState == RunState.NotRunnable || tools.All(IsAvailable)) return;
        test.RunState = RunState.Ignored;
        test.Properties.Set(PropertyNames.SkipReason, "Requires " + string.Join(", ", tools.Where(tool => !IsAvailable(tool))));
    }

    internal static bool IsAvailable(MediaTool tool) => tool switch
    {
        MediaTool.GStreamerAudio => new GStreamerAudioBackend().IsAvailable(),
        MediaTool.OsVideo => OperatingSystem.IsWindows() || new GStreamerVideoBackend(VideoQuality.Balanced).IsAvailable(),
        MediaTool.Ffmpeg => MediaFixture.Ffmpeg.ResolveExecutablePath() != null,
        MediaTool.Windows => OperatingSystem.IsWindows(),
        _ => !OperatingSystem.IsWindows()
    };
}

/// <summary>A test case that is skipped without a native video backend.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class OsVideoCaseAttribute : TestCaseAttribute
{
    public OsVideoCaseAttribute(params object[] arguments) : base(arguments)
    {
        if (!RequiresAttribute.IsAvailable(MediaTool.OsVideo)) Ignore = "Requires " + MediaTool.OsVideo;
    }
}

internal sealed class FakeBackend(Func<Stream, CancellationToken, Task>? write = null, MediaTranscodeKind kind = MediaTranscodeKind.Video,
    MediaBackendType type = MediaBackendType.OsCodec, string contentType = "video/webm", Func<bool>? available = null)
    : IMediaTranscodeBackend
{
    public int Probes { get; private set; }
    public int Starts { get; private set; }
    public MediaTranscodeKind Kind => kind;
    public MediaBackendType Type => type;
    public string OutputContentType => contentType;

    public bool IsAvailable()
    {
        Probes++;
        return available?.Invoke() ?? true;
    }

    public Task StreamAsync(MediaTranscodeRequest request, Stream output, CancellationToken cancellationToken)
    {
        Starts++;
        return write!(output, cancellationToken);
    }
}

internal static class MediaFixture
{
    private static readonly string FfmpegFileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    /// <summary>FFmpeg from the PATH, the test bundle, or the original repository-root download.</summary>
    public static readonly IFfmpegExecutableProvider Ffmpeg = FfmpegBinarySource.Chain(
        [FfmpegBinarySource.FromSystemPath(),
         FfmpegBinarySource.FromFilePath(Path.Combine(AppContext.BaseDirectory, "ffmpeg", FfmpegFileName)),
         .. Parents(AppContext.BaseDirectory).Select(directory =>
            FfmpegBinarySource.FromFilePath(Path.Combine(directory, FfmpegFileName)))]);

    private static IEnumerable<string> Parents(string path)
    {
        for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent) yield return directory.FullName;
    }

    // Use whichever H.264 encoder this FFmpeg build has. LGPL builds have no libx264.
    private static readonly Lazy<Task<byte[]>> Video = new(() => RunAsync(Ffmpeg.ResolveExecutablePath()!,
        "-nostdin -v error -f lavfi -i testsrc2=size=1280x720:rate=30 -f lavfi -i sine=frequency=440:sample_rate=48000 " +
        "-t 4 -c:v h264 -threads:v 2 -b:v 2M -g 30 -c:a aac -f mpegts pipe:1"));

    // 44.1 kHz mono shows whether a backend resamples.
    private static readonly Lazy<Task<byte[]>> Audio = new(() => RunAsync("gst-launch-1.0",
        "-q audiotestsrc num-buffers=120 ! audio/x-raw,rate=44100,channels=1 ! audioconvert ! avenc_aac ! aacparse ! " +
        "audio/mpeg,stream-format=adts ! fdsink fd=1"));

    /// <summary>Four seconds of 1280x720 H.264 at 30 fps and 48 kHz AAC.</summary>
    public static Task<byte[]> VideoSegmentAsync() => Video.Value;
    /// <summary>Raw 44.1 kHz mono ADTS AAC.</summary>
    public static Task<byte[]> AdtsAsync() => Audio.Value;

    private static async Task<byte[]> RunAsync(string executable, string arguments)
    {
        using var output = new MemoryStream();
        await MediaProcess.RunAsync(new ProcessStartInfo(executable, arguments), output, CancellationToken.None);
        return output.ToArray();
    }

    public static byte[] WithId3(byte[] payload)
    {
        var tag = "PRIV\0\0\0\x20\0\0com.apple.streaming.timestamp"u8;
        return [.. "ID3\x04\0\0\0\0\0"u8, (byte)tag.Length, .. tag, .. payload];
    }

    /// <summary>Wraps ADTS in PAT, PMT and a multi-packet PES.</summary>
    public static byte[] WithTransportStream(byte[] adts)
    {
        const byte pmtPid = 0x20, audioPid = 0x21;
        using var output = new MemoryStream();
        void Packet(byte pid, bool start, int counter, ReadOnlySpan<byte> payload)
        {
            var packet = new byte[188];
            packet.AsSpan().Fill(0xFF);
            var padding = 184 - payload.Length;
            packet[0] = 0x47;
            packet[1] = (byte)(start ? 0x40 : 0);
            packet[2] = pid;
            packet[3] = (byte)((padding > 0 ? 0x30 : 0x10) | counter & 15);
            if (padding > 0) packet[4] = (byte)(padding - 1);
            if (padding > 1) packet[5] = 0;
            payload.CopyTo(packet.AsSpan(188 - payload.Length));
            output.Write(packet);
        }
        Packet(0, true, 0, [0, 0x00, 0xB0, 13, 0, 1, 0xC1, 0, 0, 0, 1, 0xE0, pmtPid, 0, 0, 0, 0]);
        Packet(pmtPid, true, 0, [0, 0x02, 0xB0, 18, 0, 1, 0xC1, 0, 0, 0xE0, audioPid, 0xF0, 0, 0x0F, 0xE0, audioPid, 0xF0, 0, 0, 0, 0, 0]);
        byte[] pes = [0, 0, 1, 0xC0, 0, 0, 0x80, 0, 0, .. adts];
        foreach (var (index, part) in pes.Chunk(184).Index()) Packet(audioPid, index == 0, index, part);
        return output.ToArray();
    }

    public static (string, byte[]) Playlist(string body) => ("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes("#EXTM3U\n" + body));
}

/// <summary>Serves fixed responses. A path registered only with a query answers 403 without it, like a signed CDN.</summary>
internal sealed class LocalHttpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, (string ContentType, byte[] Body)> _routes;

    public LocalHttpServer(Dictionary<string, (string ContentType, byte[] Body)> routes)
    {
        _routes = routes;
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = AcceptAsync();
    }

    public string BaseUrl { get; }
    public Uri Url(string path) => new(BaseUrl + path);

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = RespondAsync(await _listener.AcceptTcpClientAsync(_cts.Token));
        }
        catch { /* Disposed. */ }
    }

    private async Task RespondAsync(TcpClient client)
    {
        await Task.Yield();
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var size = await stream.ReadAsync(buffer, _cts.Token);
                if (size == 0) return;
                var target = Encoding.ASCII.GetString(buffer, 0, size).Split(' ')[1];
                var path = target.Split('?')[0];
                var status = "200 OK";
                if (!_routes.TryGetValue(target, out var entry) && !_routes.TryGetValue(path, out entry))
                {
                    status = _routes.Keys.Any(key => key.StartsWith(path + "?")) ? "403 Forbidden" : "404 Not Found";
                    entry = ("text/plain", []);
                }
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {entry.ContentType}\r\n" +
                    $"Content-Length: {entry.Body.Length}\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n"), _cts.Token);
                await stream.WriteAsync(entry.Body, _cts.Token);
            }
            catch { /* The client went away. */ }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}

[NonParallelizable]
public abstract class MediaBrowserTestBase : TestBase
{
    private MediaTranscodeOptions _previous = null!;

    protected abstract MediaTranscodeOptions CreateOptions();

    [SetUp]
    protected override async Task Setup()
    {
        _previous = CefRuntimeLoader.MediaTranscode;
        CefRuntimeLoader.MediaTranscode = CreateOptions();
        await base.Setup();
    }

    [TearDown]
    public void ResetMedia()
    {
        MediaTranscodeResourceHandler.CancelActiveStreams();
        CefRuntimeLoader.MediaTranscode = _previous;
    }

    protected const string PlayerHtml = """
<!doctype html>
<html>
<head>
<meta charset="utf-8" />
<script>
// Minimal hls.js-compatible stub matching k-iradio.dhal.kr usage
window.Hls = function() {
  this._listeners = {};
  this.origAttachCalled = false;
  this.origLoadCalled = false;
  this.destroyed = false;
};
window.Hls.isSupported = function() { return true; };
window.Hls.Events = {
  MANIFEST_PARSED: 'hlsManifestParsed',
  ERROR: 'hlsError'
};
window.Hls.ErrorTypes = {
  NETWORK_ERROR: 'networkError',
  MEDIA_ERROR: 'mediaError'
};
window.Hls.ErrorDetails = {
  MANIFEST_LOAD_ERROR: 'manifestLoadError'
};
window.Hls.prototype.on = function(ev, fn) {
  (this._listeners[ev] = this._listeners[ev] || []).push(fn);
};
window.Hls.prototype.trigger = function(ev, data) {
  var list = this._listeners[ev] || [];
  for (var i = 0; i < list.length; i++) {
    list[i](ev, data);
  }
};
window.Hls.prototype.loadSource = function(url) {
  this.origLoadCalled = true;
  this.origLoadUrl = url;
};
window.Hls.prototype.attachMedia = function(media) {
  this.origAttachCalled = true;
  this.origAttachMedia = media;
};
window.Hls.prototype.detachMedia = function() {};
window.Hls.prototype.destroy = function() {
  this.destroyed = true;
};
</script>
</head>
<body>
  <audio id="audio" muted></audio>
  <video id="video" muted></video>
</body>
</html>
""";

    protected Task LoadHttpUrlAsync(string url)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Unsubscribe()
        {
            Browser.LoadEnd -= OnLoadEnd;
            Browser.LoadError -= OnLoadError;
        }

        void OnLoadEnd(object sender, Xilium.CefGlue.Common.Events.LoadEndEventArgs e)
        {
            if (e.Frame.IsMain && e.Frame.Url.StartsWith(url, StringComparison.OrdinalIgnoreCase))
            {
                Unsubscribe();
                tcs.TrySetResult(true);
            }
        }

        void OnLoadError(object sender, Xilium.CefGlue.Common.Events.LoadErrorEventArgs e)
        {
            if (e.Frame.IsMain)
            {
                Unsubscribe();
                tcs.TrySetException(new Exception($"LoadError: {e.ErrorCode} {e.ErrorText} ({e.FailedUrl})"));
            }
        }

        Browser.LoadEnd += OnLoadEnd;
        Browser.LoadError += OnLoadError;
        Browser.Address = url;
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    protected async Task<string> WaitForJsTestResultAsync(TimeSpan timeout, int pollMilliseconds = 100, Action? onPoll = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var res = await EvaluateJavascript<string>("return window.__testResult || '';");
            if (!string.IsNullOrEmpty(res))
            {
                return res;
            }
            onPoll?.Invoke();
            await Task.Delay(pollMilliseconds);
        }

        return await EvaluateJavascript<string>("return window.__testDebug || 'timeout';");
    }

    /// <summary>
    /// Runs a script with the page's elements and an Hls player in scope, then waits until the condition
    /// holds and evaluates the result expression. An Hls or media error fails the test at once.
    /// </summary>
    protected async Task<string> PlayAsync(string script, string until, string result = "'ok'", int seconds = 15)
    {
        await EvaluateJavascript<bool>($$"""
            const a = document.querySelector('audio'), v = document.querySelector('video');
            for (const media of [a, v]) if (media) media.muted = true;
            const h = window.player = new Hls();
            h.on(Hls.Events.ERROR, () => window.__testResult = 'Hls error ' + (a.error ?? v?.error)?.message);
            {{script}}
            const poll = setInterval(() => {
              window.__testDebug = JSON.stringify([a, v].map(m => m && [m.currentTime, m.readyState, m.videoWidth, m.currentSrc, m.error?.message]));
              if (window.__testResult || !({{until}})) return;
              clearInterval(poll);
              window.__testResult = {{result}};
            }, 50);
            return true;
            """);
        return await WaitForJsTestResultAsync(TimeSpan.FromSeconds(seconds));
    }

    protected static async Task AssertVideoReleased(int remainingProcesses = 0)
    {
        for (var i = 0; i < 50 && MediaTranscodeResourceHandler.ActiveVideoStreams > 0; i++) await Task.Delay(100);
        Assert.Zero(MediaTranscodeResourceHandler.ActiveVideoStreams);
        Assert.AreEqual(remainingProcesses, MediaProcess.ActiveCount);
    }
}
