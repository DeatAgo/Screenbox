using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Screenbox.Core.Models;
using Windows.Storage;

namespace Screenbox.Core.Helpers;

public static class LyricsHelper
{
    private static readonly Regex LrcTimestampRegex = new(
        @"\[(\d{1,2}):(\d{2})(?:[\.:](\d{1,3}))?\]",
        RegexOptions.Compiled);

    private static readonly Regex LrcMetadataTagRegex = new(
        @"^\[[a-zA-Z]+:.*\]$",
        RegexOptions.Compiled);

    public sealed record ParsedLyrics(
        IReadOnlyList<LyricLine> Lines,
        bool HasTimestamps,
        bool HasLyrics);

    public static async Task<ParsedLyrics> LoadLyricsAsync(
        string? location,
        CancellationToken cancellationToken = default)
    {
        string? filePath = ResolveLocalFilePath(location);
        if (string.IsNullOrEmpty(filePath))
        {
            return new ParsedLyrics(Array.Empty<LyricLine>(), false, false);
        }

        string? rawLyrics = null;

        try
        {
            StorageFile storageFile = await StorageFile.GetFileFromPathAsync(filePath);
            using Stream stream = await storageFile.OpenStreamForReadAsync();
            rawLyrics = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ExtractEmbeddedLyrics(stream, Path.GetExtension(filePath));
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fallback to direct read-only file stream if StorageFile path access is unavailable
            rawLyrics = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!File.Exists(filePath)) return null;
                    using FileStream stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    return ExtractEmbeddedLyrics(stream, Path.GetExtension(filePath));
                }
                catch
                {
                    return null;
                }
            }, cancellationToken);
        }

        return Parse(rawLyrics);
    }

    private static string? ResolveLocalFilePath(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;

        if (Uri.TryCreate(location, UriKind.Absolute, out Uri? uri))
        {
            return uri.IsFile ? uri.LocalPath : null;
        }

        return location;
    }

    public static ParsedLyrics Parse(string? rawLyrics)
    {
        if (string.IsNullOrWhiteSpace(rawLyrics))
        {
            return new ParsedLyrics(Array.Empty<LyricLine>(), false, false);
        }

        var rawLines = rawLyrics
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n');

        var timedLines = new List<LyricLine>();

        foreach (var rawLine in rawLines)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || LrcMetadataTagRegex.IsMatch(trimmed))
            {
                continue;
            }

            var matches = LrcTimestampRegex.Matches(trimmed);
            if (matches.Count > 0)
            {
                string lyricText = LrcTimestampRegex.Replace(trimmed, string.Empty).Trim();
                if (string.IsNullOrEmpty(lyricText))
                {
                    lyricText = "♪";
                }

                foreach (Match match in matches)
                {
                    int minutes = int.Parse(match.Groups[1].Value);
                    int seconds = int.Parse(match.Groups[2].Value);
                    int milliseconds = 0;

                    if (match.Groups[3].Success)
                    {
                        string frac = match.Groups[3].Value;
                        milliseconds = frac.Length switch
                        {
                            1 => int.Parse(frac) * 100,
                            2 => int.Parse(frac) * 10,
                            _ => int.Parse(frac.Substring(0, 3))
                        };
                    }

                    timedLines.Add(new LyricLine(lyricText, new TimeSpan(0, 0, minutes, seconds, milliseconds)));
                }
            }
        }

        if (timedLines.Count > 0)
        {
            var sorted = timedLines.OrderBy(l => l.Timestamp!.Value).ToList();
            var grouped = new List<LyricLine>(sorted.Count);

            foreach (var line in sorted)
            {
                if (grouped.Count > 0 &&
                    Math.Abs((line.Timestamp!.Value - grouped[^1].Timestamp!.Value).TotalMilliseconds) <= 50)
                {
                    var prev = grouped[^1];
                    string mergedText = prev.Text == "♪"
                        ? line.Text
                        : line.Text == "♪"
                            ? prev.Text
                            : $"{prev.Text}\n{line.Text}";

                    grouped[^1] = new LyricLine(mergedText, prev.Timestamp);
                }
                else
                {
                    grouped.Add(line);
                }
            }

            return new ParsedLyrics(grouped, HasTimestamps: true, HasLyrics: true);
        }

        var plainLines = rawLines
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .Select(l => new LyricLine(l, null))
            .ToList();

        return plainLines.Count > 0
            ? new ParsedLyrics(plainLines, HasTimestamps: false, HasLyrics: true)
            : new ParsedLyrics(Array.Empty<LyricLine>(), false, false);
    }

    private static string? ExtractEmbeddedLyrics(Stream stream, string extension)
    {
        if (stream.Length < 12) return null;

        Span<byte> header = stackalloc byte[12];
        if (stream.Read(header) < 12) return null;
        stream.Position = 0;

        // MP4 / M4A / ALAC / MOV ('ftyp' at offset 4)
        if (header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
        {
            return ReadMp4Lyrics(stream, 0, stream.Length);
        }

        // FLAC ('fLaC')
        if (header[0] == (byte)'f' && header[1] == (byte)'L' && header[2] == (byte)'a' && header[3] == (byte)'C')
        {
            return ReadFlacLyrics(stream);
        }

        // Ogg / Opus ('OggS')
        if (header[0] == (byte)'O' && header[1] == (byte)'g' && header[2] == (byte)'g' && header[3] == (byte)'S')
        {
            return ReadOggLyrics(stream);
        }

        // MP3 ID3v2 ('ID3')
        if (header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3')
        {
            return ReadId3v2Lyrics(stream);
        }

        return extension.ToLowerInvariant() switch
        {
            ".m4a" or ".mp4" or ".m4v" or ".mov" => ReadMp4Lyrics(stream, 0, stream.Length),
            ".flac" => ReadFlacLyrics(stream),
            ".opus" or ".ogg" or ".oga" => ReadOggLyrics(stream),
            ".mp3" => ReadId3v2Lyrics(stream),
            _ => null
        };
    }

    private static string? ReadMp4Lyrics(Stream stream, long start, long end)
    {
        long pos = start;
        Span<byte> boxHeader = stackalloc byte[8];
        Span<byte> extSizeBuf = stackalloc byte[8];

        while (pos + 8 <= end)
        {
            stream.Position = pos;
            if (stream.Read(boxHeader) < 8) break;

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(boxHeader);
            long boxSize;
            long headerLen = 8;

            if (size32 == 1)
            {
                if (pos + 16 > end || stream.Read(extSizeBuf) < 8) break;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(extSizeBuf);
                headerLen = 16;
            }
            else if (size32 == 0)
            {
                boxSize = end - pos;
            }
            else
            {
                boxSize = size32;
            }

            if (boxSize < headerLen || pos + boxSize > end) break;
            long boxEnd = pos + boxSize;
            long payloadStart = pos + headerLen;

            uint type = BinaryPrimitives.ReadUInt32BigEndian(boxHeader.Slice(4, 4));

            // 'moov' (0x6D6F6F76), 'udta' (0x75647461), 'ilst' (0x696C7374), '©lyr' (0xA96C7972)
            if (type is 0x6D6F6F76 or 0x75647461 or 0x696C7374 or 0xA96C7972)
            {
                var found = ReadMp4Lyrics(stream, payloadStart, boxEnd);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
            // 'meta' (0x6D657461) has 4-byte version/flags before child atoms
            else if (type == 0x6D657461 && payloadStart + 4 < boxEnd)
            {
                var found = ReadMp4Lyrics(stream, payloadStart + 4, boxEnd)
                            ?? ReadMp4Lyrics(stream, payloadStart, boxEnd);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
            // 'data' (0x64617461) inside '©lyr': 8-byte type/locale header + UTF-8 text
            else if (type == 0x64617461 && payloadStart + 8 < boxEnd)
            {
                int textLen = (int)(boxEnd - (payloadStart + 8));
                if (textLen > 0 && textLen < 2 * 1024 * 1024)
                {
                    stream.Position = payloadStart + 8;
                    byte[] data = new byte[textLen];
                    int read = stream.Read(data, 0, textLen);
                    if (read > 0)
                    {
                        return Encoding.UTF8.GetString(data, 0, read);
                    }
                }
            }

            pos = boxEnd;
        }

        return null;
    }

    private static string? ReadFlacLyrics(Stream stream)
    {
        stream.Position = 4; // Skip 'fLaC'
        Span<byte> blockHeader = stackalloc byte[4];

        while (stream.Position + 4 <= stream.Length)
        {
            if (stream.Read(blockHeader) < 4) break;
            bool isLast = (blockHeader[0] & 0x80) != 0;
            int blockType = blockHeader[0] & 0x7F;
            int length = (blockHeader[1] << 16) | (blockHeader[2] << 8) | blockHeader[3];

            if (length < 0 || stream.Position + length > stream.Length) break;

            if (blockType == 4 && length > 8 && length < 4 * 1024 * 1024)
            {
                byte[] block = new byte[length];
                if (stream.Read(block, 0, length) == length)
                {
                    return ParseVorbisComments(block, 0);
                }
                break;
            }

            stream.Position += length;
            if (isLast) break;
        }

        return null;
    }

    private static string? ReadOggLyrics(Stream stream)
    {
        stream.Position = 0;
        Span<byte> pageHeader = stackalloc byte[27];
        using var packetBuffer = new MemoryStream();
        int packetIndex = 0;

        while (stream.Position + 27 <= stream.Length && packetBuffer.Length < 4 * 1024 * 1024)
        {
            if (stream.Read(pageHeader) < 27) break;
            if (pageHeader[0] != (byte)'O' || pageHeader[1] != (byte)'g' ||
                pageHeader[2] != (byte)'g' || pageHeader[3] != (byte)'S')
            {
                break;
            }

            int segmentCount = pageHeader[26];
            if (stream.Position + segmentCount > stream.Length) break;

            byte[] segments = new byte[segmentCount];
            if (stream.Read(segments, 0, segmentCount) < segmentCount) break;

            for (int i = 0; i < segmentCount; i++)
            {
                int segLen = segments[i];
                if (stream.Position + segLen > stream.Length) return null;

                if (packetIndex == 1 && segLen > 0)
                {
                    byte[] chunk = new byte[segLen];
                    int read = stream.Read(chunk, 0, segLen);
                    packetBuffer.Write(chunk, 0, read);
                }
                else
                {
                    stream.Position += segLen;
                }

                if (segLen < 255)
                {
                    if (packetIndex == 1)
                    {
                        byte[] data = packetBuffer.ToArray();
                        if (data.Length > 8 &&
                            data[0] == (byte)'O' && data[1] == (byte)'p' && data[2] == (byte)'u' && data[3] == (byte)'s' &&
                            data[4] == (byte)'T' && data[5] == (byte)'a' && data[6] == (byte)'g' && data[7] == (byte)'s')
                        {
                            return ParseVorbisComments(data, 8);
                        }

                        if (data.Length > 7 && data[0] == 3 &&
                            data[1] == (byte)'v' && data[2] == (byte)'o' && data[3] == (byte)'r' &&
                            data[4] == (byte)'b' && data[5] == (byte)'i' && data[6] == (byte)'s')
                        {
                            return ParseVorbisComments(data, 7);
                        }

                        return null;
                    }

                    packetIndex++;
                }
            }
        }

        return null;
    }

    private static string? ParseVorbisComments(byte[] data, int offset)
    {
        if (offset + 8 > data.Length) return null;

        uint vendorLen = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
        int pos = offset + 4 + (int)vendorLen;
        if (pos < 0 || pos + 4 > data.Length) return null;

        uint commentCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;

        string? fallbackUnsynced = null;

        for (uint i = 0; i < commentCount && pos + 4 <= data.Length; i++)
        {
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (len > int.MaxValue || pos + (int)len > data.Length) break;

            string entry = Encoding.UTF8.GetString(data, pos, (int)len);
            pos += (int)len;

            int eq = entry.IndexOf('=');
            if (eq <= 0) continue;

            string key = entry.Substring(0, eq);
            string value = entry.Substring(eq + 1);

            if (key.Equals("LYRICS", StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }

            if (key.Equals("UNSYNCEDLYRICS", StringComparison.OrdinalIgnoreCase))
            {
                fallbackUnsynced ??= value;
            }
        }

        return fallbackUnsynced;
    }

    private static string? ReadId3v2Lyrics(Stream stream)
    {
        stream.Position = 0;
        Span<byte> header = stackalloc byte[10];
        if (stream.Read(header) < 10) return null;

        byte majorVersion = header[3];
        if (majorVersion is < 3 or > 4) return null;

        byte flags = header[5];
        int tagSize = ((header[6] & 0x7F) << 21) |
                      ((header[7] & 0x7F) << 14) |
                      ((header[8] & 0x7F) << 7) |
                      (header[9] & 0x7F);

        long tagEnd = Math.Min(stream.Length, 10L + tagSize);

        if ((flags & 0x40) != 0 && stream.Position + 4 <= tagEnd)
        {
            Span<byte> extSizeBuf = stackalloc byte[4];
            if (stream.Read(extSizeBuf) < 4) return null;
            int extSize = majorVersion == 4
                ? ((extSizeBuf[0] & 0x7F) << 21) | ((extSizeBuf[1] & 0x7F) << 14) | ((extSizeBuf[2] & 0x7F) << 7) | (extSizeBuf[3] & 0x7F)
                : (int)BinaryPrimitives.ReadUInt32BigEndian(extSizeBuf);
            if (extSize > 0) stream.Position += Math.Max(0, extSize - (majorVersion == 4 ? 4 : 0));
        }

        Span<byte> frameHeader = stackalloc byte[10];
        while (stream.Position + 10 <= tagEnd)
        {
            if (stream.Read(frameHeader) < 10) break;
            if (frameHeader[0] == 0) break;

            int frameSize = majorVersion == 4
                ? ((frameHeader[4] & 0x7F) << 21) | ((frameHeader[5] & 0x7F) << 14) | ((frameHeader[6] & 0x7F) << 7) | (frameHeader[7] & 0x7F)
                : (int)BinaryPrimitives.ReadUInt32BigEndian(frameHeader.Slice(4, 4));

            if (frameSize <= 0 || stream.Position + frameSize > tagEnd) break;

            if (frameHeader[0] == (byte)'U' && frameHeader[1] == (byte)'S' &&
                frameHeader[2] == (byte)'L' && frameHeader[3] == (byte)'T' &&
                frameSize > 4 && frameSize < 2 * 1024 * 1024)
            {
                byte[] frame = new byte[frameSize];
                if (stream.Read(frame, 0, frameSize) == frameSize)
                {
                    return DecodeId3UsltFrame(frame);
                }
                break;
            }

            stream.Position += frameSize;
        }

        return null;
    }

    private static string? DecodeId3UsltFrame(byte[] frame)
    {
        byte encoding = frame[0];
        int offset = 4;
        if (offset >= frame.Length) return null;

        if (encoding is 1 or 2)
        {
            while (offset + 1 < frame.Length)
            {
                if (frame[offset] == 0 && frame[offset + 1] == 0)
                {
                    offset += 2;
                    break;
                }
                offset += 2;
            }

            if (offset >= frame.Length) return null;
            var utf16 = encoding == 1 ? Encoding.Unicode : Encoding.BigEndianUnicode;
            return utf16.GetString(frame, offset, frame.Length - offset).Trim('\0', '\uFEFF');
        }
        else
        {
            while (offset < frame.Length && frame[offset] != 0)
            {
                offset++;
            }
            offset++;

            if (offset >= frame.Length) return null;
            var enc = encoding == 3 ? Encoding.UTF8 : Encoding.Latin1;
            return enc.GetString(frame, offset, frame.Length - offset).Trim('\0');
        }
    }
}
