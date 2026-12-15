#nullable enable
using System;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>Extracts the AAC elementary stream from an HLS audio segment.</summary>
internal static class TransportStream
{
    private const int PacketSize = 188;

    /// <summary>Strips ID3v2 tags, and the MPEG-TS container if there is one.</summary>
    internal static ReadOnlyMemory<byte> ExtractAudio(byte[] segment)
    {
        var payload = segment.AsMemory(GetId3Length(segment));
        return IsMpegTs(payload.Span) ? ExtractFromMpegTs(payload.Span) : payload;
    }

    internal static bool IsMpegTs(ReadOnlySpan<byte> data) =>
        data.Length >= PacketSize && data[0] == 0x47 && (data.Length < 2 * PacketSize || data[PacketSize] == 0x47);

    /// <summary>Length of all leading ID3v2 tags. HLS .aac segments start with one (RFC 8216).</summary>
    internal static int GetId3Length(ReadOnlySpan<byte> data)
    {
        var offset = 0;
        while (data[offset..] is { Length: >= 10 } tag && tag.StartsWith("ID3"u8))
        {
            // 28-bit size, 7 bits per byte.
            if (((tag[6] | tag[7] | tag[8] | tag[9]) & 0x80) != 0) break;
            var size = 10 + (tag[6] << 21 | tag[7] << 14 | tag[8] << 7 | tag[9]);
            if ((tag[5] & 0x10) != 0) size += 10; // footer
            if (size > tag.Length) break;
            offset += size;
        }
        return offset;
    }

    private static ReadOnlyMemory<byte> ExtractFromMpegTs(ReadOnlySpan<byte> data)
    {
        var target = FindAudioPid(data);
        var output = new byte[data.Length];
        var length = 0;
        var started = false;
        for (var position = 0; ReadPacket(data, ref position, out var pid, out var unitStart, out var payload);)
        {
            if (pid != target) continue;
            if (unitStart)
            {
                if (payload.Length < 9 || !payload.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) || 9 + payload[8] > payload.Length) continue;
                payload = payload[(9 + payload[8])..];
                started = true;
            }
            if (!started) continue;
            payload.CopyTo(output.AsSpan(length));
            length += payload.Length;
        }
        return output.AsMemory(0, length);
    }

    // Use the program tables, or the first audio PES packet if they are missing.
    private static int FindAudioPid(ReadOnlySpan<byte> data)
    {
        int pmt = -1, fallback = -1;
        for (var position = 0; ReadPacket(data, ref position, out var pid, out var unitStart, out var payload);)
        {
            if (!unitStart) continue;
            if (pid == 0 && pmt < 0) pmt = ParsePat(payload);
            else if (pid == pmt && ParsePmt(payload) is >= 0 and var audio) return audio;
            else if (fallback < 0 && payload.Length >= 9 && payload.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) &&
                     payload[3] is >= 0xC0 and <= 0xDF) fallback = pid;
        }
        return fallback;
    }

    private static bool ReadPacket(ReadOnlySpan<byte> data, ref int position, out int pid, out bool unitStart, out ReadOnlySpan<byte> payload)
    {
        while (position + PacketSize <= data.Length)
        {
            if (data[position] != 0x47)
            {
                var sync = data[position..].IndexOf((byte)0x47);
                if (sync < 0) break;
                position += sync;
                continue;
            }
            var packet = data.Slice(position, PacketSize);
            position += PacketSize;
            var start = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4; // adaptation field
            if ((packet[3] & 0x10) == 0 || start >= PacketSize) continue;
            pid = Pid(packet[1..]);
            unitStart = (packet[1] & 0x40) != 0;
            payload = packet[start..];
            return true;
        }
        pid = -1;
        unitStart = false;
        payload = default;
        return false;
    }

    private static int Pid(ReadOnlySpan<byte> data) => (data[0] & 0x1F) << 8 | data[1];
    private static int Length(ReadOnlySpan<byte> data) => (data[0] & 0x0F) << 8 | data[1];

    // A section without its pointer field and CRC, or empty if it is not the expected table.
    private static ReadOnlySpan<byte> Section(ReadOnlySpan<byte> payload, byte table)
    {
        var start = 1 + payload[0];
        if (start + 12 > payload.Length || payload[start] != table) return default;
        var section = payload[start..];
        return section[..Math.Clamp(3 + Length(section[1..]) - 4, 0, section.Length)];
    }

    private static int ParsePat(ReadOnlySpan<byte> payload)
    {
        var section = Section(payload, 0x00);
        for (var i = 8; i + 4 <= section.Length; i += 4)
            if (section[i] != 0 || section[i + 1] != 0) return Pid(section[(i + 2)..]);
        return -1;
    }

    private static int ParsePmt(ReadOnlySpan<byte> payload)
    {
        var section = Section(payload, 0x02);
        var mpegAudio = -1;
        if (section.Length < 12) return mpegAudio;
        for (var i = 12 + Length(section[10..]); i + 5 <= section.Length; i += 5 + Length(section[(i + 3)..]))
        {
            var pid = Pid(section[(i + 1)..]);
            if (section[i] is 0x0F or 0x11) return pid; // ADTS or LATM AAC
            if (section[i] is 0x03 or 0x04 && mpegAudio < 0) mpegAudio = pid;
        }
        return mpegAudio;
    }
}
