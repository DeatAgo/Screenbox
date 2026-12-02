extern alias MediaInfoLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Screenbox.Core.Contexts;
using Screenbox.Core.Enums;
using Screenbox.Core.Helpers;
using Screenbox.Core.MediaSources;
using Screenbox.Core.Models;
using Screenbox.Core.Playback;
using Screenbox.Core.Services;
using Windows.Storage;

namespace Screenbox.Core.ViewModels;

public sealed partial class PropertyViewModel : ObservableObject
{
    [ObservableProperty]
    public partial IReadOnlyList<MediaMetadata> MediaProperties { get; set; } = Array.Empty<MediaMetadata>();

    [ObservableProperty]
    public partial IReadOnlyList<MediaMetadata> VideoProperties { get; set; } = Array.Empty<MediaMetadata>();

    [ObservableProperty]
    public partial IReadOnlyList<MediaMetadata> AudioProperties { get; set; } = Array.Empty<MediaMetadata>();

    [ObservableProperty]
    public partial IReadOnlyList<MediaMetadata> FileProperties { get; set; } = Array.Empty<MediaMetadata>();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenFileLocationCommand))]
    public partial bool CanNavigateToFile { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsContentVisible))]
    public partial bool IsLoading { get; set; }

    public bool IsContentVisible => !IsLoading;

    private sealed record CachedMediaInfoResult(
        string Location,
        IReadOnlyList<MediaMetadata> MediaProperties,
        IReadOnlyList<MediaMetadata> VideoProperties,
        IReadOnlyList<MediaMetadata> AudioProperties);

    private static CachedMediaInfoResult? _lastInspectedCache;

    private readonly IFilesService _filesService;
    private readonly ISourceMetadataService _sourceMetadataService;
    private readonly IPlaybackMetadataService _playbackMetadataService;
    private readonly PlayerContext _playerContext;
    private readonly IPlayerService _playerService;
    private readonly IPlayQueueBufferManager _bufferManager;
    private StorageFile? _mediaFile;
    private Uri? _mediaUri;
    private string? _mediaFilePath;

    public PropertyViewModel(
        IFilesService filesService,
        ISourceMetadataService sourceMetadataService,
        IPlaybackMetadataService playbackMetadataService,
        PlayerContext playerContext,
        IPlayerService playerService,
        IPlayQueueBufferManager bufferManager)
    {
        _filesService = filesService;
        _sourceMetadataService = sourceMetadataService;
        _playbackMetadataService = playbackMetadataService;
        _playerContext = playerContext;
        _playerService = playerService;
        _bufferManager = bufferManager;
    }

    public async Task LoadPropertiesAsync(MediaViewModel media)
    {
        UpdateProperties(media);

        if (_lastInspectedCache is { } cached &&
            string.Equals(cached.Location, media.Location, StringComparison.OrdinalIgnoreCase))
        {
            MediaProperties = cached.MediaProperties;
            VideoProperties = cached.VideoProperties;
            AudioProperties = cached.AudioProperties;
            return;
        }

        _lastInspectedCache = null;

        IsLoading = true;
        try
        {
            if (!media.DetailsLoaded)
            {
                await media.LoadDetailsAsync(_sourceMetadataService);
            }

            if (_bufferManager.TryGetPlaybackItem(media, out IPlaybackItem? bufferedItem))
            {
                await media.LoadDetailsAsync(_playbackMetadataService, bufferedItem);
            }
            else if (_playerContext.MediaPlayer is { } mediaPlayer)
            {
                if (mediaPlayer.PlaybackItem is { } activeItem && ReferenceEquals(activeItem.Source, media.Source))
                {
                    await media.LoadDetailsAsync(_playbackMetadataService, activeItem);
                }
                else
                {
                    try
                    {
                        using IPlaybackItem tempItem = _playerService.CreatePlaybackItem(
                            mediaPlayer,
                            media.Source,
                            media.Options.Count > 0 ? media.Options.ToArray() : Array.Empty<string>());
                        await media.LoadDetailsAsync(_playbackMetadataService, tempItem);
                    }
                    catch (Exception)
                    {
                        // Ignore playback item creation failures during property inspection
                    }
                }
            }

            UpdateProperties(media);

            if (_mediaFile != null || !string.IsNullOrEmpty(_mediaFilePath))
            {
                await PopulateFromMediaInfoAsync(_mediaFile, _mediaFilePath);
                if (!string.IsNullOrEmpty(media.Location))
                {
                    _lastInspectedCache = new CachedMediaInfoResult(
                        media.Location,
                        MediaProperties,
                        VideoProperties,
                        AudioProperties);
                }
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void UpdateProperties(MediaViewModel media)
    {
        List<MediaMetadata> mediaEntries = new();
        List<MediaMetadata> videoEntries = new();
        List<MediaMetadata> audioEntries = new();
        List<MediaMetadata> fileEntries = new();

        switch (media.MediaType)
        {
            case MediaPlaybackType.Video:
                mediaEntries.Add(new MediaMetadata(MediaProperty.Title, string.IsNullOrEmpty(media.MediaInfo.VideoProperties.Title)
                    ? media.Name
                    : media.MediaInfo.VideoProperties.Title));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Subtitle, media.MediaInfo.VideoProperties.Subtitle));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Year, media.MediaInfo.VideoProperties.Year > 0
                    ? media.MediaInfo.VideoProperties.Year.ToString()
                    : string.Empty));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Producers, string.Join("; ", media.MediaInfo.VideoProperties.Producers)));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Writers, string.Join("; ", media.MediaInfo.VideoProperties.Writers)));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Length, Humanizer.ToDuration(media.MediaInfo.VideoProperties.Duration)));

                if (media.MediaInfo.VideoProperties.Width > 0 && media.MediaInfo.VideoProperties.Height > 0)
                {
                    videoEntries.Add(new MediaMetadata(MediaProperty.Resolution, $"{media.MediaInfo.VideoProperties.Width}×{media.MediaInfo.VideoProperties.Height}"));
                }
                if (media.MediaInfo.VideoProperties.Bitrate > 0)
                {
                    videoEntries.Add(new MediaMetadata(MediaProperty.BitRate, $"{media.MediaInfo.VideoProperties.Bitrate / 1000} kbps"));
                }
                if (media.MediaInfo.MusicProperties.Bitrate > 0)
                {
                    audioEntries.Add(new MediaMetadata(MediaProperty.BitRate, $"{media.MediaInfo.MusicProperties.Bitrate / 1000} kbps"));
                }
                break;

            case MediaPlaybackType.Music:
                mediaEntries.Add(new MediaMetadata(MediaProperty.Title, string.IsNullOrEmpty(media.MediaInfo.MusicProperties.Title)
                    ? media.Name
                    : media.MediaInfo.MusicProperties.Title));
                mediaEntries.Add(new MediaMetadata(MediaProperty.ContributingArtists, media.MediaInfo.MusicProperties.Artist));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Album, media.MediaInfo.MusicProperties.Album));
                mediaEntries.Add(new MediaMetadata(MediaProperty.AlbumArtist, media.MediaInfo.MusicProperties.AlbumArtist));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Composers, string.Join("; ", media.MediaInfo.MusicProperties.Composers)));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Genre, string.Join("; ", media.MediaInfo.MusicProperties.Genre)));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Track, media.MediaInfo.MusicProperties.TrackNumber > 0
                    ? media.MediaInfo.MusicProperties.TrackNumber.ToString()
                    : string.Empty));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Year, media.MediaInfo.MusicProperties.Year > 0
                    ? media.MediaInfo.MusicProperties.Year.ToString()
                    : string.Empty));
                mediaEntries.Add(new MediaMetadata(MediaProperty.Length, Humanizer.ToDuration(media.MediaInfo.MusicProperties.Duration)));

                if (media.MediaInfo.MusicProperties.Bitrate > 0)
                {
                    audioEntries.Add(new MediaMetadata(MediaProperty.BitRate, $"{media.MediaInfo.MusicProperties.Bitrate / 1000} kbps"));
                }
                break;
        }

        switch (media.Source)
        {
            case IFileMediaSource fileSource:
                _mediaFile = fileSource.StorageFile;
                _mediaFilePath = fileSource.Path;
                _mediaUri = null;
                CanNavigateToFile = true;
                fileEntries.Add(new MediaMetadata(MediaProperty.FileType, fileSource.FileType));
                if (_mediaFile != null)
                {
                    fileEntries.Add(new MediaMetadata(MediaProperty.ContentType, _mediaFile.ContentType));
                }
                fileEntries.Add(new MediaMetadata(MediaProperty.Size, BytesToHumanReadable((long)media.MediaInfo.Size)));
                fileEntries.Add(new MediaMetadata(MediaProperty.LastModified, media.MediaInfo.DateModified.ToString()));
                break;
            case IUriMediaSource uriSource:
                _mediaFile = null;
                _mediaFilePath = null;
                _mediaUri = uriSource.Uri;
                CanNavigateToFile = uriSource.Uri.IsFile;
                break;
        }

        MediaProperties = mediaEntries;
        VideoProperties = videoEntries;
        AudioProperties = audioEntries;
        FileProperties = fileEntries;
    }

    [RelayCommand(CanExecute = nameof(CanNavigateToFile))]
    private void OpenFileLocation()
    {
        if (_mediaFile != null)
            _filesService.OpenFileLocationAsync(_mediaFile);
        else if (!string.IsNullOrEmpty(_mediaFilePath))
            _filesService.OpenFileLocationAsync(_mediaFilePath);
        else if (_mediaUri != null)
            _filesService.OpenFileLocationAsync(_mediaUri.OriginalString);
    }

    private static string BytesToHumanReadable(long byteCount)
    {
        long absCount = byteCount < 0 ? -byteCount : byteCount;
        string suffix;
        double readable;
        if (absCount >= 0x1000000000000000)
        {
            suffix = "EB";
            readable = byteCount >> 50;
        }
        else if (absCount >= 0x4000000000000)
        {
            suffix = "PB";
            readable = byteCount >> 40;
        }
        else if (absCount >= 0x10000000000)
        {
            suffix = "TB";
            readable = byteCount >> 30;
        }
        else if (absCount >= 0x40000000)
        {
            suffix = "GB";
            readable = byteCount >> 20;
        }
        else if (absCount >= 0x100000)
        {
            suffix = "MB";
            readable = byteCount >> 10;
        }
        else if (absCount >= 0x400)
        {
            suffix = "KB";
            readable = byteCount;
        }
        else
        {
            return byteCount.ToString("0 B");
        }

        readable = readable / 1024;
        return readable.ToString("0.## ") + suffix;
    }

    private async Task PopulateFromMediaInfoAsync(StorageFile? storageFile, string? filePath)
    {
        MediaInfoLib::MediaInfo.MediaInfo mi;
        try
        {
            mi = new MediaInfoLib::MediaInfo.MediaInfo();
        }
        catch
        {
            return;
        }

        using (mi)
        {
            try
            {
                bool opened = false;
                string? resolvedPath = !string.IsNullOrEmpty(filePath) ? filePath : storageFile?.Path;

                // 1. Fast path: direct path access
                if (!string.IsNullOrEmpty(resolvedPath))
                {
                    opened = mi.Open(resolvedPath) != 0;
                }

                // 2. UWP Sandbox streaming path: MediaInfo reads headers/footer directly via Open_Buffer_Init (0 temp files)
                if (!opened && storageFile != null)
                {
                    opened = await NativeMediaFoundation.OpenMediaInfoFromStorageFileAsync(mi, storageFile);
                }

                if (!opened) return;

                List<MediaMetadata> mediaEntries = new();
                List<MediaMetadata> videoEntries = new();
                List<MediaMetadata> audioEntries = new();

                // --- GENERAL TAGS -> MediaProperties ---
                AddOrReplace(mediaEntries, MediaProperty.CompleteName, resolvedPath);
                AddOrReplace(mediaEntries, MediaProperty.GeneralFormat, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Format"));
                AddOrReplace(mediaEntries, MediaProperty.Size, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "FileSize/String"));
                AddOrReplace(mediaEntries, MediaProperty.Length, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Duration/String3"));
                AddOrReplace(mediaEntries, MediaProperty.OverallBitRate, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "OverallBitRate/String"));
                AddOrReplace(mediaEntries, MediaProperty.FrameRate, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "FrameRate/String"));
                AddOrReplace(mediaEntries, MediaProperty.Title, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Title"));
                AddOrReplace(mediaEntries, MediaProperty.Album, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Album"));
                AddOrReplace(mediaEntries, MediaProperty.AlbumArtist, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Album/Performer"));
                AddOrReplace(mediaEntries, MediaProperty.Performer, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Performer"));
                AddOrReplace(mediaEntries, MediaProperty.Composers, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Composer"));
                AddOrReplace(mediaEntries, MediaProperty.Genre, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Genre"));
                AddOrReplace(mediaEntries, MediaProperty.Publisher, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Publisher"));
                AddOrReplace(mediaEntries, MediaProperty.Copyright, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Copyright"));
                AddOrReplace(mediaEntries, MediaProperty.Rating, mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Rating"));

                string description = FirstNonEmpty(
                    mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Description"),
                    mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Synopsis"),
                    mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "LongDescription"));
                if (!string.IsNullOrEmpty(description))
                {
                    description = description.Replace(" / ", Environment.NewLine);
                }
                AddOrReplace(mediaEntries, MediaProperty.Description, description);

                string recordedDate = FirstNonEmpty(
                    mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Recorded_Date"),
                    mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Encoded_Date"));
                AddOrReplace(mediaEntries, MediaProperty.RecordedDate, recordedDate);

                string comment = mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Comment");
                if (!string.IsNullOrEmpty(comment))
                {
                    comment = comment.Replace(" / ", Environment.NewLine);
                }
                AddOrReplace(mediaEntries, MediaProperty.Comment, comment);

                string lyrics = mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Lyrics");
                if (!string.IsNullOrEmpty(lyrics))
                {
                    lyrics = lyrics.Replace(" / ", Environment.NewLine);
                }
                AddOrReplace(mediaEntries, MediaProperty.Lyrics, lyrics);

                // --- VIDEO TAGS -> VideoProperties ---
                if (mi.CountGet(MediaInfoLib::MediaInfo.StreamKind.Video) > 0)
                {
                    AddOrReplace(videoEntries, MediaProperty.Format, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Video, 0, "Format"));
                    AddOrReplace(videoEntries, MediaProperty.Width, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Video, 0, "Width/String"));
                    AddOrReplace(videoEntries, MediaProperty.Height, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Video, 0, "Height/String"));
                    AddOrReplace(videoEntries, MediaProperty.DisplayAspectRatio, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Video, 0, "DisplayAspectRatio/String"));
                    AddOrReplace(videoEntries, MediaProperty.VideoColorSpace, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Video, 0, "ColorSpace"));
                    AddOrReplace(videoEntries, MediaProperty.VideoBitDepth, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Video, 0, "BitDepth/String"));
                }

                // --- AUDIO TAGS -> AudioProperties ---
                if (mi.CountGet(MediaInfoLib::MediaInfo.StreamKind.Audio) > 0)
                {
                    AddOrReplace(audioEntries, MediaProperty.AudioFormat, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "Format"));

                    string audioBitrate = FirstNonEmpty(
                        mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "BitRate/String"),
                        mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "BitRate_Nominal/String"),
                        mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "BitRate_Maximum/String"));

                    if (string.IsNullOrEmpty(audioBitrate))
                    {
                        if (double.TryParse(mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "StreamSize"), NumberStyles.Float, CultureInfo.InvariantCulture, out double streamBytes) &&
                            double.TryParse(mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "Duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out double durationMs) &&
                            streamBytes > 0 && durationMs > 0)
                        {
                            double kbps = (streamBytes * 8.0) / durationMs;
                            audioBitrate = $"{Math.Round(kbps)} kbps";
                        }
                    }

                    if (string.IsNullOrEmpty(audioBitrate))
                    {
                        double.TryParse(
                            FirstNonEmpty(
                                mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "Duration"),
                                mi.Get(MediaInfoLib::MediaInfo.StreamKind.General, 0, "Duration")),
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out double durationMs);

                        audioBitrate = await NativeMediaFoundation.MeasureAudioBitrateAsync(storageFile, resolvedPath, durationMs);
                    }

                    AddOrReplace(audioEntries, MediaProperty.AudioBitRate, audioBitrate);
                    AddOrReplace(audioEntries, MediaProperty.AudioChannels, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "Channel(s)/String"));
                    AddOrReplace(audioEntries, MediaProperty.AudioSamplingRate, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "SamplingRate/String"));
                    AddOrReplace(audioEntries, MediaProperty.AudioBitDepth, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "BitDepth/String"));
                    AddOrReplace(audioEntries, MediaProperty.Language, mi.Get(MediaInfoLib::MediaInfo.StreamKind.Audio, 0, "Language/String"));
                }

                MediaProperties = mediaEntries;
                VideoProperties = videoEntries;
                AudioProperties = audioEntries;
            }
            catch (Exception)
            {
            }
            finally
            {
                mi.Close();
            }
        }
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? val in values)
        {
            if (!string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }
        return string.Empty;
    }

    private static void AddOrReplace(List<MediaMetadata> list, MediaProperty key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            list.RemoveAll(x => x.Key == key);
            list.Add(new MediaMetadata(key, value.Trim()));
        }
    }
}
