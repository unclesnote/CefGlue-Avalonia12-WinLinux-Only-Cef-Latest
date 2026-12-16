#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Xilium.CefGlue.Common;
using Xilium.CefGlue.Common.MediaTranscoding;

namespace CefGlue.Tests.MediaTranscoding;

/// <summary>Everything that needs neither a browser nor, except for the last tests, installed codecs.</summary>
[NonParallelizable]
public class MediaTranscodeTests
{
    private const string StreamUrl = "https://example.com/__cefglue_media_stream";
    private static readonly Uri Playlist = new("https://example.com/live/master.m3u8");
    private static readonly Dictionary<string, string> NoHeaders = new();
    private MediaTranscodeOptions _previous = null!;
    private static MediaTranscodeOptions Options => CefRuntimeLoader.MediaTranscode;

    [SetUp]
    public void Setup()
    {
        _previous = CefRuntimeLoader.MediaTranscode;
        CefRuntimeLoader.MediaTranscode = new();
    }

    [TearDown]
    public void Reset()
    {
        MediaTranscodeResourceHandler.CancelActiveStreams();
        CefRuntimeLoader.MediaTranscode = _previous;
    }

    private static MediaTranscodeResourceHandler Create(params IMediaTranscodeBackend[] backends)
        => new(backends, new(Playlist, NoHeaders, MediaTranscodeKind.Video));

    private static string Drain(MediaTranscodeResourceHandler handler, int chunk = 65536)
    {
        using var output = new MemoryStream();
        while (handler.ReadAvailable(output, chunk, out _) > 0) { }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    // ---- Configuration and backend order ----

    [Test]
    public void Defaults_AreOptInWithOneVideoStream()
    {
        Assert.IsFalse(Options.Enabled);
        Assert.AreEqual(VideoQuality.Balanced, Options.Video.Quality);
        Assert.AreEqual(1, Options.Video.MaxConcurrentStreams);
        Assert.Throws<ArgumentOutOfRangeException>(() => Options.Video.MaxConcurrentStreams = 0);
        Assert.AreEqual(1, Options.Video.Slots.CurrentCount);
        Options.Video.MaxConcurrentStreams = 3;
        Assert.AreEqual(3, Options.Video.Slots.CurrentCount);
        Assert.IsEmpty(MediaTranscodeService.GetBackends(Options, MediaTranscodeKind.Audio, windows: false));
        Assert.Throws<ArgumentNullException>(() => CefRuntimeLoader.MediaTranscode = null!);
    }

    [TestCase(MediaBackendPreference.OsCodecThenFfmpeg, "custom,os,customFfmpeg,ffmpeg")]
    [TestCase(MediaBackendPreference.FfmpegThenOsCodec, "customFfmpeg,ffmpeg,custom,os")]
    [TestCase(MediaBackendPreference.OsCodecOnly, "custom,os")]
    [TestCase(MediaBackendPreference.FfmpegOnly, "customFfmpeg,ffmpeg")]
    public void Backends_FollowPreferenceAndPlatform(MediaBackendPreference preference, string expected)
    {
        var os = new FakeBackend();
        var ffmpeg = new FakeBackend(type: MediaBackendType.Ffmpeg);
        var audio = new FakeBackend(kind: MediaTranscodeKind.Audio);
        Options.Audio.Enabled = Options.Video.Enabled = true;
        Options.Preference = preference;
        Options.CustomBackends = [audio, ffmpeg, os];
        foreach (var (windows, native) in new[] { (true, typeof(MediaFoundationVideoBackend)), (false, typeof(GStreamerVideoBackend)) })
        {
            var names = MediaTranscodeService.GetBackends(Options, MediaTranscodeKind.Video, windows).Select(b =>
                b == os ? "custom" : b == ffmpeg ? "customFfmpeg" : b.GetType() == native ? "os" : b is FfmpegVideoBackend ? "ffmpeg" : "unexpected");
            Assert.AreEqual(expected, string.Join(",", names));
        }
        Assert.Zero(os.Probes + ffmpeg.Probes);
    }

    [Test]
    public void AudioBackends_MatchPlatform()
    {
        Options.Audio.Enabled = true;
        CollectionAssert.AreEqual(new[] { typeof(MediaFoundationAudioBackend), typeof(FfmpegAudioBackend) },
            MediaTranscodeService.GetBackends(Options, MediaTranscodeKind.Audio, windows: true).Select(b => b.GetType()));
        CollectionAssert.AreEqual(new[] { typeof(GStreamerAudioBackend), typeof(FfmpegAudioBackend) },
            MediaTranscodeService.GetBackends(Options, MediaTranscodeKind.Audio, windows: false).Select(b => b.GetType()));
    }

    [Test]
    public void PerKindPreference_OverridesGlobalPreference()
    {
        Options.Audio.Enabled = Options.Video.Enabled = true;
        Options.Preference = MediaBackendPreference.OsCodecThenFfmpeg;
        Options.Audio.Preference = MediaBackendPreference.FfmpegOnly;
        Options.Video.Preference = MediaBackendPreference.FfmpegThenOsCodec;

        CollectionAssert.AreEqual(new[] { typeof(FfmpegAudioBackend) },
            MediaTranscodeService.GetBackends(Options, MediaTranscodeKind.Audio, windows: true).Select(b => b.GetType()));
        CollectionAssert.AreEqual(new[] { typeof(FfmpegVideoBackend), typeof(MediaFoundationVideoBackend) },
            MediaTranscodeService.GetBackends(Options, MediaTranscodeKind.Video, windows: true).Select(b => b.GetType()));

        Options.Audio.Preference = null;
        CollectionAssert.AreEqual(new[] { typeof(MediaFoundationAudioBackend), typeof(FfmpegAudioBackend) },
            MediaTranscodeService.GetBackends(Options, MediaTranscodeKind.Audio, windows: true).Select(b => b.GetType()));
    }

    // ---- Request validation ----

    [TestCase("&media=video&url=https://cdn.example.com/live.m3u8", "GET", 200)]
    [TestCase("&media=audio&url=https://cdn.example.com/live.m3u8", "GET", 415, TestName = "Disabled audio")]
    [TestCase("&media=other&url=https://cdn.example.com/live.m3u8", "GET", 415)]
    [TestCase("&media=video&url=https://cdn.example.com/file.mp4", "GET", 415)]
    [TestCase("&media=video&url=https://cdn.example.com/live.m3u8", "POST", 405)]
    [TestCase("&media=video&url=file%3A%2F%2F%2Fetc%2Fpasswd", "GET", 400)]
    [TestCase("&media=video&url=https%3A%2F%2Fexample.com%2F__cefglue_media_stream%3Ftoken%3Dx", "GET", 400, TestName = "Request to itself")]
    [TestCase("&media=video", "GET", 400, TestName = "Missing url")]
    public void Service_ValidatesRequests(string query, string method, int status)
    {
        Options.Video.Enabled = true;
        using var media = new MediaTranscodeService();
        Assert.AreEqual(status, media.TryCreateHandler($"{StreamUrl}?token={media.Token}{query}", method)!.StatusCode);
    }

    [Test]
    public void Service_IgnoresRequestsWithoutItsToken()
    {
        Options.Audio.Enabled = true;
        using var media = new MediaTranscodeService();
        using var other = new MediaTranscodeService();
        const string target = "&media=audio&url=https://example.com/a.aac";
        Assert.IsNull(media.TryCreateHandler($"{StreamUrl}?{target}", "GET"));
        Assert.IsNull(media.TryCreateHandler($"{StreamUrl}?token={other.Token}{target}", "GET"));
        Assert.IsNull(media.TryCreateHandler($"https://example.com/other?token={media.Token}{target}", "GET"));
        media.Dispose();
        Assert.IsNull(media.TryCreateHandler($"{StreamUrl}?token={media.Token}{target}", "GET"));
    }

    [Test]
    public void Service_ForwardsOnlySafeHeaders()
    {
        Options.Audio.Enabled = true;
        using var media = new MediaTranscodeService();
        var url = $"{StreamUrl}?token={media.Token}&media=audio&url=https://example.com/a.aac";
        string? Header(string name) => name switch
        {
            "User-Agent" => "Test/1.0\r\nX-Injected: 1", "Origin" => "null", "Referer" => "https://header/", _ => "secret"
        };
        CollectionAssert.AreEquivalent(new Dictionary<string, string> { ["Referer"] = "https://header/" },
            media.TryCreateHandler(url, "GET", Header)!.Request!.Headers);
        CollectionAssert.AreEquivalent(new Dictionary<string, string> { ["Referer"] = "https://page/a b" },
            media.TryCreateHandler(url + "&referer=https%3A%2F%2Fpage%2Fa+b", "GET", Header)!.Request!.Headers);
        Assert.IsEmpty(media.TryCreateHandler(url + "&referer=x%0d%0aX-Injected: 1", "GET", Header)!.Request!.Headers);
    }

    // ---- Streaming, fallback and lifetime ----

    [TestCase(true)]
    [TestCase(false)]
    public async Task Fallback_NeverMixesContainers(bool commitFirst)
    {
        var primary = new FakeBackend(async (stream, ct) =>
        {
            if (commitFirst) await stream.WriteAsync("first"u8.ToArray(), ct);
            throw new IOException("Encoder failed");
        });
        var secondary = new FakeBackend((stream, ct) => stream.WriteAsync("second"u8.ToArray(), ct).AsTask(), contentType: "video/other");
        var handler = Create(primary, secondary);
        var opens = 0;
        await handler.RunAsync(opened => { Assert.True(opened); opens++; });
        Assert.AreEqual(1, opens);
        Assert.AreEqual(200, handler.StatusCode);
        Assert.AreEqual(commitFirst ? "video/webm" : "video/other", handler.ContentType);
        Assert.AreEqual(commitFirst ? "first" : "second", Drain(handler, chunk: 2));
        Assert.AreEqual(commitFirst ? 0 : 1, secondary.Probes, "A backend must not be checked before its turn.");
    }

    [Test]
    public async Task Failures_ReportWhyNothingPlays()
    {
        var absent = new FakeBackend(available: () => false);
        var broken = new FakeBackend(available: () => throw new InvalidOperationException("Broken probe"));
        var handler = Create(absent, broken);
        await handler.RunAsync(_ => { });
        Assert.AreEqual(503, handler.StatusCode);
        Assert.AreEqual("No Video transcode backend available", Drain(handler));

        var synchronous = new FakeBackend((_, _) => throw new IOException());
        var silent = new FakeBackend((_, _) => Task.CompletedTask);
        handler = Create(absent, synchronous, silent);
        await handler.RunAsync(_ => { });
        Assert.AreEqual(502, handler.StatusCode);
        Assert.AreEqual(1, silent.Starts);
    }

    [TestCase(MediaTransport.Element, 200, "webm", TestName = "Element skips frames")]
    [TestCase(MediaTransport.Frames, 200, "frames", TestName = "Frames skips WebM")]
    [TestCase(MediaTransport.Negotiate, 204, "", TestName = "Negotiation hands WebM to the element")]
    public async Task Transport_SelectsTheMatchingBackend(object transport, int status, string body)
    {
        var webm = new FakeBackend((s, ct) => s.WriteAsync("webm"u8.ToArray(), ct).AsTask());
        var frames = new FakeBackend((s, ct) => s.WriteAsync("frames"u8.ToArray(), ct).AsTask(), contentType: MediaFrameWriter.ContentType);
        var handler = new MediaTranscodeResourceHandler([webm, frames], new(Playlist, NoHeaders, MediaTranscodeKind.Video),
            transport: (MediaTransport)transport);
        await handler.RunAsync(Assert.True);
        Assert.AreEqual(status, handler.StatusCode);
        Assert.AreEqual(body, Drain(handler));
    }

    [Test]
    public async Task BrowserLifetimes_IsolateRequestsAndRejectLateOpen()
    {
        var audio = new FakeBackend(async (output, ct) =>
        {
            await output.WriteAsync(new byte[] { 1 }, ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, MediaTranscodeKind.Audio);
        Options.Audio.Enabled = true;
        Options.CustomBackends = [audio];
        using var first = new MediaTranscodeService();
        using var second = new MediaTranscodeService();

        static MediaTranscodeResourceHandler Open(MediaTranscodeService service) =>
            service.TryCreateHandler($"{StreamUrl}?token={service.Token}&media=audio&url=https://example.com/live.aac", "GET")!;
        static async Task<Task> Start(MediaTranscodeResourceHandler handler)
        {
            var ready = new TaskCompletionSource();
            var run = handler.RunAsync(_ => ready.TrySetResult());
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
            return run;
        }

        var late = Open(first);
        var a = await Start(Open(first));
        var b = await Start(Open(second));
        Assert.AreEqual(2, audio.Starts);
        first.Dispose();
        first.Dispose();
        await a.WaitAsync(TimeSpan.FromSeconds(3));
        await late.RunAsync(Assert.False);
        Assert.AreEqual(2, audio.Starts);
        Assert.False(b.IsCompleted);
        Assert.AreEqual(1, MediaTranscodeResourceHandler.ActiveStreams);
        second.ResetDocument();
        await b.WaitAsync(TimeSpan.FromSeconds(3));
        var restarted = await Start(Open(second));
        Assert.AreEqual(3, audio.Starts);
        second.Dispose();
        await restarted.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Zero(MediaTranscodeResourceHandler.ActiveStreams);
    }

    [Test]
    public async Task SustainedPlayback_BoundsBacklogAndDrainsInOrder()
    {
        const int chunkSize = 16 * 1024, count = 4096;
        int consumed = 0, peakBacklog = 0;
        var handler = Create(new FakeBackend(async (output, token) =>
        {
            var bytes = new byte[chunkSize];
            for (var i = 0; i < count; i++)
            {
                BitConverter.TryWriteBytes(bytes, i);
                await output.WriteAsync(bytes, token);
                peakBacklog = Math.Max(peakBacklog, i + 1 - Volatile.Read(ref consumed));
            }
        }));
        var opened = new TaskCompletionSource();
        var run = handler.RunAsync(_ => opened.SetResult());
        await opened.Task;
        using var buffer = new MemoryStream(chunkSize);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (consumed < count)
        {
            buffer.SetLength(0);
            while (buffer.Length < chunkSize)
            {
                var before = (int)buffer.Length;
                // An odd size makes reads end inside the pipe's internal blocks.
                var size = handler.ReadAvailable(buffer, Math.Min(5000, chunkSize - before), out _);
                Assert.AreEqual(buffer.Length - before, size);
                if (size == 0) await Task.Delay(1, timeout.Token);
            }
            Assert.AreEqual(consumed, BitConverter.ToInt32(buffer.GetBuffer(), 0));
            Interlocked.Increment(ref consumed);
        }
        await run.WaitAsync(timeout.Token);
        // 1 MiB queued, one chunk being written and one being read.
        Assert.LessOrEqual(peakBacklog, 66);
        Assert.Zero(handler.ReadAvailable(buffer, chunkSize, out var completed));
        Assert.True(completed);
    }

    [Test]
    public async Task FullQueueAndStreamLimit_ReleaseOnCancel()
    {
        var blocked = new FakeBackend((s, ct) => s.WriteAsync(new byte[2 * 1024 * 1024], ct).AsTask());
        var first = Create(blocked);
        var ready = new TaskCompletionSource();
        var run = first.RunAsync(_ => ready.SetResult());
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(run.IsCompleted);
        var second = Create(blocked);
        await second.RunAsync(_ => { }).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(503, second.StatusCode);
        Assert.AreEqual(1, MediaTranscodeResourceHandler.ActiveVideoStreams);

        // A replacement waits briefly for the previous stream.
        var third = Create(new FakeBackend((s, ct) => s.WriteAsync("next"u8.ToArray(), ct).AsTask()));
        var replacement = third.RunAsync(Assert.True);
        first.CancelForTesting();
        await run.WaitAsync(TimeSpan.FromSeconds(3));
        await replacement.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual("next", Drain(third));
        Assert.Zero(first.ReadAvailable(Stream.Null, 1, out var completed));
        Assert.True(completed);
        Assert.Zero(MediaTranscodeResourceHandler.ActiveStreams);
        Assert.AreEqual(1, Options.Video.Slots.CurrentCount);
    }

    // ---- HLS ----

    [TestCase(240, "small.m3u8")]
    [TestCase(360, "small.m3u8")]
    [TestCase(480, "small.m3u8")]
    [TestCase(720, "large.m3u8")]
    [TestCase(int.MaxValue, "large.m3u8")]
    public void VideoVariant_IsLargestWithinLimitThenCheapest(int height, string expected)
    {
        const string text = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=100000,CODECS="mp4a.40.2"
            audio.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720,CODECS="avc1.4d401f,mp4a.40.2"
            large.m3u8
            #EXT-X-STREAM-INF:AVERAGE-BANDWIDTH=1,BANDWIDTH=900000,RESOLUTION=640x360
            expensive.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=640x360
            small.m3u8
            """;
        Assert.AreEqual(new Uri(Playlist, expected), HlsPlaylist.SelectVideoVariant(text, Playlist, height));
        Assert.IsNull(HlsPlaylist.SelectVideoVariant("#EXTM3U\n#EXTINF:4,\na.ts", Playlist, height));
        Assert.Throws<NotSupportedException>(() => HlsPlaylist.SelectVideoVariant(
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1,CODECS=\"hvc1\"\nhevc.m3u8", Playlist, height));
    }

    [TestCase("#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aac\",NAME=\"Korean, main\",URI=\"audio.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=1,AUDIO=\"aac\"\nother.m3u8", "audio.m3u8")]
    [TestCase("#EXT-X-STREAM-INF:BANDWIDTH=1,RESOLUTION=1280x720\nvideo.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=2,CODECS=\"mp4a.40.2\"\nradio.m3u8", "radio.m3u8")]
    [TestCase("#EXT-X-STREAM-INF:BANDWIDTH=2,RESOLUTION=1280x720\r\nhigh.m3u8\r\n#EXT-X-STREAM-INF:BANDWIDTH=1,RESOLUTION=426x240\r\nlow.m3u8", "low.m3u8")]
    public void AudioVariant_PrefersAudioTrackThenAudioOnlyThenCheapest(string body, string expected)
        => Assert.AreEqual(new Uri(Playlist, expected), HlsPlaylist.SelectAudioVariant("#EXTM3U\n" + body, Playlist));

    [Test]
    public void MediaPlaylist_ParsesSequenceDurationAndRelativeUris()
    {
        var parsed = HlsPlaylist.Parse("""
            #EXTM3U
            #EXT-X-TARGETDURATION:6
            #EXT-X-MEDIA-SEQUENCE:59054227
            #EXTINF:4.011,
            a.aac?m=1
            #EXTINF:3.989,
            b.aac
            #EXT-X-ENDLIST
            """, new Uri("https://example.com/live/list.m3u8?Policy=abc"));
        Assert.True(parsed.HasSequence);
        Assert.True(parsed.IsFinished);
        Assert.AreEqual(6.0, parsed.TargetDuration);
        CollectionAssert.AreEqual(new[] { (59054227L, new Uri("https://example.com/live/a.aac?m=1")),
            (59054228L, new Uri("https://example.com/live/b.aac")) }, parsed.Segments);
        foreach (var tag in new[] { "MAP", "KEY", "BYTERANGE" })
            Assert.Throws<NotSupportedException>(() => HlsPlaylist.Parse($"#EXTM3U\n#EXT-X-{tag}:x", Playlist));
    }

    [Test]
    public async Task Reader_FollowsMasterPlaylistRetriesSignedSegmentsAndStripsId3()
    {
        using var server = new LocalHttpServer(new()
        {
            ["/master.m3u8"] = MediaFixture.Playlist("#EXT-X-STREAM-INF:BANDWIDTH=1\nmedia.m3u8?sig=1\n"),
            ["/media.m3u8"] = MediaFixture.Playlist("#EXT-X-MEDIA-SEQUENCE:10\na.aac\nb.aac\nc.aac\n#EXT-X-ENDLIST\n"),
            ["/a.aac"] = ("audio/aac", MediaFixture.WithId3([1, 2])),
            ["/b.aac?sig=1"] = ("audio/aac", [3]),
            ["/c.aac"] = ("audio/aac", [4])
        });
        var received = new List<byte>();
        await foreach (var audio in HlsStreamReader.ReadAudioAsync(new(server.Url("/master.m3u8"), NoHeaders), default))
            received.AddRange(audio.ToArray());
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, received);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Reader_JoinsLiveEdgeWithoutRepeatingSegments(bool numbered)
    {
        var routes = new Dictionary<string, (string, byte[])>();
        for (byte i = 1; i <= 5; i++) routes[$"/{i}.aac"] = ("audio/aac", [i]);
        (string, byte[]) Live(int from) => MediaFixture.Playlist(
            (numbered ? $"#EXT-X-MEDIA-SEQUENCE:{from}\n" : "") + $"#EXT-X-TARGETDURATION:1\n{from}.aac\n{from + 1}.aac\n{from + 2}.aac\n{from + 3}.aac\n");
        routes["/live.m3u8"] = Live(1);
        using var server = new LocalHttpServer(routes);
        var received = new List<byte>();
        await foreach (var audio in HlsStreamReader.ReadAudioAsync(new(server.Url("/live.m3u8"), NoHeaders), default))
        {
            received.Add(audio.Span[0]);
            if (received.Count == 2) routes["/live.m3u8"] = Live(2);
            if (received.Count == 3) break;
        }
        CollectionAssert.AreEqual(new byte[] { 3, 4, 5 }, received);
    }

    [Test]
    public void Segments_LoseId3AndTransportStream()
    {
        byte[] adts = [0xFF, 0xF1, .. Enumerable.Range(2, 400).Select(i => (byte)i)];
        CollectionAssert.AreEqual(adts, TransportStream.ExtractAudio(adts).ToArray());
        CollectionAssert.AreEqual(adts, TransportStream.ExtractAudio(MediaFixture.WithId3(MediaFixture.WithId3(adts))).ToArray());
        var ts = MediaFixture.WithTransportStream(adts);
        Assert.True(TransportStream.IsMpegTs(ts));
        CollectionAssert.AreEqual(adts, TransportStream.ExtractAudio(ts).ToArray());
        CollectionAssert.AreEqual(adts, TransportStream.ExtractAudio(MediaFixture.WithId3(ts)).ToArray());
        CollectionAssert.AreEqual(adts, TransportStream.ExtractAudio(ts[188..]).ToArray(), "Missing PAT");
        CollectionAssert.AreEqual(adts, TransportStream.ExtractAudio([.. ts[..376], 1, 2, 3, .. ts[376..]]).ToArray(), "Lost sync");
        Assert.True(TransportStream.ExtractAudio(ts[..376]).IsEmpty, "No audio packets");
        Assert.True(TransportStream.ExtractAudio([]).IsEmpty);
        byte[] footer = [.. "ID3\x04\0"u8, 0x10, 0, 0, 0, 5, .. new byte[15], 1];
        Assert.AreEqual(25, TransportStream.GetId3Length(footer));
        Assert.Zero(TransportStream.GetId3Length([.. "ID3\x04\0\0"u8, 0, 0, 1, 0, 9]), "Truncated tag");
    }

    [Test]
    public async Task AdtsFrames_ExtractTailAndAlignDirectStreams()
    {
        static byte[] Frame(int payloadBytes, byte fill)
        {
            var len = 7 + payloadBytes;
            var f = new byte[len];
            Array.Fill(f, fill);
            f[0] = 0xFF;
            f[1] = 0xF1;
            f[2] = 0x50;
            f[3] = (byte)(0x80 | len >> 11 & 3);
            f[4] = (byte)(len >> 3);
            f[5] = (byte)((len & 7) << 5 | 0x1F);
            f[6] = 0xFC;
            return f;
        }

        var frames = Enumerable.Range(1, 10).Select(i => Frame(200 + i, (byte)i)).ToArray();
        var stream = frames.SelectMany(f => f).ToArray();
        Assert.True(TransportStream.IsAdts(stream));
        Assert.AreEqual(stream.Length, TransportStream.GetCompleteAdtsLength([.. stream, 0xFF, 0xF1, 0x50]));
        CollectionAssert.AreEqual(frames[^6..].SelectMany(f => f).ToArray(), TransportStream.GetAdtsTail(stream, 6).ToArray());
        CollectionAssert.AreEqual(frames[0], TransportStream.GetAdtsTail(frames[0], 6).ToArray());
        Assert.True(TransportStream.GetAdtsTail(new byte[] { 1, 2, 3, 4 }).IsEmpty);

        var large = Enumerable.Range(0, 250).SelectMany(i => Frame(250, (byte)(i & 0x7F))).ToArray();
        using var server = new LocalHttpServer(new() { ["/live.aac"] = ("audio/aac", MediaFixture.WithId3(large)) });
        var rebuilt = new List<byte>();
        var chunks = 0;
        await foreach (var chunk in HlsStreamReader.ReadAudioAsync(new(server.Url("/live.aac"), NoHeaders), default))
        {
            chunks++;
            Assert.True(TransportStream.IsAdts(chunk.Span));
            Assert.AreEqual(chunk.Length, TransportStream.GetCompleteAdtsLength(chunk.Span));
            rebuilt.AddRange(chunk.ToArray());
        }
        Assert.Greater(chunks, 1);
        CollectionAssert.AreEqual(large, rebuilt);
    }

    [Test, Requires(MediaTool.Ffmpeg)]
    public async Task AdtsOverlapSplicer_EliminatesSegmentBoundaryDiscontinuity()
    {
        var ffmpeg = MediaFixture.Ffmpeg.ResolveExecutablePath()!;
        byte[] RunFfmpeg(string args, byte[]? input = null)
        {
            using var process = Process.Start(new ProcessStartInfo(ffmpeg, args)
            {
                UseShellExecute = false,
                RedirectStandardInput = input != null,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            process.BeginErrorReadLine();
            if (input != null)
            {
                process.StandardInput.BaseStream.Write(input);
                process.StandardInput.Close();
            }
            using var ms = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(ms);
            process.WaitForExit();
            Assert.Zero(process.ExitCode);
            return ms.ToArray();
        }

        byte[] DecodeAdtsToPcm(byte[] adts) =>
            RunFfmpeg("-nostdin -v error -f aac -i pipe:0 -f s16le -acodec pcm_s16le pipe:1", adts);

        var fullAdts = RunFfmpeg("-nostdin -v error -f lavfi -i sine=frequency=440:sample_rate=48000 -t 1.6 -ac 2 -c:a aac -b:a 128k -f adts pipe:1");
        var frameOffsets = new List<int>();
        for (var pos = 0; pos + 7 <= fullAdts.Length;)
        {
            var len = (fullAdts[pos + 3] & 3) << 11 | fullAdts[pos + 4] << 3 | fullAdts[pos + 5] >> 5;
            frameOffsets.Add(pos);
            pos += len;
        }
        Assert.Greater(frameOffsets.Count, 60);
        int s1 = frameOffsets[18], s2 = frameOffsets[36], s3 = frameOffsets[54];
        ReadOnlyMemory<byte>[] segments = [fullAdts.AsMemory(0, s1), fullAdts.AsMemory(s1, s2 - s1),
            fullAdts.AsMemory(s2, s3 - s2), fullAdts.AsMemory(s3)];

        static int MaxSampleDiff(byte[] expected, byte[] actual)
        {
            Assert.AreEqual(expected.Length, actual.Length);
            var max = 0;
            for (var i = 0; i < expected.Length; i += 2)
                max = Math.Max(max, Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(expected.AsSpan(i)) -
                    BinaryPrimitives.ReadInt16LittleEndian(actual.AsSpan(i))));
            return max;
        }

        var reference = DecodeAdtsToPcm(fullAdts);
        var naive = segments.SelectMany(seg => DecodeAdtsToPcm(seg.ToArray())).ToArray();
        Assert.Greater(MaxSampleDiff(reference, naive), 2000,
            "Per-segment decoder resets cause an MDCT waveform jump at every segment boundary.");

        var splicer = new AdtsOverlapSplicer();
        var scratch = new byte[16 * 1024];
        using var splicedStream = new MemoryStream();
        foreach (var seg in segments)
        {
            await splicer.DecodeAsync(seg, scratch,
                data => new MemoryStream(DecodeAdtsToPcm(data)),
                (reader, buf, _) => reader.Read(buf, 0, Math.Min(buf.Length, 4096)),
                (pcm, ct) => splicedStream.WriteAsync(pcm, ct),
                CancellationToken.None);
        }
        Assert.Zero(MaxSampleDiff(reference, splicedStream.ToArray()),
            "Overlap-primed segment decode must be bit-exact with a continuous decoder.");
    }

    // ---- FFmpeg lookup ----

    [Test]
    public void FfmpegSource_FindsFilesAndExtractsStreamsOnce()
    {
        var folder = Directory.CreateTempSubdirectory("CefGlue.Tests.Ffmpeg").FullName;
        try
        {
            var existing = Path.Combine(folder, "existing");
            File.WriteAllText(existing, "stub");
            var missing = FfmpegBinarySource.FromFilePath(Path.Combine(folder, "missing"));
            Assert.IsNull(missing.ResolveExecutablePath());
            Assert.AreEqual(existing, FfmpegBinarySource.Chain(missing, FfmpegBinarySource.FromFilePath(existing)).ResolveExecutablePath());
            Assert.IsNull(FfmpegBinarySource.Chain(missing).ResolveExecutablePath());
            Assert.IsNull(FfmpegBinarySource.FromEmbeddedResource(GetType().Assembly, "Missing.Resource").ResolveExecutablePath());

            var opened = 0;
            IFfmpegExecutableProvider Extract(string content) => FfmpegBinarySource.FromStream(() =>
            {
                opened++;
                return new MemoryStream(Encoding.UTF8.GetBytes(content));
            }, "v1", Path.Combine(folder, "extracted"));
            var provider = Extract("first");
            var path = provider.ResolveExecutablePath()!;
            Assert.AreEqual(path, provider.ResolveExecutablePath());
            Assert.AreEqual(1, opened);
            Assert.AreEqual("first", File.ReadAllText(path));
            if (!OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute));
            Assert.AreEqual("replaced", File.ReadAllText(Extract("replaced").ResolveExecutablePath()!));
            CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(Path.GetDirectoryName(path)!), "Temporary files remain");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Test]
    public void FfmpegSource_KeepsCacheKeysInsideTheCacheFolder()
    {
        var path = FfmpegBinarySource.FromStream(() => new MemoryStream([1]), "../../../../etc/evil-key").ResolveExecutablePath()!;
        try { StringAssert.StartsWith(Path.Combine(Path.GetTempPath(), "CefGlue", "ffmpeg") + Path.DirectorySeparatorChar, Path.GetFullPath(path)); }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    // ---- Encoders ----

    [TestCase(1280, 720, VideoQuality.Balanced, 854, 480)]
    [TestCase(1920, 1080, VideoQuality.Low, 640, 360)]
    [TestCase(640, 480, VideoQuality.High, 640, 480)]
    [TestCase(1920, 1080, VideoQuality.Original, 1920, 1080)]
    public void NativeVideo_UsesEvenBoundedDimensions(int w, int h, VideoQuality quality, int width, int height)
    {
        Assert.AreEqual((width, height), MediaFoundationVideoBackend.Fit(w, h, VideoProfile.For(quality)));
        Assert.Throws<InvalidDataException>(() => MediaFoundationVideoBackend.Fit(8192, 4320, VideoProfile.For(quality)));
    }

    [Test]
    public void WavHeader_DescribesAnEndlessPcmStream()
    {
        var header = MediaFoundationAudioBackend.WavHeader(new(44100, 1));
        Assert.AreEqual("52494646FFFFFFFF57415645666D7420" + "100000000100010044AC000088580100" + "0200100064617461FFFFFFFF", Convert.ToHexString(header));
    }

    [Test]
    public void GStreamer_ParsesElementListAndBuildsBothPipelines()
    {
        CollectionAssert.AreEquivalent(new[] { "vp8enc", "avdec_aac" },
            GStreamer.ParseElements("vpx:  vp8enc: On2 VP8 Encoder\nlibav:  avdec_aac: AAC: decoder\n\nTotal count: 2 plugins\n"));
        var backend = new GStreamerVideoBackend(VideoQuality.Balanced);
        StringAssert.Contains("vavp9enc bitrate=900", backend.Pipeline(hardware: true));
        StringAssert.Contains("vp8enc", backend.Pipeline(hardware: false));
        StringAssert.Contains("max-rate=24", backend.Pipeline(hardware: false));
        StringAssert.DoesNotContain("videoscale", new GStreamerVideoBackend(VideoQuality.Original).Pipeline(hardware: false));
    }

    [Test, Requires(MediaTool.GStreamerAudio)]
    public Task GStreamerAudio_IsLossless() => AssertLosslessAsync(new GStreamerAudioBackend());

    [Test, Requires(MediaTool.GStreamerAudio, MediaTool.Ffmpeg)]
    public async Task FfmpegAudio_IsLossless()
    {
        var backend = new FfmpegAudioBackend(MediaFixture.Ffmpeg);
        await AssertLosslessAsync(backend);

        // Non-ADTS input (e.g. WAV/MP3/fMP4) must cleanly fall back from piped ADTS mode to FFmpeg URL mode.
        const int samples = 4410;
        var wav = new byte[44 + samples * 2];
        MediaFoundationAudioBackend.WavHeader(new(44100, 1)).CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + samples * 2);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), samples * 2);
        for (var i = 0; i < samples; i++)
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2), (short)(12000 * Math.Sin(i * 2 * Math.PI * 440 / 44100)));

        using var server = new LocalHttpServer(new() { ["/tone.wav"] = ("audio/wav", wav) });
        using var output = new MemoryStream();
        await backend.StreamAsync(new(server.Url("/tone.wav"), NoHeaders), output, CancellationToken.None);
        var bytes = output.ToArray();
        Assert.AreEqual("OggS", Encoding.ASCII.GetString(bytes, 0, 4));
        var info = bytes.AsSpan().IndexOf("fLaC"u8) + 8;
        Assert.AreEqual(44100, bytes[info + 10] << 12 | bytes[info + 11] << 4 | bytes[info + 12] >> 4);
        Assert.AreEqual(1, (bytes[info + 12] >> 1 & 7) + 1);
        Assert.Zero(MediaProcess.ActiveCount);
    }

    private static async Task AssertLosslessAsync(IMediaTranscodeBackend backend)
    {
        var adts = await MediaFixture.AdtsAsync();
        using var server = new LocalHttpServer(new()
        {
            ["/adts.m3u8"] = MediaFixture.Playlist("#EXT-X-TARGETDURATION:3\n#EXTINF:2.7,\na.aac\n#EXT-X-ENDLIST\n"),
            ["/ts.m3u8"] = MediaFixture.Playlist("#EXT-X-TARGETDURATION:3\n#EXTINF:2.7,\na.ts\n#EXT-X-ENDLIST\n"),
            ["/a.aac"] = ("audio/aac", MediaFixture.WithId3(adts)),
            ["/a.ts"] = ("video/mp2t", MediaFixture.WithTransportStream(adts))
        });
        foreach (var path in new[] { "/adts.m3u8", "/ts.m3u8", "/a.aac" })
        {
            using var output = new MemoryStream();
            await backend.StreamAsync(new(server.Url(path), NoHeaders), output, CancellationToken.None);
            var bytes = output.ToArray();
            Assert.AreEqual("OggS", Encoding.ASCII.GetString(bytes, 0, 4), path);
            // STREAMINFO follows "fLaC" and a 4-byte block header: 20-bit sample rate, then 3-bit channels - 1.
            var info = bytes.AsSpan().IndexOf("fLaC"u8) + 8;
            Assert.Greater(info, 8, path);
            Assert.AreEqual(44100, bytes[info + 10] << 12 | bytes[info + 11] << 4 | bytes[info + 12] >> 4, path);
            Assert.AreEqual(1, (bytes[info + 12] >> 1 & 7) + 1, path);
        }
        Assert.Zero(MediaProcess.ActiveCount);
    }
}
