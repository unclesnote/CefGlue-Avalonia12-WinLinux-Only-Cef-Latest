#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Xilium.CefGlue.Common;
using Xilium.CefGlue.Common.AudioTranscoding;

namespace CefGlue.Tests.AudioTranscoding
{
    [TestFixture]
    public class AudioTranscodeBackendResolverTests
    {
        private static readonly AudioTranscodeRequest AudioReq = new(
            new Uri("https://example.com/live.m3u8"),
            new Dictionary<string, string>());

        private static readonly AudioTranscodeRequest VideoReq = new(
            new Uri("https://example.com/video.m3u8"),
            new Dictionary<string, string>(),
            MediaKind: MediaTranscodeKind.Video);

        [Test]
        public void OsCodecThenFfmpeg_OnWindows_PrefersWindowsMfThenFfmpeg()
        {
            var win = new FakeBackend("windows-mf", AudioBackendPlatform.Windows, available: true);
            var linux = new FakeBackend("linux-gstreamer", AudioBackendPlatform.Linux, available: true);
            var ffmpeg = new FakeBackend("ffmpeg", AudioBackendPlatform.Any, available: true);

            var resolver = new AudioTranscodeBackendResolver(
                new IAudioTranscodeBackend[] { win, linux, ffmpeg },
                AudioBackendPreference.OsCodecThenFfmpeg,
                AudioBackendPlatform.Windows);

            var candidates = resolver.ResolveCandidates(AudioReq);
            Assert.AreEqual(2, candidates.Count);
            Assert.AreEqual("windows-mf", candidates[0].Id);
            Assert.AreEqual("ffmpeg", candidates[1].Id);
            Assert.AreSame(win, resolver.Resolve(AudioReq));
        }

        [Test]
        public void OsCodecThenFfmpeg_OnLinux_PrefersLinuxGStreamerThenFfmpeg()
        {
            var win = new FakeBackend("windows-mf", AudioBackendPlatform.Windows, available: true);
            var linux = new FakeBackend("linux-gstreamer", AudioBackendPlatform.Linux, available: true);
            var ffmpeg = new FakeBackend("ffmpeg", AudioBackendPlatform.Any, available: true);

            var resolver = new AudioTranscodeBackendResolver(
                new IAudioTranscodeBackend[] { win, linux, ffmpeg },
                AudioBackendPreference.OsCodecThenFfmpeg,
                AudioBackendPlatform.Linux);

            var candidates = resolver.ResolveCandidates(AudioReq);
            Assert.AreEqual(2, candidates.Count);
            Assert.AreEqual("linux-gstreamer", candidates[0].Id);
            Assert.AreEqual("ffmpeg", candidates[1].Id);
        }

        [Test]
        public void OsCodecOnly_ExcludesFfmpegEvenWhenOsCodecUnavailable()
        {
            var linux = new FakeBackend("linux-gstreamer", AudioBackendPlatform.Linux, available: false);
            var ffmpeg = new FakeBackend("ffmpeg", AudioBackendPlatform.Any, available: true);

            var resolver = new AudioTranscodeBackendResolver(
                new IAudioTranscodeBackend[] { linux, ffmpeg },
                AudioBackendPreference.OsCodecOnly,
                AudioBackendPlatform.Linux);

            Assert.IsEmpty(resolver.ResolveCandidates(AudioReq));
            Assert.IsNull(resolver.Resolve(AudioReq));
        }

        [Test]
        public void FfmpegThenOsCodec_PrefersFfmpegThenOsCodec()
        {
            var linux = new FakeBackend("linux-gstreamer", AudioBackendPlatform.Linux, available: true);
            var ffmpeg = new FakeBackend("ffmpeg", AudioBackendPlatform.Any, available: true);

            var resolver = new AudioTranscodeBackendResolver(
                new IAudioTranscodeBackend[] { linux, ffmpeg },
                AudioBackendPreference.FfmpegThenOsCodec,
                AudioBackendPlatform.Linux);

            var candidates = resolver.ResolveCandidates(AudioReq);
            Assert.AreEqual(2, candidates.Count);
            Assert.AreEqual("ffmpeg", candidates[0].Id);
            Assert.AreEqual("linux-gstreamer", candidates[1].Id);
        }

        [Test]
        public void FfmpegOnly_ExcludesOsCodec()
        {
            var linux = new FakeBackend("linux-gstreamer", AudioBackendPlatform.Linux, available: true);
            var ffmpeg = new FakeBackend("ffmpeg", AudioBackendPlatform.Any, available: false);

            var resolver = new AudioTranscodeBackendResolver(
                new IAudioTranscodeBackend[] { linux, ffmpeg },
                AudioBackendPreference.FfmpegOnly,
                AudioBackendPlatform.Linux);

            Assert.IsEmpty(resolver.ResolveCandidates(AudioReq));
        }

        [Test]
        public void VideoMediaKind_IsDisabledAndReturnsNoCandidates()
        {
            var linux = new FakeBackend("linux-gstreamer", AudioBackendPlatform.Linux, available: true);
            var ffmpeg = new FakeBackend("ffmpeg", AudioBackendPlatform.Any, available: true);

            var resolver = new AudioTranscodeBackendResolver(
                new IAudioTranscodeBackend[] { linux, ffmpeg },
                AudioBackendPreference.OsCodecThenFfmpeg,
                AudioBackendPlatform.Linux);

            Assert.IsEmpty(resolver.ResolveCandidates(VideoReq));
            Assert.IsNull(resolver.Resolve(VideoReq));
        }

        [Test]
        public void ThrowingIsAvailableProbe_IsSkippedGracefully()
        {
            var broken = new FakeBackend("broken-os", AudioBackendPlatform.Linux, available: true, throwOnProbe: true);
            var ffmpeg = new FakeBackend("ffmpeg", AudioBackendPlatform.Any, available: true);

            var resolver = new AudioTranscodeBackendResolver(
                new IAudioTranscodeBackend[] { broken, ffmpeg },
                AudioBackendPreference.OsCodecThenFfmpeg,
                AudioBackendPlatform.Linux);

            Assert.AreSame(ffmpeg, resolver.Resolve(AudioReq));
        }

        [Test]
        public void BuiltInBackends_RejectVideoRequests()
        {
            var linux = new LinuxGStreamerBackend();
            var win = new WindowsMediaFoundationBackend();
            var ffmpeg = new FfmpegAudioTranscodeBackend();

            Assert.IsFalse(linux.CanHandle(VideoReq));
            Assert.IsFalse(win.CanHandle(VideoReq));
            Assert.IsFalse(ffmpeg.CanHandle(VideoReq));

            Assert.IsTrue(linux.CanHandle(AudioReq));
            Assert.IsTrue(win.CanHandle(AudioReq));
            Assert.IsTrue(ffmpeg.CanHandle(AudioReq));
        }

        [Test]
        public void WindowsMediaFoundation_BuildsValidStreamingWavHeader()
        {
            var header = WindowsMediaFoundationBackend.BuildStreamingWavHeader(44100, 1, 16);

            Assert.AreEqual(44, header.Length);
            Assert.AreEqual("RIFF", Encoding.ASCII.GetString(header, 0, 4));
            Assert.AreEqual(0xFFFFFFFFu, BitConverter.ToUInt32(header, 4));
            Assert.AreEqual("WAVE", Encoding.ASCII.GetString(header, 8, 4));
            Assert.AreEqual("fmt ", Encoding.ASCII.GetString(header, 12, 4));
            Assert.AreEqual(16u, BitConverter.ToUInt32(header, 16));
            Assert.AreEqual((ushort)1, BitConverter.ToUInt16(header, 20)); // PCM
            Assert.AreEqual((ushort)1, BitConverter.ToUInt16(header, 22)); // Mono preserved
            Assert.AreEqual(44100u, BitConverter.ToUInt32(header, 24));
            Assert.AreEqual(88200u, BitConverter.ToUInt32(header, 28));
            Assert.AreEqual((ushort)2, BitConverter.ToUInt16(header, 32));
            Assert.AreEqual((ushort)16, BitConverter.ToUInt16(header, 34));
            Assert.AreEqual("data", Encoding.ASCII.GetString(header, 36, 4));
            Assert.AreEqual(0xFFFFFFFFu, BitConverter.ToUInt32(header, 40));
        }

        [Test]
        public void FfmpegBackend_SanitizesHeadersAndFiltersDisallowedHeaders()
        {
            var headers = new Dictionary<string, string>
            {
                ["Referer"] = "https://k-iradio.dhal.kr/\r\nX-Injected: evil",
                ["User-Agent"] = "TestAgent/1.0\nEvilLine",
                ["Authorization"] = "Bearer secret-should-not-forward"
            };

            var formatted = FfmpegAudioTranscodeBackend.BuildSanitizedHeaders(headers);

            StringAssert.Contains("Referer: https://k-iradio.dhal.kr/X-Injected: evil\r\n", formatted);
            StringAssert.Contains("User-Agent: TestAgent/1.0EvilLine\r\n", formatted);
            StringAssert.DoesNotContain("Authorization", formatted);
        }

        private sealed class FakeBackend(
            string id,
            AudioBackendPlatform platform,
            bool available,
            bool canHandle = true,
            bool throwOnProbe = false) : IAudioTranscodeBackend
        {
            public string Id => id;
            public AudioBackendPlatform Platform => platform;
            public string OutputContentType => "audio/ogg";

            public bool IsAvailable()
            {
                if (throwOnProbe)
                {
                    throw new InvalidOperationException("Simulated probe error");
                }
                return available;
            }

            public bool CanHandle(AudioTranscodeRequest request) => canHandle && request.MediaKind == MediaTranscodeKind.Audio;
            public Task StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }

    [TestFixture]
    public class FfmpegBinarySourceTests
    {
        private string _tempDir = null!;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "CefGlue.Tests.FfmpegSource." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
        }

        [Test]
        public void FromFilePath_ReturnsFullPathWhenFileExists_AndNullWhenMissing()
        {
            var existing = Path.Combine(_tempDir, "fake-ffmpeg");
            File.WriteAllText(existing, "stub");

            Assert.AreEqual(Path.GetFullPath(existing), FfmpegBinarySource.FromFilePath(existing).ResolveExecutablePath());
            Assert.IsNull(FfmpegBinarySource.FromFilePath(Path.Combine(_tempDir, "does-not-exist")).ResolveExecutablePath());
        }

        [Test]
        public void FromStream_ExtractsOnce_CachesResult_AndSetsExecutablePermissionOnLinux()
        {
            var payload = Encoding.UTF8.GetBytes("#!/bin/sh\necho ok\n");
            var extractDir = Path.Combine(_tempDir, "extracted");
            var factoryCalls = 0;

            var provider = FfmpegBinarySource.FromStream(
                () =>
                {
                    factoryCalls++;
                    return new MemoryStream(payload);
                },
                cacheKey: "unit-test-ffmpeg-v1",
                extractionDirectory: extractDir);

            var firstPath = provider.ResolveExecutablePath();
            var secondPath = provider.ResolveExecutablePath();

            Assert.IsNotNull(firstPath);
            Assert.AreEqual(firstPath, secondPath);
            Assert.AreEqual(1, factoryCalls);
            CollectionAssert.AreEqual(payload, File.ReadAllBytes(firstPath!));

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(firstPath!);
                Assert.IsTrue((mode & UnixFileMode.UserExecute) != 0);
            }
        }

        [Test]
        public void FromStream_SanitizesDangerousCacheKey()
        {
            var provider = FfmpegBinarySource.FromStream(
                () => new MemoryStream(Encoding.UTF8.GetBytes("test-binary")),
                cacheKey: "../../../../etc/evil-key");

            var path = provider.ResolveExecutablePath();
            Assert.IsNotNull(path);
            var expectedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CefGlue", "ffmpeg"));
            StringAssert.StartsWith(expectedRoot, Path.GetFullPath(path!));

            var dir = Path.GetDirectoryName(path!);
            if (dir != null && Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }

        [Test]
        public void FromEmbeddedResource_ReturnsNullWhenResourceMissing()
        {
            var provider = FfmpegBinarySource.FromEmbeddedResource(
                typeof(FfmpegBinarySourceTests).Assembly,
                "NonExistent.Resource.Name");

            Assert.IsNull(provider.ResolveExecutablePath());
        }

        [Test]
        public void Chain_ReturnsFirstExistingProvider()
        {
            var existing = Path.Combine(_tempDir, "chained-ffmpeg");
            File.WriteAllText(existing, "stub");

            var chain = FfmpegBinarySource.Chain(
                FfmpegBinarySource.FromFilePath(Path.Combine(_tempDir, "missing-1")),
                FfmpegBinarySource.FromFilePath(existing),
                FfmpegBinarySource.FromFilePath(Path.Combine(_tempDir, "missing-2")));

            Assert.AreEqual(Path.GetFullPath(existing), chain.ResolveExecutablePath());
        }
    }

    [TestFixture]
    public class HlsAudioStreamReaderTests
    {
        [Test]
        public void GetId3v2PrefixLength_StripsSingleTagAndFooter()
        {
            var singleTag = new byte[10 + 63 + 4];
            singleTag[0] = (byte)'I';
            singleTag[1] = (byte)'D';
            singleTag[2] = (byte)'3';
            singleTag[3] = 4;
            singleTag[9] = 63;
            singleTag[73] = 0xFF;
            singleTag[74] = 0xF1;

            Assert.AreEqual(73, HlsAudioStreamReader.GetId3v2PrefixLength(singleTag));
            var stripped = HlsAudioStreamReader.ExtractSegmentAudioBytes(singleTag);
            Assert.AreEqual(4, stripped.Length);
            Assert.AreEqual(0xFF, stripped[0]);
            Assert.AreEqual(0xF1, stripped[1]);

            var withFooter = new byte[10 + 5 + 10 + 2];
            withFooter[0] = (byte)'I';
            withFooter[1] = (byte)'D';
            withFooter[2] = (byte)'3';
            withFooter[5] = 0x10;
            withFooter[9] = 5;
            Assert.AreEqual(25, HlsAudioStreamReader.GetId3v2PrefixLength(withFooter));

            Assert.AreEqual(0, HlsAudioStreamReader.GetId3v2PrefixLength(new byte[] { 0xFF, 0xF1, 0x4C, 0x80 }));
        }

        [Test]
        public void ExtractAudioFromMpegTs_ExtractsAdtsPayloadFromPatPmtAndMultiPacketPes()
        {
            var expectedAdts = new byte[240];
            expectedAdts[0] = 0xFF;
            expectedAdts[1] = 0xF1;
            for (var i = 2; i < expectedAdts.Length; i++)
            {
                expectedAdts[i] = (byte)(i & 0xFF);
            }

            var tsBytes = BuildSyntheticMpegTsWithAdtsAudio(pmtPid: 0x0100, audioPid: 0x0101, expectedAdts);

            Assert.IsTrue(HlsAudioStreamReader.IsMpegTs(tsBytes));
            CollectionAssert.AreEqual(expectedAdts, HlsAudioStreamReader.ExtractSegmentAudioBytes(tsBytes));
        }

        [Test]
        public void ParseMasterPlaylistBestAudioVariant_PrefersExplicitAudioMediaThenAudioOnlyThenLowestBandwidth()
        {
            var baseUri = new Uri("https://cdn.example.com/live/master.m3u8");

            var withExtMediaAudio = """
                #EXTM3U
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aac",NAME="Korean",URI="audio_only.m3u8"
                #EXT-X-STREAM-INF:BANDWIDTH=1500000,RESOLUTION=1280x720,AUDIO="aac"
                video_720p.m3u8
                """;
            Assert.AreEqual(
                new Uri("https://cdn.example.com/live/audio_only.m3u8"),
                HlsAudioStreamReader.ParseMasterPlaylistBestAudioVariant(withExtMediaAudio, baseUri));

            var withAudioOnlyVariant = """
                #EXTM3U
                #EXT-X-STREAM-INF:BANDWIDTH=1200000,RESOLUTION=1280x720
                video_720p.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=192000,CODECS="mp4a.40.2"
                radio_192k.m3u8
                """;
            Assert.AreEqual(
                new Uri("https://cdn.example.com/live/radio_192k.m3u8"),
                HlsAudioStreamReader.ParseMasterPlaylistBestAudioVariant(withAudioOnlyVariant, baseUri));

            var withVideoOnlyVariants = """
                #EXTM3U
                #EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720
                high.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=400000,RESOLUTION=426x240
                low.m3u8
                """;
            Assert.AreEqual(
                new Uri("https://cdn.example.com/live/low.m3u8"),
                HlsAudioStreamReader.ParseMasterPlaylistBestAudioVariant(withVideoOnlyVariants, baseUri));
        }

        [Test]
        public void ParseMediaPlaylist_ParsesSequenceTargetDurationEndListAndRelativeUris()
        {
            var baseUri = new Uri("https://1radio.gscdn.kbs.co.kr/1radio_192_4.m3u8?Policy=abc");
            var manifest = """
                #EXTM3U
                #EXT-X-VERSION:3
                #EXT-X-TARGETDURATION:4
                #EXT-X-MEDIA-SEQUENCE:59054227
                #EXTINF:4.011,
                1radio_192_4_59054227.aac?m=1
                #EXTINF:3.989,
                1radio_192_4_59054228.aac?m=1
                #EXT-X-ENDLIST
                """;

            var parsed = HlsAudioStreamReader.ParseMediaPlaylist(manifest, baseUri);
            Assert.IsTrue(parsed.HasMediaSequence);
            Assert.AreEqual(59054227, parsed.MediaSequence);
            Assert.AreEqual(4.0, parsed.TargetDurationSeconds);
            Assert.IsTrue(parsed.IsEndList);
            Assert.AreEqual(2, parsed.Segments.Count);
            Assert.AreEqual("https://1radio.gscdn.kbs.co.kr/1radio_192_4_59054227.aac?m=1", parsed.Segments[0].Uri.AbsoluteUri);
        }

        [Test]
        public async Task StreamAudioBytesAsync_FollowsMasterToVodPlaylistAndStripsId3()
        {
            var seg0Payload = new byte[] { 0xFF, 0xF1, 0x50, 0x80, 0x01, 0x02 };
            var seg1Payload = new byte[] { 0xFF, 0xF1, 0x50, 0x80, 0x03, 0x04 };

            var seg0WithId3 = new byte[10 + 4 + seg0Payload.Length];
            seg0WithId3[0] = (byte)'I';
            seg0WithId3[1] = (byte)'D';
            seg0WithId3[2] = (byte)'3';
            seg0WithId3[3] = 4;
            seg0WithId3[9] = 4;
            Array.Copy(seg0Payload, 0, seg0WithId3, 14, seg0Payload.Length);

            using var server = new LocalFixtureHttpServer(new Dictionary<string, (string ContentType, byte[] Body)>
            {
                ["/master.m3u8"] = ("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=128000\nmedia.m3u8\n")),
                ["/media.m3u8"] = ("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:10\n#EXTINF:2.0,\nseg0.aac\n#EXTINF:2.0,\nseg1.aac\n#EXT-X-ENDLIST\n")),
                ["/seg0.aac"] = ("audio/aac", seg0WithId3),
                ["/seg1.aac"] = ("audio/aac", seg1Payload)
            });

            var reader = new HlsAudioStreamReader();
            using var collected = new MemoryStream();
            var request = new AudioTranscodeRequest(
                new Uri($"{server.BaseUrl}/master.m3u8"),
                new Dictionary<string, string> { ["Referer"] = "https://k-iradio.dhal.kr/" });

            await reader.StreamAudioBytesAsync(
                request,
                (chunk, _) =>
                {
                    collected.Write(chunk.Span);
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None);

            var expected = new byte[seg0Payload.Length + seg1Payload.Length];
            Array.Copy(seg0Payload, 0, expected, 0, seg0Payload.Length);
            Array.Copy(seg1Payload, 0, expected, seg0Payload.Length, seg1Payload.Length);
            CollectionAssert.AreEqual(expected, collected.ToArray());
        }

        internal static byte[] BuildSyntheticMpegTsWithAdtsAudio(int pmtPid, int audioPid, byte[] adtsPayload)
        {
            using var ms = new MemoryStream();

            var pat = new byte[188];
            pat[0] = 0x47;
            pat[1] = 0x40;
            pat[3] = 0x10;
            pat[6] = 0xB0;
            pat[7] = 13;
            pat[9] = 0x01;
            pat[10] = 0xC1;
            pat[14] = 0x01;
            pat[15] = (byte)(0xE0 | ((pmtPid >> 8) & 0x1F));
            pat[16] = (byte)(pmtPid & 0xFF);
            ms.Write(pat);

            var pmt = new byte[188];
            pmt[0] = 0x47;
            pmt[1] = (byte)(0x40 | ((pmtPid >> 8) & 0x1F));
            pmt[2] = (byte)(pmtPid & 0xFF);
            pmt[3] = 0x10;
            pmt[5] = 0x02;
            pmt[6] = 0xB0;
            pmt[7] = 18;
            pmt[9] = 0x01;
            pmt[10] = 0xC1;
            pmt[13] = (byte)(0xE0 | ((audioPid >> 8) & 0x1F));
            pmt[14] = (byte)(audioPid & 0xFF);
            pmt[15] = 0xF0;
            pmt[17] = 0x0F; // ADTS AAC
            pmt[18] = (byte)(0xE0 | ((audioPid >> 8) & 0x1F));
            pmt[19] = (byte)(audioPid & 0xFF);
            pmt[20] = 0xF0;
            ms.Write(pmt);

            var pesHeader = new byte[] { 0x00, 0x00, 0x01, 0xC0, 0x00, 0x00, 0x80, 0x00, 0x00 };
            var fullPes = new byte[pesHeader.Length + adtsPayload.Length];
            Array.Copy(pesHeader, 0, fullPes, 0, pesHeader.Length);
            Array.Copy(adtsPayload, 0, fullPes, pesHeader.Length, adtsPayload.Length);

            var offset = 0;
            var cc = 0;
            while (offset < fullPes.Length)
            {
                var pkt = new byte[188];
                pkt[0] = 0x47;
                pkt[1] = (byte)(((offset == 0) ? 0x40 : 0x00) | ((audioPid >> 8) & 0x1F));
                pkt[2] = (byte)(audioPid & 0xFF);

                var remaining = fullPes.Length - offset;
                if (remaining >= 184)
                {
                    pkt[3] = (byte)(0x10 | (cc++ & 0x0F));
                    Array.Copy(fullPes, offset, pkt, 4, 184);
                    offset += 184;
                }
                else
                {
                    var stuffingTotal = 184 - remaining;
                    pkt[3] = (byte)(0x30 | (cc++ & 0x0F));
                    pkt[4] = (byte)(stuffingTotal - 1);
                    for (var s = 5; s < 4 + stuffingTotal; s++)
                    {
                        pkt[s] = 0xFF;
                    }
                    Array.Copy(fullPes, offset, pkt, 4 + stuffingTotal, remaining);
                    offset += remaining;
                }

                ms.Write(pkt);
            }

            return ms.ToArray();
        }
    }

    [TestFixture]
    public class AudioTranscodeCefBridgeTests
    {
        private AudioTranscodeOptions _previous = null!;

        [SetUp]
        public void SetUp()
        {
            _previous = CefRuntimeLoader.AudioTranscode;
            CefRuntimeLoader.AudioTranscode = new AudioTranscodeOptions { Enabled = true };
        }

        [TearDown]
        public void TearDown()
        {
            CefRuntimeLoader.AudioTranscode = _previous;
            AudioTranscodeService.Shutdown();
        }

        [Test]
        public void SecurityAndValidation_RejectInvalidToken_BadScheme_SelfLoop_AndVideo()
        {
            Assert.IsTrue(AudioTranscodeService.TryGetActiveToken(out var token));
            Assert.IsFalse(AudioTranscodeService.IsResolverInitialized, "Getting token must not eagerly initialize resolver.");

            // Missing or wrong token -> not intercepted (returns false)
            Assert.IsFalse(AudioTranscodeService.TryCreateResourceHandlerForUrl(
                "https://k-iradio.dhal.kr/__cefglue_audio_stream?url=https%3A%2F%2Fexample.com%2Fa.m3u8",
                "GET", null, null, null, out _));
            Assert.IsFalse(AudioTranscodeService.TryCreateResourceHandlerForUrl(
                "https://k-iradio.dhal.kr/__cefglue_audio_stream?token=wrong&url=https%3A%2F%2Fexample.com%2Fa.m3u8",
                "GET", null, null, null, out _));

            // file:// scheme -> 400 Bad Request
            Assert.IsTrue(AudioTranscodeService.TryCreateResourceHandlerForUrl(
                $"https://k-iradio.dhal.kr/__cefglue_audio_stream?token={token}&url=file%3A%2F%2F%2Fetc%2Fpasswd",
                "GET", null, null, null, out var badSchemeHandler));
            Assert.AreEqual(400, ((AudioTranscodeResourceHandler)badSchemeHandler!).StatusCode);

            // Self-referential /__cefglue_audio_stream target -> 400 Bad Request
            var selfUrl = Uri.EscapeDataString("https://k-iradio.dhal.kr/__cefglue_audio_stream?token=" + token);
            Assert.IsTrue(AudioTranscodeService.TryCreateResourceHandlerForUrl(
                $"https://k-iradio.dhal.kr/__cefglue_audio_stream?token={token}&url={selfUrl}",
                "GET", null, null, null, out var selfLoopHandler));
            Assert.AreEqual(400, ((AudioTranscodeResourceHandler)selfLoopHandler!).StatusCode);

            // Video media kind -> 415 Unsupported Media Type (video disabled)
            Assert.IsTrue(AudioTranscodeService.TryCreateResourceHandlerForUrl(
                $"https://cefglue-audio.localhost/__cefglue_audio_stream?token={token}&media=video&url=https%3A%2F%2Fexample.com%2Fv.m3u8",
                "GET", null, null, null, out var videoHandler));
            Assert.AreEqual(415, ((AudioTranscodeResourceHandler)videoHandler!).StatusCode);
        }

        [Test]
        public async Task PrimaryFailureBeforeFirstByte_FallsBackToSecondaryBackend()
        {
            var primaryCalled = false;
            AudioTranscodeRequest? capturedReq = null;

            var primary = new DelegateBackend("primary-os", "audio/wav", (_, _, _) =>
            {
                primaryCalled = true;
                throw new InvalidOperationException("Simulated OS codec startup failure");
            });

            var fallback = new DelegateBackend("ffmpeg", "audio/ogg", async (req, output, ct) =>
            {
                capturedReq = req;
                await output.WriteAsync("OggS-fallback-payload"u8.ToArray(), ct);
            });

            var resolver = new AudioTranscodeBackendResolver(
                new IAudioTranscodeBackend[] { primary, fallback },
                AudioBackendPreference.OsCodecThenFfmpeg,
                AudioBackendPlatform.Any);

            var req = new AudioTranscodeRequest(
                new Uri("https://example.com/live.m3u8"),
                new Dictionary<string, string> { ["Referer"] = "https://k-iradio.dhal.kr/" });

            var handler = new AudioTranscodeResourceHandler(resolver, req);
            var headersReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await handler.StartForTestingAsync(() => headersReady.TrySetResult(true));
            await headersReady.Task.WaitAsync(TimeSpan.FromSeconds(3));

            using var body = new MemoryStream();
            while (handler.DrainAvailableForTesting(body) > 0) { }

            Assert.IsTrue(primaryCalled);
            Assert.AreEqual(200, handler.StatusCode);
            Assert.AreEqual("audio/ogg", handler.ContentType);
            Assert.AreEqual("OggS-fallback-payload", Encoding.UTF8.GetString(body.ToArray()));
            Assert.AreEqual("https://k-iradio.dhal.kr/", capturedReq!.Headers["Referer"]);
        }

        [Test]
        public async Task Cancel_CancelsRunningBackendPromptly()
        {
            var firstChunkReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backendCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var streamingBackend = new DelegateBackend("long-stream", "audio/ogg", async (_, output, ct) =>
            {
                await output.WriteAsync("OggS-live-chunk"u8.ToArray(), ct);
                firstChunkReady.TrySetResult(true);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException)
                {
                    backendCancelled.TrySetResult(true);
                    throw;
                }
            });

            var resolver = new AudioTranscodeBackendResolver(new[] { streamingBackend }, AudioBackendPreference.OsCodecOnly, AudioBackendPlatform.Any);
            var handler = new AudioTranscodeResourceHandler(
                resolver,
                new AudioTranscodeRequest(new Uri("https://example.com/live.m3u8"), new Dictionary<string, string>()));

            var streamTask = handler.StartForTestingAsync(() => { });
            await firstChunkReady.Task.WaitAsync(TimeSpan.FromSeconds(3));

            handler.CancelForTesting();

            Assert.IsTrue(await backendCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await streamTask.WaitAsync(TimeSpan.FromSeconds(3));
        }

        [Test]
        public async Task NoAvailableBackends_Returns503_AndAllFailingReturns502()
        {
            var emptyResolver = new AudioTranscodeBackendResolver(Array.Empty<IAudioTranscodeBackend>(), AudioBackendPreference.OsCodecOnly);
            var h503 = new AudioTranscodeResourceHandler(
                emptyResolver,
                new AudioTranscodeRequest(new Uri("https://example.com/a.m3u8"), new Dictionary<string, string>()));
            await h503.StartForTestingAsync(() => { });
            Assert.AreEqual(503, h503.StatusCode);

            var failingBackend = new DelegateBackend("failing", "audio/ogg", (_, _, _) => throw new Exception("boom"));
            var failingResolver = new AudioTranscodeBackendResolver(new[] { failingBackend }, AudioBackendPreference.OsCodecOnly, AudioBackendPlatform.Any);
            var h502 = new AudioTranscodeResourceHandler(
                failingResolver,
                new AudioTranscodeRequest(new Uri("https://example.com/a.m3u8"), new Dictionary<string, string>()));
            await h502.StartForTestingAsync(() => { });
            Assert.AreEqual(502, h502.StatusCode);
        }

        private sealed class DelegateBackend(
            string id,
            string contentType,
            Func<AudioTranscodeRequest, Stream, CancellationToken, Task> streamFunc) : IAudioTranscodeBackend
        {
            public string Id => id;
            public AudioBackendPlatform Platform => AudioBackendPlatform.Any;
            public string OutputContentType => contentType;
            public bool IsAvailable() => true;
            public bool CanHandle(AudioTranscodeRequest request) => request.MediaKind == MediaTranscodeKind.Audio;
            public Task StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken cancellationToken)
                => streamFunc(request, output, cancellationToken);
        }
    }

    internal sealed class LocalFixtureHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly IReadOnlyDictionary<string, (string ContentType, byte[] Body)> _routes;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public LocalFixtureHttpServer(IReadOnlyDictionary<string, (string ContentType, byte[] Body)> routes)
        {
            _routes = routes;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{Port}";
            _loop = Task.Run(() => LoopAsync(_cts.Token));
        }

        public int Port { get; }
        public string BaseUrl { get; }

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(client, ct));
            }
        }

        private async Task HandleAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                await using var stream = client.GetStream();
                var buf = new byte[4096];
                var read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (read <= 0) return;

                var firstLine = Encoding.ASCII.GetString(buf, 0, read).Split("\r\n", 2)[0];
                var parts = firstLine.Split(' ');
                if (parts.Length < 2) return;

                var target = parts[1];
                var q = target.IndexOf('?');
                var path = q >= 0 ? target.Substring(0, q) : target;

                if (_routes.TryGetValue(path, out var entry))
                {
                    var headers =
                        "HTTP/1.1 200 OK\r\n" +
                        $"Content-Type: {entry.ContentType}\r\n" +
                        $"Content-Length: {entry.Body.Length}\r\n" +
                        "Access-Control-Allow-Origin: *\r\n" +
                        "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct).ConfigureAwait(false);
                    await stream.WriteAsync(entry.Body, ct).ConfigureAwait(false);
                }
                else
                {
                    await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                }
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }
}
