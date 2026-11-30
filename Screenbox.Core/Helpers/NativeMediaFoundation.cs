extern alias MediaInfoLib;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Screenbox.Core.Helpers;

internal static class NativeMediaFoundation
{
    public static async Task<bool> OpenMediaInfoFromStorageFileAsync(
        MediaInfoLib::MediaInfo.MediaInfo mi,
        StorageFile storageFile)
    {
        var props = await storageFile.GetBasicPropertiesAsync();
        long fileSize = (long)props.Size;
        if (fileSize <= 0) return false;

        using IRandomAccessStream randomStream = await storageFile.OpenReadAsync();
        using Stream stream = randomStream.AsStreamForRead();

        return await Task.Run(() =>
        {
            mi.OpenBufferInit(fileSize, 0);

            byte[] buffer = new byte[64 * 1024];
            GCHandle handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                IntPtr bufferPtr = handle.AddrOfPinnedObject();
                while (true)
                {
                    int bytesRead = stream.Read(buffer, 0, buffer.Length);
                    if (bytesRead <= 0) break;

                    IntPtr status = mi.OpenBufferContinue(bufferPtr, (IntPtr)bytesRead);
                    if ((status.ToInt64() & 0x08) != 0)
                    {
                        break;
                    }

                    long goTo = mi.OpenBufferContinueGoToGet();
                    if (goTo != -1)
                    {
                        if (goTo < 0 || goTo >= fileSize) break;
                        stream.Seek(goTo, SeekOrigin.Begin);
                        mi.OpenBufferInit(fileSize, goTo);
                    }
                }
            }
            finally
            {
                if (handle.IsAllocated)
                {
                    handle.Free();
                }
            }

            mi.OpenBufferFinalize();
            return mi.CountGet(MediaInfoLib::MediaInfo.StreamKind.General) > 0;
        });
    }

    public static async Task<string> MeasureAudioBitrateAsync(
        StorageFile? storageFile,
        string? filePath,
        double durationMs)
    {
        try
        {
            if (storageFile != null)
            {
                var musicProps = await storageFile.Properties.GetMusicPropertiesAsync();
                if (musicProps.Bitrate > 0)
                {
                    return $"{Math.Round(musicProps.Bitrate / 1000.0)} kbps";
                }
            }

            if (durationMs <= 0) return string.Empty;

            if (storageFile != null)
            {
                using IRandomAccessStream randomStream = await storageFile.OpenReadAsync();
                long totalSize = (long)randomStream.Size;
                using Stream netStream = randomStream.AsStreamForRead(bufferSize: 64 * 1024);

                return await Task.Run(() => MeasureStreamAudioBitrate(netStream, totalSize, durationMs));
            }

            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                return await Task.Run(() =>
                {
                    using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 64 * 1024);
                    return MeasureStreamAudioBitrate(fs, fs.Length, durationMs);
                });
            }
        }
        catch
        {
        }

        return string.Empty;
    }

    private static string MeasureStreamAudioBitrate(Stream stream, long length, double durationMs)
    {
        if (length < 16 || durationMs <= 0) return string.Empty;

        stream.Seek(0, SeekOrigin.Begin);
        Span<byte> magic = stackalloc byte[4];
        if (stream.Read(magic) != 4) return string.Empty;
        stream.Seek(0, SeekOrigin.Begin);

        // Matroska / WebM (0x1A45DFA3)
        if (magic[0] == 0x1A && magic[1] == 0x45 && magic[2] == 0xDF && magic[3] == 0xA3)
        {
            return MeasureMatroskaAudioBitrate(stream, length, durationMs);
        }

        // Ogg container ("OggS") for .opus / .ogg
        if (magic[0] == (byte)'O' && magic[1] == (byte)'g' && magic[2] == (byte)'g' && magic[3] == (byte)'S')
        {
            return MeasureOggAudioBitrate(stream, length, durationMs);
        }

        return string.Empty;
    }

    private static string MeasureMatroskaAudioBitrate(Stream stream, long length, double durationMs)
    {
        ulong audioTrackNumber = 0;
        long totalAudioBytes = 0;

        while (stream.Position < length)
        {
            if (!TryReadEbmlId(stream, out uint id)) break;
            if (!TryReadEbmlSize(stream, out ulong size, out _)) break;

            long dataStart = stream.Position;
            long dataEnd = size == ulong.MaxValue ? length : Math.Min(length, dataStart + (long)size);

            if (id == 0x18538067 || // Segment
                id == 0x1F43B675 || // Cluster
                id == 0xA0)         // BlockGroup
            {
                continue;
            }

            if (id == 0x1654AE6B) // Tracks
            {
                if (audioTrackNumber == 0)
                {
                    audioTrackNumber = FindFirstAudioTrackNumber(stream, dataEnd);
                }
                stream.Seek(dataEnd, SeekOrigin.Begin);
                continue;
            }

            if ((id == 0xA3 || id == 0xA1) && audioTrackNumber > 0 && dataEnd > dataStart + 4)
            {
                long posBeforeTrackVint = stream.Position;
                if (TryReadEbmlSize(stream, out ulong trackNum, out int trackVintLen) &&
                    trackNum == audioTrackNumber)
                {
                    long payloadBytes = (dataEnd - posBeforeTrackVint) - trackVintLen - 3;
                    if (payloadBytes > 0)
                    {
                        totalAudioBytes += payloadBytes;
                    }
                }
            }

            stream.Seek(dataEnd, SeekOrigin.Begin);
        }

        if (totalAudioBytes > 0)
        {
            double kbps = (totalAudioBytes * 8.0) / durationMs;
            return $"{Math.Round(kbps)} kbps";
        }

        return string.Empty;
    }

    private static string MeasureOggAudioBitrate(Stream stream, long length, double durationMs)
    {
        long totalPayloadBytes = 0;
        int pageIndex = 0;
        Span<byte> header = stackalloc byte[27];
        Span<byte> lacing = stackalloc byte[255];

        while (stream.Position + 27 <= length)
        {
            if (stream.Read(header) != 27) break;
            if (header[0] != (byte)'O' || header[1] != (byte)'g' || header[2] != (byte)'g' || header[3] != (byte)'S')
                break;

            int pageSegments = header[26];
            if (stream.Position + pageSegments > length) break;
            if (stream.Read(lacing.Slice(0, pageSegments)) != pageSegments) break;

            int pageBodySize = 0;
            for (int i = 0; i < pageSegments; i++)
            {
                pageBodySize += lacing[i];
            }

            // Skip first 2 header pages (OpusHead/Vorbis ID + OpusTags/Comment)
            if (pageIndex >= 2)
            {
                totalPayloadBytes += pageBodySize;
            }
            pageIndex++;

            stream.Seek(pageBodySize, SeekOrigin.Current);
        }

        if (totalPayloadBytes > 0)
        {
            double kbps = (totalPayloadBytes * 8.0) / durationMs;
            return $"{Math.Round(kbps)} kbps";
        }

        return string.Empty;
    }

    private static ulong FindFirstAudioTrackNumber(Stream stream, long tracksEnd)
    {
        while (stream.Position < tracksEnd)
        {
            if (!TryReadEbmlId(stream, out uint id)) break;
            if (!TryReadEbmlSize(stream, out ulong size, out _)) break;
            long entryEnd = size == ulong.MaxValue ? tracksEnd : Math.Min(tracksEnd, stream.Position + (long)size);

            if (id == 0xAE) // TrackEntry
            {
                ulong trackNum = 0;
                ulong trackType = 0;

                while (stream.Position < entryEnd)
                {
                    if (!TryReadEbmlId(stream, out uint childId)) break;
                    if (!TryReadEbmlSize(stream, out ulong childSize, out _)) break;
                    long childEnd = Math.Min(entryEnd, stream.Position + (long)childSize);

                    if (childId == 0xD7 && childSize <= 8)
                    {
                        trackNum = ReadBigEndianUInt(stream, (int)childSize);
                    }
                    else if (childId == 0x83 && childSize <= 8)
                    {
                        trackType = ReadBigEndianUInt(stream, (int)childSize);
                    }

                    stream.Seek(childEnd, SeekOrigin.Begin);
                }

                if (trackType == 2 && trackNum > 0)
                {
                    return trackNum;
                }
            }

            stream.Seek(entryEnd, SeekOrigin.Begin);
        }

        return 0;
    }

    private static ulong ReadBigEndianUInt(Stream stream, int byteCount)
    {
        ulong val = 0;
        for (int i = 0; i < byteCount; i++)
        {
            int b = stream.ReadByte();
            if (b < 0) return 0;
            val = (val << 8) | (uint)b;
        }
        return val;
    }

    private static bool TryReadEbmlId(Stream stream, out uint id)
    {
        id = 0;
        int first = stream.ReadByte();
        if (first <= 0) return false;

        int len = 1;
        byte mask = 0x80;
        while (len <= 4 && (first & mask) == 0)
        {
            mask >>= 1;
            len++;
        }
        if (len > 4) return false;

        id = (uint)first;
        for (int i = 1; i < len; i++)
        {
            int b = stream.ReadByte();
            if (b < 0) return false;
            id = (id << 8) | (uint)b;
        }
        return true;
    }

    private static bool TryReadEbmlSize(Stream stream, out ulong size, out int length)
    {
        size = 0;
        length = 0;
        int first = stream.ReadByte();
        if (first <= 0) return false;

        int len = 1;
        byte mask = 0x80;
        while (len <= 8 && (first & mask) == 0)
        {
            mask >>= 1;
            len++;
        }
        if (len > 8) return false;

        ulong val = (ulong)(first & (mask - 1));
        ulong allOnesMask = (1UL << (7 * len)) - 1;

        for (int i = 1; i < len; i++)
        {
            int b = stream.ReadByte();
            if (b < 0) return false;
            val = (val << 8) | (uint)b;
        }

        length = len;
        size = (val == allOnesMask) ? ulong.MaxValue : val;
        return true;
    }
}
