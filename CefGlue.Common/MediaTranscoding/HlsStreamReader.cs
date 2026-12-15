#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>Downloads one segment at a time from a live or finished HLS stream.</summary>
internal static class HlsStreamReader
{
    private const int MaxPlaylistBytes = 2 * 1024 * 1024;
    private const int MaxSegmentBytes = 16 * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        UseCookies = false
    })
    {
        // Covers the wait for headers only, because bodies are read separately.
        Timeout = TimeSpan.FromSeconds(15)
    };

    /// <summary>Returns raw AAC from a playlist, or the body of a direct audio stream, without ID3 tags.</summary>
    public static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAudioAsync(MediaTranscodeRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await GetAsync(request.SourceUrl, request.Headers, ct).ConfigureAwait(false);
        if (HlsPlaylist.IsPlaylist(FinalUri(response, request.SourceUrl), response.Content.Headers.ContentType?.MediaType))
        {
            await foreach (var segment in ReadSegmentsAsync(response, request, HlsPlaylist.SelectAudioVariant, ct).ConfigureAwait(false))
            {
                var audio = TransportStream.ExtractAudio(segment);
                if (!audio.IsEmpty) yield return audio;
            }
            yield break;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[16 * 1024];
        var offset = -1;
        int size;
        while ((size = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            offset = offset < 0 ? TransportStream.GetId3Length(buffer.AsSpan(0, size)) : 0;
            if (offset < size) yield return buffer.AsMemory(offset, size - offset);
        }
    }

    /// <summary>Returns complete MPEG-TS segments from the best variant within the height limit.</summary>
    public static async IAsyncEnumerable<byte[]> ReadVideoAsync(MediaTranscodeRequest request, int maxHeight,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await GetAsync(request.SourceUrl, request.Headers, ct).ConfigureAwait(false);
        await foreach (var segment in ReadSegmentsAsync(response, request,
            (text, uri) => HlsPlaylist.SelectVideoVariant(text, uri, maxHeight), ct).ConfigureAwait(false))
        {
            if (!TransportStream.IsMpegTs(segment)) throw new InvalidDataException("Expected an MPEG-TS video segment.");
            yield return segment;
        }
    }

    private static Uri FinalUri(HttpResponseMessage response, Uri requested) => response.RequestMessage?.RequestUri ?? requested;

    // Finish each download before handing it over: a paused player may block the
    // consumer indefinitely, which must not count against the network timeout.
    private static async Task<byte[]> DownloadAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await response.Content.LoadIntoBufferAsync(limit, timeout.Token).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
    }

    private static async Task<string> DownloadPlaylistAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await DownloadAsync(response, MaxPlaylistBytes, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!text.TrimStart('﻿', ' ', '\t', '\r', '\n').StartsWith("#EXTM3U", StringComparison.Ordinal))
            throw new InvalidDataException("Expected an HLS playlist.");
        return text;
    }

    private static async IAsyncEnumerable<byte[]> ReadSegmentsAsync(HttpResponseMessage initial, MediaTranscodeRequest request,
        Func<string, Uri, Uri?> selectVariant, [EnumeratorCancellation] CancellationToken ct)
    {
        var uri = FinalUri(initial, request.SourceUrl);
        var text = await DownloadPlaylistAsync(initial, ct).ConfigureAwait(false);

        async Task LoadAsync(Uri address)
        {
            using var response = await GetAsync(address, request.Headers, ct).ConfigureAwait(false);
            uri = FinalUri(response, address);
            text = await DownloadPlaylistAsync(response, ct).ConfigureAwait(false);
        }

        for (var depth = 0; selectVariant(text, uri) is { } variant; depth++)
        {
            if (depth == 3) throw new InvalidDataException("Excessive HLS playlist nesting.");
            await LoadAsync(variant).ConfigureAwait(false);
        }

        long lastSequence = -1;
        var recent = new Queue<Uri>();
        var first = true;
        var idlePolls = 0;
        while (true)
        {
            var playlist = HlsPlaylist.Parse(text, uri);
            // Remember skipped segments too, so a later live poll never replays older timestamps.
            var pending = new List<Uri>();
            foreach (var (sequence, segment) in playlist.Segments)
            {
                if (playlist.HasSequence)
                {
                    if (sequence <= lastSequence) continue;
                    lastSequence = sequence;
                }
                else
                {
                    if (recent.Contains(segment)) continue;
                    recent.Enqueue(segment);
                    if (recent.Count > 128) recent.Dequeue();
                }
                pending.Add(segment);
            }

            // Join a live stream two segments behind its edge.
            foreach (var segment in first && !playlist.IsFinished ? pending.TakeLast(2) : pending)
            {
                using var response = await GetSegmentAsync(segment, uri, request.Headers, ct).ConfigureAwait(false);
                yield return await DownloadAsync(response, MaxSegmentBytes, ct).ConfigureAwait(false);
                first = false;
            }

            if (playlist.IsFinished) yield break;
            var received = pending.Count > 0;
            idlePolls = received ? 0 : idlePolls + 1;
            if (idlePolls > 15) throw new IOException("Live HLS playlist stopped advancing.");
            var seconds = Math.Clamp(playlist.TargetDuration * (received ? 0.5 : 0.35), 0.75, 4);
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
            await LoadAsync(uri).ConfigureAwait(false);
        }
    }

    private static async Task<HttpResponseMessage> GetSegmentAsync(Uri segment, Uri playlist,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        try
        {
            return await GetAsync(segment, headers, ct).ConfigureAwait(false);
        }
        // Signed playlist tokens belong only to the issuing origin.
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Forbidden &&
            segment.Query.Length == 0 && playlist.Query.Length > 0 &&
            segment.GetLeftPart(UriPartial.Authority) == playlist.GetLeftPart(UriPartial.Authority))
        {
            return await GetAsync(new UriBuilder(segment) { Query = playlist.Query }.Uri, headers, ct).ConfigureAwait(false);
        }
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Expected an HTTP(S) media URL.");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        if (!request.Headers.Contains("User-Agent"))
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");

        var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        using (response) return response.EnsureSuccessStatusCode();
    }
}
