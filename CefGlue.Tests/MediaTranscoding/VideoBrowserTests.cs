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
using Xilium.CefGlue.Avalonia;
using Xilium.CefGlue.Common;
using Xilium.CefGlue.Common.MediaTranscoding;

namespace CefGlue.Tests.MediaTranscoding;

/// <summary>Plays H.264 and AAC in Chromium, as WebM from a real encoder or as decoded frames from a fake one.</summary>
public class VideoBrowserTests : MediaBrowserTestBase
{
    protected override MediaTranscodeOptions CreateOptions() => new()
    {
        Audio = { Enabled = true },
        Video = { Enabled = true },
        FfmpegSource = MediaFixture.Ffmpeg
    };

    private static async Task<LocalHttpServer> StartServerAsync(bool withVideo = true) => new(new()
    {
        ["/page.html"] = ("text/html", Encoding.UTF8.GetBytes(PlayerHtml)),
        ["/master.m3u8"] = MediaFixture.Playlist(
            "#EXT-X-MEDIA:TYPE=AUDIO,URI=\"unavailable.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=1280x720\nvideo.m3u8\n"),
        ["/video.m3u8"] = MediaFixture.Playlist("#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:30\n#EXTINF:4,\nsignal.ts\n"),
        ["/signal.ts"] = ("video/mp2t", withVideo ? await MediaFixture.VideoSegmentAsync() : [])
    });

    [Test, Requires(MediaTool.Windows, MediaTool.Ffmpeg)]
    public async Task WindowsMediaFoundation_DecodesMpegTsWithoutAnEncoder()
    {
        var backend = new MediaFoundationVideoBackend(VideoQuality.Balanced);
        Assert.True(backend.IsAvailable(), "Windows Media Foundation must have both H.264 and AAC decoders.");
        var ts = await MediaFixture.VideoSegmentAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var session = MediaFoundationReader.Start();
        using var reader = new MediaFoundationReader(ts, video: true);
        var pcm = reader.ConfigureAudio(null);
        var size = reader.ConfigureVideo(VideoProfile.For(VideoQuality.Balanced));
        Assert.AreEqual((854, 480), size);
        var audio = new byte[MediaFoundationReader.MaxAudioBytes];
        var picture = new byte[size.Width * size.Height * 3 / 2];
        var frames = 0;
        var samples = 0;
        while (reader.ReadVideo(picture, long.MinValue, timeout.Token) is { } frame)
        {
            Assert.AreEqual(picture.Length, frame.Length);
            frames++;
            while (samples < frames * pcm.Rate / 30 && reader.ReadAudio(audio, timeout.Token) is { } sound)
                samples += sound.Length / (2 * pcm.Channels);
        }
        Assert.Greater(frames, 90);
        Assert.Greater(samples, pcm.Rate * 3);
        Assert.Zero(MediaProcess.ActiveCount);
    }

    [TestCase(MediaBackendPreference.OsCodecThenFfmpeg, true)]
    [OsVideoCase(MediaBackendPreference.OsCodecOnly, true)]
    [TestCase(MediaBackendPreference.FfmpegOnly, false)]
    [Requires(MediaTool.Ffmpeg)]
    public async Task Hls_DecodesBothTracksAndReleasesLiveStream(MediaBackendPreference preference, bool attachFirst)
    {
        CefRuntimeLoader.MediaTranscode.Preference = preference;
        using var server = await StartServerAsync();
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        const string load = "h.loadSource('/master.m3u8?key=token');", attach = "h.attachMedia(v);";
        Assert.AreEqual("ok", await PlayAsync($$"""
            v.preload = 'none';
            h.on(Hls.Events.MANIFEST_PARSED, () => v.play());
            {{(attachFirst ? attach + load : load + attach)}}
            const native = () => v.srcObject?.getAudioTracks()[0]?.readyState === 'live';
            """, "v.currentTime > 0.2 && (native() || v.getVideoPlaybackQuality().totalVideoFrames > 1 && v.webkitAudioDecodedByteCount > 0)", """
            (() => {
              const ok = v.videoWidth <= 854 && v.videoWidth > 0 && v.videoHeight <= 480 && v.videoHeight > 0 &&
                         (native() || v.src.includes('&media=video')) && !h.origAttachCalled && !h.origLoadCalled;
              h.destroy();
              return ok && !v.hasAttribute('src') && v.preload === 'none' ? 'ok' : window.__testDebug;
            })()
            """, seconds: 25));
        await AssertVideoReleased();
    }

    [TestCase(MediaBackendPreference.FfmpegOnly)]
    [OsVideoCase(MediaBackendPreference.OsCodecOnly)]
    [Requires(MediaTool.Ffmpeg)]
    public async Task ReplacingVideoAndNavigatingAway_ReleasesOldSessions(MediaBackendPreference preference)
    {
        CefRuntimeLoader.MediaTranscode.Preference = preference;
        using var server = await StartServerAsync();
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        Assert.AreEqual("ok", await PlayAsync("""
            let current, round = 0;
            function change() {
              const old = current, next = current = new Hls(), id = ++round;
              next.on(Hls.Events.ERROR, () => window.__testResult = 'error at ' + id + ': ' + v.error?.message);
              next.on(Hls.Events.MANIFEST_PARSED, () => {
                if (next !== current) window.__testResult = 'stale event';
                else v.play();
              });
              next.loadSource('/master.m3u8?channel=' + id);
              next.attachMedia(v);
              old?.destroy();
            }
            change();
            """, """
            (() => {
              if (v.currentTime < 0.15 || v.paused || !v.videoWidth) return false;
              if (round === 5) return true;
              change();
            })()
            """, seconds: 28));
        Assert.AreEqual(1, MediaTranscodeResourceHandler.ActiveVideoStreams);
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html?next");
        await AssertVideoReleased();
    }

    [TestCase(MediaBackendPreference.FfmpegOnly)]
    [OsVideoCase(MediaBackendPreference.OsCodecOnly)]
    [Requires(MediaTool.Ffmpeg)]
    public async Task DisposingViews_ReleasesStreamsAndProcesses(MediaBackendPreference preference)
    {
        CefRuntimeLoader.MediaTranscode.Preference = preference;
        using var server = await StartServerAsync();
        var iterations = int.TryParse(Environment.GetEnvironmentVariable("CEFGLUE_DISPOSE_ITERATIONS"), out var count)
            ? Math.Clamp(count, 4, 100) : 4;
        var views = new List<WeakReference>();
        for (var i = 0; i < iterations; i++)
        {
            if (i > 0) await InternalSetup(() => new AvaloniaCefBrowser());
            await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
            // Alternate between disposing during startup and during playback.
            const string play = "h.on(Hls.Events.MANIFEST_PARSED, () => v.play()); h.loadSource('/master.m3u8'); h.attachMedia(v);";
            Assert.AreEqual("ok", await PlayAsync(play, i % 2 == 0 ? "true" : "v.currentTime > 0.2"));
            for (var wait = 0; wait < 500 && MediaTranscodeResourceHandler.ActiveVideoStreams == 0; wait++) await Task.Delay(10);
            Assert.AreEqual(1, MediaTranscodeResourceHandler.ActiveVideoStreams);

            views.Add(new WeakReference(Browser));
            // Deliberately omit pause(), detachMedia() and hls.destroy().
            await Run(() => Browser.Dispose());
            await AssertVideoReleased();
            Assert.Zero(MediaTranscodeResourceHandler.ActiveStreams);
        }

        // Replace the last disposed view still referenced by TestBase and the window.
        await InternalSetup(() => new AvaloniaCefBrowser());
        for (var i = 0; i < 10 && views.Any(v => v.IsAlive); i++)
        {
            await Task.Delay(150);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        TestContext.WriteLine($"Collected {views.Count(v => !v.IsAlive)}/{iterations} disposed views");
        Assert.False(views.Any(v => v.IsAlive), "A disposed WebView was still strongly referenced.");
    }

    // ---- Decoded frames: the Windows transport, tested on either OS without codecs ----

    private static FakeBackend CreateSignal(TaskCompletionSource stopped) => new(async (output, ct) =>
    {
        var writer = new MediaFrameWriter(output);
        var video = new byte[854 * 480 * 3 / 2];
        var audio = new byte[960 * 2];
        for (var i = 0; i < audio.Length / 2; i++)
            BinaryPrimitives.WriteInt16LittleEndian(audio.AsSpan(i * 2), (short)(16000 * Math.Sin(i * Math.PI / 48)));
        Array.Fill(video, (byte)128);
        try
        {
            for (long i = 0; ; i++)
            {
                var time = i * 20 * TimeSpan.TicksPerMillisecond;
                if (i % 2 == 0)
                {
                    video.AsSpan(0, 854 * 480).Fill((byte)(30 + i % 200));
                    await writer.WriteAsync(video, 854, 480, 0, time, ct);
                }
                await writer.WriteAsync(audio, 0, 1, 48000, time, ct);
            }
        }
        finally { stopped.TrySetResult(); }
    }, contentType: MediaFrameWriter.ContentType);

    // The page learns at creation whether a backend delivers frames.
    private async Task UseBackendsAsync(MediaBackendPreference preference, params IMediaTranscodeBackend[] backends)
    {
        CefRuntimeLoader.MediaTranscode.Preference = preference;
        CefRuntimeLoader.MediaTranscode.CustomBackends = backends;
        await Run(() => Browser.Dispose());
        await InternalSetup(() => new AvaloniaCefBrowser());
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Frames_PlayBothTracksAndStop(bool dispose, bool encoderFirst)
    {
        var stopped = new TaskCompletionSource();
        var encoder = new FakeBackend((_, _) => throw new InvalidDataException("No WebM encoder"), type: MediaBackendType.Ffmpeg);
        CefRuntimeLoader.MediaTranscode.FfmpegSource = FfmpegBinarySource.FromFilePath("unavailable");
        await UseBackendsAsync(encoderFirst ? MediaBackendPreference.FfmpegThenOsCodec : MediaBackendPreference.OsCodecThenFfmpeg,
            CreateSignal(stopped), encoder);
        using var server = await StartServerAsync(withVideo: false);
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        Assert.AreEqual("ok", await PlayAsync("""
            let audible = false, frames = 0;
            h.on(Hls.Events.MANIFEST_PARSED, async () => {
              v.play();
              const reader = new MediaStreamTrackProcessor({ track: v.srcObject.getAudioTracks()[0] }).readable.getReader();
              try {
                while (!audible) {
                  const { value, done } = await reader.read();
                  if (done) break;
                  const samples = new Float32Array(value.numberOfFrames);
                  value.copyTo(samples, { planeIndex: 0, format: 'f32-planar' });
                  value.close();
                  audible = samples.some(s => s > 0.25) && samples.some(s => s < -0.25);
                }
              } finally { await reader.cancel(); }
            });
            h.loadSource('/stream.m3u8');
            h.attachMedia(v);
            v.requestVideoFrameCallback(function tick() { frames++; v.requestVideoFrameCallback(tick); });
            """, "v.videoWidth === 854 && v.videoHeight === 480 && v.currentTime > 0.4 && frames > 3 && audible && " +
                 "v.srcObject?.getAudioTracks()[0]?.readyState === 'live'"));
        Assert.AreEqual(encoderFirst ? 1 : 0, encoder.Starts);
        if (dispose) await Run(() => Browser.Dispose());
        else Assert.True(await EvaluateJavascript<bool>("""
            const v = document.querySelector('video'), tracks = v.srcObject.getTracks();
            window.player.destroy();
            return v.srcObject === null && tracks.every(t => t.readyState === 'ended');
            """));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Frames_StopWhenDirectVideoIsRemoved()
    {
        var stopped = new TaskCompletionSource();
        await UseBackendsAsync(MediaBackendPreference.OsCodecThenFfmpeg, CreateSignal(stopped));
        using var server = await StartServerAsync(withVideo: false);
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        Assert.AreEqual("ok", await PlayAsync("let tracks; v.src = '/video.m3u8'; v.play().catch(() => {});", """
            (() => {
              if (tracks) return tracks.every(t => t.readyState === 'ended') && !v.srcObject;
              if (!v.srcObject || v.currentTime < 0.25) return false;
              tracks = v.srcObject.getTracks();
              v.remove();
            })()
            """));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // On Windows the real decoder would follow the failing one.
    [Test, Requires(MediaTool.NotWindows, MediaTool.Ffmpeg)]
    public async Task FailedFrames_FallBackToWebM()
    {
        var decoder = new FakeBackend((_, _) => throw new InvalidDataException("Missing decoder"), contentType: MediaFrameWriter.ContentType);
        await UseBackendsAsync(MediaBackendPreference.OsCodecThenFfmpeg, decoder);
        using var server = await StartServerAsync();
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        Assert.AreEqual("ok", await PlayAsync(
            "h.on(Hls.Events.MANIFEST_PARSED, () => v.play()); h.loadSource('/master.m3u8'); h.attachMedia(v);",
            "v.currentTime > 0.25 && v.videoWidth && v.webkitAudioDecodedByteCount > 0 && !v.srcObject"));
        Assert.AreEqual(1, decoder.Starts);
    }

    [Test, Requires(MediaTool.Ffmpeg)]
    public async Task FfmpegFirstWithFramesFallback_SkipsNegotiationRoundTrip()
    {
        var fallbackFrames = CreateSignal(new TaskCompletionSource());
        await UseBackendsAsync(MediaBackendPreference.FfmpegThenOsCodec, fallbackFrames);
        using var server = await StartServerAsync();
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html");
        Assert.AreEqual("ok", await PlayAsync(
            "h.on(Hls.Events.MANIFEST_PARSED, () => v.play()); h.loadSource('/master.m3u8'); h.attachMedia(v);",
            "v.currentTime > 0.25 && v.videoWidth > 0 && v.webkitAudioDecodedByteCount > 0 && !v.srcObject && !v.src.includes('transport=')"));
        Assert.Zero(fallbackFrames.Probes);
        Assert.Zero(fallbackFrames.Starts);
        await LoadHttpUrlAsync(server.BaseUrl + "/page.html?stop");
        await AssertVideoReleased();
    }

    [Test, Timeout(3_700_000), Explicit("Requires a live KBS 1 Radio video broadcast and network access.")]
    public async Task LiveKbs1Radio_SwitchToVideoAndBack()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("CEFGLUE_LIVE_SECONDS"), out var duration)
            ? Math.Clamp(duration, 1, 3600) : 1;
        await LoadHttpUrlAsync("https://k-iradio.dhal.kr/");
        await EvaluateJavascript<bool>($$"""
            const a = document.querySelector('#audio'), v = document.querySelector('#video');
            const b = document.querySelector('#boraBtn'), m = document.querySelector('#muteBtn');
            let step = 0;
            const poll = setInterval(() => {
              const btn = [...document.querySelectorAll('button')].find(el=>el.textContent.includes('KBS 1라디오'));
              if (!btn) return;
              const status = document.querySelector('#nowStatus')?.textContent;
              window.__testDebug = JSON.stringify({step, status, title:b.title, audio:a.readyState, video:v.readyState,
                width:v.videoWidth, time:v.currentTime, frames:v.getVideoPlaybackQuality().totalVideoFrames, error:v.error?.code});
              if (step === 0) {
                if (m.getAttribute('aria-pressed') !== 'true') m.click();
                a.preload = 'auto';
                btn.click(); step++;
              } else if (step === 1 && a.readyState >= 3 && !b.disabled) {
                b.click(); step++;
              } else if (step === 2 && v.currentTime > {{seconds}} && v.videoWidth > 0 &&
                         (v.srcObject?.getAudioTracks()[0]?.readyState === 'live' ||
                         (v.src.includes('&media=video') && v.getVideoPlaybackQuality().totalVideoFrames > 5 && v.webkitAudioDecodedByteCount > 0))) {
                window.__videoResult = window.__testDebug;
                b.click(); step++;
              } else if (step === 3 && !v.srcObject && !v.hasAttribute('src') && a.readyState >= 3 && a.src.includes('/__cefglue_media_stream')) {
                clearInterval(poll);
                window.__testResult = 'ok ' + window.__videoResult;
              }
            }, 150);
            return true;
            """);
        var elapsed = Stopwatch.StartNew();
        var nextSample = 20;
        void RecordMemory()
        {
            if (elapsed.Elapsed.TotalSeconds < nextSample) return;
            var managed = GC.GetTotalMemory(forceFullCollection: true);
            using var host = Process.GetCurrentProcess();
            TestContext.WriteLine($"t={elapsed.Elapsed.TotalSeconds:F0}s managed={managed / 1048576d:F2} MiB " +
                $"RSS={host.WorkingSet64 / 1048576d:F1} MiB handles={host.HandleCount} encoders={MediaProcess.ActiveCount}");
            nextSample += 20;
        }

        var result = await WaitForJsTestResultAsync(TimeSpan.FromSeconds(seconds + 50),
            seconds >= 60 ? 1000 : 100, seconds >= 60 ? RecordMemory : null);
        TestContext.WriteLine(result);
        StringAssert.StartsWith("ok ", result);
        // The page has returned to plain radio, which has its own encoder except on Windows.
        await AssertVideoReleased(remainingProcesses: OperatingSystem.IsWindows() ? 0 : 1);
    }
}
