using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Screenbox.Core.Helpers;
using Screenbox.Core.Models;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Screenbox.Core.ViewModels;

public sealed partial class LyricsViewModel : ObservableObject
{
    private const string AlignmentSettingKey = "LyricsTextAlignment";
    private const string FontSizeSettingKey = "LyricsFontSize";
    private const string FontFamilySettingKey = "LyricsFontFamily";
    private const string DefaultFontOption = "Default";

    private CancellationTokenSource? _loadCts;
    private readonly List<int> _activeIndices = new();
    private List<string> _allSystemFonts = new() { DefaultFontOption };

    public ObservableCollection<LyricLine> Lines { get; } = new();
    public ObservableCollection<string> FilteredFonts { get; } = new();

    public event EventHandler<TimeSpan>? SeekRequested;

    [ObservableProperty]
    public partial bool HasLyrics { get; set; }

    [ObservableProperty]
    public partial bool HasTimestamps { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "No lyrics in this file";

    [ObservableProperty]
    public partial LyricLine? ActiveLine { get; set; }

    [ObservableProperty]
    public partial TextAlignment LyricTextAlignment { get; set; } = LoadSavedAlignment();

    [ObservableProperty]
    public partial double LyricFontSize { get; set; } = LoadSavedFontSize();

    [ObservableProperty]
    public partial string SelectedFontFamily { get; set; } = LoadSavedFontFamily();

    [ObservableProperty]
    public partial string FontSearchQuery { get; set; } = string.Empty;

    public LyricsViewModel()
    {
        RefreshFilteredFonts();
    }

    public void SetAvailableFonts(IEnumerable<string> systemFonts)
    {
        var list = systemFonts
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        list.Insert(0, DefaultFontOption);
        _allSystemFonts = list;
        RefreshFilteredFonts();
    }

    partial void OnLyricTextAlignmentChanged(TextAlignment value)
    {
        ApplicationData.Current.LocalSettings.Values[AlignmentSettingKey] = (int)value;
        foreach (var line in Lines)
        {
            line.Alignment = value;
        }
    }

    partial void OnLyricFontSizeChanged(double value)
    {
        double clamped = Math.Clamp(value, 14.0, 40.0);
        if (Math.Abs(clamped - value) > 0.01)
        {
            LyricFontSize = clamped;
            return;
        }

        ApplicationData.Current.LocalSettings.Values[FontSizeSettingKey] = clamped;
        double lineHeight = Math.Round(clamped * 1.36);
        foreach (var line in Lines)
        {
            line.LyricFontSize = clamped;
            line.LyricLineHeight = lineHeight;
        }
    }

    partial void OnSelectedFontFamilyChanged(string value)
    {
        string normalized = string.IsNullOrWhiteSpace(value) ? DefaultFontOption : value;
        ApplicationData.Current.LocalSettings.Values[FontFamilySettingKey] = normalized;
        FontFamily resolved = ResolveFontFamily(normalized);
        foreach (var line in Lines)
        {
            line.LyricFontFamily = resolved;
        }
    }

    partial void OnFontSearchQueryChanged(string value)
    {
        RefreshFilteredFonts();
    }

    private void RefreshFilteredFonts()
    {
        FilteredFonts.Clear();
        string query = FontSearchQuery?.Trim() ?? string.Empty;
        IEnumerable<string> matches = string.IsNullOrEmpty(query)
            ? _allSystemFonts
            : _allSystemFonts.Where(f => f.Contains(query, StringComparison.CurrentCultureIgnoreCase));

        foreach (string font in matches)
        {
            FilteredFonts.Add(font);
        }
    }

    private static FontFamily ResolveFontFamily(string fontName)
    {
        return string.IsNullOrWhiteSpace(fontName) || fontName == DefaultFontOption
            ? FontFamily.XamlAutoFontFamily
            : new FontFamily(fontName);
    }

    private static TextAlignment LoadSavedAlignment()
    {
        if (ApplicationData.Current.LocalSettings.Values.TryGetValue(AlignmentSettingKey, out object? raw) &&
            raw is int intVal &&
            Enum.IsDefined(typeof(TextAlignment), intVal))
        {
            return (TextAlignment)intVal;
        }

        return TextAlignment.Left;
    }

    private static double LoadSavedFontSize()
    {
        if (ApplicationData.Current.LocalSettings.Values.TryGetValue(FontSizeSettingKey, out object? raw) &&
            raw is double sizeVal)
        {
            return Math.Clamp(sizeVal, 14.0, 40.0);
        }

        return 22.0;
    }

    private static string LoadSavedFontFamily()
    {
        if (ApplicationData.Current.LocalSettings.Values.TryGetValue(FontFamilySettingKey, out object? raw) &&
            raw is string fontName &&
            !string.IsNullOrWhiteSpace(fontName))
        {
            return fontName;
        }

        return DefaultFontOption;
    }

    public async Task LoadForMediaAsync(MediaViewModel? media, TimeSpan currentPosition = default)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;

        Lines.Clear();
        _activeIndices.Clear();
        ActiveLine = null;
        HasLyrics = false;
        HasTimestamps = false;

        if (string.IsNullOrWhiteSpace(media?.Location))
        {
            StatusMessage = "No lyrics in this file";
            return;
        }

        IsLoading = true;
        try
        {
            var result = await LyricsHelper.LoadLyricsAsync(media.Location, token);
            if (token.IsCancellationRequested) return;

            FontFamily font = ResolveFontFamily(SelectedFontFamily);
            double lineHeight = Math.Round(LyricFontSize * 1.36);

            foreach (var line in result.Lines)
            {
                line.Alignment = LyricTextAlignment;
                line.LyricFontSize = LyricFontSize;
                line.LyricLineHeight = lineHeight;
                line.LyricFontFamily = font;
                line.IsActive = !result.HasTimestamps;
                Lines.Add(line);
            }

            HasTimestamps = result.HasTimestamps;
            HasLyrics = result.HasLyrics;
            StatusMessage = result.HasLyrics ? string.Empty : "No lyrics in this file";

            if (HasTimestamps && currentPosition > TimeSpan.Zero)
            {
                UpdatePlaybackPosition(currentPosition);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by rapid track switch
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsLoading = false;
            }
        }
    }

    public void UpdatePlaybackPosition(TimeSpan position)
    {
        if (!HasTimestamps || Lines.Count == 0) return;

        TimeSpan? matchedTimestamp = null;
        for (int i = 0; i < Lines.Count; i++)
        {
            if (Lines[i].Timestamp <= position)
            {
                matchedTimestamp = Lines[i].Timestamp;
            }
            else
            {
                break;
            }
        }

        var newIndices = new List<int>();
        if (matchedTimestamp.HasValue)
        {
            for (int i = 0; i < Lines.Count; i++)
            {
                if (Lines[i].Timestamp == matchedTimestamp.Value)
                {
                    newIndices.Add(i);
                }
                else if (Lines[i].Timestamp > matchedTimestamp.Value)
                {
                    break;
                }
            }
        }

        if (AreSameIndices(_activeIndices, newIndices)) return;

        foreach (int idx in _activeIndices)
        {
            if (idx >= 0 && idx < Lines.Count)
            {
                Lines[idx].IsActive = false;
            }
        }

        _activeIndices.Clear();
        _activeIndices.AddRange(newIndices);

        foreach (int idx in _activeIndices)
        {
            Lines[idx].IsActive = true;
        }

        ActiveLine = _activeIndices.Count > 0 ? Lines[_activeIndices[0]] : null;
    }

    private static bool AreSameIndices(List<int> a, List<int> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    [RelayCommand]
    private void SeekToLine(LyricLine? line)
    {
        if (line?.Timestamp is TimeSpan target)
        {
            UpdatePlaybackPosition(target);
            SeekRequested?.Invoke(this, target);
        }
    }
}
