namespace Screenbox.Core.Enums;

public enum MediaProperty
{
    // General
    CompleteName,
    GeneralFormat,
    Size,
    Length,
    OverallBitRate,
    FrameRate,
    Title,
    Performer,
    Genre,
    Description,
    RecordedDate,
    Comment,
    Lyrics,
    Publisher,
    Copyright,
    Rating,

    // Video
    Format,
    Width,
    Height,
    DisplayAspectRatio,
    VideoColorSpace,
    VideoBitDepth,

    // Audio
    AudioFormat,
    AudioBitRate,
    AudioSamplingRate,
    AudioBitDepth,
    AudioChannels,
    Language,

    // Existing / Legacy properties preserved
    Subtitle,
    Year,
    Producers,
    Writers,
    Resolution,
    BitRate,
    ContributingArtists,
    Album,
    AlbumArtist,
    Composers,
    Track,
    FileType,
    ContentType,
    LastModified,
}
