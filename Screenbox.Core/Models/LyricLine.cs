using System;
using CommunityToolkit.Mvvm.ComponentModel;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Screenbox.Core.Models;

public sealed partial class LyricLine : ObservableObject
{
    public TimeSpan? Timestamp { get; }
    public string Text { get; }
    public bool IsTimestamped => Timestamp.HasValue;

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    [ObservableProperty]
    public partial TextAlignment Alignment { get; set; } = TextAlignment.Left;

    [ObservableProperty]
    public partial double LyricFontSize { get; set; } = 22.0;

    [ObservableProperty]
    public partial double LyricLineHeight { get; set; } = 30.0;

    [ObservableProperty]
    public partial FontFamily LyricFontFamily { get; set; } = FontFamily.XamlAutoFontFamily;

    public string TimestampText => Timestamp.HasValue
        ? (Timestamp.Value.TotalHours >= 1
            ? Timestamp.Value.ToString(@"h\:mm\:ss")
            : Timestamp.Value.ToString(@"mm\:ss"))
        : string.Empty;

    public LyricLine(string text, TimeSpan? timestamp = null)
    {
        Text = text;
        Timestamp = timestamp;
    }
}
