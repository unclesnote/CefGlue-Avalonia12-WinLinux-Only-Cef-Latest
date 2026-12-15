#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Xilium.CefGlue.Common;
using Xilium.CefGlue.Common.AudioTranscoding;

namespace CefGlue.Tests.AudioTranscoding
{
    /// <summary>
    /// End-to-end backend tests verifying real AAC HLS (.aac with ID3v2 and .ts MPEG-TS) transcoding
    /// through the Linux GStreamer backend and (when available) the FFmpeg backend.
    /// </summary>
    [TestFixture]
    public class AudioTranscodeBackendsLiveTests
    {
        private byte[]? _realAdtsAudio;

        [OneTimeSetUp]
        public void GenerateFixture()
        {
            if (OperatingSystem.IsLinux())
            {
                _realAdtsAudio = TryGenerateRealAdtsViaGStreamer();
            }
        }

        [Test]
        public async Task LinuxGStreamerBackend_TranscodesId3PrefixedAdtsHlsToOggOpus()
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.Ignore("Linux-only test.");
            }

            var backend = new LinuxGStreamerBackend();
            if (!backend.IsAvailable())
            {
                Assert.Ignore("System GStreamer AAC transcoding plugins are not installed.");
            }

            Assert.IsNotNull(_realAdtsAudio, "Failed to generate ADTS test fixture via GStreamer.");
            var segWithId3 = PrependId3v2Timestamp(_realAdtsAudio!);

            using var fixtureServer = new LocalFixtureHttpServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/radio.m3u8"] = ("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:100\n#EXTINF:2.0,\nseg100.aac\n#EXT-X-ENDLIST\n")),
                ["/seg100.aac"] = ("audio/aac", segWithId3)
            });

            using var output = new MemoryStream();
            var request = new AudioTranscodeRequest(
                new Uri($"{fixtureServer.BaseUrl}/radio.m3u8"),
                new Dictionary<string, string>());

            await backend.StreamAsync(request, output, CancellationToken.None);
            var outputBytes = output.ToArray();

            Assert.Greater(outputBytes.Length, 1024, "Transcoded audio stream should produce substantial output.");
            if (backend.OutputContentType == "audio/ogg")
            {
                Assert.AreEqual("OggS", Encoding.ASCII.GetString(outputBytes, 0, 4));
            }
        }

        [Test]
        public async Task LinuxGStreamerBackend_TranscodesMpegTsHlsToOggOpus()
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.Ignore("Linux-only test.");
            }

            var backend = new LinuxGStreamerBackend();
            if (!backend.IsAvailable())
            {
                Assert.Ignore("System GStreamer AAC transcoding plugins are not installed.");
            }

            Assert.IsNotNull(_realAdtsAudio);
            var tsSegment = HlsAudioStreamReaderTests.BuildSyntheticMpegTsWithAdtsAudio(
                pmtPid: 0x0100,
                audioPid: 0x0101,
                _realAdtsAudio!);

            using var fixtureServer = new LocalFixtureHttpServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/ts_radio.m3u8"] = ("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:1\n#EXTINF:2.0,\nseg1.ts\n#EXT-X-ENDLIST\n")),
                ["/seg1.ts"] = ("video/mp2t", tsSegment)
            });

            using var output = new MemoryStream();
            var request = new AudioTranscodeRequest(
                new Uri($"{fixtureServer.BaseUrl}/ts_radio.m3u8"),
                new Dictionary<string, string>());

            await backend.StreamAsync(request, output, CancellationToken.None);

            var bytes = output.ToArray();
            Assert.Greater(bytes.Length, 1024);
            if (backend.OutputContentType == "audio/ogg")
            {
                Assert.AreEqual("OggS", Encoding.ASCII.GetString(bytes, 0, 4));
            }
        }

        [Test]
        public async Task FfmpegBackend_WhenBinaryAvailable_TranscodesAdtsHlsToOggOpus()
        {
            var provider = ResolveAnyAvailableFfmpeg();
            var backend = new FfmpegAudioTranscodeBackend(provider);
            if (!backend.IsAvailable())
            {
                Assert.Ignore("No FFmpeg binary found in system PATH or repository root.");
            }

            if (_realAdtsAudio == null)
            {
                Assert.Ignore("ADTS test fixture unavailable.");
            }

            using var fixtureServer = new LocalFixtureHttpServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/radio.m3u8"] = ("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:1\n#EXTINF:2.0,\nseg1.aac\n#EXT-X-ENDLIST\n")),
                ["/seg1.aac"] = ("audio/aac", PrependId3v2Timestamp(_realAdtsAudio!))
            });

            using var output = new MemoryStream();
            var request = new AudioTranscodeRequest(
                new Uri($"{fixtureServer.BaseUrl}/radio.m3u8"),
                new Dictionary<string, string>());

            await backend.StreamAsync(request, output, CancellationToken.None);

            var bytes = output.ToArray();
            Assert.Greater(bytes.Length, 1024);
            Assert.AreEqual("OggS", Encoding.ASCII.GetString(bytes, 0, 4));
            AssertFlacStreamInfoMatches(bytes, expectedSampleRate: 44100, expectedChannels: 1);
        }

        [Test]
        public async Task LosslessOggFlac_PreservesNativeSampleRateAndChannelCount_WithoutResampling()
        {
            if (!OperatingSystem.IsLinux())
            {
                Assert.Ignore("Linux-only test.");
            }

            var gstBackend = new LinuxGStreamerBackend();
            if (!gstBackend.IsAvailable())
            {
                Assert.Ignore("System GStreamer plugins unavailable.");
            }

            // Generate 44.1 kHz MONO (1ch) ADTS AAC — if Opus were used, it would resample to 48 kHz!
            var mono44k = TryGenerateRealAdtsViaGStreamer(numBuffers: 60, sampleRate: 44100, channels: 1);
            Assert.IsNotNull(mono44k, "Failed to generate 44.1 kHz mono ADTS fixture.");

            using var fixtureServer = new LocalFixtureHttpServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/mono44k.m3u8"] = ("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:1\n#EXTINF:2.0,\nseg.aac\n#EXT-X-ENDLIST\n")),
                ["/seg.aac"] = ("audio/aac", PrependId3v2Timestamp(mono44k!))
            });

            var request = new AudioTranscodeRequest(
                new Uri($"{fixtureServer.BaseUrl}/mono44k.m3u8"),
                new Dictionary<string, string>());

            using var gstOut = new MemoryStream();
            await gstBackend.StreamAsync(request, gstOut, CancellationToken.None);
            var gstBytes = gstOut.ToArray();
            Assert.AreEqual("OggS", Encoding.ASCII.GetString(gstBytes, 0, 4));
            AssertFlacStreamInfoMatches(gstBytes, expectedSampleRate: 44100, expectedChannels: 1);

            var ffmpegBackend = new FfmpegAudioTranscodeBackend(ResolveAnyAvailableFfmpeg());
            if (ffmpegBackend.IsAvailable())
            {
                using var ffOut = new MemoryStream();
                await ffmpegBackend.StreamAsync(request, ffOut, CancellationToken.None);
                var ffBytes = ffOut.ToArray();
                Assert.AreEqual("OggS", Encoding.ASCII.GetString(ffBytes, 0, 4));
                AssertFlacStreamInfoMatches(ffBytes, expectedSampleRate: 44100, expectedChannels: 1);
            }
        }

        private static void AssertFlacStreamInfoMatches(byte[] oggFlacBytes, int expectedSampleRate, int expectedChannels)
        {
            // Locate the embedded "fLaC" native FLAC header inside the Ogg/FLAC identification packet.
            var marker = "fLaC"u8;
            var idx = oggFlacBytes.AsSpan().IndexOf(marker);
            Assert.GreaterOrEqual(idx, 0, "Expected Ogg/FLAC stream containing 'fLaC' STREAMINFO header.");

            // After "fLaC" (4 bytes) + metadata block header (4 bytes): STREAMINFO starts at idx + 8.
            // Bytes 10..12 inside STREAMINFO pack: 20-bit sample rate | 3-bit (channels - 1) | 5-bit (bps - 1) ...
            var si = idx + 8;
            Assert.GreaterOrEqual(oggFlacBytes.Length, si + 18, "Ogg/FLAC STREAMINFO block truncated.");
            var b10 = oggFlacBytes[si + 10];
            var b11 = oggFlacBytes[si + 11];
            var b12 = oggFlacBytes[si + 12];

            var sampleRate = (b10 << 12) | (b11 << 4) | (b12 >> 4);
            var channels = ((b12 >> 1) & 0x07) + 1;

            Assert.AreEqual(expectedSampleRate, sampleRate, "FLAC output sample rate must match original source without resampling.");
            Assert.AreEqual(expectedChannels, channels, "FLAC output channel count must match original source.");
        }

        private static IFfmpegExecutableProvider ResolveAnyAvailableFfmpeg()
        {
            // Check system PATH first, then check repo root binary if present for local development testing.
            var candidates = new List<IFfmpegExecutableProvider>
            {
                FfmpegBinarySource.FromSystemPath()
            };

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, exeName);
                if (File.Exists(candidate))
                {
                    candidates.Add(FfmpegBinarySource.FromFilePath(candidate));
                    break;
                }
            }

            return FfmpegBinarySource.Chain(candidates.ToArray());
        }

        internal static byte[]? TryGenerateRealAdtsViaGStreamer(int numBuffers = 90, int sampleRate = 44100, int channels = 1)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "gst-launch-1.0",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-q");
                psi.ArgumentList.Add("audiotestsrc");
                psi.ArgumentList.Add($"num-buffers={numBuffers}");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add($"audio/x-raw,rate={sampleRate},channels={channels}");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("audioconvert");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("avenc_aac");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("aacparse");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("audio/mpeg,stream-format=adts");
                psi.ArgumentList.Add("!");
                psi.ArgumentList.Add("fdsink");
                psi.ArgumentList.Add("fd=1");

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return null;
                }

                using var ms = new MemoryStream();
                proc.StandardOutput.BaseStream.CopyTo(ms);
                proc.WaitForExit(10000);
                return proc.ExitCode == 0 && ms.Length > 256 ? ms.ToArray() : null;
            }
            catch
            {
                return null;
            }
        }

        internal static byte[] PrependId3v2Timestamp(byte[] adtsBytes)
        {
            var body = Encoding.ASCII.GetBytes("PRIV\0\0\0\x20\0\0com.apple.streaming.timestamp");
            var result = new byte[10 + body.Length + adtsBytes.Length];
            result[0] = (byte)'I';
            result[1] = (byte)'D';
            result[2] = (byte)'3';
            result[3] = 4; // v2.4
            result[6] = (byte)((body.Length >> 21) & 0x7F);
            result[7] = (byte)((body.Length >> 14) & 0x7F);
            result[8] = (byte)((body.Length >> 7) & 0x7F);
            result[9] = (byte)(body.Length & 0x7F);
            Array.Copy(body, 0, result, 10, body.Length);
            Array.Copy(adtsBytes, 0, result, 10 + body.Length, adtsBytes.Length);
            return result;
        }
    }

    /// <summary>
    /// Live CEF 156 browser integration tests verifying synchronous JS hook injection,
    /// <c>hls.js</c> interception in both call orders (<c>loadSource</c>→<c>attachMedia</c> and
    /// <c>attachMedia</c>→<c>loadSource</c>), real Chromium <c>&lt;audio&gt;</c> decoding/playback,
    /// direct <c>&lt;audio&gt;</c> AAC fallback, and that <c>&lt;video&gt;</c> remains untouched (video disabled).
    /// </summary>
    public class AudioTranscodeBrowserTests : TestBase
    {
        private LocalFixtureHttpServer? _fixtureServer;
        private AudioTranscodeOptions _previousOptions = null!;
        private byte[]? _adtsSegment;

        [OneTimeSetUp]
        public void OneTimeInitFixture()
        {
            if (OperatingSystem.IsLinux())
            {
                _adtsSegment = AudioTranscodeBackendsLiveTests.TryGenerateRealAdtsViaGStreamer(120);
            }
        }

        [SetUp]
        protected override async Task Setup()
        {
            _previousOptions = CefRuntimeLoader.AudioTranscode;
            CefRuntimeLoader.AudioTranscode = new AudioTranscodeOptions
            {
                Enabled = true,
                Preference = AudioBackendPreference.OsCodecThenFfmpeg
            };

            await base.Setup();
        }

        [TearDown]
        protected void TearDownAudioTranscode()
        {
            _fixtureServer?.Dispose();
            _fixtureServer = null;
            CefRuntimeLoader.AudioTranscode = _previousOptions;
            AudioTranscodeService.Shutdown();
        }

        private LocalFixtureHttpServer StartAudioFixturePage()
        {
            var adts = _adtsSegment ?? throw new IgnoreException("No ADTS audio fixture available on this OS.");
            var seg0 = AudioTranscodeBackendsLiveTests.PrependId3v2Timestamp(adts);

            var html = """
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

            return new LocalFixtureHttpServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/page.html"] = ("text/html; charset=utf-8", Encoding.UTF8.GetBytes(html)),
                ["/live.m3u8"] = ("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:3\n#EXT-X-MEDIA-SEQUENCE:1\n#EXTINF:2.5,\nseg0.aac\n#EXTINF:2.5,\nseg1.aac\n#EXT-X-ENDLIST\n")),
                ["/seg0.aac"] = ("audio/aac", seg0),
                ["/seg1.aac"] = ("audio/aac", seg0),
                ["/direct.aac"] = ("audio/aac", seg0)
            });
        }

        private Task LoadHttpUrlAsync(string url)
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

        private async Task<string> WaitForJsTestResultAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var res = await EvaluateJavascript<string>("return window.__testResult || '';");
                if (!string.IsNullOrEmpty(res))
                {
                    return res;
                }
                await Task.Delay(100);
            }

            return await EvaluateJavascript<string>("return window.__testDebug || 'timeout';");
        }

        [Test]
        public async Task HlsAudio_LoadSourceThenAttachMedia_DecodesAndPlaysInChromium_AndCleansUpOnDestroy()
        {
            if (!OperatingSystem.IsLinux() || !new LinuxGStreamerBackend().IsAvailable())
            {
                Assert.Ignore("Requires Linux GStreamer backend.");
            }

            _fixtureServer = StartAudioFixturePage();
            await LoadHttpUrlAsync($"{_fixtureServer.BaseUrl}/page.html");

            var hookInstalled = await EvaluateJavascript<bool>("return !!window.__cefAudioTranscodeHookInstalled;");
            Assert.IsTrue(hookInstalled, "Audio transcode JS hook must be installed synchronously on context creation.");

            await EvaluateJavascript<bool>("""
                window.__testResult = '';
                const audio = document.getElementById('audio');
                const hls = new window.Hls();
                let manifestLevelsIsArray = false;
                let playedOk = false;

                hls.on(window.Hls.Events.MANIFEST_PARSED, (_ev, data) => {
                  manifestLevelsIsArray = Array.isArray(data && data.levels);
                  audio.play().then(() => { playedOk = true; }).catch(() => {});
                });

                // Exact k-iradio.dhal.kr call order: loadSource BEFORE attachMedia
                hls.loadSource('/live.m3u8');
                hls.attachMedia(audio);

                const deadline = Date.now() + 10000;
                const poll = setInterval(() => {
                  const bufferedEnd = audio.buffered && audio.buffered.length > 0 ? audio.buffered.end(0) : 0;
                  window.__testDebug = JSON.stringify({
                    manifestLevelsIsArray, playedOk, readyState: audio.readyState,
                    bufferedEnd, paused: audio.paused,
                    currentTime: audio.currentTime, src: audio.src, errorCode: audio.error ? audio.error.code : 0
                  });
                  if (audio.readyState >= 3 && bufferedEnd > 0 && (!audio.error)) {
                    clearInterval(poll);
                    const srcBeforeDestroy = audio.src;
                    hls.destroy();
                    const srcAfterDestroy = audio.getAttribute('src') || '';
                    window.__testResult = JSON.stringify({
                      ok: true,
                      manifestLevelsIsArray,
                      playedOk,
                      readyState: audio.readyState,
                      bufferedEnd,
                      currentTime: audio.currentTime,
                      srcBeforeDestroy,
                      srcAfterDestroy,
                      origLoadCalled: hls.origLoadCalled,
                      origAttachCalled: hls.origAttachCalled,
                      errorCode: audio.error ? audio.error.code : 0
                    });
                  } else if (Date.now() > deadline) {
                    clearInterval(poll);
                    window.__testResult = JSON.stringify({
                      ok: false,
                      manifestLevelsIsArray,
                      playedOk,
                      readyState: audio.readyState,
                      bufferedEnd,
                      paused: audio.paused,
                      currentTime: audio.currentTime,
                      src: audio.src,
                      errorCode: audio.error ? audio.error.code : 0
                    });
                  }
                }, 100);
                return true;
                """);

            var result = await WaitForJsTestResultAsync(TimeSpan.FromSeconds(12));
            Assert.IsNotNull(result);
            StringAssert.Contains("\"ok\":true", result, $"Audio playback did not progress: {result}");
            StringAssert.Contains("\"manifestLevelsIsArray\":true", result);
            StringAssert.Contains("/__cefglue_audio_stream?token=", result);
            StringAssert.Contains("\"srcAfterDestroy\":\"\"", result);
            StringAssert.Contains("\"origLoadCalled\":false", result);
            StringAssert.Contains("\"origAttachCalled\":false", result);
            StringAssert.Contains("\"errorCode\":0", result);
        }

        [Test]
        public async Task HlsAudio_AttachMediaThenLoadSource_DecodesAndPlaysInChromium()
        {
            if (!OperatingSystem.IsLinux() || !new LinuxGStreamerBackend().IsAvailable())
            {
                Assert.Ignore("Requires Linux GStreamer backend.");
            }

            _fixtureServer = StartAudioFixturePage();
            await LoadHttpUrlAsync($"{_fixtureServer.BaseUrl}/page.html");

            await EvaluateJavascript<bool>("""
                window.__testResult = '';
                const audio = document.getElementById('audio');
                const hls = new window.Hls();
                let manifestFired = false;

                hls.on(window.Hls.Events.MANIFEST_PARSED, () => {
                  manifestFired = true;
                  audio.play().catch(() => {});
                });

                // Reverse call order: attachMedia BEFORE loadSource
                hls.attachMedia(audio);
                hls.loadSource('/live.m3u8');

                const deadline = Date.now() + 10000;
                const poll = setInterval(() => {
                  const bufferedEnd = audio.buffered && audio.buffered.length > 0 ? audio.buffered.end(0) : 0;
                  window.__testDebug = JSON.stringify({ manifestFired, readyState: audio.readyState, bufferedEnd, currentTime: audio.currentTime, src: audio.src });
                  if (audio.readyState >= 3 && bufferedEnd > 0 && (!audio.error)) {
                    clearInterval(poll);
                    hls.destroy();
                    window.__testResult = JSON.stringify({ ok: true, manifestFired, readyState: audio.readyState, bufferedEnd });
                  } else if (Date.now() > deadline) {
                    clearInterval(poll);
                    window.__testResult = JSON.stringify({ ok: false, manifestFired, readyState: audio.readyState, bufferedEnd, src: audio.src });
                  }
                }, 100);
                return true;
                """);

            var result = await WaitForJsTestResultAsync(TimeSpan.FromSeconds(12));
            StringAssert.Contains("\"ok\":true", result, $"Reverse-order HLS audio playback failed: {result}");
            StringAssert.Contains("\"manifestFired\":true", result);
        }

        [Test]
        public async Task HlsVideoElement_IsNotIntercepted_BecauseVideoTranscodingIsDisabled()
        {
            if (!OperatingSystem.IsLinux() || !new LinuxGStreamerBackend().IsAvailable())
            {
                Assert.Ignore("Requires Linux GStreamer backend.");
            }

            _fixtureServer = StartAudioFixturePage();
            await LoadHttpUrlAsync($"{_fixtureServer.BaseUrl}/page.html");

            var result = await EvaluateJavascript<string>("""
                const video = document.getElementById('video');
                const hls = new window.Hls();
                hls.loadSource('/live.m3u8');
                hls.attachMedia(video);
                return JSON.stringify({
                  origLoadCalled: hls.origLoadCalled,
                  origAttachCalled: hls.origAttachCalled,
                  videoSrc: video.getAttribute('src') || ''
                });
                """);

            StringAssert.Contains("\"origLoadCalled\":true", result);
            StringAssert.Contains("\"origAttachCalled\":true", result);
            StringAssert.Contains("\"videoSrc\":\"\"", result);
        }

        [Test]
        public async Task DirectAudioElement_UnsupportedAac_FallsBackToLocalProxyAndPlays()
        {
            if (!OperatingSystem.IsLinux() || !new LinuxGStreamerBackend().IsAvailable())
            {
                Assert.Ignore("Requires Linux GStreamer backend.");
            }

            _fixtureServer = StartAudioFixturePage();
            await LoadHttpUrlAsync($"{_fixtureServer.BaseUrl}/page.html");

            await EvaluateJavascript<bool>("""
                window.__testResult = '';
                const audio = document.getElementById('audio');
                audio.src = '/direct.aac';
                audio.play().catch(() => {});

                const deadline = Date.now() + 10000;
                const poll = setInterval(() => {
                  const bufferedEnd = audio.buffered && audio.buffered.length > 0 ? audio.buffered.end(0) : 0;
                  window.__testDebug = JSON.stringify({
                    src: audio.src, readyState: audio.readyState, bufferedEnd, currentTime: audio.currentTime,
                    errorCode: audio.error ? audio.error.code : 0
                  });
                  if (audio.readyState >= 3 && bufferedEnd > 0 && (!audio.error)) {
                    clearInterval(poll);
                    const finalSrc = audio.src;
                    audio.pause();
                    audio.removeAttribute('src');
                    audio.load();
                    window.__testResult = JSON.stringify({ ok: true, finalSrc, readyState: audio.readyState, bufferedEnd, currentTime: audio.currentTime });
                  } else if (Date.now() > deadline) {
                    clearInterval(poll);
                    window.__testResult = JSON.stringify({
                      ok: false,
                      src: audio.src,
                      readyState: audio.readyState,
                      bufferedEnd,
                      errorCode: audio.error ? audio.error.code : 0
                    });
                  }
                }, 100);
                return true;
                """);

            var result = await WaitForJsTestResultAsync(TimeSpan.FromSeconds(12));
            StringAssert.Contains("\"ok\":true", result, $"Direct <audio> AAC fallback failed: {result}");
            StringAssert.Contains("/__cefglue_audio_stream?token=", result);
        }

        [Test]
        public async Task LazyInitialization_DefersResolverUntilFirstAudioStreamRequest()
        {
            if (!OperatingSystem.IsLinux() || !new LinuxGStreamerBackend().IsAvailable())
            {
                Assert.Ignore("Requires Linux GStreamer backend.");
            }

            // Browser has already been created in [SetUp] with AudioTranscode.Enabled = true,
            // yet NO resolver/codec probe or port should have been initialized.
            Assert.IsFalse(AudioTranscodeService.IsResolverInitialized,
                "Resolver must remain uninitialized when creating a browser without playing audio.");

            _fixtureServer = StartAudioFixturePage();
            await LoadHttpUrlAsync($"{_fixtureServer.BaseUrl}/page.html");

            // Still uninitialized after loading a normal page with no audio playback.
            Assert.IsFalse(AudioTranscodeService.IsResolverInitialized,
                "Resolver must remain uninitialized after loading a page before any audio request.");

            await EvaluateJavascript<bool>("""
                window.__testResult = '';
                const audio = document.getElementById('audio');
                const hls = new window.Hls();
                hls.on(window.Hls.Events.MANIFEST_PARSED, () => { audio.play().catch(() => {}); });
                hls.loadSource('/live.m3u8');
                hls.attachMedia(audio);
                const deadline = Date.now() + 10000;
                const poll = setInterval(() => {
                  const bufferedEnd = audio.buffered && audio.buffered.length > 0 ? audio.buffered.end(0) : 0;
                  if (audio.readyState >= 3 && bufferedEnd > 0 && !audio.error) {
                    clearInterval(poll);
                    hls.destroy();
                    window.__testResult = 'ok';
                  } else if (Date.now() > deadline) {
                    clearInterval(poll);
                    window.__testResult = 'timeout';
                  }
                }, 100);
                return true;
                """);

            var result = await WaitForJsTestResultAsync(TimeSpan.FromSeconds(12));
            Assert.AreEqual("ok", result);
            Assert.IsTrue(AudioTranscodeService.IsResolverInitialized,
                "Resolver must be lazily initialized once the first audio transcode request arrives.");
        }

        [Test]
        public async Task DataUriPage_UsesVirtualHostFallbackAndPlaysLosslessAudioInChromium()
        {
            if (!OperatingSystem.IsLinux() || !new LinuxGStreamerBackend().IsAvailable())
            {
                Assert.Ignore("Requires Linux GStreamer backend.");
            }

            _fixtureServer = StartAudioFixturePage();
            var m3u8Url = $"{_fixtureServer.BaseUrl}/live.m3u8";

            var dataHtml = $$"""
<!doctype html>
<html>
<head>
<meta charset="utf-8" />
<script>
window.Hls = function() { this._l = {}; };
window.Hls.Events = { MANIFEST_PARSED: 'hlsManifestParsed', ERROR: 'hlsError' };
window.Hls.prototype.on = function(e, f) { (this._l[e] = this._l[e] || []).push(f); };
window.Hls.prototype.trigger = function(e, d) { (this._l[e] || []).forEach(fn => fn(e, d)); };
window.Hls.prototype.loadSource = function() {};
window.Hls.prototype.attachMedia = function() {};
window.Hls.prototype.detachMedia = function() {};
window.Hls.prototype.destroy = function() {};
</script>
</head>
<body>
  <audio id="audio" muted></audio>
</body>
</html>
""";
            await Browser.LoadContent(dataHtml);

            await EvaluateJavascript<bool>($$"""
                window.__testResult = '';
                const audio = document.getElementById('audio');
                const hls = new window.Hls();
                hls.on(window.Hls.Events.MANIFEST_PARSED, () => { audio.play().catch(() => {}); });
                hls.loadSource('{{m3u8Url}}');
                hls.attachMedia(audio);

                const deadline = Date.now() + 10000;
                const poll = setInterval(() => {
                  const bufferedEnd = audio.buffered && audio.buffered.length > 0 ? audio.buffered.end(0) : 0;
                  window.__testDebug = JSON.stringify({
                    origin: window.location.origin, src: audio.src,
                    readyState: audio.readyState, bufferedEnd, errorCode: audio.error ? audio.error.code : 0
                  });
                  if (audio.readyState >= 3 && bufferedEnd > 0 && !audio.error) {
                    clearInterval(poll);
                    const finalSrc = audio.src;
                    hls.destroy();
                    window.__testResult = JSON.stringify({
                      ok: true,
                      origin: window.location.origin,
                      finalSrc,
                      readyState: audio.readyState,
                      bufferedEnd
                    });
                  } else if (Date.now() > deadline) {
                    clearInterval(poll);
                    window.__testResult = JSON.stringify({
                      ok: false,
                      origin: window.location.origin,
                      src: audio.src,
                      readyState: audio.readyState,
                      bufferedEnd,
                      errorCode: audio.error ? audio.error.code : 0
                    });
                  }
                }, 100);
                return true;
                """);

            var result = await WaitForJsTestResultAsync(TimeSpan.FromSeconds(12));
            StringAssert.Contains("\"ok\":true", result, $"data: URI virtual-host playback failed: {result}");
            StringAssert.Contains("https://cefglue-audio.localhost/__cefglue_audio_stream?token=", result);
        }

        [Test]
        [Explicit("Connects to live https://k-iradio.dhal.kr/ and plays KBS 1Radio.")]
        public async Task LiveKbs1Radio_OnKIradio_DecodesAndPlaysInChromium()
        {
            if (!OperatingSystem.IsLinux() || !new LinuxGStreamerBackend().IsAvailable())
            {
                Assert.Ignore("Requires Linux GStreamer backend.");
            }

            var consoleLogs = new List<string>();
            Browser.ConsoleMessage += (_, e) => consoleLogs.Add($"[{e.Level}] {e.Message}");

            await LoadHttpUrlAsync("https://k-iradio.dhal.kr/");

            // Wait for channel list to load, mute via site UI (so applyVolume() preserves muted for headless autoplay),
            // and click KBS 1라디오.
            await EvaluateJavascript<bool>("""
                window.__testResult = '';
                const deadline = Date.now() + 20000;
                let clicked = false;

                const poll = setInterval(() => {
                  const audioEl = document.getElementById('audio');
                  if (!clicked) {
                    const buttons = Array.from(document.querySelectorAll('button'));
                    const kbsBtn = buttons.find(b => b.textContent && b.textContent.includes('KBS 1라디오'));
                    if (kbsBtn) {
                      const muteBtn = document.getElementById('muteBtn');
                      if (muteBtn && muteBtn.getAttribute('aria-pressed') !== 'true') {
                        muteBtn.click();
                      }
                      if (audioEl) {
                        // Override preload="none" so headless test (without a physical mouse gesture)
                        // immediately fetches and decodes the proxied Ogg/Opus stream.
                        audioEl.preload = 'auto';
                      }
                      kbsBtn.click();
                      clicked = true;
                    }
                  }
                  const bufferedEnd = audioEl && audioEl.buffered && audioEl.buffered.length > 0 ? audioEl.buffered.end(0) : 0;
                  const src = audioEl ? (audioEl.src || '') : '';
                  const readyState = audioEl ? audioEl.readyState : 0;
                  const networkState = audioEl ? audioEl.networkState : 0;
                  const paused = audioEl ? audioEl.paused : true;
                  const muted = audioEl ? audioEl.muted : false;
                  const errorCode = audioEl && audioEl.error ? audioEl.error.code : 0;
                  const statusEl = document.getElementById('nowStatus');
                  const statusText = statusEl ? statusEl.textContent : '';
                  window.__testDebug = JSON.stringify({ clicked, src, readyState, networkState, bufferedEnd, paused, muted, errorCode, statusText });

                  if (clicked && src.indexOf('/__cefglue_audio_stream?token=') >= 0 && readyState >= 3 && bufferedEnd > 0 && errorCode === 0) {
                    clearInterval(poll);
                    audioEl.pause();
                    audioEl.removeAttribute('src');
                    audioEl.load();
                    window.__testResult = JSON.stringify({ ok: true, src, readyState, bufferedEnd, paused, statusText, errorCode });
                  } else if (Date.now() > deadline) {
                    clearInterval(poll);
                    window.__testResult = JSON.stringify({ ok: false, clicked, src, readyState, networkState, bufferedEnd, paused, muted, statusText, errorCode });
                  }
                }, 200);
                return true;
                """);

            var result = await WaitForJsTestResultAsync(TimeSpan.FromSeconds(15));
            var proxyStats = AudioTranscodeService.GetDebugStats();
            TestContext.WriteLine($"Proxy stats: {proxyStats}\nResult: {result}\nConsole logs:\n{string.Join("\n", consoleLogs)}");
            StringAssert.Contains("\"ok\":true", result, $"Live KBS 1Radio playback failed: {result}\nProxy: {proxyStats}\nConsole:\n{string.Join("\n", consoleLogs)}");
            StringAssert.Contains("https://k-iradio.dhal.kr/__cefglue_audio_stream?token=", result);
        }
    }
}
