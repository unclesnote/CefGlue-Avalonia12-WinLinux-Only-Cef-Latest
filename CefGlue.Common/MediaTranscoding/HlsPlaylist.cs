#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Xilium.CefGlue.Common.MediaTranscoding;

internal sealed record HlsPlaylist(bool HasSequence, double TargetDuration, bool IsFinished,
    IReadOnlyList<(long Sequence, Uri Uri)> Segments)
{
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;

    internal static bool IsPlaylist(Uri uri, string? contentType = null) =>
        uri.AbsolutePath.EndsWith(".m3u8", IgnoreCase) || uri.AbsolutePath.EndsWith(".m3u", IgnoreCase) ||
        contentType?.Contains("mpegurl", IgnoreCase) == true;

    internal static HlsPlaylist Parse(string text, Uri baseUri)
    {
        var segments = new List<(long, Uri)>();
        long? first = null;
        var duration = 4.0;
        var finished = false;
        foreach (var line in Lines(text))
        {
            if (Value(line, "#EXT-X-MEDIA-SEQUENCE:") is { } sequence)
            {
                if (long.TryParse(sequence, CultureInfo.InvariantCulture, out var number)) first = number;
            }
            else if (Value(line, "#EXT-X-TARGETDURATION:") is { } target)
            {
                if (double.TryParse(target, CultureInfo.InvariantCulture, out var seconds) && seconds > 0) duration = seconds;
            }
            else if (Value(line, "#EXT-X-MAP:") != null || Value(line, "#EXT-X-KEY:") != null || Value(line, "#EXT-X-BYTERANGE:") != null)
            {
                throw new NotSupportedException("Expected unencrypted, self-contained HLS segments.");
            }
            else if (line.Equals("#EXT-X-ENDLIST", IgnoreCase))
            {
                finished = true;
            }
            else if (line[0] != '#' && Uri.TryCreate(baseUri, line, out var uri))
            {
                segments.Add(((first ?? 0) + segments.Count, uri));
            }
        }
        return new(first != null, duration, finished, segments);
    }

    /// <summary>Returns an explicit audio track, else the cheapest variant without video, else the cheapest variant.</summary>
    internal static Uri? SelectAudioVariant(string text, Uri baseUri)
    {
        foreach (var line in Lines(text))
        {
            if (Value(line, "#EXT-X-MEDIA:") is { } media && media.Contains("TYPE=AUDIO", IgnoreCase) &&
                Attribute(media, "URI") is { } address && Uri.TryCreate(baseUri, address, out var uri))
                return uri;
        }
        return Variants(text, baseUri)
            .OrderBy(v => Attribute(v.Info, "RESOLUTION") != null)
            .ThenBy(v => Bandwidth(v.Info))
            .FirstOrDefault().Uri;
    }

    /// <summary>Returns the largest AVC variant within the height limit, else the smallest one above it.</summary>
    internal static Uri? SelectVideoVariant(string text, Uri baseUri, int maxHeight)
    {
        var variants = Variants(text, baseUri).ToArray();
        if (variants.Length == 0) return null;
        return variants
            .Where(v => Attribute(v.Info, "CODECS")?.Contains("avc", IgnoreCase) != false)
            .Select(v => (v.Uri, Height: Height(v.Info), Rate: Bandwidth(v.Info)))
            .OrderBy(v => v.Height == 0 ? 2 : v.Height <= maxHeight ? 0 : 1)
            .ThenBy(v => v.Height <= maxHeight ? -v.Height : v.Height)
            .ThenBy(v => v.Rate)
            .FirstOrDefault().Uri ?? throw new NotSupportedException("No AVC variant in HLS master playlist.");
    }

    private static IEnumerable<(string Info, Uri Uri)> Variants(string text, Uri baseUri)
    {
        string? info = null;
        foreach (var line in Lines(text))
        {
            if (Value(line, "#EXT-X-STREAM-INF:") is { } attributes) info = attributes;
            else if (info != null && line[0] != '#')
            {
                if (Uri.TryCreate(baseUri, line, out var uri)) yield return (info, uri);
                info = null;
            }
        }
    }

    private static string[] Lines(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static string? Value(string line, string tag) => line.StartsWith(tag, IgnoreCase) ? line[tag.Length..] : null;

    private static long Bandwidth(string info) =>
        long.TryParse(Attribute(info, "BANDWIDTH"), CultureInfo.InvariantCulture, out var rate) ? rate : long.MaxValue;

    private static int Height(string info) =>
        int.TryParse(Attribute(info, "RESOLUTION")?.Split('x', 'X').Last(), CultureInfo.InvariantCulture, out var height) ? height : 0;

    // Quoted values may contain commas, e.g. CODECS="avc1.4d401f,mp4a.40.2".
    private static string? Attribute(string attributes, string name)
    {
        for (var start = 0; start < attributes.Length;)
        {
            var equals = attributes.IndexOf('=', start);
            if (equals < 0) return null;
            var quoted = equals + 1 < attributes.Length && attributes[equals + 1] == '"';
            var from = quoted ? equals + 2 : equals + 1;
            var to = attributes.IndexOf(quoted ? '"' : ',', from);
            if (to < 0) to = attributes.Length;
            if (attributes.AsSpan(start, equals - start).Trim().Equals(name, IgnoreCase)) return attributes[from..to];
            var comma = attributes.IndexOf(',', to);
            if (comma < 0) return null;
            start = comma + 1;
        }
        return null;
    }
}
