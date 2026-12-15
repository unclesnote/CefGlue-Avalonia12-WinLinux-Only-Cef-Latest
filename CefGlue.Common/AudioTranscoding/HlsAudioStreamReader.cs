#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.AudioTranscoding
{
    /// <summary>
    /// Pure-C# HTTP / HLS audio segment reader with ID3v2 stripping and MPEG-TS AAC extraction.
    /// Shared by OS-native backends (Linux GStreamer and Windows Media Foundation) so both
    /// handle HLS ADTS (.aac), HLS MPEG-TS (.ts), master/variant playlists, and direct AAC streams uniformly.
    /// </summary>
    internal sealed class HlsAudioStreamReader
    {
        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private readonly HttpClient _httpClient;

        public HlsAudioStreamReader(HttpClient? httpClient = null)
        {
            _httpClient = httpClient ?? SharedHttpClient;
        }

        private static HttpClient CreateHttpClient()
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(10),
                AllowAutoRedirect = true
            };

            return new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        public async Task StreamAudioBytesAsync(
            AudioTranscodeRequest request,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onAudioChunk,
            CancellationToken cancellationToken)
        {
            var currentUri = request.SourceUrl;

            using var initialResponse = await SendGetAsync(currentUri, request.Headers, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            initialResponse.EnsureSuccessStatusCode();

            var finalUri = initialResponse.RequestMessage?.RequestUri ?? currentUri;
            var contentType = initialResponse.Content.Headers.ContentType?.MediaType ?? string.Empty;

            if (IsLikelyHlsPlaylist(finalUri, contentType))
            {
                var playlistText = await initialResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (IsM3u8Content(playlistText))
                {
                    await StreamHlsPlaylistAsync(finalUri, playlistText, request.Headers, onAudioChunk, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                // Not actually M3U8 text; treat bytes as direct audio if non-empty.
                var rawBytes = Encoding.UTF8.GetBytes(playlistText);
                var extracted = ExtractSegmentAudioBytes(rawBytes);
                if (extracted.Length > 0)
                {
                    await onAudioChunk(extracted, cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            // Direct non-HLS HTTP audio stream (e.g. Shoutcast/Icecast AAC).
            await using var networkStream = await initialResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await StreamDirectAudioAsync(networkStream, onAudioChunk, cancellationToken).ConfigureAwait(false);
        }

        private async Task StreamHlsPlaylistAsync(
            Uri playlistUri,
            string initialPlaylistText,
            IReadOnlyDictionary<string, string> headers,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onAudioChunk,
            CancellationToken cancellationToken)
        {
            // Resolve master/variant playlists up to 3 levels deep.
            var mediaPlaylistUri = playlistUri;
            var mediaPlaylistText = initialPlaylistText;

            for (var depth = 0; depth < 3; depth++)
            {
                var variantUri = ParseMasterPlaylistBestAudioVariant(mediaPlaylistText, mediaPlaylistUri);
                if (variantUri == null)
                {
                    break;
                }

                mediaPlaylistUri = variantUri;
                using var variantResponse = await SendGetAsync(mediaPlaylistUri, headers, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                variantResponse.EnsureSuccessStatusCode();
                mediaPlaylistUri = variantResponse.RequestMessage?.RequestUri ?? mediaPlaylistUri;
                mediaPlaylistText = await variantResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            var seenSequences = new HashSet<long>();
            var recentUris = new Queue<string>();
            var recentUriSet = new HashSet<string>(StringComparer.Ordinal);
            var isFirstPoll = true;
            var consecutiveEmptyPolls = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                string currentText;
                if (isFirstPoll)
                {
                    currentText = mediaPlaylistText;
                }
                else
                {
                    using var pollResponse = await SendGetAsync(mediaPlaylistUri, headers, HttpCompletionOption.ResponseContentRead, cancellationToken)
                        .ConfigureAwait(false);
                    pollResponse.EnsureSuccessStatusCode();
                    mediaPlaylistUri = pollResponse.RequestMessage?.RequestUri ?? mediaPlaylistUri;
                    currentText = await pollResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }

                var parsed = ParseMediaPlaylist(currentText, mediaPlaylistUri);
                if (parsed.Segments.Count == 0)
                {
                    if (parsed.IsEndList)
                    {
                        break;
                    }

                    consecutiveEmptyPolls++;
                    if (consecutiveEmptyPolls > 10)
                    {
                        break;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                    isFirstPoll = false;
                    continue;
                }

                consecutiveEmptyPolls = 0;

                // For live playlists, start near the live edge (last 2 segments) for low startup latency.
                // For VOD playlists (#EXT-X-ENDLIST), stream from the beginning.
                var startIndex = (isFirstPoll && !parsed.IsEndList && parsed.Segments.Count > 2)
                    ? parsed.Segments.Count - 2
                    : 0;
                isFirstPoll = false;

                var emittedAny = false;
                for (var i = startIndex; i < parsed.Segments.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var segment = parsed.Segments[i];
                    var segUriKey = segment.Uri.AbsoluteUri;

                    if (parsed.HasMediaSequence && !seenSequences.Add(segment.SequenceNumber))
                    {
                        continue;
                    }

                    if (!parsed.HasMediaSequence && recentUriSet.Contains(segUriKey))
                    {
                        continue;
                    }

                    if (recentUriSet.Add(segUriKey))
                    {
                        recentUris.Enqueue(segUriKey);
                        while (recentUris.Count > 128)
                        {
                            var oldest = recentUris.Dequeue();
                            recentUriSet.Remove(oldest);
                        }
                    }

                    var rawSegment = await DownloadSegmentAsync(segment.Uri, mediaPlaylistUri, headers, cancellationToken)
                        .ConfigureAwait(false);
                    if (rawSegment.Length == 0)
                    {
                        continue;
                    }

                    var audioBytes = ExtractSegmentAudioBytes(rawSegment);
                    if (audioBytes.Length > 0)
                    {
                        await onAudioChunk(audioBytes, cancellationToken).ConfigureAwait(false);
                        emittedAny = true;
                    }
                }

                if (parsed.IsEndList)
                {
                    break;
                }

                // Prune seenSequences so long-running radio sessions do not grow memory unbounded.
                if (seenSequences.Count > 512)
                {
                    var minKeep = parsed.MediaSequence - 32;
                    seenSequences.RemoveWhere(seq => seq < minKeep);
                }

                var pollSeconds = emittedAny
                    ? Math.Clamp(parsed.TargetDurationSeconds * 0.5, 1.0, 4.0)
                    : Math.Clamp(parsed.TargetDurationSeconds * 0.35, 0.75, 2.0);
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds), cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<byte[]> DownloadSegmentAsync(
            Uri segmentUri,
            Uri playlistUri,
            IReadOnlyDictionary<string, string> headers,
            CancellationToken cancellationToken)
        {
            using var response = await SendGetAsync(segmentUri, headers, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Forbidden &&
                string.IsNullOrEmpty(segmentUri.Query) &&
                !string.IsNullOrEmpty(playlistUri.Query))
            {
                // Some CDNs put signed tokens only on the playlist URL; retry once with playlist query string.
                var uriBuilder = new UriBuilder(segmentUri)
                {
                    Query = playlistUri.Query.TrimStart('?')
                };
                using var retryResponse = await SendGetAsync(uriBuilder.Uri, headers, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                retryResponse.EnsureSuccessStatusCode();
                return await retryResponse.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task StreamDirectAudioAsync(
            Stream networkStream,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onAudioChunk,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[16 * 1024];
            var isFirstChunk = true;

            while (true)
            {
                var bytesRead = await networkStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    break;
                }

                if (isFirstChunk)
                {
                    isFirstChunk = false;
                    var offset = GetId3v2PrefixLength(buffer.AsSpan(0, bytesRead));
                    if (offset < bytesRead)
                    {
                        await onAudioChunk(buffer.AsMemory(offset, bytesRead - offset), cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await onAudioChunk(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task<HttpResponseMessage> SendGetAsync(
            Uri uri,
            IReadOnlyDictionary<string, string> headers,
            HttpCompletionOption completionOption,
            CancellationToken cancellationToken)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            var hasUserAgent = false;

            if (headers != null)
            {
                foreach (var kv in headers)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                    {
                        continue;
                    }

                    if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                    {
                        hasUserAgent = true;
                        req.Headers.TryAddWithoutValidation("User-Agent", kv.Value);
                    }
                    else if (string.Equals(kv.Key, "Referer", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(kv.Key, "Origin", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(kv.Key, "Cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }
            }

            if (!hasUserAgent)
            {
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");
            }

            using var requestTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestTimeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            return await _httpClient.SendAsync(req, completionOption, requestTimeoutCts.Token).ConfigureAwait(false);
        }

        internal static bool IsLikelyHlsPlaylist(Uri uri, string contentType)
        {
            if (uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                uri.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsM3u8Content(string text)
        {
            return !string.IsNullOrEmpty(text) &&
                   text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith("#EXTM3U", StringComparison.Ordinal);
        }

        internal static Uri? ParseMasterPlaylistBestAudioVariant(string playlistText, Uri baseUri)
        {
            if (!playlistText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) &&
                !playlistText.Contains("#EXT-X-MEDIA", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // 1. Check explicit #EXT-X-MEDIA:TYPE=AUDIO with URI="..."
            var lines = playlistText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("TYPE=AUDIO", StringComparison.OrdinalIgnoreCase))
                {
                    var audioUriValue = ExtractQuotedAttribute(line, "URI");
                    if (!string.IsNullOrWhiteSpace(audioUriValue) && Uri.TryCreate(baseUri, audioUriValue, out var audioUri))
                    {
                        return audioUri;
                    }
                }
            }

            // 2. Otherwise choose the best #EXT-X-STREAM-INF variant (prefer audio-only, then lowest bandwidth).
            Uri? bestUri = null;
            var bestIsAudioOnly = false;
            var bestBandwidth = long.MaxValue;

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var hasResolution = line.Contains("RESOLUTION=", StringComparison.OrdinalIgnoreCase);
                var bandwidth = ExtractLongAttribute(line, "BANDWIDTH") ?? long.MaxValue - 1;

                // Find next non-empty non-comment line as the variant URI.
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var candidate = lines[j].Trim();
                    if (string.IsNullOrEmpty(candidate))
                    {
                        continue;
                    }

                    if (candidate.StartsWith('#'))
                    {
                        continue;
                    }

                    if (Uri.TryCreate(baseUri, candidate, out var resolved))
                    {
                        var isAudioOnly = !hasResolution;
                        var isBetter = bestUri == null ||
                                       (isAudioOnly && !bestIsAudioOnly) ||
                                       (isAudioOnly == bestIsAudioOnly && bandwidth < bestBandwidth);
                        if (isBetter)
                        {
                            bestUri = resolved;
                            bestIsAudioOnly = isAudioOnly;
                            bestBandwidth = bandwidth;
                        }
                    }

                    i = j;
                    break;
                }
            }

            return bestUri;
        }

        internal static ParsedMediaPlaylist ParseMediaPlaylist(string playlistText, Uri baseUri)
        {
            var segments = new List<HlsSegment>();
            long mediaSequence = 0;
            var hasMediaSequence = false;
            var targetDuration = 4.0;
            var isEndList = false;
            var currentSequence = 0L;

            var lines = playlistText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line))
                {
                    continue;
                }

                if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
                {
                    var value = line.Substring("#EXT-X-MEDIA-SEQUENCE:".Length).Trim();
                    if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSeq))
                    {
                        mediaSequence = parsedSeq;
                        currentSequence = parsedSeq;
                        hasMediaSequence = true;
                    }
                    continue;
                }

                if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.OrdinalIgnoreCase))
                {
                    var value = line.Substring("#EXT-X-TARGETDURATION:".Length).Trim();
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDur) && parsedDur > 0)
                    {
                        targetDuration = parsedDur;
                    }
                    continue;
                }

                if (line.Equals("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
                {
                    isEndList = true;
                    continue;
                }

                if (line.StartsWith('#'))
                {
                    continue;
                }

                if (Uri.TryCreate(baseUri, line, out var segmentUri))
                {
                    segments.Add(new HlsSegment(currentSequence, segmentUri));
                    currentSequence++;
                }
            }

            return new ParsedMediaPlaylist(mediaSequence, hasMediaSequence, targetDuration, isEndList, segments);
        }

        /// <summary>
        /// Strips leading ID3v2 headers and demuxes MPEG-TS if necessary, returning raw ADTS AAC bytes.
        /// </summary>
        internal static byte[] ExtractSegmentAudioBytes(byte[] rawSegment)
        {
            if (rawSegment == null || rawSegment.Length == 0)
            {
                return Array.Empty<byte>();
            }

            var id3Offset = GetId3v2PrefixLength(rawSegment);
            var payload = id3Offset > 0 ? rawSegment.AsSpan(id3Offset) : rawSegment.AsSpan();
            if (payload.Length == 0)
            {
                return Array.Empty<byte>();
            }

            if (IsMpegTs(payload))
            {
                return ExtractAudioFromMpegTs(payload);
            }

            if (id3Offset == 0)
            {
                return rawSegment;
            }

            return payload.ToArray();
        }

        /// <summary>
        /// Computes the total byte length of one or more leading ID3v2 tags (common in HLS .aac segments per RFC 8216).
        /// </summary>
        internal static int GetId3v2PrefixLength(ReadOnlySpan<byte> data)
        {
            var offset = 0;
            while (offset + 10 <= data.Length &&
                   data[offset] == (byte)'I' &&
                   data[offset + 1] == (byte)'D' &&
                   data[offset + 2] == (byte)'3')
            {
                // Synchsafe 28-bit integer (7 bits per byte).
                if ((data[offset + 6] & 0x80) != 0 ||
                    (data[offset + 7] & 0x80) != 0 ||
                    (data[offset + 8] & 0x80) != 0 ||
                    (data[offset + 9] & 0x80) != 0)
                {
                    break;
                }

                var tagSize =
                    ((data[offset + 6] & 0x7F) << 21) |
                    ((data[offset + 7] & 0x7F) << 14) |
                    ((data[offset + 8] & 0x7F) << 7) |
                    (data[offset + 9] & 0x7F);

                var flags = data[offset + 5];
                var footerSize = (flags & 0x10) != 0 ? 10 : 0;
                var totalTagBytes = 10 + tagSize + footerSize;
                if (totalTagBytes <= 0 || offset + totalTagBytes > data.Length)
                {
                    break;
                }

                offset += totalTagBytes;
            }

            return offset;
        }

        internal static bool IsMpegTs(ReadOnlySpan<byte> data)
        {
            if (data.Length < 188 || data[0] != 0x47)
            {
                return false;
            }

            if (data.Length >= 376)
            {
                return data[188] == 0x47;
            }

            return true;
        }

        /// <summary>
        /// Minimal pure-C# MPEG-TS (188-byte packets) demuxer that locates the AAC/MPEG audio elementary stream
        /// via PAT/PMT (or PES audio stream ID fallback) and strips TS + PES headers to emit raw ADTS frames.
        /// </summary>
        internal static byte[] ExtractAudioFromMpegTs(ReadOnlySpan<byte> tsData)
        {
            const int PacketSize = 188;
            var pmtPid = -1;
            var audioPid = -1;
            var fallbackAudioPid = -1;

            // Pass 1: discover PMT PID and Audio PID from PAT/PMT (or fallback to PES audio stream ID 0xC0..0xDF).
            for (var pos = 0; pos + PacketSize <= tsData.Length; pos += PacketSize)
            {
                if (tsData[pos] != 0x47)
                {
                    // Re-sync if there is jitter.
                    var nextSync = tsData.Slice(pos).IndexOf((byte)0x47);
                    if (nextSync <= 0)
                    {
                        break;
                    }
                    pos += nextSync - PacketSize;
                    continue;
                }

                var pusi = (tsData[pos + 1] & 0x40) != 0;
                var pid = ((tsData[pos + 1] & 0x1F) << 8) | tsData[pos + 2];
                var afc = (tsData[pos + 3] >> 4) & 0x03;

                if ((afc & 0x01) == 0)
                {
                    continue; // No payload.
                }

                var payloadOffset = 4;
                if ((afc & 0x02) != 0)
                {
                    var afLen = tsData[pos + 4];
                    payloadOffset = 5 + afLen;
                }

                if (payloadOffset >= PacketSize)
                {
                    continue;
                }

                var payload = tsData.Slice(pos + payloadOffset, PacketSize - payloadOffset);

                if (pid == 0x0000 && pusi && pmtPid < 0)
                {
                    pmtPid = ParsePatForPmtPid(payload);
                }
                else if (pid == pmtPid && pusi && audioPid < 0)
                {
                    audioPid = ParsePmtForAudioPid(payload);
                }
                else if (audioPid < 0 && fallbackAudioPid < 0 && pusi && payload.Length >= 9 &&
                         payload[0] == 0x00 && payload[1] == 0x00 && payload[2] == 0x01 &&
                         payload[3] >= 0xC0 && payload[3] <= 0xDF)
                {
                    fallbackAudioPid = pid;
                }

                if (audioPid >= 0)
                {
                    break;
                }
            }

            var targetPid = audioPid >= 0 ? audioPid : fallbackAudioPid;
            if (targetPid < 0)
            {
                return Array.Empty<byte>();
            }

            // Pass 2: extract elementary audio payload bytes for targetPid.
            using var output = new MemoryStream(tsData.Length / 2);
            var inAudioPes = false;

            for (var pos = 0; pos + PacketSize <= tsData.Length; pos += PacketSize)
            {
                if (tsData[pos] != 0x47)
                {
                    var nextSync = tsData.Slice(pos).IndexOf((byte)0x47);
                    if (nextSync <= 0)
                    {
                        break;
                    }
                    pos += nextSync - PacketSize;
                    continue;
                }

                var pid = ((tsData[pos + 1] & 0x1F) << 8) | tsData[pos + 2];
                if (pid != targetPid)
                {
                    continue;
                }

                var pusi = (tsData[pos + 1] & 0x40) != 0;
                var afc = (tsData[pos + 3] >> 4) & 0x03;
                if ((afc & 0x01) == 0)
                {
                    continue;
                }

                var payloadOffset = 4;
                if ((afc & 0x02) != 0)
                {
                    var afLen = tsData[pos + 4];
                    payloadOffset = 5 + afLen;
                }

                if (payloadOffset >= PacketSize)
                {
                    continue;
                }

                var payload = tsData.Slice(pos + payloadOffset, PacketSize - payloadOffset);

                if (pusi)
                {
                    if (payload.Length >= 9 &&
                        payload[0] == 0x00 &&
                        payload[1] == 0x00 &&
                        payload[2] == 0x01)
                    {
                        var pesHeaderLen = payload[8];
                        var esOffset = 9 + pesHeaderLen;
                        if (esOffset <= payload.Length)
                        {
                            inAudioPes = true;
                            if (esOffset < payload.Length)
                            {
                                output.Write(payload.Slice(esOffset));
                            }
                        }
                    }
                }
                else if (inAudioPes)
                {
                    output.Write(payload);
                }
            }

            return output.ToArray();
        }

        private static int ParsePatForPmtPid(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 13)
            {
                return -1;
            }

            var pointer = payload[0];
            var sectionStart = 1 + pointer;
            if (sectionStart + 12 > payload.Length || payload[sectionStart] != 0x00)
            {
                return -1;
            }

            var sectionLength = ((payload[sectionStart + 1] & 0x0F) << 8) | payload[sectionStart + 2];
            var sectionEnd = Math.Min(payload.Length, sectionStart + 3 + sectionLength - 4); // exclude CRC32

            for (var i = sectionStart + 8; i + 4 <= sectionEnd; i += 4)
            {
                var programNumber = (payload[i] << 8) | payload[i + 1];
                if (programNumber != 0)
                {
                    return ((payload[i + 2] & 0x1F) << 8) | payload[i + 3];
                }
            }

            return -1;
        }

        private static int ParsePmtForAudioPid(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 16)
            {
                return -1;
            }

            var pointer = payload[0];
            var sectionStart = 1 + pointer;
            if (sectionStart + 12 > payload.Length || payload[sectionStart] != 0x02)
            {
                return -1;
            }

            var sectionLength = ((payload[sectionStart + 1] & 0x0F) << 8) | payload[sectionStart + 2];
            var sectionEnd = Math.Min(payload.Length, sectionStart + 3 + sectionLength - 4);
            var programInfoLength = ((payload[sectionStart + 10] & 0x0F) << 8) | payload[sectionStart + 11];
            var pos = sectionStart + 12 + programInfoLength;

            var fallbackMpegAudioPid = -1;
            while (pos + 5 <= sectionEnd)
            {
                var streamType = payload[pos];
                var elementaryPid = ((payload[pos + 1] & 0x1F) << 8) | payload[pos + 2];
                var esInfoLength = ((payload[pos + 3] & 0x0F) << 8) | payload[pos + 4];

                // 0x0F = ISO/IEC 13818-7 ADTS AAC, 0x11 = ISO/IEC 14496-3 LATM AAC
                if (streamType == 0x0F || streamType == 0x11)
                {
                    return elementaryPid;
                }

                // 0x03 / 0x04 = MPEG-1/2 Audio fallback
                if ((streamType == 0x03 || streamType == 0x04) && fallbackMpegAudioPid < 0)
                {
                    fallbackMpegAudioPid = elementaryPid;
                }

                pos += 5 + esInfoLength;
            }

            return fallbackMpegAudioPid;
        }

        private static string? ExtractQuotedAttribute(string line, string attributeName)
        {
            var token = attributeName + "=\"";
            var start = line.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return null;
            }

            start += token.Length;
            var end = line.IndexOf('"', start);
            return end > start ? line.Substring(start, end - start) : null;
        }

        private static long? ExtractLongAttribute(string line, string attributeName)
        {
            var token = attributeName + "=";
            var start = line.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return null;
            }

            start += token.Length;
            var end = start;
            while (end < line.Length && char.IsDigit(line[end]))
            {
                end++;
            }

            if (end > start && long.TryParse(line.Substring(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }

            return null;
        }
    }

    internal sealed record HlsSegment(long SequenceNumber, Uri Uri);

    internal sealed record ParsedMediaPlaylist(
        long MediaSequence,
        bool HasMediaSequence,
        double TargetDurationSeconds,
        bool IsEndList,
        IReadOnlyList<HlsSegment> Segments);
}
